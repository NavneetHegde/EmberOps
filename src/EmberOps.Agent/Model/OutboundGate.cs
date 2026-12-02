using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using EmberOps.Agent.Budget;
using EmberOps.Agent.Model.Replay;
using EmberOps.Redaction;
using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Model;

/// <summary>What the gate does with a request.</summary>
public enum OutboundMode
{
    /// <summary>Redact and send.</summary>
    Auto,

    /// <summary>Redact, then wait for <see cref="OutboundGate.Review"/> to approve before sending.</summary>
    Review,

    /// <summary>Redact and record, but never send: returns a dry-run turn instead.</summary>
    Offline,
}

/// <summary>Settings for <see cref="OutboundGate"/>, bound from the <c>Outbound</c> section.</summary>
public sealed class OutboundOptions
{
    public const string SectionName = "Outbound";

    public OutboundMode Mode { get; set; } = OutboundMode.Auto;

    /// <summary>One JSON file per request is written here.</summary>
    public string AuditDirectory { get; set; } = ".emberops/outbound";

    /// <summary>Paths whose content may never reach a prompt. The tool registry checks results against these.</summary>
    public List<string> DenyGlobs { get; set; } = [.. PathDenyList.DefaultPatterns];
}

/// <summary>One request as it would leave the machine: already redacted.</summary>
/// <param name="Sequence">1 for the first request through this gate, then 2, 3...</param>
/// <param name="Redactions">Replacements made in this request, by rule.</param>
public sealed record OutboundRequest(
    int Sequence,
    IReadOnlyList<ChatMessage> Messages,
    ChatOptions? Options,
    int EstimatedInputTokens,
    IReadOnlyDictionary<string, int> Redactions);

/// <summary>The developer declined to send a request in <see cref="OutboundMode.Review"/> mode.</summary>
public sealed class OutboundDeniedException(int sequence)
    : Exception($"Outbound request {sequence} was not approved, so it was not sent.");

/// <summary>
/// The one place a request leaves the machine. Redacts every message, estimates its size, writes an audit
/// record to <c>.emberops/outbound/</c>, and sends it, asks first, or doesn't send at all, depending on the mode.
/// </summary>
/// <remarks>
/// <para>Stack it outermost: <c>Gate(Recording(Ember))</c> or <c>Gate(Replay)</c>. The outermost decorator sees the
/// messages first, so anything inside it (the recorder writing to disk) only ever sees redacted text.</para>
/// <para>The gate lives in <c>Agent</c>, not <c>Redaction</c>: the rules are plain text functions and know nothing
/// about models. This class is the adapter between the two.</para>
/// </remarks>
/// <param name="caseId">Written into every audit record, so <c>emberops audit &lt;case&gt;</c> can find a case's requests.</param>
public sealed partial class OutboundGate(IChatClient inner, Redactor redactor, OutboundOptions options, PricingOptions pricing, string? caseId = null)
    : DelegatingChatClient(inner)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private int _sequence;

    public OutboundMode Mode => options.Mode;

    /// <summary>Raised for every request after redaction, before anything is sent. Dry-run prints these.</summary>
    public event Action<OutboundRequest>? Prepared;

    /// <summary>Asked in <see cref="OutboundMode.Review"/> mode. Return true to send. Without a handler nothing is sent.</summary>
    public Func<OutboundRequest, CancellationToken, Task<bool>>? Review { get; set; }

    /// <summary>The last audit file written, for tests and the CLI summary.</summary>
    public string? LastAuditPath { get; private set; }

    /// <summary>Raised after each audit record is written, with the same numbers. The Web run page lists these.</summary>
    public event Action<AuditEntry>? Audited;

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? chatOptions = null,
        CancellationToken cancellationToken = default)
    {
        var sequence = Interlocked.Increment(ref _sequence);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var redacted = messages.Select(m => Redact(m, counts)).ToList();
        var request = new OutboundRequest(sequence, redacted, chatOptions,
            TokenEstimator.Estimate(redacted, chatOptions?.Tools), counts);

        Prepared?.Invoke(request);

        if (options.Mode == OutboundMode.Offline)
        {
            WriteAudit(request, sent: false, response: null);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "[dry-run] Request not sent (offline mode)."))
            {
                FinishReason = ChatFinishReason.Stop,
                ModelId = "offline",
            };
        }

        if (options.Mode == OutboundMode.Review && (Review is null || !await Review(request, cancellationToken)))
        {
            WriteAudit(request, sent: false, response: null);
            throw new OutboundDeniedException(sequence);
        }

        var result = await base.GetResponseAsync(redacted, chatOptions, cancellationToken);
        WriteAudit(request, sent: true, result);
        return result;
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? chatOptions = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The outbound gate doesn't support streaming. Use GetResponseAsync.");

    /// <summary>
    /// A copy of the message with every text and tool result redacted. Tool-call arguments came from the model,
    /// so they're copied as-is (they can only contain what an earlier, already-redacted prompt showed it).
    /// </summary>
    private ChatMessage Redact(ChatMessage message, Dictionary<string, int> counts)
    {
        var contents = new List<AIContent>(message.Contents.Count);
        foreach (var content in message.Contents)
        {
            contents.Add(content switch
            {
                TextContent t => new TextContent(Apply(t.Text, counts)),
                FunctionResultContent r => new FunctionResultContent(r.CallId, Apply(r.Result?.ToString() ?? string.Empty, counts)),
                FunctionCallContent c => new FunctionCallContent(c.CallId, c.Name, c.Arguments),
                _ => throw new NotSupportedException($"The outbound gate can't redact {content.GetType().Name}."),
            });
        }

        return new ChatMessage(message.Role, contents) { AuthorName = message.AuthorName };
    }

    private string Apply(string text, Dictionary<string, int> counts)
    {
        var result = redactor.Redact(text);
        foreach (var (rule, n) in result.Counts)
        {
            counts[rule] = counts.GetValueOrDefault(rule) + n;
        }

        return result.Text;
    }

    private void WriteAudit(OutboundRequest request, bool sent, ChatResponse? response)
    {
        var usage = ModelUsage.FromUsageDetails(response?.Usage);
        var at = DateTimeOffset.UtcNow;
        // A replayed answer carries the usage it was recorded with, but nothing was sent or billed this time.
        var replayed = InnerClient is ReplayChatClient && sent;
        var cost = replayed ? 0 : pricing.Cost(usage.InputTokens, usage.OutputTokens);
        var mode = replayed ? "replay" : options.Mode.ToString().ToLowerInvariant();
        var placeholders = CountPlaceholders(request.Messages);
        var record = new JsonObject
        {
            ["sequence"] = request.Sequence,
            ["caseId"] = caseId,
            ["at"] = at.ToString("O", CultureInfo.InvariantCulture),
            ["mode"] = mode,
            ["sent"] = sent,
            ["estimatedInputTokens"] = request.EstimatedInputTokens,
            ["redactions"] = JsonSerializer.SerializeToNode(request.Redactions),
            ["redactedValues"] = placeholders,
            ["usage"] = new JsonObject
            {
                ["inputTokens"] = usage.InputTokens,
                ["outputTokens"] = usage.OutputTokens,
                ["reasoningTokens"] = usage.ReasoningTokens,
                ["cachedInputTokens"] = usage.CachedInputTokens,
            },
            ["costUsd"] = cost,
            ["request"] = ReplayRequest.ToJson(request.Messages, request.Options),
        };

        Directory.CreateDirectory(options.AuditDirectory);
        var name = $"{at:yyyyMMdd-HHmmss-fff}-{request.Sequence:D3}.json";
        var path = Path.Combine(options.AuditDirectory, name);
        File.WriteAllText(path, record.ToJsonString(Json));
        LastAuditPath = Path.GetFullPath(path);
        Audited?.Invoke(new AuditEntry(request.Sequence, caseId, at, mode, sent,
            request.EstimatedInputTokens, usage.InputTokens, usage.OutputTokens, cost, request.Redactions, LastAuditPath, placeholders));
    }

    /// <summary>
    /// Redacted values in the payload: every <c>[EMAIL:1]</c> or <c>[REDACTED:token]</c> it carries. Most values are
    /// pseudonymized before they reach the gate (ticket parsing, tool results), so the gate's own replacement count
    /// is usually zero; this is the number that says how much the model didn't see.
    /// </summary>
    private static int CountPlaceholders(IEnumerable<ChatMessage> messages) =>
        messages.SelectMany(m => m.Contents).Sum(c => c switch
        {
            TextContent t => Placeholder().Count(t.Text),
            FunctionResultContent r => Placeholder().Count(r.Result?.ToString() ?? string.Empty),
            _ => 0,
        });

    [System.Text.RegularExpressions.GeneratedRegex(@"\[(?:[A-Z]+:\d+|REDACTED:[A-Za-z_]+)\]")]
    private static partial System.Text.RegularExpressions.Regex Placeholder();
}
