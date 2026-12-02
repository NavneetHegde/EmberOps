using System.Globalization;
using System.Text.Json;
using EmberOps.Agent.Case;

namespace EmberOps.Agent.Model;

/// <summary>One outbound request as its audit file records it.</summary>
/// <param name="Mode">auto, review or offline.</param>
/// <param name="Sent">False for an offline (dry-run) request or one a reviewer declined.</param>
/// <param name="Redactions">Replacements the gate itself made in the request, by rule.</param>
/// <param name="RedactedValues">Placeholders in the payload (<c>[EMAIL:1]</c>), including values pseudonymized
/// before the gate. Null in audit files written before it was recorded.</param>
public sealed record AuditEntry(
    int Sequence,
    string? CaseId,
    DateTimeOffset At,
    string Mode,
    bool Sent,
    int EstimatedInputTokens,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    IReadOnlyDictionary<string, int> Redactions,
    string Path,
    int? RedactedValues = null)
{
    /// <summary>How many values the model saw only as placeholders.</summary>
    public int RedactedItems => RedactedValues ?? Redactions.Values.Sum();
}

/// <summary>
/// Reads the audit files <see cref="OutboundGate"/> writes to <c>.emberops/outbound/</c> and picks out one case's
/// requests: every request that left the machine, what it cost, and how much was redacted from it.
/// </summary>
public static class AuditLog
{
    /// <summary>Slack after the case file's last save, for the final request's audit write.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The case's requests, oldest first. Records carry the case ID; older ones (written before the ID was recorded)
    /// are matched by time instead: between the case's creation and its last save.
    /// </summary>
    public static IReadOnlyList<AuditEntry> ForCase(string auditDirectory, CaseFile cf, DateTimeOffset? lastSaved = null)
    {
        if (!Directory.Exists(auditDirectory))
        {
            return [];
        }

        var from = cf.CreatedAt - Slack;
        var until = (lastSaved ?? DateTimeOffset.MaxValue - Slack) + Slack;

        // File names start with the UTC time (yyyyMMdd-HHmmss), so most files are skipped without being opened.
        var earliest = from.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var tagged = new List<AuditEntry>();
        var untagged = new List<AuditEntry>();
        foreach (var path in Directory.EnumerateFiles(auditDirectory, "*.json"))
        {
            if (string.CompareOrdinal(Path.GetFileName(path), earliest) < 0 || Read(path) is not { } e)
            {
                continue;
            }

            if (e.CaseId == cf.Id)
            {
                tagged.Add(e);
            }
            else if (e.CaseId is null && e.At >= from && e.At <= until)
            {
                untagged.Add(e);
            }
        }

        return tagged.Count > 0 ? [.. tagged.OrderBy(e => e.At).ThenBy(e => e.Sequence)] : ByTime(untagged);
    }

    /// <summary>
    /// Untagged records near the case's lifetime may belong to the runs just before or after it. A gate numbers its
    /// requests 1, 2, 3..., so the case's own run is the first one starting at 1, up to where the numbering breaks.
    /// </summary>
    private static List<AuditEntry> ByTime(List<AuditEntry> candidates)
    {
        var run = new List<AuditEntry>();
        foreach (var e in candidates.OrderBy(e => e.At))
        {
            if (run.Count == 0 ? e.Sequence == 1 : e.Sequence == run[^1].Sequence + 1)
            {
                run.Add(e);
            }
            else if (run.Count > 0)
            {
                break;
            }
        }

        return run;
    }

    /// <summary>One audit file, or null when it isn't one (unreadable, or another kind of JSON).</summary>
    public static AuditEntry? Read(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            if (!r.TryGetProperty("sequence", out var seq) || !r.TryGetProperty("at", out var at))
            {
                return null;
            }

            var usage = r.TryGetProperty("usage", out var u) ? u : default;
            var redactions = new Dictionary<string, int>(StringComparer.Ordinal);
            if (r.TryGetProperty("redactions", out var red) && red.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in red.EnumerateObject())
                {
                    redactions[p.Name] = p.Value.GetInt32();
                }
            }

            return new AuditEntry(
                seq.GetInt32(),
                r.TryGetProperty("caseId", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null,
                DateTimeOffset.Parse(at.GetString()!, CultureInfo.InvariantCulture),
                r.TryGetProperty("mode", out var m) ? m.GetString() ?? "" : "",
                r.TryGetProperty("sent", out var s) && s.GetBoolean(),
                r.TryGetProperty("estimatedInputTokens", out var est) ? est.GetInt32() : 0,
                Long(usage, "inputTokens"),
                Long(usage, "outputTokens"),
                r.TryGetProperty("costUsd", out var cost) ? cost.GetDecimal() : 0,
                redactions,
                Path.GetFullPath(path),
                r.TryGetProperty("redactedValues", out var rv) && rv.ValueKind == JsonValueKind.Number ? rv.GetInt32() : null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static long Long(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
}
