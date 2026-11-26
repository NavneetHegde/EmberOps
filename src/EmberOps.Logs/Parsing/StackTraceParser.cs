using System.Globalization;
using System.Text.RegularExpressions;
using EmberOps.Core.Logs;

namespace EmberOps.Logs.Parsing;

/// <summary>
/// Parses .NET exception text (<c>Exception.ToString()</c>) into an <see cref="ExceptionInfo"/>.
/// The other parsers call it with an event's continuation lines.
/// </summary>
public static class StackTraceParser
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    // "   at Payments.RetryPolicy.ExecuteAsync(Func`1 operation, CancellationToken ct) in C:\src\RetryPolicy.cs:line 42"
    private static readonly Regex Frame = new(
        @"^\s*at\s+(?<method>[^(\s]+)\((?<args>.*?)\)(?:\s+in\s+(?<file>.+?):line\s+(?<line>\d+))?\s*$",
        RegexOptions.CultureInvariant, Timeout);

    // "System.TimeoutException: The operation has timed out." or " ---> System.Net.Sockets.SocketException (10061): Connection refused"
    private static readonly Regex Header = new(
        @"^\s*(?:--->\s*)?(?<type>[A-Za-z_][\w.`+]*(?:Exception|Error|Fault)[\w`]*)(?:\s*\(0x[0-9A-Fa-f]+\)|\s*\(\d+\))?(?::\s?(?<msg>.*))?$",
        RegexOptions.CultureInvariant, Timeout);

    // "<ProcessAsync>d__4", "<RefreshAsync>b__0", "<ProcessAsync>g__Local|3_0": the name between < and >.
    private static readonly Regex Generated = new(@"^<(?<name>[^>]*)>", RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex GenericArgs = new(@"\[[^\]]*\]$", RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex Arity = new(@"`\d+", RegexOptions.CultureInvariant, Timeout);

    /// <summary>
    /// The exception in <paramref name="lines"/>, or null when they hold neither an exception header nor a frame.
    /// Frames come in printed order: the innermost exception's throw point first.
    /// </summary>
    public static ExceptionInfo? Parse(IReadOnlyList<string> lines)
    {
        string? type = null;
        string? message = null;
        var frames = new List<LogStackFrame>();

        foreach (var line in lines)
        {
            if (ParseFrame(line) is { } frame)
            {
                frames.Add(frame);
            }
            else if (type is null && Header.Match(line) is { Success: true } h)
            {
                type = h.Groups["type"].Value;
                message = h.Groups["msg"].Value.Trim();
            }
        }

        if (type is null && frames.Count == 0)
        {
            return null;
        }

        return new ExceptionInfo(type ?? "Unknown", message ?? string.Empty, frames);
    }

    /// <summary>Convenience overload for a whole exception string (Serilog JSON <c>@x</c>).</summary>
    public static ExceptionInfo? Parse(string text) => Parse(text.ReplaceLineEndings("\n").Split('\n'));

    /// <summary>One <c>at ...</c> line as a frame with a normalized method name, or null if it isn't one.</summary>
    public static LogStackFrame? ParseFrame(string line)
    {
        var m = Frame.Match(line);
        if (!m.Success)
        {
            return null;
        }

        int? lineNo = m.Groups["line"].Success
            ? int.Parse(m.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture)
            : null;
        var file = m.Groups["file"].Success ? m.Groups["file"].Value : null;
        return new LogStackFrame(NormalizeMethod(m.Groups["method"].Value), file, lineNo);
    }

    /// <summary>
    /// Undoes compiler-generated names so a frame matches the method as written in source:
    /// <list type="bullet">
    /// <item><c>Payments.RefundProcessor.&lt;ProcessAsync&gt;d__4.MoveNext</c> → <c>Payments.RefundProcessor.ProcessAsync</c> (async/iterator state machine)</item>
    /// <item><c>Payments.Cache.&lt;&gt;c__DisplayClass6_0.&lt;RefreshAsync&gt;b__0</c> → <c>Payments.Cache.RefreshAsync</c> (lambda)</item>
    /// <item><c>Outer+Inner.Run</c> → <c>Outer.Inner.Run</c>; <c>List`1.Add</c> → <c>List.Add</c>; <c>Run[T]</c> → <c>Run</c></item>
    /// </list>
    /// </summary>
    public static string NormalizeMethod(string method)
    {
        method = GenericArgs.Replace(method.Trim(), "");
        method = Arity.Replace(method, "").Replace('+', '.');

        // Constructors print as "Type..ctor": nothing compiler-generated to undo, and splitting on '.' would break them.
        if (method.EndsWith("..ctor", StringComparison.Ordinal) || method.EndsWith("..cctor", StringComparison.Ordinal))
        {
            return method;
        }

        var segments = method.Split('.');
        var firstGenerated = Array.FindIndex(segments, s => s.StartsWith('<'));
        if (firstGenerated < 0)
        {
            return method;
        }

        var type = string.Join('.', segments[..firstGenerated]);
        var name = segments[firstGenerated..]
            .Select(s => Generated.Match(s))
            .Where(g => g.Success && g.Groups["name"].Length > 0)
            .Select(g => g.Groups["name"].Value)
            .FirstOrDefault();

        // "<>c.<Main>b__0_0" has a name; a bare "<>c__DisplayClass.MoveNext" doesn't, so keep the last segment.
        name ??= segments[^1];
        return type.Length == 0 ? name : $"{type}.{name}";
    }

    /// <summary>Splits a normalized method into type and simple name: <c>Payments.X.Run</c> → (<c>Payments.X</c>, <c>Run</c>).</summary>
    public static (string Type, string Method) SplitMethod(string normalized)
    {
        foreach (var ctor in new[] { "..ctor", "..cctor" })
        {
            if (normalized.EndsWith(ctor, StringComparison.Ordinal))
            {
                return (normalized[..^ctor.Length], ctor[1..]);
            }
        }

        var dot = normalized.LastIndexOf('.');
        return dot < 0 ? (string.Empty, normalized) : (normalized[..dot], normalized[(dot + 1)..]);
    }
}
