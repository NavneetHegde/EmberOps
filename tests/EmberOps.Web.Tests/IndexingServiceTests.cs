using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Model;
using EmberOps.Agent.Tests.Loop;
using EmberOps.Agent.Tools;
using EmberOps.Indexing.Store;
using EmberOps.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EmberOps.Web.Tests;

/// <summary>Indexing from the Web app: one job per repository, refused while a run uses the index, statuses for the page.</summary>
[Collection(CurrentDirectory.Collection)]
public sealed class IndexingServiceTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private readonly string _previousDir = Directory.GetCurrentDirectory();
    private readonly string _dir = Directory.CreateTempSubdirectory("emberops-webindex-").FullName;
    private readonly ScriptedChatClient _model = new();
    private readonly InvestigationHost _host;

    public IndexingServiceTests()
    {
        Directory.SetCurrentDirectory(_dir);
        _host = new InvestigationHost(_model, new CaseStore(), Options.Create(new PricingOptions()), Options.Create(new BudgetOptions()),
            Options.Create(new OutboundOptions()), NullLogger<InvestigationHost>.Instance);
    }

    [Fact]
    public async Task Start_Twice_ReturnsTheRunningJob_ThenTheRealBuildMakesTheRepoFresh()
    {
        var repo = Repo("PaymentsDemo");
        Assert.Equal(RepoIndexState.Missing, CodeIndexFiles.Status(repo).State);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builds = 0;
        using var service = new IndexingService(_host, async (r, progress, ct) =>
        {
            Interlocked.Increment(ref builds);
            progress("Loading the solution");
            await gate.Task.WaitAsync(ct);
            await IndexBuilder.BuildAsync(CodeIndexFiles.Catalog(), r, progress, ct);
        });

        var first = service.Start(repo);
        var second = service.Start(repo + Path.DirectorySeparatorChar); // a double click, spelled differently
        Assert.True(first.IsActive);
        Assert.Same(first, second);

        gate.SetResult();
        await service.Completion(repo).WaitAsync(Wait);

        Assert.Equal(1, builds);
        Assert.Equal(IndexJobState.Done, service.Get(repo)!.State);
        Assert.Equal(RepoIndexState.Fresh, CodeIndexFiles.Status(repo).State);
    }

    [Fact]
    public async Task Failure_IsShownOnTheJob_AndANewStartIsAllowed()
    {
        var repo = Repo("PaymentsDemo");
        var fail = true;
        using var service = new IndexingService(_host, (_, _, _) => fail ? throw new IOException("disk full") : Task.CompletedTask);

        service.Start(repo);
        await service.Completion(repo).WaitAsync(Wait);
        Assert.Equal(IndexJobState.Failed, service.Get(repo)!.State);
        Assert.Equal("disk full", service.Get(repo)!.Progress);

        fail = false;
        service.Start(repo);
        await service.Completion(repo).WaitAsync(Wait);
        Assert.Equal(IndexJobState.Done, service.Get(repo)!.State);
    }

    [Fact]
    public async Task Cancel_EndsTheJobAsCancelled()
    {
        var repo = Repo("PaymentsDemo");
        using var service = new IndexingService(_host, (_, _, ct) => Task.Delay(Timeout.Infinite, ct));

        service.Start(repo);
        service.Cancel(repo);
        await service.Completion(repo).WaitAsync(Wait);

        Assert.Equal(IndexJobState.Cancelled, service.Get(repo)!.State);
    }

    [Fact]
    public async Task Start_WhileAnInvestigationUsesTheIndex_IsRefused()
    {
        var repo = Repo("PaymentsDemo");
        await IndexBuilder.BuildAsync(CodeIndexFiles.Catalog(), repo);

        // A question keeps the run going (waiting for an answer) with the index open.
        _model.Call(InvestigationTools.RequestEvidence, new { questions = new[] { new { question = "?", why = "Tests H1", kind = "fact" } } });
        var run = _host.Get(_host.Start(InvestigationHostTests.SampleRequest(_dir) with { RepoPath = repo }))!;
        await WaitFor(() => run.Snapshot.State == RunState.WaitingForYou);

        using var service = new IndexingService(_host, (_, _, _) => Task.CompletedTask);
        var ex = Assert.Throws<InvestigationInputException>(() => service.Start(repo));
        Assert.Contains("investigation is using", ex.Message);

        await _host.CancelAsync(run.Id);
        service.Start(repo); // allowed once the run has ended
    }

    [Fact]
    public async Task Status_WithNoRepoTyped_UsesTheOnlyIndex_OrAsksWhenThereAreSeveral()
    {
        Assert.Equal(RepoIndexState.NoRepo, CodeIndexFiles.Status(null).State);
        Assert.Null(CodeIndexFiles.Status(null).Info);

        var a = Repo("PaymentsDemo");
        await IndexBuilder.BuildAsync(CodeIndexFiles.Catalog(), a);
        Assert.True(IndexCatalog.SamePath(a, CodeIndexFiles.Status(null).Info!.RepoPath!));

        await IndexBuilder.BuildAsync(CodeIndexFiles.Catalog(), Repo("SBOMViewer"));
        var both = CodeIndexFiles.Status(null);
        Assert.Equal(RepoIndexState.Ambiguous, both.State);
        Assert.False(both.CanStart);
    }

    [Fact]
    public async Task OpenForCase_OpensThatCasesRepoIndex_NotTheLatest()
    {
        var a = Repo("PaymentsDemo");
        var b = Repo("SBOMViewer");
        await IndexBuilder.BuildAsync(CodeIndexFiles.Catalog(), a);
        await IndexBuilder.BuildAsync(CodeIndexFiles.Catalog(), b); // built last

        using (var index = CodeIndexFiles.OpenForCase(a))
        {
            Assert.True(IndexCatalog.SamePath(a, index!.GetMeta("repo_path")!));
        }

        Assert.Null(CodeIndexFiles.OpenForCase(null)); // an old case, and two indexes: no way to tell
    }

    [Fact]
    public void LegacyIndex_IsMovedIntoTheCatalog_OnFirstUse()
    {
        var repo = Repo("PaymentsDemo");
        using (var store = IndexStore.Open(IndexCatalog.DefaultLegacyPath))
        using (var run = store.BeginRun())
        {
            store.SetMeta("repo_path", repo);
            store.SetMeta("indexed_at", DateTimeOffset.UtcNow.ToString("O"));
            run.Commit();
        }

        Assert.NotEqual(RepoIndexState.Missing, CodeIndexFiles.Status(repo).State);
        Assert.False(File.Exists(IndexCatalog.DefaultLegacyPath));
    }

    public void Dispose()
    {
        _host.Dispose();
        Directory.SetCurrentDirectory(_previousDir);
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A file still open on a slow machine; the temp folder gets cleaned eventually.
        }
    }

    private string Repo(string name)
    {
        var path = Directory.CreateDirectory(Path.Combine(_dir, "repos", name)).FullName;
        var file = Path.Combine(path, "Refund.cs");
        File.WriteAllText(file, "public class Refund { public void Send() { } }");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5)); // older than any index built in the test
        return path;
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(20);
        }
    }
}

/// <summary>The Web tests change the process's current directory, as the Web app does: they can't run in parallel.</summary>
[CollectionDefinition(Collection, DisableParallelization = true)]
public sealed class CurrentDirectory
{
    public const string Collection = "Current directory";
}
