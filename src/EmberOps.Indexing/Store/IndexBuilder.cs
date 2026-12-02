namespace EmberOps.Indexing.Store;

/// <summary>The index for a repository is open (an investigation is using it), so it can't be replaced now.</summary>
public sealed class IndexInUseException(string message, Exception inner) : IOException(message, inner);

/// <summary>
/// Builds a repository's catalog index into a temp file and moves it into place, so a crash or a cancel halfway
/// leaves the previous index usable, and nobody reads a half-written one.
/// </summary>
public static class IndexBuilder
{
    /// <returns>The run's statistics and the catalog path the index was written to.</returns>
    /// <exception cref="IndexInUseException">The old index is open in this or another process (Windows).</exception>
    public static async Task<(IndexStats Stats, string DatabasePath)> BuildAsync(
        IndexCatalog catalog, string repo, Action<string>? log = null, CancellationToken ct = default)
    {
        var target = catalog.PathFor(repo);
        Directory.CreateDirectory(catalog.Root);

        // Unique, so two builders (the CLI and the Web app) never write the same temp file. Not "*.db": List skips it.
        var temp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            IndexStats stats;
            using (var store = IndexStore.Open(temp))
            {
                stats = await RepositoryIndexer.IndexAsync(repo, store, log, ct);
            } // closed: Pooling is off, so the file is released here

            try
            {
                File.Move(temp, target, overwrite: true);
            }
            catch (IOException ex) when (File.Exists(target))
            {
                throw new IndexInUseException(
                    $"The index for {IndexCatalog.RepoRoot(repo)} is in use, probably by a running investigation. Try again when it ends.", ex);
            }
            catch (UnauthorizedAccessException ex) when (File.Exists(target))
            {
                throw new IndexInUseException(
                    $"The index for {IndexCatalog.RepoRoot(repo)} is in use, probably by a running investigation. Try again when it ends.",
                    new IOException(ex.Message, ex));
            }

            return (stats, target);
        }
        finally
        {
            TryDelete(temp);
            TryDelete(temp + "-journal");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind; it's ignored by the catalog and overwritten by nothing.
        }
    }
}
