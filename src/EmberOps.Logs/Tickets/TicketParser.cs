using System.Text.Json;
using System.Text.RegularExpressions;
using EmberOps.Core.Tickets;
using EmberOps.Logs.Correlation;

namespace EmberOps.Logs.Tickets;

/// <summary>
/// Pulls <see cref="TicketFacts"/> out of a support ticket: plain text, Markdown, or a JSON object
/// exported from a ticketing tool. Local and deterministic; no model call.
/// </summary>
public static class TicketParser
{
    private const int MaxSymptomLength = 300;

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex TicketIdInText = new(@"\bticket\s*(?:#|no\.?|id:?|number:?|-)?\s*(?<id>[A-Z]{0,10}-?\d{2,})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex TicketIdInFileName = new(@"(?<id>\d{2,})", RegexOptions.CultureInvariant, Timeout);

    // "**Expected:** text", "Expected result: text", "- Actual: text"
    private static readonly Regex Labelled = new(
        @"^\s*(?:[-*]\s+)?[*_]{0,2}(?<label>expected|actual)(?:\s+(?:result|behaviou?r|outcome))?[*_]{0,2}\s*:\s*[*_]{0,2}\s*(?<value>.+?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline, Timeout);

    private static readonly Regex Heading = new(@"^\s*#{1,6}\s+(?<title>.+?)\s*#*\s*$", RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex ListItem = new(@"^\s*(?:\d+[.)]|[-*+])\s+(?<item>.+?)\s*$", RegexOptions.CultureInvariant, Timeout);

    // "**Priority:** High", "Customer: Northwind"
    private static readonly Regex MetadataLine = new(@"^\s*[*_]{0,2}[\w ]{1,30}[*_]{0,2}\s*:[*_]{0,2}\s", RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex SentenceEnd = new(@"(?<=[.!?])\s+", RegexOptions.CultureInvariant, Timeout);

    /// <param name="text">The ticket's content.</param>
    /// <param name="fileName">The ticket's file name, used for the ID when the text has none (<c>ticket-12345.md</c>).</param>
    public static TicketFacts Parse(string text, string? fileName = null)
    {
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith('{') && TryParseJson(trimmed, fileName) is { } facts)
        {
            return facts;
        }

        return ParseText(text, fileName);
    }

    private static TicketFacts ParseText(string text, string? fileName)
    {
        text = text.ReplaceLineEndings("\n");
        var lines = text.Split('\n');

        string? expected = null;
        string? actual = null;
        foreach (Match m in Labelled.Matches(text))
        {
            if (m.Groups["label"].Value.Equals("expected", StringComparison.OrdinalIgnoreCase))
            {
                expected ??= m.Groups["value"].Value;
            }
            else
            {
                actual ??= m.Groups["value"].Value;
            }
        }

        var sections = Sections(lines);
        expected ??= SectionText(sections, "expected");
        actual ??= SectionText(sections, "actual");

        var steps = sections
            .Where(s => s.Title is { } t && (t.Contains("step", StringComparison.OrdinalIgnoreCase) || t.Contains("repro", StringComparison.OrdinalIgnoreCase)))
            .SelectMany(s => s.Lines)
            .Select(l => ListItem.Match(l))
            .Where(m => m.Success)
            .Select(m => m.Groups["item"].Value)
            .ToList();

        var title = sections.Select(s => s.Title).FirstOrDefault(t => t is not null);
        var symptom = Symptom(sections) ?? StripTicketPrefix(title) ?? string.Empty;

        return new TicketFacts(
            TicketId(text, fileName),
            symptom,
            expected,
            actual,
            steps,
            IdExtractor.Extract(text));
    }

    private static TicketFacts? TryParseJson(string json, string? fileName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var description = Field(root, "description", "body", "text", "details");
            var title = Field(root, "title", "summary", "subject");
            var symptom = Field(root, "symptom") ?? FirstSentences(description) ?? title ?? string.Empty;
            var allText = string.Join('\n', Strings(root));

            return new TicketFacts(
                Field(root, "id", "ticketId", "ticket_id", "key", "number") ?? TicketId(allText, fileName),
                symptom,
                Field(root, "expected", "expectedResult", "expected_result", "expectedBehavior"),
                Field(root, "actual", "actualResult", "actual_result", "actualBehavior"),
                Steps(root),
                IdExtractor.Extract(allText));
        }
        catch (JsonException)
        {
            return null; // Starts with '{' but isn't JSON: treat it as text.
        }
    }

    private static string TicketId(string text, string? fileName)
    {
        if (TicketIdInText.Match(text) is { Success: true } m)
        {
            return m.Groups["id"].Value;
        }

        if (fileName is not null && TicketIdInFileName.Match(Path.GetFileNameWithoutExtension(fileName)) is { Success: true } f)
        {
            return f.Groups["id"].Value;
        }

        return "unknown";
    }

    /// <summary>The first paragraph that is prose, not a heading, a list, a <c>Label: value</c> line or Expected/Actual.</summary>
    private static string? Symptom(List<Section> sections)
    {
        foreach (var section in sections)
        {
            if (section.Title is { } t && (t.Contains("step", StringComparison.OrdinalIgnoreCase)
                || t.Contains("expected", StringComparison.OrdinalIgnoreCase) || t.Contains("actual", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            foreach (var paragraph in Paragraphs(section.Lines))
            {
                if (paragraph.All(l => MetadataLine.IsMatch(l) || Labelled.IsMatch(l) || ListItem.IsMatch(l)))
                {
                    continue;
                }

                // "Expected: ..." lines directly under the prose are their own fields, not part of the symptom.
                return FirstSentences(string.Join(' ', paragraph.Where(l => !Labelled.IsMatch(l)).Select(l => l.Trim())));
            }
        }

        return null;
    }

    private static string? FirstSentences(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var sentences = SentenceEnd.Split(text.ReplaceLineEndings(" ").Trim());
        var result = sentences[0];
        if (sentences.Length > 1 && result.Length + sentences[1].Length < MaxSymptomLength / 2)
        {
            result += " " + sentences[1];
        }

        return result.Length <= MaxSymptomLength ? result : result[..MaxSymptomLength].TrimEnd() + "...";
    }

    /// <summary><c>Ticket #12345: Refund marked successful</c> → <c>Refund marked successful</c>.</summary>
    private static string? StripTicketPrefix(string? title)
    {
        if (title is null)
        {
            return null;
        }

        var colon = title.IndexOf(':');
        return colon > 0 && TicketIdInText.IsMatch(title[..colon]) ? title[(colon + 1)..].Trim() : title;
    }

    private static string? SectionText(List<Section> sections, string titleWord)
    {
        var section = sections.FirstOrDefault(s => s.Title?.Contains(titleWord, StringComparison.OrdinalIgnoreCase) == true);
        var paragraph = section is null ? null : Paragraphs(section.Lines).FirstOrDefault();
        return paragraph is null ? null : string.Join(' ', paragraph.Select(l => l.Trim()));
    }

    private static List<Section> Sections(string[] lines)
    {
        var sections = new List<Section> { new(null, []) };
        foreach (var line in lines)
        {
            if (Heading.Match(line) is { Success: true } h)
            {
                sections.Add(new Section(h.Groups["title"].Value, []));
            }
            else
            {
                sections[^1].Lines.Add(line);
            }
        }

        return sections;
    }

    private static IEnumerable<List<string>> Paragraphs(List<string> lines)
    {
        var current = new List<string>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                if (current.Count > 0)
                {
                    yield return current;
                    current = [];
                }
            }
            else
            {
                current.Add(line);
            }
        }

        if (current.Count > 0)
        {
            yield return current;
        }
    }

    private static string? Field(JsonElement root, params string[] names)
    {
        foreach (var p in root.EnumerateObject())
        {
            if (names.Any(n => n.Equals(p.Name, StringComparison.OrdinalIgnoreCase))
                && p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                var value = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }
        }

        return null;
    }

    private static List<string> Steps(JsonElement root)
    {
        foreach (var p in root.EnumerateObject())
        {
            if (!new[] { "steps", "reproSteps", "repro_steps", "stepsToReproduce" }.Any(n => n.Equals(p.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (p.Value.ValueKind == JsonValueKind.Array)
            {
                return p.Value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();
            }

            if (p.Value.ValueKind == JsonValueKind.String)
            {
                return p.Value.GetString()!.ReplaceLineEndings("\n").Split('\n')
                    .Select(l => ListItem.Match(l) is { Success: true } m ? m.Groups["item"].Value : l.Trim())
                    .Where(l => l.Length > 0)
                    .ToList();
            }
        }

        return [];
    }

    /// <summary>Every string value in the JSON, at any depth, so IDs in comments or custom fields are found too.</summary>
    private static IEnumerable<string> Strings(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                yield return e.GetString()!;
                break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    // "transCookie": "ab12" as a field: render it as key=value so the keyed patterns find it.
                    if (p.Value.ValueKind == JsonValueKind.String && IdExtractor.KindForProperty(p.Name) is not null)
                    {
                        yield return $"{p.Name}={p.Value.GetString()}";
                    }

                    foreach (var s in Strings(p.Value))
                    {
                        yield return s;
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                {
                    foreach (var s in Strings(item))
                    {
                        yield return s;
                    }
                }

                break;
        }
    }

    private sealed record Section(string? Title, List<string> Lines);
}
