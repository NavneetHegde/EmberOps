using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Human;
using EmberOps.Agent.Model;
using EmberOps.Agent.Tests.Loop;
using EmberOps.Agent.Tools;
using EmberOps.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EmberOps.Web.Tests;

/// <summary>
/// The Web side of the loop without a browser: the host runs the investigation in the background, the channel
/// pauses it on a question, and an "answer button" (a method call) lets it go on.
/// </summary>
/// <remarks>Works in a temp folder as the current directory, as the Web app does in its workspace.</remarks>
[Collection(CurrentDirectory.Collection)]
public sealed class InvestigationHostTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private readonly string _previousDir = Directory.GetCurrentDirectory();
    private readonly string _dir = Directory.CreateTempSubdirectory("emberops-web-").FullName;
    private readonly ScriptedChatClient _model = new();
    private readonly InvestigationHost _host;

    public InvestigationHostTests()
    {
        Directory.SetCurrentDirectory(_dir);
        _host = new InvestigationHost(_model, new CaseStore(), Options.Create(new PricingOptions()), Options.Create(new BudgetOptions()),
            Options.Create(new OutboundOptions()), NullLogger<InvestigationHost>.Instance);
    }

    [Fact]
    public async Task Question_PausesTheRun_AnswerContinuesIt_ReportIsWritten()
    {
        _model.Call(InvestigationTools.RequestEvidence, new
            {
                questions = new[] { new { question = "Does the transCookie differ from the sale's?", why = "Tests H1", kind = "fact" } },
            })
            .Call(InvestigationTools.FinishInvestigation, Report());

        var run = _host.Get(_host.Start(Request()))!;
        var waiting = await WaitFor(run, s => s.State == RunState.WaitingForYou);

        var pending = Assert.IsType<PendingQuestions>(waiting.Pending);
        Assert.Equal("Does the transCookie differ from the sale's?", pending.Questions.Single().Text);
        Assert.Equal("E-001", waiting.Evidence[0].Id);
        Assert.NotEmpty(waiting.Timelines); // the sample logs correlate with the ticket

        Assert.True(run.Answer([new Answer(pending.Questions[0].Id, "Yes, it differs")]));
        Assert.False(run.Answer([Answer.Skip(pending.Questions[0].Id)])); // a second click finds nothing to answer

        var done = await WaitFor(run, s => !s.IsActive);
        Assert.Equal(RunState.Finished, done.State);
        Assert.True(done.HasReport);
        Assert.Null(done.Pending);
        Assert.Equal("Yes, it differs", done.Feed[0].Answers.Single().Answer);
        Assert.True(File.Exists(Path.Combine(_dir, ".emberops", "cases", run.Id, "report.md")));
    }

    [Fact]
    public async Task Cancel_WhileWaitingForAnAnswer_ReleasesTheLoop()
    {
        _model.Call(InvestigationTools.RequestEvidence, new
        {
            questions = new[] { new { question = "Anything?", why = "Tests H1", kind = "fact" } },
        });

        var id = _host.Start(Request());
        var run = _host.Get(id)!;
        await WaitFor(run, s => s.State == RunState.WaitingForYou);

        Assert.True(await _host.CancelAsync(id).WaitAsync(Wait));
        Assert.Equal(RunState.Cancelled, run.Snapshot.State);
        Assert.Null(run.Snapshot.Pending);
    }

    [Fact]
    public void Start_WithoutLogs_IsRejectedBeforeAnythingRuns()
    {
        var request = Request() with { LogPaths = [] };
        var ex = Assert.Throws<InvestigationInputException>(() => _host.Start(request));
        Assert.Contains("log file", ex.Message);
        Assert.Empty(_host.Runs);
    }

    [Fact]
    public void Start_ForARepoWithoutAnIndex_SaysToIndexItFirst()
    {
        var request = Request() with { RepoPath = _dir };
        var ex = Assert.Throws<InvestigationInputException>(() => _host.Start(request));
        Assert.Contains("no code index", ex.Message);
    }

    [Fact]
    public async Task ChosenModelAndBudget_ReachEveryRequestAndTheCase()
    {
        var model = new ScriptedChatClient().Call(InvestigationTools.FinishInvestigation, Report());
        var other = new PricingOptions { InputPerMillion = 1m, OutputPerMillion = 2m };
        using var host = new InvestigationHost(model, new CaseStore(), Options.Create(new PricingOptions()), Options.Create(new BudgetOptions()),
            Options.Create(new OutboundOptions()), NullLogger<InvestigationHost>.Instance,
            Options.Create(new EmberOptions { Models = [new ModelChoice { Id = "muse-other", Pricing = other }] }));

        var run = host.Get(host.Start(Request() with { Model = "muse-other", BudgetUsd = 0.20m }))!;
        Assert.Equal(0.20m, run.Snapshot.BudgetUsd);
        await WaitFor(run, s => !s.IsActive);

        Assert.NotEmpty(model.Requests);
        Assert.All(model.Requests, r => Assert.Equal("muse-other", r.Options?.ModelId));
        var limits = new CaseStore().Load(run.Id).Limits;
        Assert.Equal("muse-other", limits.Model);
        Assert.Equal(0.20m, limits.BudgetUsd);
    }

    [Fact]
    public async Task DefaultModel_SendsNoModelId_SoOldCassettesStillMatch()
    {
        _model.Call(InvestigationTools.FinishInvestigation, Report());
        var run = _host.Get(_host.Start(Request() with { Model = new EmberOptions().Model }))!;
        await WaitFor(run, s => !s.IsActive);

        Assert.All(_model.Requests, r => Assert.Null(r.Options?.ModelId));
    }

    [Fact]
    public void Start_WithAModelThatIsNotConfigured_IsRejected()
    {
        var ex = Assert.Throws<InvestigationInputException>(() => _host.Start(Request() with { Model = "gpt-something" }));
        Assert.Contains("gpt-something", ex.Message);
        Assert.Empty(_host.Runs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(2.01)] // above the $2 limit per investigation
    public void Start_WithABudgetOutOfRange_IsRejected(decimal budget)
    {
        Assert.Throws<InvestigationInputException>(() => _host.Start(Request() with { BudgetUsd = budget }));
        Assert.Empty(_host.Runs);
    }

    [Fact]
    public void Start_AboveWhatsLeftOfTheGlobalCap_IsRejected_UnlessTheRunIsFree()
    {
        using var host = new InvestigationHost(_model, new CaseStore(), Options.Create(new PricingOptions()),
            Options.Create(new BudgetOptions { GlobalUsd = 1m, MaxPerInvestigationUsd = 2m }),
            Options.Create(new OutboundOptions()), NullLogger<InvestigationHost>.Instance);

        var ex = Assert.Throws<InvestigationInputException>(() => host.Start(Request() with { BudgetUsd = 1.50m }));
        Assert.Contains("global cap", ex.Message);

        // Offline spends nothing, so only the per-investigation limit applies.
        Assert.NotNull(host.Get(host.Start(Request() with { Mode = OutboundMode.Offline, BudgetUsd = 1.50m })));
    }

    [Fact]
    public async Task Answer_DoesNotRunTheLoopInsideTheClick()
    {
        // The continuation after the await blocks until released. If the channel completed its task inline,
        // Answer would run that continuation itself and never return.
        var release = new ManualResetEventSlim();
        var channel = new WebHumanChannel(_ => { });
        var asked = Task.Run(async () =>
        {
            await channel.AskAsync([new Question("Q1", "?", "why", "fact")], CancellationToken.None);
            release.Wait(Wait);
        });

        while (channel.Pending is null)
        {
            await Task.Delay(10);
        }

        var answered = Task.Run(() => channel.Answer([Answer.Skip("Q1")]));
        Assert.Same(answered, await Task.WhenAny(answered, Task.Delay(Wait)));
        Assert.True(await answered);

        release.Set();
        await asked.WaitAsync(Wait);
    }

    public void Dispose()
    {
        _host.Dispose();
        Directory.SetCurrentDirectory(_previousDir);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A file still open on a slow machine; the temp folder gets cleaned eventually.
        }
    }

    private InvestigationRequest Request() => SampleRequest(_dir);

    /// <summary>The PaymentsDemo ticket and logs, copied into <paramref name="dir"/>, with no repository.</summary>
    internal static InvestigationRequest SampleRequest(string dir)
    {
        var samples = Path.Combine(RepoRoot(), "samples", "PaymentsDemo", "logs");
        var uploads = Path.Combine(dir, "uploads");
        Directory.CreateDirectory(uploads);
        var copies = Directory.EnumerateFiles(samples).Select(f =>
        {
            var target = Path.Combine(uploads, Path.GetFileName(f));
            File.Copy(f, target, overwrite: true);
            return target;
        }).ToList();

        var ticket = copies.Single(f => Path.GetFileName(f).StartsWith("ticket", StringComparison.Ordinal));
        return new InvestigationRequest(CaseStore.NewId(), ticket, copies.Where(f => f != ticket).ToList(), RepoPath: null, OutboundMode.Auto);
    }

    private static async Task<RunSnapshot> WaitFor(InvestigationRun run, Func<RunSnapshot, bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            var s = run.Snapshot;
            if (condition(s))
            {
                return s;
            }

            Assert.False(s.State == RunState.Failed, s.Detail);
            await Task.Delay(20);
        }

        throw new TimeoutException($"The run stayed {run.Snapshot.State}: {run.Snapshot.Detail}");
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EmberOps.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException("EmberOps.slnx not found above the test folder.");
    }

    private static object Report() => new
    {
        ticket_id = "12345",
        summary = "Refund marked completed though nothing was sent.",
        status = "likely_cause",
        root_cause = new { statement = "TransactionLookup.FindAsync matches on order ID only.", confidence = 0.85 },
        evidence = new[] { new { @ref = "E-002", kind = "log", finding = "Refund skipped" } },
        still_unknown = new[] { "Other connectors" },
        rejected_hypotheses = Array.Empty<object>(),
    };
}
