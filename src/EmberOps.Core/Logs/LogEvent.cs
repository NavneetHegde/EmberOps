using EmberOps.Core.Evidence;

namespace EmberOps.Core.Logs;

/// <summary>
/// One log entry, normalized from any supported format (Serilog/NLog text, JSON lines, CSV, event log export).
/// Parsers produce these; the timeline builder and the agent only ever see this shape.
/// </summary>
/// <param name="EvidenceId">The uploaded file this event came from.</param>
/// <param name="LineNo">1-based line where the event starts, for citations like <c>E-002:L118</c>.</param>
/// <param name="Timestamp">When the event happened, if the format records it.</param>
/// <param name="Level">Level as written in the log (<c>INFO</c>, <c>WARN</c>, <c>ERROR</c>, event log levels).</param>
/// <param name="Logger">Source, category or class name, if present. Often equals the emitting class.</param>
/// <param name="Message">The rendered message.</param>
/// <param name="Template">The message with values replaced by placeholders, e.g. <c>Refund {n} skipped</c>.</param>
/// <param name="Ids">Correlation IDs found in the event, keyed by kind (<c>transCookie</c>, <c>requestId</c>, ...).</param>
/// <param name="Exception">The attached exception, if any.</param>
public sealed record LogEvent(
    EvidenceId EvidenceId,
    int LineNo,
    DateTimeOffset? Timestamp,
    string Level,
    string? Logger,
    string Message,
    string? Template,
    IReadOnlyDictionary<string, string> Ids,
    ExceptionInfo? Exception)
{
    /// <summary>Citation form used in prompts and reports: <c>E-002:L118</c>.</summary>
    public string Ref => $"{EvidenceId}:L{LineNo}";
}

/// <summary>An exception attached to a log event.</summary>
/// <param name="Type">Full exception type name, e.g. <c>System.InvalidOperationException</c>.</param>
/// <param name="Message">The exception message.</param>
/// <param name="Frames">Stack frames, innermost (where it was thrown) first.</param>
public sealed record ExceptionInfo(
    string Type,
    string Message,
    IReadOnlyList<LogStackFrame> Frames);

/// <summary>One frame of a .NET stack trace.</summary>
/// <remarks>Not named <c>StackFrame</c>, which would clash with <c>System.Diagnostics.StackFrame</c>.</remarks>
/// <param name="Method">Method as printed, normalized to <c>Namespace.Type.Method</c>.</param>
/// <param name="File">Source file, when the trace includes <c>in File.cs:line N</c>.</param>
/// <param name="Line">Line number, when present.</param>
public sealed record LogStackFrame(
    string Method,
    string? File,
    int? Line);
