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

    /// <summary>Lines shown around a cited range in the HTML report.</summary>
    private const int ExcerptContext = 2;

    /// <summary>A cited range longer than this is cut; a ref to a whole item shows its first lines.</summary>
    private const int MaxExcerptLines = 40;

    /// <summary>
    /// The lines a valid reference cites, with <see cref="ExcerptContext"/> lines around them, read from the local files.
    /// Null for a ref that doesn't resolve, a whole code file, or evidence with no file (a typed answer).
    /// </summary>
    public Excerpt? Excerpt(string reference)
    {
        if (CitationValidator.Parse(reference) is not { } r)
        {
            return null;
        }

        string? path;
        string source;
        if (r.IsEvidence)
        {
            var item = cf.Evidence.FirstOrDefault(e => e.Id.ToString().Equals(r.Target, StringComparison.OrdinalIgnoreCase));
            (path, source) = (item?.Path, item is null ? r.Target : $"{item.Id} {item.Name}");
        }
        else
        {
            if (r.Start is null || CodeFileLineCount(r.Target, out var resolved) is null || resolved is null || code?.RepoRoot is not { } root)
            {
                return null;
            }

            (path, source) = (Path.Combine(root, resolved), resolved);
        }

        if (path is null || !File.Exists(path))
        {
            return null;
        }

        var lines = File.ReadAllLines(path);
        if (lines.Length == 0)
        {
            return null;
        }

        var (hitStart, hitEnd) = (r.Start ?? 0, r.End ?? 0);
        var first = r.Start is null ? 1 : Math.Max(1, hitStart - ExcerptContext);
        var last = r.Start is null ? MaxExcerptLines : Math.Min(hitEnd + ExcerptContext, first + MaxExcerptLines - 1);
        last = Math.Min(last, lines.Length);
        if (first > last)
        {
            return null;
        }

        return new Excerpt(source, first, lines[(first - 1)..last], hitStart, hitEnd);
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

/// <summary>
/// Validates and renders the case's report to <c>.emberops/cases/&lt;id&gt;/</c>: <c>report.md</c>, <c>report.html</c>
/// (self-contained, evidence rows open to the cited lines) and <c>report.json</c>.
/// </summary>
public static class ReportWriter
{
    /// <summary>The appendix numbers for a case: its steps, tokens and cost at <paramref name="pricing"/>.</summary>
    public static ReportContext Context(CaseFile cf, PricingOptions pricing, PseudonymMap? pseudonyms, string? stoppedBecause = null)
    {
        var steps = cf.Steps.Select(s => s.IsTextOnly
            ? "(text reply, no tool call)"
            : string.Join("; ", s.Calls.Select(c => c.Summary))).ToList();
        return new ReportContext(
            cf.Id,
            steps,
            cf.Steps.Sum(s => s.InputTokens),
            cf.Steps.Sum(s => s.OutputTokens),
            cf.Steps.Sum(s => pricing.Cost(s.InputTokens, s.OutputTokens)),
            pseudonyms is null ? null : pseudonyms.Restore,
            stoppedBecause);
    }

    /// <summary>The report as one self-contained HTML file. <paramref name="report"/> may already hold real values.</summary>
    public static string Html(CaseFile cf, InvestigationReport report, CodeQueries? code, ReportContext context)
    {
        var source = new CaseCitationSource(cf, code);
        var problems = new CitationValidator(source).Validate(report);
        return HtmlRenderer.Render(report, problems, context, source.Excerpt);
    }

    public static string Write(CaseFile cf, CaseStore store, CodeQueries? code, PseudonymMap? pseudonyms, PricingOptions pricing, string? stoppedBecause = null)
    {
        if (cf.Report is not { } json)
        {
            throw new InvalidOperationException($"Case {cf.Id} has no report yet.");
        }

        var report = InvestigationReport.FromJson(json);
        var source = new CaseCitationSource(cf, code);
        var problems = new CitationValidator(source).Validate(report);
        var context = Context(cf, pricing, pseudonyms, stoppedBecause);

        var path = Path.Combine(store.DirectoryFor(cf.Id), "report.md");
        File.WriteAllText(path, MarkdownRenderer.Render(report, problems, context));
        File.WriteAllText(Path.Combine(store.DirectoryFor(cf.Id), "report.html"), HtmlRenderer.Render(report, problems, context, source.Excerpt));
        File.WriteAllText(Path.Combine(store.DirectoryFor(cf.Id), "report.json"),
            pseudonyms is null ? json.GetRawText() : pseudonyms.Restore(JsonSerializer.Serialize(json)));
        return path;
    }
}
