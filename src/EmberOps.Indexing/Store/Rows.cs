namespace EmberOps.Indexing.Store;

/// <summary>One row in <c>files</c>. <paramref name="Path"/> is relative to the repository root, with forward slashes.</summary>
/// <param name="Sha">Last commit that touched the file. Null until Git support is added (incremental re-index was cut).</param>
public sealed record FileRow(string Path, string Project, string? Sha, string IndexedAt);

/// <summary>One row in <c>calls</c>: <paramref name="Caller"/> invokes <paramref name="Callee"/>. Both are symbol IDs.</summary>
public sealed record CallEdge(string Caller, string Callee);

/// <summary>One row in <c>implements</c>: type <paramref name="Type"/> implements <paramref name="Interface"/>.</summary>
public sealed record ImplementsEdge(string Type, string Interface);

/// <summary>One row in <c>literals</c>: a string literal (or the text part of an interpolated string) inside a symbol.</summary>
public sealed record LiteralRow(string SymbolId, string Text, int Line);

/// <summary>One row in <c>config</c>. <paramref name="Value"/> is null when <paramref name="Redacted"/> is true.</summary>
public sealed record ConfigRow(string File, string Key, string? Value, bool Redacted);

/// <summary>One row in the <c>code_fts</c> full-text index, one per method.</summary>
/// <param name="Name">Original name plus its split form, e.g. <c>FindAsync find async TransactionLookup transaction lookup</c>.</param>
/// <param name="Body">Source text of the method.</param>
/// <param name="Literals">The symbol's string literals, one per line.</param>
public sealed record FtsRow(string SymbolId, string Name, string Signature, string Body, string Literals);
