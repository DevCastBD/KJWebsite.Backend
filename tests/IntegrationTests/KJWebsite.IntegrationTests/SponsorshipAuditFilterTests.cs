using System.Text.Json;
using FluentAssertions;
using KJWebsite.BuildingBlocks.Auditing;
using KJWebsite.BuildingBlocks.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SponsorshipService.Data;
using SponsorshipService.Students;

namespace KJWebsite.IntegrationTests;

/// <summary>The `studentId` and `donorId` filters of the Sponsorship audit log (#245). Shares the factory and helpers of the link tests.</summary>
public sealed partial class SponsorshipLinkTests
{
    private const string AuditPath = Base + "/audit";

    [Fact]
    public async Task ConsentEventsAreFoundByStudentIdAndAnotherStudentsAreLeftOut()
    {
        var first = await Consented();
        var second = await Consented();
        await Withdraw(first);

        var consents = await AuditItems($"entity=Consent&studentId={first}");
        consents.Should().HaveCount(2);
        consents.Should().OnlyContain(e => e.GetProperty("entityId").GetString() == "new");
        consents.Should().OnlyContain(e => e.GetProperty("after").GetProperty("studentId").GetString() == first);
        (await AuditItems($"entity=Consent&studentId={second}")).Should().ContainSingle();
        (await AuditItems("entity=Consent&entityId=new")).Should().HaveCount(3);
    }

    [Fact]
    public async Task LinkCreateNoticeUpdateAndUnlinkAreFoundByDonorIdAndByStudentId()
    {
        var id = await Consented();
        var other = await Consented();
        var linkId = await CreatedLink(id);
        var otherLink = await CreatedLink(other, "dnr_y");
        using var ended = await Unlink(id);
        await Status(ended, 200);

        foreach (var query in new[] { $"donorId={DonorId}", $"studentId={id}" })
        {
            var links = await AuditItems($"{query}&entity=Link");
            links.Should().OnlyContain(e => e.GetProperty("entityId").GetString() == linkId);
            links.Select(e => e.GetProperty("action").GetString()).Should().Contain(["create", "update"]);
            links.Count(e => e.GetProperty("action").GetString() == "update").Should().BeGreaterThanOrEqualTo(2, "the notice status change and the unlink");
            links.Any(e => HasProperty(e, "noticeStatus") && !HasProperty(e, "studentId")).Should().BeTrue("a notice update carries no studentId");
            links.Any(e => e.GetProperty("after").TryGetProperty("endType", out var t) && t.GetString() == "ended").Should().BeTrue("the unlink event");
            (await AuditItems($"{query}&entity=FrozenCopy")).Should().ContainSingle().Which.GetProperty("entityId").GetString().Should().Be(linkId);
            (await AuditItems(query)).Should().NotContain(e => e.GetProperty("entityId").GetString() == otherLink);
        }

        (await AuditItems("donorId=dnr_y&entity=Link")).Should().OnlyContain(e => e.GetProperty("entityId").GetString() == otherLink);
        (await AuditItems($"studentId={other}&entity=Link")).Should().OnlyContain(e => e.GetProperty("entityId").GetString() == otherLink);
    }

    [Fact]
    public async Task StudentCreateUpdateAndReadEventsAreFoundByStudentId()
    {
        var id = await Create();
        var other = await Create();
        await Edit(id, new { school = "New School" });
        (await Send(HttpMethod.Get, $"{Base}/students/{id}", Staff)).Dispose();

        var events = await AuditItems($"studentId={id}&entity=Student");
        events.Select(e => e.GetProperty("action").GetString()).Distinct().Should().BeEquivalentTo(["create", "update", "read"]);
        events.Should().OnlyContain(e => e.GetProperty("entityId").GetString() == id);
        (await AuditItems($"studentId={other}&entity=Student")).Should().ContainSingle().Which.GetProperty("action").GetString().Should().Be("create");
    }

    [Fact]
    public async Task TheFiltersCombineWithActionEntityAndTheCursor()
    {
        var id = await Consented();
        await CreatedLink(id);

        (await AuditItems($"studentId={id}&action=read")).Should().BeEmpty();
        (await AuditItems($"studentId={id}&action=create&entity=Consent")).Should().ContainSingle();
        (await AuditItems($"studentId={id}&donorId={DonorId}&entity=Link")).Should().NotBeEmpty();
        (await AuditItems($"studentId={id}&donorId=dnr_y")).Should().NotContain(e => e.GetProperty("entity").GetString() == "Link");

        var all = await AuditItems($"studentId={id}&limit=100");
        all.Count.Should().BeGreaterThan(3);
        var seen = new List<long>();
        string? cursor = null;
        do
        {
            using var response = await Send(HttpMethod.Get, $"{AuditPath}?studentId={id}&limit=2" + (cursor is null ? "" : $"&cursor={cursor}"), Staff);
            await Status(response, 200);
            var page = await Json(response);
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()));
            cursor = page.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        }
        while (cursor is not null);
        seen.Should().Equal(all.Select(e => e.GetProperty("id").GetInt64()));
    }

    [Fact]
    public async Task AnIdIsNeverMatchedAsThePrefixOfALongerId()
    {
        await Seed(Row("Consent", "new", after: """{"studentId":"stu_1","granted":true}"""), Row("Consent", "new", after: """{"studentId":"stu_10","granted":true}"""),
            Row("Link", "lnk_a", after: """{"donorId":"dnr_1","studentId":"stu_1"}"""), Row("Link", "lnk_b", after: """{"donorId":"dnr_10","studentId":"stu_10"}"""),
            Row("Link", "lnk_c", before: """{"donorId":"dnr_1"}"""));

        (await AuditItems("studentId=stu_1")).Select(e => e.GetProperty("entityId").GetString()).Should().BeEquivalentTo(["new", "lnk_a"]);
        (await AuditItems("studentId=stu_10")).Select(e => e.GetProperty("entityId").GetString()).Should().BeEquivalentTo(["new", "lnk_b"]);
        (await AuditItems("donorId=dnr_1")).Select(e => e.GetProperty("entityId").GetString()).Should().BeEquivalentTo(["lnk_a", "lnk_c"]);
        (await AuditItems("donorId=dnr_10")).Select(e => e.GetProperty("entityId").GetString()).Should().BeEquivalentTo(["lnk_b"]);
    }

    [Fact]
    public async Task AValueInsideAnotherStringCannotImitateTheId()
    {
        await Seed(Row("Student", "stu_x", after: JsonSerializer.Serialize(new { note = "\"studentId\":\"stu_1\"", other = "\"donorId\":\"dnr_1\"" })),
            Row("Student", "stu_y", after: """{"xstudentId":"stu_1","xdonorId":"dnr_1"}"""));

        (await AuditItems("studentId=stu_1")).Should().BeEmpty();
        (await AuditItems("donorId=dnr_1")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("stu_%")]
    [InlineData("%25")]
    [InlineData("\\")]
    [InlineData("\\\\")]
    [InlineData("\"")]
    [InlineData("'")]
    [InlineData("' OR '1'='1")]
    [InlineData("[a-z]")]
    [InlineData("]")]
    [InlineData("[")]
    [InlineData("*")]
    [InlineData("stu_\\")]
    [InlineData("\"studentId\":\"")]
    [InlineData("studentId")]
    public async Task WildcardAndHostileInputMatchesNothing(string value)
    {
        var id = await Consented();
        await CreatedLink(id);
        (await AuditItems("limit=100")).Should().NotBeEmpty();
        var encoded = Uri.EscapeDataString(value);

        (await AuditItems($"studentId={encoded}")).Should().BeEmpty();
        (await AuditItems($"donorId={encoded}")).Should().BeEmpty();
    }

    [Fact]
    public async Task AnUnknownStudentOrDonorGivesAnEmptyPage()
    {
        var id = await Consented();
        await CreatedLink(id);

        using var response = await Send(HttpMethod.Get, $"{AuditPath}?studentId=stu_nobody&donorId=dnr_nobody", Staff);
        await Status(response, 200);
        var page = await Json(response);
        page.GetProperty("items").GetArrayLength().Should().Be(0);
        page.TryGetProperty("nextCursor", out _).Should().BeFalse();
        (await AuditItems("donorId=dnr_nobody")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("studentId=")]
    [InlineData("studentId=%20%20")]
    [InlineData("donorId=")]
    [InlineData("donorId=%20")]
    public async Task ABlankValueIsIgnored(string query)
    {
        var id = await Consented();
        await CreatedLink(id);
        var unfiltered = await AuditItems("limit=100");

        (await AuditItems($"{query}&limit=100")).Should().HaveCount(unfiltered.Count);
    }

    [Fact]
    public async Task TheValueIsTrimmed()
    {
        var id = await Consented();
        (await AuditItems($"studentId=%20{id}%20&entity=Consent")).Should().ContainSingle();
    }

    [Theory]
    [InlineData("studentId")]
    [InlineData("donorId")]
    public async Task AValueOverTwoHundredCharactersIsRefusedAndTwoHundredIsAllowed(string name)
    {
        using var tooLong = await Send(HttpMethod.Get, $"{AuditPath}?{name}={new string('a', 201)}", Staff);
        await Status(tooLong, 400);
        (await tooLong.Content.ReadAsStringAsync()).Should().Contain("VALIDATION_ERROR").And.Contain(name);

        (await AuditItems($"{name}={new string('a', 200)}")).Should().BeEmpty();
        (await AuditItems($"{name}=%20{new string('a', 200)}%20")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("studentId=stu_x")]
    [InlineData("donorId=dnr_x")]
    [InlineData("studentId=stu_x&donorId=dnr_x")]
    public async Task TheFiltersStillNeedTheAuditKey(string query)
    {
        var viewer = TestTokens.Issue([Permissions.SponsorshipView, Permissions.SponsorshipStudentManage, Permissions.SponsorshipLinkManage]);
        foreach (var (token, status) in new[] { ((string?)null, 401), (viewer, 403), (NoKeys, 403), (Donor, 403) })
        {
            using var response = await Send(HttpMethod.Get, $"{AuditPath}?{query}", token);
            await Status(response, status);
        }
    }

    [Fact]
    public async Task TheFiltersAreDocumentedAsQueryParameters()
    {
        using var response = await Send(HttpMethod.Get, "/openapi/v1.json", null);
        ((int)response.StatusCode).Should().Be(200, "the document is served in Development");

        var operation = (await Json(response)).GetProperty("paths").GetProperty(AuditPath).GetProperty("get");
        var parameters = operation.GetProperty("parameters").EnumerateArray().ToList();
        foreach (var name in new[] { "studentId", "donorId" })
        {
            var parameter = parameters.Should().ContainSingle(p => p.GetProperty("name").GetString() == name).Subject;
            parameter.GetProperty("in").GetString().Should().Be("query");
            parameter.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
            parameter.GetProperty("schema").GetProperty("maxLength").GetInt32().Should().Be(200);
            (!parameter.TryGetProperty("required", out var required) || !required.GetBoolean()).Should().BeTrue();
        }
    }

    [RequiresPostgresFact]
    public async Task TheFiltersMatchLiterallyOnPostgreSql()
    {
        var database = await TestPostgres.CreateUniqueDatabaseAsync("sponsorship_audit");
        try
        {
            var options = new DbContextOptionsBuilder<SponsorshipDbContext>()
                .UseNpgsql(TestPostgres.ConnectionStringFor(database), n => n.MigrationsHistoryTable("__EFMigrationsHistory", "sponsorship")).Options;
            await using var db = new SponsorshipDbContext(options);
            await db.Database.MigrateAsync();
            db.Set<StudentEntity>().Add(new() { Id = "stu_pg", PreferredName = "Pg", NameProtected = "private", DateOfBirthProtected = "private", GuardianNameProtected = "private" });
            db.Set<LinkEntity>().Add(new() { Id = "lnk_pg", DonorId = "dnr_pg", StudentId = "stu_pg", CreatedBy = "usr_test", StartDate = new(2026, 1, 1) });
            db.Set<AuditEvent>().AddRange(Row("Consent", "new", after: """{"studentId":"stu_pg","granted":true}"""), Row("Consent", "new", after: """{"studentId":"stu_pg1"}"""),
                Row("Link", "lnk_pg", before: """{"noticeStatus":"pending"}""", after: """{"noticeStatus":"queued"}"""), Row("Student", "stu_pg"), Row("Student", "stu_other", after: """{"note":"stu_pg"}"""));
            await db.SaveChangesAsync();

            var student = SponsorshipAuditFilters.All.Single(f => f.Name == "studentId");
            var donor = SponsorshipAuditFilters.All.Single(f => f.Name == "donorId");
            (await student.Apply(db, db.Set<AuditEvent>(), "stu_pg").CountAsync()).Should().Be(3);
            (await donor.Apply(db, db.Set<AuditEvent>(), "dnr_pg").CountAsync()).Should().Be(1);
            foreach (var hostile in new[] { "%", "_", "stu_%", "\\", "'", "\"", "[a-z]", "' OR '1'='1" })
            {
                (await student.Apply(db, db.Set<AuditEvent>(), hostile).CountAsync()).Should().Be(0, hostile);
                (await donor.Apply(db, db.Set<AuditEvent>(), hostile).CountAsync()).Should().Be(0, hostile);
            }
        }
        finally { await TestPostgres.DropDatabaseAsync(database); }
    }

    private static bool HasProperty(JsonElement e, string name) => e.GetProperty("after").ValueKind == JsonValueKind.Object && e.GetProperty("after").TryGetProperty(name, out _);

    private async Task<List<JsonElement>> AuditItems(string query) => await Items($"{AuditPath}?{query}", Staff);

    private static AuditEvent Row(string entity, string entityId, string? before = null, string? after = null) => new()
    {
        At = DateTime.UtcNow,
        Service = "sponsorship",
        ActorId = "usr_test",
        Action = before is null ? "create" : after is null ? "delete" : "update",
        Entity = entity,
        EntityId = entityId,
        Before = before,
        After = after
    };

    [Fact]
    public async Task TheMatchIsCaseSensitiveAndRepeatedValuesNeverWidenIt()
    {
        var first = await Consented();
        var second = await Consented();

        (await AuditItems($"studentId={first}")).Should().NotBeEmpty();
        (await AuditItems($"studentId={first.ToUpperInvariant()}")).Should().BeEmpty();
        (await AuditItems($"studentId={first}&studentId={second}")).Should().BeEmpty();
    }

    [Fact]
    public async Task AnEventThatOnlyHoldsTheIdInItsBeforeValuesOrBelongsToAFrozenCopyIsFound()
    {
        var id = await Consented();
        var linkId = await CreatedLink(id);
        var before = Row("Consent", "new", before: $$"""{"studentId":"{{id}}","granted":true}""");
        before.RequestId = "seed-before";
        var frozen = Row("FrozenCopy", linkId, before: """{"version":1}""", after: """{"version":2}""");
        frozen.RequestId = "seed-frozen";
        await Seed(before, frozen);

        (await AuditItems($"studentId={id}&requestId=seed-before")).Should().ContainSingle("the id sits only in before");
        (await AuditItems($"studentId={id}&requestId=seed-frozen")).Should().ContainSingle("a frozen copy of the student's link");
        (await AuditItems($"donorId={DonorId}&requestId=seed-frozen")).Should().ContainSingle("a frozen copy of the donor's link");
        (await AuditItems($"donorId={DonorId}&requestId=seed-before")).Should().BeEmpty();
        (await AuditItems("studentId=stu_nobody&requestId=seed-before")).Should().BeEmpty();
    }

    private async Task Seed(params AuditEvent[] rows)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SponsorshipDbContext>();
        db.Set<AuditEvent>().AddRange(rows);
        await db.SaveChangesAsync();
    }
}
