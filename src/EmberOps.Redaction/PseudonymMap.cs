using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EmberOps.Redaction;

/// <summary>
/// Consistent pseudonyms for one investigation: the same email always becomes <c>[EMAIL:1]</c>, a second one
/// <c>[EMAIL:2]</c>. The model can still see that two lines mention the same person without seeing who.
/// </summary>
/// <remarks>
/// The map never leaves the machine. It's saved to <c>.emberops/cases/&lt;id&gt;/pseudonyms.json</c> so a paused
/// or resumed investigation keeps the same numbering, and so the report can be turned back into real values.
/// </remarks>
public sealed partial class PseudonymMap
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Dictionary<string, int>> _byKind = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _reverse = new(StringComparer.Ordinal);

    /// <summary>The pseudonym for <paramref name="value"/>, e.g. <c>[EMAIL:2]</c>. Creates one on first sight.</summary>
    /// <param name="kind">Upper-case label: <c>EMAIL</c>, <c>PHONE</c>, <c>CUST</c>.</param>
    public string Get(string kind, string value)
    {
        lock (_gate)
        {
            if (!_byKind.TryGetValue(kind, out var values))
            {
                _byKind[kind] = values = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            }

            if (!values.TryGetValue(value, out var n))
            {
                values[value] = n = values.Count + 1;
            }

            // Matching ignores case (JANE@ and jane@ are one person); reversing gives the first spelling seen.
            var pseudonym = $"[{kind}:{n}]";
            _reverse.TryAdd(pseudonym, value);
            return pseudonym;
        }
    }

    /// <summary>The original value for a pseudonym, or null if this map didn't issue it.</summary>
    public string? Reverse(string pseudonym)
    {
        lock (_gate)
        {
            return _reverse.GetValueOrDefault(pseudonym);
        }
    }

    /// <summary>Replaces every pseudonym this map issued with its original value. Unknown tokens are left alone.</summary>
    public string Restore(string text) =>
        PseudonymToken().Replace(text, m => Reverse(m.Value) ?? m.Value);

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _reverse.Count;
            }
        }
    }

    public void Save(string path)
    {
        Dictionary<string, Dictionary<string, int>> snapshot;
        lock (_gate)
        {
            snapshot = _byKind.ToDictionary(k => k.Key, k => new Dictionary<string, int>(k.Value));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, Json));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Loads a saved map, or returns an empty one when the file doesn't exist.</summary>
    public static PseudonymMap Load(string path)
    {
        var map = new PseudonymMap();
        if (!File.Exists(path))
        {
            return map;
        }

        var saved = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int>>>(File.ReadAllText(path), Json) ?? [];
        foreach (var (kind, values) in saved)
        {
            var dict = new Dictionary<string, int>(values, StringComparer.OrdinalIgnoreCase);
            map._byKind[kind] = dict;
            foreach (var (value, n) in dict)
            {
                map._reverse[$"[{kind}:{n}]"] = value;
            }
        }

        return map;
    }

    [GeneratedRegex(@"\[[A-Z]+:\d+\]")]
    private static partial Regex PseudonymToken();
}
