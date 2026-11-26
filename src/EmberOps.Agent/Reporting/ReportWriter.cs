using System.Text.Json;
using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Indexing.Search;
using EmberOps.Redaction;
using EmberOps.Reports;

namespace EmberOps.Agent.Reporting;

/// <summary>
/// Answers the citation validator from the case file (evidence items and their files) and the code index
/// (repository files and their lengths).
/// </summary>
public sealed class CaseCitationSource(CaseFile cf, CodeQueries? code) : ICitationSource
{
    private readonly Dictionary<string, int?> _lineCounts = new(StringComparer.OrdinalIgnoreCase);

    public bool EvidenceExists(string evidenceId) => cf.Evidence.Any(e => e.Id.ToString().Equals(evidenceId, StringComparison.OrdinalIgnoreCase));

    public int? EvidenceLineCount(string evidenceId)
    {
        var item = cf.Evidence.FirstOrDefault(e => e.Id.ToString().Equals(evidenceId, StringComparison.OrdinalIgnoreCase));
        return item is null ? null : Lines(item.Path);
    }

    public int? CodeFileLineCount(string path, out string? resolved)
    {
        resolved = null;
        var root = code?.RepoRoot;
        if (code is null || root is null)
        {
            return null;
        }

        // Indexed source files first (exact, or a unique suffix like RefundProcessor.cs), then any other file
        // under the repository root (appsettings.json isn't a source file but is a fair thing to cite).
        var matches = code.FindFiles(path);
        if (matches.Count == 1 || (matches.Count > 1 && matches[0].Equals(path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))
        {
            resolved = matches[0];
        }
        else if (matches.Count == 0 && !Path.IsPathRooted(path) && !path.Contains("..", StringComparison.Ordinal)
            && File.Exists(Path.Combine(root, path)))
        {
            resolved = path.Replace('\\', '/');
        }

        return resolved is null ? null : Lines(Path.Combine(root, resolved));
    }

    private int? Lines(string path)
    {
        if (!_lineCounts.TryGetValue(path, out var n))
        {
            _lineCounts[path] = n = File.Exists(path) ? File.ReadLines(path).Count() : null;
        }

        return n;
    }
}

/// <summary>Validates and renders the case's report to <c>.emberops/cases/&lt;id&gt;/report.md</c>.</summary>
public static class ReportWriter
{
    public static string Write(CaseFile cf, CaseStore store, CodeQueries? code, PseudonymMap? pseudonyms, PricingOptions pricing, string? stoppedBecause = null)
    {
        if (cf.Report is not { } json)
        {
            throw new InvalidOperationException($"Case {cf.Id} has no report yet.");
        }

        var report = InvestigationReport.FromJson(json);
        var problems = new CitationValidator(new CaseCitationSource(cf, code)).Validate(report);

        var input = cf.Steps.Sum(s => s.InputTokens);
        var output = cf.Steps.Sum(s => s.OutputTokens);
        var cost = cf.Steps.Sum(s => pricing.Cost(s.InputTokens, s.OutputTokens));
        var steps = cf.Steps.Select(s => s.IsTextOnly
            ? "(text reply, no tool call)"
            : string.Join("; ", s.Calls.Select(c => c.Summary))).ToList();

        var markdown = MarkdownRenderer.Render(report, problems,
            new ReportContext(cf.Id, steps, input, output, cost, pseudonyms is null ? null : pseudonyms.Restore, stoppedBecause));

        var path = Path.Combine(store.DirectoryFor(cf.Id), "report.md");
        File.WriteAllText(path, markdown);
        File.WriteAllText(Path.Combine(store.DirectoryFor(cf.Id), "report.json"),
            pseudonyms is null ? json.GetRawText() : pseudonyms.Restore(JsonSerializer.Serialize(json)));
        return path;
    }
}
