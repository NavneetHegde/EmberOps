using Microsoft.Extensions.Logging;

namespace Payments;

public sealed class TransactionLookup(InMemoryTransactionStore store, ILogger<TransactionLookup> log) : ITransactionLookup
{
    public Task<Transaction?> FindAsync(string orderId, string transCookie, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var match = store.All
            .Where(t => t.OrderId == orderId && t.Status == Status.Approved)
            .OrderByDescending(t => t.CreatedAt)
            .FirstOrDefault();

        if (match is null)
        {
            log.LogInformation("Connector lookup found no approved transaction for {OrderId}", orderId);
        }
        else
        {
            log.LogInformation("Connector lookup returned {TransactionType} {TransactionId}", match.Type, match.Id);
        }

        return Task.FromResult(match);
    }
}
