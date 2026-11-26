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
/// The log tools (<c>get_timeline</c>, <c>search_logs</c>, <c>get_log_context</c>) read from here.
/// </summary>
public sealed class LogWorkspace
{
    private LogWorkspace(IReadOnlyList<LogFile> files, IReadOnlyList<LogEvent> events, IReadOnlyList<Timeline> timelines)
    {
        Files = files;
        Events = events;
        Timelines = timelines;
    }

    public IReadOnlyList<LogFile> Files { get; }

    public IReadOnlyList<LogEvent> Events { get; }

    public IReadOnlyList<Timeline> Timelines { get; }

    public IReadOnlyDictionary<EvidenceId, string> Names => Files.ToDictionary(f => f.Id, f => f.Name);

    public static LogWorkspace Empty { get; } = new([], [], []);

    /// <summary>Parses each file (IDs assigned in order from <paramref name="firstId"/>) and builds the timelines.</summary>
    /// <param name="skipped">Files no parser recognized.</param>
    public static LogWorkspace Load(TicketFacts ticket, IEnumerable<string> paths, EvidenceId firstId, ISymbolLookup? symbols,
        out IReadOnlyList<string> skipped)
    {
        var selector = new ParserSelector();
        var files = new List<LogFile>();
        var events = new List<LogEvent>();
        var unknown = new List<string>();
        var next = firstId.Value;

        foreach (var path in paths)
        {
            var parser = selector.SelectFor(path);
            if (parser is null)
            {
                unknown.Add(path);
                continue;
            }

            var id = new EvidenceId(next++);
            var before = events.Count;
            using (var reader = new StreamReader(path))
            {
                events.AddRange(parser.Parse(id, reader));
            }

            var mine = events.Skip(before).Where(e => e.Timestamp is not null).Select(e => e.Timestamp!.Value).ToList();
            files.Add(new LogFile(id, System.IO.Path.GetFileName(path), System.IO.Path.GetFullPath(path), parser.Name, events.Count - before,
                mine.Count > 0 ? mine.Min() : null, mine.Count > 0 ? mine.Max() : null));
        }

        skipped = unknown;
        return new LogWorkspace(files, events, new TimelinePipeline(symbols).Build(ticket, events));
    }

    public LogFile? File(EvidenceId id) => Files.FirstOrDefault(f => f.Id == id);
}
