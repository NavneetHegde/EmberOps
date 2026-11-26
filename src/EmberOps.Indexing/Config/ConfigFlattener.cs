using System.Text.Json;
using System.Text.RegularExpressions;
using EmberOps.Indexing.Loading;
using EmberOps.Indexing.Store;

namespace EmberOps.Indexing.Config;

/// <summary>
/// Flattens <c>appsettings*.json</c> and <c>launchSettings.json</c> into <c>Section:Key = value</c> rows,
/// named the way <c>IConfiguration</c> names them: nested objects joined with <c>:</c>, array items by index.
/// </summary>
public static partial class ConfigFlattener
{
    // TODO Day 4: replace this key-name rule with the EmberOps.Redaction rules (which also look at values).
    [GeneratedRegex("password|secret|token|key|connectionstring", RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveKey();

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip, // appsettings files may have comments
        AllowTrailingCommas = true,
    };

    /// <summary>Config files under <paramref name="root"/>, outside build output.</summary>
    public static IEnumerable<string> FindConfigFiles(string root) =>
        RepoFiles.Enumerate(root, "*.json").Where(path =>
        {
            var name = Path.GetFileName(path);
            return name.Equals("launchSettings.json", StringComparison.OrdinalIgnoreCase)
                || (name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
        });

    /// <summary>Flattens one file. A key matching the sensitive-name rule is stored with a null value.</summary>
    /// <exception cref="JsonException">The file isn't valid JSON.</exception>
    public static List<ConfigRow> Flatten(string relativeFile, string json)
    {
        using var doc = JsonDocument.Parse(json, JsonOptions);
        var rows = new List<ConfigRow>();
        Visit(doc.RootElement, prefix: null, relativeFile, rows);
        return rows;
    }

    public static bool IsSensitive(string key) => SensitiveKey().IsMatch(key);

    private static void Visit(JsonElement element, string? prefix, string file, List<ConfigRow> rows)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var any = false;
                foreach (var property in element.EnumerateObject())
                {
                    any = true;
                    Visit(property.Value, Join(prefix, property.Name), file, rows);
                }

                if (!any && prefix is not null)
                {
                    Add(prefix, null);
                }

                break;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Visit(item, Join(prefix, index++.ToString()), file, rows);
                }

                if (index == 0 && prefix is not null)
                {
                    Add(prefix, null);
                }

                break;

            case JsonValueKind.Null:
                Add(prefix ?? string.Empty, null);
                break;

            default:
                // JsonElement.ToString() gives the same text IConfiguration stores: "True", "3", "00:05:00".
                Add(prefix ?? string.Empty, element.ToString());
                break;
        }

        void Add(string key, string? value)
        {
            var redacted = IsSensitive(key);
            rows.Add(new ConfigRow(file, key, redacted ? null : value, redacted));
        }
    }

    private static string Join(string? prefix, string name) => prefix is null ? name : $"{prefix}:{name}";
}
