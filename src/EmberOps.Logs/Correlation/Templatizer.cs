using System.Text;
using System.Text.RegularExpressions;

namespace EmberOps.Logs.Correlation;

/// <summary>
/// Turns a rendered message into a template by replacing values with placeholders, so
/// <c>Refund 8812 skipped</c> and <c>Refund 9931 skipped</c> count as the same event.
/// </summary>
/// <remarks>
/// IDs are replaced first, from <see cref="IdExtractor"/>'s spans. Doing numbers first would turn
/// <c>ORD-48213</c> into <c>ORD-{n}</c>: the ID would be lost, and every order's events would still look
/// like one template only by accident.
/// </remarks>
public static class Templatizer
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    // Single quotes only when not inside a word, so the apostrophes in "customer's" and "isn't" don't pair up.
    private static readonly Regex Quoted = new("""
        "[^"]*"|(?<!\w)'[^']*'(?!\w)
        """, RegexOptions.CultureInvariant, Timeout);

    // Money: two decimals, optionally with a currency sign. Not preceded by a letter, digit or dot.
    private static readonly Regex Amount = new(@"(?<![\w.])[$€£]?\d+\.\d{2}(?![\w.]|\.\d)", RegexOptions.CultureInvariant, Timeout);

    // Any other number not glued to a preceding letter: "6.2ms" → "{n}ms", but "e1fe" and "v2" stay.
    private static readonly Regex Number = new(@"(?<![A-Za-z_\d])\d+(?:\.\d+)?", RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex Hole = new(@"\{[^{}]*\}", RegexOptions.CultureInvariant, Timeout);

    /// <summary>
    /// The template for <paramref name="message"/>. IDs become <c>{id}</c> (GUIDs <c>{guid}</c>), then
    /// quoted strings <c>{str}</c>, amounts <c>{amount}</c> and numbers <c>{n}</c>.
    /// </summary>
    /// <param name="knownIds">
    /// Extra ID values to replace wherever they appear, e.g. structured properties that were rendered
    /// into the message without a <c>key=</c> prefix.
    /// </param>
    public static string Templatize(string message, IEnumerable<string>? knownIds = null)
    {
        var spans = IdExtractor.Find(message)
            .Select(m => (m.Index, m.Length, Placeholder: m.Kind == IdKinds.Guid ? "{guid}" : "{id}"))
            .ToList();

        foreach (var id in knownIds ?? [])
        {
            if (id.Length < 3)
            {
                continue; // "42" would also hit unrelated numbers; the {n} rule handles those.
            }

            for (var at = message.IndexOf(id, StringComparison.Ordinal); at >= 0; at = message.IndexOf(id, at + id.Length, StringComparison.Ordinal))
            {
                if (IsWholeToken(message, at, id.Length) && !spans.Any(s => at < s.Index + s.Length && s.Index < at + id.Length))
                {
                    spans.Add((at, id.Length, "{id}"));
                }
            }
        }

        spans.Sort((a, b) => a.Index.CompareTo(b.Index));

        var sb = new StringBuilder(message.Length);
        var pos = 0;
        foreach (var (index, length, placeholder) in spans)
        {
            sb.Append(ReplaceValues(message[pos..index]));
            sb.Append(placeholder);
            pos = index + length;
        }

        sb.Append(ReplaceValues(message[pos..]));
        return sb.ToString();
    }

    /// <summary>
    /// The constant text between placeholders, e.g. <c>Refund operation skipped for {OrderId}</c> →
    /// <c>["Refund operation skipped for"]</c>. Parts shorter than three characters or without a letter are dropped.
    /// </summary>
    public static IReadOnlyList<string> FixedParts(string template) =>
        Hole.Split(template)
            .Select(p => p.Trim())
            .Where(p => p.Length >= 3 && p.Any(char.IsLetter))
            .ToList();

    private static string ReplaceValues(string text)
    {
        if (text.Length == 0)
        {
            return text;
        }

        text = Quoted.Replace(text, "{str}");
        text = Amount.Replace(text, "{amount}");
        return Number.Replace(text, "{n}");
    }

    private static bool IsWholeToken(string text, int index, int length)
    {
        var before = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
        var after = index + length >= text.Length || !char.IsLetterOrDigit(text[index + length]);
        return before && after;
    }
}
