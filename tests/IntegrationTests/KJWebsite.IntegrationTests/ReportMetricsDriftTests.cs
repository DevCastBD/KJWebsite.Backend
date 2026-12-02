using System.Text.RegularExpressions;
using FluentAssertions;
using ReportingService.Reports;

namespace KJWebsite.IntegrationTests;

/// <summary>
/// Keeps `ReportMetrics.Known` in step with what the services' aggregate feeds emit. It reads the producers' source (the four files that build an `AggregateBatch`) and collects
/// the metric name of every `new AggregatePoint(...)` and `points.Add(new(...))`, resolving a name given as a `const string` in the same file. It cannot see a name built at run
/// time, a producer in a file that does not build an `AggregateBatch`, or a service outside src/Services. It also misses producer shapes the pattern does not match: a named
/// argument (`Metric: "x"`), a collection expression (`[new("x", ...)]`), `yield return new(...)`, and points added with AddRange. A name given as a constant in another file is
/// reported as unresolved, so that one fails loudly. The floor checks below fail if the scan stops finding the producers it knows about, which catches a producer being rewritten
/// into one of the unseen shapes only while at least 19 names are still found.
/// </summary>
public sealed partial class ReportMetricsDriftTests
{
    [GeneratedRegex(@"(?:new\s+AggregatePoint\(|\.Add\(new\()\s*(?:""(?<literal>[^""]+)""|(?<ident>[A-Za-z_]\w*))\s*,")]
    private static partial Regex PointStart();

    [GeneratedRegex(@"const\s+string\s+(?<name>\w+)\s*=\s*""(?<value>[^""]+)""")]
    private static partial Regex StringConstant();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "KJWebsite.Backend.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("The repository root (KJWebsite.Backend.slnx) was not found above the test binaries.");
    }

    private static Dictionary<string, string[]> EmittedByFile()
    {
        var services = Path.Combine(RepositoryRoot(), "src", "Services");
        var result = new Dictionary<string, string[]>();
        foreach (var path in Directory.EnumerateFiles(services, "*.cs", SearchOption.AllDirectories)
                     .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            var text = File.ReadAllText(path);
            if (!text.Contains("AggregateBatch(", StringComparison.Ordinal))
            {
                continue;
            }

            var constants = StringConstant().Matches(text).ToDictionary(m => m.Groups["name"].Value, m => m.Groups["value"].Value, StringComparer.Ordinal);
            var names = new List<string>();
            foreach (Match match in PointStart().Matches(text))
            {
                names.Add(match.Groups["literal"].Success
                    ? match.Groups["literal"].Value
                    : constants.TryGetValue(match.Groups["ident"].Value, out var value) ? value : $"<unresolved {match.Groups["ident"].Value} in {Path.GetFileName(path)}>");
            }

            result[Path.GetRelativePath(services, path)] = [.. names];
        }

        return result;
    }

    [Fact]
    public void TheScanFindsTheFourProducersAndAllTheNamesTheyEmitToday()
    {
        var emitted = EmittedByFile();
        emitted.Keys.Select(k => k.Split(Path.DirectorySeparatorChar)[0]).Should().BeEquivalentTo("ContentService", "CtaSubmissionService", "FinanceService", "MembershipService");
        emitted.Values.SelectMany(n => n).Distinct().Should().HaveCountGreaterThanOrEqualTo(19, "the producers emit at least the 19 names known when the list was written");
    }

    [Fact]
    public void EveryMetricNameAProducerEmitsIsListedInReportMetrics()
    {
        var emitted = EmittedByFile();
        var unlisted = emitted.SelectMany(e => e.Value.Select(name => (File: e.Key, Name: name))).Where(e => !ReportMetrics.Known.Contains(e.Name)).ToList();
        unlisted.Should().BeEmpty("a name a feed emits must be added to ReportMetrics.Known (src/Services/ReportingService/Reports/ReportMetrics.cs), or saving a report on it is refused until the first refresh: "
            + string.Join(", ", unlisted.Select(u => $"{u.Name} ({u.File})")));
    }

    [Fact]
    public void EveryListedMetricIsStillEmittedByAProducer()
    {
        var emitted = EmittedByFile().Values.SelectMany(n => n).ToHashSet(StringComparer.Ordinal);
        ReportMetrics.Known.Where(k => !emitted.Contains(k)).Should().BeEmpty("a listed name no feed emits any more should be removed from ReportMetrics.Known");
    }
}
