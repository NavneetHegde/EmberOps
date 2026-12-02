using System.Globalization;
using System.Text.RegularExpressions;

namespace EmberOps.Reports;

/// <summary>
/// What the validator needs to know about the case and the repository. Implemented in <c>EmberOps.Agent</c>
/// from the case file and the code index, so this project depends on neither.
/// </summary>
public interface ICitationSource
{
    /// <summary>True when the evidence item (<c>E-002</c>) exists.</summary>
    bool EvidenceExists(string evidenceId);

    /// <summary>Lines in the evidence item's file, or null when it has none to cite (a typed answer kept in memory).</summary>
    int? EvidenceLineCount(string evidenceId);

    /// <summary>
    /// Lines in a repository file, or null when the file isn't part of the repository. <paramref name="resolved"/> is the
    /// file's full repo-relative path, for a short ref like <c>RefundProcessor.cs:40</c>.
    /// </summary>
    int? CodeFileLineCount(string path, out string? resolved);
}

/// <summary>A citation that doesn't hold up, and why.</summary>
public sealed record CitationProblem(string Ref, string Problem);

/// <summary>A reference split into its parts: <c>E-002:L118-121</c> or <c>src/x.cs:88-104</c>.</summary>
/// <param name="Target">The evidence ID (upper case) or the file path, as written.</param>
/// <param name="Start">First cited line, or null when the ref names the whole item or file.</param>
/// <param name="End">Last cited line; equal to <paramref name="Start"/> for one line.</param>
public sealed record ParsedRef(bool IsEvidence, string Target, int? Start, int? End);

/// <summary>
/// Checks every reference in a report before it's rendered, so the report can't point at a file, line or log event
/// that doesn't exist. Problems go back to the model once as a tool error; after that they're marked ⚠️.
/// </summary>
public sealed partial class CitationValidator(ICitationSource source)
{
    public IReadOnlyList<CitationProblem> Validate(InvestigationReport report)
    {
        var problems = new List<CitationProblem>();
        foreach (var e in report.Evidence)
        {
            if (Check(e.Ref) is { } p)
            {
                problems.Add(p);
            }
        }

        foreach (var f in report.FilesToChange)
        {
            if (source.CodeFileLineCount(f.Path, out _) is null)
            {
                problems.Add(new CitationProblem(f.Path, "is not a file in the repository"));
            }
        }

        return problems;
    }

    /// <summary>Null when the reference is valid.</summary>
    public CitationProblem? Check(string reference)
    {
        var r = reference.Trim();

        if (EvidenceRef().Match(r) is { Success: true } e)
        {
            var id = e.Groups["id"].Value.ToUpperInvariant();
            if (!source.EvidenceExists(id))
            {
                return new CitationProblem(reference, $"evidence {id} does not exist");
            }

            if (!e.Groups["start"].Success)
            {
                return null;
            }

            var lines = source.EvidenceLineCount(id);
            return lines is null
                ? new CitationProblem(reference, $"{id} has no lines to cite; cite {id} without a line")
                : RangeProblem(reference, e, lines.Value, id);
        }

        if (CodeRef().Match(r) is { Success: true } c)
        {
            var path = c.Groups["path"].Value;
            var lines = source.CodeFileLineCount(path, out var resolved);
            if (lines is null)
            {
                return new CitationProblem(reference, $"{path} is not a file in the repository");
            }

            return c.Groups["start"].Success ? RangeProblem(reference, c, lines.Value, resolved ?? path) : null;
        }

        return new CitationProblem(reference, "is not a reference: use E-002:L118, src/File.cs:40-52 or E-009");
    }

    /// <summary>The parts of a reference, or null when it isn't one. Doesn't check that the target exists.</summary>
    public static ParsedRef? Parse(string reference)
    {
        var r = reference.Trim();
        var (m, isEvidence) = EvidenceRef().Match(r) is { Success: true } e ? (e, true)
            : CodeRef().Match(r) is { Success: true } c ? (c, false)
            : (null, false);
        if (m is null)
        {
            return null;
        }

        var target = isEvidence ? m.Groups["id"].Value.ToUpperInvariant() : m.Groups["path"].Value;
        if (!m.Groups["start"].Success)
        {
            return new ParsedRef(isEvidence, target, null, null);
        }

        var start = int.Parse(m.Groups["start"].Value, CultureInfo.InvariantCulture);
        var end = m.Groups["end"].Success ? int.Parse(m.Groups["end"].Value, CultureInfo.InvariantCulture) : start;
        return new ParsedRef(isEvidence, target, start, end);
    }

    private static CitationProblem? RangeProblem(string reference, Match m, int lineCount, string what)
    {
        var start = int.Parse(m.Groups["start"].Value, CultureInfo.InvariantCulture);
        var end = m.Groups["end"].Success ? int.Parse(m.Groups["end"].Value, CultureInfo.InvariantCulture) : start;
        if (start < 1 || end < start)
        {
            return new CitationProblem(reference, "the line range is empty or reversed");
        }

        return end > lineCount
            ? new CitationProblem(reference, $"{what} has only {lineCount} lines")
            : null;
    }

    // E-002, E-002:L118, E-002:L118-L121, E-002:L118-121
    [GeneratedRegex(@"^(?<id>E-\d+)(?::L(?<start>\d+)(?:-L?(?<end>\d+))?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EvidenceRef();

    // src/Payments/TransactionLookup.cs:88-104, RefundProcessor.cs:40, appsettings.json
    [GeneratedRegex(@"^(?<path>[^\s:]+\.[A-Za-z0-9]+)(?::(?<start>\d+)(?:-(?<end>\d+))?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeRef();
}
