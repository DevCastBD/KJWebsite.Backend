using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ContentService.Data;
using ContentService.Data.Entities;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace KJWebsite.IntegrationTests;

/// <summary>POST on projects and news follows the generic types: an existing slug, live or deleted, is a 409 SLUG_TAKEN and nothing changes.</summary>
public sealed class ContentSlugConflictTests : IDisposable
{
    private const string Admin = "/api/v1/admin/content";
    private const string RaceSlug = "race-target";
    private readonly ContentApiFactory _factory = new();
    private readonly HttpClient _client;

    public ContentSlugConflictTests() => _client = _factory.CreateClient();

    [Theory]
    [InlineData("projects", "project")]
    [InlineData("news", "news")]
    public async Task CreatingWithALiveSlugIsRefusedAndOverwritesNothing(string segment, string type)
    {
        (await Send(HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "taken", "Original", "মূল"))).StatusCode.Should().Be(HttpStatusCode.Created);
        var before = await Snapshot(segment, type, "taken");

        using var again = await Send(HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "taken", "Overwritten", status: "draft"));

        await AssertSlugTaken(again, "taken");
        (await Problem(again)).GetProperty("detail").GetString().Should().Contain("Use PUT", "the message points to editing the live item");
        again.Headers.ETag.Should().BeNull("a refused create sets no version");
        (await Snapshot(segment, type, "taken")).Should().Be(before, "title, translations, status, ETag and the revision list are unchanged");
        before.Should().Contain("Original").And.Contain("মূল").And.NotContain("Overwritten");
    }

    [Theory]
    [InlineData("projects", "project")]
    [InlineData("news", "news")]
    public async Task CreatingWithADeletedSlugIsRefusedAndTheItemStaysDeleted(string segment, string type)
    {
        await Send(HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "gone", "Original", "মূল"));
        (await Send(HttpMethod.Delete, $"{Admin}/{segment}/gone", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var deletedAt = await TrashedAt(type, "gone");

        using var again = await Send(HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "gone", "Overwritten"));

        await AssertSlugTaken(again, "gone");
        (await TrashedAt(type, "gone")).Should().Be(deletedAt, "the refused create left the trash entry as it was");
        (await Problem(again)).GetProperty("detail").GetString().Should().Contain("trash", "the message points to restoring it");
        again.Headers.ETag.Should().BeNull();
        (await _client.GetAsync($"/api/v1/content/{segment}/gone")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the item was not revived");
        (await Send(HttpMethod.Get, $"{Admin}/{segment}/gone", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var restored = await Send(HttpMethod.Post, $"{Admin}/items/{type}/gone/restore", null);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        var state = await Snapshot(segment, type, "gone");
        state.Should().Contain("Original").And.Contain("মূল").And.NotContain("Overwritten", "the restored content is the original");
    }

    [Theory]
    [InlineData("projects")]
    [InlineData("news")]
    public async Task AFirstCreateAnswersCreatedWithABodyALocationAndAnETag(string segment)
    {
        using var created = await Send(HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "fresh", "Fresh"));

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        created.Headers.ETag.Should().NotBeNull();
        created.Headers.Location!.ToString().Should().EndWith($"/content/{segment}/fresh");
        var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        body.ValueKind.Should().Be(JsonValueKind.Object, "never a 201 with a null body");
        body.GetProperty("slug").GetString().Should().Be("fresh");
        body.GetProperty("title").GetString().Should().Be("Fresh");
    }

    [Theory]
    [InlineData("projects")]
    [InlineData("news")]
    public async Task ValidationAndThePublishPermissionStillGuardACreate(string segment)
    {
        using var invalid = await Send(HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "Not A Slug", "x"));
        using var noTitle = await Send(HttpMethod.Post, $"{Admin}/{segment}", new { slug = "ok-slug", status = Live(segment), translations = Array.Empty<object>() });
        using var forbidden = await Send(HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "sneaky", "x"), token: TestTokens.ContentEditor());
        using var draftByEditor = await Send(HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "editor-draft", "x", status: "draft"), token: TestTokens.ContentEditor());

        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Problem(invalid)).GetProperty("error").GetProperty("code").GetString().Should().Be("VALIDATION_ERROR");
        noTitle.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Problem(forbidden)).GetProperty("error").GetProperty("code").GetString().Should().Be("FORBIDDEN");
        (await Send(HttpMethod.Get, $"{Admin}/{segment}/sneaky", null)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a refused create stores nothing");
        draftByEditor.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("projects")]
    [InlineData("news")]
    public async Task PutStillEditsALiveItemWithIfMatchAndAnswersNotFoundForADeletedOne(string segment)
    {
        await Send(HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "editable", "One"));
        using var read = await Send(HttpMethod.Get, $"{Admin}/{segment}/editable", null);
        var tag = read.Headers.ETag!.Tag;

        using var edited = await Send(HttpMethod.Put, $"{Admin}/{segment}/editable", Body(segment, "editable", "Two"), ifMatch: tag);
        using var stale = await Send(HttpMethod.Put, $"{Admin}/{segment}/editable", Body(segment, "editable", "Three"), ifMatch: tag);

        edited.StatusCode.Should().Be(HttpStatusCode.OK);
        edited.Headers.ETag!.Tag.Should().NotBe(tag);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Problem(stale)).GetProperty("error").GetProperty("code").GetString().Should().Be("CONFLICT", "a stale edit keeps its own code");

        await Send(HttpMethod.Delete, $"{Admin}/{segment}/editable", null);
        (await Send(HttpMethod.Put, $"{Admin}/{segment}/editable", Body(segment, "editable", "Zombie"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("projects")]
    [InlineData("news")]
    public async Task ParallelCreatesOfOneNewSlugSmokeTestGivesOneCreatedAndOneSlugTaken(string segment)
    {
        // A smoke test only: the requests usually serialize on SQLite, so the loser is often refused by the pre-check.
        // The unique-index race path is proved deterministically by TheLoserOfACreateRaceAtTheUniqueIndex... below.
        for (var round = 0; round < 5; round++)
        {
            var slug = $"race-{round}";
            var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => Send(HttpMethod.Post, $"{Admin}/{segment}", Body(segment, slug, $"Racer {i}"))));
            try
            {
                responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.Created, HttpStatusCode.Conflict], $"round {round}: exactly one wins and nobody answers 500");
                await AssertSlugTaken(responses.Single(r => r.StatusCode == HttpStatusCode.Conflict), slug);
                responses.Single(r => r.StatusCode == HttpStatusCode.Created).Headers.ETag.Should().NotBeNull();
            }
            finally
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }
            }

            using var list = await Send(HttpMethod.Get, $"{Admin}/{segment}?limit=100", null);
            JsonDocument.Parse(await list.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray()
                .Count(i => i.GetProperty("slug").GetString() == slug).Should().Be(1, "one row exists");
        }
    }

    [Theory]
    [InlineData("projects", "project")]
    [InlineData("news", "news")]
    public async Task TheLoserOfACreateRaceAtTheUniqueIndexAnswersSlugTakenAndTheCompetitorSurvives(string segment, string type)
    {
        string connectionString;
        using (var scope = _factory.Services.CreateScope())
        {
            connectionString = scope.ServiceProvider.GetRequiredService<ContentDbContext>().Database.GetConnectionString()!;
        }

        var interceptor = new CompetingInsertInterceptor(type, RaceSlug, () => new ContentDbContext(new DbContextOptionsBuilder<ContentDbContext>().UseSqlite(connectionString).Options));
        await AssertLostRaceAsync(_factory, interceptor, segment, type);
    }

    [Theory]
    [InlineData("projects", "project")]
    [InlineData("news", "news")]
    public async Task ADatabaseFailureOnAnUpdateIsNotAnsweredAsASlugConflict(string segment, string type)
    {
        var interceptor = new FailingUpdateInterceptor(type, "fragile");
        using var raced = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.ConfigureDbContext<ContentDbContext>(options => options.AddInterceptors(interceptor))));
        using var client = raced.CreateClient();
        using (var created = await SendVia(client, HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "fragile", "Original")))
        {
            created.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        var before = await ItemState(client, segment, "fragile");
        interceptor.Armed = true;

        using var failed = await SendVia(client, HttpMethod.Put, $"{Admin}/{segment}/fragile", Body(segment, "fragile", "Changed"));

        interceptor.Fired.Should().BeTrue("the update save really raised the failure");
        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError, "only a failed create can be a slug conflict; any other database error is not swallowed");
        (await failed.Content.ReadAsStringAsync()).Should().Contain("simulated database failure", "the development host shows the unhandled exception, not a problem body").And.NotContain("SLUG_TAKEN");
        interceptor.Armed = false;
        (await ItemState(client, segment, "fragile")).Should().Be(before, "the failed update stored nothing");
        before.Should().Contain("Original").And.NotContain("Changed");
    }

    [Theory]
    [InlineData("projects", "project", false)]
    [InlineData("projects", "project", true)]
    [InlineData("news", "news", false)]
    [InlineData("news", "news", true)]
    public async Task ARefusedCreateNeverAttemptsASave(string segment, string type, bool deleted)
    {
        var interceptor = new SaveCountingInterceptor();
        using var counted = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.ConfigureDbContext<ContentDbContext>(options => options.AddInterceptors(interceptor))));
        using var client = counted.CreateClient();
        using (var created = await SendVia(client, HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "taken-early", "Original")))
        {
            created.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        if (deleted)
        {
            using var removed = await SendVia(client, HttpMethod.Delete, $"{Admin}/{segment}/taken-early", null);
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        interceptor.Reset();

        using var again = await SendVia(client, HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "taken-early", "Again"));

        await AssertSlugTaken(again, "taken-early");
        interceptor.Saves.Should().Be(0, $"a refused {type} create is decided by the pre-check, before any save, not by a failed insert");
    }

    [RequiresPostgresFact]
    public async Task OnPostgresTheLoserOfAProjectCreateRaceAnswersSlugTakenAndTheCompetitorSurvives() => await AssertLostRaceOnPostgresAsync("projects", "project");

    [RequiresPostgresFact]
    public async Task OnPostgresTheLoserOfANewsCreateRaceAnswersSlugTakenAndTheCompetitorSurvives() => await AssertLostRaceOnPostgresAsync("news", "news");

    [Theory]
    [InlineData("projects", "project")]
    [InlineData("news", "news")]
    public async Task TheRestoreRouteBringsADeletedItemBackAsADraftWithItsOriginalContent(string segment, string type)
    {
        await Send(HttpMethod.Post, $"{Admin}/{segment}", Body(segment, "bin", "Original", "মূল"));
        await Send(HttpMethod.Delete, $"{Admin}/{segment}/bin", null);
        using var trash = await Send(HttpMethod.Get, $"{Admin}/trash?type={type}", null);
        JsonDocument.Parse(await trash.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("slug").GetString()).Should().Contain("bin");

        using var restored = await Send(HttpMethod.Post, $"{Admin}/items/{type}/bin/restore", null);

        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        using var admin = await Send(HttpMethod.Get, $"{Admin}/{segment}/bin", null);
        admin.StatusCode.Should().Be(HttpStatusCode.OK, "the item is live again in its own admin route");
        var body = JsonDocument.Parse(await admin.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("status").GetString().Should().Be("draft", "restoring never publishes");
        body.GetProperty("translations").EnumerateArray().Select(t => t.GetProperty("title").GetString()).Should().BeEquivalentTo("Original", "মূল");
        using var publicList = JsonDocument.Parse(await _client.GetStringAsync($"/api/v1/content/{segment}?limit=100"));
        publicList.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("slug").GetString()).Should().NotContain("bin", "a draft is not listed publicly");
        (await Send(HttpMethod.Put, $"{Admin}/{segment}/bin", Body(segment, "bin", "Edited"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Send(HttpMethod.Post, $"{Admin}/items/{type}/bin/restore", null)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a live item is not in the trash");
    }

    [Fact]
    public async Task ARefusedCreateDoesNotEvictThePublicCache()
    {
        await Send(HttpMethod.Post, $"{Admin}/projects", Body("projects", "cached", "Hello"));
        (await PublicTitle("cached")).Should().Be("Hello");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
            await db.Translations.Where(t => t.Lang == "en" && t.Title == "Hello").ExecuteUpdateAsync(s => s.SetProperty(t => t.Title, "Changed"));
        }

        using var refused = await Send(HttpMethod.Post, $"{Admin}/projects", Body("projects", "cached", "Again"));

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PublicTitle("cached")).Should().Be("Hello", "a refused create changed nothing, so the cache is kept");
        (await Send(HttpMethod.Post, $"{Admin}/projects", Body("projects", "another", "Other"))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await PublicTitle("cached")).Should().Be("Changed", "a successful create evicts the cache");
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static async Task AssertLostRaceOnPostgresAsync(string segment, string type)
    {
        var databaseName = await TestPostgres.CreateUniqueDatabaseAsync("content_race_test");
        var connectionString = TestPostgres.ConnectionStringFor(databaseName);
        try
        {
            using var factory = new PostgresContentApiFactory(connectionString);
            var interceptor = new CompetingInsertInterceptor(type, RaceSlug, () => new ContentDbContext(new DbContextOptionsBuilder<ContentDbContext>().UseNpgsql(connectionString).Options));
            await AssertLostRaceAsync(factory, interceptor, segment, type);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await TestPostgres.DropDatabaseAsync(databaseName);
        }
    }

    /// <summary>
    /// A create whose pre-check passes but whose insert loses to a competing row with the same Type and Slug (the interceptor commits that row
    /// from a second connection just before the real save): the unique index refuses the insert, and the API must answer 409 SLUG_TAKEN, never 500.
    /// </summary>
    private static async Task AssertLostRaceAsync(WebApplicationFactory<ContentService.ContentServiceTestEntryPoint> factory, CompetingInsertInterceptor interceptor, string segment, string type)
    {
        using var raced = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.ConfigureDbContext<ContentDbContext>(options => options.AddInterceptors(interceptor))));
        using var client = raced.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Admin}/{segment}") { Content = JsonContent.Create(Body(segment, RaceSlug, "Loser")) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.ContentAdmin());

        using var response = await client.SendAsync(request);

        interceptor.Fired.Should().BeTrue("the competing row was inserted just before the real save, so the test really exercised the unique index");
        await AssertSlugTaken(response, RaceSlug);
        response.Headers.ETag.Should().BeNull();
        using var scope = raced.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<ContentDbContext>().Items.AsNoTracking().Include(i => i.Translations)
            .Where(i => i.Type == type && i.Slug == RaceSlug).ToListAsync();
        rows.Should().ContainSingle("exactly one row holds the slug");
        rows[0].Id.Should().Be(CompetingInsertInterceptor.CompetitorId, "the surviving row is the competitor row");
        rows[0].Translations.Should().ContainSingle().Which.Title.Should().Be("Competitor");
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

    /// <summary>The admin read of an item with its ETag, as one string.</summary>
    private static async Task<string> ItemState(HttpClient client, string segment, string slug)
    {
        using var response = await SendVia(client, HttpMethod.Get, $"{Admin}/{segment}/{slug}", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return $"{response.Headers.ETag!.Tag}|{await response.Content.ReadAsStringAsync()}";
    }

    private async Task<DateTimeOffset> TrashedAt(string type, string slug)
    {
        using var trash = await Send(HttpMethod.Get, $"{Admin}/trash?type={type}", null);
        trash.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await trash.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("slug").GetString() == slug).GetProperty("deletedAt").GetDateTimeOffset();
    }

    private static string Live(string segment) => segment == "projects" ? "active" : "published";

    private static object Body(string segment, string slug, string en, string? bn = null, string? status = null)
    {
        var state = status ?? Live(segment);
        var translations = new List<object> { new { lang = "en", title = en } };
        if (bn is not null)
        {
            translations.Add(new { lang = "bn", title = bn });
        }

        return new { slug, status = state, translations };
    }

    /// <summary>The admin read of an item, its ETag and its revision list as one string: equal before and after means nothing changed.</summary>
    private async Task<string> Snapshot(string segment, string type, string slug)
    {
        using var item = await Send(HttpMethod.Get, $"{Admin}/{segment}/{slug}", null);
        item.StatusCode.Should().Be(HttpStatusCode.OK);
        using var revisions = await Send(HttpMethod.Get, $"{Admin}/items/{type}/{slug}/revisions", null);
        revisions.StatusCode.Should().Be(HttpStatusCode.OK);
        return $"{item.Headers.ETag!.Tag}|{await item.Content.ReadAsStringAsync()}|{await revisions.Content.ReadAsStringAsync()}";
    }

    private async Task<string?> PublicTitle(string slug)
    {
        using var response = await _client.GetAsync($"/api/v1/content/projects/{slug}?lang=en");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("title").GetString();
    }

    private static async Task<JsonElement> Problem(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    /// <summary>A 409 SLUG_TAKEN keeps the problem body shape and names the slug.</summary>
    private static async Task AssertSlugTaken(HttpResponseMessage response, string slug)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await Problem(response);
        body.GetProperty("status").GetInt32().Should().Be(409);
        body.GetProperty("title").GetString().Should().Be("Conflict");
        body.GetProperty("type").GetString().Should().Be("urn:kjwebsite:error:slug-taken");
        body.GetProperty("error").GetProperty("code").GetString().Should().Be("SLUG_TAKEN");
        body.GetProperty("detail").GetString().Should().Contain($"'{slug}'");
        body.GetProperty("error").GetProperty("message").GetString().Should().Be(body.GetProperty("detail").GetString());
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body, string? ifMatch = null, string? token = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? TestTokens.ContentAdmin());
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await _client.SendAsync(request);
    }
}

/// <summary>Before the first save that inserts a content item of the given type and slug, commits a competing row with the same type and slug from a second context.</summary>
public sealed class CompetingInsertInterceptor(string type, string slug, Func<ContentDbContext> competitorContext, string competitorId = CompetingInsertInterceptor.CompetitorId) : SaveChangesInterceptor
{
    public const string CompetitorId = "cnt_competitor";
    private int _fired;

    public bool Fired => Volatile.Read(ref _fired) == 1;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context
            && context.ChangeTracker.Entries<ContentItemEntity>().Any(e => e.State == EntityState.Added && e.Entity.Type == type && e.Entity.Slug == slug)
            && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
        {
            var now = DateTimeOffset.UtcNow;
            await using var other = competitorContext();
            other.Items.Add(new ContentItemEntity
            {
                Id = competitorId,
                Type = type,
                Slug = slug,
                Status = "draft",
                CreatedAt = now,
                UpdatedAt = now,
                Translations = [new ContentTranslationEntity { ContentItemId = competitorId, Lang = "en", Title = "Competitor" }]
            });
            await other.SaveChangesAsync(cancellationToken);
        }

        return result;
    }
}

/// <summary>
/// Once armed, fails the save that writes the content item of the given type and slug (by default an update, or an insert with <see cref="EntityState.Added"/>;
/// for a rename the slug is the new one) with a database error that is not a concurrency conflict.
/// </summary>
public sealed class FailingUpdateInterceptor(string type, string slug, EntityState state = EntityState.Modified) : SaveChangesInterceptor
{
    private int _fired;

    private int _armed;

    public bool Armed
    {
        get => Volatile.Read(ref _armed) == 1;
        set => Volatile.Write(ref _armed, value ? 1 : 0);
    }

    public bool Fired => Volatile.Read(ref _fired) == 1;

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Armed
            && eventData.Context is { } context
            && context.ChangeTracker.Entries<ContentItemEntity>().Any(e => e.State == state && e.Entity.Type == type && e.Entity.Slug == slug))
        {
            Interlocked.Exchange(ref _fired, 1);
            throw new DbUpdateException("simulated database failure");
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}

/// <summary>Counts the saves (SaveChanges calls) the context attempts.</summary>
public sealed class SaveCountingInterceptor : SaveChangesInterceptor
{
    private int _saves;

    public int Saves => Volatile.Read(ref _saves);

    public void Reset() => Interlocked.Exchange(ref _saves, 0);

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _saves);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Interlocked.Increment(ref _saves);
        return base.SavingChanges(eventData, result);
    }
}
