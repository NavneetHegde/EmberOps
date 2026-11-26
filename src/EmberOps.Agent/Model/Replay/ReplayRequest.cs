using System.ClientModel.Primitives;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OpenAI.Chat;

namespace EmberOps.Agent.Model.Replay;

/// <summary>
/// Turns a model request into JSON and a SHA-256 hash. The hash is the replay key:
/// the same request always maps to the same recording file.
/// </summary>
/// <remarks>
/// <para>
/// The hash covers the messages <b>and the whole options object</b>: tools, tool choice, reasoning effort,
/// output cap. The task suggested messages and tools only, but a request with a different reasoning effort
/// can get a different answer, so it must not replay the old one.
/// </para>
/// <para>
/// The JSON comes from the SDK's own serializer (<see cref="ModelReaderWriter"/>), the same code that builds
/// the HTTP body. So two requests hash the same exactly when they would look the same on the wire.
/// </para>
/// </remarks>
internal static class ReplayRequest
{
    public static JsonObject ToJson(IReadOnlyList<ChatMessage> messages, ChatCompletionOptions options)
    {
        var array = new JsonArray();
        foreach (var message in messages)
        {
            array.Add(JsonNode.Parse(ModelReaderWriter.Write(message).ToString()));
        }

        return new JsonObject
        {
            ["messages"] = array,
            ["options"] = JsonNode.Parse(ModelReaderWriter.Write(options).ToString()),
        };
    }

    public static string Hash(JsonObject request) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.ToJsonString())));
}
