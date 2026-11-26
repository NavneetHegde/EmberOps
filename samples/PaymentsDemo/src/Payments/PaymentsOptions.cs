namespace Payments;

/// <summary>Settings bound from the <c>Payments</c> configuration section.</summary>
public sealed class PaymentsOptions
{
    public const string SectionName = "Payments";

    /// <summary>Block a refund when an identical one for the same order was made recently.</summary>
    public bool DuplicatePaymentCheck { get; set; } = true;

    /// <summary>How far back the duplicate check looks.</summary>
    public TimeSpan DuplicateWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Attempts per connector call, including the first.</summary>
    public int ConnectorMaxAttempts { get; set; } = 3;
}
