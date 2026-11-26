using EmberOps.Core.Code;
using EmberOps.Core.Logs;
using EmberOps.Core.Tickets;
using EmberOps.Logs.Mapping;

namespace EmberOps.Logs.Timelines;

/// <summary>
/// Ticket + parsed events → scored, capped, code-mapped timelines. The deterministic half of log analysis:
/// everything here is plain C#, and the agent only ever sees its output.
/// </summary>
/// <param name="symbols">The code index. Null skips code mapping (no repository given).</param>
public sealed class TimelinePipeline(ISymbolLookup? symbols = null)
{
    /// <summary>The <c>get_timeline</c> cap from the guide: at most this many events per timeline.</summary>
    public const int MaxEventsPerTimeline = 60;

    public TimelineBuilder Builder { get; init; } = new();

    public IReadOnlyList<Timeline> Build(TicketFacts ticket, IReadOnlyList<LogEvent> events)
    {
        var seeds = ticket.Ids.Count > 0 ? ticket.Ids : TimelineBuilder.SeedsFromEvents(events);
        var groups = Builder.Build(events, seeds);
        var scorer = new RelevanceScorer(events, ticket);
        var mapper = symbols is null ? null : new CodeMapper(symbols);

        var timelines = new List<Timeline>();
        foreach (var group in groups)
        {
            var scored = group.Events
                .Select(x =>
                {
                    var (score, reasons) = scorer.Score(x.Event, group.IdValues);
                    return new TimelineEvent(x.Event, x.Link, score, reasons);
                })
                .ToList();

            // Keep the most relevant, then put them back in time order. Ties go to the earlier event.
            var kept = scored
                .Select((e, order) => (e, order))
                .OrderByDescending(x => x.e.Score)
                .ThenBy(x => x.order)
                .Take(MaxEventsPerTimeline)
                .OrderBy(x => x.order)
                .Select(x => mapper is null ? x.e : x.e with { Code = mapper.Map(x.e.Event) })
                .ToList();

            timelines.Add(new Timeline(
                $"T{timelines.Count + 1}",
                group.Seeds.Select(s => $"{s.Key}={s.Value}").ToList(),
                group.Ids,
                kept,
                scored.Count));
        }

        return timelines;
    }
}
