using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KJWebsite.BuildingBlocks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportingService.Data;
using ReportingService.Data.Entities;

namespace ReportingService.Reports;

public sealed class ReportOptions
{
    public const string SectionName = "Reporting:Reports";

    /// <summary>How many times a scheduled run is generated and delivered before it is recorded as failed for this tick.</summary>
    public int Attempts { get; set; } = 3;

    public int RetryDelaySeconds { get; set; } = 5;

    /// <summary>After a failed tick the schedule is due again this many minutes later, and keeps being retried until it succeeds.</summary>
    public int RetryMinutes { get; set; } = 60;

    public bool WorkerEnabled { get; set; } = true;
    public int TickSeconds { get; set; } = 60;
    public int MaxRecipients { get; set; } = 50;
}

public sealed record ReportAttachment(string FileName, string ContentType, byte[] Content);

public sealed record ReportMail(string To, string Subject, string Body, IReadOnlyList<ReportAttachment> Attachments);

public interface IReportMailer
{
    Task<Result> SendAsync(ReportMail mail, CancellationToken ct);
}

/// <summary>Used until `Reporting:Smtp:Host` is configured. It refuses every send, so a scheduled report fails loudly instead of looking delivered.</summary>
public sealed class NotConfiguredReportMailer : IReportMailer
{
    public Task<Result> SendAsync(ReportMail mail, CancellationToken ct) =>
        Task.FromResult(Result.Failure("MAIL_NOT_CONFIGURED", "No mail server is configured (Reporting:Smtp:Host), so the report could not be sent."));
}

/// <summary>Sends through the SMTP server named in `Reporting:Smtp` (Host, Port, UseSsl, User, Password, From).</summary>
public sealed class SmtpReportMailer(IConfiguration configuration) : IReportMailer
{
    /// <summary>
    /// The attachment as it is sent. The file name stays Unicode. .NET already encodes the content-type name as UTF-8 (NameEncoding is set only to make that explicit); what makes the
    /// Content-Disposition header carry the name at all is setting ContentDisposition.FileName, which the constructor leaves empty.
    /// </summary>
    public static Attachment BuildAttachment(ReportAttachment attachment)
    {
        var built = new Attachment(new MemoryStream(attachment.Content), attachment.FileName, attachment.ContentType) { NameEncoding = Encoding.UTF8 };
        built.ContentDisposition!.FileName = attachment.FileName;
        return built;
    }

    public async Task<Result> SendAsync(ReportMail mail, CancellationToken ct)
    {
        var section = configuration.GetSection("Reporting:Smtp");
        try
        {
            using var message = new MailMessage(section["From"] ?? "reports@localhost", mail.To, mail.Subject, mail.Body) { BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8 };
            foreach (var attachment in mail.Attachments)
            {
                message.Attachments.Add(BuildAttachment(attachment));
            }

            using var client = new SmtpClient(section["Host"], section.GetValue("Port", 587)) { EnableSsl = section.GetValue("UseSsl", true) };
            if (section["User"] is { Length: > 0 } user)
            {
                client.Credentials = new System.Net.NetworkCredential(user, section["Password"]);
            }

            await client.SendMailAsync(message, ct);
            return Result.Success();
        }
        catch (Exception ex) when (ex is SmtpException or InvalidOperationException or FormatException or IOException)
        {
            return Result.Failure("MAIL_FAILED", ex.Message);
        }
    }
}

public sealed record ScheduleRequest(int? DayOfMonth, int? HourUtc, string[]? Formats, Dictionary<string, string>? Parameters);

public sealed record RecipientRequest(string? Email);

public sealed record ScheduleUpdateRequest(int? DayOfMonth = null, int? HourUtc = null, string[]? Formats = null);

/// <summary>The latest mail attempt to one recipient: `sent` or `failed`, and when. No error text and no mail content.</summary>
public sealed record RecipientDelivery(string Status, DateTimeOffset At);

/// <summary>`LastDelivery` is null while the recipient is pending, that is no mail has been attempted to them yet.</summary>
public sealed record RecipientView(string Id, string Email, string? AddedBy, DateTimeOffset AddedAt, RecipientDelivery? LastDelivery = null);

/// <summary>`LastAttemptAt` is the last time the scheduler tried this schedule. After a failed attempt `LastFailureCode` and `LastFailureReason` (a fixed sentence) say why; a success clears them.</summary>
public sealed record ScheduleView(string Id, string ReportId, int DayOfMonth, int HourUtc, IReadOnlyList<string> Formats, IReadOnlyDictionary<string, string> Parameters, bool Active, DateTimeOffset NextRunAt,
    DateTimeOffset? LastSuccessAt, int FailureCount, IReadOnlyList<RecipientView> Recipients, DateTimeOffset? LastAttemptAt = null, string? LastFailureCode = null, string? LastFailureReason = null);

public sealed record ScheduleListView(IReadOnlyList<ScheduleView> Items);

/// <summary>`Due` is the number of schedules that were due when the tick began. A schedule that was stopped or edited so that it is no longer due before its turn is skipped: it is in neither `Delivered` nor `Failed`.</summary>
public sealed record DueRunResult(int Due, int Delivered, int Failed);

/// <summary>
/// The failure shown on a schedule: a code and a fixed sentence chosen from it. The sentence is never built from an exception message, an address or mail content,
/// so nothing a mail server said can reach a screen; the detail stays in the log and in `report_runs.Error`.
/// </summary>
public static class ScheduleFailure
{
    public const string RunFailed = "RUN_FAILED";
    public const string MailNotConfigured = "MAIL_NOT_CONFIGURED";
    public const string MailFailed = "MAIL_FAILED";

    private const string GenerationReason = "The report could not be generated.";
    private const string DeliveryReason = "The report could not be delivered.";

    /// <summary>A mail failure: the two known mailer codes keep their code, anything else is a generic delivery failure.</summary>
    public static (string Code, string Reason) ForDelivery(string? code) => code switch
    {
        MailNotConfigured => (MailNotConfigured, "No mail server is configured."),
        MailFailed => (MailFailed, "The mail server did not accept the message."),
        _ => (RunFailed, DeliveryReason)
    };

    /// <summary>A generation failure keeps its own code when it is one the report engine produces, otherwise it is RUN_FAILED.</summary>
    public static (string Code, string Reason) ForGeneration(string? code) => (code is "VALIDATION_ERROR" or "FORBIDDEN" ? code : RunFailed, GenerationReason);
}

/// <summary>
/// Monthly delivery of saved reports. A schedule is due from its next run time until a run succeeds: a failed generation or send is logged as an alert, reported on the schedule and
/// tried again after `RetryMinutes`, and a retry delivers only to the people who have not yet received that month's report, from the files already generated. A run that was missed
/// entirely (the worker was down across a month boundary, or the schedule was stopped and restarted) generates the period that is current when it runs.
/// </summary>
public sealed class ReportScheduler(ReportingDbContext db, ReportService reports, IDataProtectionProvider protection, IReportMailer mailer, IOptions<ReportOptions> options, TimeProvider clock, ILogger<ReportScheduler> logger)
{
    private static readonly Action<ILogger, string, string, Exception?> DeliveryFailed = LoggerMessage.Define<string, string>(
        LogLevel.Error, new EventId(41, nameof(DeliveryFailed)), "ALERT: scheduled report {ScheduleId} was not delivered and will be retried: {Reason}");

    private IDataProtector Protector => protection.CreateProtector("Reporting.Recipients");

    public static DateTimeOffset NextRun(DateTimeOffset after, int dayOfMonth, int hourUtc)
    {
        var candidate = new DateTimeOffset(after.Year, after.Month, dayOfMonth, hourUtc, 0, 0, TimeSpan.Zero);
        return candidate > after ? candidate : candidate.AddMonths(1);
    }

    /// <summary>Lower-cases and de-duplicates the formats; `bad` is the first one that is not csv, xlsx or pdf.</summary>
    private static List<string> NormalizeFormats(IEnumerable<string?> requested, out string? bad)
    {
        var formats = requested.Select(f => (f ?? string.Empty).ToLowerInvariant()).Distinct().ToList();
        bad = formats.FirstOrDefault(f => !ReportService.Formats.Contains(f));
        return formats;
    }

    private static bool SameFormats(string stored, IEnumerable<string> other) => stored.Split(',').ToHashSet().SetEquals(other);

    /// <summary>The report period a scheduled run covers when it is generated at `moment`: the previous calendar month, written the way the run stores its `month` parameter.</summary>
    private static string PeriodGeneratedAt(DateTimeOffset moment)
    {
        var previous = moment.AddMonths(-1);
        return $"{previous.Year:0000}-{previous.Month:00}";
    }

    /// <summary>
    /// The next run for a schedule after an edit, a restart or a success. It is the next occurrence of the schedule's day and hour, except when that occurrence falls later in the
    /// same calendar month as `now` and would generate the period the schedule last delivered completely (`deliveredPeriod`, kept on the schedule): then it moves one month
    /// later, so one period is never mailed twice. A late retry delivers an older period, so it does not match and the slot later this month still runs.
    /// </summary>
    public static DateTimeOffset NextRunAfter(ReportScheduleEntity schedule, DateTimeOffset now, string? deliveredPeriod)
    {
        var next = NextRun(now, schedule.DayOfMonth, schedule.HourUtc);
        var now0 = now.UtcDateTime;
        return deliveredPeriod is not null && next.Year == now0.Year && next.Month == now0.Month && deliveredPeriod == PeriodGeneratedAt(next) ? next.AddMonths(1) : next;
    }

    /// <summary>The order the list shows: running schedules first, then by day, hour, creation time and id, so it never changes between calls.</summary>
    public static IReadOnlyList<ReportScheduleEntity> Order(IEnumerable<ReportScheduleEntity> schedules) =>
        [.. schedules.OrderByDescending(s => s.Active).ThenBy(s => s.DayOfMonth).ThenBy(s => s.HourUtc).ThenBy(s => s.CreatedAt).ThenBy(s => s.Id, StringComparer.Ordinal)];

    /// <summary>
    /// Changes the day, hour and formats of a schedule (null leaves a value alone). A schedule that is not failing is due again at the next occurrence of its new day and hour;
    /// one that is failing keeps its pending retry, and the new day and hour apply after the next success. New formats while failing are stored; the pending retry reuses the
    /// files if they were already generated and otherwise generates with the current formats. A request that changes nothing writes nothing.
    /// </summary>
    public async Task<Result<ReportScheduleEntity>> UpdateAsync(ReportScheduleEntity schedule, ScheduleUpdateRequest? request, CancellationToken ct)
    {
        if (request is null || (request.DayOfMonth is null && request.HourUtc is null && request.Formats is null))
        {
            return Result.Failure<ReportScheduleEntity>("VALIDATION_ERROR", "Send at least one of dayOfMonth, hourUtc or formats.");
        }

        if (request.DayOfMonth is not null and not (>= 1 and <= 28))
        {
            return Result.Failure<ReportScheduleEntity>("VALIDATION_ERROR", "dayOfMonth must be 1-28, so the report runs every month.");
        }

        if (request.HourUtc is not null and not (>= 0 and <= 23))
        {
            return Result.Failure<ReportScheduleEntity>("VALIDATION_ERROR", "hourUtc must be 0-23.");
        }

        List<string>? formats = null;
        if (request.Formats is not null)
        {
            if (request.Formats.Length == 0)
            {
                return Result.Failure<ReportScheduleEntity>("VALIDATION_ERROR", "formats must name at least one of csv, xlsx or pdf.");
            }

            formats = NormalizeFormats(request.Formats, out var bad);
            if (bad is not null)
            {
                return Result.Failure<ReportScheduleEntity>("VALIDATION_ERROR", $"Unknown format '{bad}'. Use csv, xlsx or pdf.");
            }
        }

        var day = request.DayOfMonth ?? schedule.DayOfMonth;
        var hour = request.HourUtc ?? schedule.HourUtc;
        var windowChanged = day != schedule.DayOfMonth || hour != schedule.HourUtc;
        var formatsChanged = formats is not null && !SameFormats(schedule.Formats, formats);
        if (!windowChanged && !formatsChanged)
        {
            return Result.Success(schedule);
        }

        schedule.DayOfMonth = day;
        schedule.HourUtc = hour;
        if (formatsChanged)
        {
            schedule.Formats = string.Join(',', formats!);
        }

        // A run that is already due and has not started yet keeps its time (it runs at the next tick, and the new day and hour apply after it); only a future run moves.
        // A future run never moves into a later calendar month than the one it is pending in, or the period it is due to cover would be skipped: it stays, and the new day and
        // hour apply after it has run.
        var now = clock.GetUtcNow();
        if (schedule.FailingSince is null && windowChanged && schedule.NextRunAt > now)
        {
            var candidate = NextRunAfter(schedule, now, schedule.LastDeliveredPeriod);
            var pending = schedule.NextRunAt.UtcDateTime;
            if (candidate.Year * 12 + candidate.Month <= pending.Year * 12 + pending.Month)
            {
                schedule.NextRunAt = candidate;
            }
        }

        await db.SaveChangesAsync(ct);
        return Result.Success(schedule);
    }

    /// <summary>
    /// Starts a stopped schedule again: its next run is the next occurrence of its day and hour (never a past time, so it cannot fire at once for an old month) and its failure
    /// state is cleared. A schedule that is already running is left exactly as it is.
    /// </summary>
    public async Task<ReportScheduleEntity> RestartAsync(ReportScheduleEntity schedule, CancellationToken ct)
    {
        if (schedule.Active)
        {
            return schedule;
        }

        schedule.Active = true;
        schedule.NextRunAt = NextRunAfter(schedule, clock.GetUtcNow(), schedule.LastDeliveredPeriod);
        schedule.FailureCount = 0;
        schedule.FailingSince = null;
        schedule.LastFailureCode = null;
        schedule.LastFailureReason = null;
        await db.SaveChangesAsync(ct);
        return schedule;
    }

    public async Task<Result<ReportScheduleEntity>> CreateAsync(ReportDefinitionEntity report, ScheduleRequest request, string? actor, CancellationToken ct)
    {
        if (request.DayOfMonth is not (>= 1 and <= 28))
        {
            return Result.Failure<ReportScheduleEntity>("VALIDATION_ERROR", "dayOfMonth must be 1-28, so the report runs every month.");
        }

        if (request.HourUtc is not (>= 0 and <= 23))
        {
            return Result.Failure<ReportScheduleEntity>("VALIDATION_ERROR", "hourUtc must be 0-23.");
        }

        var formats = NormalizeFormats(request.Formats is { Length: > 0 } ? request.Formats : [ReportService.Xlsx], out var bad);
        if (bad is not null)
        {
            return Result.Failure<ReportScheduleEntity>("VALIDATION_ERROR", $"Unknown format '{bad}'. Use csv, xlsx or pdf.");
        }

        var parameters = request.Parameters ?? [];
        var merged = ReportTemplates.ReadParameters(report.ParametersJson);
        foreach (var pair in parameters)
        {
            merged[pair.Key] = pair.Value;
        }

        if (ReportTemplates.IsSensitive(report.Template, merged.GetValueOrDefault("metric")) && !report.Sensitive)
        {
            return Result.Failure<ReportScheduleEntity>("FORBIDDEN", "These parameters turn a general report into a financial one; save it as its own report.");
        }

        var now = clock.GetUtcNow();
        var schedule = new ReportScheduleEntity
        {
            Id = $"sch_{Guid.NewGuid():N}", ReportId = report.Id, DayOfMonth = request.DayOfMonth.Value, HourUtc = request.HourUtc.Value, Formats = string.Join(',', formats),
            ParametersJson = JsonSerializer.Serialize(parameters), NextRunAt = NextRun(now, request.DayOfMonth.Value, request.HourUtc.Value), CreatedBy = actor, CreatedAt = now
        };
        db.ReportSchedules.Add(schedule);
        await db.SaveChangesAsync(ct);
        return Result.Success(schedule);
    }

    public async Task<Result<RecipientView>> AddRecipientAsync(ReportScheduleEntity schedule, string? email, string? actor, CancellationToken ct)
    {
        var address = email?.Trim() ?? string.Empty;
        if (address.Length is 0 or > 254 || !MailAddress.TryCreate(address, out var parsed) || parsed.Address != address || !address.Contains('@', StringComparison.Ordinal))
        {
            return Result.Failure<RecipientView>("VALIDATION_ERROR", "email must be a valid address.");
        }

        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(address.ToLowerInvariant())));
        var current = await db.ReportRecipients.Where(r => r.ScheduleId == schedule.Id && r.RemovedAt == null).ToListAsync(ct);
        if (current.Any(r => r.EmailKey == key))
        {
            return Result.Failure<RecipientView>("DUPLICATE", "This address already receives the report.");
        }

        if (current.Count >= options.Value.MaxRecipients)
        {
            return Result.Failure<RecipientView>("LIMIT", $"A schedule can have at most {options.Value.MaxRecipients} recipients.");
        }

        var recipient = new ReportRecipientEntity { Id = $"rcp_{Guid.NewGuid():N}", ScheduleId = schedule.Id, EmailProtected = Protector.Protect(address), EmailKey = key, AddedBy = actor, AddedAt = clock.GetUtcNow() };
        db.ReportRecipients.Add(recipient);
        await db.SaveChangesAsync(ct);
        return Result.Success(new RecipientView(recipient.Id, address, actor, recipient.AddedAt));
    }

    public async Task<Result> RemoveRecipientAsync(string scheduleId, string recipientId, string? actor, CancellationToken ct)
    {
        var recipient = await db.ReportRecipients.FirstOrDefaultAsync(r => r.Id == recipientId && r.ScheduleId == scheduleId && r.RemovedAt == null, ct);
        if (recipient is null)
        {
            return Result.Failure("NOT_FOUND", "No such recipient.");
        }

        recipient.RemovedAt = clock.GetUtcNow();
        recipient.RemovedBy = actor;
        await db.SaveChangesAsync(ct);
        return Result.Success();
    }

    public async Task<ScheduleView> ViewAsync(ReportScheduleEntity s, CancellationToken ct)
    {
        var people = (await db.ReportRecipients.AsNoTracking().Where(r => r.ScheduleId == s.Id && r.RemovedAt == null).ToListAsync(ct)).OrderBy(r => r.AddedAt).ToList();

        // One query for every recipient: the newest delivery (highest id) among the runs of this schedule. Status and time only, never the error text.
        var deliveries = await (from d in db.ReportDeliveries.AsNoTracking()
                                join run in db.ReportRuns.AsNoTracking() on d.RunId equals run.Id
                                where run.ScheduleId == s.Id
                                select new { d.Id, d.RecipientId, d.Status, d.At }).ToListAsync(ct);
        var latest = deliveries.GroupBy(d => d.RecipientId).ToDictionary(g => g.Key, g => g.MaxBy(d => d.Id)!);

        var recipients = people.Select(r => new RecipientView(r.Id, Protector.Unprotect(r.EmailProtected), r.AddedBy, r.AddedAt,
            latest.TryGetValue(r.Id, out var last) ? new RecipientDelivery(last.Status, last.At) : null)).ToList();
        return new ScheduleView(s.Id, s.ReportId, s.DayOfMonth, s.HourUtc, s.Formats.Split(','), ReportTemplates.ReadParameters(s.ParametersJson), s.Active, s.NextRunAt, s.LastSuccessAt, s.FailureCount, recipients,
            s.LastAttemptAt, s.LastFailureCode, s.LastFailureReason);
    }

    public async Task<DueRunResult> RunDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var due = (await db.ReportSchedules.Where(s => s.Active).ToListAsync(ct)).Where(s => s.NextRunAt <= now).ToList();
        int delivered = 0, failed = 0;
        foreach (var schedule in due)
        {
            // An edit or stop made since the list was read may have changed this schedule: read it again and skip it if it is no longer active or due.
            await ReloadAsync(schedule, ct);
            if (!schedule.Active || schedule.NextRunAt > now)
            {
                continue;
            }

            if (await ExecuteAsync(schedule, ct))
            {
                delivered++;
            }
            else
            {
                failed++;
            }
        }

        return new DueRunResult(due.Count, delivered, failed);
    }

    private async Task<bool> ExecuteAsync(ReportScheduleEntity schedule, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var report = await db.ReportDefinitions.FirstAsync(r => r.Id == schedule.ReportId, ct);
        var failingSince = schedule.FailingSince ?? now;
        var reason = string.Empty;
        string? generationCode = null;

        // The window is fixed when the schedule or the report names it; otherwise each run covers the previous month, the period current when it runs.
        var fixedWindow = ReportTemplates.ReadParameters(schedule.ParametersJson).Keys.Concat(ReportTemplates.ReadParameters(report.ParametersJson).Keys).Any(k => k is "month" or "from" or "to" or "months");

        // A previous tick may have generated the files and failed only at the send: reuse them, so a retry never makes a second, different report for the same month.
        var run = (await db.ReportRuns.Where(r => r.ScheduleId == schedule.Id && r.Status == RunStatuses.Succeeded).ToListAsync(ct)).Where(r => r.StartedAt >= failingSince).OrderByDescending(r => r.StartedAt).FirstOrDefault();
        if (schedule.FailingSince is null)
        {
            run = null;
        }

        var attempts = Math.Max(1, options.Value.Attempts);
        for (var attempt = 1; run is null && attempt <= attempts; attempt++)
        {
            var defaults = ReportTemplates.ReadParameters(schedule.ParametersJson);
            var merged = ReportTemplates.ReadParameters(report.ParametersJson);
            if (!fixedWindow)
            {
                defaults["month"] = PeriodGeneratedAt(now);
            }

            var made = await reports.RunAsync(report, null, schedule.Formats.Split(','), RunTriggers.Schedule, schedule.Id, defaults, null, ct);
            if (made.IsSuccess)
            {
                run = made.Value!;
                run.Attempts = attempt;
                await db.SaveChangesAsync(ct);
            }
            else
            {
                reason = made.Error!.Message;
                generationCode = made.Error.Code;
                if (attempt < attempts && options.Value.RetryDelaySeconds > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(options.Value.RetryDelaySeconds), clock, ct);
                }
            }
        }

        var failure = ScheduleFailure.ForGeneration(generationCode);
        if (run is not null)
        {
            var delivery = await DeliverAsync(schedule, report, run, ct);
            reason = delivery.Reasons;
            failure = ScheduleFailure.ForDelivery(delivery.Code);
        }

        // The tick above can take minutes (generation, retry delays, SMTP) while someone edits or stops the schedule. Read the schedule again before recording the outcome, so that
        // edit is kept and the next run is worked out from the current day and hour. The outcome itself comes from the locals above, which the reload does not touch.
        await ReloadAsync(schedule, ct);
        schedule.LastAttemptAt = now;
        if (reason.Length == 0)
        {
            schedule.LastSuccessAt = now;
            schedule.FailureCount = 0;
            schedule.FailingSince = null;
            schedule.LastFailureCode = null;
            schedule.LastFailureReason = null;

            // Remember the period this delivery completed (only when the scheduler chose it), then work out the next run so it never lands on the same period again.
            schedule.LastDeliveredPeriod = fixedWindow || run is null ? null : ReportTemplates.ReadParameters(run.ParametersJson).GetValueOrDefault("month");
            schedule.NextRunAt = NextRunAfter(schedule, now, schedule.LastDeliveredPeriod);
            await db.SaveChangesAsync(ct);
            return true;
        }

        schedule.FailureCount++;

        schedule.FailingSince = failingSince;
        schedule.LastFailureCode = failure.Code;
        schedule.LastFailureReason = failure.Reason;
        schedule.NextRunAt = now.AddMinutes(Math.Max(1, options.Value.RetryMinutes));
        await db.SaveChangesAsync(ct);
        DeliveryFailed(logger, schedule.Id, reason, null);
        return false;
    }

    /// <summary>
    /// Re-reads the schedule row. A generation that failed with an exception clears the context's change tracker, which detaches the schedule, so it is attached again first;
    /// without that the outcome would be written to an entity the context no longer watches.
    /// </summary>
    private async Task ReloadAsync(ReportScheduleEntity schedule, CancellationToken ct)
    {
        var entry = db.Entry(schedule);
        if (entry.State == EntityState.Detached)
        {
            entry = db.ReportSchedules.Attach(schedule);
        }

        await entry.ReloadAsync(ct);
    }

    /// <summary>
    /// Mails the run to every active recipient who has not been sent it yet. `Reasons` is "" when everyone has it, otherwise why not (for the log). `Code` is the code of the first
    /// recipient, in the order they were added, whose mail failed; null when nothing failed.
    /// </summary>
    private async Task<(string Reasons, string? Code)> DeliverAsync(ReportScheduleEntity schedule, ReportDefinitionEntity report, ReportRunEntity run, CancellationToken ct)
    {
        var recipients = (await db.ReportRecipients.Where(r => r.ScheduleId == schedule.Id && r.RemovedAt == null).ToListAsync(ct)).OrderBy(r => r.AddedAt).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
        var already = (await db.ReportDeliveries.Where(d => d.RunId == run.Id && d.Status == DeliveryStatuses.Sent).Select(d => d.RecipientId).ToListAsync(ct)).ToHashSet();
        var files = await db.ReportFiles.AsNoTracking().Where(f => f.RunId == run.Id).ToListAsync(ct);
        var attachments = files.Select(f => new ReportAttachment(f.FileName, f.ContentType, f.Content)).ToList();
        var parameters = ReportTemplates.ReadParameters(run.ParametersJson);
        var period = parameters.GetValueOrDefault("month") ?? $"{parameters.GetValueOrDefault("from")} to {parameters.GetValueOrDefault("to")}".Trim();
        var problems = new List<string>();
        string? firstCode = null;
        foreach (var recipient in recipients.Where(r => !already.Contains(r.Id)))
        {
            var mail = new ReportMail(Protector.Unprotect(recipient.EmailProtected), $"{report.Name} ({period})", $"The {report.Name} report for {period} is attached.\n\nGenerated {clock.GetUtcNow():yyyy-MM-dd HH:mm} UTC.", attachments);
            var sent = await mailer.SendAsync(mail, ct);
            db.ReportDeliveries.Add(new ReportDeliveryEntity { RunId = run.Id, RecipientId = recipient.Id, Status = sent.IsSuccess ? DeliveryStatuses.Sent : DeliveryStatuses.Failed, Error = sent.Error?.Message, At = clock.GetUtcNow() });
            if (!sent.IsSuccess)
            {
                problems.Add($"{recipient.Id}: {sent.Error!.Message}");
                firstCode ??= sent.Error.Code;
            }
        }

        await db.SaveChangesAsync(ct);
        return (string.Join("; ", problems), firstCode);
    }
}

/// <summary>Checks for due schedules every `TickSeconds`. Each schedule logs its own failures; the worker only keeps time.</summary>
public sealed class ReportScheduleWorker(IServiceScopeFactory scopes, IOptions<ReportOptions> options, TimeProvider clock, ILogger<ReportScheduleWorker> logger) : BackgroundService
{
    private static readonly Action<ILogger, Exception?> Crashed = LoggerMessage.Define(LogLevel.Error, new EventId(42, nameof(Crashed)), "ALERT: the report schedule worker threw while checking for due reports");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.WorkerEnabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ReportScheduler>().RunDueAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, options.Value.TickSeconds)), clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                Crashed(logger, ex);
                await Task.Delay(TimeSpan.FromSeconds(30), clock, stoppingToken);
            }
        }
    }
}
