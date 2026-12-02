using System.Text.Json;
using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Model;
using EmberOps.Agent.Reporting;
using EmberOps.Indexing.Search;
using EmberOps.Redaction;
using EmberOps.Reports;
using Markdig;
using Microsoft.Extensions.Options;

namespace EmberOps.Web.Services;

/// <summary>A finished case's report, as the Report page shows it.</summary>
/// <param name="Problems">Citations that don't resolve to evidence or code; marked on the page.</param>
/// <param name="MarkdownHtml"><c>report.md</c> rendered to HTML.</param>
public sealed record ReportView(
    string CaseId,
    string TicketId,
    InvestigationReport Report,
    IReadOnlyList<CitationProblem> Problems,
    string Markdown,
    string MarkdownHtml,
    int Steps,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    string Model,
    IReadOnlyDictionary<string, Excerpt> Excerpts);

/// <summary>Reads <c>report.json</c> and <c>report.md</c> from a case folder. Works for any case on disk, running or not.</summary>
public sealed class ReportLoader(CaseStore cases, IOptions<PricingOptions> pricing, IOptions<EmberOptions> ember)
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml().Build(); // model text: no raw HTML

    public string MarkdownPath(string caseId) => Path.Combine(cases.DirectoryFor(caseId), "report.md");

    /// <summary>
    /// The report as one self-contained HTML file, rendered now from <c>report.json</c> (so cases finished before
    /// <c>report.html</c> existed get one too). Null when the case has no report.
    /// </summary>
    public string? Html(string caseId)
    {
        if (!IsCaseId(caseId) || !File.Exists(Path.Combine(cases.DirectoryFor(caseId), "report.json")))
        {
            return null;
        }

        var cf = cases.Load(caseId);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(cases.DirectoryFor(caseId), "report.json")));
        var report = InvestigationReport.FromJson(doc.RootElement);
        var map = File.Exists(cases.PseudonymPath(caseId)) ? PseudonymMap.Load(cases.PseudonymPath(caseId)) : null; // for the step summaries
        var context = ReportWriter.Context(cf, ember.Value.PricingFor(cf.Limits.Model, pricing.Value), map);

        using var index = CodeIndexFiles.OpenForCase(cf.RepoPath);
        return ReportWriter.Html(cf, report, index is null ? null : new CodeQueries(index), context);
    }

    private static bool IsCaseId(string caseId) =>
        caseId.Length > 0 && caseId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !caseId.Contains("..", StringComparison.Ordinal);

    public ReportView? Load(string caseId)
    {
        // The ID comes from the URL: it must name a folder directly under the cases root.
        if (!IsCaseId(caseId))
        {
            return null;
        }

        var dir = cases.DirectoryFor(caseId);
        var json = Path.Combine(dir, "report.json");
        var md = MarkdownPath(caseId);
        if (!File.Exists(json) || !File.Exists(md))
        {
            return null;
        }

        var cf = cases.Load(caseId);
        using var doc = JsonDocument.Parse(File.ReadAllText(json)); // real values: ReportWriter restored the pseudonyms
        var report = InvestigationReport.FromJson(doc.RootElement);

        IReadOnlyList<CitationProblem> problems;
        var excerpts = new Dictionary<string, Excerpt>(StringComparer.OrdinalIgnoreCase);
        // The index of the repository this case investigated, not whichever was built last.
        using (var index = CodeIndexFiles.OpenForCase(cf.RepoPath))
        {
            var source = new CaseCitationSource(cf, index is null ? null : new CodeQueries(index));
            problems = new CitationValidator(source).Validate(report);
            foreach (var e in report.Evidence)
            {
                if (source.Excerpt(e.Ref) is { } x)
                {
                    excerpts.TryAdd(e.Ref, x);
                }
            }
        }

        var markdown = File.ReadAllText(md);
        var p = ember.Value.PricingFor(cf.Limits.Model, pricing.Value); // the rates of the model this case used
        return new ReportView(
            caseId,
            cf.Ticket.TicketId,
            report,
            problems,
            markdown,
            Markdown.ToHtml(markdown, Pipeline),
            cf.Steps.Count,
            cf.Steps.Sum(s => s.InputTokens),
            cf.Steps.Sum(s => s.OutputTokens),
            cf.Steps.Sum(s => p.Cost(s.InputTokens, s.OutputTokens)),
            cf.Limits.Model ?? ember.Value.Model,
            excerpts);
    }
}
