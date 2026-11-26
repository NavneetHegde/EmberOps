using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Model.Replay;

/// <summary>
/// Decorator: passes every request to the real client, then saves request and response to the cassette.
/// </summary>
/// <remarks>
/// A decorator implements the same interface as the thing it wraps, so the agent loop can't tell it's there.
/// <see cref="DelegatingChatClient"/> is the base class for that: it forwards everything this class doesn't override.
/// The outbound gate on Day 4 uses the same pattern. Order matters when stacking them, because the
/// outermost decorator sees the messages first:
/// <list type="bullet">
///   <item><c>Gate(Recording(Ember))</c>: the gate redacts, then this class records. <b>Use this.</b></item>
///   <item><c>Recording(Gate(Ember))</c>: this class records the messages <i>before</i> redaction, writing secrets to disk.</item>
/// </list>
/// Replay stacks the same way, <c>Gate(Replay)</c>, so the hash is computed on the same redacted messages.
/// </remarks>
public sealed class RecordingChatClient(IChatClient inner, ReplayStore store) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // Enumerate once: the same messages must go to the hash and to the inner client.
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();

        // Serialize before the call: the request is what the hash describes, whatever happens next.
        var request = ReplayRequest.ToJson(list, options);
        var hash = ReplayRequest.Hash(request);

        var response = await base.GetResponseAsync(list, options, cancellationToken);

        // Re-recording the same request overwrites the old answer. That's deliberate: recording is
        // "this is what the model says now".
        store.Write(new ReplayEntry(hash, DateTimeOffset.UtcNow, request, ReplayResponse.FromResponse(response)));
        return response;
    }

    /// <summary>Not supported: the base class would pass streaming straight through, unrecorded.</summary>
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Recording doesn't support streaming. Use GetResponseAsync.");
}
