using EmberOps.Core.Logs;

namespace EmberOps.Logs.Timelines;

/// <summary>Why an event is in a timeline.</summary>
public enum TimelineLink
{
    /// <summary>It shares an ID with the ticket, directly or through another event in the timeline.</summary>
    Id,

    /// <summary>It carries no IDs at all, but happened within the time window of an ID-linked event.</summary>
    Time,
}

/// <summary>One event in a timeline, with its relevance score and the code that most likely wrote it.</summary>
/// <param name="Reasons">What the score is made of, e.g. <c>id +5</c>, <c>warn +3</c>. Shown to the agent.</param>
/// <param name="Code">The emitting code, or null when nothing matched (or no index was available).</param>
public sealed record TimelineEvent(
    LogEvent Event,
    TimelineLink Link,
    int Score,
    IReadOnlyList<string> Reasons,
    CodeMapping? Code = null);

/// <summary>
/// The events for one transaction or request, sorted by time. What the agent receives instead of raw logs.
/// </summary>
/// <param name="Key">Label, e.g. <c>T1</c>.</param>
/// <param name="Seeds">The ticket IDs that started it, as <c>kind=value</c>: <c>transCookie=ab12</c>.</param>
/// <param name="Ids">Every ID the timeline joined on, seeds included.</param>
/// <param name="Events">The kept events in time order (at most <see cref="TimelinePipeline.MaxEventsPerTimeline"/>).</param>
/// <param name="TotalEvents">How many events matched before the cap.</param>
public sealed record Timeline(
    string Key,
    IReadOnlyList<string> Seeds,
    IReadOnlyList<string> Ids,
    IReadOnlyList<TimelineEvent> Events,
    int TotalEvents);
