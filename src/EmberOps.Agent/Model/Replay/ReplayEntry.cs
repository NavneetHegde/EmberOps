using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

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
/// A <see cref="ChatResponse"/> in a plain, readable JSON shape. Library types are converted at the edges
/// so the files stay easy to read and don't depend on any library's internal format.
/// </summary>
/// <param name="FinishReason">The wire value, e.g. <c>tool_calls</c> or <c>stop</c>.</param>
internal sealed record ReplayResponse(
    IReadOnlyList<ReplayToolCall> ToolCalls,
    string? Text,
    string? FinishReason,
    ModelUsage Usage)
{
    public static ReplayResponse FromResponse(ChatResponse response)
    {
        var turn = ModelTurn.FromResponse(response);
        return new ReplayResponse(
            turn.ToolCalls
                .Select(c => new ReplayToolCall(c.CallId, c.Name, c.ArgumentsJson()))
                .ToList(),
            turn.Text,
            turn.FinishReason?.Value,
            turn.Usage);
    }

    public ChatResponse ToResponse()
    {
        List<AIContent> contents = [];
        if (Text is not null)
        {
            contents.Add(new TextContent(Text));
        }

        // Parsed the same way the OpenAI adapter parses live arguments (values become JsonElement),
        // so a replayed call puts exactly the same arguments into the next request.
        contents.AddRange(ToolCalls.Select(c =>
            FunctionCallContent.CreateFromParsedArguments(c.Arguments, c.Id, c.Name, ParseArguments)));

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            FinishReason = FinishReason is null ? null : new ChatFinishReason(FinishReason),
            Usage = Usage.ToUsageDetails(),
        };
    }

    private static IDictionary<string, object?>? ParseArguments(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(json, AIJsonUtilities.DefaultOptions);
}

/// <summary>One recorded tool call. Arguments are kept as a JSON string.</summary>
internal sealed record ReplayToolCall(string Id, string Name, string Arguments);
