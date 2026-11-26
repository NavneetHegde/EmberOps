using System.Text.Json;
using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Model;

public static class ToolCallExtensions
{
    // AIJsonUtilities.DefaultOptions writes indented JSON; arguments read better on one line in logs and recordings.
    private static readonly JsonSerializerOptions Compact = new(AIJsonUtilities.DefaultOptions) { WriteIndented = false };

    /// <summary>The call's parsed arguments as one line of JSON, e.g. <c>{"word":"hello"}</c>.</summary>
    public static string ArgumentsJson(this FunctionCallContent call) =>
        JsonSerializer.Serialize(call.Arguments, Compact);
}
