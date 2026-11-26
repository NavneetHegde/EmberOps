using EmberOps.Core.Code;
using EmberOps.Indexing.Store;
using Microsoft.Data.Sqlite;

namespace EmberOps.Indexing.Search;

/// <summary><see cref="ISymbolLookup"/> over the <c>symbols</c> and <c>literals</c> tables of the code index.</summary>
public sealed class SqliteSymbolLookup(IndexStore store) : ISymbolLookup
{
    private const int MaxLiteralCandidates = 200;
    private const int MaxLiteralResults = 20;

    private const string SymbolColumns = "s.id, s.kind, s.name, s.containing_type, s.file, s.start_line, s.end_line, s.signature";

    public IReadOnlyList<CodeSymbol> FindByTypeAndMethod(string type, string method)
    {
        using var cmd = store.Connection.CreateCommand();

        // A simple type name ("RefundProcessor") matches any namespace; a full one must match exactly.
        cmd.CommandText = $"""
            SELECT {SymbolColumns} FROM symbols s
            WHERE s.kind IN ('method', 'test') AND s.name = $method
              AND (s.containing_type = $type OR ($simple AND s.containing_type LIKE '%.' || $type ESCAPE '\'))
            ORDER BY s.file, s.start_line
            """;
        cmd.Parameters.AddWithValue("$method", method);
        cmd.Parameters.AddWithValue("$type", type);
        cmd.Parameters.AddWithValue("$simple", !type.Contains('.'));
        return ReadSymbols(cmd);
    }

    public CodeSymbol? FindType(string type)
    {
        using var cmd = store.Connection.CreateCommand();
        cmd.CommandText = $"SELECT {SymbolColumns} FROM symbols s WHERE s.kind = 'type' AND s.id = $id";
        cmd.Parameters.AddWithValue("$id", "T:" + type);
        return ReadSymbols(cmd).FirstOrDefault();
    }

    public IReadOnlyList<LiteralMatch> FindByLiterals(IReadOnlyList<string> fixedParts)
    {
        var parts = fixedParts.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (parts.Count == 0)
        {
            return [];
        }

        using var cmd = store.Connection.CreateCommand();
        var conditions = new List<string>();
        for (var i = 0; i < parts.Count; i++)
        {
            conditions.Add($"l.text LIKE $p{i} ESCAPE '\\'");
            cmd.Parameters.AddWithValue($"$p{i}", "%" + EscapeLike(parts[i]) + "%");
        }

        // SQLite's LIKE is case-insensitive for ASCII, which is what we want for log text.
        cmd.CommandText = $"""
            SELECT l.text, l.line, {SymbolColumns}
            FROM literals l JOIN symbols s ON s.id = l.symbol_id
            WHERE {string.Join(" OR ", conditions)}
            LIMIT {MaxLiteralCandidates}
            """;

        var matches = new List<LiteralMatch>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var text = reader.GetString(0);
                var symbol = ReadSymbol(reader, offset: 2);
                var matched = parts.Count(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
                matches.Add(new LiteralMatch(symbol, text, reader.GetInt32(1), matched));
            }
        }

        return matches
            .OrderByDescending(m => m.PartsMatched)
            .ThenBy(m => m.Text.Length) // fewer extra words: closer to the template
            .Take(MaxLiteralResults)
            .ToList();
    }

    private static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static List<CodeSymbol> ReadSymbols(SqliteCommand cmd)
    {
        var list = new List<CodeSymbol>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadSymbol(reader, offset: 0));
        }

        return list;
    }

    private static CodeSymbol ReadSymbol(SqliteDataReader r, int offset) => new(
        Id: r.GetString(offset),
        Kind: IndexStore.KindFromString(r.GetString(offset + 1)),
        Name: r.GetString(offset + 2),
        ContainingType: r.IsDBNull(offset + 3) ? null : r.GetString(offset + 3),
        File: r.GetString(offset + 4),
        StartLine: r.GetInt32(offset + 5),
        EndLine: r.GetInt32(offset + 6),
        Signature: r.GetString(offset + 7));
}
