using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ContentService;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace KJWebsite.IntegrationTests;

/// <summary>
/// #268: the public project routes show active projects only. A draft, in review, scheduled or archived project (and a restored one, which comes back as a
/// draft) answers 404 to anyone, and `status=all` is refused because the public cache is not caller-aware. Editors read every status through the admin routes.
/// </summary>
public sealed class ContentProjectVisibilityTests : IDisposable
{
    private const string Admin = "/api/v1/admin/content";
    private const string Public = "/api/v1/content";
    private readonly ContentApiFactory _factory = new();
    private readonly HttpClient _client;

    public ContentProjectVisibilityTests()
    {
        _factory.Settings["Site:BaseUrl"] = "http://site.test";
        _client = _factory.CreateClient();
    }

    [Fact]
    public async Task OnlyAnActiveProjectIsReadableBySlug()
    {
        await Seed();

        (await Anonymous($"{Public}/projects/p-active")).StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var slug in new[] { "p-draft", "p-review", "p-scheduled", "p-archived" })
        {
            await AssertNotFound($"{Public}/projects/{slug}", "Project not found.");
        }
    }

    [Fact]
    public async Task ThePublicListHoldsActiveProjectsOnly()
    {
        await Seed();

        (await Mine($"{Public}/projects?limit=100")).Should().BeEquivalentTo("p-active");
        (await Mine($"{Public}/projects?limit=100&status=active")).Should().BeEquivalentTo("p-active");
        (await Mine($"{Public}/projects?limit=100&status=ACTIVE")).Should().BeEquivalentTo("p-active");
    }

    [Theory]
    [InlineData("all")]
    [InlineData("ALL")]
    [InlineData("draft")]
    [InlineData("junk")]
    public async Task AnythingButActiveForTheStatusFilterIsAValidationError(string status)
    {
        await Seed();

        using var response = await Anonymous($"{Public}/projects?status={status}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("error").GetProperty("code").GetString().Should().Be("VALIDATION_ERROR");
        body.GetProperty("detail").GetString().Should().Be("status must be active.");
    }

    [Fact]
    public async Task TheBootstrapBundleStillListsActiveProjectsOnly()
    {
        await Seed();

        using var response = await Anonymous($"{Public}/bootstrap");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var slugs = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("projects").GetProperty("items")
            .EnumerateArray().Select(i => i.GetProperty("slug").GetString()).ToArray();
        slugs.Should().Contain("p-active").And.NotContain(["p-draft", "p-review", "p-scheduled", "p-archived"]);
    }

    [Fact]
    public async Task ARestoredProjectIsNotPublicButEditorsStillSeeIt()
    {
        await Create("p-restored", "active");
        (await Anonymous($"{Public}/projects/p-restored")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Send(HttpMethod.Delete, $"{Admin}/projects/p-restored")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await AssertNotFound($"{Public}/projects/p-restored", "Project not found.");

        using var restore = await Send(HttpMethod.Post, $"{Admin}/items/project/p-restored/restore");

        restore.StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertNotFound($"{Public}/projects/p-restored", "Project not found.");
        (await PublicSlugs($"{Public}/projects?limit=100")).Should().NotContain("p-restored");
        using var admin = await Send(HttpMethod.Get, $"{Admin}/projects/p-restored");
        admin.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonDocument.Parse(await admin.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString().Should().Be("draft");
        using var list = await Send(HttpMethod.Get, $"{Admin}/projects");
        (await Slugs(list)).Should().Contain("p-restored");
    }

    [Fact]
    public async Task UnpublishingAnActiveProjectTakesItDownAtOnceDespiteTheCache()
    {
        await Create("p-cached", "active");
        (await Anonymous($"{Public}/projects/p-cached")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PublicSlugs($"{Public}/projects")).Should().Contain("p-cached");

        (await Workflow("p-cached", "draft")).StatusCode.Should().Be(HttpStatusCode.OK);

        await AssertNotFound($"{Public}/projects/p-cached", "Project not found.");
        (await PublicSlugs($"{Public}/projects")).Should().NotContain("p-cached");
    }

    [Fact]
    public async Task ArchivingAnActiveProjectTakesItDownAtOnceDespiteTheCache()
    {
        await Create("p-archive-cached", "active");
        (await Anonymous($"{Public}/projects/p-archive-cached")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await Workflow("p-archive-cached", "archived")).StatusCode.Should().Be(HttpStatusCode.OK);

        await AssertNotFound($"{Public}/projects/p-archive-cached", "Project not found.");
    }

    [Fact]
    public async Task PublishingADraftShowsItAtOnceAfterAnEarlierNotFound()
    {
        await Create("p-later", "draft");
        await AssertNotFound($"{Public}/projects/p-later", "Project not found.");

        (await Workflow("p-later", "published")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await Anonymous($"{Public}/projects/p-later")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PublicSlugs($"{Public}/projects")).Should().Contain("p-later");
    }

    [Theory]
    [InlineData("page", "pages")]
    [InlineData("faq", "faqs")]
    [InlineData("team-member", "team-members")]
    [InlineData("testimonial", "testimonials")]
    [InlineData("partner", "partners")]
    [InlineData("press", "press")]
    [InlineData("event", "events")]
    [InlineData("success-story", "success-stories")]
    public async Task ADraftOfAGenericTypeIsNotPublicOnEitherRoute(string type, string segment)
    {
        var kind = ContentKinds.Generic.Single(k => k.Segment == segment);
        kind.Type.Should().Be(type);
        using var created = await Send(HttpMethod.Post, $"{Admin}/{segment}", new { slug = "g-draft", status = "draft", translations = new[] { new { lang = "en", title = "Draft" } } });
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        (await Anonymous($"{Public}/{segment}/g-draft")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Anonymous($"{Public}/items/{type}/g-draft")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("pages")]
    [InlineData("faqs")]
    [InlineData("team-members")]
    [InlineData("testimonials")]
    [InlineData("partners")]
    [InlineData("press")]
    [InlineData("events")]
    [InlineData("success-stories")]
    public async Task ADraftOfAGenericTypeIsAbsentFromThePublicListWhilePublishedIsPresent(string segment)
    {
        var type = ContentKinds.Generic.Single(k => k.Segment == segment).Type;
        foreach (var slug in new[] { "g-list-draft", "g-list-live" })
        {
            using var created = await Send(HttpMethod.Post, $"{Admin}/{segment}", new { slug, status = "draft", translations = new[] { new { lang = "en", title = slug } } });
            created.StatusCode.Should().Be(HttpStatusCode.Created, slug);
        }

        // Publishing needs a consent record for the types that carry people (partners, testimonials, success stories); the endpoint refuses it on the others, so only try it where it is needed.
        if (type is "partner" or "testimonial" or "success-story")
        {
            using var consent = await Send(HttpMethod.Post, $"{Admin}/items/{type}/g-list-live/consents", new { subjectName = "Rahima Begum", basis = "written", scope = "Quote and first name on the website", evidence = "Form KJ-2026-114" });
            consent.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using var published = await Send(HttpMethod.Post, $"{Admin}/items/{type}/g-list-live/workflow", new { to = "published" });
        published.StatusCode.Should().Be(HttpStatusCode.OK, await published.Content.ReadAsStringAsync());

        var slugs = await PublicSlugs($"{Public}/{segment}?limit=100");

        slugs.Should().Contain("g-list-live").And.NotContain("g-list-draft");
    }

    [Fact]
    public async Task ADraftProjectLeaksThroughNoOtherPublicRoute()
    {
        const string token = "zorblaxtoken";
        await CreateTitled("e-draft", "draft", $"{token} hidden");
        await CreateTitled("e-live", "active", $"{token} shown");
        using var page = await Send(HttpMethod.Post, $"{Admin}/pages", new { slug = "e-page", status = "published", translations = new[] { new { lang = "en", title = "Related holder" } } });
        page.StatusCode.Should().Be(HttpStatusCode.Created);
        using var related = await Send(HttpMethod.Put, $"{Admin}/items/page/e-page/related", new { related = new[] { new { type = "project", slug = "e-live" }, new { type = "project", slug = "e-draft" } } });
        related.StatusCode.Should().Be(HttpStatusCode.OK);

        // The generic item route.
        using (var hidden = await Anonymous($"{Public}/items/project/e-draft"))
        {
            hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        (await Anonymous($"{Public}/items/project/e-live")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Search: the live project is found by the shared token (so the index works), the draft never is.
        using var search = await Anonymous($"{Public}/search?q={token}&limit=50");
        search.StatusCode.Should().Be(HttpStatusCode.OK);
        var hits = JsonDocument.Parse(await search.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("slug").GetString()).ToArray();
        hits.Should().Contain("e-live").And.NotContain("e-draft");

        // Related items of a published item.
        using var holder = await Anonymous($"{Public}/pages/e-page");
        holder.StatusCode.Should().Be(HttpStatusCode.OK);
        var relatedSlugs = JsonDocument.Parse(await holder.Content.ReadAsStringAsync()).RootElement.GetProperty("related").EnumerateArray()
            .Select(i => i.GetProperty("slug").GetString()).ToArray();
        relatedSlugs.Should().Contain("e-live").And.NotContain("e-draft");

        // Open Graph metadata (needs Site:BaseUrl, set in the constructor) and the sitemap.
        (await Anonymous($"{Public}/og/project/e-live")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Anonymous($"{Public}/og/project/e-draft")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var sitemap = await (await Anonymous("/sitemap.xml")).Content.ReadAsStringAsync();
        sitemap.Should().Contain("e-live").And.NotContain("e-draft");

        // Drawn images are served from storage only (none exist here), so a draft has no image: 404, never 200.
        (await Anonymous($"{Public}/og-image/project/e-draft")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ADraftNewsItemIsNotPublicBySlug()
    {
        using var created = await Send(HttpMethod.Post, $"{Admin}/news", new { slug = "n-draft", status = "draft", translations = new[] { new { lang = "en", title = "Draft" } } });
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        await AssertNotFound($"{Public}/news/n-draft", "News item not found.");
    }

    // ---- helpers

    /// <summary>One project per status; the scheduled one goes through the real workflow endpoint with a future publish time.</summary>
    private async Task Seed()
    {
        await Create("p-active", "active");
        await Create("p-draft", "draft");
        await Create("p-review", "draft");
        (await Workflow("p-review", "in_review")).StatusCode.Should().Be(HttpStatusCode.OK);
        await Create("p-scheduled", "draft");
        (await Workflow("p-scheduled", "scheduled", DateTimeOffset.UtcNow.AddDays(2))).StatusCode.Should().Be(HttpStatusCode.OK);
        await Create("p-archived", "active");
        (await Workflow("p-archived", "archived")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task CreateTitled(string slug, string status, string title)
    {
        using var response = await Send(HttpMethod.Post, $"{Admin}/projects", new { slug, status, translations = new[] { new { lang = "en", title } } });
        response.StatusCode.Should().Be(HttpStatusCode.Created, slug);
    }

    private async Task Create(string slug, string status)
    {
        using var response = await Send(HttpMethod.Post, $"{Admin}/projects", new { slug, status, translations = new[] { new { lang = "en", title = $"Title {slug}" } } });
        response.StatusCode.Should().Be(HttpStatusCode.Created, slug);
    }

    private Task<HttpResponseMessage> Workflow(string slug, string to, DateTimeOffset? publishAt = null) =>
        Send(HttpMethod.Post, $"{Admin}/items/project/{slug}/workflow", new { to, publishAt });

    private Task<HttpResponseMessage> Anonymous(string path) => _client.GetAsync(path);

    private async Task AssertNotFound(string path, string message)
    {
        using var response = await Anonymous(path);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound, path);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("error").GetProperty("code").GetString().Should().Be("NOT_FOUND");
        body.GetProperty("detail").GetString().Should().Be(message);
    }

    /// <summary>The public slugs this test created (the seeded sample projects are left out).</summary>
    private async Task<string[]> Mine(string path) => [.. (await PublicSlugs(path)).Where(s => s.StartsWith("p-", StringComparison.Ordinal))];

    private async Task<string[]> PublicSlugs(string path)
    {
        using var response = await Anonymous(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, path);
        return await Slugs(response);
    }

    private static async Task<string[]> Slugs(HttpResponseMessage response) =>
        [.. JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("slug").GetString()!)];

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.ContentAdmin());
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await _client.SendAsync(request);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }
}

/// <summary>#268: the keyed internal project feed Sponsorship reads. It shows every status, so the key is the only gate and nothing about it is public.</summary>
public sealed class ContentInternalProjectFeedTests : IDisposable
{
    private const string Admin = "/api/v1/admin/content";
    private const string Key = "feed-key";
    private readonly ContentApiFactory _factory = new();

    public ContentInternalProjectFeedTests() => _factory.Settings["Internal:Key"] = Key;

    [Theory]
    [InlineData(InternalProjectEndpoints.ListRoute)]
    [InlineData("/internal/v1/content/projects/any")]
    public async Task TheFeedIsClosedWithoutTheKeyOrWithAWrongOne(string path)
    {
        using var client = _factory.CreateClient();
        await Seed(client);

        (await client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Get(client, path, "not-the-key")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Get(client, path, "")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(InternalProjectEndpoints.ListRoute)]
    [InlineData("/internal/v1/content/projects/any")]
    public async Task TheFeedIsClosedWhenNoKeyIsConfiguredEvenIfAHeaderIsSent(string path)
    {
        using var open = new ContentApiFactory();
        using var client = open.CreateClient();

        (await Get(client, path, Key)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Get(client, path, "")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task TheListHoldsEveryLiveProjectOfAnyStatusAndNoDeletedOne()
    {
        using var client = _factory.CreateClient();
        await Seed(client);

        using var response = await Get(client, "/internal/v1/content/projects?limit=100", Key);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("slug").GetString()).Where(s => s!.StartsWith("p-", StringComparison.Ordinal)).Should()
            .BeEquivalentTo("p-active", "p-draft", "p-review", "p-scheduled", "p-archived");
        body.GetProperty("total").GetInt32().Should().BeGreaterThanOrEqualTo(5);
        body.GetProperty("items")[0].GetProperty("title").GetString().Should().NotBeNullOrEmpty();
        using var paged = await Get(client, "/internal/v1/content/projects?limit=2&offset=0", Key);
        JsonDocument.Parse(await paged.Content.ReadAsStringAsync()).RootElement.GetProperty("items").GetArrayLength().Should().Be(2);
        (await Get(client, "/internal/v1/content/projects?limit=101", Key)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("p-active")]
    [InlineData("p-draft")]
    [InlineData("p-review")]
    [InlineData("p-scheduled")]
    [InlineData("p-archived")]
    public async Task EveryStatusIsReadableBySlugWithTheKey(string slug)
    {
        using var client = _factory.CreateClient();
        await Seed(client);

        using var response = await Get(client, $"/internal/v1/content/projects/{slug}", Key);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("slug").GetString().Should().Be(slug);
    }

    [Theory]
    [InlineData("p-missing")]
    [InlineData("p-deleted")]
    public async Task AMissingOrDeletedProjectIsNotFoundBySlug(string slug)
    {
        using var client = _factory.CreateClient();
        await Seed(client);

        using var response = await Get(client, $"/internal/v1/content/projects/{slug}", Key);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Contain("json");
        (await response.Content.ReadAsStringAsync()).Should().NotContain("Title p-deleted");
    }

    [Theory]
    [InlineData("/internal/v1/content/projects?limit=100")]
    [InlineData("/internal/v1/content/projects/p-active")]
    public async Task TheFeedIsNeverCachedAndCarriesNoPublicCacheHeaders(string path)
    {
        using var client = _factory.CreateClient();
        await Seed(client);

        using var response = await Get(client, path, Key);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.Public.Should().BeFalse();
        response.Headers.CacheControl.NoStore.Should().BeTrue();
        response.Headers.ETag.Should().BeNull();
        response.Headers.Contains("Age").Should().BeFalse();
        // A second read sees a change at once: nothing sits between the caller and the store.
        async Task<string?> StatusOfActive()
        {
            using var read = await Get(client, "/internal/v1/content/projects/p-active", Key);
            read.StatusCode.Should().Be(HttpStatusCode.OK);
            return JsonDocument.Parse(await read.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString();
        }

        (await StatusOfActive()).Should().Be("active");
        using var admin = Authorised(client, HttpMethod.Post, $"{Admin}/items/project/p-active/workflow", new { to = "archived" });
        (await client.SendAsync(admin)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StatusOfActive()).Should().Be("archived", "a cached copy would still say active");
        using var list = await Get(client, "/internal/v1/content/projects?limit=100", Key);
        JsonDocument.Parse(await list.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("slug").GetString() == "p-active").GetProperty("status").GetString().Should().Be("archived");
    }

    [Theory]
    [InlineData("/internal/v1/content/projects?limit=100")]
    [InlineData("/internal/v1/content/projects/p-active")]
    public async Task AnAnswerGivenWithTheKeyIsNeverServedToACallerWithoutIt(string path)
    {
        using var client = _factory.CreateClient();
        await Seed(client);

        using (var keyed = await Get(client, path, Key))
        {
            keyed.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "no key");
        (await Get(client, path, "not-the-key")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "wrong key");
        (await Get(client, path, Key)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TheRealSponsorshipClientReadsEveryStatusFromTheRealContentFeed()
    {
        using var client = _factory.CreateClient();
        await Seed(client);
        var catalogue = Catalogue(Key);

        var list = await catalogue.ListAsync("en", CancellationToken.None);

        list.Should().NotBeNull();
        var byId = list!.ToDictionary(p => p.Id, p => p.Name);
        foreach (var slug in new[] { "p-active", "p-draft", "p-archived", "p-review", "p-scheduled" })
        {
            byId.Should().Contain(slug, $"Title {slug}");
        }

        byId.Should().NotContainKey("p-deleted");
        foreach (var slug in new[] { "p-draft", "p-archived", "p-active" })
        {
            (await catalogue.ExistsAsync(slug, CancellationToken.None)).Should().BeTrue(slug);
        }

        (await catalogue.ExistsAsync("p-deleted", CancellationToken.None)).Should().BeFalse();
        (await catalogue.ExistsAsync("p-unknown", CancellationToken.None)).Should().BeFalse();
    }

    [Theory]
    [InlineData("wrong-key")]
    [InlineData(null)]
    public async Task TheRealSponsorshipClientWithAWrongOrMissingKeyCannotAskContent(string? key)
    {
        using var client = _factory.CreateClient();
        await Seed(client);
        var catalogue = Catalogue(key);

        (await catalogue.ListAsync("en", CancellationToken.None)).Should().BeNull();
        (await catalogue.ExistsAsync("p-draft", CancellationToken.None)).Should().BeNull();
        (await catalogue.ExistsAsync("p-deleted", CancellationToken.None)).Should().BeNull("a refused lookup is never read as 'missing' or 'exists'");
    }

    private SponsorshipService.Students.ProjectCatalogue Catalogue(string? key) =>
        new(new ContentFactory(_factory.Server.CreateHandler()),
            new ConfigurationBuilder().AddInMemoryCollection(key is null ? [] : new Dictionary<string, string?> { ["Internal:Key"] = key }).Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SponsorshipService.Students.ProjectCatalogue>.Instance);

    private sealed class ContentFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
    }

    [Theory]
    [InlineData("/api/v1/content/..%2F..%2Finternal/v1/content/projects")]
    [InlineData("/api/v1/content/%2e%2e/%2e%2e/internal/v1/content/projects")]
    [InlineData("/api/v1/content/%2e%2e%2f%2e%2e%2finternal/v1/content/projects")]
    public async Task EncodedTraversalToTheFeedNeverReachesItEvenWithTheKey(string path)
    {
        using var client = _factory.CreateClient();
        await Seed(client);

        using var response = await Get(client, path, Key);

        ((int)response.StatusCode).Should().NotBeInRange(200, 299);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("p-draft");
    }

    [Fact]
    public async Task TheFeedIsNotInTheOpenApiContract()
    {
        using var client = _factory.CreateClient();

        var json = await client.GetStringAsync("/openapi/v1.json");

        json.Should().NotContain("/internal/v1/content");
    }

    private static async Task Seed(HttpClient client)
    {
        async Task Make(string slug, string status)
        {
            using var request = Authorised(client, HttpMethod.Post, $"{Admin}/projects", new { slug, status, translations = new[] { new { lang = "en", title = $"Title {slug}" } } });
            (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Created, slug);
        }

        async Task Move(string slug, string to, DateTimeOffset? publishAt = null)
        {
            using var request = Authorised(client, HttpMethod.Post, $"{Admin}/items/project/{slug}/workflow", new { to, publishAt });
            (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK, slug);
        }

        await Make("p-active", "active");
        await Make("p-draft", "draft");
        await Make("p-review", "draft");
        await Move("p-review", "in_review");
        await Make("p-scheduled", "draft");
        await Move("p-scheduled", "scheduled", DateTimeOffset.UtcNow.AddDays(2));
        await Make("p-archived", "active");
        await Move("p-archived", "archived");
        await Make("p-deleted", "active");
        using var delete = Authorised(client, HttpMethod.Delete, $"{Admin}/projects/p-deleted", null);
        (await client.SendAsync(delete)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private static HttpRequestMessage Authorised(HttpClient client, HttpMethod method, string path, object? body)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.ContentAdmin());
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    private static Task<HttpResponseMessage> Get(HttpClient client, string path, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Internal-Key", key);
        return client.SendAsync(request);
    }

    public void Dispose() => _factory.Dispose();
}
