using System.Text.Json;
using EmberOps.Indexing.Loading;
using EmberOps.Indexing.Store;
using EmberOps.Redaction;

namespace EmberOps.Indexing.Config;

/// <summary>
/// Flattens <c>appsettings*.json</c> and <c>launchSettings.json</c> into <c>Section:Key = value</c> rows,
/// named the way <c>IConfiguration</c> names them: nested objects joined with <c>:</c>, array items by index.
/// </summary>
public static class ConfigFlattener
{
    // Values are redacted when the key names a secret (the shared Redaction pattern) or when the value itself
    // is one (a connection string with a password, a token, a card number...), whatever the key is called.
    private static readonly Redactor ValueRedactor = new(new PseudonymMap(),
        [new ConnectionStringRule(), new TokenRule(), new CardNumberRule()]);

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

    public static bool IsSensitive(string key) => SecretKeys.IsSecret(key);

    /// <summary>True when the key names a secret, or the value contains one.</summary>
    public static bool IsSensitive(string key, string? value) =>
        IsSensitive(key) || (value is not null && ValueRedactor.Redact(value).Total > 0);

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
            var redacted = IsSensitive(key, value);
            rows.Add(new ConfigRow(file, key, redacted ? null : value, redacted));
        }
    }

    private static string Join(string? prefix, string name) => prefix is null ? name : $"{prefix}:{name}";
}
