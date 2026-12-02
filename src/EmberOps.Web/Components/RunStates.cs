using System.Globalization;
using EmberOps.Agent.Model;
using EmberOps.Web.Services;

namespace EmberOps.Web.Components;

/// <summary>Display text for the pages. Formatting only.</summary>
public static class RunStates
{
    public static string Label(RunState state) => state switch
    {
        RunState.Preparing => "Preparing",
        RunState.Running => "Investigating",
        RunState.WaitingForYou => "Waiting for you",
        RunState.Finished => "Finished",
        RunState.ForceConcluded => "Stopped early",
        RunState.Paused => "Paused",
        RunState.Failed => "Failed",
        RunState.Cancelled => "Cancelled",
        _ => state.ToString(),
    };

    public static string PillClass(RunState state) => state switch
    {
        RunState.WaitingForYou => "pill pill-accent",
        RunState.Finished => "pill pill-ok",
        RunState.Failed => "pill pill-danger",
        _ => "pill",
    };

    public static string Mode(OutboundMode mode) => mode switch
    {
        OutboundMode.Auto => "Auto (redact and send)",
        OutboundMode.Review => "Review each payload",
        OutboundMode.Offline => "Offline (dry run)",
        _ => mode.ToString(),
    };

    public static string Usd(decimal v) => v.ToString(v < 0.1m ? "$0.000" : "$0.00", CultureInfo.InvariantCulture);

    public static string Tokens(long n) => n switch
    {
        >= 1_000_000 => (n / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (n / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "K",
        _ => n.ToString(CultureInfo.InvariantCulture),
    };

    public static bool IsLoud(string level) =>
        level.ToUpperInvariant() is "WARN" or "WARNING" or "WRN" or "ERROR" or "ERR" or "EROR" or "FATAL" or "FTL" or "CRITICAL" or "CRIT";
}
