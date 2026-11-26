using System.Text;
using System.Text.RegularExpressions;

namespace EmberOps.Redaction;

/// <summary>
/// Glob patterns for files whose content must never reach a prompt: <c>**/Secrets/**</c>, <c>*.pfx</c>,
/// <c>appsettings.Production.json</c>. A pattern without a <c>/</c> matches the file name in any folder.
/// </summary>
public sealed class PathDenyList
{
    public static IReadOnlyList<string> DefaultPatterns { get; } =
    [
        "**/Secrets/**", "*.pfx", "*.p12", "*.pem", "*.key", "*.snk", "appsettings.Production.json", "**/.env", "*.env",
    ];

    private readonly List<(string Pattern, Regex Regex)> _patterns;

    public PathDenyList(IEnumerable<string>? patterns = null) =>
        _patterns = (patterns ?? DefaultPatterns).Select(p => (p, ToRegex(p))).ToList();

    public IEnumerable<string> Patterns => _patterns.Select(p => p.Pattern);

    /// <summary>The first pattern that matches <paramref name="path"/>, or null when it may be sent.</summary>
    public string? Match(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        foreach (var (pattern, regex) in _patterns)
        {
            if (regex.IsMatch(pattern.Contains('/') ? normalized : name)
                || (pattern.Contains('/') && regex.IsMatch("/" + normalized)))
            {
                return pattern;
            }
        }

        return null;
    }

    public bool IsDenied(string path) => Match(path) is not null;

    /// <summary><c>**</c> → any folders, <c>*</c> → anything but <c>/</c>, <c>?</c> → one character. Case-insensitive.</summary>
    private static Regex ToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                i++;
                if (i + 1 < glob.Length && glob[i + 1] == '/')
                {
                    i++;
                    sb.Append("(?:.*/)?"); // "**/" is zero or more whole folders: "**/Secrets" doesn't match "MySecrets"
                }
                else
                {
                    sb.Append(".*");
                }
            }
            else if (c == '*')
            {
                sb.Append("[^/]*");
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
