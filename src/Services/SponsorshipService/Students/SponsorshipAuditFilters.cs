using System.Text.Json;
using KJWebsite.BuildingBlocks.Auditing;
using Microsoft.EntityFrameworkCore;
using SponsorshipService.Data;

namespace SponsorshipService.Students;

/// <summary>
/// The `studentId` and `donorId` filters of the Sponsorship audit log (#245). Consent events are recorded with the id "new" (the row did not
/// exist yet), and a link update or unlink carries neither id, so a plain `entityId` search misses them. These filters match the id inside the
/// recorded before/after JSON and, for link and frozen-copy rows, through the link the row belongs to.
/// </summary>
public static class SponsorshipAuditFilters
{
    public const string StudentIdName = "studentId";
    public const string DonorIdName = "donorId";

    // The audit interceptor writes before/after with these options, so a token built the same way is byte-identical to what is stored.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<AuditQueryFilter<SponsorshipDbContext>> All { get; } =
    [
        new(StudentIdName,
            "Everything recorded about one student (the student, their consents, photo and form changes, and every link or frozen copy for them, including updates and unlinks). A consent shows id `new`, so find it here.",
            ByStudent),
        new(DonorIdName,
            "Every link and frozen copy for one donor (including updates and unlinks), plus any event whose recorded values name that donor.",
            ByDonor)
    ];

    private static IQueryable<AuditEvent> ByStudent(SponsorshipDbContext db, IQueryable<AuditEvent> query, string studentId)
    {
        var token = Token(StudentIdName, studentId);
        var links = db.Set<LinkEntity>().Where(l => l.StudentId == studentId).Select(l => l.Id);
        return query.Where(e =>
            (e.Before != null && e.Before.Contains(token)) ||
            (e.After != null && e.After.Contains(token)) ||
            (e.Entity == "Student" && e.EntityId == studentId) ||
            ((e.Entity == "Link" || e.Entity == "FrozenCopy") && links.Contains(e.EntityId)));
    }

    private static IQueryable<AuditEvent> ByDonor(SponsorshipDbContext db, IQueryable<AuditEvent> query, string donorId)
    {
        var token = Token(DonorIdName, donorId);
        var links = db.Set<LinkEntity>().Where(l => l.DonorId == donorId).Select(l => l.Id);
        return query.Where(e =>
            (e.Before != null && e.Before.Contains(token)) ||
            (e.After != null && e.After.Contains(token)) ||
            ((e.Entity == "Link" || e.Entity == "FrozenCopy") && links.Contains(e.EntityId)));
    }

    /// <summary>
    /// The exact JSON text of one property, such as `"studentId":"stu_1"`. The closing quote anchors the value (`stu_1` never matches
    /// `stu_10`), the opening quote anchors the name, and a quote inside another string is escaped (as `\u0022`), so a value cannot imitate the token.
    /// `Contains` is translated to a literal, escaped substring search on both providers, so `%`, `_` and `\` are plain characters.
    /// </summary>
    internal static string Token(string property, string value) => $"\"{property}\":{JsonSerializer.Serialize(value, Json)}";
}
