using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using KJWebsite.BuildingBlocks.Exports;
using KJWebsite.BuildingBlocks.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportingService.Data;
using ReportingService.Data.Entities;
using ReportingService.Reports;

namespace KJWebsite.IntegrationTests;

/// <summary>Issue #271: file names in any script, the save-time metric check and the creator label of a saved report.</summary>
public sealed class ReportingGapsTests : IDisposable
{
    private const string Route = "/api/v1/admin/reporting";
    private const string Bengali = "বিদ্যালয় পরিদর্শন";
    private const string BengaliStem = "বিদ্যালয়-পরিদর্শন";
    private static readonly string[] Viewer = [Permissions.ReportingView];
    private static readonly string[] Manager = [Permissions.ReportingView, Permissions.ReportingManage];
    private static readonly string[] FinanceManager = [Permissions.ReportingView, Permissions.ReportingManage, Permissions.FinanceView];
    private readonly ReportingApiFactory _factory = new();
    private readonly HttpClient _client;
    private readonly DateOnly _thisMonth;

    public ReportingGapsTests()
    {
        _client = _factory.CreateClient();
        _thisMonth = new DateOnly(_factory.Clock.GetUtcNow().Year, _factory.Clock.GetUtcNow().Month, 1);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportingDbContext>();
        db.AggregatePoints.Add(new AggregatePointEntity { Source = "membership", Metric = "sessions.delivered", Period = _thisMonth.AddMonths(-1), Dimension = Bengali, Value = 10 });
        db.SaveChanges();
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, string[] permissions, object? body = null, string subject = "usr_gaps", IEnumerable<Claim>? claims = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.Issue(permissions, subject: subject, extraClaims: claims));
        return _client.SendAsync(request);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private Task<HttpResponseMessage> Post(object body, string[]? permissions = null, IEnumerable<Claim>? claims = null) =>
        Send(HttpMethod.Post, $"{Route}/reports", permissions ?? Manager, body, claims: claims);

    private Task<HttpResponseMessage> PostMetric(string? metric, string[]? permissions = null) =>
        Post(new { name = "Series", template = "aggregate-series", parameters = new Dictionary<string, string?> { ["metric"] = metric } }, permissions);

    private async Task<string> Save(string name, string template, object? parameters, string[]? permissions = null)
    {
        var response = await Post(new { name, template, parameters }, permissions);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private async Task<JsonElement> Run(string id, object? body = null)
    {
        var response = await Send(HttpMethod.Post, $"{Route}/reports/{id}/runs", Viewer, body);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await Json(response);
    }

    private static JsonElement File(JsonElement run, string format) => run.GetProperty("files").EnumerateArray().Single(f => f.GetProperty("format").GetString() == format);

    /// <summary>The raw Content-Disposition header of a download, exactly as it went over the wire.</summary>
    private async Task<(string Header, byte[] Bytes)> Download(JsonElement run, string format)
    {
        var response = await Send(HttpMethod.Get, File(run, format).GetProperty("url").GetString()!, Viewer);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var header = response.Content.Headers.GetValues("Content-Disposition").Should().ContainSingle().Subject;
        return (header, await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>The file name a browser would use: the `filename*` value, percent-decoded.</summary>
    private static string DecodedName(string header)
    {
        const string marker = "filename*=UTF-8''";
        var start = header.IndexOf(marker, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"the header must carry filename*=UTF-8'': {header}");
        var value = header[(start + marker.Length)..];
        var end = value.IndexOf(';', StringComparison.Ordinal);
        return Uri.UnescapeDataString(end < 0 ? value : value[..end]);
    }

    private string Period(int monthsAgo) => _thisMonth.AddMonths(-monthsAgo).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static string Window(string month)
    {
        var first = DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $"{first:yyyy-MM-dd}-{first.AddMonths(1).AddDays(-1):yyyy-MM-dd}";
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------ file names

    [Fact]
    public async Task ABengaliNamedReportDownloadsAsCsvZipXlsxAndPdfWithTheUnicodeNameInTheRunAndTheHeader()
    {
        var month = Period(1);
        var id = await Save(Bengali + " Q3", "aggregate-series", new { metric = "sessions.delivered", month });
        var run = await Run(id);
        var stem = $"{BengaliStem}-q3-{Window(month)}";

        foreach (var (format, extension) in new[] { ("csv", "zip"), ("xlsx", "xlsx"), ("pdf", "pdf") })
        {
            var fileName = File(run, format).GetProperty("fileName").GetString()!;
            fileName.Should().Be($"{stem}.{extension}", format);
            fileName.Should().NotContain("--", "the old filter turned every Bengali letter into a dash");

            var (header, bytes) = await Download(run, format);
            bytes.Should().NotBeEmpty();
            header.Should().StartWith("attachment");
            DecodedName(header).Should().Be(fileName, $"the {format} header decodes to the stored name");
            header.Should().Contain("filename=", "an ASCII fallback is sent for clients that ignore filename*");
            header.Should().NotContain("\r").And.NotContain("\n");
        }
    }

    [Fact]
    public async Task ALatinNamedReportKeepsItsOldFileNameShape()
    {
        var month = Period(1);
        var run = await Run(await Save("Sessions report", "aggregate-series", new { metric = "sessions.delivered", month }));
        var fileName = File(run, "xlsx").GetProperty("fileName").GetString()!;
        fileName.Should().Be($"sessions-report-{Window(month)}.xlsx");
        var (header, _) = await Download(run, "xlsx");
        header.Should().Contain($"filename={fileName}");
    }

    [Fact]
    public async Task APunctuationOnlyNameFallsBackToReportAndAHostileNameCannotInjectAHeader()
    {
        var month = Period(1);
        var plain = await Run(await Save("!!! ... ???", "impact-summary", new { month }));
        File(plain, "xlsx").GetProperty("fileName").GetString().Should().Be($"report-{Window(month)}.xlsx");

        var hostile = "q\"\r\nSet-Cookie: evil=1\r\nX-Evil: yes; filename=..\\..\\boot.ini";
        var run = await Run(await Save(hostile, "impact-summary", new { month }));
        foreach (var format in new[] { "csv", "xlsx", "pdf" })
        {
            var fileName = File(run, format).GetProperty("fileName").GetString()!;
            fileName.Should().NotContainAny("\r", "\n", "\"", "\\", "/", ":", ";", " ", "=");
            var response = await Send(HttpMethod.Get, File(run, format).GetProperty("url").GetString()!, Viewer);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.Contains("Set-Cookie").Should().BeFalse();
            response.Headers.Contains("X-Evil").Should().BeFalse();
            response.Content.Headers.GetValues("Content-Disposition").Single().Should().NotContain("\r").And.NotContain("\n").And.Contain(fileName);
        }
    }

    [Fact]
    public async Task ALongBengaliNameStaysWithinTheStoredColumnAndTheFileSystemLimits()
    {
        var month = Period(1);
        var name = string.Join(' ', Enumerable.Repeat("শিক্ষার্থী", 12))[..120];
        name.Length.Should().Be(120);
        var run = await Run(await Save(name, "impact-summary", new { month }));
        var fileName = File(run, "xlsx").GetProperty("fileName").GetString()!;
        fileName.Length.Should().BeLessThanOrEqualTo(200, "the column is varchar(200)");
        Encoding.UTF8.GetByteCount(fileName).Should().BeLessThanOrEqualTo(255, "common file systems cap a name at 255 bytes");
        Encoding.UTF8.GetByteCount(fileName[..fileName.IndexOf($"-{Window(month)}", StringComparison.Ordinal)]).Should().BeLessThanOrEqualTo(ReportService.FileStemMaxBytes);
        var (header, _) = await Download(run, "xlsx");
        DecodedName(header).Should().Be(fileName);
    }

    [Fact]
    public async Task AScheduledMailCarriesTheUnicodeFileName()
    {
        var id = await Save(Bengali, "impact-summary", null);
        var schedule = await Json(await Send(HttpMethod.Post, $"{Route}/reports/{id}/schedules", Manager, new { dayOfMonth = 5, hourUtc = 4, formats = new[] { "xlsx", "pdf" } }));
        var scheduleId = schedule.GetProperty("id").GetString()!;
        (await Send(HttpMethod.Post, $"{Route}/report-schedules/{scheduleId}/recipients", Manager, new { email = "chair@example.org" })).StatusCode.Should().Be(HttpStatusCode.Created);
        _factory.Clock.Set(new DateTimeOffset(_thisMonth.Year, _thisMonth.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1).AddDays(6));

        using (var scope = _factory.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<ReportScheduler>().RunDueAsync(CancellationToken.None)).Delivered.Should().Be(1);
        }

        var names = _factory.Mailer.Sent.Single().Attachments.Select(a => a.FileName).ToList();
        names.Should().HaveCount(2).And.OnlyContain(n => n.StartsWith(BengaliStem + "-", StringComparison.Ordinal));
        names.Select(n => n.Split('.').Last()).Should().BeEquivalentTo("xlsx", "pdf");
    }

    [Fact]
    public async Task TheSmtpMailerBuildsAttachmentsWithTheUnicodeNameInTheContentTypeAndTheDisposition()
    {
        var fileName = $"{BengaliStem}-2026-03-01-2026-03-31.xlsx";
        using var attachment = SmtpReportMailer.BuildAttachment(new ReportAttachment(fileName, "application/octet-stream", [1, 2, 3]));
        attachment.NameEncoding.Should().Be(Encoding.UTF8);
        attachment.Name.Should().Be(fileName);
        attachment.ContentDisposition!.FileName.Should().Be(fileName, "the constructor leaves it empty, and without it the Content-Disposition header carries no file name");
        attachment.ContentType.Name.Should().Be(fileName);
        var buffer = new byte[3];
        (await attachment.ContentStream.ReadAsync(buffer)).Should().Be(3);
        buffer.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task AMailWithABengaliAttachmentNameCarriesItInTheContentTypeAndTheDispositionOnTheWire()
    {
        var fileName = $"{BengaliStem}-2026-03-01-2026-03-31.xlsx";
        var pickup = Path.Combine(Path.GetTempPath(), $"kj-mail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pickup);
        try
        {
            using (var message = new System.Net.Mail.MailMessage("reports@example.org", "chair@example.org", "s", "b"))
            {
                message.Attachments.Add(SmtpReportMailer.BuildAttachment(new ReportAttachment(fileName, "application/octet-stream", [1, 2, 3])));
                using var client = new System.Net.Mail.SmtpClient { DeliveryMethod = System.Net.Mail.SmtpDeliveryMethod.SpecifiedPickupDirectory, PickupDirectoryLocation = pickup };
                await client.SendMailAsync(message);
            }

            var eml = await System.IO.File.ReadAllTextAsync(Directory.GetFiles(pickup, "*.eml").Single());
            var unfolded = System.Text.RegularExpressions.Regex.Replace(eml, @"\r?\n[ \t]+", " ");
            var typeName = System.Text.RegularExpressions.Regex.Match(unfolded, @"Content-Type: application/octet-stream;[^\r\n]*?name=""(?<v>[^""]+)""").Groups["v"].Value;
            var dispositionName = System.Text.RegularExpressions.Regex.Match(unfolded, @"Content-Disposition: attachment;[^\r\n]*?filename=""(?<v>[^""]+)""").Groups["v"].Value;
            typeName.Should().NotBeEmpty("the content type carries a name");
            dispositionName.Should().NotBeEmpty("the content disposition carries a file name");
            DecodeWords(typeName).Should().Be(fileName);
            DecodeWords(dispositionName).Should().Be(fileName);
        }
        finally
        {
            Directory.Delete(pickup, true);
        }
    }

    /// <summary>Decodes RFC 2047 encoded words (=?utf-8?B?...?=) joined by spaces.</summary>
    private static string DecodeWords(string value) => string.Concat(System.Text.RegularExpressions.Regex.Matches(value, @"=\?utf-8\?B\?(?<b>[^?]+)\?=", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
        .Select(m => Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups["b"].Value))));

    [Fact]
    public async Task AReportWhoseNameHoldsANoncharacterStillRunsAndDownloadsInEveryFormat()
    {
        var month = Period(1);
        var id = await Save("Impact￾ Q3", "impact-summary", new { month });
        var run = await Run(id);
        run.GetProperty("status").GetString().Should().Be("succeeded");
        foreach (var (format, extension) in new[] { ("csv", "zip"), ("xlsx", "xlsx"), ("pdf", "pdf") })
        {
            File(run, format).GetProperty("fileName").GetString().Should().Be($"impact-q3-{Window(month)}.{extension}");
            (await Download(run, format)).Bytes.Should().NotBeEmpty(format);
        }
    }

    [Fact]
    public async Task ALongCreatorLabelEndingInAnAstralCharacterIsStoredWithoutACutPair()
    {
        var label = new string('n', 253) + "\U0001F600";
        var response = await Post(new { name = "A", template = "impact-summary" }, claims: [new Claim("name", label)]);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var stored = (await Json(response)).GetProperty("createdByName").GetString()!;
        stored.Should().Be(new string('n', 253), "the pair does not fit in 254 characters and is dropped whole");
        string.Concat(stored.EnumerateRunes().Select(r => r.ToString())).Should().Be(stored, "no lone surrogate");
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------ metric check

    [Fact]
    public async Task AnUnknownMetricIsRefusedWithAMessageThatStartsWithMetricAndListsNoNames()
    {
        var response = await PostMetric("no.such.metric");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await Json(response);
        body.GetProperty("error").GetProperty("code").GetString().Should().Be("VALIDATION_ERROR");
        var message = body.GetProperty("detail").GetString()!;
        message.Should().Be("metric 'no.such.metric' is not a known metric key.");
        message.Should().StartWith("metric");
        body.GetProperty("error").GetProperty("message").GetString().Should().Be(message);
        foreach (var known in ReportMetrics.Known)
        {
            (await response.Content.ReadAsStringAsync()).Should().NotContain(known);
        }
    }

    [Fact]
    public async Task ABlankOrMissingMetricIsStillRefusedAsBefore()
    {
        foreach (var metric in new string?[] { null, "", "   " })
        {
            var response = await PostMetric(metric);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await Json(response)).GetProperty("detail").GetString().Should().Be("The aggregate-series template needs a metric parameter.");
        }

        (await Post(new { name = "x", template = "aggregate-series" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task EveryListedMetricIsAcceptedWithoutWarehouseRowsAndFinanceOnesNeedFinanceView()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReportingDbContext>();
            db.AggregatePoints.RemoveRange(db.AggregatePoints);
            await db.SaveChangesAsync();
        }

        foreach (var metric in ReportMetrics.Known)
        {
            var finance = ReportTemplates.IsSensitive(ReportTemplates.AggregateSeries, metric);
            var response = await PostMetric(metric, finance ? FinanceManager : Manager);
            response.StatusCode.Should().Be(HttpStatusCode.Created, $"{metric}: {await response.Content.ReadAsStringAsync()}");
            (await Json(response)).GetProperty("sensitive").GetBoolean().Should().Be(finance, metric);
        }
    }

    [Fact]
    public async Task AKnownFinanceMetricWithoutFinanceViewStillGets403AndAnUnknownOneGets400WithoutLeakingNames()
    {
        var forbidden = await PostMetric("donations.confirmed.amount");
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Json(forbidden)).GetProperty("error").GetProperty("code").GetString().Should().Be("FORBIDDEN");

        var created = await PostMetric("donations.confirmed.amount", FinanceManager);
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        // A finance-prefixed name from a caller without finance.view is a 403 whether or not it exists, so the status never says which finance metrics exist, and the body names none.
        var unknown = await PostMetric("donations.no.such.thing");
        unknown.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the same answer as for a real finance metric");
        var body = await unknown.Content.ReadAsStringAsync();
        foreach (var known in ReportMetrics.Known.Where(k => ReportTemplates.IsSensitive(ReportTemplates.AggregateSeries, k)))
        {
            body.Should().NotContain(known);
        }

        (await PostMetric("  expenses.no.such.thing ")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a spaced finance-prefixed name is still finance");
        (await PostMetric("ledger.donations.net")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PostMetric("donations.no.such.thing", FinanceManager)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "with finance.view an unknown name is simply unknown");
        (await PostMetric("no.such.metric")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "a non-finance unknown name is a 400 for a caller without finance.view");
    }

    [Fact]
    public async Task AMetricThatOnlyTheWarehouseHoldsIsAccepted()
    {
        const string custom = "custom.warehouse.only";
        ReportMetrics.Known.Should().NotContain(custom);
        (await PostMetric(custom)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "not listed and not in the warehouse yet");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReportingDbContext>();
            db.AggregatePoints.Add(new AggregatePointEntity { Source = "membership", Metric = custom, Period = _thisMonth, Dimension = "", Value = 1 });
            await db.SaveChangesAsync();
        }

        (await PostMetric(custom)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task AWarehouseOnlyFinanceLookingMetricIsAcceptedButStillNeedsFinanceView()
    {
        const string custom = "donations.custom.only";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReportingDbContext>();
            db.AggregatePoints.Add(new AggregatePointEntity { Source = "finance", Metric = custom, Period = _thisMonth, Dimension = "", Value = 1 });
            await db.SaveChangesAsync();
        }

        (await PostMetric(custom)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PostMetric(custom, FinanceManager)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task SurroundingSpacesAreTrimmedStoredTrimmedAndTheSensitivityTestUsesTheTrimmedValue()
    {
        var created = await PostMetric("  sessions.delivered \t");
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        (await Json(created)).GetProperty("parameters").GetProperty("metric").GetString().Should().Be("sessions.delivered");
        using (var scope = _factory.Services.CreateScope())
        {
            var stored = await scope.ServiceProvider.GetRequiredService<ReportingDbContext>().ReportDefinitions.SingleAsync();
            stored.ParametersJson.Should().Contain("\"metric\":\"sessions.delivered\"").And.NotContain("  ");
        }

        (await PostMetric("  donations.confirmed.amount ")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a leading space must not hide a finance metric");
        var finance = await PostMetric(" donations.confirmed.amount ", FinanceManager);
        finance.StatusCode.Should().Be(HttpStatusCode.Created);
        var financeBody = await Json(finance);
        financeBody.GetProperty("sensitive").GetBoolean().Should().BeTrue();
        financeBody.GetProperty("parameters").GetProperty("metric").GetString().Should().Be("donations.confirmed.amount");
    }

    [Fact]
    public async Task AWrongCaseMetricIsUnknownBecauseTheDataIsMatchedExactly()
    {
        (await PostMetric("Sessions.Delivered")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PostMetric("DONATIONS.CONFIRMED.AMOUNT", FinanceManager)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AnEchoedMetricIsCappedAndHasNoControlCharacters()
    {
        var response = await PostMetric("bad\u0001name" + new string('x', 200));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var message = (await Json(response)).GetProperty("detail").GetString()!;
        message.Should().StartWith("metric 'badname" + new string('x', 73) + "' ");
        message.Should().NotContain("\u0001").And.NotContain(new string('x', 74));
    }

    [Fact]
    public void AnEchoedMetricDropsAstralFormatCharactersAndNeverCutsAPairAtTheCap()
    {
        ReportMetrics.Echo("x\U000E0041\U000E0042y️\U000E0100z").Should().Be("xyz");
        var capped = ReportMetrics.Echo(new string('a', 79) + "\U0001F600");
        capped.Should().Be(new string('a', 79), "the pair would end at 81 characters");
        ReportMetrics.Echo(new string('a', 78) + "\U0001F600").Should().HaveLength(80);
    }

    [Fact]
    public async Task OtherTemplatesStillIgnoreTheMetricParameter()
    {
        (await Post(new { name = "Impact", template = "impact-summary", parameters = new { metric = "no.such.metric" } })).StatusCode.Should().Be(HttpStatusCode.Created);
        var general = await Post(new { name = "Money", template = "financial-summary", parameters = new { metric = "no.such.metric" } }, FinanceManager);
        general.StatusCode.Should().Be(HttpStatusCode.Created);
        (await Json(general)).GetProperty("parameters").GetProperty("metric").GetString().Should().Be("no.such.metric", "stored as sent, not trimmed or checked");
    }

    [Fact]
    public async Task RunOverridesAreNotCheckedAtThisPoint()
    {
        var id = await Save("Sessions", "aggregate-series", new { metric = "sessions.delivered" });
        var run = await Run(id, new { parameters = new { metric = "no.such.metric" }, formats = new[] { "csv" } });
        run.GetProperty("status").GetString().Should().Be("succeeded");
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------ creator

    [Fact]
    public async Task TheEmailClaimFillsCreatedByNameAndCreatedByStaysTheUserId()
    {
        var response = await Post(new { name = "Impact", template = "impact-summary" }, claims: [new Claim("email", "  admin@example.org ")]);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await Json(response);
        created.GetProperty("createdBy").GetString().Should().Be("usr_gaps");
        created.GetProperty("createdByName").GetString().Should().Be("admin@example.org");
    }

    [Fact]
    public async Task ANameClaimWinsOverTheEmailAndABlankOneFallsBackToIt()
    {
        var named = await Json(await Post(new { name = "A", template = "impact-summary" }, claims: [new Claim("email", "admin@example.org"), new Claim("name", "Rahim Uddin")]));
        named.GetProperty("createdByName").GetString().Should().Be("Rahim Uddin");

        var bengali = await Json(await Post(new { name = "B", template = "impact-summary" }, claims: [new Claim("name", "রহিম উদ্দিন")]));
        bengali.GetProperty("createdByName").GetString().Should().Be("রহিম উদ্দিন");

        var blank = await Json(await Post(new { name = "C", template = "impact-summary" }, claims: [new Claim("email", "admin@example.org"), new Claim("name", "   ")]));
        blank.GetProperty("createdByName").GetString().Should().Be("admin@example.org");
    }

    [Fact]
    public async Task NeitherClaimGivesNullAndALongLabelIsCappedAt254()
    {
        var none = await Json(await Post(new { name = "A", template = "impact-summary" }));
        none.GetProperty("createdBy").GetString().Should().Be("usr_gaps");
        none.GetProperty("createdByName").ValueKind.Should().Be(JsonValueKind.Null);

        var capped = await Json(await Post(new { name = "B", template = "impact-summary" }, claims: [new Claim("name", new string('n', 400))]));
        capped.GetProperty("createdByName").GetString().Should().HaveLength(254);
    }

    [Fact]
    public async Task ListAndGetCarryTheCreatorLabelAndOlderReportsReturnNull()
    {
        var created = await Json(await Post(new { name = "Impact", template = "impact-summary" }, claims: [new Claim("email", "admin@example.org")]));
        var id = created.GetProperty("id").GetString()!;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReportingDbContext>();
            db.ReportDefinitions.Add(new ReportDefinitionEntity { Id = "rpt_old", Name = "Old", Template = "impact-summary", CreatedBy = "usr_old", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var one = await Json(await Send(HttpMethod.Get, $"{Route}/reports/{id}", Viewer));
        one.GetProperty("createdByName").GetString().Should().Be("admin@example.org");
        var items = (await Json(await Send(HttpMethod.Get, $"{Route}/reports", Viewer))).GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetString()!);
        items[id].GetProperty("createdByName").GetString().Should().Be("admin@example.org");
        items["rpt_old"].GetProperty("createdBy").GetString().Should().Be("usr_old");
        items["rpt_old"].GetProperty("createdByName").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task TheAuditEntryOfAReportCreateHasNoCreatorLabelAndTheSameFieldsAsBefore()
    {
        var created = await Json(await Post(new { name = "Impact", template = "impact-summary" }, claims: [new Claim("email", "admin@example.org"), new Claim("name", "Rahim Uddin")]));
        var id = created.GetProperty("id").GetString()!;
        var audit = await Send(HttpMethod.Get, $"{Route}/audit?entity=ReportDefinition&entityId={id}&action=create", [Permissions.AuditView]);
        var raw = await audit.Content.ReadAsStringAsync();
        var entry = (await Json(audit)).GetProperty("items").EnumerateArray().Single();

        entry.GetProperty("actorId").GetString().Should().Be("usr_gaps", "the actor is still the user id of the request");
        entry.GetProperty("actorEmail").GetString().Should().Be("admin@example.org", "the actor email is still the email claim, not the name claim");
        var after = entry.GetProperty("after");
        after.EnumerateObject().Select(p => p.Name).Should().NotContain("createdByName");
        after.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["id", "archivedAt", "createdAt", "createdBy", "name", "parametersJson", "sensitive", "template"], "exactly the fields the entry had before the column existed");
        after.GetProperty("createdBy").GetString().Should().Be("usr_gaps");
        raw.Should().NotContain("Rahim Uddin", "the label stays out of the audit values");
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }
}
