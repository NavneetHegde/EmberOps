using System.Globalization;
using System.Text;

namespace EmberOps.Reports;

/// <summary>What the appendix needs: how the investigation got there and what it cost.</summary>
/// <param name="Steps">One line per step, e.g. <c>3. get_method TransactionLookup.FindAsync</c>.</param>
/// <param name="Restore">Turns pseudonyms (<c>[EMAIL:1]</c>) back into real values. The model saw the placeholder; the developer reads the value.</param>
public sealed record ReportContext(
    string CaseId,
    IReadOnlyList<string> Steps,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    Func<string, string>? Restore = null,
    string? StoppedBecause = null);

/// <summary>Renders an <see cref="InvestigationReport"/> as Markdown: <c>.emberops/cases/&lt;id&gt;/report.md</c>.</summary>
public static class MarkdownRenderer
{
    public const string Footer = "Findings must be verified against the actual source code and logs.";

    public static string Render(InvestigationReport report, IReadOnlyList<CitationProblem> problems, ReportContext context)
    {
        var bad = problems.GroupBy(p => p.Ref.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Problem, StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();

        sb.AppendLine(CultureInfo.InvariantCulture, $"# Investigation report{(report.TicketId is null ? "" : $": ticket {report.TicketId}")}");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"**Status:** {StatusText(report.Status)}");
        if (context.StoppedBecause is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"**Stopped early:** {context.StoppedBecause}");
        }

        sb.AppendLine();
        sb.AppendLine(report.Summary);
        sb.AppendLine();

        sb.AppendLine("## Root cause");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{report.RootCause.Statement}");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Confidence: **{report.RootCause.Confidence:P0}**");
        sb.AppendLine();

        sb.AppendLine("## Evidence");
        sb.AppendLine();
        if (report.Evidence.Count == 0)
        {
            sb.AppendLine("No evidence was cited.");
        }
        else
        {
            sb.AppendLine("| Ref | Kind | Finding |");
            sb.AppendLine("| --- | ---- | ------- |");
            foreach (var e in report.Evidence)
            {
                var flag = bad.TryGetValue(e.Ref.Trim(), out var why) ? $" ⚠️ {Cell(why)}" : "";
                sb.AppendLine(CultureInfo.InvariantCulture, $"| `{Cell(e.Ref)}`{flag} | {Cell(e.Kind)} | {Cell(e.Finding)} |");
            }
        }

        sb.AppendLine();

        if (report.FilesToChange.Count > 0)
        {
            sb.AppendLine("## Files to change");
            sb.AppendLine();
            foreach (var f in report.FilesToChange)
            {
                var flag = bad.TryGetValue(f.Path.Trim(), out var why) ? $" ⚠️ {why}" : "";
                var symbol = string.IsNullOrWhiteSpace(f.Symbol) ? "" : $" `{f.Symbol}`";
                sb.AppendLine(CultureInfo.InvariantCulture, $"- `{f.Path}`{symbol}{flag}: {f.Change}");
            }

            sb.AppendLine();
        }

        if (report.ProposedPatch is not null)
        {
            sb.AppendLine("## Proposed patch");
            sb.AppendLine();
            sb.AppendLine("```diff");
            sb.AppendLine(report.ProposedPatch.TrimEnd());
            sb.AppendLine("```");
            sb.AppendLine();
        }

        List("Tests to add", report.TestsToAdd.Select(t => $"`{t}`"));
        List("Still unknown", report.StillUnknown);
        List("Rejected hypotheses", report.RejectedHypotheses.Select(h => $"{h.Statement} *Why rejected:* {h.Why}"));

        if (problems.Count > 0)
        {
            sb.AppendLine("## Citation problems");
            sb.AppendLine();
            sb.AppendLine("These references could not be verified, even after the model was asked to fix them:");
            sb.AppendLine();
            foreach (var p in problems)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- ⚠️ `{p.Ref}` {p.Problem}");
            }

            sb.AppendLine();
        }

        sb.AppendLine("## Appendix");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"Case `{context.CaseId}`: {context.Steps.Count} steps, {context.InputTokens:N0} input and {context.OutputTokens:N0} output tokens, cost ${context.CostUsd:0.0000}.");
        sb.AppendLine();
        foreach (var step in context.Steps)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"1. {step}");
        }

        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"*{Footer}*");

        var text = sb.ToString();
        return context.Restore is null ? text : context.Restore(text);

        void List(string title, IEnumerable<string> items)
        {
            var list = items.ToList();
            if (list.Count == 0)
            {
                return;
            }

            sb.AppendLine(CultureInfo.InvariantCulture, $"## {title}");
            sb.AppendLine();
            foreach (var item in list)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {item}");
            }

            sb.AppendLine();
        }
    }

    private static string StatusText(string status) => status switch
    {
        "confirmed_cause" => "Confirmed cause",
        "likely_cause" => "Likely cause",
        "blocked" => "Blocked: no cause confirmed",
        _ => status,
    };

    private static string Cell(string text) => text.Replace("|", "\\|").ReplaceLineEndings(" ");
}
