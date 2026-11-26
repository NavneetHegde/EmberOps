namespace EmberOps.Redaction;

/// <summary>The redacted text and how many replacements each rule made.</summary>
public sealed record RedactionResult(string Text, IReadOnlyDictionary<string, int> Counts)
{
    public int Total => Counts.Values.Sum();
}

/// <summary>
/// Runs every redaction rule over a piece of text, in a fixed order:
/// connection strings, tokens, config secrets, card numbers, emails, phone numbers.
/// </summary>
/// <remarks>
/// Order matters. Connection strings go first, so the <c>Password=</c> inside one is removed with the rest of the
/// string instead of leaving <c>Server=…;Password=[REDACTED:config]</c> with the server name exposed.
/// Card numbers go before phone numbers, so a spaced card number isn't half-eaten as a phone.
/// </remarks>
public sealed class Redactor(PseudonymMap map, IReadOnlyList<IRedactionRule>? rules = null)
{
    public static IReadOnlyList<IRedactionRule> DefaultRules { get; } =
    [
        new ConnectionStringRule(),
        new TokenRule(),
        new ConfigSecretRule(),
        new CardNumberRule(),
        new EmailRule(),
        new PhoneRule(),
    ];

    public IReadOnlyList<IRedactionRule> Rules { get; } = rules ?? DefaultRules;

    public PseudonymMap Map { get; } = map;

    public RedactionResult Redact(string text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var rule in Rules)
        {
            var before = CountOf(text, rule.Marker);
            text = rule.Apply(text, Map);
            var made = CountOf(text, rule.Marker) - before;
            if (made > 0)
            {
                counts[rule.Name] = counts.GetValueOrDefault(rule.Name) + made;
            }
        }

        return new RedactionResult(text, counts);
    }

    private static int CountOf(string text, string marker)
    {
        var n = 0;
        for (var at = text.IndexOf(marker, StringComparison.Ordinal); at >= 0; at = text.IndexOf(marker, at + marker.Length, StringComparison.Ordinal))
        {
            n++;
        }

        return n;
    }
}
