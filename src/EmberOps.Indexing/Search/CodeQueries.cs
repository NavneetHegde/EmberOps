using EmberOps.Core.Code;
using EmberOps.Indexing.Store;
using Microsoft.Data.Sqlite;

namespace EmberOps.Indexing.Search;

/// <summary>One numbered source line.</summary>
public sealed record SourceLine(int Number, string Text);

/// <summary>A method's source as read from disk, possibly cut short.</summary>
/// <param name="Truncated">True when the method is longer than the requested maximum.</param>
public sealed record MethodSource(CodeSymbol Symbol, IReadOnlyList<SourceLine> Lines, bool Truncated);

/// <summary>One row of the <c>config</c> table. <paramref name="Value"/> is null for redacted keys.</summary>
public sealed record ConfigEntry(string File, string Key, string? Value, bool Redacted);

/// <summary>
/// Read queries over the code index for the agent's code tools: symbols by ID or name, method source,
/// one hop of the call graph, implementations and config keys.
/// </summary>
public sealed class CodeQueries(IndexStore store)
{
    private const string Columns = "s.id, s.kind, s.name, s.containing_type, s.file, s.start_line, s.end_line, s.signature";

    /// <summary>The repository root recorded by the last index run.</summary>
    public string? RepoRoot => store.GetMeta("repo_path");

    /// <summary>
    /// Symbols for what the model typed: a documentation ID (<c>M:Payments.X.Run(System.String)</c>),
    /// <c>Type.Method</c>, a full type name, or a simple name. Exact ID first, then the looser forms.
    /// </summary>
    public IReadOnlyList<CodeSymbol> Resolve(string reference, int limit = 10)
    {
        reference = reference.Trim();
        if (reference.Length > 2 && reference[1] == ':' && Query("WHERE s.id = $p0", reference) is { Count: > 0 } exact)
        {
            return exact;
        }

        var dot = reference.LastIndexOf('.');
        if (dot > 0)
        {
            var type = reference[..dot];
            var name = reference[(dot + 1)..];
            var members = Query(
                "WHERE s.name = $p0 AND (s.containing_type = $p1 OR s.containing_type LIKE '%.' || $p1) ORDER BY s.file, s.start_line LIMIT " + limit,
                name, type);
            if (members.Count > 0)
            {
                return members;
            }

            if (Query("WHERE s.id = $p0", "T:" + reference) is { Count: > 0 } typeHit)
            {
                return typeHit;
            }
        }

        return Query("WHERE s.name = $p0 ORDER BY s.kind, s.file, s.start_line LIMIT " + limit, reference);
    }

    public CodeSymbol? Get(string id) => Query("WHERE s.id = $p0", id).FirstOrDefault();

    /// <summary>
    /// The symbol's lines from disk, with <paramref name="contextLines"/> extra lines above and below,
    /// cut at <paramref name="maxLines"/>.
    /// </summary>
    public MethodSource? Source(CodeSymbol symbol, int contextLines = 0, int maxLines = 150)
    {
        var root = RepoRoot;
        if (root is null)
        {
            return null;
        }

        var path = Path.Combine(root, symbol.File);
        if (!File.Exists(path))
        {
            return null;
        }

        var lines = File.ReadAllLines(path);
        var first = Math.Max(1, symbol.StartLine - contextLines);
        var last = Math.Min(lines.Length, symbol.EndLine + contextLines);
        var truncated = last - first + 1 > maxLines;
        if (truncated)
        {
            last = first + maxLines - 1;
        }

        return new MethodSource(symbol,
            Enumerable.Range(first, Math.Max(0, last - first + 1)).Select(n => new SourceLine(n, lines[n - 1])).ToList(),
            truncated);
    }

    /// <summary>Methods that call <paramref name="symbolId"/> directly.</summary>
    public IReadOnlyList<CodeSymbol> Callers(string symbolId) =>
        Query("JOIN calls c ON c.caller = s.id WHERE c.callee = $p0 ORDER BY s.file, s.start_line", symbolId);

    /// <summary>Methods <paramref name="symbolId"/> calls directly (only the repository's own code).</summary>
    public IReadOnlyList<CodeSymbol> Callees(string symbolId) =>
        Query("JOIN calls c ON c.callee = s.id WHERE c.caller = $p0 ORDER BY s.file, s.start_line", symbolId);

    /// <summary>Types implementing <paramref name="interfaceId"/> (a <c>T:</c> ID).</summary>
    public IReadOnlyList<CodeSymbol> Implementations(string interfaceId) =>
        Query("JOIN implements i ON i.type = s.id WHERE i.interface = $p0 ORDER BY s.file", interfaceId);

    /// <summary>
    /// For a method declared on an interface, the same-named methods on its implementations:
    /// <c>ITransactionLookup.FindAsync</c> → <c>TransactionLookup.FindAsync</c>.
    /// </summary>
    public IReadOnlyList<CodeSymbol> ImplementingMethods(CodeSymbol interfaceMethod)
    {
        if (interfaceMethod.ContainingType is null)
        {
            return [];
        }

        return Query("""
            JOIN implements i ON 'T:' || s.containing_type = i.type
            WHERE i.interface = $p0 AND s.name = $p1 AND s.kind = 'method'
            ORDER BY s.file, s.start_line
            """, "T:" + interfaceMethod.ContainingType, interfaceMethod.Name);
    }

    /// <summary>
    /// Indexed files matching <paramref name="path"/>: the exact repo-relative path, or any path ending in
    /// <c>/</c> + it, so a short citation like <c>RefundProcessor.cs</c> resolves when it's unique.
    /// </summary>
    public IReadOnlyList<string> FindFiles(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('.', '/');
        using var cmd = store.Connection.CreateCommand();
        cmd.CommandText = "SELECT path FROM files WHERE path = $p OR path LIKE $suffix ESCAPE '\\' ORDER BY length(path)";
        cmd.Parameters.AddWithValue("$p", normalized);
        cmd.Parameters.AddWithValue("$suffix", "%/" + normalized.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_"));

        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(r.GetString(0));
        }

        return list;
    }

    /// <summary>Config keys containing <paramref name="pattern"/> (case-insensitive; <c>*</c> is a wildcard).</summary>
    public IReadOnlyList<ConfigEntry> Config(string pattern, int limit = 50)
    {
        using var cmd = store.Connection.CreateCommand();
        cmd.CommandText = $"SELECT file, key, value, redacted FROM config WHERE key LIKE $p ESCAPE '\\' ORDER BY file, key LIMIT {limit}";
        var like = pattern.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace('*', '%');
        cmd.Parameters.AddWithValue("$p", "%" + like + "%");

        var rows = new List<ConfigEntry>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(new ConfigEntry(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt64(3) != 0));
        }

        return rows;
    }

    private List<CodeSymbol> Query(string where, params object[] args)
    {
        using var cmd = store.Connection.CreateCommand();
        cmd.CommandText = $"SELECT DISTINCT {Columns} FROM symbols s {where}";
        for (var i = 0; i < args.Length; i++)
        {
            cmd.Parameters.AddWithValue($"$p{i}", args[i]);
        }

        var list = new List<CodeSymbol>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(Read(r));
        }

        return list;
    }

    private static CodeSymbol Read(SqliteDataReader r) => new(
        r.GetString(0), IndexStore.KindFromString(r.GetString(1)), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
        r.GetString(4), r.GetInt32(5), r.GetInt32(6), r.GetString(7));
}
