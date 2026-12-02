using Microsoft.EntityFrameworkCore;
using ReportingService.Data;

namespace ReportingService.Reports;

/// <summary>
/// The metric keys a saved `aggregate-series` report may name: every key the services' aggregate feeds emit (listed here, so a report can be saved before the first nightly refresh)
/// plus any key the warehouse already holds. Names are compared exactly (ordinal, case-sensitive), the way the series query compares them. A test scans the feeds' sources and fails
/// when a producer emits a name that is not listed here.
/// </summary>
public static class ReportMetrics
{
    /// <summary>The longest part of a refused name that is repeated back to the caller.</summary>
    public const int MaxEchoLength = 80;

    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        // Finance
        "donations.confirmed.amount",
        "donations.confirmed.count",
        "expenses.ledger.amount",
        "budget.planned.amount",
        // Membership
        "members.joined",
        "applications.received",
        "volunteer.minutes.approved",
        "sessions.delivered",
        "sessions.attendance",
        "students.enrolled.snapshot",
        "institutions.engaged.snapshot",
        // Content
        "content.published",
        "content.pipeline.snapshot",
        "events.registrations",
        "events.attended",
        // Cta
        "inbox.received",
        "inbox.first_responded",
        "inbox.closed",
        "inbox.open.snapshot"
    };

    /// <summary>True when the exact key is listed or already has rows in the warehouse.</summary>
    public static async Task<bool> IsKnownAsync(ReportingDbContext db, string metric, CancellationToken ct) =>
        Known.Contains(metric) || await db.AggregatePoints.AsNoTracking().AnyAsync(p => p.Metric == metric, ct);

    /// <summary>A refused name as it may be repeated back: control characters removed, at most <see cref="MaxEchoLength"/> characters.</summary>
    public static string Echo(string metric)
    {
        var clean = new System.Text.StringBuilder();
        foreach (var rune in metric.EnumerateRunes())
        {
            // Per code point, so astral format characters (tag characters, variation selectors) are dropped too, and a pair is never cut at the cap.
            if (System.Text.Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.Surrogate
                or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned
                || rune.Value is (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF))
            {
                continue;
            }

            if (clean.Length + rune.Utf16SequenceLength > MaxEchoLength)
            {
                break;
            }

            clean.Append(rune.ToString());
        }

        return clean.ToString();
    }
}
