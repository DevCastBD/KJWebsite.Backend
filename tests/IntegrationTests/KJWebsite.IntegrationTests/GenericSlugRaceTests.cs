using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ContentService;
using ContentService.Data;
using ContentService.Data.Entities;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace KJWebsite.IntegrationTests;

/// <summary>
/// #269: a lost slug race on a generic create, a generic rename or a tag create answers 409 (SLUG_TAKEN, or TAG_NAME_TAKEN for a tag name) instead of 500,
/// with the same text as the pre-check. Every race is made deterministic by an interceptor that commits the competing row from a second connection
/// right before the real save; any other database failure must still surface as an error and store nothing. The Postgres twins run when KJ_TEST_POSTGRES is set.
/// </summary>
public sealed class GenericSlugRaceTests : IDisposable
{
    private const string Admin = "/api/v1/admin/content";
    private const string RaceSlug = "race-target";
    private const string OldSlug = "rename-me";
    private const string NewSlug = "rename-target";
    private readonly ContentApiFactory _factory = new();
    private readonly HttpClient _client;

    public GenericSlugRaceTests() => _client = _factory.CreateClient();

    /// <summary>The route segment and the type of every generic content type (projects and news have their own race tests).</summary>
    public static IEnumerable<object[]> Kinds =>
    [
        ["pages", "page"],
        ["faqs", "faq"],
        ["team-members", "team-member"],
        ["testimonials", "testimonial"],
        ["partners", "partner"],
        ["press", "press"],
        ["events", "event"],
        ["success-stories", "success-story"]
    ];

    /// <summary>The rename route takes every content type, projects and news included (they have their own create endpoints but share RenameAsync).</summary>
    public static IEnumerable<object[]> RenameKinds => [.. Kinds, ["projects", "project"], ["news", "news"]];

    private static IEnumerable<(string Segment, string Type)> KindList => Kinds.Select(k => ((string)k[0], (string)k[1]));

    private static IEnumerable<(string Segment, string Type)> RenameKindList => RenameKinds.Select(k => ((string)k[0], (string)k[1]));

    // ---- generic create

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task TheLoserOfAGenericCreateRaceAnswersSlugTakenAndTheCompetitorSurvives(string segment, string type) =>
        await AssertCreateRaceAsync(_factory, SqliteCompetitor(_factory), segment, type);

    [RequiresPostgresFact]
    public async Task OnPostgresTheLoserOfAGenericCreateRaceAnswersSlugTakenAndTheCompetitorSurvives() =>
        await OnPostgresAsync(async (factory, competitor) =>
        {
            foreach (var (segment, type) in KindList)
            {
                await AssertCreateRaceAsync(factory, competitor, segment, type);
            }
        });

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ADatabaseFailureOnAGenericCreateIsNotAnsweredAsASlugConflict(string segment, string type) =>
        await AssertCreateFailureAsync(_factory, segment, type);

    [RequiresPostgresFact]
    public async Task OnPostgresADatabaseFailureOnAGenericCreateIsNotAnsweredAsASlugConflict() =>
        await OnPostgresAsync(async (factory, _) =>
        {
            foreach (var (segment, type) in KindList)
            {
                await AssertCreateFailureAsync(factory, segment, type);
            }
        });

    // ---- generic rename

    [Theory]
    [MemberData(nameof(RenameKinds))]
    public async Task TheLoserOfARenameRaceAnswersSlugTakenKeepsItsOldSlugAndLeavesNoRedirect(string segment, string type) =>
        await AssertRenameRaceAsync(_factory, SqliteCompetitor(_factory), segment, type);

    [RequiresPostgresFact]
    public async Task OnPostgresTheLoserOfARenameRaceAnswersSlugTakenKeepsItsOldSlugAndLeavesNoRedirect() =>
        await OnPostgresAsync(async (factory, competitor) =>
        {
            foreach (var (segment, type) in RenameKindList)
            {
                await AssertRenameRaceAsync(factory, competitor, segment, type);
            }
        });

    /// <summary>
    /// EF Core normally wraps each save inside a user transaction in a savepoint, so a failed save leaves that transaction usable. With the savepoints off, the
    /// failed save aborts the PostgreSQL transaction for good ("current transaction is aborted"), and only a rename that rolls back before it looks the slug up still answers 409.
    /// </summary>
    [RequiresPostgresFact]
    public async Task OnPostgresARenameRaceIsStillAnsweredWhenTheFailedSaveAbortsTheTransaction() =>
        await OnPostgresAsync((factory, competitor) => AssertRenameRaceAsync(factory, competitor, "pages", "page", withoutSavepoints: true));

    [Theory]
    [MemberData(nameof(RenameKinds))]
    public async Task ADatabaseFailureOnARenameIsNotAnsweredAsASlugConflictAndChangesNothing(string segment, string type) =>
        await AssertRenameFailureAsync(_factory, segment, type);

    [RequiresPostgresFact]
    public async Task OnPostgresADatabaseFailureOnARenameIsNotAnsweredAsASlugConflictAndChangesNothing() =>
        await OnPostgresAsync(async (factory, _) =>
        {
            foreach (var (segment, type) in RenameKindList)
            {
                await AssertRenameFailureAsync(factory, segment, type);
            }
        });

    /// <summary>A repeated rename whose first request already committed: the item itself holds the new slug when the second save fails on some other constraint. That is not a slug conflict.</summary>
    [Fact]
    public async Task ARenameFailingWhileTheItemItselfHoldsTheNewSlugIsNotAnsweredAsASlugConflict() =>
        await AssertSelfHeldRenameFailureAsync(_factory, SqliteCompetitor(_factory));

    [RequiresPostgresFact]
    public async Task OnPostgresARenameFailingWhileTheItemItselfHoldsTheNewSlugIsNotAnsweredAsASlugConflict() =>
        await OnPostgresAsync(AssertSelfHeldRenameFailureAsync);

    [Fact]
    public async Task TheRenamePreCheckAndTheRenameRaceShareOneText()
    {
        var expected = $"The slug '{NewSlug}' is already used (a deleted item keeps its slug reserved).";
        (await SendVia(_client, HttpMethod.Post, $"{Admin}/pages", Draft(OldSlug, "Old"))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await SendVia(_client, HttpMethod.Post, $"{Admin}/pages", Draft(NewSlug, "Taken"))).StatusCode.Should().Be(HttpStatusCode.Created);

        using var refused = await SendVia(_client, HttpMethod.Post, $"{Admin}/items/page/{OldSlug}/rename", new { newSlug = NewSlug });

        await AssertConflictAsync(refused, "SLUG_TAKEN", expected);
        SlugConflict.RenameRefusal<object>(NewSlug).Error.Should().Be(expected, "the race answer is built from the same helper as the pre-check");
    }

    // ---- tag create

    [Fact]
    public async Task TheLoserOfATagSlugRaceAnswersSlugTakenAndTheCompetitorSurvives() =>
        await AssertTagSlugRaceAsync(_factory, SqliteCompetitor(_factory));

    [RequiresPostgresFact]
    public async Task OnPostgresTheLoserOfATagSlugRaceAnswersSlugTakenAndTheCompetitorSurvives() =>
        await OnPostgresAsync(AssertTagSlugRaceAsync);

    [Fact]
    public async Task TheLoserOfATagNameRaceAnswersTagNameTakenNamingTheOwnerAndTheCompetitorSurvives() =>
        await AssertTagNameRaceAsync(_factory, SqliteCompetitor(_factory));

    [RequiresPostgresFact]
    public async Task OnPostgresTheLoserOfATagNameRaceAnswersTagNameTakenNamingTheOwnerAndTheCompetitorSurvives() =>
        await OnPostgresAsync(AssertTagNameRaceAsync);

    [Fact]
    public async Task TheLoserOfATagRaceOnItsLaterNameAnswersTagNameTakenNamingTheOwner() =>
        await AssertTagLaterNameRaceAsync(_factory, SqliteCompetitor(_factory));

    [RequiresPostgresFact]
    public async Task OnPostgresTheLoserOfATagRaceOnItsLaterNameAnswersTagNameTakenNamingTheOwner() =>
        await OnPostgresAsync(AssertTagLaterNameRaceAsync);

    [Fact]
    public async Task ADatabaseFailureOnATagCreateIsNotAnsweredAsAConflict() =>
        await AssertTagFailureAsync(_factory);

    [RequiresPostgresFact]
    public async Task OnPostgresADatabaseFailureOnATagCreateIsNotAnsweredAsAConflict() =>
        await OnPostgresAsync((factory, _) => AssertTagFailureAsync(factory));

    // ---- real concurrency (smoke tests: the requests may serialize, so the deterministic tests above are the proof)

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ParallelGenericCreatesOfOneNewSlugSmokeTestGivesOneCreatedAndOneSlugTaken(string segment, string type)
    {
        for (var round = 0; round < 5; round++)
        {
            var slug = $"race-{round}";
            var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => SendVia(_client, HttpMethod.Post, $"{Admin}/{segment}", Draft(slug, $"Racer {i}"))));
            try
            {
                responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.Created, HttpStatusCode.Conflict], $"{type} round {round}: exactly one wins and nobody answers 500");
                await AssertConflictAsync(responses.Single(r => r.StatusCode == HttpStatusCode.Conflict), "SLUG_TAKEN", null, slug);
            }
            finally
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }
            }

            using var scope = _factory.Services.CreateScope();
            (await scope.ServiceProvider.GetRequiredService<ContentDbContext>().Items.AsNoTracking().CountAsync(i => i.Type == type && i.Slug == slug)).Should().Be(1, "one row exists");
        }
    }

    [Fact]
    public async Task ParallelTagCreatesOfOneNewSlugSmokeTestGivesOneCreatedAndOneSlugTaken()
    {
        for (var round = 0; round < 5; round++)
        {
            var slug = $"race-tag-{round}";
            var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => SendVia(_client, HttpMethod.Post, $"{Admin}/tags", new { slug, names = new { en = $"Racer {round} {i}" } })));
            try
            {
                responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.Created, HttpStatusCode.Conflict], $"round {round}: exactly one wins and nobody answers 500");
                await AssertConflictAsync(responses.Single(r => r.StatusCode == HttpStatusCode.Conflict), "SLUG_TAKEN", $"Tag '{slug}' already exists.");
            }
            finally
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }
            }

            using var scope = _factory.Services.CreateScope();
            (await scope.ServiceProvider.GetRequiredService<ContentDbContext>().Tags.AsNoTracking().CountAsync(t => t.Slug == slug)).Should().Be(1, "one row exists");
        }
    }

    [Fact]
    public async Task ParallelTagCreatesOfOneNewNameSmokeTestGivesOneCreatedAndOneTagNameTaken()
    {
        for (var round = 0; round < 5; round++)
        {
            var name = $"Shared name {round}";
            var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => SendVia(_client, HttpMethod.Post, $"{Admin}/tags", new { slug = $"name-race-{round}-{i}", names = new { en = name } })));
            try
            {
                responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.Created, HttpStatusCode.Conflict], $"round {round}: exactly one wins and nobody answers 500");
                using var body = JsonDocument.Parse(await responses.Single(r => r.StatusCode == HttpStatusCode.Conflict).Content.ReadAsStringAsync());
                body.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("TAG_NAME_TAKEN");
            }
            finally
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }
            }

            using var scope = _factory.Services.CreateScope();
            (await scope.ServiceProvider.GetRequiredService<ContentDbContext>().TagNames.AsNoTracking().CountAsync(n => n.Lang == "en" && n.Name == name)).Should().Be(1, "one row holds the name");
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    // ---- scenarios, shared by the SQLite test and its Postgres twin

    private static async Task AssertCreateRaceAsync(WebApplicationFactory<ContentServiceTestEntryPoint> factory, Func<ContentDbContext> competitor, string segment, string type)
    {
        var competitorId = $"cnt_competitor_{type}";
        var interceptor = new CompetingInsertInterceptor(type, RaceSlug, competitor, competitorId);
        using var raced = WithInterceptor(factory, interceptor);
        using var client = raced.CreateClient();
        var revisionsBefore = await RevisionTotalAsync(raced);

        using var response = await SendVia(client, HttpMethod.Post, $"{Admin}/{segment}", Draft(RaceSlug, "Loser"));

        interceptor.Fired.Should().BeTrue($"{type}: the competing row was inserted just before the real save, so the unique index was really exercised");
        await AssertConflictAsync(response, "SLUG_TAKEN", SlugConflict.Message(RaceSlug, deleted: false));
        response.Headers.ETag.Should().BeNull();
        using var scope = raced.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
        var rows = await db.Items.AsNoTracking().Include(i => i.Translations).Where(i => i.Type == type && i.Slug == RaceSlug).ToListAsync();
        rows.Should().ContainSingle($"{type}: exactly one row holds the slug");
        rows[0].Id.Should().Be(competitorId, "the surviving row is the competitor row");
        rows[0].Translations.Should().ContainSingle().Which.Title.Should().Be("Competitor");
        (await db.Translations.AsNoTracking().CountAsync(t => t.Title == "Loser")).Should().Be(0, "no translation of the loser remains");
        (await RevisionTotalAsync(raced)).Should().Be(revisionsBefore, "the loser recorded no revision (the competitor row has none either)");
    }

    private static async Task AssertCreateFailureAsync(WebApplicationFactory<ContentServiceTestEntryPoint> factory, string segment, string type)
    {
        var interceptor = new FailingUpdateInterceptor(type, "fragile", EntityState.Added) { Armed = true };
        using var raced = WithInterceptor(factory, interceptor);
        using var client = raced.CreateClient();

        using var failed = await SendVia(client, HttpMethod.Post, $"{Admin}/{segment}", Draft("fragile", "Failing"));

        interceptor.Fired.Should().BeTrue($"{type}: the insert really raised the failure");
        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError, "a database error with the slug still free is not a slug conflict and is not swallowed");
        (await failed.Content.ReadAsStringAsync()).Should().Contain("simulated database failure").And.NotContain("SLUG_TAKEN");
        using var scope = raced.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
        (await db.Items.AsNoTracking().CountAsync(i => i.Type == type && i.Slug == "fragile")).Should().Be(0, "the failed create stored nothing");
        (await db.Translations.AsNoTracking().CountAsync(t => t.Title == "Failing")).Should().Be(0);
    }

    private static async Task AssertRenameRaceAsync(WebApplicationFactory<ContentServiceTestEntryPoint> factory, Func<ContentDbContext> competitor, string segment, string type, bool withoutSavepoints = false)
    {
        var competitorId = $"cnt_competitor_{type}";
        var interceptor = new CompetingRenameTargetInterceptor(type, NewSlug, competitor, competitorId);
        using var raced = withoutSavepoints ? WithInterceptor(factory, interceptor, new NoSavepointsInterceptor()) : WithInterceptor(factory, interceptor);
        using var client = raced.CreateClient();
        await SeedRenameAsync(client, segment);
        var before = await ItemState(client, segment, OldSlug);
        var revisionsBefore = await RevisionCountAsync(raced, type, OldSlug);
        interceptor.Armed = true;

        using var response = await SendVia(client, HttpMethod.Post, $"{Admin}/items/{type}/{OldSlug}/rename", new { newSlug = NewSlug });

        interceptor.Fired.Should().BeTrue($"{type}: the competing row took the new slug after the pre-check and before the real save");
        await AssertConflictAsync(response, "SLUG_TAKEN", $"The slug '{NewSlug}' is already used (a deleted item keeps its slug reserved).");
        (await ItemState(client, segment, OldSlug)).Should().Be(before, $"{type}: the item keeps its old slug and its version");
        using var scope = raced.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
        (await db.Redirects.AsNoTracking().CountAsync(r => r.FromPath == ContentKinds.PublicPath(type, OldSlug))).Should().Be(0, "no redirect from the old path remains");
        (await db.Redirects.AsNoTracking().CountAsync(r => r.FromPath == ContentKinds.PublicPath(type, NewSlug))).Should().Be(1, "the redirect the rename removed first is back, the transaction was rolled back");
        var holders = await db.Items.AsNoTracking().Where(i => i.Type == type && i.Slug == NewSlug).ToListAsync();
        holders.Should().ContainSingle().Which.Id.Should().Be(competitorId, "the competitor row survives");
        (await db.Items.AsNoTracking().CountAsync(i => i.Type == type && i.Slug == OldSlug)).Should().Be(1);
        (await RevisionCountAsync(raced, type, OldSlug)).Should().Be(revisionsBefore, "no rename revision was recorded");
    }

    private static async Task AssertRenameFailureAsync(WebApplicationFactory<ContentServiceTestEntryPoint> factory, string segment, string type)
    {
        var interceptor = new FailingUpdateInterceptor(type, NewSlug);
        using var raced = WithInterceptor(factory, interceptor);
        using var client = raced.CreateClient();
        await SeedRenameAsync(client, segment);
        var before = await ItemState(client, segment, OldSlug);
        var revisionsBefore = await RevisionCountAsync(raced, type, OldSlug);
        interceptor.Armed = true;

        using var failed = await SendVia(client, HttpMethod.Post, $"{Admin}/items/{type}/{OldSlug}/rename", new { newSlug = NewSlug });

        interceptor.Fired.Should().BeTrue($"{type}: the rename save really raised the failure");
        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError, "the new slug is still free, so this is not a slug conflict and the error is not swallowed");
        (await failed.Content.ReadAsStringAsync()).Should().Contain("simulated database failure").And.NotContain("SLUG_TAKEN");
        interceptor.Armed = false;
        (await ItemState(client, segment, OldSlug)).Should().Be(before, $"{type}: the failed rename changed nothing");
        using var scope = raced.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
        (await db.Redirects.AsNoTracking().CountAsync(r => r.FromPath == ContentKinds.PublicPath(type, OldSlug))).Should().Be(0);
        (await db.Redirects.AsNoTracking().CountAsync(r => r.FromPath == ContentKinds.PublicPath(type, NewSlug))).Should().Be(1, "the transaction was rolled back, the removed redirect is back");
        (await db.Items.AsNoTracking().CountAsync(i => i.Type == type && i.Slug == NewSlug)).Should().Be(0);
        (await RevisionCountAsync(raced, type, OldSlug)).Should().Be(revisionsBefore);
    }

    private static async Task AssertSelfHeldRenameFailureAsync(WebApplicationFactory<ContentServiceTestEntryPoint> factory, Func<ContentDbContext> competitor)
    {
        var move = new MoveItemInterceptor("page", OldSlug, NewSlug, competitor);
        var failing = new FailingUpdateInterceptor("page", NewSlug);
        using var raced = WithInterceptor(factory, move, failing);
        using var client = raced.CreateClient();
        using (var created = await SendVia(client, HttpMethod.Post, $"{Admin}/pages", Draft(OldSlug, "Original")))
        {
            created.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        move.Armed = true;
        failing.Armed = true;

        using var failed = await SendVia(client, HttpMethod.Post, $"{Admin}/items/page/{OldSlug}/rename", new { newSlug = NewSlug });

        move.Fired.Should().BeTrue("the first request's commit was simulated before the save");
        failing.Fired.Should().BeTrue("the save then raised its failure");
        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError, "only the item itself holds the new slug, so there is no other row to blame: the error surfaces");
        (await failed.Content.ReadAsStringAsync()).Should().Contain("simulated database failure").And.NotContain("SLUG_TAKEN");
        using var scope = raced.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
        (await db.Items.AsNoTracking().CountAsync(i => i.Type == "page" && i.Slug == NewSlug)).Should().Be(1, "the first request's rename stands");
    }

    private static async Task AssertTagLaterNameRaceAsync(WebApplicationFactory<ContentServiceTestEntryPoint> factory, Func<ContentDbContext> competitor)
    {
        // Only the bn name clashes (after normalisation); the en names differ, so the failure comes from the later name.
        var interceptor = new CompetingTagInterceptor("tag-loser-bn", "tag-winner-bn", new Dictionary<string, string> { ["en"] = "Winner en", ["bn"] = "শিক্ষা" }, competitor);
        using var raced = WithInterceptor(factory, interceptor);
        using var client = raced.CreateClient();

        using var response = await SendVia(client, HttpMethod.Post, $"{Admin}/tags", new { slug = "tag-loser-bn", names = new { en = "Loser en", bn = "শিক্ষা " } });

        interceptor.Fired.Should().BeTrue("the competing tag was inserted just before the real save");
        await AssertConflictAsync(response, "TAG_NAME_TAKEN", "The bn name already belongs to tag 'tag-winner-bn'.");
        using var scope = raced.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
        (await db.Tags.AsNoTracking().CountAsync(t => t.Slug == "tag-loser-bn")).Should().Be(0, "the loser's tag and its en name were rolled back");
        (await db.TagNames.AsNoTracking().CountAsync(n => n.Name == "Loser en")).Should().Be(0);
        (await db.Tags.AsNoTracking().SingleAsync(t => t.Slug == "tag-winner-bn")).Id.Should().Be(CompetingTagInterceptor.CompetitorId);
    }

    private static async Task<int> RevisionTotalAsync(WebApplicationFactory<ContentServiceTestEntryPoint> factory)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ContentDbContext>().Revisions.AsNoTracking().CountAsync();
    }

    private static async Task AssertTagSlugRaceAsync(WebApplicationFactory<ContentServiceTestEntryPoint> factory, Func<ContentDbContext> competitor)
    {
        var interceptor = new CompetingTagInterceptor("race-tag", "race-tag", new Dictionary<string, string> { ["en"] = "Competitor tag" }, competitor);
        using var raced = WithInterceptor(factory, interceptor);
        using var client = raced.CreateClient();

        using var response = await SendVia(client, HttpMethod.Post, $"{Admin}/tags", new { slug = "race-tag", names = new { en = "Loser tag" } });

        interceptor.Fired.Should().BeTrue("the competing tag was inserted just before the real save");
        await AssertConflictAsync(response, "SLUG_TAKEN", "Tag 'race-tag' already exists.");
        using var scope = raced.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
        var tags = await db.Tags.AsNoTracking().Include(t => t.Names).Where(t => t.Slug == "race-tag").ToListAsync();
        tags.Should().ContainSingle().Which.Id.Should().Be(CompetingTagInterceptor.CompetitorId, "the competitor survives");
        tags[0].Names.Should().ContainSingle().Which.Name.Should().Be("Competitor tag");
        (await db.TagNames.AsNoTracking().CountAsync(n => n.Name == "Loser tag")).Should().Be(0, "no name of the loser remains");
    }

    private static async Task AssertTagNameRaceAsync(WebApplicationFactory<ContentServiceTestEntryPoint> factory, Func<ContentDbContext> competitor)
    {
        var interceptor = new CompetingTagInterceptor("tag-loser", "tag-winner", new Dictionary<string, string> { ["en"] = "Shared Name" }, competitor);
        using var raced = WithInterceptor(factory, interceptor);
        using var client = raced.CreateClient();

        // The name differs only in case and spacing, so it matches the competitor's after normalisation.
        using var response = await SendVia(client, HttpMethod.Post, $"{Admin}/tags", new { slug = "tag-loser", names = new { en = "  SHARED name " } });

        interceptor.Fired.Should().BeTrue("the competing tag was inserted just before the real save");
        await AssertConflictAsync(response, "TAG_NAME_TAKEN", "The en name already belongs to tag 'tag-winner'.");
        using var scope = raced.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
        (await db.Tags.AsNoTracking().CountAsync(t => t.Slug == "tag-loser")).Should().Be(0, "the loser's tag row was rolled back with its names");
        var winner = await db.Tags.AsNoTracking().Include(t => t.Names).SingleAsync(t => t.Slug == "tag-winner");
        winner.Id.Should().Be(CompetingTagInterceptor.CompetitorId);
        winner.Names.Should().ContainSingle().Which.Name.Should().Be("Shared Name");
    }

    private static async Task AssertTagFailureAsync(WebApplicationFactory<ContentServiceTestEntryPoint> factory)
    {
        var interceptor = new FailingTagInsertInterceptor("fragile-tag");
        using var raced = WithInterceptor(factory, interceptor);
        using var client = raced.CreateClient();

        using var failed = await SendVia(client, HttpMethod.Post, $"{Admin}/tags", new { slug = "fragile-tag", names = new { en = "Fragile tag" } });

        interceptor.Fired.Should().BeTrue("the insert really raised the failure");
        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError, "neither the slug nor the name is held by another tag, so this is not a conflict and the error is not swallowed");
        (await failed.Content.ReadAsStringAsync()).Should().Contain("simulated database failure").And.NotContain("SLUG_TAKEN").And.NotContain("TAG_NAME_TAKEN");
        using var scope = raced.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
        (await db.Tags.AsNoTracking().CountAsync(t => t.Slug == "fragile-tag")).Should().Be(0, "the failed create stored nothing");
    }

    // ---- helpers

    private static WebApplicationFactory<ContentServiceTestEntryPoint> WithInterceptor(WebApplicationFactory<ContentServiceTestEntryPoint> factory, params IInterceptor[] interceptors) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.ConfigureDbContext<ContentDbContext>(options => options.AddInterceptors(interceptors))));

    private static Func<ContentDbContext> SqliteCompetitor(WebApplicationFactory<ContentServiceTestEntryPoint> factory)
    {
        string connectionString;
        using (var scope = factory.Services.CreateScope())
        {
            connectionString = scope.ServiceProvider.GetRequiredService<ContentDbContext>().Database.GetConnectionString()!;
        }

        return () => new ContentDbContext(new DbContextOptionsBuilder<ContentDbContext>().UseSqlite(connectionString).Options);
    }

    /// <summary>Runs the body against a throwaway PostgreSQL database (a fresh one per test) with a second-connection context for the competing writes.</summary>
    private static async Task OnPostgresAsync(Func<WebApplicationFactory<ContentServiceTestEntryPoint>, Func<ContentDbContext>, Task> body)
    {
        var databaseName = await TestPostgres.CreateUniqueDatabaseAsync("content_race_test");
        var connectionString = TestPostgres.ConnectionStringFor(databaseName);
        try
        {
            using var factory = new PostgresContentApiFactory(connectionString);
            await body(factory, () => new ContentDbContext(new DbContextOptionsBuilder<ContentDbContext>().UseNpgsql(connectionString).Options));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await TestPostgres.DropDatabaseAsync(databaseName);
        }
    }

    /// <summary>Creates the item to rename and a redirect from the target path, which the rename removes inside its transaction before it saves.</summary>
    private static async Task SeedRenameAsync(HttpClient client, string segment)
    {
        using var created = await SendVia(client, HttpMethod.Post, $"{Admin}/{segment}", Draft(OldSlug, "Original"));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        using var redirect = await SendVia(client, HttpMethod.Post, $"{Admin}/redirects", new { from = $"/{segment}/{NewSlug}", to = "/somewhere-else" });
        redirect.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private static async Task<int> RevisionCountAsync(WebApplicationFactory<ContentServiceTestEntryPoint> factory, string type, string slug)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
        return await db.Revisions.AsNoTracking().CountAsync(r => db.Items.Any(i => i.Id == r.ContentItemId && i.Type == type && i.Slug == slug));
    }

    /// <summary>The admin read of an item with its ETag, as one string: equal before and after means nothing changed.</summary>
    private static async Task<string> ItemState(HttpClient client, string segment, string slug)
    {
        using var response = await SendVia(client, HttpMethod.Get, $"{Admin}/{segment}/{slug}", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return $"{response.Headers.ETag!.Tag}|{await response.Content.ReadAsStringAsync()}";
    }

    private static object Draft(string slug, string title) => new { slug, status = "draft", translations = new[] { new { lang = "en", title } } };

    /// <summary>A 409 with the given code. The text is checked exactly when given, else it only has to name the slug.</summary>
    private static async Task AssertConflictAsync(HttpResponseMessage response, string code, string? message, string? slug = null)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, "the body was {0}", text.Length > 1500 ? text[..1500] : text);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var body = document.RootElement;
        body.GetProperty("status").GetInt32().Should().Be(409);
        body.GetProperty("title").GetString().Should().Be("Conflict");
        body.GetProperty("error").GetProperty("code").GetString().Should().Be(code);
        var detail = body.GetProperty("detail").GetString();
        if (message is not null)
        {
            detail.Should().Be(message);
        }

        if (slug is not null)
        {
            detail.Should().Contain($"'{slug}'");
        }

        body.GetProperty("error").GetProperty("message").GetString().Should().Be(detail);
    }

    private static async Task<HttpResponseMessage> SendVia(HttpClient client, HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.ContentAdmin());
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await client.SendAsync(request);
    }
}

/// <summary>
/// Once armed, commits a competing row holding <paramref name="newSlug"/> from a second context right before the next transaction begins, which is the rename
/// opening its own: after its slug pre-check and before its save. It cannot wait until later, because SQLite takes its write lock when the transaction begins.
/// </summary>
public sealed class CompetingRenameTargetInterceptor(string type, string newSlug, Func<ContentDbContext> competitorContext, string competitorId) : DbTransactionInterceptor
{
    private int _armed;
    private int _fired;

    public bool Armed
    {
        get => Volatile.Read(ref _armed) == 1;
        set => Volatile.Write(ref _armed, value ? 1 : 0);
    }

    public bool Fired => Volatile.Read(ref _fired) == 1;

    public override async ValueTask<InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(System.Data.Common.DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<System.Data.Common.DbTransaction> result, CancellationToken cancellationToken = default)
    {
        if (Armed && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
        {
            var now = DateTimeOffset.UtcNow;
            await using var other = competitorContext();
            other.Items.Add(new ContentItemEntity
            {
                Id = competitorId,
                Type = type,
                Slug = newSlug,
                Status = "draft",
                CreatedAt = now,
                UpdatedAt = now,
                Translations = [new ContentTranslationEntity { ContentItemId = competitorId, Lang = "en", Title = "Competitor" }]
            });
            await other.SaveChangesAsync(cancellationToken);
        }

        return await base.TransactionStartingAsync(connection, eventData, result, cancellationToken);
    }
}

/// <summary>Once armed, right before the next transaction begins (the rename opening its own), moves the item from one slug to another from a second context, as a first, already committed request would have.</summary>
public sealed class MoveItemInterceptor(string type, string fromSlug, string toSlug, Func<ContentDbContext> otherContext) : DbTransactionInterceptor
{
    private int _armed;
    private int _fired;

    public bool Armed
    {
        get => Volatile.Read(ref _armed) == 1;
        set => Volatile.Write(ref _armed, value ? 1 : 0);
    }

    public bool Fired => Volatile.Read(ref _fired) == 1;

    public override async ValueTask<InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(System.Data.Common.DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<System.Data.Common.DbTransaction> result, CancellationToken cancellationToken = default)
    {
        if (Armed && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
        {
            await using var other = otherContext();
            await other.Items.Where(i => i.Type == type && i.Slug == fromSlug).ExecuteUpdateAsync(s => s.SetProperty(i => i.Slug, toSlug), cancellationToken);
        }

        return await base.TransactionStartingAsync(connection, eventData, result, cancellationToken);
    }
}

/// <summary>Turns off the savepoint EF Core takes around each save inside a user transaction, so a failed save leaves the transaction aborted, as a bare PostgreSQL transaction is.</summary>
public sealed class NoSavepointsInterceptor : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context)
        {
            context.Database.AutoSavepointsEnabled = false;
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}

/// <summary>Before the first save that inserts a tag with the given slug, commits a competing tag (its own slug and names) from a second context.</summary>
public sealed class CompetingTagInterceptor(string slug, string competitorSlug, Dictionary<string, string> competitorNames, Func<ContentDbContext> competitorContext) : SaveChangesInterceptor
{
    public const string CompetitorId = "tag_competitor";
    private int _fired;

    public bool Fired => Volatile.Read(ref _fired) == 1;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context
            && context.ChangeTracker.Entries<TagEntity>().Any(e => e.State == EntityState.Added && e.Entity.Slug == slug)
            && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
        {
            await using var other = competitorContext();
            other.Tags.Add(new TagEntity
            {
                Id = CompetitorId,
                Slug = competitorSlug,
                CreatedAt = DateTimeOffset.UtcNow,
                Names = [.. competitorNames.Select(n => new TagNameEntity { TagId = CompetitorId, Lang = n.Key, Name = n.Value, NormalizedName = TagNormalizer.Normalize(n.Value) })]
            });
            await other.SaveChangesAsync(cancellationToken);
        }

        return result;
    }
}

/// <summary>Fails the save that inserts a tag with the given slug with a database error that is not a constraint violation.</summary>
public sealed class FailingTagInsertInterceptor(string slug) : SaveChangesInterceptor
{
    private int _fired;

    public bool Fired => Volatile.Read(ref _fired) == 1;

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context && context.ChangeTracker.Entries<TagEntity>().Any(e => e.State == EntityState.Added && e.Entity.Slug == slug))
        {
            Interlocked.Exchange(ref _fired, 1);
            throw new DbUpdateException("simulated database failure");
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
