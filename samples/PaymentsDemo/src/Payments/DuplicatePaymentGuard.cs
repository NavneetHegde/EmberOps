using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Payments;

/// <summary>
/// Stops the same refund being sent twice when a client retries a request.
/// </summary>
public sealed class DuplicatePaymentGuard(
    InMemoryTransactionStore store,
    IOptions<PaymentsOptions> options,
    TimeProvider clock,
    ILogger<DuplicatePaymentGuard> log)
{
    /// <summary>
    /// True when another refund for the same order and amount was created within the duplicate window.
    /// </summary>
    public bool IsDuplicate(RefundRequest request, string currentTransactionId)
    {
        var settings = options.Value;
        if (!settings.DuplicatePaymentCheck)
        {
            return false;
        }

        var since = clock.GetUtcNow() - settings.DuplicateWindow;
        var duplicate = store.All.Any(t =>
            t.Id != currentTransactionId
            && t.Type == TransactionType.Refund
            && t.OrderId == request.OrderId
            && t.Amount == request.Amount
            && t.Status != Status.Declined
            && t.CreatedAt >= since);

        if (duplicate)
        {
            log.LogWarning("Duplicate refund blocked for {OrderId} amount={Amount}", request.OrderId, request.Amount);
        }

        return duplicate;
    }
}
