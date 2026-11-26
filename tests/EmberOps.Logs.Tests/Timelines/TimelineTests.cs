using EmberOps.Core.Evidence;
using EmberOps.Core.Logs;
using EmberOps.Core.Tickets;
using EmberOps.Logs.Mapping;
using EmberOps.Logs.Parsing;
using EmberOps.Logs.Tickets;
using EmberOps.Logs.Timelines;

namespace EmberOps.Logs.Tests.Timelines;

public sealed class TimelineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 20, 10, 32, 14, TimeSpan.Zero);

    private static LogEvent Event(int line, double seconds, string message, string level = "INFO", Dictionary<string, string>? ids = null) =>
        new(new EvidenceId(2), line, T0.AddSeconds(seconds), level, null, message, message, ids ?? [], null);

    private static TicketFacts Ticket(params (string Kind, string Value)[] ids) =>
        new("1", "refund never processed", null, null, [], ids.ToDictionary(i => i.Kind, i => i.Value));

    [Fact]
    public void Builder_FollowsJoinIds_AndAddsIdlessEventsByTime()
    {
        var events = new List<LogEvent>
        {
            Event(1, 0, "start", ids: new() { ["transCookie"] = "ab12", ["requestId"] = "r-47" }),
            Event(2, 1, "lookup", ids: new() { ["requestId"] = "r-47" }),            // reached through requestId
            Event(3, 1.5, "background, no ids"),                                    // within ±2 s, no IDs: by time
            Event(4, 1.6, "other request", ids: new() { ["requestId"] = "r-48" }),   // has IDs, none shared: excluded
            Event(5, 9, "background, later"),                                       // too far away
        };

        var group = Assert.Single(new TimelineBuilder().Build(events, Ticket(("transCookie", "ab12")).Ids));

        Assert.Equal([1, 2, 3], group.Events.Select(e => e.Event.LineNo));
        Assert.Equal([TimelineLink.Id, TimelineLink.Id, TimelineLink.Time], group.Events.Select(e => e.Link));
        Assert.Contains("requestId=r-47", group.Ids);
    }

    [Fact]
    public void Builder_DoesNotFollowEntityIds()
    {
        var events = new List<LogEvent>
        {
            Event(1, 0, "refund", ids: new() { ["transCookie"] = "ab12", ["orderId"] = "ORD-1" }),
            Event(2, 600, "sale for same order, other request", ids: new() { ["orderId"] = "ORD-1", ["requestId"] = "r-9" }),
        };

        var group = Assert.Single(new TimelineBuilder().Build(events, Ticket(("transCookie", "ab12")).Ids));

        Assert.Equal([1], group.Events.Select(e => e.Event.LineNo));
    }

    [Fact]
    public void Builder_SeedsThatMeet_MergeIntoOneTimeline()
    {
        var events = new List<LogEvent>
        {
            Event(1, 0, "a", ids: new() { ["transCookie"] = "ab12", ["orderId"] = "ORD-1" }),
            Event(2, 1, "b", ids: new() { ["orderId"] = "ORD-1" }),
        };

        var group = Assert.Single(new TimelineBuilder().Build(events, Ticket(("transCookie", "ab12"), ("orderId", "ORD-1")).Ids));

        Assert.Equal(2, group.Events.Count);
        Assert.Equal(["transCookie", "orderId"], group.Seeds.Select(s => s.Key));
    }

    [Fact]
    public void Scorer_AppliesGuideScores()
    {
        var common = Enumerable.Range(10, 5).Select(i => Event(i, i, "Outbox polled")).ToList();
        var warn = Event(1, 0, "Refund operation skipped", "WARN", new() { ["orderId"] = "ORD-1" });
        var scorer = new RelevanceScorer([.. common, warn], Ticket());
        var ids = new HashSet<string> { "ORD-1" };

        var (score, reasons) = scorer.Score(warn, ids);
        Assert.Equal(5 + 3 + 2 + 1, score); // id, warn, rare, keyword "refund"
        Assert.Equal(4, reasons.Count);

        Assert.Equal(0, scorer.Score(common[0], ids).Score); // INFO, common, no ID, no keyword
    }

    [Fact]
    public void Pipeline_CapsAtSixtyEvents_KeepingTheHighestScores()
    {
        var events = Enumerable.Range(1, 100)
            .Select(i => Event(i, i * 0.01, $"step {i}", i == 77 ? "ERROR" : "INFO", new() { ["requestId"] = "r-1" }))
            .ToList();

        var timeline = Assert.Single(new TimelinePipeline().Build(Ticket(("requestId", "r-1")), events));

        Assert.Equal(TimelinePipeline.MaxEventsPerTimeline, timeline.Events.Count);
        Assert.Equal(100, timeline.TotalEvents);
        Assert.Contains(timeline.Events, e => e.Event.LineNo == 77);
        Assert.Equal(timeline.Events.OrderBy(e => e.Event.Timestamp).Select(e => e.Event.LineNo), timeline.Events.Select(e => e.Event.LineNo));
    }
}

public sealed class CodeMapperTests
{
    private readonly CodeMapper _mapper = new(FakeSymbolLookup.PaymentsDemo());

    private static LogEvent Text(string line) => Assert.Single(new TextLogParser().Parse(new EvidenceId(2), new StringReader(line)));

    [Fact]
    public void Literal_TemplateWithEnumValue_MapsToLookupLine()
    {
        var m = _mapper.Map(Text("""2026-11-20 10:32:15.020 +00:00 [INF] Connector lookup returned Sale 7781 {"SourceContext": "Payments.TransactionLookup"}"""));

        Assert.NotNull(m);
        Assert.Equal(CodeMatchKind.Literal, m.Kind);
        Assert.Equal("TransactionLookup.FindAsync", m.ShortName);
        Assert.Equal("src/Payments/TransactionLookup.cs:22", m.Location);
    }

    [Fact]
    public void Literal_PicksTheMatchingTemplateOverASimilarOne()
    {
        var m = _mapper.Map(Text("2026-11-20 10:32:15.020 +00:00 [INF] Connector lookup found no approved transaction for ORD-1 {}"));

        Assert.Equal("src/Payments/TransactionLookup.cs:18", m?.Location);
    }

    [Fact]
    public void Frame_WinsOverLiteral_AndUsesFrameLine()
    {
        var e = Text("""
            2026-11-20 10:32:15.813 +00:00 [WRN] Connector call failed, retry 1 of 2 in 200ms {"SourceContext": "Payments.RetryPolicy"}
            System.TimeoutException: The connector did not respond within 5000ms.
               at Payments.RetryPolicy.<ExecuteAsync>d__2.MoveNext() in C:\src\RetryPolicy.cs:line 19
            """);

        var m = _mapper.Map(e);

        Assert.Equal(CodeMatchKind.Frame, m?.Kind);
        Assert.Equal("src/Payments/RetryPolicy.cs:19", m?.Location);
    }

    [Fact]
    public void Logger_IsTheFallback()
    {
        var m = _mapper.Map(Text("""2026-11-20 10:00:00.000 +00:00 [INF] Something unlogged by name {"SourceContext": "Payments.RefundProcessor"}"""));

        Assert.Equal(CodeMatchKind.Logger, m?.Kind);
        Assert.Equal("RefundProcessor", m?.ShortName);
    }

    [Fact]
    public void Unknown_ReturnsNull() =>
        Assert.Null(_mapper.Map(Text("""2026-11-20 10:00:00.000 +00:00 [INF] Flushed 126 metrics to collector {"SourceContext": "Payments.Telemetry.MetricsExporter"}""")));
}

public sealed class EndToEndTests
{
    private static readonly (string Message, string Location)[] KeyEvents =
    [
        ("Refund request initiated for ORD-48213 transCookie=ab12", "src/Payments/RefundProcessor.cs:28"),
        ("Connector lookup returned Sale 7781", "src/Payments/TransactionLookup.cs:22"),
        ("Refund operation skipped for ORD-48213", "src/Payments/RefundProcessor.cs:40"),
        ("Transaction 7852 marked completed", "src/Payments/RefundProcessor.cs:55"),
    ];

    [Fact]
    public void Slice_TimelineForAb12_ShowsTheFourKeyEventsInOrder_MappedToCode()
    {
        var timeline = Run(Fixture.Path("ticket-12345.md"),
            Fixture.Path("app-slice.log"), Fixture.Path("errors.log"), Fixture.Path("requests-slice.csv"));

        AssertKeyEvents(timeline);
    }

    /// <summary>The "Done when" check on the full ~5,000-line logs, when they are present in the sample repo.</summary>
    [Fact]
    public void FullSampleLogs_KeyEventsPresent_AndDecoysDoNotOutrankThem()
    {
        var dir = Fixture.SampleLogsDir();
        if (dir is null)
        {
            return;
        }

        var timeline = Run(Path.Combine(dir, "ticket-12345.md"),
            Path.Combine(dir, "app.log"), Path.Combine(dir, "errors.log"), Path.Combine(dir, "requests.csv"));

        AssertKeyEvents(timeline);

        // Decoy exceptions from errors.log (E-003) are parsed, but none ranks with the key events.
        var minKey = timeline.Events.Where(e => KeyEvents.Any(k => k.Message == e.Event.Message)).Min(e => e.Score);
        Assert.DoesNotContain(timeline.Events, e => e.Event.EvidenceId == new EvidenceId(3) && e.Score >= minKey);
    }

    private static Timeline Run(string ticketPath, params string[] logPaths)
    {
        var ticket = TicketParser.Parse(File.ReadAllText(ticketPath), Path.GetFileName(ticketPath));
        var selector = new ParserSelector();
        var events = logPaths.SelectMany((p, i) => selector.Read(new EvidenceId(i + 2), p)).ToList();

        var timeline = Assert.Single(new TimelinePipeline(FakeSymbolLookup.PaymentsDemo()).Build(ticket, events));
        Assert.Equal("transCookie=ab12", timeline.Seeds[0]);
        return timeline;
    }

    private static void AssertKeyEvents(Timeline timeline)
    {
        var key = timeline.Events.Where(e => KeyEvents.Any(k => k.Message == e.Event.Message)).ToList();

        Assert.Equal(KeyEvents.Select(k => k.Message), key.Select(e => e.Event.Message));
        Assert.Equal(KeyEvents.Select(k => k.Location), key.Select(e => e.Code?.Location));
        Assert.All(key, e => Assert.Equal(CodeMatchKind.Literal, e.Code?.Kind));

        // The highest-scoring event is the anomaly: the skipped refund.
        Assert.Equal("Refund operation skipped for ORD-48213", timeline.Events.MaxBy(e => e.Score)!.Event.Message);

        // The requests.csv row joins the same timeline through transCookie.
        Assert.Contains(timeline.Events, e => e.Event.EvidenceId == new EvidenceId(4) && e.Event.Ids["transCookie"] == "ab12");

        var table = CorrelationTable.Format(timeline, new Dictionary<EvidenceId, string> { [new(2)] = "app.log" }, minScore: 3);
        Assert.Contains("RefundProcessor.ProcessAsync  (src/Payments/RefundProcessor.cs:40)  [literal]", table);
    }
}
