using EmberOps.Core.Logs;
using EmberOps.Logs.Correlation;

namespace EmberOps.Logs.Timelines;

/// <summary>A timeline before scoring: the seeds that started it and the events it collected.</summary>
/// <param name="Seeds">The seed IDs in this group, as (kind, value).</param>
/// <param name="Ids">Every ID joined on, as <c>kind=value</c>.</param>
/// <param name="IdValues">The values of <paramref name="Ids"/>, for fast "does this event share an ID" checks.</param>
public sealed record TimelineGroup(
    IReadOnlyList<KeyValuePair<string, string>> Seeds,
    IReadOnlyList<string> Ids,
    IReadOnlySet<string> IdValues,
    IReadOnlyList<(LogEvent Event, TimelineLink Link)> Events);

/// <summary>
/// Groups events into timelines by shared ID, starting from the ticket's IDs.
/// </summary>
/// <remarks>
/// <para>
/// From each seed it follows <b>join IDs</b> (<see cref="IdKinds.Join"/>: transCookie, correlationId, requestId,
/// traceId) for up to <see cref="MaxHops"/> hops. The ticket names <c>transCookie=ab12</c>; the event that logs
/// it also carries <c>RequestId=...:47</c>; following that request ID picks up the lookup and completion events,
/// which never mention the cookie. Entity IDs (order, transaction) are matched but not followed.
/// </para>
/// <para>
/// Events that carry <b>no IDs at all</b> (background jobs, health checks) are added when they fall within
/// <see cref="Window"/> of an ID-linked event. Events that carry some other request's IDs are not: those IDs
/// are evidence that they belong somewhere else.
/// </para>
/// </remarks>
public sealed class TimelineBuilder
{
    /// <summary>Values shorter than this are too likely to collide (<c>"1"</c>, <c>"ok"</c>) to join on.</summary>
    private const int MinIdLength = 3;

    public TimeSpan Window { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How many times to follow a newly found join ID. Two covers ticket → cookie → request; more starts
    /// pulling in requests that merely reused a connection or cookie.
    /// </summary>
    public int MaxHops { get; init; } = 2;

    public IReadOnlyList<TimelineGroup> Build(IReadOnlyList<LogEvent> events, IReadOnlyDictionary<string, string> seeds)
    {
        var index = IndexByIdValue(events);

        // One candidate group per seed, then merge seeds that reached the same events: the ticket's
        // transCookie and its order ID usually describe one incident, not two.
        var candidates = seeds
            .Where(s => s.Value.Length >= MinIdLength)
            .OrderBy(s => IdKinds.Priority(s.Key))
            .Select(s => Follow(s, events, index))
            .Where(c => c.Members.Count > 0)
            .ToList();

        var groups = new List<Candidate>();
        foreach (var c in candidates)
        {
            var overlapping = groups.Where(g => g.Members.Overlaps(c.Members)).ToList();
            var merged = c;
            foreach (var g in overlapping)
            {
                groups.Remove(g);
                merged = g.Merge(merged);
            }

            groups.Add(merged);
        }

        return groups.Select(g => ToGroup(g, events)).ToList();
    }

    /// <summary>
    /// Seeds for when the ticket names no IDs: the join IDs of the WARN/ERROR events, most frequent first.
    /// </summary>
    public static Dictionary<string, string> SeedsFromEvents(IReadOnlyList<LogEvent> events, int max = 3)
    {
        var seeds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var picked = events
            .Where(e => LogLevels.IsWarningOrWorse(e.Level))
            .SelectMany(e => e.Ids.Where(id => IdKinds.Join.Contains(id.Key)))
            .GroupBy(id => (id.Key, id.Value))
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .Take(max);

        // TimelineBuilder.Build takes one value per kind, so suffix duplicates: requestId, requestId#2...
        foreach (var (kind, value) in picked)
        {
            var key = kind;
            for (var n = 2; seeds.ContainsKey(key); n++)
            {
                key = $"{kind}#{n}";
            }

            seeds[key] = value;
        }

        return seeds;
    }

    private static Dictionary<string, List<int>> IndexByIdValue(IReadOnlyList<LogEvent> events)
    {
        var index = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < events.Count; i++)
        {
            foreach (var value in events[i].Ids.Values.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (value.Length < MinIdLength)
                {
                    continue;
                }

                if (!index.TryGetValue(value, out var list))
                {
                    index[value] = list = [];
                }

                list.Add(i);
            }
        }

        return index;
    }

    private Candidate Follow(KeyValuePair<string, string> seed, IReadOnlyList<LogEvent> events, Dictionary<string, List<int>> index)
    {
        var members = new HashSet<int>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { seed.Value };
        var ids = new List<string> { $"{BaseKind(seed.Key)}={seed.Value}" };
        var frontier = new List<string> { seed.Value };

        for (var hop = 0; hop <= MaxHops && frontier.Count > 0; hop++)
        {
            var next = new List<string>();
            foreach (var value in frontier)
            {
                foreach (var i in index.GetValueOrDefault(value) ?? [])
                {
                    if (!members.Add(i) || hop == MaxHops)
                    {
                        continue;
                    }

                    foreach (var (kind, v) in events[i].Ids)
                    {
                        if (IdKinds.Join.Contains(kind) && v.Length >= MinIdLength && seen.Add(v))
                        {
                            next.Add(v);
                            ids.Add($"{kind}={v}");
                        }
                    }
                }
            }

            frontier = next;
        }

        return new Candidate([new(BaseKind(seed.Key), seed.Value)], members, ids, seen);
    }

    private TimelineGroup ToGroup(Candidate c, IReadOnlyList<LogEvent> events)
    {
        var linked = c.Members.Select(i => (Event: events[i], Link: TimelineLink.Id)).ToList();

        var times = linked.Where(l => l.Event.Timestamp is not null).Select(l => l.Event.Timestamp!.Value).Order().ToArray();
        if (times.Length > 0)
        {
            for (var i = 0; i < events.Count; i++)
            {
                var e = events[i];
                if (e.Ids.Count == 0 && e.Timestamp is { } t && !c.Members.Contains(i) && WithinWindow(times, t))
                {
                    linked.Add((e, TimelineLink.Time));
                }
            }
        }

        var ordered = linked
            .OrderBy(l => l.Event.Timestamp ?? DateTimeOffset.MaxValue)
            .ThenBy(l => l.Event.EvidenceId)
            .ThenBy(l => l.Event.LineNo)
            .ToList();

        return new TimelineGroup(
            c.Seeds.OrderBy(s => IdKinds.Priority(s.Key)).ToList(),
            c.Ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            c.Values,
            ordered);
    }

    private bool WithinWindow(DateTimeOffset[] sorted, DateTimeOffset t)
    {
        var at = Array.BinarySearch(sorted, t);
        if (at >= 0)
        {
            return true;
        }

        at = ~at;
        return (at < sorted.Length && sorted[at] - t <= Window)
            || (at > 0 && t - sorted[at - 1] <= Window);
    }

    /// <summary><c>requestId#2</c> → <c>requestId</c> (see <see cref="SeedsFromEvents"/>).</summary>
    private static string BaseKind(string key)
    {
        var hash = key.IndexOf('#');
        return hash < 0 ? key : key[..hash];
    }

    private sealed record Candidate(
        List<KeyValuePair<string, string>> Seeds,
        HashSet<int> Members,
        List<string> Ids,
        HashSet<string> Values)
    {
        public Candidate Merge(Candidate other)
        {
            Seeds.AddRange(other.Seeds);
            Members.UnionWith(other.Members);
            Ids.AddRange(other.Ids);
            Values.UnionWith(other.Values);
            return this;
        }
    }
}
