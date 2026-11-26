using System.Text.Json;
using System.Text.RegularExpressions;
using EmberOps.Core.Evidence;
using EmberOps.Core.Logs;
using EmberOps.Logs.Correlation;

namespace EmberOps.Logs.Parsing;

/// <summary>
/// One JSON object per line: Serilog compact (CLEF) first, with fallbacks for the common structured layouts
/// (<c>timestamp</c>/<c>level</c>/<c>message</c>, Serilog <c>JsonFormatter</c>'s <c>Properties</c> object).
/// </summary>
/// <remarks>
/// CLEF carries the message template in <c>@mt</c>. That is kept as the event's template instead of
/// templatizing the rendered text: it's exactly the literal in the code, so mapping it is a direct hit.
/// </remarks>
public sealed class JsonLinesParser : ILogParser
{
    private static readonly Regex Hole = new(@"\{(?<prefix>[@$])?(?<name>[A-Za-z_][\w]*)(?<format>[,:][^}]*)?\}",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "@t", "@mt", "@m", "@l", "@x", "@i", "@r", "@tr", "@sp",
        "Timestamp", "time", "@timestamp", "Level", "severity", "Message", "msg", "RenderedMessage",
        "MessageTemplate", "Exception", "Properties",
    };

    public string Name => "json-lines";

    public bool CanParse(IReadOnlyList<string> firstLines)
    {
        var lines = firstLines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (lines.Count == 0 || !lines[0].TrimStart().StartsWith('{'))
        {
            return false;
        }

        var objects = lines.Count(l => TryParse(l, out var doc) && Dispose(doc));
        return objects * 2 >= lines.Count;
    }

    public IEnumerable<LogEvent> Parse(EvidenceId id, TextReader reader)
    {
        var lineNo = 0;
        while (reader.ReadLine() is { } line)
        {
            lineNo++;
            if (!TryParse(line, out var doc))
            {
                continue;
            }

            using (doc)
            {
                yield return ToEvent(id, lineNo, doc.RootElement);
            }
        }
    }

    private static LogEvent ToEvent(EvidenceId id, int lineNo, JsonElement root)
    {
        var props = EventProperties.FromJson(root, name => !Reserved.Contains(name));
        if (root.TryGetProperty("Properties", out var nested) && nested.ValueKind == JsonValueKind.Object)
        {
            foreach (var (k, v) in EventProperties.FromJson(nested))
            {
                props.TryAdd(k, v);
            }
        }

        var template = First(root, "@mt", "MessageTemplate");
        var message = First(root, "@m", "RenderedMessage", "message", "Message", "msg")
            ?? (template is null ? string.Empty : Render(template, props));

        // CLEF omits @l for Information, the most common level.
        var level = LogLevels.Normalize(First(root, "@l", "level", "Level", "severity") ?? "Information");
        var exceptionText = First(root, "@x", "Exception", "exception");
        var exception = string.IsNullOrWhiteSpace(exceptionText) ? null : StackTraceParser.Parse(exceptionText);
        var ids = EventProperties.Ids(message, props);

        return new LogEvent(
            id,
            lineNo,
            EventProperties.Timestamp(First(root, "@t", "Timestamp", "timestamp", "time", "@timestamp")),
            level,
            EventProperties.Logger(props),
            message,
            template ?? Templatizer.Templatize(message, ids.Values),
            ids,
            exception);
    }

    /// <summary>Renders a message template the way Serilog would for text: <c>{OrderId}</c> → the property's value.</summary>
    private static string Render(string template, IReadOnlyDictionary<string, string> props) =>
        Hole.Replace(template, m => props.TryGetValue(m.Groups["name"].Value, out var v) ? v : m.Value);

    private static string? First(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null)
            {
                return EventProperties.AsString(v);
            }
        }

        return null;
    }

    private static bool TryParse(string line, out JsonDocument doc)
    {
        doc = null!;
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith('{'))
        {
            return false;
        }

        try
        {
            doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return true;
            }

            doc.Dispose();
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool Dispose(JsonDocument doc)
    {
        doc.Dispose();
        return true;
    }
}
