namespace EmberOps.Core.Code;

/// <summary>What kind of code element a <see cref="CodeSymbol"/> is.</summary>
/// <remarks>
/// Not named <c>SymbolKind</c>: Roslyn's <c>Microsoft.CodeAnalysis.SymbolKind</c> is in scope wherever
/// the indexer runs, and two types with the same name would make every use ambiguous (CS0104).
/// </remarks>
public enum CodeSymbolKind
{
    Type,
    Method,
    Test,
}

/// <summary>
/// A type or method found by the indexer. One row in the <c>symbols</c> table.
/// </summary>
/// <param name="Id">
/// Documentation comment ID, stable across builds:
/// <c>M:Payments.TransactionLookup.FindAsync(System.String,System.String)</c>.
/// </param>
/// <param name="Kind">Type, method or test method.</param>
/// <param name="Name">Simple name, e.g. <c>FindAsync</c>.</param>
/// <param name="ContainingType">Full name of the declaring type, e.g. <c>Payments.TransactionLookup</c>. Null for top-level types.</param>
/// <param name="File">Path of the source file, relative to the repository root.</param>
/// <param name="StartLine">First line of the declaration, 1-based.</param>
/// <param name="EndLine">Last line of the declaration, 1-based and inclusive.</param>
/// <param name="Signature">Human-readable signature for prompts and reports.</param>
public sealed record CodeSymbol(
    string Id,
    CodeSymbolKind Kind,
    string Name,
    string? ContainingType,
    string File,
    int StartLine,
    int EndLine,
    string Signature)
{
    /// <summary>Citation form used in reports: <c>src/Payments/TransactionLookup.cs:88-104</c>.</summary>
    public string Location => $"{File}:{StartLine}-{EndLine}";
}
