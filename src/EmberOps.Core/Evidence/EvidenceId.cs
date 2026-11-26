using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace EmberOps.Core.Evidence;

/// <summary>
/// Stable identifier for an evidence item, shown as <c>E-001</c>.
/// Citations in prompts and reports use this form (<c>E-002:L118</c>), so it must round-trip through text.
/// </summary>
/// <remarks>
/// A <c>readonly record struct</c> rather than a plain <c>int</c>: the type system stops an evidence ID
/// being passed where a line number is expected, and it costs nothing at runtime.
/// </remarks>
public readonly record struct EvidenceId(int Value) : IComparable<EvidenceId>
{
    private const string Prefix = "E-";

    public override string ToString() => Prefix + Value.ToString("D3", CultureInfo.InvariantCulture);

    public int CompareTo(EvidenceId other) => Value.CompareTo(other.Value);

    public static EvidenceId Parse(string text) =>
        TryParse(text, out var id) ? id : throw new FormatException($"'{text}' is not an evidence ID like E-001.");

    public static bool TryParse([NotNullWhen(true)] string? text, out EvidenceId id)
    {
        id = default;
        if (text is null || !text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!int.TryParse(text.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
        {
            return false;
        }

        id = new EvidenceId(value);
        return true;
    }
}
