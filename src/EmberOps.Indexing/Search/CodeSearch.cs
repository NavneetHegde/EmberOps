using EmberOps.Core.Code;
using EmberOps.Indexing.Store;

namespace EmberOps.Indexing.Search;

/// <summary>One line of a hit's preview, read from the file on disk.</summary>
public sealed record PreviewLine(int Number, string Text);

/// <summary>One search result. Lower <see cref="Score"/> is better (it's bm25).</summary>
public sealed record SearchHit(CodeSymbol Symbol, double Score, IReadOnlyList<PreviewLine> Preview);

/// <summary>Keyword search over the <c>code_fts</c> index, ranked by bm25.</summary>
public sealed class CodeSearch(IndexStore store)
{
    public const int MaxLimit = 50;

    // bm25 weights, one per column: symbol_id (unindexed), name, signature, body, literals.
    // A match in the name says far more than a match somewhere in a method body.
    private const string Rank = "bm25(code_fts, 0.0, 10.0, 4.0, 1.0, 3.0)";

    /// <summary>
    /// Finds symbols matching every word of <paramref name="query"/>. If no symbol has them all,
    /// returns symbols matching any of them instead.
    /// </summary>
    public IReadOnlyList<SearchHit> Search(string query, int limit = 10)
    {
        var words = Words(query);
        if (words.Count == 0)
        {
            return [];
        }

        limit = Math.Clamp(limit, 1, MaxLimit);
        var hits = Run(ToMatchExpression(words, " "), limit);
        if (hits.Count == 0 && words.Count > 1)
        {
            hits = Run(ToMatchExpression(words, " OR "), limit);
        }

        var repoRoot = store.GetMeta("repo_path");
        return hits.Select(h => h with { Preview = Preview(repoRoot, h.Symbol, words) }).ToList();
    }

    /// <summary>
    /// Wraps each word in double quotes (doubling any quote inside), so characters like <c>-</c>, <c>:</c>,
    /// <c>*</c> or a bare <c>NOT</c> are searched for as text instead of being read as FTS5 operators.
    /// </summary>
    public static string ToMatchExpression(IEnumerable<string> words, string separator) =>
        string.Join(separator, words.Select(w => $"\"{w.Replace("\"", "\"\"")}\""));

    /// <summary>Whitespace-separated words that contain at least one letter or digit (others match nothing).</summary>
    private static List<string> Words(string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Any(char.IsLetterOrDigit))
            .ToList();

    private List<SearchHit> Run(string match, int limit)
    {
        using var cmd = store.Connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.id, s.kind, s.name, s.containing_type, s.file, s.start_line, s.end_line, s.signature, {Rank} AS score
            FROM code_fts
            JOIN symbols s ON s.id = code_fts.symbol_id
            WHERE code_fts MATCH $match
            ORDER BY score
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$match", match);
        cmd.Parameters.AddWithValue("$limit", limit);

        var hits = new List<SearchHit>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var symbol = new CodeSymbol(
                Id: reader.GetString(0),
                Kind: IndexStore.KindFromString(reader.GetString(1)),
                Name: reader.GetString(2),
                ContainingType: reader.IsDBNull(3) ? null : reader.GetString(3),
                File: reader.GetString(4),
                StartLine: reader.GetInt32(5),
                EndLine: reader.GetInt32(6),
                Signature: reader.GetString(7));
            hits.Add(new SearchHit(symbol, reader.GetDouble(8), []));
        }

        return hits;
    }

    /// <summary>
    /// Three lines from the symbol, centred on the first line that contains a query word
    /// (often the log line that matched), or the first three lines if none does.
    /// </summary>
    private static IReadOnlyList<PreviewLine> Preview(string? repoRoot, CodeSymbol symbol, List<string> words)
    {
        if (repoRoot is null)
        {
            return [];
        }

        var path = Path.Combine(repoRoot, symbol.File);
        if (!File.Exists(path))
        {
            return [];
        }

        var lines = File.ReadAllLines(path);
        var start = Math.Max(1, symbol.StartLine);
        var end = Math.Min(lines.Length, symbol.EndLine);
        if (start > end)
        {
            return [];
        }

        var focus = start;
        for (var n = start; n <= end; n++)
        {
            if (words.Any(w => lines[n - 1].Contains(w, StringComparison.OrdinalIgnoreCase)))
            {
                focus = n;
                break;
            }
        }

        var first = Math.Max(start, Math.Min(focus - 1, end - 2));
        var last = Math.Min(end, first + 2);
        return Enumerable.Range(first, last - first + 1)
            .Select(n => new PreviewLine(n, lines[n - 1]))
            .ToList();
    }
}
