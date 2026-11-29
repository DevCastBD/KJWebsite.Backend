using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SponsorshipService.Students;

namespace KJWebsite.IntegrationTests;

/// <summary>#268: Sponsorship asks Content for projects of any status through the keyed internal routes, never through the public ones.</summary>
public sealed class SponsorshipProjectCatalogueTests
{
    private const string ListBody = """{"items":[{"slug":"pathshala","title":"Pathshala"},{"slug":"old","title":"Old project"}]}""";

    [Fact]
    public async Task BothCallsUseTheInternalRoutesAndSendTheConfiguredKey()
    {
        var stub = new Stub(_ => Reply(HttpStatusCode.OK, ListBody));
        var catalogue = Build(stub, "shared-key");

        var list = await catalogue.ListAsync("bn", CancellationToken.None);
        var exists = await catalogue.ExistsAsync("path shala", CancellationToken.None);

        list.Should().BeEquivalentTo([new ProgrammeRef("pathshala", "Pathshala"), new ProgrammeRef("old", "Old project")]);
        exists.Should().BeTrue();
        stub.Seen.Select(r => r.PathAndQuery).Should().Equal("/internal/v1/content/projects?limit=100&lang=bn", "/internal/v1/content/projects/path%20shala");
        stub.Seen.Should().OnlyContain(r => r.Key == "shared-key");
        stub.Seen.Should().NotContain(r => r.PathAndQuery.Contains("/api/v1/content") || r.PathAndQuery.Contains("status=all"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task NoHeaderIsSentWhenTheKeyIsNotConfigured(string? key)
    {
        var stub = new Stub(_ => Reply(HttpStatusCode.Unauthorized, ""));
        var catalogue = Build(stub, key);

        await catalogue.ListAsync("en", CancellationToken.None);
        await catalogue.ExistsAsync("pathshala", CancellationToken.None);

        stub.Seen.Should().HaveCount(2).And.OnlyContain(r => r.Key == null);
    }

    [Fact]
    public async Task ExistsAnswersFalseOn404AndTrueOnSuccess()
    {
        (await Build(new Stub(_ => Reply(HttpStatusCode.NotFound, "")), "k").ExistsAsync("gone", CancellationToken.None)).Should().BeFalse();
        (await Build(new Stub(_ => Reply(HttpStatusCode.OK, "{}")), "k").ExistsAsync("here", CancellationToken.None)).Should().BeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task ARefusedOrFailedCallReadsAsCouldNotBeAskedAndNeverAsExisting(HttpStatusCode status)
    {
        var logs = new CapturingLogger();
        var catalogue = Build(new Stub(_ => Reply(status, "")), "secret-key-value", logs);

        (await catalogue.ExistsAsync("pathshala", CancellationToken.None)).Should().BeNull();
        (await catalogue.ListAsync("en", CancellationToken.None)).Should().BeNull();

        logs.Lines.Should().HaveCount(2).And.OnlyContain(l => l.Contains($"{(int)status}", StringComparison.Ordinal));
        logs.Lines.Should().NotContain(l => l.Contains("secret-key-value"), "the key is never logged");
    }

    [Fact]
    public async Task AnUnreachableContentServiceReadsAsCouldNotBeAsked()
    {
        var catalogue = Build(new Stub(_ => throw new HttpRequestException("down")), "k");

        (await catalogue.ListAsync("en", CancellationToken.None)).Should().BeNull();
        (await catalogue.ExistsAsync("pathshala", CancellationToken.None)).Should().BeNull();
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static ProjectCatalogue Build(Stub stub, string? key, CapturingLogger? logs = null) =>
        new(new Factory(stub), new ConfigurationBuilder().AddInMemoryCollection(key is null ? [] : new Dictionary<string, string?> { ["Internal:Key"] = key }).Build(),
            logs ?? new CapturingLogger());

    private sealed record Seen(string PathAndQuery, string? Key);

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public ConcurrentQueue<Seen> SeenQueue { get; } = new();

        public IReadOnlyCollection<Seen> Seen => SeenQueue;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SeenQueue.Enqueue(new Seen(request.RequestUri!.PathAndQuery, request.Headers.TryGetValues("X-Internal-Key", out var values) ? values.Single() : null));
            return Task.FromResult(reply(request));
        }
    }

    private sealed class Factory(Stub stub) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(stub, disposeHandler: false) { BaseAddress = new Uri("http://content.test/") };
    }

    private sealed class CapturingLogger : ILogger<ProjectCatalogue>
    {
        public ConcurrentQueue<string> Queue { get; } = new();

        public IReadOnlyCollection<string> Lines => Queue;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Queue.Enqueue(formatter(state, exception));
    }
}

/// <summary>#268: the internal project feed is not under any gateway route, so a request for it through the gateway never reaches Content.</summary>
public sealed class GatewayInternalContentRoutesTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<string> _contentSeen = new();
    private WebApplication _content = null!;
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<ApiGateway.ApiGatewayTestEntryPoint> _gateway = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _content = builder.Build();
        _content.Run(context =>
        {
            _contentSeen.Enqueue(context.Request.Path + "|" + context.Request.Path.ToUriComponent());
            return context.Response.WriteAsync("content-stub");
        });
        await _content.StartAsync();
        var address = _content.Urls.First().TrimEnd('/') + "/";
        _gateway = new GatewayApiFactory().WithWebHostBuilder(b => b.UseSetting("Services:Content:Url", address));
        _client = _gateway.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _gateway.DisposeAsync();
        await _content.DisposeAsync();
    }

    [Fact]
    public async Task ThePublicContentPathsDoReachTheContentStubSoTheOverrideIsLive()
    {
        using var response = await _client.GetAsync("/api/v1/content/projects");

        (await response.Content.ReadAsStringAsync()).Should().Be("content-stub");
        _contentSeen.Should().ContainSingle().Which.Should().StartWith("/api/v1/content/projects|");
    }

    [Theory]
    [InlineData("/internal/v1/content/projects")]
    [InlineData("/internal/v1/content/projects/pathshala")]
    [InlineData("/api/v1/content/..%2F..%2Finternal/v1/content/projects")]
    [InlineData("/api/v1/content/%2e%2e/%2e%2e/internal/v1/content/projects")]
    [InlineData("/api/v1/content/%2e%2e%2f%2e%2e%2finternal/v1/content/projects")]
    public async Task TheInternalProjectFeedIsNotReachableThroughTheGateway(string path)
    {
        // Positive control: the same gateway does forward a public content path to the stub, so an empty list below means "not routed", not "stub unreachable".
        (await (await _client.GetAsync("/api/v1/content/projects")).Content.ReadAsStringAsync()).Should().Be("content-stub");
        _contentSeen.Clear();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Internal-Key", "feed-key");

        using var response = await _client.SendAsync(request);

        // The stub answers 200 to anything it receives, so the gateway status says nothing here. What matters is where the request landed: never on an /internal path.
        _ = response;
        _contentSeen.Should().NotContain(seen => seen.StartsWith("/internal", StringComparison.OrdinalIgnoreCase), "the internal feed is never forwarded");
        _contentSeen.Should().OnlyContain(seen => seen.StartsWith("/api/v1/content/", StringComparison.Ordinal), "anything forwarded stays under the public content prefix");
    }
}
