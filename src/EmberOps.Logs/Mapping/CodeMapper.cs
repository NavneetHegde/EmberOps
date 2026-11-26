using System.Text.RegularExpressions;
using EmberOps.Core.Code;
using EmberOps.Core.Logs;
using EmberOps.Logs.Correlation;
using EmberOps.Logs.Parsing;

namespace EmberOps.Logs.Mapping;

/// <summary>
/// Finds the code that most likely wrote a log event, through <see cref="ISymbolLookup"/>. Strategies, most
/// reliable first:
/// <list type="number">
/// <item><b>Stack frame</b> → type + method; the frame's line picks the overload.</item>
/// <item><b>Literal</b>: the template's fixed parts → string literals in the code; the literal's line is the log call.</item>
/// <item><b>Logger</b>: Serilog <c>SourceContext</c> / NLog logger name → type.</item>
/// </list>
/// The result records which strategy matched (<see cref="CodeMatchKind"/>), so the agent knows how much to trust it.
/// </summary>
public sealed class CodeMapper(ISymbolLookup symbols)
{
    /// <summary>An unverified literal must cover at least this share of the template's fixed text.</summary>
    private const double MinUnverifiedCoverage = 0.6;

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex Hole = new(@"\\\{[^}]*\}", RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex Word = new(@"[A-Za-z][A-Za-z']{2,}", RegexOptions.CultureInvariant, Timeout);

    private readonly Dictionary<string, CodeMapping?> _byTemplate = new(StringComparer.Ordinal);

    public CodeMapping? Map(LogEvent e) =>
        ByFrame(e) ?? ByLiteralCached(e) ?? ByLogger(e);

    /// <summary>The innermost frame that resolves to a method in the index: the throw site in our code.</summary>
    private CodeMapping? ByFrame(LogEvent e)
    {
        foreach (var frame in e.Exception?.Frames ?? [])
        {
            var (type, method) = StackTraceParser.SplitMethod(frame.Method);
            if (type.Length == 0)
            {
                continue;
            }

            var candidates = symbols.FindByTypeAndMethod(type, method);
            if (candidates.Count == 0)
            {
                continue;
            }

            // Overloads share a name; the one whose body contains the frame's line is the one that ran.
            var symbol = frame.Line is { } line
                ? candidates.FirstOrDefault(s => s.StartLine <= line && line <= s.EndLine) ?? candidates[0]
                : candidates[0];

            var at = frame.Line ?? symbol.StartLine;
            return new CodeMapping(symbol, at, CodeMatchKind.Frame, $"{frame.Method} line {at}");
        }

        return null;
    }

    // Many events share a template (every "Transaction {n} marked completed"), so map each one once.
    private CodeMapping? ByLiteralCached(LogEvent e)
    {
        var template = e.Template ?? Templatizer.Templatize(e.Message);
        var key = $"{e.Logger}\n{template}";
        if (!_byTemplate.TryGetValue(key, out var mapping))
        {
            _byTemplate[key] = mapping = ByLiteral(e, template);
        }

        return mapping;
    }

    private CodeMapping? ByLiteral(LogEvent e, string template)
    {
        var parts = Templatizer.FixedParts(template);
        if (parts.Count == 0)
        {
            return null;
        }

        var candidates = symbols.FindByLiterals(parts);
        var best = Verified(candidates, e, template);
        if (best is null)
        {
            // A rendered value the templatizer couldn't spot (an enum like "Sale") is glued into a fixed part,
            // so "Connector lookup returned Sale" matches no literal. Retry word by word and let the
            // template check below decide.
            var words = parts.SelectMany(p => Word.Matches(p).Select(m => m.Value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (words.Count > 1)
            {
                best = Verified(symbols.FindByLiterals(words), e, template);
            }
        }

        if (best is null)
        {
            // Nothing matches the whole message (an interpolated string stores its text parts as separate
            // literals). Accept the best partial match only if it covers most of the fixed text.
            var total = parts.Sum(p => p.Length);
            best = candidates
                .Select(c => (Match: c, Covered: parts.Where(p => c.Text.Contains(p, StringComparison.OrdinalIgnoreCase)).Sum(p => p.Length)))
                .Where(c => c.Covered >= total * MinUnverifiedCoverage)
                .OrderByDescending(c => c.Covered)
                .ThenByDescending(c => SameType(c.Match.Symbol, e.Logger))
                .Select(c => c.Match)
                .FirstOrDefault();
        }

        return best is null ? null : new CodeMapping(best.Symbol, best.Line, CodeMatchKind.Literal, best.Text);
    }

    /// <summary>
    /// The candidate whose literal, read as a message template, matches the event: equal to the event's template,
    /// or with each <c>{Hole}</c> matching any text in the rendered message. Prefers the logger's own type.
    /// </summary>
    private static LiteralMatch? Verified(IReadOnlyList<LiteralMatch> candidates, LogEvent e, string template) =>
        candidates
            .Where(c => c.Text == template || TemplateMatches(c.Text, e.Message))
            .OrderByDescending(c => SameType(c.Symbol, e.Logger))
            .ThenByDescending(c => c.PartsMatched)
            .FirstOrDefault();

    private CodeMapping? ByLogger(LogEvent e)
    {
        if (string.IsNullOrWhiteSpace(e.Logger))
        {
            return null;
        }

        var type = symbols.FindType(e.Logger.Replace('+', '.'));
        return type is null ? null : new CodeMapping(type, type.StartLine, CodeMatchKind.Logger, e.Logger);
    }

    internal static bool TemplateMatches(string literal, string message)
    {
        if (!literal.Contains('{'))
        {
            return string.Equals(literal, message, StringComparison.Ordinal);
        }

        var pattern = "^" + Hole.Replace(Regex.Escape(literal), "(.+?)") + "$";
        try
        {
            return Regex.IsMatch(message, pattern, RegexOptions.Singleline | RegexOptions.CultureInvariant, Timeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool SameType(CodeSymbol symbol, string? logger) =>
        logger is not null && string.Equals(symbol.ContainingType, logger.Replace('+', '.'), StringComparison.Ordinal);
}
