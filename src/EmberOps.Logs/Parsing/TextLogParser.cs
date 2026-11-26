using System.Text.Json;
using System.Text.RegularExpressions;
using EmberOps.Core.Evidence;
using EmberOps.Core.Logs;
using EmberOps.Logs.Correlation;

namespace EmberOps.Logs.Parsing;

/// <summary>
/// Plain-text logs that start each event with a timestamp: Serilog's default text format, NLog and log4net layouts.
/// </summary>
/// <remarks>
/// A line without a leading timestamp is a <b>continuation</b> of the previous event. That is how
/// <c>{NewLine}{Exception}</c> output (an exception and its stack trace) and multi-line messages stay
/// attached to the event that wrote them.
/// </remarks>
public sealed class TextLogParser : ILogParser
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    // 2026-11-20 10:32:14.101 +00:00 | 2026-11-20T10:32:14.1011Z | 2026-11-20 10:32:14,101
    private static readonly Regex Timestamp = new(
        @"^(?<ts>\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:[.,]\d{1,7})?(?:\s?(?:Z|[+-]\d{2}:?\d{2}))?)(?<rest>.*)$",
        RegexOptions.CultureInvariant, Timeout);

    // What follows the timestamp, tried in order.
    private static readonly Regex[] Layouts =
    [
        // Serilog: " [INF] message"
        new(@"^\s+\[(?<level>[A-Za-z]{3,11})\]\s?(?<msg>.*)$", RegexOptions.CultureInvariant, Timeout),
        // NLog default: "|INFO|Payments.RefundProcessor|message"
        new(@"^\|(?<level>[A-Za-z]+)\|(?<logger>[^|]*)\|(?<msg>.*)$", RegexOptions.CultureInvariant, Timeout),
        // log4net: " [12] INFO  Payments.RefundProcessor - message" (thread optional)
        new(@"^\s+(?:\[[^\]]*\]\s+)?(?<level>TRACE|DEBUG|INFO|WARN|WARNING|ERROR|FATAL|CRITICAL|VERBOSE)\s+(?:(?<logger>[\w.`+]+)\s+-\s+)?(?<msg>.*)$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, Timeout),
    ];

    public string Name => "text";

    public bool CanParse(IReadOnlyList<string> firstLines)
    {
        var first = firstLines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
        return first is not null && Timestamp.IsMatch(first);
    }

    public IEnumerable<LogEvent> Parse(EvidenceId id, TextReader reader)
    {
        Pending? pending = null;
        var lineNo = 0;
        while (reader.ReadLine() is { } line)
        {
            lineNo++;
            var m = Timestamp.Match(line);
            if (m.Success)
            {
                if (pending is not null)
                {
                    yield return pending.ToEvent(id);
                }

                pending = Start(lineNo, m);
            }
            else if (pending is not null && !string.IsNullOrWhiteSpace(line))
            {
                pending.Continuation.Add(line);
            }

            // Lines before the first timestamp (a banner, a truncated event) belong to nothing and are skipped.
        }

        if (pending is not null)
        {
            yield return pending.ToEvent(id);
        }
    }

    private static Pending Start(int lineNo, Match m)
    {
        var rest = m.Groups["rest"].Value;
        string? level = null;
        string? logger = null;
        var message = rest.Trim();

        foreach (var layout in Layouts)
        {
            var l = layout.Match(rest);
            if (l.Success)
            {
                level = l.Groups["level"].Value;
                logger = l.Groups["logger"].Success && l.Groups["logger"].Length > 0 ? l.Groups["logger"].Value.Trim() : null;
                message = l.Groups["msg"].Value.Trim();
                break;
            }
        }

        var (text, props) = SplitProperties(message);
        return new Pending(lineNo, EventProperties.Timestamp(m.Groups["ts"].Value), LogLevels.Normalize(level),
            logger ?? EventProperties.Logger(props), text, props);
    }

    /// <summary>
    /// Serilog's <c>{Properties:j}</c> appends the properties that weren't rendered into the message as a JSON
    /// object: <c>Refund skipped {"SourceContext": "Payments.RefundProcessor", "RequestId": "0HN..."}</c>.
    /// Splits that object off the message, if there is one.
    /// </summary>
    internal static (string Message, Dictionary<string, string> Props) SplitProperties(string message)
    {
        var empty = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!message.EndsWith('}'))
        {
            return (message, empty);
        }

        // Try each '{' from the right: the properties object is the shortest valid JSON suffix that starts with '{'.
        for (var at = message.LastIndexOf('{'); at >= 0; at = at == 0 ? -1 : message.LastIndexOf('{', at - 1))
        {
            if (at > 0 && message[at - 1] != ' ')
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(message[at..]);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return (message[..at].TrimEnd(), EventProperties.FromJson(doc.RootElement));
                }
            }
            catch (JsonException)
            {
                // Not the start of the object; keep looking further left.
            }
        }

        return (message, empty);
    }

    private sealed class Pending(int lineNo, DateTimeOffset? timestamp, string level, string? logger, string message, Dictionary<string, string> props)
    {
        public List<string> Continuation { get; } = [];

        public LogEvent ToEvent(EvidenceId id)
        {
            var exception = Continuation.Count > 0 ? StackTraceParser.Parse(Continuation) : null;

            // Continuation lines that aren't an exception are a multi-line message: keep them.
            var text = exception is null && Continuation.Count > 0
                ? message + "\n" + string.Join('\n', Continuation)
                : message;

            var ids = EventProperties.Ids(text, props);
            return new LogEvent(id, lineNo, timestamp, level, logger, text,
                Templatizer.Templatize(message, ids.Values), ids, exception);
        }
    }
}
