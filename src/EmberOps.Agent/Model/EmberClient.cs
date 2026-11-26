using System.ClientModel;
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
    private readonly Lazy<IChatClient> _inner;

    public EmberClient(IOptions<EmberOptions> options)
    {
        _options = options.Value;

        // Created on first use, not in the constructor. Dry-run and replay modes never call the
        // API, so they must work without an API key even though this class is registered.
        // PublicationOnly: if creation fails (no key yet), the next call tries again. The default mode
        // caches the exception, so one early failure would break this client for the life of the process.
        _inner = new Lazy<IChatClient>(CreateInnerClient, LazyThreadSafetyMode.PublicationOnly);
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        _inner.Value.GetResponseAsync(messages, options, cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        _inner.Value.GetStreamingResponseAsync(messages, options, cancellationToken);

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
        if (_inner.IsValueCreated)
        {
            _inner.Value.Dispose();
        }
    }

    private IChatClient CreateInnerClient()
    {
        var apiKey = "LLM_1481409460760973_sHGsCpquWg2XiyNrSkJflgi9_qU"; // Environment.GetEnvironmentVariable(_options.ApiKeyEnvVar);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                $"The environment variable {_options.ApiKeyEnvVar} is not set. " +
                $"Set it to your Meta Model API key, or run with --dry-run to work without one.");
        }

        return new OpenAI.Chat.ChatClient(
                model: _options.Model,
                credential: new ApiKeyCredential(apiKey),
                options: new OpenAIClientOptions { Endpoint = _options.Endpoint })
            .AsIChatClient();
    }
}
