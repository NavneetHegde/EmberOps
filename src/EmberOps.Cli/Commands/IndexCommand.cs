using System.ComponentModel;
using EmberOps.Indexing;
using EmberOps.Indexing.Loading;
using EmberOps.Indexing.Store;
using Spectre.Console;
using Spectre.Console.Cli;

namespace EmberOps.Cli.Commands;

/// <summary><c>emberops index &lt;repoPath&gt;</c>: builds <c>.emberops/index.db</c> for a repository. Local only, $0.</summary>
internal sealed class IndexCommand : AsyncCommand<IndexCommand.Settings>
{
    private const int MaxDiagnosticsShown = 15;

    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "<repoPath>")]
        [Description("Repository folder holding the .sln or .slnx (or the solution file itself).")]
        public string RepoPath { get; set; } = string.Empty;

        public override ValidationResult Validate() =>
            Directory.Exists(RepoPath) || File.Exists(RepoPath)
                ? ValidationResult.Success()
                : ValidationResult.Error($"Not found: {RepoPath}");
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken ct)
    {
        using var store = IndexStore.Open(IndexStore.DefaultPath);

        var stats = await AnsiConsole.Status().StartAsync(
            $"Indexing {settings.RepoPath}...",
            _ => RepositoryIndexer.IndexAsync(settings.RepoPath, store, log: null, ct));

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
        AnsiConsole.MarkupLineInterpolated($"[dim]Index      {store.DatabasePath}[/]");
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
