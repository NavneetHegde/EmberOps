using System.Text.Json;
using System.Text.Json.Serialization;

namespace EmberOps.Reports;

/// <summary>
/// The final report: the JSON arguments of <c>finish_investigation</c>. Its schema decides what the model is
/// able to say, so every claim has a slot and every slot that cites something has a <c>ref</c>.
/// </summary>
public sealed record InvestigationReport(
    string? TicketId,
    string Summary,
    string Status,
    RootCause RootCause,
    IReadOnlyList<EvidenceRef> Evidence,
    IReadOnlyList<FileChange> FilesToChange,
    string? ProposedPatch,
    IReadOnlyList<string> TestsToAdd,
    IReadOnlyList<string> StillUnknown,
    IReadOnlyList<RejectedHypothesis> RejectedHypotheses)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Reads the tool arguments. Missing lists become empty; a missing root cause becomes "Unknown".</summary>
    public static InvestigationReport FromJson(JsonElement json)
    {
        var raw = json.Deserialize<Raw>(Json) ?? throw new JsonException("The report is empty.");
        return new InvestigationReport(
            raw.TicketId,
            raw.Summary ?? string.Empty,
            raw.Status ?? "blocked",
            raw.RootCause ?? new RootCause("Unknown.", 0),
            raw.Evidence ?? [],
            raw.FilesToChange ?? [],
            string.IsNullOrWhiteSpace(raw.ProposedPatch) ? null : raw.ProposedPatch,
            raw.TestsToAdd ?? [],
            raw.StillUnknown ?? [],
            raw.RejectedHypotheses ?? []);
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    private sealed record Raw(
        string? TicketId,
        string? Summary,
        string? Status,
        RootCause? RootCause,
        List<EvidenceRef>? Evidence,
        List<FileChange>? FilesToChange,
        string? ProposedPatch,
        List<string>? TestsToAdd,
        List<string>? StillUnknown,
        List<RejectedHypothesis>? RejectedHypotheses);
}

public sealed record RootCause(string Statement, double Confidence);

/// <param name="Ref">A log line (<c>E-002:L118</c>), a code range (<c>src/x.cs:88-104</c>) or an evidence item (<c>E-009</c>).</param>
/// <param name="Kind">log, code, developer or command.</param>
public sealed record EvidenceRef(string Ref, string Kind, string Finding);

public sealed record FileChange(string Path, string? Symbol, string Change);

public sealed record RejectedHypothesis(string Statement, string Why);
