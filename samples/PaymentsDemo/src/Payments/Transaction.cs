namespace Payments;

public enum TransactionType
{
    Sale,
    Refund,
}

public enum Status
{
    Pending,
    Approved,
    Declined,
    Completed,
}

/// <summary>A payment transaction as recorded by the platform.</summary>
public sealed class Transaction
{
    public required string Id { get; init; }

    public required string OrderId { get; init; }

    /// <summary>Connector-issued cookie identifying this transaction at the payment provider.</summary>
    public required string TransCookie { get; init; }

    public required TransactionType Type { get; init; }

    public required Status Status { get; set; }

    public required decimal Amount { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}
