using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ContentService.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ContentService.Data;

public enum UpsertOutcome
{
    Created,
    Updated,
    NotFound,
    Invalid,

    /// <summary>`If-Match` did not match the stored version, or another editor saved first.</summary>
    Conflict,

    /// <summary>The change needs a permission the caller lacks (content.publish).</summary>
    Forbidden
}

/// <summary>The outcome of a write. `Code` names the problem for a <see cref="UpsertOutcome.Conflict"/>; null means the default, <see cref="ContentErrorCodes.Conflict"/>.</summary>
public sealed record UpsertResult<T>(UpsertOutcome Outcome, T? Value = default, string? Error = null, string? ETag = null, string? Code = null);

/// <summary>The `code` of a 409 from the content admin API, so clients can tell the cases apart without reading the message.</summary>
public static class ContentErrorCodes
{
    /// <summary>A stale edit: `If-Match` did not match, or another editor saved first.</summary>
    public const string Conflict = "CONFLICT";

    /// <summary>The slug is already used by an item (live or deleted) or a tag.</summary>
    public const string SlugTaken = "SLUG_TAKEN";

    /// <summary>A tag name already belongs to another tag.</summary>
    public const string TagNameTaken = "TAG_NAME_TAKEN";
}

/// <summary>The refusal of a create whose slug an item (live or deleted) already holds, worded the same for every content type.</summary>
public static class SlugConflict
{
    public static string Message(string slug, bool deleted) => deleted
        ? $"The slug '{slug}' belongs to a deleted item and stays reserved. Restore it from the trash, or pick another slug."
        : $"The slug '{slug}' is already used. Use PUT to edit that item, or pick another slug.";

    public static UpsertResult<T> Refusal<T>(string slug, bool deleted) =>
        new(UpsertOutcome.Conflict, Error: Message(slug, deleted), Code: ContentErrorCodes.SlugTaken);

    /// <summary>The refusal of a rename to a slug an item (live or deleted) already holds: one text for the pre-check and for a rename that lost a race.</summary>
    public static UpsertResult<T> RenameRefusal<T>(string newSlug) =>
        new(UpsertOutcome.Conflict, Error: $"The slug '{newSlug}' is already used (a deleted item keeps its slug reserved).", Code: ContentErrorCodes.SlugTaken);
}

/// <summary>Admin entity tags. The version of an item is its `UpdatedAt` (microsecond precision, the database's own), also the EF concurrency token.</summary>
public static class ContentETag
{
    public static string For(DateTimeOffset updatedAt) => $"\"{updatedAt.UtcTicks / 10}\"";

    /// <summary>True when the header is absent (no precondition), `*`, or lists the current tag (weak or strong).</summary>
    public static bool Satisfies(IReadOnlyCollection<string> ifMatch, DateTimeOffset updatedAt)
    {
        if (ifMatch.Count == 0)
        {
            return true;
        }

        var current = For(updatedAt);
        return ifMatch.SelectMany(v => v.Split(',')).Select(t => t.Trim()).Any(t => t == "*" || (t.StartsWith("W/", StringComparison.Ordinal) ? t[2..] : t) == current);
    }
}

/// <summary>Reads and writes content, and maps it to the public and admin shapes. Deleting is soft: the row stays and its slug stays reserved.</summary>
public sealed partial class ContentStore(ContentDbContext db, TimeProvider time, RevisionStore revisions, TranslationPolicy policy)
{
    private const string ProjectActive = "active";
    private static readonly string[] ProjectStatuses = ["active", "draft", "in_review", "scheduled", "archived"];
    private static readonly string[] NewsStatuses = ["published", "draft", "in_review", "scheduled", "archived"];
    private static readonly string[] Languages = ["en", "bn"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$")]
    private static partial Regex SlugPattern();

    // ---- projects

    /// <summary>The public project list: active projects only. A draft, in review, scheduled or archived project is never public.</summary>
    public async Task<List<ProjectItem>> ProjectsAsync(string lang)
    {
        var items = await LiveAsync(ContentTypes.Project);
        return [.. items.Where(i => i.Status == ProjectActive).Select(i => PublicProject(i, lang)).OfType<ProjectItem>()];
    }

    /// <summary>The public project by slug: null unless the project is active, so an unpublished or restored project answers 404 like a missing one.</summary>
    public async Task<ProjectItem?> ProjectAsync(string slug, string lang) =>
        (await LiveAsync(ContentTypes.Project, slug)).Where(i => i.Status == ProjectActive).Select(i => PublicProject(i, lang)).FirstOrDefault(p => p is not null);

    /// <summary>Every live project of any status, for the keyed internal feed (never public). Deleted projects are not included.</summary>
    public async Task<List<ProjectItem>> InternalProjectsAsync(string lang) =>
        [.. (await LiveAsync(ContentTypes.Project)).Select(i => PublicProject(i, lang)).OfType<ProjectItem>()];

    /// <summary>One live project of any status, for the keyed internal feed (never public). Null when it is missing or deleted.</summary>
    public async Task<ProjectItem?> InternalProjectAsync(string slug, string lang) =>
        (await LiveAsync(ContentTypes.Project, slug)).Select(i => PublicProject(i, lang)).FirstOrDefault(p => p is not null);

    public async Task<List<ProjectAdminView>> AdminProjectsAsync() => [.. (await LiveAsync(ContentTypes.Project)).Select(ToProjectAdminView)];

    public async Task<ProjectAdminView?> AdminProjectAsync(string slug) =>
        (await LiveAsync(ContentTypes.Project, slug)).Select(ToProjectAdminView).FirstOrDefault();

    public async Task<UpsertResult<ProjectItem>> UpsertProjectAsync(string slug, ProjectUpsertRequest request, bool mustExist, IReadOnlyCollection<string>? ifMatch = null, bool canPublish = true)
    {
        if (Validate(slug, request.Status, ProjectStatuses, request.Translations.Select(t => (t.Lang, t.Title))) is { } error)
        {
            return new UpsertResult<ProjectItem>(UpsertOutcome.Invalid, Error: error);
        }

        if (!mustExist && await SlugDeletedAsync(ContentTypes.Project, slug) is { } taken)
        {
            return SlugConflict.Refusal<ProjectItem>(slug, deleted: taken);
        }

        var (item, created) = await LoadForUpsertAsync(ContentTypes.Project, slug, mustExist);
        if (item is null)
        {
            return new UpsertResult<ProjectItem>(UpsertOutcome.NotFound);
        }

        if (!created && ifMatch is not null && !ContentETag.Satisfies(ifMatch, item.UpdatedAt))
        {
            return new UpsertResult<ProjectItem>(UpsertOutcome.Conflict);
        }

        if (StatusRules.GuardUpsert(created ? null : item.Status, request.Status, canPublish) is { } guard)
        {
            return new UpsertResult<ProjectItem>(guard.Outcome, Error: guard.Error);
        }

        item.Status = request.Status;
        item.ScheduledPublishAt = request.Status == StatusRules.Scheduled ? item.ScheduledPublishAt : null;
        item.Project ??= new ProjectEntity();
        item.Project.ImageUrl = request.ImageUrl ?? string.Empty;
        item.Project.Icon = request.Icon ?? string.Empty;
        ReplaceTranslations(item, request.Translations.Select(t => new ContentTranslationEntity
        {
            ContentItemId = item.Id,
            Lang = t.Lang,
            Title = t.Title,
            Summary = t.ShortDescription ?? string.Empty,
            Body = t.FullDescription ?? string.Empty,
            AttributesJson = JsonSerializer.Serialize(new ProjectAttributes(t.ShortTitle ?? t.Title, t.Category ?? request.Category ?? string.Empty, t.Year ?? request.Year ?? string.Empty), Json)
        }));
        if (await SaveAsync<ProjectItem>(item, created) is { } failed)
        {
            return failed;
        }

        await revisions.RecordAsync(item.Id, created ? "create" : "update");

        return new UpsertResult<ProjectItem>(created ? UpsertOutcome.Created : UpsertOutcome.Updated, ToProjectItems(item).First(), ETag: ContentETag.For(item.UpdatedAt));
    }

    // ---- news

    public async Task<List<NewsItem>> NewsAsync(string lang) =>
        [.. (await LiveAsync(ContentTypes.News)).Where(i => i.Status == "published").Select(i => PublicNews(i, lang)).OfType<NewsItem>()];

    public async Task<NewsItem?> NewsItemAsync(string slug, string lang) =>
        (await LiveAsync(ContentTypes.News, slug)).Where(i => i.Status == "published").Select(i => PublicNews(i, lang)).FirstOrDefault(n => n is not null);

    public async Task<List<NewsAdminView>> AdminNewsAsync() => [.. (await LiveAsync(ContentTypes.News)).Select(ToNewsAdminView)];

    public async Task<NewsAdminView?> AdminNewsItemAsync(string slug) =>
        (await LiveAsync(ContentTypes.News, slug)).Select(ToNewsAdminView).FirstOrDefault();

    public async Task<UpsertResult<NewsItem>> UpsertNewsAsync(string slug, NewsUpsertRequest request, bool mustExist, IReadOnlyCollection<string>? ifMatch = null, bool canPublish = true)
    {
        if (Validate(slug, request.Status, NewsStatuses, request.Translations.Select(t => (t.Lang, t.Title))) is { } error)
        {
            return new UpsertResult<NewsItem>(UpsertOutcome.Invalid, Error: error);
        }

        if (!mustExist && await SlugDeletedAsync(ContentTypes.News, slug) is { } taken)
        {
            return SlugConflict.Refusal<NewsItem>(slug, deleted: taken);
        }

        var (item, created) = await LoadForUpsertAsync(ContentTypes.News, slug, mustExist);
        if (item is null)
        {
            return new UpsertResult<NewsItem>(UpsertOutcome.NotFound);
        }

        if (!created && ifMatch is not null && !ContentETag.Satisfies(ifMatch, item.UpdatedAt))
        {
            return new UpsertResult<NewsItem>(UpsertOutcome.Conflict);
        }

        if (StatusRules.GuardUpsert(created ? null : item.Status, request.Status, canPublish) is { } guard)
        {
            return new UpsertResult<NewsItem>(guard.Outcome, Error: guard.Error);
        }

        var publishedAt = request.PublishedAt ?? item.PublishedAt ?? time.GetUtcNow();
        item.Status = request.Status;
        item.ScheduledPublishAt = request.Status == StatusRules.Scheduled ? item.ScheduledPublishAt : null;
        item.PublishedAt = publishedAt;
        item.News ??= new NewsArticleEntity();
        item.News.ImageUrl = request.ImageUrl ?? string.Empty;
        ReplaceTranslations(item, request.Translations.Select(t => new ContentTranslationEntity
        {
            ContentItemId = item.Id,
            Lang = t.Lang,
            Title = t.Title,
            Summary = t.Summary ?? string.Empty,
            Body = string.Join("\n\n", t.Content ?? []),
            AttributesJson = JsonSerializer.Serialize(new NewsAttributes(t.Date ?? publishedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), t.Tags ?? []), Json)
        }));
        if (await SaveAsync<NewsItem>(item, created) is { } failed)
        {
            return failed;
        }

        await revisions.RecordAsync(item.Id, created ? "create" : "update");

        return new UpsertResult<NewsItem>(created ? UpsertOutcome.Created : UpsertOutcome.Updated, ToNewsItems(item).First(), ETag: ContentETag.For(item.UpdatedAt));
    }

    // ---- shared

    public async Task<bool> DeleteAsync(string type, string slug)
    {
        var item = await db.Items.FirstOrDefaultAsync(i => i.Type == type && i.Slug == slug && i.DeletedAt == null);
        if (item is null)
        {
            return false;
        }

        item.DeletedAt = Now();
        item.UpdatedAt = item.DeletedAt.Value;
        await db.SaveChangesAsync();
        return true;
    }

    public Task<bool> AnyAsync() => db.Items.AnyAsync();

    private async Task<List<ContentItemEntity>> LiveAsync(string type, string? slug = null)
    {
        var query = db.Items.AsNoTracking().AsSplitQuery()
            .Include(i => i.Translations).Include(i => i.Project).Include(i => i.News)
            .Where(i => i.Type == type && i.DeletedAt == null);
        if (slug is not null)
        {
            query = query.Where(i => i.Slug == slug);
        }

        var items = await query.ToListAsync();
        // Sorted in memory: SQLite (the test provider) cannot order by DateTimeOffset. Newest news first, projects in curated order.
        return type == ContentTypes.News
            ? [.. items.OrderByDescending(i => i.PublishedAt).ThenBy(i => i.SortOrder)]
            : [.. items.OrderBy(i => i.SortOrder).ThenBy(i => i.Slug, StringComparer.Ordinal)];
    }

    /// <summary>Whether an item of this type holds the slug: null when it is free, false for a live item, true for a deleted one (its slug stays reserved).</summary>
    private async Task<bool?> SlugDeletedAsync(string type, string slug) =>
        await db.Items.AsNoTracking().Where(i => i.Type == type && i.Slug == slug).Select(i => (bool?)(i.DeletedAt != null)).FirstOrDefaultAsync();

    /// <summary>The live item to update, or a new one to create. A create never reuses a row: a taken slug was refused before this point.</summary>
    private async Task<(ContentItemEntity? Item, bool Created)> LoadForUpsertAsync(string type, string slug, bool mustExist)
    {
        if (mustExist)
        {
            var existing = await db.Items.Include(i => i.Translations).Include(i => i.Project).Include(i => i.News)
                .FirstOrDefaultAsync(i => i.Type == type && i.Slug == slug && i.DeletedAt == null);
            return (existing, false);
        }

        var now = time.GetUtcNow();
        var maxOrder = (await db.Items.Where(i => i.Type == type).Select(i => (int?)i.SortOrder).MaxAsync()) ?? -1;
        var item = new ContentItemEntity
        {
            Id = $"cnt_{Guid.NewGuid():N}",
            Type = type,
            Slug = slug,
            SortOrder = maxOrder + 1,
            CreatedAt = now
        };
        db.Items.Add(item);
        return (item, true);
    }

    private void ReplaceTranslations(ContentItemEntity item, IEnumerable<ContentTranslationEntity> incoming)
    {
        var next = incoming.ToList();
        foreach (var gone in item.Translations.Where(t => next.All(n => n.Lang != t.Lang)).ToList())
        {
            item.Translations.Remove(gone);
            db.Translations.Remove(gone);
        }

        foreach (var translation in next)
        {
            var current = item.Translations.FirstOrDefault(t => t.Lang == translation.Lang);
            if (current is null)
            {
                item.Translations.Add(translation);
            }
            else
            {
                current.Title = translation.Title;
                current.Summary = translation.Summary;
                current.Body = translation.Body;
                current.AttributesJson = translation.AttributesJson;
            }
        }
    }

    /// <summary>
    /// Saves the item. Null on success; a conflict when another editor saved it first (the `UpdatedAt` concurrency token no longer matched),
    /// or, for a create that lost a race to the unique (Type, Slug) index, the same SLUG_TAKEN refusal as a create that found the slug taken.
    /// </summary>
    private async Task<UpsertResult<T>?> SaveAsync<T>(ContentItemEntity item, bool created)
    {
        item.UpdatedAt = Now();
        if (created)
        {
            item.CreatedAt = item.UpdatedAt;
        }

        try
        {
            await db.SaveChangesAsync();
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            return new UpsertResult<T>(UpsertOutcome.Conflict);
        }
        catch (DbUpdateException) when (created)
        {
            // Another create of the same slug saved between the check and this save. Any other database error is not ours to swallow.
            if (await SlugDeletedAsync(item.Type, item.Slug) is { } taken)
            {
                return SlugConflict.Refusal<T>(item.Slug, deleted: taken);
            }

            throw;
        }
    }

    // Truncated to microseconds, what PostgreSQL stores, so the in-memory value and the persisted one give the same ETag.
    private DateTimeOffset Now() => new(time.GetUtcNow().UtcTicks / 10 * 10, TimeSpan.Zero);

    /// <summary>The current ETag of a live item, or null when it does not exist.</summary>
    public async Task<string?> ETagAsync(string type, string slug)
    {
        var updatedAt = await db.Items.AsNoTracking().Where(i => i.Type == type && i.Slug == slug && i.DeletedAt == null)
            .Select(i => (DateTimeOffset?)i.UpdatedAt).FirstOrDefaultAsync();
        return updatedAt is null ? null : ContentETag.For(updatedAt.Value);
    }

    private static string? Validate(string slug, string status, string[] allowedStatuses, IEnumerable<(string Lang, string Title)> translations)
    {
        if (string.IsNullOrWhiteSpace(slug) || slug.Length > 120 || !SlugPattern().IsMatch(slug))
        {
            return "slug must be lowercase letters, digits and hyphens (at most 120 characters).";
        }

        if (!allowedStatuses.Contains(status))
        {
            return $"status must be one of: {string.Join(", ", allowedStatuses)}.";
        }

        var list = translations.ToList();
        if (list.Count == 0)
        {
            return "At least one translation is required.";
        }

        if (list.Any(t => !Languages.Contains(t.Lang)) || list.Select(t => t.Lang).Distinct().Count() != list.Count)
        {
            return "Each translation needs a distinct lang of en or bn.";
        }

        return list.Any(t => string.IsNullOrWhiteSpace(t.Title)) ? "Every translation needs a title." : null;
    }

    // ---- mapping

    /// <summary>The project as a reader of <paramref name="lang"/> sees it under the fallback rules, or null when it is hidden for them.</summary>
    private ProjectItem? PublicProject(ContentItemEntity item, string lang)
    {
        var choice = policy.Choose([.. item.Translations.Select(t => t.Lang)], lang);
        if (choice is null)
        {
            return null;
        }

        var project = ToProjectItems(item).First(p => p.Lang == choice.ContentLang);
        if (!choice.Pending)
        {
            return project;
        }

        project = project with { TranslationPending = true, RequestedLang = lang };
        return choice.Placeholder ? project with { ShortDescription = string.Empty, FullDescription = string.Empty } : project;
    }

    private NewsItem? PublicNews(ContentItemEntity item, string lang)
    {
        var choice = policy.Choose([.. item.Translations.Select(t => t.Lang)], lang);
        if (choice is null)
        {
            return null;
        }

        var news = ToNewsItems(item).First(n => n.Lang == choice.ContentLang);
        if (!choice.Pending)
        {
            return news;
        }

        news = news with { TranslationPending = true, RequestedLang = lang };
        return choice.Placeholder ? news with { Summary = string.Empty, Content = [] } : news;
    }

    private static List<ProjectItem> ToProjectItems(ContentItemEntity item) =>
    [
        .. item.Translations.OrderBy(t => t.Lang, StringComparer.Ordinal).Select(t =>
        {
            var attributes = ReadAttributes<ProjectAttributes>(t) ?? new ProjectAttributes(t.Title, string.Empty, string.Empty);
            return new ProjectItem(item.Slug, item.Slug, t.Lang, t.Title, attributes.ShortTitle ?? t.Title, t.Summary, t.Body,
                item.Project?.ImageUrl ?? string.Empty, attributes.Category ?? string.Empty, attributes.Year ?? string.Empty,
                item.Status, item.Project?.Icon ?? string.Empty, item.UpdatedAt);
        })
    ];

    private static List<NewsItem> ToNewsItems(ContentItemEntity item) =>
    [
        .. item.Translations.OrderBy(t => t.Lang, StringComparer.Ordinal).Select(t =>
        {
            var attributes = ReadAttributes<NewsAttributes>(t) ?? new NewsAttributes(string.Empty, []);
            return new NewsItem(item.Slug, item.Slug, t.Lang, t.Title, t.Summary, Paragraphs(t.Body), item.News?.ImageUrl ?? string.Empty,
                attributes.Date ?? string.Empty, item.PublishedAt ?? item.CreatedAt, item.Status, attributes.Tags ?? []);
        })
    ];

    private static ProjectAdminView ToProjectAdminView(ContentItemEntity item)
    {
        var translations = ToProjectItems(item);
        var lead = translations.FirstOrDefault(t => t.Lang == "en") ?? translations.FirstOrDefault();
        return new ProjectAdminView(item.Slug, item.Project?.ImageUrl ?? string.Empty, lead?.Category ?? string.Empty, lead?.Year ?? string.Empty,
            item.Status, item.Project?.Icon ?? string.Empty,
            [.. translations.Select(t => new ProjectTranslationView(t.Lang, t.Title, t.ShortTitle, t.ShortDescription, t.FullDescription, t.Category, t.Year))],
            TranslationCompleteness.Evaluate(ContentTypes.Project, item.Translations));
    }

    private static NewsAdminView ToNewsAdminView(ContentItemEntity item) =>
        new(item.Slug, item.News?.ImageUrl ?? string.Empty, item.PublishedAt ?? item.CreatedAt, item.Status,
            [.. ToNewsItems(item).Select(n => new NewsTranslationView(n.Lang, n.Title, n.Summary, n.Content, n.Date, n.Tags))],
            TranslationCompleteness.Evaluate(ContentTypes.News, item.Translations));

    private static List<string> Paragraphs(string body) =>
        [.. body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static T? ReadAttributes<T>(ContentTranslationEntity translation) where T : class =>
        JsonSerializer.Deserialize<T>(translation.AttributesJson, Json);

    private sealed record ProjectAttributes(string? ShortTitle, string? Category, string? Year);

    private sealed record NewsAttributes(string? Date, List<string>? Tags);
}
