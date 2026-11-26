using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Payments;

/// <summary>Retries connector calls that fail with a transient error.</summary>
public sealed class RetryPolicy(IOptions<PaymentsOptions> options, ILogger<RetryPolicy> log)
{
    private static readonly TimeSpan BaseDelay = TimeSpan.FromMilliseconds(200);

    public async Task ExecuteAsync(Func<Task> operation, CancellationToken ct = default)
    {
        var maxAttempts = Math.Max(1, options.Value.ConnectorMaxAttempts);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await operation();
                return;
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < maxAttempts)
            {
                var delay = BaseDelay * Math.Pow(2, attempt - 1);
                log.LogWarning(ex, "Connector call failed, retry {Attempt} of {MaxAttempts} in {DelayMs}ms",
                    attempt, maxAttempts - 1, delay.TotalMilliseconds);
                await Task.Delay(delay, ct);
            }
        }
    }

    private static bool IsTransient(Exception ex) =>
        ex is TimeoutException or HttpRequestException or IOException;
}
