using System.Text.Json.Nodes;
using OpenAI.Chat;

namespace EmberOps.Agent.Model.Replay;

/// <summary>
/// One recording file: <c>.emberops/replay/&lt;cassette&gt;/&lt;hash&gt;.json</c>.
/// </summary>
/// <param name="Hash">SHA-256 of <paramref name="Request"/>, also the file name.</param>
/// <param name="RecordedAt">When the live call was made.</param>
/// <param name="Request">
/// The full request. Not needed to replay (the hash is enough), but when a replay misses you can diff
/// this against the miss file to see exactly what changed in the prompt.
/// </param>
/// <param name="Response">What the model answered.</param>
internal sealed record ReplayEntry(
    string Hash,
    DateTimeOffset RecordedAt,
    JsonObject Request,
    ReplayResponse Response);

/// <summary>
/// A <see cref="ModelTurn"/> in a plain, readable JSON shape. SDK types are converted at the edges
/// so the files stay easy to read and don't depend on the SDK's internal format.
/// </summary>
internal sealed record ReplayResponse(
    IReadOnlyList<ReplayToolCall> ToolCalls,
    string? Text,
    string FinishReason,
    ModelUsage Usage)
{
    public static ReplayResponse FromTurn(ModelTurn turn) => new(
        turn.ToolCalls.Select(c => new ReplayToolCall(c.Id, c.FunctionName, c.FunctionArguments.ToString())).ToList(),
        turn.Text,
        turn.FinishReason.ToString(),
        turn.Usage);

    public ModelTurn ToTurn() => new(
        ToolCalls.Select(c => ChatToolCall.CreateFunctionToolCall(c.Id, c.Name, BinaryData.FromString(c.Arguments))).ToList(),
        Text,
        Enum.Parse<ChatFinishReason>(FinishReason),
        Usage);
}

/// <summary>One recorded tool call. Arguments are kept as the raw JSON string the model produced.</summary>
internal sealed record ReplayToolCall(string Id, string Name, string Arguments);
