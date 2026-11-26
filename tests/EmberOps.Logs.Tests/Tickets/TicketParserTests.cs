using EmberOps.Logs.Tickets;

namespace EmberOps.Logs.Tests.Tickets;

public sealed class TicketParserTests
{
    [Fact]
    public void Markdown_DemoTicket()
    {
        var t = TicketParser.Parse(Fixture.Text("ticket-12345.md"), "ticket-12345.md");

        Assert.Equal("12345", t.TicketId);
        Assert.Equal("Refund transaction is marked successful, but the customer says the refund was never processed.", t.Symptom);
        Assert.Equal("The refund is sent to the payment provider and the customer is credited.", t.Expected);
        Assert.Equal("The refund is marked Completed, but nothing was sent to the provider.", t.Actual);
        Assert.Equal(3, t.ReproSteps.Count);
        Assert.Equal("ab12", t.Ids["transCookie"]);
        Assert.Equal("ORD-48213", t.Ids["orderId"]);
    }

    [Fact]
    public void PlainText_IdFromFileName()
    {
        var t = TicketParser.Parse("Refunds are stuck since this morning.\nExpected: refunds go out\nActual: nothing happens", "INC-778.txt");

        Assert.Equal("778", t.TicketId);
        Assert.Equal("Refunds are stuck since this morning.", t.Symptom);
        Assert.Equal("refunds go out", t.Expected);
        Assert.Equal("nothing happens", t.Actual);
        Assert.Empty(t.Ids);
    }

    [Fact]
    public void Json_ReadsFieldsAndIdsFromAnyField()
    {
        var t = TicketParser.Parse("""
            {
              "id": "12345",
              "title": "Refund marked successful but never processed",
              "description": "Refund transaction is marked successful. The customer was never credited.",
              "expected": "Customer is credited",
              "actual": "Nothing sent",
              "steps": ["Submit refund", "Check provider"],
              "custom": { "transCookie": "ab12", "order": "ORD-48213" }
            }
            """);

        Assert.Equal("12345", t.TicketId);
        Assert.Equal("Refund transaction is marked successful. The customer was never credited.", t.Symptom);
        Assert.Equal("Customer is credited", t.Expected);
        Assert.Equal(["Submit refund", "Check provider"], t.ReproSteps);
        Assert.Equal("ab12", t.Ids["transCookie"]);
        Assert.Equal("ORD-48213", t.Ids["orderId"]);
    }
}
