namespace EmberOps.Logs;

/// <summary>Normalizes the many spellings of log levels (<c>INF</c>, <c>Information</c>, <c>Warning</c>, ...).</summary>
public static class LogLevels
{
    public const string Trace = "TRACE";
    public const string Debug = "DEBUG";
    public const string Info = "INFO";
    public const string Warn = "WARN";
    public const string Error = "ERROR";
    public const string Fatal = "FATAL";

    /// <summary>
    /// Maps Serilog (<c>INF</c>, <c>Information</c>), NLog, log4net and MEL level names to
    /// TRACE, DEBUG, INFO, WARN, ERROR or FATAL. Unknown levels are upper-cased and kept.
    /// </summary>
    public static string Normalize(string? level) => level?.Trim().ToUpperInvariant() switch
    {
        null or "" => Info,
        "VRB" or "VERBOSE" or "TRC" or "TRACE" => Trace,
        "DBG" or "DEBUG" => Debug,
        "INF" or "INFO" or "INFORMATION" or "INFORMATIONAL" => Info,
        "WRN" or "WARN" or "WARNING" => Warn,
        "ERR" or "ERROR" or "FAIL" => Error,
        "FTL" or "FATAL" or "CRIT" or "CRITICAL" => Fatal,
        var other => other,
    };

    /// <summary>True for WARN, ERROR and FATAL: the levels that score +3.</summary>
    public static bool IsWarningOrWorse(string level) => level is Warn or Error or Fatal;
}
