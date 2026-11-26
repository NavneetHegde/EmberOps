using Microsoft.Extensions.Logging;

namespace Payments;

/// <summary>Client for the external payment provider.</summary>
public interface IPaymentConnector
{
    Task RefundAsync(RefundRequest request, CancellationToken ct = default);
}

/// <summary>
/// Stand-in for the provider's API in development and tests. Records every refund it is asked to make.
/// </summary>
public sealed class FakePaymentConnector(ILogger<FakePaymentConnector> log) : IPaymentConnector
{
    private readonly List<RefundRequest> _refunds = [];

    public IReadOnlyList<RefundRequest> Refunds => _refunds;

    public Task RefundAsync(RefundRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _refunds.Add(request);
        log.LogInformation("Connector refund sent for {OrderId} transCookie={TransCookie} amount={Amount}",
            request.OrderId, request.TransCookie, request.Amount);
        return Task.CompletedTask;
    }
}
