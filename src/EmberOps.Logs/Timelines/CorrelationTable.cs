using System.Globalization;
using System.Text;
using EmberOps.Core.Evidence;

namespace EmberOps.Logs.Timelines;

/// <summary>
/// Renders a timeline as the plain-text correlation table from the guide. This is what the agent's
/// <c>get_timeline</c> tool returns: one line per event, short enough to cost a few hundred tokens.
/// </summary>
/// <example>
/// <code>
/// T1 transCookie=ab12  (E-002 app.log)
/// 10:32:14.101 INFO  Refund request initiated for ORD-48213...  -> RefundProcessor.ProcessAsync  (src/Payments/RefundProcessor.cs:28)  [literal] E-002:L2700
/// </code>
/// </example>
public static class CorrelationTable
{
    public const int MessageWidth = 44;

    /// <param name="evidenceNames">Display names of the evidence files, e.g. E-002 → app.log.</param>
    /// <param name="minScore">Events scoring below this are left out and counted in a footer line.</param>
    public static string Format(Timeline timeline, IReadOnlyDictionary<EvidenceId, string> evidenceNames, int minScore = 0)
    {
        var shown = timeline.Events.Where(e => e.Score >= minScore).ToList();
        var files = shown.Select(e => e.Event.EvidenceId).Distinct().Order()
            .Select(id => evidenceNames.TryGetValue(id, out var name) ? $"{id} {name}" : id.ToString());

        var sb = new StringBuilder();
        sb.Append(timeline.Key).Append(' ').Append(string.Join(' ', timeline.Seeds))
          .Append("  (").Append(string.Join(", ", files)).AppendLine(")");

        foreach (var e in shown)
        {
            sb.Append(Time(e.Event.Timestamp)).Append(' ')
              .Append(e.Event.Level.PadRight(5)).Append(' ')
              .Append(Truncate(FirstLine(e.Event.Message), MessageWidth).PadRight(MessageWidth));

            if (e.Code is { } code)
            {
                sb.Append("  -> ").Append(code.ShortName).Append("  (").Append(code.Location).Append(")  [")
                  .Append(code.Kind.ToString().ToLowerInvariant()).Append(']');
            }
            else
            {
                sb.Append("  -> ?");
            }

            sb.Append("  ").Append(e.Event.Ref);
            if (e.Link == TimelineLink.Time)
            {
                sb.Append(" ~time");
            }

            sb.AppendLine();
        }

        var hidden = timeline.TotalEvents - shown.Count;
        if (hidden > 0)
        {
            sb.Append("... ").Append(hidden.ToString(CultureInfo.InvariantCulture))
              .AppendLine(" lower-scoring events not shown");
        }

        return sb.ToString();
    }

    public static string Time(DateTimeOffset? ts) =>
        ts?.UtcDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? "--:--:--.---";

    public static string FirstLine(string text)
    {
        var nl = text.IndexOf('\n');
        return nl < 0 ? text : text[..nl];
    }

    public static string Truncate(string text, int width) =>
        text.Length <= width ? text : text[..(width - 3)] + "...";
}
