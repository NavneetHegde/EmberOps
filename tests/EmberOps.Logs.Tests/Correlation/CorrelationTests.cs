using EmberOps.Logs.Correlation;

namespace EmberOps.Logs.Tests.Correlation;

public sealed class IdExtractorTests
{
    [Fact]
    public void Extract_KeyedAndShapedIds()
    {
        var ids = IdExtractor.Extract("Refund request initiated for ORD-48213 transCookie=ab12");

        Assert.Equal("ORD-48213", ids[IdKinds.OrderId]);
        Assert.Equal("ab12", ids[IdKinds.TransCookie]);
    }

    [Theory]
    [InlineData("The connector issued a new cookie for it (transCookie=ab12).", "ab12")]
    [InlineData("transCookie: \"ab12\", status ok", "ab12")]
    [InlineData("trans_cookie=ab12.", "ab12")]
    public void Extract_TrimsSurroundingPunctuation(string text, string expected) =>
        Assert.Equal(expected, IdExtractor.Extract(text)[IdKinds.TransCookie]);

    [Fact]
    public void Extract_GuidsTransactionsCorrelationAndRequestIds()
    {
        var ids = IdExtractor.Extract("correlationId=c-77 requestId=0HNA:0001 TXN-9921 for 3f2504e0-4f89-11d3-9a0c-0305e82c3301");

        Assert.Equal("c-77", ids[IdKinds.CorrelationId]);
        Assert.Equal("0HNA:0001", ids[IdKinds.RequestId]);
        Assert.Equal("TXN-9921", ids[IdKinds.TransactionId]);
        Assert.Equal("3f2504e0-4f89-11d3-9a0c-0305e82c3301", ids[IdKinds.Guid]);
    }

    [Theory]
    [InlineData("TransCookie", "transCookie")]
    [InlineData("RequestId", "requestId")]
    [InlineData("order_id", "orderId")]
    [InlineData("MerchantId", "merchantId")]
    [InlineData("ThreadId", null)]
    [InlineData("SourceContext", null)]
    [InlineData("durationMs", null)]
    public void KindForProperty(string name, string? expected) =>
        Assert.Equal(expected, IdExtractor.KindForProperty(name));
}

public sealed class TemplatizerTests
{
    [Theory]
    [InlineData("Refund request initiated for ORD-48213 transCookie=ab12", "Refund request initiated for {id} transCookie={id}")]
    [InlineData("Connector lookup returned Sale 7781", "Connector lookup returned Sale {n}")]
    [InlineData("Transaction 7852 marked completed", "Transaction {n} marked completed")]
    [InlineData("Duplicate refund blocked for ORD-41234 amount=49.90", "Duplicate refund blocked for {id} amount={amount}")]
    [InlineData("Health check self completed with status Healthy in 3.4ms", "Health check self completed with status Healthy in {n}ms")]
    [InlineData("Cache key \"merchants:eu\" missing", "Cache key {str} missing")]
    [InlineData("Lookup 3f2504e0-4f89-11d3-9a0c-0305e82c3301 failed", "Lookup {guid} failed")]
    [InlineData("The customer's card isn't credited", "The customer's card isn't credited")]
    public void Templatize(string message, string expected) =>
        Assert.Equal(expected, Templatizer.Templatize(message));

    [Fact]
    public void Templatize_SameEventDifferentValues_SameTemplate() =>
        Assert.Equal(
            Templatizer.Templatize("Refund request initiated for ORD-48213 transCookie=ab12"),
            Templatizer.Templatize("Refund request initiated for ORD-47585 transCookie=277a"));

    [Fact]
    public void Templatize_KnownIds_ReplacedWithoutKeyPrefix() =>
        Assert.Equal("Request {id} done", Templatizer.Templatize("Request 0HNA3K9Q1V7L2:00000047 done", ["0HNA3K9Q1V7L2:00000047"]));

    [Fact]
    public void FixedParts_SplitsOnPlaceholders() =>
        Assert.Equal(["Refund request initiated for", "transCookie="],
            Templatizer.FixedParts("Refund request initiated for {OrderId} transCookie={TransCookie}"));
}
