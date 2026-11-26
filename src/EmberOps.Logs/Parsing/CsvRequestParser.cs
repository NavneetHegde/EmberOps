using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EmberOps.Core.Evidence;
using EmberOps.Core.Logs;
using EmberOps.Logs.Correlation;

namespace EmberOps.Logs.Parsing;

/// <summary>
/// Request or transaction logs exported as CSV/TSV with a header row:
/// <c>timestamp,requestId,orderId,transCookie,endpoint,status,durationMs</c>.
/// Columns whose names look like IDs go into <c>Ids</c>; the rest make up the message.
/// </summary>
public sealed class CsvRequestParser : ILogParser
{
    private static readonly Regex HeaderCell = new(@"^[A-Za-z_@][\w .@-]*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly string[] TimeColumns = ["timestamp", "time", "@t", "datetime", "date", "startTime", "start"];
    private static readonly string[] LevelColumns = ["level", "severity"];
    private static readonly string[] MessageColumns = ["message", "msg"];
    private static readonly string[] StatusColumns = ["status", "statusCode", "httpStatus"];

    public string Name => "csv";

    public bool CanParse(IReadOnlyList<string> firstLines)
    {
        var lines = firstLines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (lines.Count == 0)
        {
            return false;
        }

        var separator = Separator(lines[0]);
        var header = Split(lines[0], separator);
        if (header.Count < 3 || !header.All(h => HeaderCell.IsMatch(h.Trim())))
        {
            return false;
        }

        // Every data row we can see has the same number of cells as the header.
        return lines.Skip(1).All(l => Split(l, separator).Count == header.Count);
    }

    public IEnumerable<LogEvent> Parse(EvidenceId id, TextReader reader)
    {
        var headerLine = reader.ReadLine();
        if (headerLine is null)
        {
            yield break;
        }

        var separator = Separator(headerLine);
        var header = Split(headerLine, separator).Select(h => h.Trim()).ToList();
        var timeCol = IndexOf(header, TimeColumns);
        var levelCol = IndexOf(header, LevelColumns);
        var messageCol = IndexOf(header, MessageColumns);
        var statusCol = IndexOf(header, StatusColumns);
        var idColumns = header.Where(h => IdExtractor.KindForProperty(h) is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var lineNo = 1;
        while (reader.ReadLine() is { } line)
        {
            lineNo++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var cells = Split(line, separator);
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < header.Count && i < cells.Count; i++)
            {
                row[header[i]] = cells[i].Trim();
            }

            var ids = EventProperties.Ids(string.Empty, row);
            var message = messageCol >= 0 && messageCol < cells.Count
                ? cells[messageCol]
                : ComposeMessage(header, cells, idColumns, timeCol, levelCol);

            yield return new LogEvent(
                id,
                lineNo,
                timeCol >= 0 && timeCol < cells.Count ? EventProperties.Timestamp(cells[timeCol]) : null,
                Level(cells, levelCol, statusCol),
                null,
                message,
                Templatizer.Templatize(message, ids.Values),
                ids,
                null);
        }
    }

    /// <summary>The non-ID, non-time columns as <c>name=value</c> pairs: <c>endpoint=POST /refunds status=200 durationMs=938</c>.</summary>
    private static string ComposeMessage(List<string> header, List<string> cells, HashSet<string> idColumns, int timeCol, int levelCol)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < header.Count && i < cells.Count; i++)
        {
            if (i == timeCol || i == levelCol || idColumns.Contains(header[i]))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(header[i]).Append('=').Append(cells[i].Trim());
        }

        return sb.ToString();
    }

    private static string Level(List<string> cells, int levelCol, int statusCol)
    {
        if (levelCol >= 0 && levelCol < cells.Count)
        {
            return LogLevels.Normalize(cells[levelCol]);
        }

        if (statusCol >= 0 && statusCol < cells.Count
            && int.TryParse(cells[statusCol], NumberStyles.None, CultureInfo.InvariantCulture, out var status))
        {
            return status >= 500 ? LogLevels.Error : status >= 400 ? LogLevels.Warn : LogLevels.Info;
        }

        return LogLevels.Info;
    }

    private static int IndexOf(List<string> header, string[] names) =>
        header.FindIndex(h => names.Contains(h, StringComparer.OrdinalIgnoreCase));

    private static char Separator(string headerLine) =>
        headerLine.Count(c => c == '\t') > headerLine.Count(c => c == ',') ? '\t' : ',';

    /// <summary>Splits one CSV line, honouring double-quoted cells (<c>"a, b"</c>) and doubled quotes inside them.</summary>
    internal static List<string> Split(string line, char separator)
    {
        var cells = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == separator)
            {
                cells.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }

        cells.Add(sb.ToString());
        return cells;
    }
}
