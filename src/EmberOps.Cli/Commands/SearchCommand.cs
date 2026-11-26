using System.ComponentModel;
using EmberOps.Indexing.Search;
using EmberOps.Indexing.Store;
using Spectre.Console;
using Spectre.Console.Cli;

namespace EmberOps.Cli.Commands;

/// <summary><c>emberops search &lt;query&gt;</c>: ranked keyword search over the code index.</summary>
internal sealed class SearchCommand : Command<SearchCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "<query>")]
        [Description("Words to search for, e.g. \"transaction lookup\". Quote the query if it has spaces.")]
        public string Query { get; set; } = string.Empty;

        [CommandOption("--limit")]
        [Description("Maximum number of hits (1-50).")]
        [DefaultValue(10)]
        public int Limit { get; set; } = 10;
    }

    public override int Execute(CommandContext context, Settings settings, CancellationToken ct)
    {
        if (!File.Exists(IndexStore.DefaultPath))
        {
            AnsiConsole.MarkupLine("[red]No index found.[/] Run [bold]emberops index <repoPath>[/] first.");
            return 1;
        }

        using var store = IndexStore.Open(IndexStore.DefaultPath);
        var hits = new CodeSearch(store).Search(settings.Query, settings.Limit);
        if (hits.Count == 0)
        {
            AnsiConsole.MarkupLineInterpolated($"No matches for [bold]{settings.Query}[/].");
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn(new TableColumn("#").RightAligned())
            .AddColumn("Symbol")
            .AddColumn("Location")
            .AddColumn("Preview");

        var rank = 0;
        foreach (var hit in hits)
        {
            var s = hit.Symbol;
            var name = s.ContainingType is null ? s.Name : $"{ShortName(s.ContainingType)}.{s.Name}";
            var preview = string.Join('\n', hit.Preview.Select(p => $"{p.Number,4}  {p.Text.Trim()}"));

            // Text, not Markup: code is full of [brackets] that Spectre would read as styles.
            table.AddRow(
                new Text((++rank).ToString()),
                new Rows(new Text(name, new Style(decoration: Decoration.Bold)), new Text(s.Kind.ToString().ToLowerInvariant(), new Style(Color.Grey))),
                new Text(s.Location, new Style(Color.Blue)),
                new Text(preview));
        }

        AnsiConsole.Write(table);
        return 0;
    }

    /// <summary><c>Payments.TransactionLookup</c> → <c>TransactionLookup</c>.</summary>
    private static string ShortName(string qualified)
    {
        var dot = qualified.LastIndexOf('.');
        return dot < 0 ? qualified : qualified[(dot + 1)..];
    }
}
