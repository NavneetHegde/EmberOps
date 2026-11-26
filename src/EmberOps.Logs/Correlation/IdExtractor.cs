using System.Text.RegularExpressions;

namespace EmberOps.Logs.Correlation;

/// <summary>The ID kinds EmberOps knows about. Keys of <c>LogEvent.Ids</c> and <c>TicketFacts.Ids</c>.</summary>
public static class IdKinds
{
    public const string TransCookie = "transCookie";
    public const string CorrelationId = "correlationId";
    public const string RequestId = "requestId";
    public const string TraceId = "traceId";
    public const string TransactionId = "transactionId";
    public const string OrderId = "orderId";
    public const string Guid = "guid";

    /// <summary>
    /// IDs that name one request or one connector operation. The timeline builder follows these from event to
    /// event. Entity IDs (orders, transactions) are matched but not followed: one order can span days of
    /// unrelated requests, and following it would pull them all into one timeline.
    /// </summary>
    public static readonly IReadOnlySet<string> Join = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        TransCookie, CorrelationId, RequestId, TraceId,
    };

    /// <summary>Display order: the most specific kinds first, so a timeline is labelled by its best ID.</summary>
    public static int Priority(string kind) => kind switch
    {
        TransCookie => 0,
        CorrelationId => 1,
        RequestId => 2,
        TraceId => 3,
        TransactionId => 4,
        OrderId => 5,
        Guid => 6,
        _ => 7,
    };
}

/// <summary>One ID found in a piece of text. <see cref="Index"/> and <see cref="Length"/> cover the value only.</summary>
public sealed record IdMatch(string Kind, string Value, int Index, int Length);

/// <summary>Finds correlation IDs in free text with named regexes.</summary>
/// <remarks>Patterns are hard-coded for now; loading extra ones from <c>emberops.json</c> comes later.</remarks>
public static class IdExtractor
{
    // A value after "key=" or "key:" runs to whitespace or a closing delimiter. Trailing sentence
    // punctuation ("transCookie=ab12.") is trimmed afterwards.
    private const string Value = """
        \s*[=:]\s*["']?(?<v>[^\s"',;()\[\]{}]+)
        """;

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    // Order matters: when two patterns overlap, the earlier one wins.
    private static readonly (string Kind, Regex Regex)[] Patterns =
    [
        (IdKinds.TransCookie, Keyed(@"trans_?cookie")),
        (IdKinds.CorrelationId, Keyed(@"correlation_?id")),
        (IdKinds.RequestId, Keyed(@"request_?id")),
        (IdKinds.TraceId, Keyed(@"trace_?id")),
        (IdKinds.TransactionId, new Regex(@"\b(?<v>TXN-\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)),
        (IdKinds.OrderId, new Regex(@"\b(?<v>ORD-\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)),
        (IdKinds.OrderId, Keyed(@"order_?id")),
        (IdKinds.Guid, new Regex(@"\b(?<v>[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)),
    ];

    // Property names that end in "Id" but say nothing about which request an event belongs to.
    private static readonly HashSet<string> NotIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "ThreadId", "ProcessId", "EventId", "SpanId", "ParentId", "ConnectionId", "MachineId", "ManagedThreadId",
    };

    /// <summary>Every ID in <paramref name="text"/>, in order of position, without overlaps.</summary>
    public static IReadOnlyList<IdMatch> Find(string text)
    {
        var found = new List<IdMatch>();
        foreach (var (kind, regex) in Patterns)
        {
            foreach (Match m in regex.Matches(text))
            {
                var g = m.Groups["v"];
                var value = g.Value.TrimEnd('.', ':', '!', '?');
                if (value.Length == 0)
                {
                    continue;
                }

                if (!found.Any(f => g.Index < f.Index + f.Length && f.Index < g.Index + value.Length))
                {
                    found.Add(new IdMatch(kind, value, g.Index, value.Length));
                }
            }
        }

        found.Sort((a, b) => a.Index.CompareTo(b.Index));
        return found;
    }

    /// <summary>The first ID of each kind in <paramref name="text"/>, keyed by kind.</summary>
    public static Dictionary<string, string> Extract(string text)
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in Find(text))
        {
            ids.TryAdd(m.Kind, m.Value);
        }

        return ids;
    }

    /// <summary>
    /// The ID kind for a structured property or CSV column name, or null if it isn't an ID.
    /// <c>TransCookie</c> → <c>transCookie</c>, <c>RequestId</c> → <c>requestId</c>, <c>MerchantId</c> → <c>merchantId</c>.
    /// </summary>
    public static string? KindForProperty(string name)
    {
        var compact = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (compact.Length == 0 || NotIds.Contains(compact))
        {
            return null;
        }

        foreach (var known in new[] { IdKinds.TransCookie, IdKinds.CorrelationId, IdKinds.RequestId, IdKinds.TraceId, IdKinds.TransactionId, IdKinds.OrderId })
        {
            if (compact.Equals(known, StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }

        if (compact.Equals("TraceIdentifier", StringComparison.OrdinalIgnoreCase))
        {
            return IdKinds.TraceId;
        }

        return compact.Length > 2 && compact.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
            ? char.ToLowerInvariant(compact[0]) + compact[1..^2] + "Id"
            : null;
    }

    private static Regex Keyed(string key) =>
        new($@"\b{key}{Value}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
}
