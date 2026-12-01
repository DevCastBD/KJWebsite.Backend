using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using KJWebsite.BuildingBlocks.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportingService.Data;
using ReportingService.Data.Entities;
using ReportingService.Reports;

namespace KJWebsite.IntegrationTests;

/// <summary>Issue #270: the schedule list order, the failure details, the per-recipient state, and the update and restart operations.</summary>
public sealed class ReportingScheduleTests : IDisposable
{
    private const string Route = "/api/v1/admin/reporting";
    private const string ServerText = "550 5.1.1 <secret.person@mail.internal.example> unknown user at smtp.internal.example";
    private static readonly string[] Viewer = [Permissions.ReportingView];
    private static readonly string[] Manager = [Permissions.ReportingView, Permissions.ReportingManage];
    private static readonly string[] FinanceManager = [Permissions.ReportingView, Permissions.ReportingManage, Permissions.FinanceView];
    private readonly ReportingApiFactory _factory = new();
    private readonly HttpClient _client;
    private readonly DateOnly _thisMonth;

    public ReportingScheduleTests()
    {
        _client = _factory.CreateClient();
        _thisMonth = new DateOnly(_factory.Clock.GetUtcNow().Year, _factory.Clock.GetUtcNow().Month, 1);
    }

    /// <summary>The 7th of next month: after the 5th at 04:00 whatever day the test runs, so a schedule made at the start is due.</summary>
    private DateTimeOffset DueDay => new DateTimeOffset(_thisMonth.Year, _thisMonth.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1).AddDays(6);

    private static HttpRequestMessage Req(HttpMethod method, string url, string[]? permissions, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (permissions is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.Issue(permissions, subject: "usr_" + permissions.Length));
        }

        return request;
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, string[]? permissions, object? body = null) => _client.SendAsync(Req(method, url, permissions, body));

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task<string> Save(string name, string template, string[]? permissions = null)
    {
        var response = await Send(HttpMethod.Post, $"{Route}/reports", permissions ?? Manager, new { name, template });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private async Task<string> Schedule(string reportId, int day = 5, int hour = 4, string[]? formats = null, object? parameters = null, string[]? permissions = null)
    {
        var response = await Send(HttpMethod.Post, $"{Route}/reports/{reportId}/schedules", permissions ?? Manager, new { dayOfMonth = day, hourUtc = hour, formats = formats ?? ["xlsx", "pdf"], parameters });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private async Task<string> AddRecipient(string scheduleId, string email)
    {
        var response = await Send(HttpMethod.Post, $"{Route}/report-schedules/{scheduleId}/recipients", Manager, new { email });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private async Task<DueRunResult> RunDue()
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReportScheduler>().RunDueAsync(CancellationToken.None);
    }

    private async Task<string> ListBody(string reportId, string[]? permissions = null) =>
        await (await Send(HttpMethod.Get, $"{Route}/reports/{reportId}/schedules", permissions ?? Manager)).Content.ReadAsStringAsync();

    private async Task<List<JsonElement>> Listed(string reportId, string[]? permissions = null)
    {
        var response = await Send(HttpMethod.Get, $"{Route}/reports/{reportId}/schedules", permissions ?? Manager);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await Json(response)).GetProperty("items").EnumerateArray()];
    }

    private async Task<JsonElement> View(string reportId, string scheduleId, string[]? permissions = null) =>
        (await Listed(reportId, permissions)).Single(s => s.GetProperty("id").GetString() == scheduleId);

    private async Task<List<string>> ListedIds(string reportId) => [.. (await Listed(reportId)).Select(s => s.GetProperty("id").GetString()!)];

    private Task<HttpResponseMessage> Patch(string scheduleId, object body, string[]? permissions = null) =>
        Send(HttpMethod.Patch, $"{Route}/report-schedules/{scheduleId}", permissions ?? Manager, body);

    private async Task<HttpResponseMessage> PatchRaw(string scheduleId, string json)
    {
        var request = Req(HttpMethod.Patch, $"{Route}/report-schedules/{scheduleId}", Manager);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> Stop(string scheduleId, string[]? permissions = null) => Send(HttpMethod.Delete, $"{Route}/report-schedules/{scheduleId}", permissions ?? Manager);

    private Task<HttpResponseMessage> Restart(string scheduleId, string[]? permissions = null) => Send(HttpMethod.Post, $"{Route}/report-schedules/{scheduleId}/restart", permissions ?? Manager);

    private Task<HttpResponseMessage> Change(string operation, string scheduleId, string[]? permissions) =>
        operation == "patch" ? Send(HttpMethod.Patch, $"{Route}/report-schedules/{scheduleId}", permissions, new { dayOfMonth = 6 }) : Send(HttpMethod.Post, $"{Route}/report-schedules/{scheduleId}/restart", permissions);

    private async Task<ReportScheduleEntity> Stored(string scheduleId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReportingDbContext>().ReportSchedules.AsNoTracking().FirstAsync(s => s.Id == scheduleId);
    }

    private async Task<int> SucceededRuns(string scheduleId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReportingDbContext>().ReportRuns.CountAsync(r => r.ScheduleId == scheduleId && r.Status == RunStatuses.Succeeded);
    }

    /// <summary>A report with one schedule and one recipient whose first mail failed with the given refusal, so the schedule is failing.</summary>
    private async Task<(string ReportId, string ScheduleId)> FailingSchedule(string code = "MAIL_FAILED", string message = "mail server down")
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(DueDay);
        _factory.Mailer.Fail = true;
        _factory.Mailer.FailCode = code;
        _factory.Mailer.FailMessage = message;
        (await RunDue()).Should().Be(new DueRunResult(1, 0, 1));
        _factory.Mailer.Fail = false;
        return (reportId, scheduleId);
    }

    // ---------------------------------------------------------------- order

    [Fact]
    public async Task SchedulesAreListedRunningFirstThenByDayHourCreationTimeAndStayInThatOrder()
    {
        _factory.Clock.Set(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));
        var reportId = await Save("Impact monthly", "impact-summary");
        var s1 = await Schedule(reportId, day: 10, hour: 4);
        var s2 = await Schedule(reportId, day: 5, hour: 9);
        var s3 = await Schedule(reportId, day: 5, hour: 4);
        _factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var s4 = await Schedule(reportId, day: 5, hour: 4);
        var s5 = await Schedule(reportId, day: 20, hour: 0);

        // insertion order is s1..s5; the stated order is day, then hour, then creation time
        (await ListedIds(reportId)).Should().Equal(s3, s4, s2, s1, s5);

        (await Stop(s3)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Stop(s2)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ListedIds(reportId)).Should().Equal(s4, s1, s5, s3, s2);

        await AddRecipient(s4, "chair@example.org");
        _factory.Clock.Set(new DateTimeOffset(2026, 3, 7, 12, 0, 0, TimeSpan.Zero));
        (await RunDue()).Due.Should().Be(1, "only s4 is running and due: s2 and s3 are stopped, s1 and s5 are later in the month");
        (await ListedIds(reportId)).Should().Equal(s4, s1, s5, s3, s2);
        (await ListedIds(reportId)).Should().Equal(s4, s1, s5, s3, s2);
    }

    [Fact]
    public async Task SchedulesThatAreEqualInEveryWayAreOrderedById()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var made = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            made.Add(await Schedule(reportId, day: 5, hour: 4));
        }

        (await ListedIds(reportId)).Should().Equal(made.Order(StringComparer.Ordinal), "the clock did not move, so only the id can tell them apart");
    }

    [Fact]
    public async Task TheListEndpointStatesItsOrderInTheContract()
    {
        var response = await Send(HttpMethod.Get, "/openapi/v1.json", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("ListReportSchedules").And.Contain("Ordered running schedules first");
    }

    // ---------------------------------------------------------------- failure fields

    [Fact]
    public async Task ANewScheduleHasNoAttemptAndNoFailure()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId);
        await AddRecipient(scheduleId, "chair@example.org");

        var view = await View(reportId, scheduleId);
        view.GetProperty("lastAttemptAt").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("lastFailureCode").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("lastFailureReason").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("recipients")[0].GetProperty("lastDelivery").ValueKind.Should().Be(JsonValueKind.Null, "no mail has been attempted yet, which means pending");
    }

    [Theory]
    [InlineData("MAIL_NOT_CONFIGURED", "MAIL_NOT_CONFIGURED", "No mail server is configured.")]
    [InlineData("MAIL_FAILED", "MAIL_FAILED", "The mail server did not accept the message.")]
    [InlineData("SOMETHING_NEW", "RUN_FAILED", "The report could not be delivered.")]
    public async Task AFailedDeliveryShowsItsCodeAFixedReasonAndWhenItWasTried(string mailerCode, string expectedCode, string expectedReason)
    {
        var (reportId, scheduleId) = await FailingSchedule(mailerCode, "No mail server is configured (Reporting:Smtp:Host), so the report could not be sent.");

        var view = await View(reportId, scheduleId);
        view.GetProperty("lastFailureCode").GetString().Should().Be(expectedCode);
        view.GetProperty("lastFailureReason").GetString().Should().Be(expectedReason);
        view.GetProperty("lastAttemptAt").GetDateTimeOffset().Should().Be(DueDay);
        view.GetProperty("failureCount").GetInt32().Should().Be(1);
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(DueDay.AddMinutes(60));
        view.GetProperty("lastSuccessAt").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task AGenerationFailureKeepsItsCodeWithAFixedReasonAndNeverTheEngineText()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, parameters: new { month = "bogus" });
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(DueDay);

        (await RunDue()).Should().Be(new DueRunResult(1, 0, 1));
        _factory.Mailer.Sent.Should().BeEmpty();
        var view = await View(reportId, scheduleId);
        view.GetProperty("lastFailureCode").GetString().Should().Be("VALIDATION_ERROR");
        view.GetProperty("lastFailureReason").GetString().Should().Be("The report could not be generated.");
        view.GetProperty("lastAttemptAt").GetDateTimeOffset().Should().Be(DueDay);
        view.GetProperty("failureCount").GetInt32().Should().Be(1);
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(DueDay.AddMinutes(60));
        view.GetRawText().Should().NotContain("month must look like", "the engine's own text stays in the run record and the log");
        view.GetProperty("recipients")[0].GetProperty("lastDelivery").ValueKind.Should().Be(JsonValueKind.Null, "nothing was mailed, so the recipient is still pending");
    }

    [Fact]
    public async Task ALaterSuccessClearsTheFailureAndKeepsWhenItWasTried()
    {
        var (reportId, scheduleId) = await FailingSchedule();
        (await View(reportId, scheduleId)).GetProperty("lastFailureCode").GetString().Should().Be("MAIL_FAILED");

        _factory.Clock.Advance(TimeSpan.FromMinutes(61));
        (await RunDue()).Should().Be(new DueRunResult(1, 1, 0));

        var view = await View(reportId, scheduleId);
        view.GetProperty("lastFailureCode").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("lastFailureReason").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("failureCount").GetInt32().Should().Be(0);
        view.GetProperty("lastAttemptAt").GetDateTimeOffset().Should().Be(DueDay.AddMinutes(61), "a successful attempt is an attempt too");
        view.GetProperty("lastSuccessAt").GetDateTimeOffset().Should().Be(DueDay.AddMinutes(61));
    }

    [Fact]
    public async Task AFirstSuccessSetsTheAttemptTime()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(DueDay);

        (await RunDue()).Should().Be(new DueRunResult(1, 1, 0));
        var view = await View(reportId, scheduleId);
        view.GetProperty("lastAttemptAt").GetDateTimeOffset().Should().Be(DueDay);
        view.GetProperty("lastFailureCode").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task TheReasonNeverCarriesWhatTheMailServerSaidOrAnAddress()
    {
        var (reportId, scheduleId) = await FailingSchedule("MAIL_FAILED", ServerText);

        var bodies = new List<string> { await ListBody(reportId) };
        var patched = await Patch(scheduleId, new { hourUtc = 10 });
        bodies.Add(await patched.Content.ReadAsStringAsync());
        (await Stop(scheduleId)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        bodies.Add(await (await Restart(scheduleId)).Content.ReadAsStringAsync());
        bodies.Add(await (await Send(HttpMethod.Get, $"{Route}/audit?entity=ReportSchedule", [Permissions.AuditView])).Content.ReadAsStringAsync());

        foreach (var body in bodies)
        {
            body.Should().NotContain("secret.person").And.NotContain("smtp.internal").And.NotContain("550 5.1.1").And.NotContain("unknown user");
        }

        bodies[0].Should().Contain("The mail server did not accept the message.");
    }

    [Fact]
    public void EveryFailureCodeMapsToOneFixedSentence()
    {
        ScheduleFailure.ForDelivery("MAIL_NOT_CONFIGURED").Should().Be(("MAIL_NOT_CONFIGURED", "No mail server is configured."));
        ScheduleFailure.ForDelivery("MAIL_FAILED").Should().Be(("MAIL_FAILED", "The mail server did not accept the message."));
        foreach (var unknown in new[] { null, "", "RUN_FAILED", "smtp 550 someone@example.org", "NOPE" })
        {
            ScheduleFailure.ForDelivery(unknown).Should().Be(("RUN_FAILED", "The report could not be delivered."), "an unknown code never reaches the screen");
        }

        foreach (var code in new[] { "VALIDATION_ERROR", "FORBIDDEN", "RUN_FAILED" })
        {
            ScheduleFailure.ForGeneration(code).Should().Be((code, "The report could not be generated."));
        }

        ScheduleFailure.ForGeneration("anything at all, someone@example.org").Should().Be(("RUN_FAILED", "The report could not be generated."));
        ScheduleFailure.ForGeneration(null).Should().Be(("RUN_FAILED", "The report could not be generated."));
        foreach (var (code, reason) in new[] { ScheduleFailure.ForDelivery("MAIL_FAILED"), ScheduleFailure.ForDelivery(null), ScheduleFailure.ForGeneration("FORBIDDEN"), ScheduleFailure.ForGeneration(null) })
        {
            code.Length.Should().BeLessThanOrEqualTo(40);
            reason.Length.Should().BeLessThanOrEqualTo(200);
        }
    }

    // ---------------------------------------------------------------- per-recipient state

    [Fact]
    public async Task EachRecipientShowsSentFailedOrPendingFromTheirLatestDelivery()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId);
        await AddRecipient(scheduleId, "chair@example.org");
        await AddRecipient(scheduleId, "treasurer@example.org");
        _factory.Clock.Set(DueDay);
        _factory.Mailer.FailFor.Add("treasurer@example.org");
        _factory.Mailer.FailMessage = ServerText;

        (await RunDue()).Should().Be(new DueRunResult(1, 0, 1));
        await AddRecipient(scheduleId, "late@example.org");

        var recipients = (await View(reportId, scheduleId)).GetProperty("recipients");
        RecipientState(recipients, "chair@example.org").Should().Be(("sent", DueDay));
        RecipientState(recipients, "treasurer@example.org").Should().Be(("failed", DueDay));
        recipients.EnumerateArray().Single(r => r.GetProperty("email").GetString() == "late@example.org").GetProperty("lastDelivery").ValueKind.Should().Be(JsonValueKind.Null, "never attempted means pending");
        recipients.GetRawText().Should().NotContain("secret.person").And.NotContain("smtp.internal").And.NotContain("550 5.1.1").And.NotContain("unknown user").And.NotContain("\"error\"");
    }

    [Fact]
    public async Task TheLatestDeliveryWinsAfterARetryAndAfterALaterMonth()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId);
        await AddRecipient(scheduleId, "chair@example.org");
        await AddRecipient(scheduleId, "treasurer@example.org");
        _factory.Clock.Set(DueDay);
        _factory.Mailer.FailFor.Add("treasurer@example.org");
        (await RunDue()).Failed.Should().Be(1);

        // the retry sends only to the treasurer, whose failed delivery is now older than a sent one
        _factory.Mailer.FailFor.Clear();
        _factory.Clock.Advance(TimeSpan.FromMinutes(61));
        (await RunDue()).Delivered.Should().Be(1);
        var recipients = (await View(reportId, scheduleId)).GetProperty("recipients");
        RecipientState(recipients, "chair@example.org").Should().Be(("sent", DueDay), "the chair was mailed once, at the first attempt");
        RecipientState(recipients, "treasurer@example.org").Should().Be(("sent", DueDay.AddMinutes(61)));

        // next month the chair's mail fails: the newest delivery is the failed one
        _factory.Clock.Set(DueDay.AddMonths(1));
        _factory.Mailer.FailFor.Add("chair@example.org");
        (await RunDue()).Failed.Should().Be(1);
        recipients = (await View(reportId, scheduleId)).GetProperty("recipients");
        RecipientState(recipients, "chair@example.org").Should().Be(("failed", DueDay.AddMonths(1)));
        RecipientState(recipients, "treasurer@example.org").Should().Be(("sent", DueDay.AddMonths(1)));
    }

    [Fact]
    public async Task ARemovedRecipientIsNotListedAndOtherSchedulesDoNotLeakIn()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var first = await Schedule(reportId);
        var second = await Schedule(reportId, day: 6);
        var gone = await AddRecipient(first, "gone@example.org");
        await AddRecipient(first, "kept@example.org");
        await AddRecipient(second, "other@example.org");
        _factory.Clock.Set(DueDay);
        (await RunDue()).Delivered.Should().Be(2);
        (await Send(HttpMethod.Delete, $"{Route}/report-schedules/{first}/recipients/{gone}", Manager)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var recipients = (await View(reportId, first)).GetProperty("recipients");
        recipients.EnumerateArray().Select(r => r.GetProperty("email").GetString()).Should().Equal("kept@example.org");
        (await View(reportId, second)).GetProperty("recipients")[0].GetProperty("lastDelivery").GetProperty("status").GetString().Should().Be("sent");
    }

    private static (string Status, DateTimeOffset At) RecipientState(JsonElement recipients, string email)
    {
        var delivery = recipients.EnumerateArray().Single(r => r.GetProperty("email").GetString() == email).GetProperty("lastDelivery");
        return (delivery.GetProperty("status").GetString()!, delivery.GetProperty("at").GetDateTimeOffset());
    }

    // ---------------------------------------------------------------- update

    [Fact]
    public async Task UpdatingTheDayTheHourOrTheFormatsChangesOnlyThatValue()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4, formats: ["xlsx", "pdf"]);
        var now = _factory.Clock.GetUtcNow();

        var day = await Patch(scheduleId, new { dayOfMonth = 12 });
        day.StatusCode.Should().Be(HttpStatusCode.OK, await day.Content.ReadAsStringAsync());
        var view = await Json(day);
        view.GetProperty("dayOfMonth").GetInt32().Should().Be(12);
        view.GetProperty("hourUtc").GetInt32().Should().Be(4);
        view.GetProperty("formats").EnumerateArray().Select(f => f.GetString()).Should().Equal("xlsx", "pdf");
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(ReportScheduler.NextRun(now, 12, 4), "not failing, so the next run follows the new day");

        view = await Json(await Patch(scheduleId, new { hourUtc = 23 }));
        view.GetProperty("dayOfMonth").GetInt32().Should().Be(12);
        view.GetProperty("hourUtc").GetInt32().Should().Be(23);
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(ReportScheduler.NextRun(now, 12, 23));

        var before = view.GetProperty("nextRunAt").GetDateTimeOffset();
        view = await Json(await Patch(scheduleId, new { formats = new[] { "CSV", "csv", "Pdf" } }));
        view.GetProperty("formats").EnumerateArray().Select(f => f.GetString()).Should().Equal("csv", "pdf");
        view.GetProperty("dayOfMonth").GetInt32().Should().Be(12);
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(before, "formats alone do not move the next run");

        (await Stored(scheduleId)).Formats.Should().Be("csv,pdf");
        (await View(reportId, scheduleId)).GetProperty("hourUtc").GetInt32().Should().Be(23);
    }

    [Fact]
    public async Task ANullOrMissingValueMeansUnchanged()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4, formats: ["csv"]);

        var view = await Json(await PatchRaw(scheduleId, """{"dayOfMonth": 9, "hourUtc": null, "formats": null}"""));
        view.GetProperty("dayOfMonth").GetInt32().Should().Be(9);
        view.GetProperty("hourUtc").GetInt32().Should().Be(4);
        view.GetProperty("formats").EnumerateArray().Select(f => f.GetString()).Should().Equal("csv");
    }

    [Theory]
    [InlineData("""{"dayOfMonth": 0}""")]
    [InlineData("""{"dayOfMonth": 29}""")]
    [InlineData("""{"hourUtc": 24}""")]
    [InlineData("""{"hourUtc": -1}""")]
    [InlineData("""{"formats": ["doc"]}""")]
    [InlineData("""{"formats": ["csv", null]}""")]
    [InlineData("""{"formats": []}""")]
    [InlineData("""{}""")]
    [InlineData("""{"dayOfMonth": null, "hourUtc": null, "formats": null}""")]
    [InlineData("""{"unknown": 1}""")]
    [InlineData("""{"dayOfMonth": 7, "hourUtc": 24}""")]
    [InlineData("""{"dayOfMonth": 7, "formats": ["doc"]}""")]
    public async Task AnInvalidUpdateIsRefusedAndChangesNothing(string json)
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4, formats: ["xlsx"]);
        var before = await Stored(scheduleId);

        var response = await PatchRaw(scheduleId, json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("VALIDATION_ERROR");
        var after = await Stored(scheduleId);
        (after.DayOfMonth, after.HourUtc, after.Formats, after.NextRunAt).Should().Be((before.DayOfMonth, before.HourUtc, before.Formats, before.NextRunAt));
    }

    [Fact]
    public async Task AnUpdateWithNoBodyIsRefused()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId);

        var response = await Send(HttpMethod.Patch, $"{Route}/report-schedules/{scheduleId}", Manager);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AnUpdateThatChangesNothingReturnsTheScheduleAndWritesNothing()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4, formats: ["xlsx", "pdf"]);
        var before = await Stored(scheduleId);
        _factory.Clock.Set(DueDay);

        var same = await Patch(scheduleId, new { dayOfMonth = 5, hourUtc = 4, formats = new[] { "pdf", "xlsx" } });

        same.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await Stored(scheduleId);
        after.NextRunAt.Should().Be(before.NextRunAt, "a no-op must not recompute the next run");
        after.Formats.Should().Be(before.Formats);
        (await Json(same)).GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(before.NextRunAt);
        (await UpdateAuditCount(scheduleId)).Should().Be(0, "nothing was written, so nothing was audited");
    }

    [Fact]
    public async Task AFailingScheduleKeepsItsPendingRetryAndUsesTheNewWindowAfterTheNextSuccess()
    {
        var (reportId, scheduleId) = await FailingSchedule();
        var retryAt = DueDay.AddMinutes(60);

        var view = await Json(await Patch(scheduleId, new { dayOfMonth = 20, hourUtc = 2 }));
        view.GetProperty("dayOfMonth").GetInt32().Should().Be(20);
        view.GetProperty("hourUtc").GetInt32().Should().Be(2);
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(retryAt, "the month in progress is not dropped");
        view.GetProperty("failureCount").GetInt32().Should().Be(1);

        _factory.Clock.Set(retryAt);
        (await RunDue()).Should().Be(new DueRunResult(1, 1, 0));
        (await SucceededRuns(scheduleId)).Should().Be(1, "a day or hour change does not make the retry generate again");
        var sameMonthSlot = ReportScheduler.NextRun(retryAt, 20, 2);
        var next = (await View(reportId, scheduleId)).GetProperty("nextRunAt").GetDateTimeOffset();
        next.Should().Be(sameMonthSlot.AddMonths(1), "the period was just delivered, so the slot later this month is skipped");
        _factory.Clock.Set(sameMonthSlot.AddHours(1));
        (await RunDue()).Due.Should().Be(0);
        _factory.Mailer.Sent.Should().HaveCount(1, "nothing was mailed again on the new day");
    }

    [Fact]
    public async Task NewFormatsWhileFailingKeepTheRetryOnTheExistingFilesAndNobodyIsMailedTwice()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, formats: ["xlsx", "pdf"]);
        await AddRecipient(scheduleId, "chair@example.org");
        await AddRecipient(scheduleId, "treasurer@example.org");
        _factory.Clock.Set(DueDay);
        _factory.Mailer.FailFor.Add("treasurer@example.org");
        (await RunDue()).Should().Be(new DueRunResult(1, 0, 1));
        _factory.Mailer.Sent.Select(m => m.To).Should().Equal("chair@example.org");
        var retryAt = DueDay.AddMinutes(60);

        (await Patch(scheduleId, new { formats = new[] { "csv" } })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Stored(scheduleId)).FailingSince.Should().NotBeNull("a formats change does not end the failing period");

        // the review's scenario: a day change after the formats change must still keep the pending retry
        var view = await Json(await Patch(scheduleId, new { dayOfMonth = 20 }));
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(retryAt);
        view.GetProperty("formats").EnumerateArray().Select(f => f.GetString()).Should().Equal("csv");
        (await Stored(scheduleId)).FailingSince.Should().NotBeNull();

        _factory.Mailer.FailFor.Clear();
        _factory.Clock.Set(retryAt);
        (await RunDue()).Should().Be(new DueRunResult(1, 1, 0));
        (await SucceededRuns(scheduleId)).Should().Be(1, "no second run was generated for the retry");
        _factory.Mailer.Sent.Select(m => m.To).Should().Equal("chair@example.org", "treasurer@example.org");
        _factory.Mailer.Sent[1].Attachments.Select(a => a.FileName.Split('.').Last()).Should().BeEquivalentTo("xlsx", "pdf");

        // from the next run the new formats apply
        var next = (await Stored(scheduleId)).NextRunAt;
        _factory.Clock.Set(next);
        (await RunDue()).Delivered.Should().Be(1);
        _factory.Mailer.Sent.Skip(2).Should().HaveCount(2).And.OnlyContain(m => m.Attachments.Count == 1 && !m.Attachments[0].FileName.EndsWith(".xlsx", StringComparison.Ordinal) && !m.Attachments[0].FileName.EndsWith(".pdf", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AStoppedScheduleCanBeEditedAndStaysStopped()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId);
        (await Stop(scheduleId)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var response = await Patch(scheduleId, new { dayOfMonth = 15, formats = new[] { "csv" } });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var view = await Json(response);
        view.GetProperty("active").GetBoolean().Should().BeFalse();
        view.GetProperty("dayOfMonth").GetInt32().Should().Be(15);
        _factory.Clock.Set(DueDay);
        (await RunDue()).Due.Should().Be(0);
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("restart")]
    public async Task ChangingAScheduleThatDoesNotExistIsNotFound(string operation)
    {
        var response = await Change(operation, "sch_missing", Manager);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().Contain("NOT_FOUND");
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("restart")]
    public async Task ChangingAScheduleOfAnArchivedReportIsRefused(string operation)
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId);
        (await Send(HttpMethod.Delete, $"{Route}/reports/{reportId}", Manager)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var before = await Stored(scheduleId);

        var response = await Change(operation, scheduleId, Manager);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("ARCHIVED");
        var after = await Stored(scheduleId);
        after.Active.Should().BeFalse("archiving stopped it and a refused restart must not start it");
        (after.Active, after.DayOfMonth, after.HourUtc, after.Formats, after.NextRunAt).Should().Be((before.Active, before.DayOfMonth, before.HourUtc, before.Formats, before.NextRunAt), "a refused change writes nothing");
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("restart")]
    public async Task ChangingAScheduleNeedsTheSameAccessAsCreatingOne(string operation)
    {
        var general = await Save("Impact monthly", "impact-summary");
        var generalSchedule = await Schedule(general);
        var money = await Save("Monthly money", "financial-summary", FinanceManager);
        var moneySchedule = await Schedule(money, permissions: FinanceManager);
        (await Stop(generalSchedule)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Stop(moneySchedule, FinanceManager)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await Change(operation, generalSchedule, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Change(operation, generalSchedule, Viewer)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Change(operation, moneySchedule, Viewer)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Change(operation, moneySchedule, Manager)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a financial report needs finance.view as well");
        (await Stored(moneySchedule)).Active.Should().BeFalse("the refused restart changed nothing");
        (await Change(operation, moneySchedule, FinanceManager)).StatusCode.Should().Be(HttpStatusCode.OK, "reporting.recipients is not needed to change a schedule");
        (await Change(operation, generalSchedule, Manager)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---------------------------------------------------------------- restart

    [Fact]
    public async Task RestartingAStoppedScheduleSetsAFutureRunAndClearsTheFailure()
    {
        var (reportId, scheduleId) = await FailingSchedule();
        (await Stop(scheduleId)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _factory.Clock.Advance(TimeSpan.FromDays(2));
        var now = _factory.Clock.GetUtcNow();

        var response = await Restart(scheduleId);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var view = await Json(response);
        view.GetProperty("active").GetBoolean().Should().BeTrue();
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(ReportScheduler.NextRun(now, 5, 4)).And.BeAfter(now);
        view.GetProperty("failureCount").GetInt32().Should().Be(0);
        view.GetProperty("lastFailureCode").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("lastFailureReason").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("lastAttemptAt").GetDateTimeOffset().Should().Be(DueDay, "restarting is not an attempt");
        (await Stored(scheduleId)).FailingSince.Should().BeNull();
        (await View(reportId, scheduleId)).GetProperty("active").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task RestartingARunningScheduleChangesNothing()
    {
        var (reportId, scheduleId) = await FailingSchedule();
        var before = await Stored(scheduleId);
        _factory.Clock.Advance(TimeSpan.FromMinutes(10));

        var response = await Restart(scheduleId);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await Stored(scheduleId);
        (after.Active, after.NextRunAt, after.FailureCount, after.FailingSince, after.LastFailureCode, after.LastFailureReason, after.LastAttemptAt).Should()
            .Be((before.Active, before.NextRunAt, before.FailureCount, before.FailingSince, before.LastFailureCode, before.LastFailureReason, before.LastAttemptAt));
        (await Json(response)).GetProperty("failureCount").GetInt32().Should().Be(1);
        (await View(reportId, scheduleId)).GetProperty("lastFailureCode").GetString().Should().Be("MAIL_FAILED");
    }

    [Fact]
    public async Task ARestartedScheduleDoesNotFireAtOnceAndDeliversOnItsNextDueTick()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId);
        await AddRecipient(scheduleId, "chair@example.org");
        (await Stop(scheduleId)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _factory.Clock.Set(DueDay);
        (await RunDue()).Due.Should().Be(0, "stopped");

        (await Restart(scheduleId)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RunDue()).Should().Be(new DueRunResult(0, 0, 0), "the old window is not run");
        _factory.Mailer.Sent.Should().BeEmpty();

        var next = (await Stored(scheduleId)).NextRunAt;
        next.Should().BeAfter(DueDay);
        _factory.Clock.Set(next);
        (await RunDue()).Should().Be(new DueRunResult(1, 1, 0));
        _factory.Mailer.Sent.Select(m => m.To).Should().Equal("chair@example.org");
    }

    // ---------------------------------------------------------------- tick versus edit

    [Fact]
    public async Task AnEditMadeDuringATickIsKeptAndTheNextRunUsesTheNewDayAndHour()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(DueDay);
        var edited = false;
        _factory.Mailer.WhileSending = async _ =>
        {
            if (edited)
            {
                return;
            }

            edited = true;
            (await Patch(scheduleId, new { dayOfMonth = 20, hourUtc = 2 })).StatusCode.Should().Be(HttpStatusCode.OK);
        };

        (await RunDue()).Should().Be(new DueRunResult(1, 1, 0));

        edited.Should().BeTrue();
        var view = await View(reportId, scheduleId);
        view.GetProperty("dayOfMonth").GetInt32().Should().Be(20);
        view.GetProperty("hourUtc").GetInt32().Should().Be(2);
        var sameMonthSlot = ReportScheduler.NextRun(DueDay, 20, 2);
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(sameMonthSlot.AddMonths(1), "worked out from the day and hour as edited (this fails without the reload), and not on the new day this month, which would mail the same period again");
        view.GetProperty("lastAttemptAt").GetDateTimeOffset().Should().Be(DueDay, "the tick's own outcome was recorded as well");
        _factory.Clock.Set(sameMonthSlot.AddHours(1));
        (await RunDue()).Due.Should().Be(0);
        _factory.Mailer.Sent.Should().HaveCount(1);
    }

    [Fact]
    public async Task AScheduleStoppedDuringATickStaysStopped()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(DueDay);
        _factory.Mailer.WhileSending = async _ =>
        {
            _factory.Mailer.WhileSending = null;
            (await Stop(scheduleId)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        };

        (await RunDue()).Delivered.Should().Be(1);

        // The tick writes only the columns it changes, so Active staying false is guaranteed by EF as well; what proves the outcome landed on the reloaded row is that
        // the attempt and the next run were recorded while the row stayed stopped.
        var stored = await Stored(scheduleId);
        stored.Active.Should().BeFalse();
        stored.LastAttemptAt.Should().Be(DueDay);
        stored.LastSuccessAt.Should().Be(DueDay);
        stored.NextRunAt.Should().Be(ReportScheduler.NextRun(DueDay, 5, 4));
        (await RunDue()).Due.Should().Be(0);
    }

    [Fact]
    public async Task AnEditMadeDuringAFailingTickIsKeptAndTheFailureIsStillRecorded()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, formats: ["xlsx", "pdf"]);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(DueDay);
        _factory.Mailer.Fail = true;
        _factory.Mailer.WhileSending = async _ =>
        {
            _factory.Mailer.WhileSending = null;
            (await Patch(scheduleId, new { formats = new[] { "csv" }, dayOfMonth = 20 })).StatusCode.Should().Be(HttpStatusCode.OK);
        };

        (await RunDue()).Should().Be(new DueRunResult(1, 0, 1));

        var stored = await Stored(scheduleId);
        stored.DayOfMonth.Should().Be(20, "the edit was not overwritten by the failure");
        stored.Formats.Should().Be("csv");
        stored.FailureCount.Should().Be(1);
        stored.FailingSince.Should().NotBeNull();
        stored.NextRunAt.Should().Be(DueDay.AddMinutes(60));
        stored.LastFailureCode.Should().Be("MAIL_FAILED");
    }

    // ---------------------------------------------------------------- never mail a month twice, skipped schedules, thrown generation

    private static readonly DateTimeOffset March = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AnEditAfterThisMonthsDeliveryDoesNotMailTheSameMonthAgain()
    {
        _factory.Clock.Tick = TimeSpan.FromMilliseconds(7); // a clock that moves, so the time a tick starts differs from the time its run is stamped
        _factory.Clock.Set(March);
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(March.AddDays(6));
        (await RunDue()).Should().Be(new DueRunResult(1, 1, 0));
        (await Stored(scheduleId)).LastDeliveredPeriod.Should().Be("2026-02", "the period the delivery covered is kept on the schedule");
        _factory.Clock.Set(March.AddDays(9));

        var view = await Json(await Patch(scheduleId, new { dayOfMonth = 15 }));

        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 4, 15, 4, 0, 0, TimeSpan.Zero), "March's report was delivered on the 7th, so the 15th of March is skipped");
        _factory.Clock.Set(March.AddDays(16));
        (await RunDue()).Due.Should().Be(0);
        _factory.Mailer.Sent.Should().HaveCount(1);

        // a day that falls in a later month than the delivery is the plain next occurrence
        _factory.Clock.Set(March.AddDays(20));
        view = await Json(await Patch(scheduleId, new { dayOfMonth = 2 }));
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 4, 2, 4, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task AnEditOnAScheduleThatHasNotDeliveredThisMonthGetsTheNextOccurrence()
    {
        _factory.Clock.Set(March.AddDays(9));
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4);

        var view = await Json(await Patch(scheduleId, new { dayOfMonth = 15 }));

        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 3, 15, 4, 0, 0, TimeSpan.Zero), "nothing was delivered this month, so the 15th of March still runs");
    }

    [Fact]
    public async Task RestartingAfterThisMonthsDeliveryWaitsForNextMonthAndOtherwiseTakesTheNextOccurrence()
    {
        _factory.Clock.Tick = TimeSpan.FromMilliseconds(7); // a clock that moves, so the time a tick starts differs from the time its run is stamped
        _factory.Clock.Set(March);
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4);
        var fresh = await Schedule(reportId, day: 20, hour: 4);
        await AddRecipient(scheduleId, "chair@example.org");
        (await Stop(fresh)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _factory.Clock.Set(March.AddDays(6));
        (await RunDue()).Delivered.Should().Be(1);
        (await Stop(scheduleId)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Patch(scheduleId, new { dayOfMonth = 20 })).StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.Clock.Set(March.AddDays(9));

        var restarted = await Json(await Restart(scheduleId));
        var untouched = await Json(await Restart(fresh));

        restarted.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 4, 20, 4, 0, 0, TimeSpan.Zero), "delivered on March 7, so March 20 is skipped");
        untouched.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 3, 20, 4, 0, 0, TimeSpan.Zero), "never delivered, so the next occurrence");
    }

    [Fact]
    public async Task ADueScheduleThatWasStoppedWhileAnotherWasBeingSentIsSkipped()
    {
        _factory.Clock.Set(March);
        var reportId = await Save("Impact monthly", "impact-summary");
        var a = await Schedule(reportId, day: 5, hour: 4);
        var b = await Schedule(reportId, day: 5, hour: 4);
        await AddRecipient(a, "a@example.org");
        await AddRecipient(b, "b@example.org");
        _factory.Clock.Set(March.AddDays(6));
        string? other = null;
        _factory.Mailer.WhileSending = async mail =>
        {
            _factory.Mailer.WhileSending = null;
            other = mail.To == "a@example.org" ? b : a;
            (await Stop(other)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        };

        var result = await RunDue();

        result.Should().Be(new DueRunResult(2, 1, 0), "the stopped schedule is neither delivered nor failed");
        _factory.Mailer.Sent.Should().ContainSingle();
        var skipped = await Stored(other!);
        skipped.LastAttemptAt.Should().BeNull();
        skipped.FailureCount.Should().Be(0);
        using var scope = _factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ReportingDbContext>().ReportRuns.CountAsync(r => r.ScheduleId == other)).Should().Be(0, "nothing was generated for it");
    }

    [Fact]
    public async Task AGenerationThatThrowsIsRecordedAsAFailureAndNotRunAgainBeforeTheRetry()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(DueDay);
        using (var scope = _factory.Services.CreateScope())
        {
            // saving the generated files then throws inside the report build, which makes RunAsync clear the change tracker (and so detach the schedule)
            await scope.ServiceProvider.GetRequiredService<ReportingDbContext>().Database.ExecuteSqlRawAsync("DROP TABLE report_files");
        }

        (await RunDue()).Should().Be(new DueRunResult(1, 0, 1));

        var stored = await Stored(scheduleId);
        stored.FailureCount.Should().Be(1);
        stored.NextRunAt.Should().Be(DueDay.AddMinutes(60));
        stored.LastFailureCode.Should().Be("RUN_FAILED");
        stored.LastFailureReason.Should().Be("The report could not be generated.");
        stored.LastAttemptAt.Should().Be(DueDay);
        stored.FailingSince.Should().Be(DueDay);
        _factory.Mailer.Sent.Should().BeEmpty();

        _factory.Clock.Set(DueDay.AddMinutes(30));
        (await RunDue()).Due.Should().Be(0, "the failure was saved, so the next try waits for the retry time");
    }

    [Fact]
    public void TheListOrderUsesCreationTimeBeforeIdAndRunningBeforeStopped()
    {
        var created = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        static ReportScheduleEntity Make(string id, DateTimeOffset at, bool active = true, int day = 5, int hour = 4) =>
            new() { Id = id, CreatedAt = at, Active = active, DayOfMonth = day, HourUtc = hour };
        var earlyHighId = Make("sch_c", created);
        var earlyLowId = Make("sch_b", created);
        var lateLowId = Make("sch_a", created.AddMinutes(1));
        var stopped = Make("sch_0", created, active: false, day: 1, hour: 0);

        var ordered = ReportScheduler.Order([stopped, lateLowId, earlyHighId, earlyLowId]).Select(s => s.Id);

        ordered.Should().Equal("sch_b", "sch_c", "sch_a", "sch_0");
    }

    // ---------------------------------------------------------------- one period is never mailed twice (the period rule)

    private static DateTimeOffset At(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AnEditToALaterDayWhileFailingDoesNotMailTheSamePeriodAgainAfterTheRetrySucceeds()
    {
        _factory.Clock.Tick = TimeSpan.FromMilliseconds(7); // a clock that moves, so the time a tick starts differs from the time its run is stamped
        _factory.Clock.Set(At(2026, 1, 1));
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(At(2026, 1, 7));
        _factory.Mailer.Fail = true;
        (await RunDue()).Failed.Should().Be(1);
        (await Stored(scheduleId)).LastDeliveredPeriod.Should().BeNull("a failed attempt delivered nothing completely");
        (await Patch(scheduleId, new { dayOfMonth = 20 })).StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.Mailer.Fail = false;

        _factory.Clock.Set(At(2026, 1, 7, 1).AddSeconds(1));
        (await RunDue()).Should().Be(new DueRunResult(1, 1, 0));
        (await Stored(scheduleId)).LastDeliveredPeriod.Should().Be("2025-12");

        (await Stored(scheduleId)).NextRunAt.Should().Be(At(2026, 2, 20, 4), "December was delivered on January 7, so January 20 would mail it again");
        _factory.Clock.Set(At(2026, 1, 20, 5));
        (await RunDue()).Due.Should().Be(0);
        _factory.Mailer.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task AnEditThatLandsDuringTheTickThatDeliversDoesNotMailTheSamePeriodAgain()
    {
        _factory.Clock.Tick = TimeSpan.FromMilliseconds(7); // a clock that moves, so the time a tick starts differs from the time its run is stamped
        _factory.Clock.Set(At(2026, 1, 1));
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(At(2026, 1, 7));
        _factory.Mailer.WhileSending = async _ =>
        {
            _factory.Mailer.WhileSending = null;
            (await Patch(scheduleId, new { dayOfMonth = 20 })).StatusCode.Should().Be(HttpStatusCode.OK);
        };

        (await RunDue()).Should().Be(new DueRunResult(1, 1, 0));

        (await Stored(scheduleId)).NextRunAt.Should().Be(At(2026, 2, 20, 4));
        _factory.Clock.Set(At(2026, 1, 20, 5));
        (await RunDue()).Due.Should().Be(0);
    }

    [Fact]
    public async Task ALateRetryDeliversAnOlderPeriodSoTheSlotLaterThatMonthStillDeliversTheNewerOne()
    {
        _factory.Clock.Tick = TimeSpan.FromMilliseconds(7); // a clock that moves, so the time a tick starts differs from the time its run is stamped
        _factory.Clock.Set(At(2026, 11, 1));
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 25, hour: 4);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(At(2026, 11, 25, 5));
        _factory.Mailer.Fail = true;
        (await RunDue()).Failed.Should().Be(1, "October's files were generated on November 25 and the send failed");
        _factory.Mailer.Fail = false;

        _factory.Clock.Set(At(2026, 12, 2));
        (await RunDue()).Should().Be(new DueRunResult(1, 1, 0));
        _factory.Mailer.Sent.Should().ContainSingle().Which.Subject.Should().Contain("2026-10");
        (await Stored(scheduleId)).NextRunAt.Should().Be(At(2026, 12, 25, 4), "the retry delivered October, so December 25 is still owed November");

        // a later day in December is still the next occurrence, not next month
        _factory.Clock.Set(At(2026, 12, 3));
        var view = await Json(await Patch(scheduleId, new { dayOfMonth = 28 }));
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(At(2026, 12, 28, 4));

        _factory.Clock.Set(At(2026, 12, 28, 5));
        (await RunDue()).Delivered.Should().Be(1);
        _factory.Mailer.Sent.Last().Subject.Should().Contain("2026-11");
    }

    [Fact]
    public async Task RestartingAfterALateRetryStillDeliversTheNewerPeriodThatMonth()
    {
        _factory.Clock.Tick = TimeSpan.FromMilliseconds(7); // a clock that moves, so the time a tick starts differs from the time its run is stamped
        _factory.Clock.Set(At(2026, 11, 1));
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 28, hour: 4);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(At(2026, 11, 28, 5));
        _factory.Mailer.Fail = true;
        (await RunDue()).Failed.Should().Be(1);
        _factory.Mailer.Fail = false;
        _factory.Clock.Set(At(2026, 12, 2));
        (await RunDue()).Delivered.Should().Be(1);
        (await Stop(scheduleId)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _factory.Clock.Set(At(2026, 12, 3));

        var view = await Json(await Restart(scheduleId));

        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(At(2026, 12, 28, 4));
        _factory.Clock.Set(At(2026, 12, 28, 5));
        (await RunDue()).Delivered.Should().Be(1);
        _factory.Mailer.Sent.Last().Subject.Should().Contain("2026-11");
    }

    [Fact]
    public async Task AnEditToAScheduleThatIsDueButHasNotRunYetKeepsItsPendingRun()
    {
        _factory.Clock.Tick = TimeSpan.FromMilliseconds(7); // a clock that moves, so the time a tick starts differs from the time its run is stamped
        _factory.Clock.Set(At(2026, 3, 1));
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4);
        await AddRecipient(scheduleId, "chair@example.org");
        var pending = (await Stored(scheduleId)).NextRunAt;
        _factory.Clock.Set(At(2026, 3, 7));

        var view = await Json(await Patch(scheduleId, new { dayOfMonth = 20 }));

        view.GetProperty("dayOfMonth").GetInt32().Should().Be(20);
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(pending, "the run that was already due is not pushed to next month");
        (await RunDue()).Should().Be(new DueRunResult(1, 1, 0));
        (await Stored(scheduleId)).NextRunAt.Should().Be(At(2026, 4, 20, 4), "February was just delivered, so March 20 is skipped and the new day applies from April");
    }

    [Theory]
    [InlineData("2025-06")]
    [InlineData("2026-02")]
    public async Task AScheduleWhoseParametersFixTheWindowIsNeverShifted(string month)
    {
        _factory.Clock.Tick = TimeSpan.FromMilliseconds(7);
        _factory.Clock.Set(At(2026, 3, 1));
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4, parameters: new { month });
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(At(2026, 3, 7));
        (await RunDue()).Delivered.Should().Be(1);
        (await Stored(scheduleId)).LastDeliveredPeriod.Should().BeNull("the scheduler did not choose the period, so nothing is remembered");
        _factory.Clock.Set(At(2026, 3, 10));

        var view = await Json(await Patch(scheduleId, new { dayOfMonth = 15 }));

        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(At(2026, 3, 15, 4), "its window is fixed, so what it delivers does not depend on the month it runs in, even when the fixed month is the previous one");
    }

    [Fact]
    public async Task AnEditNeverSkipsAMonthThatIsStillPending()
    {
        _factory.Clock.Tick = TimeSpan.FromMilliseconds(7);
        _factory.Clock.Set(At(2026, 11, 1));
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 20, hour: 4);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(At(2026, 11, 20, 5));
        (await RunDue()).Delivered.Should().Be(1);
        _factory.Mailer.Sent.Last().Subject.Should().Contain("2026-10");
        (await Stored(scheduleId)).NextRunAt.Should().Be(At(2026, 12, 20, 4));
        _factory.Clock.Set(At(2026, 12, 10));

        var view = await Json(await Patch(scheduleId, new { dayOfMonth = 5 }));

        view.GetProperty("dayOfMonth").GetInt32().Should().Be(5);
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(At(2026, 12, 20, 4), "moving to January 5 would skip November, so the pending run stays");
        _factory.Clock.Set(At(2026, 12, 20, 5));
        (await RunDue()).Delivered.Should().Be(1);
        _factory.Mailer.Sent.Last().Subject.Should().Contain("2026-11");
        (await Stored(scheduleId)).NextRunAt.Should().Be(At(2027, 1, 5, 4), "the new day applies after the pending run");
    }

    [Fact]
    public async Task AnHourEditOnTheDayOfARunThatIsStillAheadDoesNotPushItToNextMonth()
    {
        _factory.Clock.Tick = TimeSpan.FromMilliseconds(7);
        _factory.Clock.Set(At(2026, 12, 1));
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 10);
        _factory.Clock.Set(At(2026, 12, 5, 8));

        var view = await Json(await Patch(scheduleId, new { hourUtc = 6 }));

        view.GetProperty("hourUtc").GetInt32().Should().Be(6);
        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(At(2026, 12, 5, 10), "6 o'clock has passed today, but moving to January would skip December's run");
    }

    [Fact]
    public async Task AnEditWithinTheSameMonthStillMovesThePendingRun()
    {
        _factory.Clock.Tick = TimeSpan.FromMilliseconds(7);
        _factory.Clock.Set(At(2026, 11, 1));
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 20, hour: 4);
        await AddRecipient(scheduleId, "chair@example.org");
        _factory.Clock.Set(At(2026, 11, 20, 5));
        (await RunDue()).Delivered.Should().Be(1);
        _factory.Clock.Set(At(2026, 12, 10));

        var view = await Json(await Patch(scheduleId, new { dayOfMonth = 25 }));

        view.GetProperty("nextRunAt").GetDateTimeOffset().Should().Be(At(2026, 12, 25, 4));
    }

    [Fact]
    public async Task AGenerationThatThrowsForTheFirstDueScheduleDoesNotStopTheNextOne()
    {
        _factory.Clock.Set(At(2026, 3, 1));
        var reportId = await Save("Impact monthly", "impact-summary");
        var first = await Schedule(reportId, day: 5, hour: 4);
        var second = await Schedule(reportId, day: 6, hour: 4);
        await AddRecipient(first, "first@example.org");
        await AddRecipient(second, "second@example.org");
        _factory.Clock.Set(At(2026, 3, 7));
        using (var scope = _factory.Services.CreateScope())
        {
            // saving the files of the first schedule's runs throws inside the report build, which makes RunAsync clear the change tracker and detach the second schedule
            var sql = "CREATE TRIGGER fail_first BEFORE INSERT ON report_files WHEN (SELECT ScheduleId FROM report_runs WHERE Id = NEW.RunId) = '" + first + "' BEGIN SELECT RAISE(ABORT, 'boom'); END;";
            await scope.ServiceProvider.GetRequiredService<ReportingDbContext>().Database.ExecuteSqlRawAsync(sql);
        }

        (await RunDue()).Should().Be(new DueRunResult(2, 1, 1));

        var failed = await Stored(first);
        (failed.FailureCount, failed.LastFailureCode, failed.NextRunAt).Should().Be((1, "RUN_FAILED", At(2026, 3, 7).AddMinutes(60)));
        var delivered = await Stored(second);
        (delivered.LastAttemptAt, delivered.LastSuccessAt, delivered.FailureCount).Should().Be((At(2026, 3, 7), At(2026, 3, 7), 0));
        _factory.Mailer.Sent.Select(m => m.To).Should().Equal("second@example.org");
    }

    // ---------------------------------------------------------------- audit

    private async Task<int> UpdateAuditCount(string scheduleId)
    {
        var audit = await Json(await Send(HttpMethod.Get, $"{Route}/audit?entity=ReportSchedule&entityId={scheduleId}&action=update", [Permissions.AuditView]));
        return audit.GetProperty("items").GetArrayLength();
    }

    [Fact]
    public async Task AnUpdateAndARestartAreAuditedWithTheActorAndTheValuesTheyChanged()
    {
        var reportId = await Save("Impact monthly", "impact-summary");
        var scheduleId = await Schedule(reportId, day: 5, hour: 4);

        (await Patch(scheduleId, new { dayOfMonth = 9 })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Stop(scheduleId)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Restart(scheduleId)).StatusCode.Should().Be(HttpStatusCode.OK);

        var audit = await Json(await Send(HttpMethod.Get, $"{Route}/audit?entity=ReportSchedule&entityId={scheduleId}&action=update", [Permissions.AuditView]));
        var items = audit.GetProperty("items").EnumerateArray().ToList();
        items.Should().HaveCount(3, "the update, the stop and the restart");
        items.Select(i => i.GetProperty("actorId").GetString()).Should().OnlyContain(a => a == "usr_2");
        items.Should().Contain(i => Changed(i, "dayOfMonth", 5, 9), "the update");
        items.Should().Contain(i => Changed(i, "active", false, true), "the restart");
        items.Should().Contain(i => i.GetProperty("operation").GetString() == $"PATCH {Route}/report-schedules/{scheduleId}");
        items.Should().Contain(i => i.GetProperty("operation").GetString() == $"POST {Route}/report-schedules/{scheduleId}/restart");
    }

    /// <summary>An audit entry records only the columns that changed: true when `column` went from `was` to `now`.</summary>
    private static bool Changed(JsonElement entry, string column, object was, object now) =>
        entry.GetProperty("before").TryGetProperty(column, out var before) && entry.GetProperty("after").TryGetProperty(column, out var after)
        && string.Equals(before.ToString(), was.ToString(), StringComparison.OrdinalIgnoreCase) && string.Equals(after.ToString(), now.ToString(), StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }
}
