using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Model;
using EmberOps.Agent.Prompting;
using EmberOps.Agent.Tools;
using EmberOps.Core.Evidence;
using EmberOps.Core.Tickets;
using EmberOps.Redaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace EmberOps.Agent.Tests.Loop;

public sealed class AgentLoopTests : IDisposable
{
    private static readonly object Report = new
    {
        ticket_id = "12345",
        summary = "Lookup ignores transCookie.",
        status = "likely_cause",
        root_cause = new { statement = "TransactionLookup.FindAsync matches on order ID only.", confidence = 0.85 },
        evidence = new[] { new { @ref = "E-001", kind = "developer", finding = "Ticket describes the symptom" } },
        still_unknown = new[] { "Other connectors" },
    };

    private static readonly object Hypotheses = new
    {
        hypotheses = new[] { new { id = "H1", statement = "Lookup ignores transCookie", confidence = 0.6, status = "open", supporting = new[] { "E-002:L2703" } } },
    };

    private readonly string _dir = Directory.CreateTempSubdirectory("emberops-loop-").FullName;
    private readonly CaseStore _store;
    private readonly ScriptedChatClient _model = new();

    public AgentLoopTests() => _store = new CaseStore(Path.Combine(_dir, "cases"));

    [Fact]
    public async Task NormalRun_EndsWithFinishInvestigation()
    {
        _model.Call("get_timeline").Call(InvestigationTools.UpdateHypotheses, Hypotheses).Call(InvestigationTools.FinishInvestigation, Report);
        var (loop, cf) = Create();

        var outcome = await loop.RunAsync(cf);

        Assert.Equal(AgentOutcomeKind.Finished, outcome.Kind);
        Assert.Equal(3, cf.Steps.Count);
        Assert.Equal("likely_cause", outcome.Report!.Value.GetProperty("status").GetString());
        Assert.Equal(CaseStatus.Finished, _store.Load(cf.Id).Status); // saved to disk
        Assert.Equal("H1", Assert.Single(cf.Hypotheses).Id);
        Assert.All(_model.Requests, r => Assert.IsType<AutoChatToolMode>(r.Options!.ToolMode));
        Assert.Equal(ReasoningEffort.Low, _model.Requests[0].Options!.Reasoning!.Effort);
    }

    [Fact]
    public async Task StepCap_ForceConcludes_WithOnlyFinishInvestigation()
    {
        _model.Call("get_timeline").Call("get_timeline").Call(InvestigationTools.FinishInvestigation, Report);
        var (loop, cf) = Create(new CaseLimits { MaxSteps = 2 });

        var outcome = await loop.RunAsync(cf);

        Assert.Equal(AgentOutcomeKind.ForceConcluded, outcome.Kind);
        Assert.Equal("step limit reached", outcome.Reason);
        Assert.NotNull(outcome.Report);
        var last = _model.Requests[^1].Options!;
        Assert.Equal(InvestigationTools.FinishInvestigation, ((AIFunctionDeclaration)Assert.Single(last.Tools!)).Name);
        Assert.Equal(ReasoningEffort.High, last.Reasoning!.Effort);
    }

    [Fact]
    public async Task BudgetCap_IsCheckedBeforeTheCall_AndForceConcludes()
    {
        _model.Call(InvestigationTools.FinishInvestigation, Report);
        var (loop, cf) = Create(new CaseLimits { BudgetUsd = 0.000001m });

        var outcome = await loop.RunAsync(cf);

        Assert.Equal(AgentOutcomeKind.ForceConcluded, outcome.Kind);
        Assert.Equal("investigation budget reached", outcome.Reason);
        Assert.Single(_model.Requests); // only the force-conclude request; the regular one was never sent
        Assert.Single(_model.Requests[0].Options!.Tools!);
    }

    [Fact]
    public async Task GlobalCap_ConcludesWithoutCallingTheModel()
    {
        var ledger = new SpendLedger(Path.Combine(_dir, "spend.json"), globalCapUsd: 0m);
        var (loop, cf) = Create(ledger: ledger);

        var outcome = await loop.RunAsync(cf);

        Assert.Equal(AgentOutcomeKind.ForceConcluded, outcome.Kind);
        Assert.Empty(_model.Requests);
        Assert.Equal("blocked", outcome.Report!.Value.GetProperty("status").GetString());
    }

    [Fact]
    public async Task TwoCallsInOneTurn_OnePausing_RunsBoth_ThenPauses()
    {
        _model.Calls(("get_timeline", new { }),
            (InvestigationTools.RequestEvidence, new { questions = new[] { new { question = "Does the transCookie differ?", why = "Tests H1", kind = "fact" } } }));
        var (loop, cf) = Create();

        var outcome = await loop.RunAsync(cf);

        Assert.Equal(AgentOutcomeKind.Paused, outcome.Kind);
        Assert.Equal(PauseKind.Evidence, outcome.PausedFor);
        var step = Assert.Single(cf.Steps);
        Assert.Equal(["get_timeline", InvestigationTools.RequestEvidence], step.Calls.Select(c => c.Tool));
        Assert.All(step.Calls, c => Assert.NotNull(c.ResultPath)); // every call ID has a result
        Assert.Equal("Does the transCookie differ?", Assert.Single(cf.OpenQuestions).Question);
    }

    [Fact]
    public async Task UnknownTool_ReturnsAnErrorToTheModel_AndContinues()
    {
        _model.Call("read_minds").Call(InvestigationTools.FinishInvestigation, Report);
        var (loop, cf) = Create();

        var outcome = await loop.RunAsync(cf);

        Assert.Equal(AgentOutcomeKind.Finished, outcome.Kind);
        Assert.True(cf.Steps[0].Calls[0].IsError);
        var result = _model.Requests[1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.Contains("Unknown tool 'read_minds'", result.Result!.ToString());
    }

    [Fact]
    public async Task InvalidArguments_ReturnAnErrorToTheModel()
    {
        _model.Call(InvestigationTools.FinishInvestigation, new { summary = "x" }).Call(InvestigationTools.FinishInvestigation, Report);
        var (loop, cf) = Create();

        var outcome = await loop.RunAsync(cf);

        Assert.Equal(AgentOutcomeKind.Finished, outcome.Kind);
        Assert.True(cf.Steps[0].Calls[0].IsError);
        Assert.Equal(2, cf.Steps.Count);
    }

    [Fact]
    public async Task TextReply_GetsOneReminder_ThenAToolCall()
    {
        _model.Text("I think the lookup is wrong.").Call(InvestigationTools.FinishInvestigation, Report);
        var (loop, cf) = Create();

        var outcome = await loop.RunAsync(cf);

        Assert.Equal(AgentOutcomeKind.Finished, outcome.Kind);
        Assert.True(cf.Steps[0].IsTextOnly);
        var second = _model.Requests[1].Messages.ToList();
        var assistant = second.Single(m => m.Role == ChatRole.Assistant);
        Assert.Equal("I think the lookup is wrong.", assistant.Text);
        Assert.Equal(PromptBuilder.ToolReminder, second[second.IndexOf(assistant) + 1].Text);
    }

    [Fact]
    public async Task TwoTextRepliesInARow_ForceConclude_TextBecomesBlockedReport()
    {
        _model.Text("Thinking.").Text("Still thinking.").Text("It is probably the lookup.");
        var (loop, cf) = Create();

        var outcome = await loop.RunAsync(cf);

        Assert.Equal(AgentOutcomeKind.ForceConcluded, outcome.Kind);
        Assert.Equal("two replies in a row without a tool call", outcome.Reason);
        Assert.Equal(3, _model.Requests.Count);
        Assert.Single(_model.Requests[2].Options!.Tools!);
        Assert.Equal("blocked", outcome.Report!.Value.GetProperty("status").GetString());
        Assert.Equal("It is probably the lookup.", outcome.Report!.Value.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task OverdueHypotheses_AddAReminder()
    {
        _model.Call("get_timeline").Call("get_timeline").Call("get_timeline").Call(InvestigationTools.FinishInvestigation, Report);
        var (loop, cf) = Create();

        await loop.RunAsync(cf);

        Assert.DoesNotContain("Reminder", _model.Requests[2].Messages[^1].Text);
        Assert.Contains("since update_hypotheses", _model.Requests[3].Messages[^1].Text);
    }

    [Fact]
    public async Task Costs_AreRecordedFromUsage()
    {
        _model.Call(InvestigationTools.FinishInvestigation, Report);
        var meter = new CostMeter(Options.Create(new PricingOptions()));
        var (loop, cf) = Create(meter: meter);

        await loop.RunAsync(cf);

        Assert.Equal(1_000, meter.InputTokens);
        Assert.Equal((1_000 * 0.10m + 100 * 0.50m) / 1_000_000m, meter.Spent);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private (AgentLoop Loop, CaseFile Case) Create(CaseLimits? limits = null, SpendLedger? ledger = null, CostMeter? meter = null)
    {
        var map = new PseudonymMap();
        var redactor = new Redactor(map);
        var deny = new PathDenyList();
        var tools = new ToolRegistry(redactor, deny).AddInvestigationTools(code: null, LogWorkspace.Empty, deny);
        var cf = NewCase(limits);
        _store.Save(cf);

        var loop = new AgentLoop(_model, tools, new PromptBuilder(_store), _store,
            meter ?? new CostMeter(Options.Create(new PricingOptions())), ledger, map);
        return (loop, cf);
    }

    internal static CaseFile NewCase(CaseLimits? limits = null)
    {
        var cf = new CaseFile
        {
            Id = "test-case",
            Ticket = new TicketFacts("12345", "Refund marked successful but never processed.", null, null, [],
                new Dictionary<string, string> { ["transCookie"] = "ab12" }),
            Limits = limits ?? new CaseLimits(),
        };
        cf.Evidence.Add(new EvidenceItem(new EvidenceId(1), EvidenceKind.Ticket, "ticket-12345.md", "ticket-12345.md", DateTimeOffset.UnixEpoch));
        return cf;
    }
}
