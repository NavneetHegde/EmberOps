using EmberOps.Core.Code;
using Microsoft.Data.Sqlite;

namespace EmberOps.Indexing.Store;

/// <summary>
/// The code index for one repository: one SQLite file in the <see cref="IndexCatalog"/>. Every agent code tool is a
/// query against it.
/// </summary>
/// <remarks>
/// Writes go through <see cref="BeginRun"/>, which wraps a whole index run in one transaction. Outside a
/// transaction SQLite commits (and syncs to disk) after every single INSERT, which is what makes it ~100× slower.
/// </remarks>
public sealed class IndexStore : IDisposable
{
    // Every run is a full re-index, so the schema is dropped and recreated each time. That also means a
    // schema change (a new column, a different tokenizer) needs no migration: the next `index` picks it up.
    //
    // Tokenizer: the guide uses tokenchars '_.', which keeps "log.LogWarning" and "Done." as single tokens,
    // so a search for "LogWarning" or "done" misses them. Only '_' is kept: identifiers like order_id stay whole.
    private const string Schema = """
        CREATE TABLE files      (path TEXT PRIMARY KEY, project TEXT, sha TEXT, indexed_at TEXT);
        CREATE TABLE symbols    (id TEXT PRIMARY KEY, kind TEXT, name TEXT, containing_type TEXT,
                                 file TEXT REFERENCES files(path), start_line INT, end_line INT, signature TEXT);
        CREATE TABLE calls      (caller TEXT, callee TEXT, PRIMARY KEY (caller, callee));
        CREATE TABLE implements (type TEXT, interface TEXT, PRIMARY KEY (type, interface));
        CREATE TABLE literals   (symbol_id TEXT, text TEXT, line INT);
        CREATE TABLE config     (file TEXT, key TEXT, value TEXT, redacted INT);
        CREATE TABLE meta       (key TEXT PRIMARY KEY, value TEXT);
        CREATE INDEX ix_symbols_name   ON symbols(name);
        CREATE INDEX ix_calls_callee   ON calls(callee);
        CREATE INDEX ix_literals_sym   ON literals(symbol_id);
        CREATE VIRTUAL TABLE code_fts USING fts5(symbol_id UNINDEXED, name, signature, body, literals,
                                                 tokenize = 'unicode61 tokenchars ''_''');
        """;

    // Drop order matters: the e_sqlite3 bundle enforces foreign keys by default, and dropping `files`
    // while `symbols` still references it fails with "FOREIGN KEY constraint failed". Children first.
    private static readonly string[] Tables = ["symbols", "files", "calls", "implements", "literals", "config", "meta", "code_fts"];

    private readonly Dictionary<string, SqliteCommand> _commands = new(StringComparer.Ordinal);
    private SqliteTransaction? _tx;

    private IndexStore(string path, SqliteConnection connection)
    {
        DatabasePath = path;
        Connection = connection;
    }

    /// <summary>Full path of the database file.</summary>
    public string DatabasePath { get; }

    internal SqliteConnection Connection { get; }

    /// <summary>Opens (or creates) the database and makes sure the schema exists.</summary>
    /// <exception cref="InvalidOperationException">The SQLite build has no FTS5.</exception>
    public static IndexStore Open(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        // No pooling: the CLI opens one connection per process, and a pooled connection keeps the file
        // locked after Dispose, which stops tests from deleting their temp database on Windows.
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Pooling = false,
        }.ToString());
        connection.Open();

        var store = new IndexStore(fullPath, connection);
        try
        {
            store.EnsureFts5();
            if (!store.TableExists("symbols"))
            {
                store.ExecuteScript(Schema);
            }
        }
        catch
        {
            store.Dispose();
            throw;
        }

        return store;
    }

    /// <summary>
    /// Starts a full index run: one transaction, with every table emptied first.
    /// Dispose the run without calling <see cref="IndexRun.Commit"/> and nothing changes.
    /// </summary>
    public IndexRun BeginRun()
    {
        if (_tx is not null)
        {
            throw new InvalidOperationException("An index run is already in progress.");
        }

        _tx = Connection.BeginTransaction();
        ResetCommands();
        foreach (var table in Tables)
        {
            ExecuteScript($"DROP TABLE IF EXISTS {table};");
        }

        ExecuteScript(Schema);
        return new IndexRun(this);
    }

    public void UpsertFile(FileRow f) =>
        Execute("INSERT OR REPLACE INTO files (path, project, sha, indexed_at) VALUES ($p0, $p1, $p2, $p3)",
            f.Path, f.Project, f.Sha, f.IndexedAt);

    public void UpsertSymbol(CodeSymbol s) =>
        Execute("""
            INSERT OR REPLACE INTO symbols (id, kind, name, containing_type, file, start_line, end_line, signature)
            VALUES ($p0, $p1, $p2, $p3, $p4, $p5, $p6, $p7)
            """,
            s.Id, KindToString(s.Kind), s.Name, s.ContainingType, s.File, s.StartLine, s.EndLine, s.Signature);

    /// <summary>Adds a call edge. The same caller → callee pair is stored once, however many times it's called.</summary>
    public void AddCall(CallEdge c) =>
        Execute("INSERT OR IGNORE INTO calls (caller, callee) VALUES ($p0, $p1)", c.Caller, c.Callee);

    public void AddImplements(ImplementsEdge e) =>
        Execute("INSERT OR IGNORE INTO implements (type, interface) VALUES ($p0, $p1)", e.Type, e.Interface);

    public void AddLiteral(LiteralRow l) =>
        Execute("INSERT INTO literals (symbol_id, text, line) VALUES ($p0, $p1, $p2)", l.SymbolId, l.Text, l.Line);

    public void AddConfig(ConfigRow c) =>
        Execute("INSERT INTO config (file, key, value, redacted) VALUES ($p0, $p1, $p2, $p3)",
            c.File, c.Key, c.Value, c.Redacted ? 1 : 0);

    public void AddFts(FtsRow r) =>
        Execute("INSERT INTO code_fts (symbol_id, name, signature, body, literals) VALUES ($p0, $p1, $p2, $p3, $p4)",
            r.SymbolId, r.Name, r.Signature, r.Body, r.Literals);

    public void SetMeta(string key, string? value) =>
        Execute("INSERT OR REPLACE INTO meta (key, value) VALUES ($p0, $p1)", key, value);

    public string? GetMeta(string key)
    {
        using var cmd = Connection.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = "SELECT value FROM meta WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Every indexed file, relative to the repository root.</summary>
    public IReadOnlyList<string> FilePaths()
    {
        using var cmd = Connection.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = "SELECT path FROM files ORDER BY path";
        using var reader = cmd.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read())
        {
            paths.Add(reader.GetString(0));
        }

        return paths;
    }

    /// <summary>Row count of one of the index tables.</summary>
    public long Count(string table)
    {
        if (!Tables.Contains(table))
        {
            throw new ArgumentException($"Unknown table '{table}'.", nameof(table));
        }

        using var cmd = Connection.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)cmd.ExecuteScalar()!;
    }

    internal static string KindToString(CodeSymbolKind kind) => kind.ToString().ToLowerInvariant();

    internal static CodeSymbolKind KindFromString(string kind) => Enum.Parse<CodeSymbolKind>(kind, ignoreCase: true);

    public void Dispose()
    {
        _tx?.Dispose();
        _tx = null;
        ResetCommands();
        Connection.Dispose();
    }

    internal void CommitRun()
    {
        _tx?.Commit();
        EndRun();
    }

    internal void EndRun()
    {
        _tx?.Dispose(); // Rolls back if Commit wasn't called.
        _tx = null;
    }

    /// <summary>
    /// Runs a parameterized statement. Commands are cached per SQL text, so SQLite parses each INSERT once
    /// per run instead of once per row. Parameters are positional: <c>$p0</c>, <c>$p1</c>...
    /// </summary>
    private void Execute(string sql, params object?[] values)
    {
        if (!_commands.TryGetValue(sql, out var cmd))
        {
            cmd = Connection.CreateCommand();
            cmd.CommandText = sql;
            for (var i = 0; i < values.Length; i++)
            {
                cmd.Parameters.Add(new SqliteParameter($"$p{i}", DBNull.Value));
            }

            _commands[sql] = cmd;
        }

        cmd.Transaction = _tx;
        for (var i = 0; i < values.Length; i++)
        {
            cmd.Parameters[i].Value = values[i] ?? DBNull.Value;
        }

        cmd.ExecuteNonQuery();
    }

    private void ExecuteScript(string sql)
    {
        using var cmd = Connection.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private bool TableExists(string name)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE name = $name";
        cmd.Parameters.AddWithValue("$name", name);
        return cmd.ExecuteScalar() is not null;
    }

    private void EnsureFts5()
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = "SELECT sqlite_compileoption_used('ENABLE_FTS5')";
        if ((long)cmd.ExecuteScalar()! != 1)
        {
            throw new InvalidOperationException(
                "This SQLite build has no FTS5. Use the default Microsoft.Data.Sqlite native bundle (SQLitePCLRaw.bundle_e_sqlite3).");
        }
    }

    private void ResetCommands()
    {
        foreach (var cmd in _commands.Values)
        {
            cmd.Dispose();
        }

        _commands.Clear();
    }
}

/// <summary>A full index run in progress. Call <see cref="Commit"/> to keep it; disposing without it rolls back.</summary>
public sealed class IndexRun : IDisposable
{
    private IndexStore? _store;

    internal IndexRun(IndexStore store) => _store = store;

    public void Commit()
    {
        _store?.CommitRun();
        _store = null;
    }

    public void Dispose()
    {
        _store?.EndRun();
        _store = null;
    }
}
