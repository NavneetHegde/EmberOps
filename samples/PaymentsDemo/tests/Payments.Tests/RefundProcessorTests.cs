using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Payments.Tests;

public sealed class RefundProcessorTests
{
    private const string OrderId = "ORD-1001";
    private static readonly DateTimeOffset SaleTime = new(2026, 11, 20, 10, 15, 0, TimeSpan.Zero);

    private readonly InMemoryTransactionStore _store = new();
    private readonly FakePaymentConnector _connector = new(NullLogger<FakePaymentConnector>.Instance);
    private readonly RefundProcessor _processor;

    public RefundProcessorTests()
    {
        var options = Options.Create(new PaymentsOptions { DuplicatePaymentCheck = false });
        _processor = new RefundProcessor(
            _store,
            new TransactionLookup(_store, NullLogger<TransactionLookup>.Instance),
            _connector,
            new DuplicatePaymentGuard(_store, options, TimeProvider.System, NullLogger<DuplicatePaymentGuard>.Instance),
            new RetryPolicy(options, NullLogger<RetryPolicy>.Instance),
            TimeProvider.System,
            NullLogger<RefundProcessor>.Instance);
    }

    [Fact]
    public async Task Refund_WithNoPriorTransactions_IsSentToTheConnector()
    {
        var result = await _processor.ProcessAsync(new RefundRequest(OrderId, "ab12", 49.99m));

        Assert.Single(_connector.Refunds);
        Assert.Equal(Status.Completed, result.Status);
    }

    [Fact]
    public async Task Refund_WhenTheSameRefundWasAlreadyApproved_IsNotSentAgain()
    {
        AddTransaction(TransactionType.Refund, "ab12", Status.Approved);

        await _processor.ProcessAsync(new RefundRequest(OrderId, "ab12", 49.99m));

        Assert.Empty(_connector.Refunds);
    }

    [Fact]
    public async Task Refund_WhenLookupReturnsPriorSale_DoesNotMarkCompleted()
    {
        // The customer paid earlier (an approved sale with its own cookie), now asks for a refund.
        // The refund must not be marked completed unless it was actually sent to the connector.
        AddTransaction(TransactionType.Sale, "aa01", Status.Approved);

        await _processor.ProcessAsync(new RefundRequest(OrderId, "ab12", 49.99m));

        var sent = Assert.Single(_connector.Refunds);
        Assert.Equal("ab12", sent.TransCookie);
    }

    private void AddTransaction(TransactionType type, string transCookie, Status status) =>
        _store.Add(new Transaction
        {
            Id = _store.NextId(),
            OrderId = OrderId,
            TransCookie = transCookie,
            Type = type,
            Status = status,
            Amount = 49.99m,
            CreatedAt = SaleTime,
        });
}
