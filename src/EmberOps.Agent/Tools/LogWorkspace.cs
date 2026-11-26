using EmberOps.Core.Code;
using EmberOps.Core.Evidence;
using EmberOps.Core.Logs;
using EmberOps.Core.Tickets;
using EmberOps.Logs.Parsing;
using EmberOps.Logs.Timelines;

namespace EmberOps.Agent.Tools;

/// <summary>One parsed log file.</summary>
public sealed record LogFile(EvidenceId Id, string Name, string Path, string Format, int EventCount, DateTimeOffset? First, DateTimeOffset? Last);

/// <summary>
/// The parsed logs of one investigation: every event, the files they came from, and the correlation timelines.
/// The log tools (<c>get_timeline</c>, <c>search_logs</c>, <c>get_log_context</c>) read from here. A log file the
/// developer attaches as an answer is added with <see cref="TryAdd"/>, and the timelines are rebuilt.
/// </summary>
public sealed class LogWorkspace
{
    private readonly TicketFacts? _ticket;
    private readonly ISymbolLookup? _symbols;
    private readonly List<LogFile> _files = [];
    private readonly List<LogEvent> _events = [];
    private readonly ParserSelector _selector = new();

    private LogWorkspace(TicketFacts? ticket, ISymbolLookup? symbols)
    {
        _ticket = ticket;
        _symbols = symbols;
    }

    public IReadOnlyList<LogFile> Files => _files;

    public IReadOnlyList<LogEvent> Events => _events;

    public IReadOnlyList<Timeline> Timelines { get; private set; } = [];

    public IReadOnlyDictionary<EvidenceId, string> Names => _files.ToDictionary(f => f.Id, f => f.Name);

    /// <summary>A workspace with no logs (tests, or a ticket without log files).</summary>
    public static LogWorkspace Empty => new(null, null);

    /// <summary>Parses each file (IDs assigned in order from <paramref name="firstId"/>) and builds the timelines.</summary>
    /// <param name="skipped">Files no parser recognized.</param>
    public static LogWorkspace Load(TicketFacts ticket, IEnumerable<string> paths, EvidenceId firstId, ISymbolLookup? symbols,
        out IReadOnlyList<string> skipped)
    {
        var ws = new LogWorkspace(ticket, symbols);
        var unknown = new List<string>();
        var next = firstId.Value;
        foreach (var path in paths)
        {
            if (ws.Parse(new EvidenceId(next), path) is null)
            {
                unknown.Add(path);
                continue;
            }

            next++;
        }

        ws.Rebuild();
        skipped = unknown;
        return ws;
    }

    /// <summary>Parses a file the developer attached. Null (and nothing added) when it isn't a recognized log format.</summary>
    public LogFile? TryAdd(EvidenceId id, string path)
    {
        var file = Parse(id, path);
        if (file is not null)
        {
            Rebuild();
        }

        return file;
    }

    public LogFile? File(EvidenceId id) => _files.FirstOrDefault(f => f.Id == id);

    private LogFile? Parse(EvidenceId id, string path)
    {
        var parser = _selector.SelectFor(path);
        if (parser is null)
        {
            return null;
        }

        var before = _events.Count;
        using (var reader = new StreamReader(path))
        {
            _events.AddRange(parser.Parse(id, reader));
        }

        var times = _events.Skip(before).Where(e => e.Timestamp is not null).Select(e => e.Timestamp!.Value).ToList();
        var file = new LogFile(id, System.IO.Path.GetFileName(path), System.IO.Path.GetFullPath(path), parser.Name, _events.Count - before,
            times.Count > 0 ? times.Min() : null, times.Count > 0 ? times.Max() : null);
        _files.Add(file);
        return file;
    }

    private void Rebuild() =>
        Timelines = _ticket is null ? [] : new TimelinePipeline(_symbols).Build(_ticket, _events);
}
