using System.ComponentModel;
using EmberOps.Core.Code;
using EmberOps.Core.Evidence;
using EmberOps.Core.Logs;
using EmberOps.Core.Tickets;
using EmberOps.Indexing;
using EmberOps.Indexing.Search;
using EmberOps.Indexing.Store;
using EmberOps.Logs.Parsing;
using EmberOps.Logs.Tickets;
using EmberOps.Logs.Timelines;
using Spectre.Console;
using Spectre.Console.Cli;

namespace EmberOps.Cli.Commands;

/// <summary>
/// <c>emberops timeline --ticket t.md --logs ./logs [--repo path]</c>: parses the ticket and logs, builds
/// the correlation timelines and maps each event to code. Local only, $0.
/// </summary>
internal sealed class TimelineCommand : AsyncCommand<TimelineCommand.Settings>
{
    private static readonly string[] LogExtensions = [".log", ".txt", ".json", ".jsonl", ".clef", ".csv", ".tsv"];

    public sealed class Settings : CommandSettings
    {
        [CommandOption("--ticket <path>")]
        [Description("Support ticket: text, Markdown or JSON.")]
        public string Ticket { get; set; } = string.Empty;

        [CommandOption("--logs <path>")]
        [Description("A log file, or a folder of them (.log, .txt, .json, .jsonl, .clef, .csv, .tsv).")]
        public string Logs { get; set; } = string.Empty;

        [CommandOption("--repo <path>")]
        [Description("Repository to map events to. Indexed first if .emberops/index.db is missing or for another repo.")]
        public string? Repo { get; set; }

        [CommandOption("--min-score <n>")]
        [Description("Hide events scoring below this. Use 0 to show everything kept.")]
        [DefaultValue(3)]
        public int MinScore { get; set; } = 3;

        public override ValidationResult Validate()
        {
            if (!File.Exists(Ticket))
            {
                return ValidationResult.Error($"Ticket not found: '{Ticket}'. Pass --ticket <path>.");
            }

            if (!File.Exists(Logs) && !Directory.Exists(Logs))
            {
                return ValidationResult.Error($"Logs not found: '{Logs}'. Pass --logs <file or folder>.");
            }

            return Repo is not null && !Directory.Exists(Repo) && !File.Exists(Repo)
                ? ValidationResult.Error($"Repository not found: {Repo}")
                : ValidationResult.Success();
        }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken ct)
    {
        // Evidence IDs: the ticket is E-001, then each log file in name order.
        var ticketPath = Path.GetFullPath(settings.Ticket);
        var ticket = TicketParser.Parse(await File.ReadAllTextAsync(ticketPath, ct), Path.GetFileName(ticketPath));
        var names = new Dictionary<EvidenceId, string> { [new EvidenceId(1)] = Path.GetFileName(ticketPath) };

        RenderTicket(ticket);

        var events = new List<LogEvent>();
        var files = new Table().Border(TableBorder.Rounded).AddColumn("Evidence").AddColumn("File").AddColumn("Format")
            .AddColumn(new TableColumn("Events").RightAligned());
        var selector = new ParserSelector();
        var nextId = 2;
        foreach (var path in LogFiles(settings.Logs, ticketPath))
        {
            ct.ThrowIfCancellationRequested();
            var parser = selector.SelectFor(path);
            if (parser is null)
            {
                AnsiConsole.MarkupLineInterpolated($"[yellow]![/] [dim]Skipped {path}: unrecognized format.[/]");
                continue;
            }

            var id = new EvidenceId(nextId++);
            names[id] = Path.GetFileName(path);
            var before = events.Count;
            using (var reader = new StreamReader(path))
            {
                events.AddRange(parser.Parse(id, reader));
            }

            files.AddRow(id.ToString(), Markup.Escape(Path.GetFileName(path)), parser.Name, (events.Count - before).ToString("N0"));
        }

        AnsiConsole.Write(files);

        using var store = await OpenIndexAsync(settings.Repo, ct);
        ISymbolLookup? symbols = store is null ? null : new SqliteSymbolLookup(store);
        if (symbols is null)
        {
            AnsiConsole.MarkupLine("[yellow]![/] [dim]No code index: events are not mapped to code. Pass --repo <path>.[/]");
        }

        var timelines = new TimelinePipeline(symbols).Build(ticket, events);
        if (timelines.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No timeline:[/] no log event shares an ID with the ticket.");
            return 0;
        }

        foreach (var timeline in timelines)
        {
            RenderTimeline(timeline, names, settings.MinScore);
        }

        return 0;
    }

    private static IEnumerable<string> LogFiles(string logs, string ticketPath)
    {
        if (File.Exists(logs))
        {
            return [Path.GetFullPath(logs)];
        }

        return Directory.EnumerateFiles(logs, "*", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .Where(p => LogExtensions.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase))
            .Where(p => !string.Equals(p, ticketPath, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Opens <c>.emberops/index.db</c>, indexing <paramref name="repo"/> first if the index is missing or was
    /// built for a different repository. Null when there is no repo and no index.
    /// </summary>
    private static async Task<IndexStore?> OpenIndexAsync(string? repo, CancellationToken ct)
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

    private static void RenderTicket(TicketFacts ticket)
    {
        var grid = new Grid().AddColumn(new GridColumn().NoWrap()).AddColumn();
        grid.AddRow(new Text("Symptom", new Style(Color.Grey)), new Text(ticket.Symptom));
        if (ticket.Expected is not null)
        {
            grid.AddRow(new Text("Expected", new Style(Color.Grey)), new Text(ticket.Expected));
        }

        if (ticket.Actual is not null)
        {
            grid.AddRow(new Text("Actual", new Style(Color.Grey)), new Text(ticket.Actual));
        }

        grid.AddRow(new Text("IDs", new Style(Color.Grey)),
            new Text(ticket.Ids.Count == 0 ? "(none)" : string.Join("  ", ticket.Ids.Select(i => $"{i.Key}={i.Value}"))));

        AnsiConsole.Write(new Panel(grid).Header($"Ticket {Markup.Escape(ticket.TicketId)} (E-001)").Border(BoxBorder.Rounded));
    }

    private static void RenderTimeline(Timeline timeline, IReadOnlyDictionary<EvidenceId, string> names, int minScore)
    {
        var shown = timeline.Events.Where(e => e.Score >= minScore).ToList();
        // Two lines per event, like the guide's table: the message, then "-> the code that wrote it".
        // The flexible middle column keeps it readable in an 80-column terminal.
        var table = new Table().Border(TableBorder.Simple)
            .AddColumn(new TableColumn("Time").NoWrap())
            .AddColumn(new TableColumn("Level").NoWrap())
            .AddColumn("Event -> code")
            .AddColumn(new TableColumn("Ref").NoWrap())
            .AddColumn(new TableColumn("Score").RightAligned().NoWrap());

        foreach (var e in shown)
        {
            var level = e.Event.Level switch
            {
                "ERROR" or "FATAL" => new Text(e.Event.Level, new Style(Color.Red)),
                "WARN" => new Text(e.Event.Level, new Style(Color.Yellow)),
                _ => new Text(e.Event.Level),
            };

            // Text, not Markup: log lines are full of [brackets] and {braces}.
            // Name and location on separate lines, so narrow terminals wrap between them, not inside them.
            var code = e.Code is { } c
                ? new Rows(
                    new Text($"-> {c.ShortName}", new Style(Color.Blue, decoration: Decoration.Bold)),
                    new Text($"   {c.Location} [{c.Kind.ToString().ToLowerInvariant()}]", new Style(Color.Blue)))
                : new Rows(new Text("-> ?", new Style(Color.Grey)));

            table.AddRow(
                new Text(CorrelationTable.Time(e.Event.Timestamp)),
                level,
                new Rows(new Text(CorrelationTable.Truncate(CorrelationTable.FirstLine(e.Event.Message), 90)), code),
                new Text(e.Event.Ref + (e.Link == TimelineLink.Time ? " ~" : ""), new Style(Color.Grey)),
                new Text(e.Score.ToString()));
        }

        var files = shown.Select(e => e.Event.EvidenceId).Distinct().Order()
            .Select(id => names.TryGetValue(id, out var n) ? $"{id} {n}" : id.ToString());
        var header = $"{timeline.Key} {string.Join(' ', timeline.Seeds)}  ({string.Join(", ", files)})";

        var hidden = timeline.TotalEvents - shown.Count;
        var footer = new Text(
            $"{shown.Count} shown, {hidden} hidden (score < {minScore} or over the {TimelinePipeline.MaxEventsPerTimeline}-event cap). "
            + $"Joined on {string.Join(", ", timeline.Ids)}. ~ = linked by time only.",
            new Style(Color.Grey));

        AnsiConsole.Write(new Panel(new Rows(table, footer)).Header(Markup.Escape(header)).Border(BoxBorder.Rounded).Expand());
    }
}
