namespace ReportingService.Data.Entities;

/// <summary>A saved report: which built-in template it runs and the parameters it starts from. Archived, never deleted, so old runs keep their parent.</summary>
public sealed class ReportDefinitionEntity
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Template { get; set; } = string.Empty;
    public string ParametersJson { get; set; } = "{}";

    /// <summary>True when the report carries financial figures: only callers with `finance.view` may see, run or download it, and its recipients need their own permission to manage.</summary>
    public bool Sensitive { get; set; }

    public string? CreatedBy { get; set; }

    /// <summary>A label for the creator captured when the report was saved (the token's name claim, else its email); null for older reports. Not written to the audit log.</summary>
    public string? CreatedByName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

public static class RunTriggers
{
    public const string Manual = "manual";
    public const string Schedule = "schedule";
}

/// <summary>One generation of a report with the parameters it was given. A failed run keeps its reason; a successful one keeps its files.</summary>
public sealed class ReportRunEntity
{
    public string Id { get; set; } = string.Empty;
    public string ReportId { get; set; } = string.Empty;
    public string? ScheduleId { get; set; }
    public string Trigger { get; set; } = RunTriggers.Manual;
    public string ParametersJson { get; set; } = "{}";
    public string Status { get; set; } = RunStatuses.Running;
    public int Attempts { get; set; }
    public string? Error { get; set; }
    public int Rows { get; set; }
    public string? GeneratedBy { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}

/// <summary>The bytes of one export of one run, kept so a delivery can be retried and a download repeated without generating again.</summary>
public sealed class ReportFileEntity
{
    public long Id { get; set; }
    public string RunId { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public byte[] Content { get; set; } = [];
    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>Runs a saved report every month on a fixed day and hour (UTC) and mails the exports. It stays due until a run succeeds, so a failure is retried and alerted, never skipped.</summary>
public sealed class ReportScheduleEntity
{
    public string Id { get; set; } = string.Empty;
    public string ReportId { get; set; } = string.Empty;
    public int DayOfMonth { get; set; }
    public int HourUtc { get; set; }

    /// <summary>Comma-separated export formats attached to the mail: csv, xlsx, pdf.</summary>
    public string Formats { get; set; } = "xlsx";

    public string ParametersJson { get; set; } = "{}";
    public bool Active { get; set; } = true;
    public DateTimeOffset NextRunAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public int FailureCount { get; set; }

    /// <summary>When the current month's run first failed; cleared on success. A retry reuses files generated since then.</summary>
    public DateTimeOffset? FailingSince { get; set; }

    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the scheduler last tried this schedule, whether it succeeded or not. Null until the first attempt.</summary>
    public DateTimeOffset? LastAttemptAt { get; set; }

    /// <summary>Why the last attempt failed (see ScheduleFailure); null after a success or before any attempt.</summary>
    public string? LastFailureCode { get; set; }

    /// <summary>A fixed sentence chosen from the code. Never exception text, an address or mail content.</summary>
    public string? LastFailureReason { get; set; }

    /// <summary>
    /// The report period (`yyyy-MM`) the last fully delivered run covered, kept so an edit or restart does not mail the same period again. Null when nothing was delivered yet or the
    /// schedule's window is fixed by its parameters. Never shown in the API.
    /// </summary>
    public string? LastDeliveredPeriod { get; set; }
}

/// <summary>Someone a schedule mails. The address is encrypted and kept out of the audit log values; who added or removed whom, and when, is in the audit log. Removal ends the row, it is not deleted.</summary>
public sealed class ReportRecipientEntity
{
    public string Id { get; set; } = string.Empty;
    public string ScheduleId { get; set; } = string.Empty;
    public string EmailProtected { get; set; } = string.Empty;
    public string EmailKey { get; set; } = string.Empty;
    public string? AddedBy { get; set; }
    public DateTimeOffset AddedAt { get; set; }
    public string? RemovedBy { get; set; }
    public DateTimeOffset? RemovedAt { get; set; }
}

public static class DeliveryStatuses
{
    public const string Sent = "sent";
    public const string Failed = "failed";
}

/// <summary>The outcome of mailing one run to one recipient.</summary>
public sealed class ReportDeliveryEntity
{
    public long Id { get; set; }
    public string RunId { get; set; } = string.Empty;
    public string RecipientId { get; set; } = string.Empty;
    public string Status { get; set; } = DeliveryStatuses.Failed;
    public string? Error { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// One anonymous site event. There is deliberately nothing here that identifies a person: `Visitor` is a daily-rotating keyed hash of IP and user agent (the IP itself is never stored),
/// `Run` is the random id the browser made for one visit to a funnel, and the other fields are short tokens from a fixed set of names.
/// </summary>
public sealed class AnalyticsEventEntity
{
    public long Id { get; set; }

    /// <summary>UTC, as a DateTime so every provider can range-filter it.</summary>
    public DateTime At { get; set; }

    public string Name { get; set; } = string.Empty;
    public string? Step { get; set; }
    public string? Field { get; set; }
    public string? Run { get; set; }
    public string? Path { get; set; }
    public string Visitor { get; set; } = string.Empty;
}
