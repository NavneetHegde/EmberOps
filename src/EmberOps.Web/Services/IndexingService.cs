using System.Collections.Concurrent;
using EmberOps.Indexing.Store;

namespace EmberOps.Web.Services;

public enum IndexJobState
{
    Running,
    Done,
    Failed,
    Cancelled,
}

/// <summary>One index build, as the page shows it. Replaced, never changed, so reading it from a page is safe.</summary>
/// <param name="Progress">The latest diagnostic line from the indexer, or a summary once it's done.</param>
public sealed record IndexJobSnapshot(string Repo, IndexJobState State, string Progress, DateTimeOffset StartedAt, DateTimeOffset? EndedAt)
{
    public bool IsActive => State == IndexJobState.Running;
}

/// <summary>
/// Builds code indexes for the Web app on background tasks: one job per repository at a time, outliving the page
/// that started it, like <see cref="InvestigationHost"/> does for runs.
/// </summary>
/// <remarks>
/// It indexes in this process. <c>MSBuildWorkspace</c> already evaluates projects in its own BuildHost process,
/// so the web server doesn't load MSBuild itself; what stays here is the Roslyn compilation while it's extracted,
/// released when the job ends. The build goes to a temp file and replaces the old index only when it's complete
/// (<see cref="IndexBuilder"/>), so a run started meanwhile reads the old one.
/// </remarks>
public sealed class IndexingService : IDisposable
{
    /// <summary>Builds the index for a repository, reporting progress lines. Replaced in tests.</summary>
    public delegate Task Builder(string repo, Action<string> progress, CancellationToken ct);

    private readonly ConcurrentDictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly InvestigationHost _host;
    private readonly Builder _build;
    private readonly ILogger<IndexingService>? _log;

    public IndexingService(InvestigationHost host, ILogger<IndexingService> log)
        : this(host, DefaultBuilder, log)
    {
    }

    internal IndexingService(InvestigationHost host, Builder build, ILogger<IndexingService>? log = null)
    {
        _host = host;
        _build = build;
        _log = log;
    }

    /// <summary>Raised after any job changes, on the job's thread. Components go through <c>InvokeAsync(StateHasChanged)</c>.</summary>
    public event Action? Changed;

    /// <summary>The latest job for <paramref name="repo"/>, running or ended. Null if it was never indexed here.</summary>
    public IndexJobSnapshot? Get(string repo) => _jobs.GetValueOrDefault(IndexCatalog.KeyFor(repo))?.Snapshot;

    /// <summary>True while any job is running.</summary>
    public bool AnyActive => _jobs.Values.Any(j => j.Snapshot.IsActive);

    /// <summary>
    /// Starts indexing <paramref name="repo"/> and returns at once. If it's already being indexed, the running job
    /// is returned instead of a second one (a double click).
    /// </summary>
    /// <exception cref="InvestigationInputException">The folder doesn't exist, or a running investigation has its index open.</exception>
    public IndexJobSnapshot Start(string repo)
    {
        var path = repo.Trim().Trim('"');
        if (!Directory.Exists(path) && !File.Exists(path))
        {
            throw new InvestigationInputException($"Repository not found: {path}");
        }

        var root = IndexCatalog.RepoRoot(path);
        var key = IndexCatalog.KeyFor(root);
        if (_jobs.TryGetValue(key, out var existing) && existing.Snapshot.IsActive)
        {
            return existing.Snapshot;
        }

        // A running investigation keeps the index file open, and Windows won't replace an open file.
        if (_host.IsUsing(root))
        {
            throw new InvestigationInputException("An investigation is using this repository's index. Reindex it when the run ends.");
        }

        var job = new Job(root, OnChanged);
        if (existing is null ? !_jobs.TryAdd(key, job) : !_jobs.TryUpdate(key, job, existing))
        {
            return _jobs[key].Snapshot; // another click won the race
        }

        job.Run(path, _build, _log);
        return job.Snapshot;
    }

    /// <summary>Cancels the running job for <paramref name="repo"/>. The previous index, if any, is kept.</summary>
    public void Cancel(string repo)
    {
        if (_jobs.TryGetValue(IndexCatalog.KeyFor(repo), out var job))
        {
            job.Cancel();
        }
    }

    /// <summary>Completes when the job for <paramref name="repo"/> ends. For tests.</summary>
    internal Task Completion(string repo) => _jobs.TryGetValue(IndexCatalog.KeyFor(repo), out var job) ? job.Completion : Task.CompletedTask;

    public void Dispose()
    {
        foreach (var job in _jobs.Values)
        {
            job.Cancel();
        }
    }

    private void OnChanged() => Changed?.Invoke();

    private static async Task DefaultBuilder(string repo, Action<string> progress, CancellationToken ct)
    {
        var (stats, _) = await IndexBuilder.BuildAsync(CodeIndexFiles.Catalog(), repo, progress, ct);
        progress($"Indexed {stats.Files:N0} files and {stats.Symbols:N0} symbols ({stats.Mode}) in {stats.Elapsed.TotalSeconds:N1} s.");
    }

    private sealed class Job(string repo, Action changed)
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly Lock _sync = new();
        private IndexJobSnapshot _snapshot = new(repo, IndexJobState.Running, "Loading the solution…", DateTimeOffset.UtcNow, null);

        public Task Completion { get; private set; } = Task.CompletedTask;

        public IndexJobSnapshot Snapshot
        {
            get
            {
                lock (_sync)
                {
                    return _snapshot;
                }
            }
        }

        public void Run(string path, Builder build, ILogger? log)
        {
            Completion = Task.Run(async () =>
            {
                try
                {
                    await build(path, line => Publish(IndexJobState.Running, line), _cts.Token);
                    Publish(IndexJobState.Done, null);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    Publish(IndexJobState.Cancelled, "Cancelled. The previous index, if any, is unchanged.");
                }
                catch (Exception ex)
                {
                    log?.LogError(ex, "Indexing {Repo} failed", repo);
                    Publish(IndexJobState.Failed, ex.Message);
                }
            });
        }

        public void Cancel()
        {
            if (Snapshot.IsActive)
            {
                _cts.Cancel();
            }
        }

        private void Publish(IndexJobState state, string? progress)
        {
            lock (_sync)
            {
                if (!_snapshot.IsActive)
                {
                    return; // ended: late progress lines don't reopen it
                }

                _snapshot = _snapshot with
                {
                    State = state,
                    Progress = progress ?? _snapshot.Progress,
                    EndedAt = state == IndexJobState.Running ? null : DateTimeOffset.UtcNow,
                };
            }

            changed();
        }
    }
}
