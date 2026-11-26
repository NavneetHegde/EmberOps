using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Human;
using EmberOps.Agent.Prompting;
using EmberOps.Agent.Reporting;
using EmberOps.Agent.Tools;
using EmberOps.Core.Evidence;
using EmberOps.Execution;
using EmberOps.Redaction;
using EmberOps.Reports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace EmberOps.Agent.Tests.Loop;

/// <summary>A scripted developer: canned answers and command decisions, and a record of what was asked.</summary>
internal sealed class FakeHumanChannel : IHumanChannel
{
    public Queue<Func<IReadOnlyList<Question>, IReadOnlyList<Answer>>> Answers { get; } = new();

    public Queue<CommandDecision> Decisions { get; } = new();

    public List<Question> Asked { get; } = [];

    public List<(CommandRequest Request, bool OnAllowList)> Proposed { get; } = [];

    public Task<IReadOnlyList<Answer>> AskAsync(IReadOnlyList<Question> questions, CancellationToken ct)
    {
        Asked.AddRange(questions);
        return Task.FromResult(Answers.Dequeue()(questions));
    }

    public Task<CommandDecision> ApproveAsync(CommandRequest request, bool onAllowList, string? warning, CancellationToken ct)
    {
        Proposed.Add((request, onAllowList));
        return Task.FromResult(Decisions.Dequeue());
    }
}

public sealed class HumanInTheLoopTests : IDisposable
{
    private static readonly object Questions = new
    {
        questions = new[]
        {
            new { question = "Does the transCookie differ from the sale's?", why = "Tests H1", kind = "fact" },
            new { question = "Is Duplicate Payment Check enabled?", why = "Rules out H2", kind = "config" },
        },
    };

    private readonly string _dir = Directory.CreateTempSubdirectory("emberops-hitl-").FullName;
    private readonly CaseStore _store;
    private readonly ScriptedChatClient _model = new();
    private readonly FakeHumanChannel _human = new();
    private readonly PseudonymMap _map = new();

    public HumanInTheLoopTests() => _store = new CaseStore(Path.Combine(_dir, "cases"));

    [Fact]
    public async Task RequestEvidence_WaitsForAnswers_ThenContinues_AnswersBecomeEvidence()
    {
        _human.Answers.Enqueue(qs => [new Answer(qs[0].Id, "transCookie differs, contact dana@northwind.example"), Answer.Skip(qs[1].Id)]);
        _model.Call(InvestigationTools.RequestEvidence, Questions).Call(InvestigationTools.FinishInvestigation, Report("E-002"));
        var (loop, cf) = Create();

        var outcome = await loop.RunAsync(cf, _human);

        Assert.Equal(AgentOutcomeKind.Finished, outcome.Kind);
        Assert.Equal(2, _human.Asked.Count);

        var answer = cf.Evidence.Single(e => e.Kind == EvidenceKind.DeveloperAnswer);
        Assert.Equal(new EvidenceId(2), answer.Id);
        Assert.Contains("[EMAIL:1]", File.ReadAllText(answer.Path)); // redacted before it became evidence
        Assert.DoesNotContain("dana@", File.ReadAllText(answer.Path));
        Assert.Equal("(skipped)", cf.OpenQuestions[1].Answer);

        var toolResult = ResultFor(_model.Requests[1], "call_1");
        Assert.Contains("E-002: transCookie differs", toolResult);
        Assert.Contains("skipped", toolResult);
    }

    [Fact]
    public async Task RequestEvidence_LogFileAnswer_IsParsedAndSearchable()
    {
        var log = Path.Combine(_dir, "extra.log");
        File.WriteAllText(log, "2026-11-20 10:32:14.101 +00:00 [WRN] Refund operation skipped for ORD-48213 {\"SourceContext\": \"Payments.RefundProcessor\"}\n");
        _human.Answers.Enqueue(qs => [new Answer(qs[0].Id, FilePath: log), Answer.Skip(qs[1].Id)]);
        _model.Call(InvestigationTools.RequestEvidence, Questions)
            .Call("search_logs", new { query = "skipped" })
            .Call(InvestigationTools.FinishInvestigation, Report("E-002:L1"));
        var (loop, cf) = Create();

        var outcome = await loop.RunAsync(cf, _human);

        Assert.Equal(AgentOutcomeKind.Finished, outcome.Kind);
        Assert.Equal(EvidenceKind.Log, cf.Evidence.Single(e => e.Id == new EvidenceId(2)).Kind);
        Assert.Contains("E-002:L1", ResultFor(_model.Requests[2], "call_2"));
    }

    [Fact]
    public async Task ProposeCommand_Approved_RunsIt_OutputBecomesEvidence()
    {
        _human.Decisions.Enqueue(CommandDecision.Approve);
        _model.Call(InvestigationTools.ProposeCommand, new { command = "dotnet --version", reason = "Check the SDK" })
            .Call(InvestigationTools.FinishInvestigation, Report("E-002"));
        var (loop, cf) = Create();

        var outcome = await loop.RunAsync(cf, _human);

        Assert.Equal(AgentOutcomeKind.Finished, outcome.Kind);
        var (request, onAllowList) = Assert.Single(_human.Proposed);
        Assert.Equal(["--version"], request.Args);
        Assert.False(onAllowList); // dotnet --version isn't on the allow-list: the UI must warn
        var output = cf.Evidence.Single(e => e.Kind == EvidenceKind.CommandOutput);
        Assert.Contains("exit code 0", File.ReadAllText(output.Path));
        Assert.Contains("Command output saved as E-002", ResultFor(_model.Requests[1], "call_1"));
    }

    [Fact]
    public async Task ProposeCommand_Denied_TellsTheModel_AndRunsNothing()
    {
        _human.Decisions.Enqueue(CommandDecision.Deny);
        _model.Call(InvestigationTools.ProposeCommand, new { command = "dotnet test --filter Refund", reason = "Reproduce" })
            .Call(InvestigationTools.FinishInvestigation, Report("E-001"));
        var (loop, cf) = Create();

        var outcome = await loop.RunAsync(cf, _human);

        Assert.Equal(AgentOutcomeKind.Finished, outcome.Kind);
        Assert.True(_human.Proposed[0].OnAllowList);
        Assert.DoesNotContain(cf.Evidence, e => e.Kind == EvidenceKind.CommandOutput);
        Assert.Contains("Developer denied this command", ResultFor(_model.Requests[1], "call_1"));
    }

    [Fact]
    public async Task ProposeCommand_Edited_RunsTheEditedCommand()
    {
        _human.Decisions.Enqueue(CommandDecision.Edit(CommandRequest.Parse("dotnet --info", ".", "edited")));
        _model.Call(InvestigationTools.ProposeCommand, new { command = "dotnet --version", reason = "Check" })
            .Call(InvestigationTools.FinishInvestigation, Report("E-001"));
        var (loop, cf) = Create();

        await loop.RunAsync(cf, _human);

        Assert.Equal("dotnet --info", cf.Evidence.Single(e => e.Kind == EvidenceKind.CommandOutput).Name);
    }

    [Fact]
    public async Task BadCitation_GoesBackToTheModelOnce_ThenIsMarked()
    {
        _model.Call(InvestigationTools.FinishInvestigation, Report("E-099:L5"))
            .Call(InvestigationTools.FinishInvestigation, Report("E-099:L5"));
        var (loop, cf) = Create();

        var outcome = await loop.RunAsync(cf, _human);

        Assert.Equal(AgentOutcomeKind.Finished, outcome.Kind);
        Assert.Equal(2, cf.Steps.Count);
        Assert.True(cf.Steps[0].Calls[0].IsError);
        Assert.Contains("E-099:L5: evidence E-099 does not exist", ResultFor(_model.Requests[1], "call_1"));

        var md = File.ReadAllText(ReportWriter.Write(cf, _store, null, _map, new PricingOptions()));
        Assert.Contains("⚠️", md);
        Assert.Contains("## Citation problems", md);
    }

    [Fact]
    public async Task BadCitation_FixedOnRetry_RendersClean()
    {
        _model.Call(InvestigationTools.FinishInvestigation, Report("E-001:L999"))
            .Call(InvestigationTools.FinishInvestigation, Report("E-001:L1"));
        var (loop, cf) = Create();

        await loop.RunAsync(cf, _human);

        var md = File.ReadAllText(ReportWriter.Write(cf, _store, null, _map, new PricingOptions()));
        Assert.DoesNotContain("⚠️", md);
        Assert.Contains(MarkdownRenderer.Footer, md);
        Assert.Contains("## Rejected hypotheses", md);
        Assert.Contains("Duplicate Payment Check suppressed the refund", md);
    }

    [Fact]
    public async Task Report_RestoresPseudonyms_ForTheDeveloper()
    {
        var pseudonym = _map.Get("EMAIL", "dana@northwind.example");
        _model.Call(InvestigationTools.FinishInvestigation, new
        {
            summary = $"Customer {pseudonym} was not refunded.",
            status = "likely_cause",
            root_cause = new { statement = "Lookup ignores transCookie.", confidence = 0.8 },
            evidence = new[] { new { @ref = "E-001", kind = "developer", finding = "ticket" } },
            still_unknown = Array.Empty<string>(),
        });
        var (loop, cf) = Create();

        await loop.RunAsync(cf, _human);

        var md = File.ReadAllText(ReportWriter.Write(cf, _store, null, _map, new PricingOptions()));
        Assert.Contains("Customer dana@northwind.example was not refunded.", md);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static object Report(string reference) => new
    {
        ticket_id = "12345",
        summary = "Refund marked completed though nothing was sent.",
        status = "likely_cause",
        root_cause = new { statement = "TransactionLookup.FindAsync matches on order ID only.", confidence = 0.85 },
        evidence = new[] { new { @ref = reference, kind = "log", finding = "evidence" } },
        still_unknown = new[] { "Other connectors" },
        rejected_hypotheses = new[] { new { statement = "Duplicate Payment Check suppressed the refund", why = "Disabled per E-002" } },
    };

    private static string ResultFor((IReadOnlyList<ChatMessage> Messages, ChatOptions? Options) request, string callId) =>
        request.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == callId).Result!.ToString()!;

    private (AgentLoop Loop, CaseFile Case) Create()
    {
        var redactor = new Redactor(_map);
        var deny = new PathDenyList();
        var interaction = new Interaction(_store, redactor, Directory.GetCurrentDirectory(), new CommandRunner(), new AllowList());
        var tools = new ToolRegistry(redactor, deny).AddInvestigationTools(code: null, LogWorkspace.Empty, deny, interaction);

        var cf = AgentLoopTests.NewCase();
        var ticket = Path.Combine(_dir, "ticket-12345.md");
        File.WriteAllText(ticket, "# Ticket 12345\nRefund marked successful but never processed.\n");
        cf.Evidence[0] = cf.Evidence[0] with { Path = ticket };
        _store.Save(cf);

        return (new AgentLoop(_model, tools, new PromptBuilder(_store), _store, new CostMeter(Options.Create(new PricingOptions())), null, _map), cf);
    }
}

public sealed class CitationValidatorTests
{
    private sealed class Source : ICitationSource
    {
        public bool EvidenceExists(string evidenceId) => evidenceId is "E-001" or "E-002" or "E-009";

        public int? EvidenceLineCount(string evidenceId) => evidenceId == "E-002" ? 5000 : null;

        public int? CodeFileLineCount(string path, out string? resolved)
        {
            resolved = path.EndsWith("RefundProcessor.cs", StringComparison.Ordinal) ? "src/Payments/RefundProcessor.cs" : null;
            return resolved is null ? null : 58;
        }
    }

    [Theory]
    [InlineData("E-002:L2703")]
    [InlineData("E-002:L2700-L2704")]
    [InlineData("E-009")]
    [InlineData("src/Payments/RefundProcessor.cs:40")]
    [InlineData("src/Payments/RefundProcessor.cs:15-49")]
    [InlineData("RefundProcessor.cs:40")]
    public void Valid(string reference) => Assert.Null(new CitationValidator(new Source()).Check(reference));

    [Theory]
    [InlineData("E-002:L6000", "has only 5000 lines")]
    [InlineData("E-007", "does not exist")]
    [InlineData("E-009:L3", "has no lines to cite")]
    [InlineData("src/Payments/RefundProcessor.cs:63", "has only 58 lines")] // the guide's example line, past the end
    [InlineData("src/Payments/Missing.cs:1", "is not a file in the repository")]
    [InlineData("the lookup method", "is not a reference")]
    [InlineData("src/Payments/RefundProcessor.cs:50-40", "empty or reversed")]
    public void Invalid(string reference, string problem) =>
        Assert.Contains(problem, new CitationValidator(new Source()).Check(reference)!.Problem);
}
