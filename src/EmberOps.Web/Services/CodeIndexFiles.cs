using EmberOps.Indexing.Store;

namespace EmberOps.Web.Services;

/// <summary>What the New investigation page shows for the repository box.</summary>
public enum RepoIndexState
{
    /// <summary>No repository typed in. The only indexed repository is used, if there's exactly one.</summary>
    NoRepo,

    /// <summary>No repository typed in, and several are indexed: there's no way to choose.</summary>
    Ambiguous,

    /// <summary>The folder or solution file doesn't exist.</summary>
    NotFound,

    Missing,
    Fresh,
    Stale,

    /// <summary>The index exists but can't be compared with the code; it's usable.</summary>
    Unknown,
}

/// <summary>The index status for one repository path.</summary>
/// <param name="Repo">The normalized repository folder. Null for <see cref="RepoIndexState.NoRepo"/>.</param>
/// <param name="Info">The index used: the repository's own, or (with no repository) the only one in the catalog.</param>
public sealed record RepoIndexStatus(RepoIndexState State, string? Repo, string? Reason, IndexInfo? Info)
{
    /// <summary>A run can start: there's an index to use, or none was asked for.</summary>
    public bool CanStart => State is RepoIndexState.NoRepo or RepoIndexState.Fresh or RepoIndexState.Stale or RepoIndexState.Unknown;
}

/// <summary>
/// The Web app's view of the <see cref="IndexCatalog"/>: which repository has an index, and whether it's current.
/// Building one is <see cref="IndexingService"/>'s job.
/// </summary>
public static class CodeIndexFiles
{
    public static IndexCatalog Catalog()
    {
        var catalog = new IndexCatalog();
        catalog.MigrateLegacy();
        return catalog;
    }

    /// <summary>The status of <paramref name="repo"/>'s index. Opens the index briefly; doesn't hash anything.</summary>
    public static RepoIndexStatus Status(string? repo)
    {
        var catalog = Catalog();
        if (string.IsNullOrWhiteSpace(repo))
        {
            var all = catalog.List();
            return all switch
            {
                [] => new(RepoIndexState.NoRepo, null, "No code index: code tools will be unavailable. Enter a repository to index it.", null),
                [var only] => new(RepoIndexState.NoRepo, null, null, only),
                _ => new(RepoIndexState.Ambiguous, null, $"{all.Count} repositories are indexed. Enter the one to investigate.", null),
            };
        }

        var path = repo.Trim().Trim('"');
        if (!Directory.Exists(path) && !File.Exists(path))
        {
            return new(RepoIndexState.NotFound, null, $"Repository not found: {path}", null);
        }

        var root = IndexCatalog.RepoRoot(path);
        var freshness = catalog.Check(root);
        return freshness.State switch
        {
            FreshnessState.Missing => new(RepoIndexState.Missing, root, "This repository has no index yet.", null),
            FreshnessState.Fresh => new(RepoIndexState.Fresh, root, null, freshness.Info),
            FreshnessState.Stale => new(RepoIndexState.Stale, root, $"The index is out of date: {freshness.Reason}", freshness.Info),
            _ => new(RepoIndexState.Unknown, root, freshness.Reason, freshness.Info),
        };
    }

    /// <summary>Throws <see cref="InvestigationInputException"/> when <paramref name="repo"/> has no usable index.</summary>
    public static void Check(string? repo)
    {
        var status = Status(repo);
        if (!status.CanStart)
        {
            throw new InvestigationInputException(status.State == RepoIndexState.Missing
                ? $"{status.Repo} has no code index yet. Index it first (the button under the repository box)."
                : status.Reason ?? "The repository can't be used.");
        }
    }

    /// <summary>Opens the index for a run. Null when no repository was named and the catalog doesn't have exactly one.</summary>
    public static IndexStore? Open(string? repo)
    {
        Check(repo);
        return Status(repo).Info is { } info ? IndexStore.Open(info.DatabasePath) : null;
    }

    /// <summary>
    /// The index a case used, for checking its report's citations. A case from before the catalog has no repository
    /// recorded; it gets the only index there is, as it did when there was one <c>index.db</c>. Null otherwise.
    /// </summary>
    public static IndexStore? OpenForCase(string? repoPath)
    {
        var catalog = Catalog();
        var path = repoPath is null ? catalog.Only()?.DatabasePath : catalog.Find(repoPath);
        return path is null ? null : IndexStore.Open(path);
    }
}
