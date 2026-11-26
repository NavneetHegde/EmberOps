using EmberOps.Core.Evidence;
using EmberOps.Logs.Parsing;

namespace EmberOps.Logs.Tests.Parsing;

public sealed class ParserTests
{
    private static readonly EvidenceId E2 = new(2);

    [Fact]
    public void TextLogParser_SerilogLine_SplitsLevelMessageAndProperties()
    {
        const string line = """
            2026-11-20 10:32:15.022 +00:00 [WRN] Refund operation skipped for ORD-48213 {"SourceContext": "Payments.RefundProcessor", "RequestId": "0HNA3K9Q1V7L2:00000047", "RequestPath": "/refunds"}
            """;

        var e = Assert.Single(new TextLogParser().Parse(E2, new StringReader(line)));

        Assert.Equal(1, e.LineNo);
        Assert.Equal(new DateTimeOffset(2026, 11, 20, 10, 32, 15, 22, TimeSpan.Zero), e.Timestamp);
        Assert.Equal("WARN", e.Level);
        Assert.Equal("Payments.RefundProcessor", e.Logger);
        Assert.Equal("Refund operation skipped for ORD-48213", e.Message);
        Assert.Equal("Refund operation skipped for {id}", e.Template);
        Assert.Equal("ORD-48213", e.Ids["orderId"]);
        Assert.Equal("0HNA3K9Q1V7L2:00000047", e.Ids["requestId"]);
        Assert.Null(e.Exception);
    }

    [Fact]
    public void TextLogParser_LinesWithoutTimestamp_AttachToPreviousEventAsException()
    {
        var events = new TextLogParser().Parse(E2, new StringReader(Fixture.Text("errors.log"))).ToList();

        Assert.Equal(6, events.Count);
        var retry = events.First(e => e.Message.StartsWith("Connector call failed", StringComparison.Ordinal));
        Assert.Equal("System.TimeoutException", retry.Exception!.Type);
        Assert.Equal("The connector did not respond within 5000ms.", retry.Exception.Message);
        Assert.Equal("Payments.FakePaymentConnector.RefundAsync", retry.Exception.Frames[0].Method);
        Assert.Equal(22, retry.Exception.Frames[0].Line);

        // The next event starts at its own timestamp line, after the stack trace.
        Assert.True(events.Zip(events.Skip(1)).All(p => p.First.LineNo < p.Second.LineNo));
    }

    [Fact]
    public void JsonLinesParser_Clef_KeepsTemplateAndDefaultsToInformation()
    {
        const string line = """
            {"@t":"2026-11-20T10:32:15.0220000Z","@mt":"Refund operation skipped for {OrderId}","OrderId":"ORD-48213","SourceContext":"Payments.RefundProcessor","TransCookie":"ab12"}
            """;

        var e = Assert.Single(new JsonLinesParser().Parse(E2, new StringReader(line)));

        Assert.Equal("INFO", e.Level);
        Assert.Equal("Refund operation skipped for ORD-48213", e.Message); // rendered from @mt, since @m is absent
        Assert.Equal("Refund operation skipped for {OrderId}", e.Template);
        Assert.Equal("Payments.RefundProcessor", e.Logger);
        Assert.Equal("ab12", e.Ids["transCookie"]);
        Assert.Equal("ORD-48213", e.Ids["orderId"]);
    }

    [Fact]
    public void JsonLinesParser_ClefException_ParsesFrames()
    {
        const string line = """
            {"@t":"2026-11-20T10:47:03Z","@m":"Boom","@l":"Error","@x":"System.InvalidOperationException: bad\n   at Payments.RefundProcessor.<ProcessAsync>d__4.MoveNext() in C:\\src\\RefundProcessor.cs:line 44"}
            """;

        var e = Assert.Single(new JsonLinesParser().Parse(E2, new StringReader(line)));

        Assert.Equal("ERROR", e.Level);
        Assert.Equal("System.InvalidOperationException", e.Exception!.Type);
        Assert.Equal("Payments.RefundProcessor.ProcessAsync", Assert.Single(e.Exception.Frames).Method);
    }

    [Fact]
    public void CsvRequestParser_MapsIdColumnsAndStatusToLevel()
    {
        var events = new CsvRequestParser().Parse(E2, new StringReader(Fixture.Text("requests-slice.csv"))).ToList();

        var e = events[0];
        Assert.Equal(2, e.LineNo); // line 1 is the header
        Assert.Equal("ab12", e.Ids["transCookie"]);
        Assert.Equal("ORD-48213", e.Ids["orderId"]);
        Assert.Equal("0HNA3K9Q1V7L2:00000047", e.Ids["requestId"]);
        Assert.Equal("INFO", e.Level);
        Assert.Equal("endpoint=POST /refunds status=200 durationMs=938", e.Message);

        var error = Assert.Single(new CsvRequestParser().Parse(E2, new StringReader("timestamp,requestId,status\n2026-11-20T10:00:00Z,r-1,503\n")));
        Assert.Equal("ERROR", error.Level);
    }

    [Theory]
    [InlineData("app-slice.log", "text")]
    [InlineData("errors.log", "text")]
    [InlineData("requests-slice.csv", "csv")]
    public void ParserSelector_SniffsFormat(string fixture, string expected) =>
        Assert.Equal(expected, new ParserSelector().SelectFor(Fixture.Path(fixture))?.Name);

    [Fact]
    public void ParserSelector_JsonLines_BeforeText() =>
        Assert.Equal("json-lines", new ParserSelector().Select(["{\"@t\":\"2026-11-20T10:00:00Z\",\"@mt\":\"x\"}"])?.Name);

    [Fact]
    public void ParserSelector_Unknown_ReturnsNull() =>
        Assert.Null(new ParserSelector().Select(["just some prose", "with no timestamps"]));
}
