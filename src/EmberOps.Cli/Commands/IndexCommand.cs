using System.ComponentModel;
using EmberOps.Indexing.Loading;
using EmberOps.Indexing.Store;
using Spectre.Console;
using Spectre.Console.Cli;

namespace EmberOps.Cli.Commands;

/// <summary>
/// <c>emberops index &lt;repoPath&gt;</c>: builds (or rebuilds) a repository's index in <c>.emberops/indexes/</c>.
/// <c>emberops index --list</c>: shows every indexed repository and whether its index is up to date. Local only, $0.
/// </summary>
internal sealed class IndexCommand : AsyncCommand<IndexCommand.Settings>
{
    private const int MaxDiagnosticsShown = 15;

    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "[repoPath]")]
        [Description("Repository folder holding the .sln or .slnx (or the solution file itself).")]
        public string? RepoPath { get; set; }

        [CommandOption("--list")]
        [Description("List the indexed repositories instead of indexing one.")]
        public bool List { get; set; }

        public override ValidationResult Validate() => (List, RepoPath) switch
        {
            (true, not null) => ValidationResult.Error("Pass a repository or --list, not both."),
            (true, null) => ValidationResult.Success(),
            (false, null) => ValidationResult.Error("Pass the repository to index, or --list."),
            (false, var repo) => Directory.Exists(repo) || File.Exists(repo) ? ValidationResult.Success() : ValidationResult.Error($"Not found: {repo}"),
        };
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken ct)
    {
        var catalog = new IndexCatalog();
        catalog.MigrateLegacy();
        if (settings.List)
        {
            return ListIndexes(catalog);
        }

        var repo = settings.RepoPath!;
        var (stats, path) = await AnsiConsole.Status().StartAsync(
            $"Indexing {repo}...",
            _ => IndexBuilder.BuildAsync(catalog, repo, log: null, ct));

        RenderDiagnostics(stats.Diagnostics);

        var mode = stats.Mode == LoadMode.Semantic
            ? "[green]semantic[/]"
            : $"[yellow]syntax-only[/] [dim]({Markup.Escape(stats.FallbackReason ?? "")})[/]";

        var table = new Table().Border(TableBorder.Rounded).AddColumn("Index").AddColumn(new TableColumn("Value").RightAligned());
        table.AddRow(new Text("Mode"), new Markup(mode));
        table.AddRow("Files", stats.Files.ToString("N0"));
        table.AddRow("Symbols", stats.Symbols.ToString("N0"));
        table.AddRow("Call edges", stats.Calls.ToString("N0"));
        table.AddRow("Implements edges", stats.Implements.ToString("N0"));
        table.AddRow("Literals", stats.Literals.ToString("N0"));
        table.AddRow("Config keys", stats.ConfigKeys.ToString("N0"));
        table.AddRow("Elapsed", $"{stats.Elapsed.TotalSeconds:N1} s");
        AnsiConsole.Write(table);

        AnsiConsole.MarkupLineInterpolated($"[dim]Repository {stats.RepoRoot}[/]");
        AnsiConsole.MarkupLineInterpolated($"[dim]Index      {path}[/]");
        return 0;
    }

    private static int ListIndexes(IndexCatalog catalog)
    {
        var all = catalog.List();
        if (all.Count == 0)
        {
            AnsiConsole.MarkupLine("No repositories indexed yet. Run [bold]emberops index <repoPath>[/].");
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("Repository").AddColumn("Indexed").AddColumn(new TableColumn("Symbols").RightAligned()).AddColumn("Status");
        foreach (var info in all)
        {
            var freshness = info.RepoPath is { } repo ? IndexFreshness.Check(info, repo) : new IndexFreshness(FreshnessState.Unknown, "no repository recorded", info);
            var status = freshness.State switch
            {
                FreshnessState.Fresh => "[green]up to date[/]",
                FreshnessState.Stale => $"[yellow]out of date[/] [dim]{Markup.Escape(freshness.Reason ?? "")}[/]",
                _ => $"[dim]{Markup.Escape(freshness.Reason ?? "unknown")}[/]",
            };
            table.AddRow(
                new Text(info.RepoPath ?? Path.GetFileName(info.DatabasePath)),
                new Text(info.IndexedAt?.ToLocalTime().ToString("MMM d, HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "?"),
                new Text(info.Symbols.ToString("N0")),
                new Markup(status));
        }

        AnsiConsole.Write(table);
        return 0;
    }

    private static void RenderDiagnostics(IReadOnlyList<string> diagnostics)
    {
        foreach (var d in diagnostics.Take(MaxDiagnosticsShown))
        {
            AnsiConsole.MarkupLineInterpolated($"[yellow]![/] [dim]{d}[/]");
        }

        if (diagnostics.Count > MaxDiagnosticsShown)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]... and {diagnostics.Count - MaxDiagnosticsShown} more[/]");
        }
    }
}
