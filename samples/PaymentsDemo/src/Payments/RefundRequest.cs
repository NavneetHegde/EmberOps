namespace Payments;

/// <summary>A request to refund (part of) an order.</summary>
public sealed record RefundRequest(string OrderId, string TransCookie, decimal Amount);

/// <summary>The refund transaction created for a request, and where it ended up.</summary>
public sealed record RefundResult(string TransactionId, Status Status);
