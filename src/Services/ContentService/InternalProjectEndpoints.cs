using ContentService.Data;
using KJWebsite.BuildingBlocks;
using KJWebsite.BuildingBlocks.Aggregates;
using static ContentService.ContentHttp;

namespace ContentService;

/// <summary>
/// The project feed for other services (Sponsorship names and checks programmes with it). It shows projects of every status, so it is never public:
/// it needs the shared key (`Internal:Key`, header `X-Internal-Key`), is closed when no key is configured, is not under any gateway route, not in the
/// OpenAPI contract and not cached. Deleted projects are never returned.
/// </summary>
public static class InternalProjectEndpoints
{
    public const string ListRoute = "/internal/v1/content/projects";
    public const string ItemRoute = "/internal/v1/content/projects/{slug}";

    public static void MapInternalProjects(this WebApplication app)
    {
        app.MapGet(ListRoute, async (HttpRequest request, ContentStore store, string? lang, int? limit, int? offset) =>
        {
            var resolvedLanguage = LanguageResolver.Resolve(lang, request.Headers.AcceptLanguage.ToString());
            if (!TryReadPaging(limit, offset, out var safeLimit, out var safeOffset))
            {
                return ApiError.Create(request.HttpContext, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "Invalid paging values.");
            }

            request.HttpContext.Response.Headers.CacheControl = "no-store";
            return Results.Ok(Page(await store.InternalProjectsAsync(resolvedLanguage), safeLimit, safeOffset, resolvedLanguage));
        })
        .WithName("InternalListProjects")
        .RequireInternalKey()
        .ExcludeFromDescription()
        .AllowAnonymous();

        app.MapGet(ItemRoute, async (HttpRequest request, ContentStore store, string slug, string? lang) =>
        {
            var resolvedLanguage = LanguageResolver.Resolve(lang, request.Headers.AcceptLanguage.ToString());
            var item = await store.InternalProjectAsync(slug, resolvedLanguage);
            if (item is null)
            {
                return ApiError.Create(request.HttpContext, StatusCodes.Status404NotFound, "NOT_FOUND", "Project not found.");
            }

            request.HttpContext.Response.Headers.CacheControl = "no-store";
            return Results.Ok(item);
        })
        .WithName("InternalGetProject")
        .RequireInternalKey()
        .ExcludeFromDescription()
        .AllowAnonymous();
    }
}
