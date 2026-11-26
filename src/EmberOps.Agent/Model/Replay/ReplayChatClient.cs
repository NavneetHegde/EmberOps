using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Model.Replay;

/// <summary>
/// Answers every request from the cassette, with no network and no cost. Fails loudly on any request it hasn't seen.
/// </summary>
/// <remarks>
/// <para>
/// Why a whole investigation replays, not just its first step: the recorded response includes the tool call IDs
/// the model generated (<c>call_abc</c>). The loop puts those IDs into the next request, so the next request is
/// identical to the one that was recorded, and its hash matches too.
/// </para>
/// <para>
/// Anything that changes between runs breaks that chain: a timestamp in the prompt, a temp path, a dictionary
/// with an unstable order. If a replay misses, look for one of those first.
/// </para>
/// </remarks>
public sealed class ReplayChatClient(ReplayStore store) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var request = ReplayRequest.ToJson(messages, options);
        var hash = ReplayRequest.Hash(request);

        var entry = store.TryRead(hash);
        if (entry is null)
        {
            var missPath = store.WriteMiss(hash, request);
            throw new ReplayMissException(hash, store.CassetteDirectory, missPath);
        }

        return Task.FromResult(entry.Response.ToResponse());
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Replay doesn't support streaming. Use GetResponseAsync.");

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

/// <summary>A replayed request has no recording. Usually means the prompt changed since it was recorded.</summary>
public sealed class ReplayMissException(string hash, string cassetteDirectory, string missPath)
    : Exception(
        $"No recording for request {hash[..12]} in {cassetteDirectory}. " +
        $"The request was saved to {missPath}; diff it against the recordings to see what changed, " +
        $"or run live with recording on to capture it.")
{
    public string Hash { get; } = hash;
    public string MissPath { get; } = missPath;
}
