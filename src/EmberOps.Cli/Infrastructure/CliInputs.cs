using EmberOps.Indexing.Store;
using Spectre.Console;

namespace EmberOps.Cli.Infrastructure;

/// <summary>Input handling shared by <c>timeline</c> and <c>investigate</c>: finding log files and opening the index.</summary>
internal static class CliInputs
{
    public static readonly string[] LogExtensions = [".log", ".txt", ".json", ".jsonl", ".clef", ".csv", ".tsv"];

    /// <summary>
    /// A case ID from the command line: an ID, a unique prefix of one, or <c>last</c> for the newest case. Null (after
    /// printing why) when none matches.
    /// </summary>
    public static string? ResolveCase(EmberOps.Agent.Case.CaseStore cases, string id)
    {
        var all = Directory.Exists(cases.Root)
            ? Directory.EnumerateDirectories(cases.Root)
                .Where(d => File.Exists(Path.Combine(d, "case.json")))
                .Select(Path.GetFileName)
                .OfType<string>()
                .Order(StringComparer.Ordinal)
                .ToList()
            : [];

        var matches = id.Equals("last", StringComparison.OrdinalIgnoreCase)
            ? all.TakeLast(1).ToList()
            : all.Contains(id, StringComparer.Ordinal) ? [id] : all.Where(c => c.StartsWith(id, StringComparison.Ordinal)).ToList();

        switch (matches.Count)
        {
            case 1:
                return matches[0];
            case 0:
                AnsiConsole.MarkupLineInterpolated($"[red]No case '{id}' in {cases.Root}.[/] Pass a case ID, or 'last'.");
                return null;
            default:
                AnsiConsole.MarkupLineInterpolated($"[red]'{id}' matches {matches.Count} cases:[/] {string.Join(", ", matches.TakeLast(5))}");
                return null;
        }
    }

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
    /// Opens the catalog index for <paramref name="repo"/>, indexing it first if it has none. A stale index is used
    /// as it is, with a warning: rebuilding it here would change what a replayed run sees. With no repo, the only
    /// index in the catalog is used; null when there's none, or several and no way to choose.
    /// </summary>
    public static async Task<IndexStore?> OpenIndexAsync(string? repo, CancellationToken ct)
    {
        var catalog = new IndexCatalog();
        catalog.MigrateLegacy();

        if (repo is null)
        {
            var all = catalog.List();
            if (all.Count > 1)
            {
                AnsiConsole.MarkupLineInterpolated(
                    $"[yellow]![/] [dim]{all.Count} repositories are indexed; pass --repo to choose one: {string.Join(", ", all.Select(i => i.RepoPath))}[/]");
            }

            return all is [var only] ? IndexStore.Open(only.DatabasePath) : null;
        }

        var freshness = catalog.Check(repo);
        if (freshness.State == FreshnessState.Missing)
        {
            var (stats, _) = await AnsiConsole.Status().StartAsync($"Indexing {repo}...",
                _ => IndexBuilder.BuildAsync(catalog, repo, log: null, ct));
            AnsiConsole.MarkupLineInterpolated($"[dim]Indexed {stats.Symbols:N0} symbols and {stats.Literals:N0} literals from {stats.RepoRoot}[/]");
        }
        else if (freshness.State == FreshnessState.Stale)
        {
            AnsiConsole.MarkupLineInterpolated(
                $"[yellow]![/] [dim]The index is out of date: {freshness.Reason} Run `emberops index {repo}` to update it.[/]");
        }

        return IndexStore.Open(catalog.PathFor(repo));
    }
}
