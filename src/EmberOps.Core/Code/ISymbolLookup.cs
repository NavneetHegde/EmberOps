namespace EmberOps.Core.Code;

/// <summary>
/// Read-only lookups into the code index, for mapping log events back to the code that emitted them.
/// </summary>
/// <remarks>
/// Defined here, not in <c>EmberOps.Indexing</c>, so <c>EmberOps.Logs</c> can depend on the abstraction
/// without referencing SQLite or Roslyn. <c>EmberOps.Indexing</c> implements it (<c>SqliteSymbolLookup</c>),
/// the CLI connects the two, and Logs tests use an in-memory fake.
/// </remarks>
public interface ISymbolLookup
{
    /// <summary>
    /// Methods named <paramref name="method"/> declared on <paramref name="type"/>. Returns every overload;
    /// the caller picks one by line number.
    /// </summary>
    /// <param name="type">Full (<c>Payments.RefundProcessor</c>) or simple (<c>RefundProcessor</c>) type name.</param>
    /// <param name="method">Simple method name, e.g. <c>ProcessAsync</c>.</param>
    IReadOnlyList<CodeSymbol> FindByTypeAndMethod(string type, string method);

    /// <summary>
    /// String literals that contain at least one of <paramref name="fixedParts"/> (case-insensitive),
    /// best first: the more parts a literal contains, the higher it ranks.
    /// </summary>
    /// <param name="fixedParts">The constant text of a log template, e.g. <c>["Refund operation skipped for"]</c>.</param>
    IReadOnlyList<LiteralMatch> FindByLiterals(IReadOnlyList<string> fixedParts);

    /// <summary>The type with this full name (<c>Payments.RefundProcessor</c>), or null.</summary>
    CodeSymbol? FindType(string type);
}

/// <summary>A string literal in the index that matched some of a template's fixed parts.</summary>
/// <param name="Symbol">The method containing the literal.</param>
/// <param name="Text">The literal's text, e.g. <c>Refund operation skipped for {OrderId}</c>.</param>
/// <param name="Line">1-based line of the literal: the log call itself, not the method's first line.</param>
/// <param name="PartsMatched">How many of the requested fixed parts the literal contains.</param>
public sealed record LiteralMatch(CodeSymbol Symbol, string Text, int Line, int PartsMatched);
