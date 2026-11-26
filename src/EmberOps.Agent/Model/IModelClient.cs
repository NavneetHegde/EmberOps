using OpenAI.Chat;

namespace EmberOps.Agent.Model;

/// <summary>
/// The one seam between EmberOps and a language model. The agent loop only ever talks to this interface.
/// </summary>
/// <remarks>
/// Implementations:
/// <list type="bullet">
///   <item><see cref="EmberClient"/> calls Muse Ember over the network.</item>
///   <item>Tests use a scripted fake that returns pre-written turns (Day 4).</item>
///   <item>Decorators wrap another client: record/replay (Task 6), the outbound gate (Day 4).</item>
/// </list>
/// The message and option types come from the OpenAI SDK. Meta's API is OpenAI-compatible, so these
/// types describe the wire format exactly and there is no point inventing our own copies.
/// </remarks>
public interface IModelClient
{
    Task<ModelTurn> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatCompletionOptions options,
        CancellationToken ct);
}
