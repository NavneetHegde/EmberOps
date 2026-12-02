using System.Globalization;
using EmberOps.Indexing.Config;
using EmberOps.Indexing.Loading;

namespace EmberOps.Indexing.Store;

public enum FreshnessState
{
    /// <summary>The repository has no index.</summary>
    Missing,

    /// <summary>No indexed file was deleted and none is newer than the index.</summary>
    Fresh,

    /// <summary>The code changed after the index was built; <see cref="IndexFreshness.Reason"/> says how.</summary>
    Stale,

    /// <summary>The index can't be compared with the code (no build time recorded, or the folder is gone).</summary>
    Unknown,
}

/// <summary>
/// Whether an index still matches its repository. Cheap enough for a page load: it stops at the first change.
/// </summary>
/// <remarks>
/// It compares files, not commits. Git rewrites the files a checkout or pull changes, so their write times move
/// past the index's build time; that catches commits, branch switches and uncommitted edits alike. HEAD alone
/// can't decide it: a repo inside a bigger one (samples/PaymentsDemo) sees HEAD move on every commit to the outer
/// repo. HEAD is only used to word the reason. It misses a file copied in with an old write time.
/// </remarks>
public sealed record IndexFreshness(FreshnessState State, string? Reason, IndexInfo? Info)
{
    public static readonly IndexFreshness Missing = new(FreshnessState.Missing, "This repository has no index yet.", null);

    public static IndexFreshness Check(IndexInfo info, string repoRoot)
    {
        if (!Directory.Exists(repoRoot))
        {
            return new(FreshnessState.Unknown, $"Repository folder not found: {repoRoot}", info);
        }

        if (info.IndexedAt is not { } indexedAt)
        {
            return new(FreshnessState.Unknown, "The index has no build time recorded. Reindex to check it.", info);
        }

        var head = GitHead.Read(repoRoot);
        var moved = info.GitHead is { } before && head is { } now && before != now ? $" (HEAD {Short(before)} → {Short(now)})" : "";

        using (var store = IndexStore.Open(info.DatabasePath))
        {
            foreach (var relative in store.FilePaths())
            {
                if (!File.Exists(Path.Combine(repoRoot, relative)))
                {
                    return new(FreshnessState.Stale, $"{relative} was deleted or moved{moved}.", info);
                }
            }
        }

        foreach (var file in SourceFiles(repoRoot))
        {
            var written = File.GetLastWriteTimeUtc(file);
            if (written > indexedAt.UtcDateTime)
            {
                var when = new DateTimeOffset(written).ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
                return new(FreshnessState.Stale, $"{RepoFiles.Relative(repoRoot, file)} changed {when}{moved}.", info);
            }
        }

        return new(FreshnessState.Fresh, null, info);
    }

    /// <summary>Everything an index run reads: C# files, project and solution files, appsettings and launchSettings.</summary>
    private static IEnumerable<string> SourceFiles(string root) =>
        RepoFiles.Enumerate(root, "*.cs")
            .Concat(RepoFiles.Enumerate(root, "*.csproj"))
            .Concat(Directory.EnumerateFiles(root, "*.sln"))
            .Concat(Directory.EnumerateFiles(root, "*.slnx"))
            .Concat(ConfigFlattener.FindConfigFiles(root));

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
}
