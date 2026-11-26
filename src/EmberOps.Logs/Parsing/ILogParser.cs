using EmberOps.Core.Evidence;
using EmberOps.Core.Logs;

namespace EmberOps.Logs.Parsing;

/// <summary>One log format. <see cref="ParserSelector"/> asks each parser in turn whether it recognizes a file.</summary>
public interface ILogParser
{
    /// <summary>Short display name, e.g. <c>serilog-text</c>.</summary>
    string Name { get; }

    /// <summary>True when the first lines of a file (up to 50) look like this format.</summary>
    bool CanParse(IReadOnlyList<string> firstLines);

    /// <summary>
    /// Reads events one at a time. Implementations stream: they never hold more than the current event in memory,
    /// so a 500 MB log costs no more than a small one until the caller collects the results.
    /// </summary>
    IEnumerable<LogEvent> Parse(EvidenceId id, TextReader reader);
}
