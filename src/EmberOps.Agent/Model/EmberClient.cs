using System.ClientModel;
using Microsoft.Extensions.Options;
using OpenAI;
using OpenAI.Chat;

namespace EmberOps.Agent.Model;

/// <summary>
/// Calls Muse Ember through the official OpenAI .NET SDK, pointed at Meta's endpoint.
/// This is the only class in EmberOps that talks to the network.
/// </summary>
public sealed class EmberClient : IModelClient
{
    private readonly EmberOptions _options;
    private readonly Lazy<ChatClient> _chat;

    public EmberClient(IOptions<EmberOptions> options)
    {
        _options = options.Value;

        // Created on first use, not in the constructor. Dry-run and replay modes never call the
        // API, so they must work without an API key even though this class is registered.
        // PublicationOnly: if creation fails (no key yet), the next call tries again. The default mode
        // caches the exception, so one early failure would break this client for the life of the process.
        _chat = new Lazy<ChatClient>(CreateChatClient, LazyThreadSafetyMode.PublicationOnly);
    }

    public async Task<ModelTurn> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatCompletionOptions options,
        CancellationToken ct)
    {
        ChatCompletion completion = await _chat.Value.CompleteChatAsync(messages, options, ct);
        return ModelTurn.FromCompletion(completion);
    }

    private ChatClient CreateChatClient()
    {
        var apiKey = Environment.GetEnvironmentVariable(_options.ApiKeyEnvVar);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                $"The environment variable {_options.ApiKeyEnvVar} is not set. " +
                $"Set it to your Meta Model API key, or run with --dry-run to work without one.");
        }

        return new ChatClient(
            model: _options.Model,
            credential: new ApiKeyCredential(apiKey),
            options: new OpenAIClientOptions { Endpoint = _options.Endpoint });
    }
}
