using System.ClientModel;
using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using OpenAI;

namespace EmberOps.Agent.Model;

/// <summary>
/// Calls Muse Ember: the OpenAI .NET SDK pointed at Meta's endpoint, behind the <see cref="IChatClient"/> abstraction.
/// This is the only class in EmberOps that talks to the network.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IChatClient"/> (Microsoft.Extensions.AI) is the one seam between EmberOps and a language model.
/// The agent loop only ever talks to that interface, so everything else plugs in around it:
/// </para>
/// <list type="bullet">
///   <item>Tests use a scripted fake that returns pre-written responses (Day 4).</item>
///   <item>Decorators (<see cref="DelegatingChatClient"/>) wrap another client: record/replay (Task 6), the outbound gate (Day 4).</item>
/// </list>
/// <para>
/// Request settings go in typed <see cref="ChatOptions"/> properties, reasoning effort included (<see cref="ChatOptions.Reasoning"/>).
/// Don't use <see cref="ChatOptions.RawRepresentationFactory"/>: it's a delegate, so the replay hash can't see what it sets.
/// </para>
/// <para>
/// Don't add <c>UseFunctionInvocation()</c> to the pipeline. It runs tools automatically, which would skip the
/// agent loop's own tool execution, the human approval step and the outbound gate.
/// </para>
/// </remarks>
public sealed class EmberClient : IChatClient
{
    private readonly EmberOptions _options;

    // One SDK client per model ID: the OpenAI ChatClient fixes its model when it's created, so ChatOptions.ModelId
    // picks which one a request goes to. Each is created on first use, not in the constructor: dry-run and replay
    // modes never call the API, so they must work without an API key even though this class is registered.
    // PublicationOnly: if creation fails (no key yet), the next call tries again. The default mode caches the
    // exception, so one early failure would break that model's client for the life of the process.
    private readonly ConcurrentDictionary<string, Lazy<IChatClient>> _inner = new(StringComparer.OrdinalIgnoreCase);

    public EmberClient(IOptions<EmberOptions> options)
    {
        _options = options.Value;
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        For(options).GetResponseAsync(messages, options, cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        For(options).GetStreamingResponseAsync(messages, options, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceKey is not null)
        {
            return null;
        }

        if (serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        // Answered without creating the SDK client, so asking "which model is this?" never needs an API key.
        return serviceType == typeof(ChatClientMetadata)
            ? new ChatClientMetadata("meta", _options.Endpoint, _options.Model)
            : null;
    }

    public void Dispose()
    {
        foreach (var client in _inner.Values.Where(l => l.IsValueCreated))
        {
            client.Value.Dispose();
        }
    }

    /// <summary>The client for the request's model: <see cref="ChatOptions.ModelId"/>, else the configured default.</summary>
    /// <remarks>Only models in <see cref="EmberOptions.Choices"/> are accepted, so a request can't pick an unpriced model.</remarks>
    private IChatClient For(ChatOptions? options)
    {
        var model = options?.ModelId is { Length: > 0 } id ? id : _options.Model;
        if (_options.Find(model) is null)
        {
            throw new InvalidOperationException($"Model '{model}' isn't in Ember:Models. Add it there (with its pricing) to use it.");
        }

        return _inner.GetOrAdd(model, m => new Lazy<IChatClient>(() => CreateInnerClient(m), LazyThreadSafetyMode.PublicationOnly)).Value;
    }

    private IChatClient CreateInnerClient(string model)
    {
        var apiKey = Environment.GetEnvironmentVariable(_options.ApiKeyEnvVar);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                $"The environment variable {_options.ApiKeyEnvVar} is not set. " +
                $"Set it to your Meta Model API key, or run with --dry-run to work without one.");
        }

        return new OpenAI.Chat.ChatClient(
                model: model,
                credential: new ApiKeyCredential(apiKey),
                options: new OpenAIClientOptions { Endpoint = _options.Endpoint })
            .AsIChatClient();
    }
}
