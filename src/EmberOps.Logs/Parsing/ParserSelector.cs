using System.Text;
using EmberOps.Core.Evidence;
using EmberOps.Core.Logs;

namespace EmberOps.Logs.Parsing;

/// <summary>
/// Picks a parser by sniffing a file's first lines, instead of asking the user which format it is.
/// Parsers are tried in order: JSON lines, CSV, then text. Text comes last because its test (a leading
/// timestamp) is the loosest.
/// </summary>
public sealed class ParserSelector
{
    public const int SniffLines = 50;

    private readonly IReadOnlyList<ILogParser> _parsers;

    public ParserSelector(IReadOnlyList<ILogParser>? parsers = null) =>
        _parsers = parsers ?? [new JsonLinesParser(), new CsvRequestParser(), new TextLogParser()];

    /// <summary>The first parser that recognizes <paramref name="firstLines"/>, or null.</summary>
    public ILogParser? Select(IReadOnlyList<string> firstLines) =>
        _parsers.FirstOrDefault(p => p.CanParse(firstLines));

    /// <summary>The parser for the file at <paramref name="path"/>, chosen from its first <see cref="SniffLines"/> lines.</summary>
    public ILogParser? SelectFor(string path)
    {
        using var reader = Open(path);
        var lines = new List<string>(SniffLines);
        while (lines.Count < SniffLines && reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        return Select(lines);
    }

    /// <summary>
    /// Streams the events in a file. The file is opened twice: once to sniff, once to parse from the top,
    /// which is cheaper than buffering the sniffed lines and splicing them back in.
    /// </summary>
    /// <exception cref="NotSupportedException">No parser recognizes the file.</exception>
    public IEnumerable<LogEvent> Read(EvidenceId id, string path)
    {
        var parser = SelectFor(path) ?? throw new NotSupportedException($"Unrecognized log format: {path}");
        return ReadWith(parser, id, path);
    }

    private static IEnumerable<LogEvent> ReadWith(ILogParser parser, EvidenceId id, string path)
    {
        using var reader = Open(path);
        foreach (var e in parser.Parse(id, reader))
        {
            yield return e;
        }
    }

    private static StreamReader Open(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
}
