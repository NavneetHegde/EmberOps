using System.Text.RegularExpressions;

namespace EmberOps.Indexing.Search;

/// <summary>
/// Splits identifiers into lower-case words, so log wording like "transaction lookup" finds <c>TransactionLookup</c>.
/// </summary>
public static partial class NameSplitter
{
    // One word is, in order of preference:
    //   [A-Z]+(?![a-z])  an acronym run not followed by lower case: "HTTP" in HTTPClient (the C starts "Client")
    //   [A-Z]?[a-z]+     a capitalized or lower-case word: "Transaction", "lookup"
    //   \d+              a number: "256" in Sha256
    // Anything else (_, ., <, >) separates words.
    [GeneratedRegex(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+")]
    private static partial Regex Word();

    /// <summary><c>HTTPClient</c> → <c>http client</c>; <c>Sha256Hash</c> → <c>sha 256 hash</c>.</summary>
    public static string Split(string name) =>
        string.Join(' ', Word().Matches(name).Select(m => m.Value.ToLowerInvariant()));
}
