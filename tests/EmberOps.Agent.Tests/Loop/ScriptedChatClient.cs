using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Tests.Loop;

/// <summary>
/// A fake model: returns pre-written turns in order and records every request it was sent.
/// Tests the loop's control flow for free and deterministically, including paths a live model rarely takes.
/// </summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private readonly Queue<ChatResponse> _turns = new();
    private int _callIds;

    public List<(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)> Requests { get; } = [];

    /// <summary>A turn that calls one or more tools.</summary>
    public ScriptedChatClient Calls(params (string Tool, object Args)[] calls)
    {
        var contents = calls.Select(c => (AIContent)new FunctionCallContent($"call_{++_callIds}", c.Tool, ToDictionary(c.Args))).ToList();
        _turns.Enqueue(Response(new ChatMessage(ChatRole.Assistant, contents)));
        return this;
    }

    public ScriptedChatClient Call(string tool, object? args = null) => Calls((tool, args ?? new { }));

    /// <summary>A turn with no tool call: what <c>tool_choice: auto</c> allows.</summary>
    public ScriptedChatClient Text(string text)
    {
        _turns.Enqueue(Response(new ChatMessage(ChatRole.Assistant, text)));
        return this;
    }

    public int Remaining => _turns.Count;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Requests.Add((messages.ToList(), options));
        if (_turns.Count == 0)
        {
            throw new InvalidOperationException($"The script ran out after {Requests.Count - 1} turns.");
        }

        return Task.FromResult(_turns.Dequeue());
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private static ChatResponse Response(ChatMessage message) => new(message)
    {
        Usage = new UsageDetails { InputTokenCount = 1_000, OutputTokenCount = 100 },
    };

    private static Dictionary<string, object?> ToDictionary(object args) =>
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(
            System.Text.Json.JsonSerializer.Serialize(args), AIJsonUtilities.DefaultOptions) ?? [];
}
