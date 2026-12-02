using System.Globalization;
using System.Net;
using System.Text;

namespace EmberOps.Reports;

/// <summary>The lines a reference cites, with a little context around them.</summary>
/// <param name="Source">What the lines come from: <c>E-002 app.log</c> or <c>src/Payments/TransactionLookup.cs</c>.</param>
/// <param name="FirstLine">Line number of <c>Lines[0]</c>.</param>
/// <param name="HitStart">First cited line (highlighted), or 0 when the ref cites the whole item.</param>
public sealed record Excerpt(string Source, int FirstLine, IReadOnlyList<string> Lines, int HitStart, int HitEnd);

/// <summary>
/// Renders an <see cref="InvestigationReport"/> as one self-contained HTML file (inline CSS, no scripts, no external
/// requests), so it opens anywhere: <c>.emberops/cases/&lt;id&gt;/report.html</c>. Same sections as
/// <see cref="MarkdownRenderer"/>, plus a status badge, a confidence bar, and evidence rows that open to show the
/// log lines or code they cite.
/// </summary>
public static class HtmlRenderer
{
    /// <param name="excerpts">The lines behind a reference, or null when there's nothing to show. Read locally, never sent.</param>
    public static string Render(InvestigationReport report, IReadOnlyList<CitationProblem> problems, ReportContext context,
        Func<string, Excerpt?>? excerpts = null)
    {
        var bad = problems.GroupBy(p => p.Ref.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Problem, StringComparer.OrdinalIgnoreCase);
        var restore = context.Restore ?? (s => s);

        // Pseudonyms are restored before encoding, so a restored value can never break out of the markup.
        string H(string? text) => WebUtility.HtmlEncode(restore(text ?? string.Empty));

        var title = report.TicketId is null ? "Investigation report" : $"Investigation report: ticket {report.TicketId}";
        var (statusClass, statusText) = Status(report.Status);
        var confidence = Math.Clamp(report.RootCause.Confidence, 0, 1);

        var sb = new StringBuilder();
        sb.AppendLine("<!doctype html>");
        sb.AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.AppendLine(CultureInfo.InvariantCulture, $"<title>EmberOps · {H(title)}</title>");
        sb.Append("<style>").Append(Css).AppendLine("</style></head><body><main>");

        sb.AppendLine(CultureInfo.InvariantCulture, $"<p class=\"eyebrow\">EmberOps · case <span class=\"mono\">{H(context.CaseId)}</span></p>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"<h1>{H(title)}</h1>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"<p><span class=\"badge {statusClass}\">{statusText}</span></p>");
        if (context.StoppedBecause is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"<p class=\"notice\"><strong>Stopped early:</strong> {H(context.StoppedBecause)}</p>");
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"<p class=\"lede\">{H(report.Summary)}</p>");

        sb.AppendLine("<section><h2>Root cause</h2>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"<p class=\"cause\">{H(report.RootCause.Statement)}</p>");
        var pct = (int)Math.Round(confidence * 100);
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"<div class=\"confidence\"><div class=\"bar\" role=\"meter\" aria-valuemin=\"0\" aria-valuemax=\"100\" aria-valuenow=\"{pct}\" aria-label=\"Confidence\"><div style=\"width:{pct}%\"></div></div><span>Confidence <strong>{pct}%</strong></span></div>");
        sb.AppendLine("</section>");

        sb.AppendLine("<section><h2>Evidence</h2>");
        if (report.Evidence.Count == 0)
        {
            sb.AppendLine("<p class=\"muted\">No evidence was cited.</p>");
        }
        else
        {
            sb.AppendLine("<p class=\"muted small\">Every reference was checked against the case's evidence and the repository. Open one to see the lines it cites.</p>");
            sb.AppendLine("<div class=\"table-wrap\"><table class=\"evidence\"><thead><tr><th>Ref</th><th>Kind</th><th>Finding</th></tr></thead><tbody>");
            foreach (var e in report.Evidence)
            {
                var problem = bad.GetValueOrDefault(e.Ref.Trim());
                var excerpt = problem is null ? excerpts?.Invoke(e.Ref) : null;
                sb.Append("<tr><td class=\"ref\">");
                if (excerpt is not null)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"<details><summary>{H(e.Ref)}</summary>");
                    AppendExcerpt(sb, excerpt, H);
                    sb.Append("</details>");
                }
                else
                {
                    sb.Append(H(e.Ref));
                }

                if (problem is not null)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"<div class=\"bad\">⚠ {H(problem)}</div>");
                }

                sb.AppendLine(CultureInfo.InvariantCulture, $"</td><td>{H(Kind(e.Kind))}</td><td>{H(e.Finding)}</td></tr>");
            }

            sb.AppendLine("</tbody></table></div>");
        }

        sb.AppendLine("</section>");

        if (report.FilesToChange.Count > 0)
        {
            sb.AppendLine("<section><h2>Files to change</h2><ul class=\"changes\">");
            foreach (var f in report.FilesToChange)
            {
                var symbol = string.IsNullOrWhiteSpace(f.Symbol) ? "" : $" <span class=\"muted\">· {H(f.Symbol)}</span>";
                var flag = bad.TryGetValue(f.Path.Trim(), out var why) ? $" <span class=\"bad\">⚠ {H(why)}</span>" : "";
                sb.AppendLine(CultureInfo.InvariantCulture, $"<li><span class=\"mono\">{H(f.Path)}</span>{symbol}{flag}<br>{H(f.Change)}</li>");
            }

            sb.AppendLine("</ul></section>");
        }

        if (report.ProposedPatch is { } patch)
        {
            sb.AppendLine("<section><h2>Proposed patch</h2><pre class=\"patch\">");
            foreach (var line in restore(patch).TrimEnd().ReplaceLineEndings("\n").Split('\n'))
            {
                sb.Append(CultureInfo.InvariantCulture, $"<span class=\"{DiffClass(line)}\">{WebUtility.HtmlEncode(line)}</span>\n");
            }

            sb.AppendLine("</pre></section>");
        }

        List("Tests to add", report.TestsToAdd.Select(H));
        List("Still unknown", report.StillUnknown.Select(H));
        List("Rejected hypotheses", report.RejectedHypotheses.Select(h => $"<s>{H(h.Statement)}</s><br><span class=\"muted\">Why rejected: {H(h.Why)}</span>"));

        if (problems.Count > 0)
        {
            sb.AppendLine("<section><h2>Citation problems</h2><p>These references could not be verified, even after the model was asked to fix them:</p><ul>");
            foreach (var p in problems)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"<li class=\"bad\">⚠ <span class=\"mono\">{H(p.Ref)}</span> {H(p.Problem)}</li>");
            }

            sb.AppendLine("</ul></section>");
        }

        sb.AppendLine("<section><h2>Appendix</h2>");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"<p class=\"small\">{context.Steps.Count} steps · {context.InputTokens:N0} input and {context.OutputTokens:N0} output tokens · <strong>cost ${context.CostUsd:0.0000}</strong></p>");
        sb.AppendLine("<ol class=\"steps small\">");
        foreach (var step in context.Steps)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"<li>{H(step)}</li>");
        }

        sb.AppendLine("</ol></section>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"<footer>{WebUtility.HtmlEncode(MarkdownRenderer.Footer)}</footer>");
        sb.AppendLine("</main></body></html>");
        return sb.ToString();

        void List(string heading, IEnumerable<string> itemsHtml)
        {
            var items = itemsHtml.ToList();
            if (items.Count == 0)
            {
                return;
            }

            sb.AppendLine(CultureInfo.InvariantCulture, $"<section><h2>{heading}</h2><ul>");
            foreach (var item in items)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"<li>{item}</li>");
            }

            sb.AppendLine("</ul></section>");
        }
    }

    /// <summary>An excerpt's markup on its own: the Web report page shows it in its evidence table.</summary>
    public static string ExcerptHtml(Excerpt excerpt)
    {
        var sb = new StringBuilder();
        AppendExcerpt(sb, excerpt, WebUtility.HtmlEncode);
        return sb.ToString();
    }

    /// <summary>Numbered lines with the cited ones highlighted.</summary>
    private static void AppendExcerpt(StringBuilder sb, Excerpt excerpt, Func<string, string> encode)
    {
        sb.Append(CultureInfo.InvariantCulture, $"<div class=\"source\">{encode(excerpt.Source)}</div><pre class=\"excerpt\">");
        for (var i = 0; i < excerpt.Lines.Count; i++)
        {
            var n = excerpt.FirstLine + i;
            var hit = n >= excerpt.HitStart && n <= excerpt.HitEnd;
            sb.Append(CultureInfo.InvariantCulture,
                $"<span class=\"{(hit ? "hit" : "")}\"><span class=\"no\">{n,5}  </span>{encode(excerpt.Lines[i])}</span>\n");
        }

        sb.Append("</pre>");
    }

    public static (string CssClass, string Text) Status(string status) => status switch
    {
        "confirmed_cause" => ("ok", "Confirmed cause"),
        "likely_cause" => ("likely", "Likely cause"),
        "blocked" => ("blocked", "Blocked: no cause confirmed"),
        _ => ("likely", status),
    };

    public static string DiffClass(string line) =>
        line.StartsWith("@@", StringComparison.Ordinal) ? "hunk"
        : line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal) ? "file"
        : line.StartsWith('+') ? "add"
        : line.StartsWith('-') ? "del"
        : "";

    private static string Kind(string kind) => kind.Length == 0 ? kind : char.ToUpperInvariant(kind[0]) + kind[1..].Replace('_', ' ');

    // Same palette as the Web app (src/EmberOps.Web/wwwroot/app.css), light and dark.
    private const string Css = """
        :root{--bg:#F7F6F3;--surface:#FFFFFF;--ink:#1C1A17;--muted:#6B6760;--line:#E4E1DA;--line-soft:#EFECE6;--accent:#C2410C;--accent-tint:#FFF1E8;--ok:#0F766E;--ok-tint:#E6F4F2;--danger:#B42318;--danger-tint:#FEF3F2;--code-bg:#1C1A17;--code-ink:#EDEAE4;--mono:ui-monospace,'Cascadia Mono',Consolas,monospace;--sans:Inter,system-ui,-apple-system,'Segoe UI',sans-serif;color-scheme:light}
        @media (prefers-color-scheme:dark){:root{--bg:#141210;--surface:#1D1B18;--ink:#EDEAE4;--muted:#A39E94;--line:#34302A;--line-soft:#2A2723;--accent:#EA580C;--accent-tint:#2E1A0F;--ok:#2DD4BF;--ok-tint:#0F2A27;--danger:#F87171;--danger-tint:#2D1414;--code-bg:#0E0D0B;color-scheme:dark}}
        *{box-sizing:border-box}
        body{margin:0;background:var(--bg);color:var(--ink);font:15px/1.55 var(--sans)}
        main{max-width:960px;margin:0 auto;padding:32px 20px 48px}
        h1{font-size:26px;line-height:1.25;margin:4px 0 10px}
        h2{font-size:13px;text-transform:uppercase;letter-spacing:.06em;color:var(--muted);margin:0 0 12px}
        section{background:var(--surface);border:1px solid var(--line);border-radius:10px;padding:18px 20px;margin:16px 0}
        .eyebrow{margin:0;color:var(--muted);font-size:13px}
        .mono,code,pre{font-family:var(--mono)}
        .muted{color:var(--muted)} .small{font-size:13px}
        .lede{font-size:16px;margin:12px 0 0}
        .cause{font-size:17px;font-weight:600;margin:0 0 14px}
        .badge{display:inline-block;padding:3px 12px;border-radius:999px;font-size:13px;font-weight:600}
        .badge.ok{background:var(--ok-tint);color:var(--ok)} .badge.likely{background:var(--accent-tint);color:var(--accent)} .badge.blocked{background:var(--danger-tint);color:var(--danger)}
        .notice{background:var(--accent-tint);border-radius:8px;padding:10px 14px}
        .confidence{display:flex;align-items:center;gap:12px;font-size:14px}
        .bar{flex:1;height:10px;border-radius:999px;background:var(--line-soft);overflow:hidden;max-width:420px}
        .bar>div{height:100%;background:var(--accent);border-radius:999px}
        .table-wrap{overflow-x:auto}
        table{width:100%;border-collapse:collapse;font-size:14px}
        th{text-align:left;color:var(--muted);font-weight:600;padding:8px 10px;border-bottom:1px solid var(--line)}
        td{padding:10px;border-bottom:1px solid var(--line-soft);vertical-align:top}
        th:first-child,td:first-child{padding-left:0}
        td.ref{font-family:var(--mono);font-size:13px;color:var(--accent);min-width:15em}
        details summary{cursor:pointer;list-style:none} details summary::-webkit-details-marker{display:none}
        details summary::before{content:"▸ ";color:var(--muted)} details[open] summary::before{content:"▾ "}
        .source{margin:8px 0 0;color:var(--muted);font-size:12px}
        pre{background:var(--code-bg);color:var(--code-ink);border-radius:8px;padding:10px 12px;overflow-x:auto;font-size:12.5px;line-height:1.5;margin:6px 0 0}
        pre.excerpt .hit{display:inline-block;min-width:100%;background:rgba(234,88,12,.28)}
        pre .no{color:#8A847A;user-select:none}
        pre.patch .add{color:#86EFAC} pre.patch .del{color:#FCA5A5} pre.patch .hunk{color:#93C5FD} pre.patch .file{color:#A39E94}
        .bad{color:var(--danger)}
        ul,ol{margin:0;padding-left:20px} li{margin:4px 0}
        ul.changes{list-style:none;padding:0}
        footer{color:var(--muted);font-size:13px;font-style:italic;margin-top:24px}
        """;
}
