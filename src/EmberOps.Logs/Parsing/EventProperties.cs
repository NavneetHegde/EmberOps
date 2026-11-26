using System.Globalization;
using System.Text.Json;
using EmberOps.Logs.Correlation;

namespace EmberOps.Logs.Parsing;

/// <summary>
/// Sorts structured properties (Serilog <c>{Properties:j}</c>, CLEF fields, CSV columns) into the logger name and IDs.
/// </summary>
internal static class EventProperties
{
    private static readonly string[] LoggerNames = ["SourceContext", "Logger", "LoggerName", "Category", "logger"];

    /// <summary>The logger name, if one of the well-known logger properties is present.</summary>
    public static string? Logger(IReadOnlyDictionary<string, string> props)
    {
        foreach (var name in LoggerNames)
        {
            if (props.TryGetValue(name, out var value) && value.Length > 0)
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// IDs from the message text, then from properties whose names look like IDs. A message ID wins
    /// over a property of the same kind, since it's what a human reading the line would see.
    /// </summary>
    public static Dictionary<string, string> Ids(string message, IReadOnlyDictionary<string, string> props)
    {
        var ids = IdExtractor.Extract(message);
        foreach (var (name, value) in props)
        {
            if (value.Length > 0 && IdExtractor.KindForProperty(name) is { } kind)
            {
                ids.TryAdd(kind, value);
            }
        }

        return ids;
    }

    /// <summary>Flattens a JSON object's top-level members to strings. Nested objects and arrays keep their raw JSON.</summary>
    public static Dictionary<string, string> FromJson(JsonElement obj, Func<string, bool>? include = null)
    {
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in obj.EnumerateObject())
        {
            if (include is null || include(p.Name))
            {
                props[p.Name] = AsString(p.Value);
            }
        }

        return props;
    }

    public static string AsString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        _ => value.GetRawText(),
    };

    /// <summary>Parses common timestamp spellings; times without an offset are taken as UTC.</summary>
    public static DateTimeOffset? Timestamp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // log4net writes "10:32:14,101".
        text = text.Trim().Replace(',', '.');
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts)
            ? ts
            : null;
    }
}
