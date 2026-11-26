using OpenAI.Chat;

namespace EmberOps.Agent.Model;

/// <summary>
/// What the agent loop needs from one model response, independent of how it was produced
/// (live call, replay file or test script).
/// </summary>
/// <param name="ToolCalls">Tools the model wants run. Empty when it answered in plain text.</param>
/// <param name="Text">Plain-text content, if any. With <c>tool_choice: required</c> this is usually empty.</param>
/// <param name="FinishReason">Why generation stopped. <c>Length</c> means the output cap cut it off.</param>
/// <param name="Usage">Token counts as reported by the API, for the cost meter.</param>
public sealed record ModelTurn(
    IReadOnlyList<ChatToolCall> ToolCalls,
    string? Text,
    ChatFinishReason FinishReason,
    ModelUsage Usage)
{
    /// <summary>
    /// Build a turn from an SDK response. Kept here so every client converts responses the same way.
    /// </summary>
    public static ModelTurn FromCompletion(ChatCompletion completion)
    {
        var text = string.Concat(completion.Content
            .Where(part => part.Kind == ChatMessageContentPartKind.Text)
            .Select(part => part.Text));

        return new ModelTurn(
            completion.ToolCalls,
            text.Length == 0 ? null : text,
            completion.FinishReason,
            ModelUsage.FromSdk(completion.Usage));
    }

    /// <summary>
    /// The assistant message to put back into the conversation on the next request.
    /// </summary>
    /// <remarks>
    /// Every tool call ID in this message must be followed by exactly one <see cref="ToolChatMessage"/>
    /// with the same ID, or the API rejects the request.
    /// </remarks>
    public AssistantChatMessage ToAssistantMessage() =>
        ToolCalls.Count > 0
            ? new AssistantChatMessage(ToolCalls)
            : new AssistantChatMessage(Text ?? string.Empty);
}

/// <summary>Token counts for one request.</summary>
/// <param name="InputTokens">Prompt tokens billed at the input rate.</param>
/// <param name="OutputTokens">Generated tokens, including reasoning tokens.</param>
/// <param name="ReasoningTokens">The part of <paramref name="OutputTokens"/> spent on hidden reasoning, if reported.</param>
/// <param name="CachedInputTokens">The part of <paramref name="InputTokens"/> served from the prompt cache, if reported.</param>
public sealed record ModelUsage(
    int InputTokens,
    int OutputTokens,
    int ReasoningTokens,
    int CachedInputTokens)
{
    public static ModelUsage Empty { get; } = new(0, 0, 0, 0);

    /// <summary>
    /// Read usage from the SDK. Every field is null-checked: an OpenAI-compatible provider
    /// may leave out the detail objects, or the whole usage block.
    /// </summary>
    public static ModelUsage FromSdk(ChatTokenUsage? usage) =>
        usage is null
            ? Empty
            : new ModelUsage(
                usage.InputTokenCount,
                usage.OutputTokenCount,
                usage.OutputTokenDetails?.ReasoningTokenCount ?? 0,
                usage.InputTokenDetails?.CachedTokenCount ?? 0);
}
