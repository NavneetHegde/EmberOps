using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace EmberOps.Agent.Budget;

/// <summary>Rough token counts without a tokenizer: characters ÷ 3.5.</summary>
/// <remarks>
/// Crude but conservative for code and logs, which tokenize worse than prose. Compare it against the
/// <c>usage</c> numbers in the audit log and tune <see cref="CharsPerToken"/> if it's far off.
/// </remarks>
public static class TokenEstimator
{
    public const double CharsPerToken = 3.5;

    /// <summary>Per-message overhead for role markers and separators.</summary>
    private const int PerMessage = 4;

    public static int Estimate(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : (int)Math.Ceiling(text.Length / CharsPerToken);

    /// <summary>Everything a request sends: every message's content, plus the tool schemas.</summary>
    public static int Estimate(IEnumerable<ChatMessage> messages, IEnumerable<AITool>? tools = null)
    {
        var total = 0;
        foreach (var m in messages)
        {
            total += PerMessage;
            foreach (var c in m.Contents)
            {
                total += c switch
                {
                    TextContent t => Estimate(t.Text),
                    FunctionCallContent f => Estimate(f.Name) + Estimate(f.Arguments is null ? null : JsonSerializer.Serialize(f.Arguments)),
                    FunctionResultContent r => Estimate(r.Result?.ToString()),
                    _ => 0,
                };
            }
        }

        foreach (var tool in tools ?? [])
        {
            if (tool is AIFunctionDeclaration f)
            {
                total += Estimate(f.Name) + Estimate(f.Description) + Estimate(f.JsonSchema.GetRawText());
            }
        }

        return total;
    }
}

/// <summary>Model prices per million tokens, bound from the <c>Pricing</c> section so a price change needs no rebuild.</summary>
/// <remarks>Defaults match the Meta Model API console as of Nov 24, 2026.</remarks>
public sealed class PricingOptions
{
    public const string SectionName = "Pricing";

    public decimal InputPerMillion { get; set; } = 0.10m;

    public decimal OutputPerMillion { get; set; } = 0.50m;

    /// <summary>Above this many input tokens, the long-context rates apply to the <b>whole</b> request.</summary>
    public long LongContextThreshold { get; set; } = 200_000;

    public decimal LongInputPerMillion { get; set; } = 0.30m;

    public decimal LongOutputPerMillion { get; set; } = 1.50m;

    public decimal Cost(long inputTokens, long outputTokens)
    {
        var longContext = inputTokens > LongContextThreshold;
        var inRate = longContext ? LongInputPerMillion : InputPerMillion;
        var outRate = longContext ? LongOutputPerMillion : OutputPerMillion;
        return (inputTokens * inRate + outputTokens * outRate) / 1_000_000m;
    }
}

/// <summary>Spending caps, bound from the <c>Budget</c> section.</summary>
public sealed class BudgetOptions
{
    public const string SectionName = "Budget";

    /// <summary>The budget a run gets when nobody picks one (<c>--budget</c>, the Web form).</summary>
    public decimal PerInvestigationUsd { get; set; } = 0.50m;

    /// <summary>The highest budget anyone may pick for one investigation.</summary>
    public decimal MaxPerInvestigationUsd { get; set; } = 2.00m;

    /// <summary>Most all runs together may spend, tracked in <c>.emberops/spend.json</c>. Leaves $1 of the $10 credit.</summary>
    public decimal GlobalUsd { get; set; } = 9.00m;

    /// <summary>
    /// The most one run may be given right now: <see cref="MaxPerInvestigationUsd"/>, or what's left of the global cap
    /// when that's less. A <paramref name="free"/> run (offline, replay) spends nothing, so only the ceiling applies.
    /// </summary>
    public decimal Ceiling(decimal globalLeft, bool free) =>
        free ? MaxPerInvestigationUsd : Math.Min(MaxPerInvestigationUsd, Math.Max(0, globalLeft));

    /// <summary>The default budget, lowered to the ceiling when that's less.</summary>
    public decimal DefaultFor(decimal globalLeft, bool free) => Math.Min(PerInvestigationUsd, Ceiling(globalLeft, free));

    /// <summary>Why <paramref name="budgetUsd"/> can't be used for one run, or null when it can. Shared by the CLI and the Web app.</summary>
    public string? Check(decimal budgetUsd, decimal globalLeft, bool free)
    {
        if (budgetUsd <= 0)
        {
            return "Set a budget above $0.00 for this investigation.";
        }

        if (budgetUsd > MaxPerInvestigationUsd)
        {
            return $"{Usd(budgetUsd)} is above the {Usd(MaxPerInvestigationUsd)} limit per investigation (Budget:MaxPerInvestigationUsd).";
        }

        return !free && budgetUsd > globalLeft
            ? $"{Usd(budgetUsd)} is more than the {Usd(Math.Max(0, globalLeft))} left of the global cap."
            : null;
    }

    private static string Usd(decimal v) => v.ToString("$0.00", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// What this process has spent. Injected rather than static, so each test (and each investigation) gets its own.
/// </summary>
public sealed class CostMeter(IOptions<PricingOptions> pricing, SpendLedger? ledger = null)
{
    private readonly Lock _gate = new();

    public PricingOptions Pricing { get; } = pricing.Value;

    public decimal Spent { get; private set; }

    public long InputTokens { get; private set; }

    public long OutputTokens { get; private set; }

    /// <summary>Records one request's actual usage and returns its cost.</summary>
    public decimal Record(long inputTokens, long outputTokens)
    {
        var cost = Pricing.Cost(inputTokens, outputTokens);
        lock (_gate)
        {
            Spent += cost;
            InputTokens += inputTokens;
            OutputTokens += outputTokens;
        }

        if (cost > 0)
        {
            ledger?.Append(inputTokens, outputTokens, cost);
        }

        return cost;
    }
}

/// <summary>
/// Spend across every run, appended to <c>.emberops/spend.json</c>. Enforces the global cap.
/// </summary>
public sealed class SpendLedger(string path, decimal globalCapUsd)
{
    public const string DefaultPath = ".emberops/spend.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly Lock _gate = new();

    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public decimal GlobalCapUsd { get; } = globalCapUsd;

    public decimal Total
    {
        get
        {
            lock (_gate)
            {
                return Read().Sum(e => e.CostUsd);
            }
        }
    }

    /// <summary>True when spending <paramref name="estimatedUsd"/> more would stay under the global cap.</summary>
    public bool Allows(decimal estimatedUsd) => Total + estimatedUsd <= GlobalCapUsd;

    public void Append(long inputTokens, long outputTokens, decimal costUsd)
    {
        lock (_gate)
        {
            var entries = Read();
            entries.Add(new SpendEntry(DateTimeOffset.UtcNow, inputTokens, outputTokens, costUsd));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var temp = Path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries, Json));
            File.Move(temp, Path, overwrite: true);
        }
    }

    private List<SpendEntry> Read() =>
        File.Exists(Path) ? JsonSerializer.Deserialize<List<SpendEntry>>(File.ReadAllText(Path), Json) ?? [] : [];
}

/// <summary>One billed request in the spend ledger.</summary>
public sealed record SpendEntry(DateTimeOffset At, long InputTokens, long OutputTokens, decimal CostUsd);

/// <summary>The one line every run ends with, on the CLI and the Web run page.</summary>
public static class SpendLine
{
    public static string For(decimal spentUsd, Model.OutboundMode mode, bool replayed) =>
        mode == Model.OutboundMode.Offline ? "This investigation cost $0.00: dry-run, nothing was sent."
        : replayed ? "This investigation cost $0.00: replayed from a cassette, nothing was sent."
        : $"This investigation cost {Usd(spentUsd)}.";

    /// <summary>Two decimals from a cent up; four below, so a $0.0089 run doesn't read as $0.01.</summary>
    public static string Usd(decimal v) =>
        v.ToString(v is > 0 and < 0.01m ? "$0.0000" : "$0.00", System.Globalization.CultureInfo.InvariantCulture);
}
