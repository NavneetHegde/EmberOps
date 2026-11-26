using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Model.Replay;

/// <summary>
/// Turns a model request into canonical JSON and a SHA-256 hash. The hash is the replay key:
/// the same request always maps to the same recording file.
/// </summary>
/// <remarks>
/// <para>
/// The hash covers the messages <b>and the request options</b>: tools, tool mode, reasoning effort, output cap.
/// The task suggested messages and tools only, but a request with a different reasoning effort
/// can get a different answer, so it must not replay the old one.
/// </para>
/// <para>
/// The JSON is written field by field from what reaches the wire: role, text, tool calls and results, typed options.
/// It deliberately leaves out bookkeeping that doesn't change the answer (message IDs, timestamps,
/// <c>RawRepresentation</c>), because a live response and its replayed copy differ in exactly those.
/// </para>
/// <para>
/// Anything it doesn't know how to describe throws <see cref="NotSupportedException"/> instead of being skipped.
/// A silently skipped field would let two different requests share a hash and replay the wrong answer.
/// When a new content type or option starts being used, add it here.
/// </para>
/// </remarks>
internal static class ReplayRequest
{
    public static JsonObject ToJson(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var array = new JsonArray();
        foreach (var message in messages)
        {
            array.Add(Message(message));
        }

        return new JsonObject
        {
            ["messages"] = array,
            ["options"] = Options(options),
        };
    }

    public static string Hash(JsonObject request) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.ToJsonString())));

    private static JsonObject Message(ChatMessage message)
    {
        var contents = new JsonArray();
        foreach (var content in message.Contents)
        {
            contents.Add(Content(content));
        }

        return Object(
            ("role", message.Role.Value),
            ("authorName", message.AuthorName),
            ("contents", contents));
    }

    private static JsonObject Content(AIContent content) => content switch
    {
        TextContent t => Object(("type", "text"), ("text", t.Text)),
        FunctionCallContent c => Object(
            ("type", "functionCall"),
            ("callId", c.CallId),
            ("name", c.Name),
            ("arguments", ToNode(c.Arguments))),
        FunctionResultContent r => Object(
            ("type", "functionResult"),
            ("callId", r.CallId),
            ("result", ToNode(r.Result))),
        _ => throw Unsupported($"message content {content.GetType().Name}"),
    };

    private static JsonObject Options(ChatOptions? options)
    {
        if (options is null)
        {
            return [];
        }

        if (options.RawRepresentationFactory is not null)
        {
            throw Unsupported($"{nameof(ChatOptions.RawRepresentationFactory)} (a delegate, so what it sets can't be hashed; use the typed ChatOptions properties)");
        }

        if (options.ConversationId is not null || options.ContinuationToken is not null)
        {
            throw Unsupported("server-side conversation state (ConversationId, ContinuationToken)");
        }

        JsonArray? tools = null;
        if (options.Tools is { Count: > 0 })
        {
            tools = [];
            foreach (var tool in options.Tools)
            {
                tools.Add(Tool(tool));
            }
        }

        return Object(
            ("modelId", options.ModelId),
            ("instructions", options.Instructions),
            ("maxOutputTokens", options.MaxOutputTokens),
            ("temperature", options.Temperature),
            ("topP", options.TopP),
            ("topK", options.TopK),
            ("frequencyPenalty", options.FrequencyPenalty),
            ("presencePenalty", options.PresencePenalty),
            ("seed", options.Seed),
            ("stopSequences", ToNode(options.StopSequences)),
            ("reasoningEffort", options.Reasoning?.Effort?.ToString()),
            ("reasoningOutput", options.Reasoning?.Output?.ToString()),
            ("responseFormat", ResponseFormat(options.ResponseFormat)),
            ("toolMode", ToolMode(options.ToolMode)),
            ("allowMultipleToolCalls", options.AllowMultipleToolCalls),
            ("tools", tools),
            ("additionalProperties", ToNode(options.AdditionalProperties)));
    }

    private static JsonObject Tool(AITool tool) => tool switch
    {
        // AIFunction derives from AIFunctionDeclaration, so this covers both.
        AIFunctionDeclaration f => Object(
            ("name", f.Name),
            ("description", f.Description),
            ("parameters", JsonNode.Parse(f.JsonSchema.GetRawText()))),
        _ => throw Unsupported($"tool {tool.GetType().Name}"),
    };

    private static JsonNode? ToolMode(ChatToolMode? mode) => mode switch
    {
        null => null,
        AutoChatToolMode => "auto",
        NoneChatToolMode => "none",
        RequiredChatToolMode { RequiredFunctionName: null } => "required",
        RequiredChatToolMode r => $"required:{r.RequiredFunctionName}",
        _ => throw Unsupported($"tool mode {mode.GetType().Name}"),
    };

    private static JsonNode? ResponseFormat(ChatResponseFormat? format) => format switch
    {
        null => null,
        ChatResponseFormatText => "text",
        ChatResponseFormatJson j => Object(
            ("type", "json"),
            ("schemaName", j.SchemaName),
            ("schemaDescription", j.SchemaDescription),
            ("schema", j.Schema is { } schema ? JsonNode.Parse(schema.GetRawText()) : null)),
        _ => throw Unsupported($"response format {format.GetType().Name}"),
    };

    /// <summary>A JSON object that leaves out null fields, so adding a new option doesn't change every existing hash.</summary>
    private static JsonObject Object(params (string Name, JsonNode? Value)[] fields)
    {
        var obj = new JsonObject();
        foreach (var (name, value) in fields)
        {
            if (value is not null)
            {
                obj[name] = value;
            }
        }

        return obj;
    }

    private static JsonNode? ToNode(object? value) =>
        value is null ? null : JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions);

    private static NotSupportedException Unsupported(string what) =>
        new($"The replay hash doesn't cover {what}. Add it to {nameof(ReplayRequest)} before using it.");
}
