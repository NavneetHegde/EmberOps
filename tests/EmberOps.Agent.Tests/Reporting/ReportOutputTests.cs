using System.Text.Json;
using System.Text.Json.Nodes;
using EmberOps.Agent.Case;
using EmberOps.Agent.Model;
using EmberOps.Agent.Tests.Loop;
using EmberOps.Reports;

namespace EmberOps.Agent.Tests.Reporting;

public sealed class HtmlRendererTests
{
    private static readonly InvestigationReport Report = new(
        "12345",
        "Refund for [EMAIL:1] was skipped.",
        "confirmed_cause",
        new RootCause("FindAsync ignores <transCookie>.", 0.9),
        [new EvidenceRef("E-002:L3", "log", "Lookup returned a Sale"), new EvidenceRef("E-009", "log", "Missing")],
        [new FileChange("src/Payments/TransactionLookup.cs", "FindAsync", "Filter by transCookie")],
        "--- a/x.cs\n+++ b/x.cs\n-old\n+new",
        ["Refund_WhenLookupReturnsPriorSale_DoesNotMarkCompleted"],
        ["Provider-side confirmation"],
        [new RejectedHypothesis("Inverted guard", "Tests show the skip is intended")]);

    [Fact]
    public void Render_IsOneSelfContainedPage_WithBadgeBarAndExpandableEvidence()
    {
        var excerpt = new Excerpt("E-002 app.log", 1, ["a", "b", "Connector lookup returned Sale 7781", "d"], 3, 3);
        var html = HtmlRenderer.Render(Report, [new CitationProblem("E-009", "evidence E-009 does not exist")],
            new ReportContext("case-1", ["get_timeline T1: 9 events"], 1000, 200, 0.0071m, s => s.Replace("[EMAIL:1]", "<dana@example.com>")),
            r => r == "E-002:L3" ? excerpt : null);

        Assert.StartsWith("<!doctype html>", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("class=\"badge ok\">Confirmed cause", html);
        Assert.Contains("aria-valuenow=\"90\"", html);
        Assert.Contains("<details><summary>E-002:L3</summary>", html);
        Assert.Contains("<span class=\"hit\"><span class=\"no\">    3  </span>Connector lookup returned Sale 7781</span>", html);
        Assert.Contains("⚠ evidence E-009 does not exist", html);
        Assert.Contains("<span class=\"add\">+new</span>", html);
        Assert.Contains("cost $0.0071", html);

        // Restored values are encoded like everything else: they can't inject markup.
        Assert.Contains("&lt;dana@example.com&gt;", html);
        Assert.Contains("FindAsync ignores &lt;transCookie&gt;.", html);
    }
}

public sealed class AuditLogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("emberops-audit-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ForCase_UsesTheCaseId_WhenRecordsHaveOne()
    {
        var cf = AgentLoopTests.NewCase();
        var t = cf.CreatedAt;
        Write(1, t.AddSeconds(1), cf.Id, cost: 0.001m, placeholders: 3);
        Write(2, t.AddSeconds(2), cf.Id, cost: 0.002m, placeholders: 3);
        Write(1, t.AddSeconds(3), "another-case", cost: 0.5m);

        var entries = AuditLog.ForCase(_dir, cf);

        Assert.Equal([1, 2], entries.Select(e => e.Sequence));
        Assert.Equal(0.003m, entries.Sum(e => e.CostUsd));
        Assert.All(entries, e => Assert.Equal(3, e.RedactedItems));
    }

    [Fact]
    public void ForCase_WithoutIds_TakesTheRunThatStartsAtOne()
    {
        // Back-to-back runs: the previous run's last request, this run's 1..3, the next run's first.
        var cf = AgentLoopTests.NewCase();
        var t = cf.CreatedAt;
        Write(11, t.AddSeconds(-1), null);
        Write(1, t.AddSeconds(1), null);
        Write(2, t.AddSeconds(2), null);
        Write(3, t.AddSeconds(3), null);
        Write(1, t.AddSeconds(4), null);

        Assert.Equal([1, 2, 3], AuditLog.ForCase(_dir, cf, lastSaved: t.AddSeconds(3)).Select(e => e.Sequence));
    }

    private void Write(int sequence, DateTimeOffset at, string? caseId, decimal cost = 0, int? placeholders = null)
    {
        var record = new JsonObject
        {
            ["sequence"] = sequence,
            ["caseId"] = caseId,
            ["at"] = at.ToString("O"),
            ["mode"] = "auto",
            ["sent"] = true,
            ["estimatedInputTokens"] = 100,
            ["redactions"] = new JsonObject(),
            ["redactedValues"] = placeholders,
            ["usage"] = new JsonObject { ["inputTokens"] = 100, ["outputTokens"] = 10 },
            ["costUsd"] = cost,
        };
        File.WriteAllText(Path.Combine(_dir, $"{at.UtcDateTime:yyyyMMdd-HHmmss-fff}-{sequence:D3}.json"), record.ToJsonString());
    }
}
