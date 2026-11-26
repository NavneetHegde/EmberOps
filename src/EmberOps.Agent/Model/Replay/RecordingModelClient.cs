using OpenAI.Chat;

namespace EmberOps.Agent.Model.Replay;

/// <summary>
/// Decorator: passes every request to the real client, then saves request and response to the cassette.
/// </summary>
/// <remarks>
/// A decorator implements the same interface as the thing it wraps, so the agent loop can't tell it's there.
/// The outbound gate on Day 4 uses the same pattern. Order matters when stacking them, because the
/// outermost decorator sees the messages first:
/// <list type="bullet">
///   <item><c>Gate(Recording(Ember))</c>: the gate redacts, then this class records. <b>Use this.</b></item>
///   <item><c>Recording(Gate(Ember))</c>: this class records the messages <i>before</i> redaction, writing secrets to disk.</item>
/// </list>
/// Replay stacks the same way, <c>Gate(Replay)</c>, so the hash is computed on the same redacted messages.
/// </remarks>
public sealed class RecordingModelClient(IModelClient inner, ReplayStore store) : IModelClient
{
    public async Task<ModelTurn> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatCompletionOptions options,
        CancellationToken ct)
    {
        // Serialize before the call: the request is what the hash describes, whatever happens next.
        var request = ReplayRequest.ToJson(messages, options);
        var hash = ReplayRequest.Hash(request);

        var turn = await inner.CompleteAsync(messages, options, ct);

        // Re-recording the same request overwrites the old answer. That's deliberate: recording is
        // "this is what the model says now".
        store.Write(new ReplayEntry(hash, DateTimeOffset.UtcNow, request, ReplayResponse.FromTurn(turn)));
        return turn;
    }
}
