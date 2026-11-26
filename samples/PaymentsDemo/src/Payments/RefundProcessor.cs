using Microsoft.Extensions.Logging;

namespace Payments;

/// <summary>Runs a refund from request to completion.</summary>
public sealed class RefundProcessor(
    InMemoryTransactionStore store,
    ITransactionLookup lookup,
    IPaymentConnector connector,
    DuplicatePaymentGuard duplicateGuard,
    RetryPolicy retry,
    TimeProvider clock,
    ILogger<RefundProcessor> log)
{
    public async Task<RefundResult> ProcessAsync(RefundRequest request, CancellationToken ct = default)
    {
        var refund = store.Add(new Transaction
        {
            Id = store.NextId(),
            OrderId = request.OrderId,
            TransCookie = request.TransCookie,
            Type = TransactionType.Refund,
            Status = Status.Pending,
            Amount = request.Amount,
            CreatedAt = clock.GetUtcNow(),
        });

        log.LogInformation("Refund request initiated for {OrderId} transCookie={TransCookie}",
            request.OrderId, request.TransCookie);

        if (duplicateGuard.IsDuplicate(request, refund.Id))
        {
            refund.Status = Status.Declined;
            return new RefundResult(refund.Id, refund.Status);
        }

        var transaction = await lookup.FindAsync(request.OrderId, request.TransCookie, ct);
        if (transaction is { Status: Status.Approved })
        {
            log.LogWarning("Refund operation skipped for {OrderId}", request.OrderId);
        }
        else
        {
            await retry.ExecuteAsync(() => connector.RefundAsync(request, ct), ct);
        }

        await CompleteAsync(refund, ct);
        return new RefundResult(refund.Id, refund.Status);
    }

    public Task CompleteAsync(Transaction refund, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        refund.Status = Status.Completed;
        log.LogInformation("Transaction {TransactionId} marked completed", refund.Id);
        return Task.CompletedTask;
    }
}
