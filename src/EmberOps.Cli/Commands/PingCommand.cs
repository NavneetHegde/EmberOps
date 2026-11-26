using System.ClientModel;
using System.Text.Json;
using EmberOps.Agent.Model;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.AI;
using Spectre.Console;
using Spectre.Console.Cli;

namespace EmberOps.Cli.Commands;

/// <summary>
/// <c>emberops ping</c>: checks that Muse Ember supports what the agent loop depends on, before anything is built on it.
/// </summary>
/// <remarks>
/// One request with a single <c>echo</c> tool, <c>tool_choice: auto</c> and <c>reasoning_effort: low</c>,
/// then a second request that sends the tool result back, then a probe for <c>tool_choice: required</c>.
/// Each assumption gets its own row, so a failure says exactly which part of the design needs to change.
/// A rejected request is blamed on a parameter only when the error body's <c>param</c> field names it.
/// </remarks>
internal sealed class PingCommand(IChatClient model, IOptions<EmberOptions> options)
    : AsyncCommand<EmptyCommandSettings>
{
    private const string EchoSchema = """
        {
          "type": "object",
          "properties": { "word": { "type": "string", "description": "The word to echo." } },
          "required": ["word"]
        }
        """;

    // A declaration only: it describes the tool to the model but can't be invoked. The agent runs tools itself.
    private static readonly AIFunctionDeclaration EchoTool = AIFunctionFactory.CreateDeclaration(
        name: "echo",
        description: "Echo a single word back to the caller.",
        jsonSchema: JsonElement.Parse(EchoSchema));

    public override async Task<int> ExecuteAsync(CommandContext context, EmptyCommandSettings settings, CancellationToken ct)
    {
        var ember = options.Value;
        AnsiConsole.MarkupLineInterpolated($"Pinging [bold]{ember.Model}[/] at [blue]{ember.Endpoint}[/]");

        var checks = new List<Check>();
        try
        {
            await RunChecksAsync(checks, ct);
        }
        catch (InvalidOperationException ex)
        {
            // Missing API key: EmberClient explains what to do.
            AnsiConsole.MarkupLineInterpolated($"[red]{ex.Message}[/]");
            return 1;
        }
        catch (ClientResultException ex)
        {
            // The API answered with an error status: 401 bad key, 404 wrong model or path, 429 rate limit...
            checks.Add(Check.Fail("API request", $"HTTP {ex.Status}: {ErrorBody(ex)}"));
        }
        catch (Exception ex) when (ex is AggregateException or HttpRequestException)
        {
            // No answer at all. The SDK retries network failures, then throws AggregateException.
            var root = ex is AggregateException agg ? agg.Flatten().InnerExceptions[0] : ex;
            checks.Add(Check.Fail("API reachable", Truncate(root.Message, 300)));
        }

        Render(checks);
        return checks.All(c => c.Passed != false) && checks.Count > 0 ? 0 : 1;
    }

    private async Task RunChecksAsync(List<Check> checks, CancellationToken ct)
    {
        List<ChatMessage> messages =
        [
            new(ChatRole.System, "You are a connectivity test. Always use the tools you are given."),
            new(ChatRole.User, "Call the echo tool with the word hello."),
        ];

        // 1. reasoning_effort accepted? tool_choice is "auto": on Nov 26 Meta's API rejected "required"
        //    with HTTP 400 (param "tool_choice"), so the agent loop can't rely on it. Only a 400 that names
        //    reasoning_effort as the bad param counts against it; any other 400 is reported as-is.
        var effortSupported = true;
        ModelTurn turn;
        try
        {
            turn = await CallAsync(messages, Options(ChatToolMode.Auto, withEffort: true), ct);
            checks.Add(Check.Pass("reasoning_effort accepted", "low"));
        }
        catch (ClientResultException ex) when (ex.Status == 400 && ErrorParam(ex) == "reasoning_effort")
        {
            effortSupported = false;
            checks.Add(Check.Fail("reasoning_effort accepted", ErrorMessage(ex)));
            turn = await CallAsync(messages, Options(ChatToolMode.Auto, withEffort: false), ct);
        }

        // 2. With tool_choice "auto", did the model choose to call the tool when told to?
        //    The agent loop depends on this, so it's a pass/fail row.
        var call = turn.ToolCalls.FirstOrDefault();
        checks.Add(call is { Name: "echo" }
            ? Check.Pass("Tool call returned", $"echo (id {call.CallId}, finish reason {turn.FinishReason})")
            : Check.Fail("Tool call returned", $"finish reason {turn.FinishReason}, text: {Truncate(turn.Text)}"));

        // 3. Arguments are valid JSON matching the schema? The adapter has already parsed them:
        //    if the JSON was invalid, Exception says why and Arguments is null.
        string? word = null;
        if (call is not null)
        {
            word = TryReadWord(call);
            var detail = call.Exception?.Message ?? call.ArgumentsJson();
            checks.Add(word is not null
                ? Check.Pass("Arguments parse as JSON", detail)
                : Check.Fail("Arguments parse as JSON", detail));
        }

        // 4. Usage reported? The cost meter depends on it.
        var u = turn.Usage;
        checks.Add(u.InputTokens > 0 && u.OutputTokens > 0
            ? Check.Pass("Usage tokens present", $"in {u.InputTokens}, out {u.OutputTokens} (reasoning {u.ReasoningTokens}, cached {u.CachedInputTokens})")
            : Check.Fail("Usage tokens present", "usage missing or zero; cost must be estimated instead"));

        if (call is not null)
        {
            // 5. Round trip: send the tool result back with the same call ID and get a reply.
            messages.Add(turn.ToAssistantMessage());
            foreach (var c in turn.ToolCalls)
            {
                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(c.CallId, word ?? "hello")]));
            }

            var reply = await CallAsync(messages, Options(ChatToolMode.Auto, effortSupported), ct);
            checks.Add(!string.IsNullOrWhiteSpace(reply.Text)
                ? Check.Pass("Tool result round trip", Truncate(reply.Text))
                : Check.Fail("Tool result round trip", $"no text reply (finish reason {reply.FinishReason}, {reply.ToolCalls.Count} tool calls)"));
        }

        // 6. Information only: is tool_choice "required" supported yet? The loop works without it,
        //    but if Meta adds it, the loop could drop its "you must call a tool" retry.
        await ProbeRequiredToolChoiceAsync(checks, effortSupported, ct);
    }

    private async Task ProbeRequiredToolChoiceAsync(List<Check> checks, bool withEffort, CancellationToken ct)
    {
        List<ChatMessage> messages =
        [
            new(ChatRole.System, "You are a connectivity test."),
            new(ChatRole.User, "Call the echo tool with the word hello."),
        ];

        try
        {
            await CallAsync(messages, Options(ChatToolMode.RequireAny, withEffort), ct);
            checks.Add(Check.Info("tool_choice \"required\"", "supported"));
        }
        catch (ClientResultException ex) when (ex.Status == 400 && ErrorParam(ex) == "tool_choice")
        {
            checks.Add(Check.Info("tool_choice \"required\"", "not supported; the agent loop uses \"auto\" and retries when no tool is called"));
        }
        catch (Exception ex) when (ex is ClientResultException or AggregateException or HttpRequestException)
        {
            // Any other failure (rate limit, network) leaves the answer unknown. This row is information
            // only, so it must never turn a run where every real check passed into a failure.
            var detail = ex is ClientResultException cre ? ErrorMessage(cre) : Truncate(ex.Message, 300);
            checks.Add(Check.Info("tool_choice \"required\"", $"unknown, probe failed: {detail}"));
        }
    }

    private Task<ModelTurn> CallAsync(List<ChatMessage> messages, ChatOptions opts, CancellationToken ct) =>
        AnsiConsole.Status().StartAsync("Calling Muse Ember...", async _ =>
            ModelTurn.FromResponse(await model.GetResponseAsync(messages, opts, ct)));

    private static ChatOptions Options(ChatToolMode toolMode, bool withEffort) => new()
    {
        ToolMode = toolMode,
        MaxOutputTokens = 200,
        Reasoning = withEffort ? new ReasoningOptions { Effort = ReasoningEffort.Low } : null,
        Tools = [EchoTool],
    };

    private static string? TryReadWord(FunctionCallContent call) =>
        call.Arguments?.TryGetValue("word", out var value) == true
            ? value switch
            {
                JsonElement { ValueKind: JsonValueKind.String } word => word.GetString(),
                string word => word,
                _ => null,
            }
            : null;

    /// <summary>The <c>error.param</c> field of an OpenAI-style error body: which request field was rejected.</summary>
    private static string? ErrorParam(ClientResultException ex) => ReadErrorField(ex, "param");

    private static string ErrorMessage(ClientResultException ex) =>
        $"HTTP {ex.Status}: {ReadErrorField(ex, "message") ?? ErrorBody(ex)}";

    private static string? ReadErrorField(ClientResultException ex, string field)
    {
        try
        {
            using var doc = JsonDocument.Parse(ex.GetRawResponse()?.Content?.ToString() ?? string.Empty);
            return doc.RootElement.TryGetProperty("error", out var error)
                   && error.TryGetProperty(field, out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ErrorBody(ClientResultException ex) =>
        Truncate(ex.GetRawResponse()?.Content?.ToString() ?? ex.Message, 300);

    private static string Truncate(string? text, int max = 120) =>
        text is null ? "<none>" : text.Length <= max ? text : text[..max] + "…";

    private static void Render(List<Check> checks)
    {
        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn(string.Empty)
            .AddColumn("Check")
            .AddColumn("Detail");

        foreach (var c in checks)
        {
            var icon = c.Passed switch { true => "[green]✅[/]", false => "[red]❌[/]", null => "[blue]ℹ️[/]" };
            table.AddRow(new Markup(icon), new Text(c.Name), new Text(c.Detail));
        }

        AnsiConsole.Write(table);
    }

    /// <summary>One row of the result table. <see cref="Passed"/> is null for information-only rows.</summary>
    private sealed record Check(string Name, bool? Passed, string Detail)
    {
        public static Check Pass(string name, string detail) => new(name, true, detail);
        public static Check Fail(string name, string detail) => new(name, false, detail);
        public static Check Info(string name, string detail) => new(name, null, detail);
    }
}
