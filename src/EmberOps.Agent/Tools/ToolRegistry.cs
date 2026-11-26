using System.Text.Json;
using EmberOps.Agent.Case;
using EmberOps.Redaction;
using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Tools;

/// <summary>Why a tool result stops the loop.</summary>
public enum PauseKind
{
    None,

    /// <summary><c>request_evidence</c>: wait for the developer's answers.</summary>
    Evidence,

    /// <summary><c>propose_command</c>: wait for the developer to approve a command.</summary>
    Command,
}

/// <summary>What a tool returns to the loop.</summary>
/// <param name="Content">The full result the model sees (redacted and capped by the registry).</param>
/// <param name="Summary">One line for the step ledger, e.g. <c>search_code "lookup": 4 hits, top TransactionLookup.FindAsync</c>.</param>
/// <param name="IsFinal">True for a valid <c>finish_investigation</c>: the loop ends.</param>
/// <param name="PausesFor">Set by tools that need a person before the loop can continue.</param>
/// <param name="IsError">The call failed; <see cref="Content"/> tells the model how to fix it.</param>
public sealed record ToolResult(
    string Content,
    string Summary,
    bool IsFinal = false,
    PauseKind PausesFor = PauseKind.None,
    bool IsError = false)
{
    /// <summary>Files the content was read from. Checked against the deny list before the content is used.</summary>
    public IReadOnlyList<string> SourcePaths { get; init; } = [];

    /// <summary>The structured report, for <c>finish_investigation</c>.</summary>
    public JsonElement? Report { get; init; }

    public static ToolResult Error(string message) => new($"ERROR: {message}", $"error: {Truncate(message, 100)}", IsError: true);

    internal static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 3)] + "...";
}

/// <summary>A tool's arguments were missing or wrong. Becomes an error result for the model, not an exception.</summary>
public sealed class ToolArgumentException(string message) : Exception(message);

/// <summary>What a tool handler gets besides its arguments.</summary>
/// <param name="Human">How to reach the developer. Null means pausing tools stop the loop instead of waiting (dry-run, tests).</param>
public sealed record ToolContext(CaseFile Case, Human.IHumanChannel? Human = null);

public delegate Task<ToolResult> ToolHandler(JsonElement args, ToolContext context, CancellationToken ct);

/// <summary>
/// The tools the agent can call. Each is a name, a description, a JSON schema and a C# handler, registered once.
/// </summary>
/// <remarks>
/// <see cref="ChatTools"/> is always in registration order. The tool list is part of the stable prompt prefix,
/// so it must be byte-identical every step for prompt caching (and the replay hash) to work.
/// </remarks>
public sealed class ToolRegistry(Redactor redactor, PathDenyList denyList)
{
    /// <summary>Safety net on top of each tool's own cap (lines, hits, events).</summary>
    public const int DefaultMaxChars = 24_000;

    private readonly List<Registration> _tools = [];
    private IReadOnlyList<AITool>? _chatTools;

    public Redactor Redactor => redactor;

    public IReadOnlyList<string> Names => _tools.Select(t => t.Name).ToList();

    /// <summary>Tool declarations for <see cref="ChatOptions.Tools"/>, in registration order.</summary>
    public IReadOnlyList<AITool> ChatTools => _chatTools ??= _tools.Select(t => (AITool)t.Declaration).ToList();

    public ToolRegistry Add(string name, string description, string jsonSchema, ToolHandler handler,
        int maxChars = DefaultMaxChars, PauseKind pausesFor = PauseKind.None)
    {
        if (_tools.Any(t => t.Name == name))
        {
            throw new InvalidOperationException($"Tool '{name}' is already registered.");
        }

        var declaration = AIFunctionFactory.CreateDeclaration(name, description, JsonElement.Parse(jsonSchema));
        _tools.Add(new Registration(name, declaration, handler, maxChars, pausesFor));
        _chatTools = null;
        return this;
    }

    public bool Contains(string name) => _tools.Any(t => t.Name == name);

    /// <summary>The tool pauses the loop (<c>request_evidence</c>, <c>propose_command</c>).</summary>
    public PauseKind PauseKindOf(string name) => _tools.FirstOrDefault(t => t.Name == name)?.PausesFor ?? PauseKind.None;

    /// <summary>Only the named tools, in registration order. Force-conclude sends just <c>finish_investigation</c>.</summary>
    public IReadOnlyList<AITool> Only(params string[] names) =>
        ChatTools.Where(t => names.Contains(((AIFunctionDeclaration)t).Name)).ToList();

    /// <summary>
    /// Runs one tool call. Never throws for a bad call: unknown tools, unparseable or invalid arguments and
    /// handler failures all come back as error results, which the model sees and can correct.
    /// </summary>
    public async Task<ToolResult> InvokeAsync(FunctionCallContent call, ToolContext context, CancellationToken ct)
    {
        var tool = _tools.FirstOrDefault(t => t.Name == call.Name);
        if (tool is null)
        {
            return ToolResult.Error($"Unknown tool '{call.Name}'. Available tools: {string.Join(", ", Names)}.");
        }

        if (call.Exception is not null)
        {
            return ToolResult.Error($"The arguments for {call.Name} are not valid JSON ({call.Exception.Message}). Send a JSON object matching the schema.");
        }

        ToolResult result;
        try
        {
            var args = JsonSerializer.SerializeToElement(call.Arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions);
            result = await tool.Handler(args, context, ct);
        }
        catch (ToolArgumentException ex)
        {
            return ToolResult.Error($"Invalid arguments for {call.Name}: {ex.Message}");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            return ToolResult.Error($"{call.Name} failed: {ex.Message}");
        }

        foreach (var path in result.SourcePaths)
        {
            if (denyList.Match(path) is { } pattern)
            {
                return ToolResult.Error($"{path} matches the deny list ({pattern}); its content can't be sent. Use other evidence.");
            }
        }

        // Redact before the result enters the case file: everything stored and every later prompt sees only this.
        var content = redactor.Redact(result.Content).Text;
        if (content.Length > tool.MaxChars)
        {
            content = content[..tool.MaxChars]
                + $"\n[truncated: {content.Length - tool.MaxChars:N0} more characters. Ask for less: a narrower query, a smaller limit or radius.]";
        }

        return result with { Content = content, Summary = ToolResult.Truncate(redactor.Redact(result.Summary).Text, 200) };
    }

    private sealed record Registration(string Name, AIFunctionDeclaration Declaration, ToolHandler Handler, int MaxChars, PauseKind PausesFor);
}

/// <summary>Typed reads from a tool's JSON arguments, throwing <see cref="ToolArgumentException"/> with a fixable message.</summary>
public static class Args
{
    public static string RequiredString(JsonElement args, string name) =>
        OptionalString(args, name) is { Length: > 0 } s ? s : throw new ToolArgumentException($"'{name}' is required.");

    public static string? OptionalString(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Null => null,
                _ => v.GetRawText(),
            }
            : null;

    public static int Int(JsonElement args, string name, int defaultValue, int min, int max)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return defaultValue;
        }

        var value = v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(v.GetString(), out var n) => n,
            _ => throw new ToolArgumentException($"'{name}' must be an integer."),
        };
        return Math.Clamp(value, min, max);
    }

    public static JsonElement RequiredArray(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v
            : throw new ToolArgumentException($"'{name}' must be an array.");
}
