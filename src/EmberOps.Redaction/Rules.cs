using System.Text.RegularExpressions;

namespace EmberOps.Redaction;

/// <summary>One kind of sensitive text and what replaces it.</summary>
public interface IRedactionRule
{
    /// <summary>Short name used in redaction counts and the audit log: <c>connstr</c>, <c>token</c>, <c>pan</c>...</summary>
    string Name { get; }

    /// <summary>
    /// Text every replacement starts with, e.g. <c>[REDACTED:connstr]</c> or <c>[EMAIL:</c>.
    /// <see cref="Redactor"/> counts matches by counting this marker before and after.
    /// </summary>
    string Marker { get; }

    string Apply(string text, PseudonymMap map);
}

/// <summary>Key names whose values are secrets. Shared with the indexer's config table.</summary>
public static partial class SecretKeys
{
    /// <summary>
    /// Matches <c>Password</c>, <c>ClientSecret</c>, <c>ApiKey</c>, <c>AccessToken</c>, <c>ConnectionStrings:Payments</c>...
    /// Deliberately not plain <c>key</c>: that would hide harmless settings like <c>CacheKeyPrefix</c>.
    /// </summary>
    public const string Pattern = @"password|passwd|pwd|secret|api[-_]?key|access[-_]?key|private[-_]?key|token|credential|connectionstring";

    [GeneratedRegex(Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex Regex();

    public static bool IsSecret(string key) => Regex().IsMatch(key);
}

/// <summary>Connection strings with a password or account key → <c>[REDACTED:connstr]</c>. Runs first.</summary>
public sealed partial class ConnectionStringRule : IRedactionRule
{
    public string Name => "connstr";

    public string Marker => "[REDACTED:connstr]";

    public string Apply(string text, PseudonymMap map) =>
        ConnectionString().Replace(text, m => HasCredential().IsMatch(m.Value) ? Marker : m.Value);

    // "Server=...;Database=...;User Id=...;Password=...;..." as key=value pairs joined by ';'.
    // Starts at a server-ish key, so "Password=" alone is left for the config rule.
    [GeneratedRegex(@"\b(?:Server|Data Source|Host|Endpoint|AccountName|Address)\s*=[^;""'\r\n]*(?:;\s*[A-Za-z][A-Za-z ]{0,30}\s*=[^;""'\r\n]*)*;?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionString();

    [GeneratedRegex(@"\b(?:password|pwd|accountkey|sharedaccesskey)\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HasCredential();
}

/// <summary>API keys and tokens: <c>sk-…</c>, <c>AKIA…</c>, JWTs, <c>Bearer …</c> → <c>[REDACTED:token]</c>.</summary>
public sealed partial class TokenRule : IRedactionRule
{
    public string Name => "token";

    public string Marker => "[REDACTED:token]";

    public string Apply(string text, PseudonymMap map)
    {
        text = Bearer().Replace(text, m => m.Groups["scheme"].Value + Marker);
        return Token().Replace(text, Marker);
    }

    [GeneratedRegex(@"(?<scheme>\bBearer\s+)[A-Za-z0-9\-._~+/]{10,}=*", RegexOptions.CultureInvariant)]
    private static partial Regex Bearer();

    // sk- keys need 16+ characters after the prefix, so "sk-ip" or "skeleton" never match.
    [GeneratedRegex(@"\bsk-[A-Za-z0-9_\-]{16,}|\bAKIA[0-9A-Z]{16}\b|\beyJ[A-Za-z0-9_\-]{5,}\.eyJ[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]{5,}",
        RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}

/// <summary>
/// Values of secret-named keys in config-like text: <c>"Password": "x"</c>, <c>ApiKey=x</c> → <c>[REDACTED:config]</c>.
/// </summary>
public sealed partial class ConfigSecretRule : IRedactionRule
{
    public string Name => "config";

    public string Marker => "[REDACTED:config]";

    public string Apply(string text, PseudonymMap map)
    {
        text = JsonPair().Replace(text, m => m.Value.Contains(Marker, StringComparison.Ordinal) ? m.Value : $"{m.Groups["key"].Value}\"{Marker}\"");
        return KeyValue().Replace(text, m => LooksLikeCode(text, m) ? m.Value : m.Groups["key"].Value + Marker);
    }

    // "CancellationToken cancellationToken = default" and "var token = GetToken();" are code, not secrets.
    // Over-redacting them would make get_method output harder for the model to read.
    private static bool LooksLikeCode(string text, Match m)
    {
        var value = m.Groups["value"].Value;
        var end = m.Index + m.Length;
        return value.StartsWith('[')
            || value is "default" or "null" or "true" or "false" or "new" or "string.Empty"
            || (end < text.Length && text[end] == '(')
            || value.Contains('(');
    }

    // "ClientSecret": "abc"  (the key may be a flattened path like "Auth:ClientSecret")
    [GeneratedRegex($@"(?<key>""[^""\r\n]*(?:{SecretKeys.Pattern})[^""\r\n]*""\s*:\s*)""(?<value>[^""\r\n]*)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonPair();

    // ApiKey=abc, Auth:ClientSecret = abc   (value up to whitespace, ; , or quote)
    [GeneratedRegex($@"(?<key>\b[\w:.\-]*(?:{SecretKeys.Pattern})[\w:.\-]*\s*[=:]\s*)(?<value>[^\s;,""'{{}}]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValue();
}

/// <summary>Card numbers: 13–19 digits that pass the Luhn check → <c>[PAN:****1234]</c>.</summary>
public sealed partial class CardNumberRule : IRedactionRule
{
    public string Name => "pan";

    public string Marker => "[PAN:";

    public string Apply(string text, PseudonymMap map) =>
        Candidate().Replace(text, m =>
        {
            var digits = new string(m.Value.Where(char.IsAsciiDigit).ToArray());
            return digits.Length is >= 13 and <= 19 && Luhn(digits) ? $"[PAN:****{digits[^4..]}]" : m.Value;
        });

    /// <summary>The Luhn checksum every real card number passes; a random 16-digit order number fails it 9 times in 10.</summary>
    public static bool Luhn(string digits)
    {
        var sum = 0;
        var doubleIt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (doubleIt)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            doubleIt = !doubleIt;
        }

        return sum % 10 == 0;
    }

    // Digits with optional single spaces or dashes between them ("4111 1111 1111 1111"), not part of a longer number.
    [GeneratedRegex(@"(?<![\d\-])\d(?:[ \-]?\d){12,18}(?![\d\-])", RegexOptions.CultureInvariant)]
    private static partial Regex Candidate();
}

/// <summary>Email addresses → <c>[EMAIL:n]</c>, the same address always getting the same number.</summary>
public sealed partial class EmailRule : IRedactionRule
{
    public string Name => "email";

    public string Marker => "[EMAIL:";

    public string Apply(string text, PseudonymMap map) =>
        Email().Replace(text, m => map.Get("EMAIL", m.Value));

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Email();
}

/// <summary>Phone numbers → <c>[PHONE:n]</c>. Needs separators or a <c>+</c>, so plain IDs and timestamps don't match.</summary>
public sealed partial class PhoneRule : IRedactionRule
{
    public string Name => "phone";

    public string Marker => "[PHONE:";

    public string Apply(string text, PseudonymMap map) =>
        Phone().Replace(text, m => map.Get("PHONE", m.Value));

    // +1 425 555 0142, (425) 555-0142, 425-555-0142, +44 20 7946 0958. Not 2026-11-20, 10.32.14 or 192.168.1.10.
    [GeneratedRegex(@"(?<![\w+.\-])(?:\+\d{1,3}[ .\-]?)?(?:\(\d{2,4}\)|\d{2,4})[ .\-]\d{3,4}[ .\-]\d{3,4}(?!\w|[.\-]\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Phone();
}
