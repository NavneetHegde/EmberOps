namespace Payments;

/// <summary>Finds the transaction a connector operation refers to.</summary>
public interface ITransactionLookup
{
    /// <summary>
    /// The approved transaction for this order and connector cookie, or null when there is none.
    /// </summary>
    Task<Transaction?> FindAsync(string orderId, string transCookie, CancellationToken ct = default);
}
