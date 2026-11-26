using System.Text.RegularExpressions;
using EmberOps.Core.Evidence;
using EmberOps.Core.Logs;
using EmberOps.Core.Tickets;

namespace EmberOps.Logs.Timelines;

/// <summary>
/// Scores how relevant an event is to the ticket, so the timeline cap keeps the right 60.
/// </summary>
/// <remarks>
/// Scores, from the guide: shares an ID with the ticket +5, WARN/ERROR +3, has an exception +3,
/// template rare in its file +2, contains a ticket keyword +1. Each event also gets the list of reasons,
/// so the agent can see why it was kept.
/// </remarks>
public sealed class RelevanceScorer
{
    public const int IdMatch = 5;
    public const int WarnOrError = 3;
    public const int HasException = 3;
    public const int RareTemplate = 2;
    public const int Keyword = 1;

    /// <summary>A template seen this many times or fewer in its file counts as rare.</summary>
    public const int RareMaxCount = 3;

    private const int StemLength = 6;

    private static readonly Regex Word = new(@"[A-Za-z]{4,}", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "after", "also", "been", "before", "because", "but", "could", "does", "from", "have", "into", "just",
        "never", "nothing", "only", "said", "says", "should", "show", "shows", "some", "still", "than", "that", "their",
        "them", "then", "there", "they", "this", "very", "were", "what", "when", "which", "while", "will", "with",
        "would", "your", "customer",
    };

    private readonly Dictionary<(EvidenceId, string), int> _templateCounts = [];
    private readonly IReadOnlyList<string> _keywords;

    /// <param name="allEvents">Every parsed event, for counting how common each template is per file.</param>
    /// <param name="ticket">Supplies the keywords. Null means no keyword bonus.</param>
    public RelevanceScorer(IEnumerable<LogEvent> allEvents, TicketFacts? ticket)
    {
        foreach (var e in allEvents)
        {
            var key = (e.EvidenceId, e.Template ?? e.Message);
            _templateCounts[key] = _templateCounts.GetValueOrDefault(key) + 1;
        }

        _keywords = ticket is null ? [] : Keywords(string.Join(' ', ticket.Symptom, ticket.Expected, ticket.Actual));
    }

    /// <summary>The ticket keywords, stemmed to their first six letters (<c>processed</c> → <c>proces</c>).</summary>
    public IReadOnlyList<string> TicketKeywords => _keywords;

    /// <param name="idValues">The IDs the timeline joined on (seeds and the IDs found through them).</param>
    public (int Score, IReadOnlyList<string> Reasons) Score(LogEvent e, IReadOnlySet<string> idValues)
    {
        var score = 0;
        var reasons = new List<string>();

        if (e.Ids.FirstOrDefault(id => idValues.Contains(id.Value)) is { Key: not null } shared)
        {
            score += IdMatch;
            reasons.Add($"id +{IdMatch} ({shared.Key}={shared.Value})");
        }

        if (LogLevels.IsWarningOrWorse(e.Level))
        {
            score += WarnOrError;
            reasons.Add($"{e.Level.ToLowerInvariant()} +{WarnOrError}");
        }

        if (e.Exception is not null)
        {
            score += HasException;
            reasons.Add($"exception +{HasException}");
        }

        if (_templateCounts.GetValueOrDefault((e.EvidenceId, e.Template ?? e.Message)) is > 0 and <= RareMaxCount)
        {
            score += RareTemplate;
            reasons.Add($"rare +{RareTemplate}");
        }

        if (_keywords.Count > 0)
        {
            var words = Keywords(e.Message);
            if (_keywords.FirstOrDefault(k => words.Contains(k)) is { } hit)
            {
                score += Keyword;
                reasons.Add($"keyword +{Keyword} ({hit})");
            }
        }

        return (score, reasons);
    }

    private static List<string> Keywords(string text) =>
        Word.Matches(text)
            .Select(m => m.Value.ToLowerInvariant())
            .Where(w => !StopWords.Contains(w))
            .Select(w => w.Length > StemLength ? w[..StemLength] : w)
            .Distinct()
            .ToList();
}
