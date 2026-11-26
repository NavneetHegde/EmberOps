using EmberOps.Indexing;
using EmberOps.Indexing.Store;
using Spectre.Console;

namespace EmberOps.Cli.Infrastructure;

/// <summary>Input handling shared by <c>timeline</c> and <c>investigate</c>: finding log files and opening the index.</summary>
internal static class CliInputs
{
    public static readonly string[] LogExtensions = [".log", ".txt", ".json", ".jsonl", ".clef", ".csv", ".tsv"];

    /// <summary>The log file itself, or every log-like file under the folder, in name order, without the ticket.</summary>
    public static IReadOnlyList<string> LogFiles(string logs, string ticketPath)
    {
        if (File.Exists(logs))
        {
            return [Path.GetFullPath(logs)];
        }

        return Directory.EnumerateFiles(logs, "*", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .Where(p => LogExtensions.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase))
            .Where(p => !string.Equals(p, Path.GetFullPath(ticketPath), StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Opens <c>.emberops/index.db</c>, indexing <paramref name="repo"/> first if the index is missing or was
    /// built for a different repository. Null when there is no repo and no index.
    /// </summary>
    public static async Task<IndexStore?> OpenIndexAsync(string? repo, CancellationToken ct)
    {
        var exists = File.Exists(IndexStore.DefaultPath);
        if (repo is null)
        {
            return exists ? IndexStore.Open(IndexStore.DefaultPath) : null;
        }

        var store = IndexStore.Open(IndexStore.DefaultPath);
        try
        {
            var indexed = store.GetMeta("repo_path");
            var wanted = Path.GetFullPath(Directory.Exists(repo) ? repo : Path.GetDirectoryName(Path.GetFullPath(repo))!);
            if (indexed is null || !SamePath(indexed, wanted))
            {
                var stats = await AnsiConsole.Status().StartAsync($"Indexing {repo}...",
                    _ => RepositoryIndexer.IndexAsync(repo, store, log: null, ct));
                AnsiConsole.MarkupLineInterpolated($"[dim]Indexed {stats.Symbols:N0} symbols and {stats.Literals:N0} literals from {stats.RepoRoot}[/]");
            }

            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
