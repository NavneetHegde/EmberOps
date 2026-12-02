using System.Diagnostics;
using System.Text.Json;
using EmberOps.Indexing.Config;
using EmberOps.Indexing.Extraction;
using EmberOps.Indexing.Loading;
using EmberOps.Indexing.Store;

namespace EmberOps.Indexing;

/// <summary>What one index run produced, for the <c>emberops index</c> summary table.</summary>
public sealed record IndexStats(
    LoadMode Mode,
    string? FallbackReason,
    string RepoRoot,
    long Files,
    long Symbols,
    long Calls,
    long Implements,
    long Literals,
    long ConfigKeys,
    TimeSpan Elapsed,
    IReadOnlyList<string> Diagnostics);

/// <summary>Builds the full index for one repository: load, extract, write, all in one transaction.</summary>
public static class RepositoryIndexer
{
    public static async Task<IndexStats> IndexAsync(
        string repoPath, IndexStore store, Action<string>? log = null, CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var diagnostics = new List<string>();
        void Log(string message)
        {
            lock (diagnostics)
            {
                diagnostics.Add(message);
            }

            log?.Invoke(message);
        }

        // Loading is the slow, async part (the build host evaluates every project). Do it before the
        // transaction starts, so the database is never locked while MSBuild runs.
        // Taken before loading: a file saved while MSBuild runs may be indexed in its old form, and must then look
        // newer than the index (IndexFreshness), not older.
        var indexedAt = DateTimeOffset.UtcNow.ToString("O");
        var load = await SolutionLoader.LoadAsync(repoPath, Log, ct);

        var extractor = new SymbolExtractor();

        using (var run = store.BeginRun())
        {
            foreach (var doc in load.Documents)
            {
                ct.ThrowIfCancellationRequested();
                var relative = RepoFiles.Relative(load.RepoRoot, doc.FilePath);
                store.UpsertFile(new FileRow(relative, doc.Project, Sha: null, indexedAt));

                var extracted = extractor.Extract(doc.Tree, doc.Model, relative, ct);
                extracted.Symbols.ForEach(store.UpsertSymbol);
                extracted.Calls.ForEach(store.AddCall);
                extracted.Implements.ForEach(store.AddImplements);
                extracted.Literals.ForEach(store.AddLiteral);
                extracted.Fts.ForEach(store.AddFts);
            }

            foreach (var file in ConfigFlattener.FindConfigFiles(load.RepoRoot))
            {
                var relative = RepoFiles.Relative(load.RepoRoot, file);
                try
                {
                    ConfigFlattener.Flatten(relative, await File.ReadAllTextAsync(file, ct)).ForEach(store.AddConfig);
                }
                catch (JsonException ex)
                {
                    Log($"Skipped {relative}: not valid JSON ({ex.Message})");
                }
            }

            store.SetMeta("repo_path", load.RepoRoot);
            store.SetMeta("solution", load.SolutionPath);
            store.SetMeta("mode", load.Mode.ToString());
            store.SetMeta("indexed_at", indexedAt);
            store.SetMeta("git_head", GitHead.Read(load.RepoRoot));
            run.Commit();
        }

        return new IndexStats(
            load.Mode,
            load.FallbackReason,
            load.RepoRoot,
            Files: store.Count("files"),
            Symbols: store.Count("symbols"),
            Calls: store.Count("calls"),
            Implements: store.Count("implements"),
            Literals: store.Count("literals"),
            ConfigKeys: store.Count("config"),
            stopwatch.Elapsed,
            diagnostics);
    }
}
