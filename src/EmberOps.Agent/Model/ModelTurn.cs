using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Model;

/// <summary>
/// What the agent loop needs from one model response, independent of how it was produced
/// (live call, replay file or test script).
/// </summary>
/// <param name="ToolCalls">Tools the model wants run. Empty when it answered in plain text.</param>
/// <param name="Text">Plain-text content, if any. Often empty when the model calls a tool.</param>
/// <param name="FinishReason">Why generation stopped. <see cref="ChatFinishReason.Length"/> means the output cap cut it off.</param>
/// <param name="Usage">Token counts as reported by the API, for the cost meter.</param>
public sealed record ModelTurn(
    IReadOnlyList<FunctionCallContent> ToolCalls,
    string? Text,
    ChatFinishReason? FinishReason,
    ModelUsage Usage)
{
    /// <summary>
    /// Read a turn from a <see cref="ChatResponse"/>. Kept here so every caller reads responses the same way.
    /// </summary>
    public static ModelTurn FromResponse(ChatResponse response)
    {
        var contents = response.Messages
            .Where(m => m.Role == ChatRole.Assistant)
            .SelectMany(m => m.Contents)
            .ToList();

        var text = string.Concat(contents.OfType<TextContent>().Select(t => t.Text));

        return new ModelTurn(
            contents.OfType<FunctionCallContent>().ToList(),
            text.Length == 0 ? null : text,
            response.FinishReason,
            ModelUsage.FromUsageDetails(response.Usage));
    }

    /// <summary>
    /// The assistant message to put back into the conversation on the next request.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every tool call ID in this message must be followed by exactly one <see cref="FunctionResultContent"/>
    /// with the same ID, or the API rejects the request.
    /// </para>
    /// <para>
    /// Built from fresh content objects rather than reusing <c>response.Messages</c>, so a live response and its
    /// replayed copy produce the same next request, and the same replay hash.
    /// </para>
    /// </remarks>
    public ChatMessage ToAssistantMessage() =>
        ToolCalls.Count > 0
            ? new ChatMessage(ChatRole.Assistant, [.. ToolCalls.Select(c => new FunctionCallContent(c.CallId, c.Name, c.Arguments))])
            : new ChatMessage(ChatRole.Assistant, Text ?? string.Empty);
}

/// <summary>Token counts for one request.</summary>
/// <param name="InputTokens">Prompt tokens billed at the input rate.</param>
/// <param name="OutputTokens">Generated tokens, including reasoning tokens.</param>
/// <param name="ReasoningTokens">The part of <paramref name="OutputTokens"/> spent on hidden reasoning, if reported.</param>
/// <param name="CachedInputTokens">The part of <paramref name="InputTokens"/> served from the prompt cache, if reported.</param>
public sealed record ModelUsage(
    long InputTokens,
    long OutputTokens,
    long ReasoningTokens,
    long CachedInputTokens)
{
    public static ModelUsage Empty { get; } = new(0, 0, 0, 0);

    /// <summary>
    /// Read usage from a response. Every field is null-checked: an OpenAI-compatible provider
    /// may leave out the detail objects, or the whole usage block.
    /// </summary>
    public static ModelUsage FromUsageDetails(UsageDetails? usage) =>
        usage is null
            ? Empty
            : new ModelUsage(
                usage.InputTokenCount ?? 0,
                usage.OutputTokenCount ?? 0,
                usage.ReasoningTokenCount ?? 0,
                usage.CachedInputTokenCount ?? 0);

    public UsageDetails ToUsageDetails() => new()
    {
        InputTokenCount = InputTokens,
        OutputTokenCount = OutputTokens,
        TotalTokenCount = InputTokens + OutputTokens,
        ReasoningTokenCount = ReasoningTokens,
        CachedInputTokenCount = CachedInputTokens,
    };
}
