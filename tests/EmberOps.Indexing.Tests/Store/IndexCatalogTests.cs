using EmberOps.Indexing.Store;
using Microsoft.Data.Sqlite;

namespace EmberOps.Indexing.Tests.Store;

/// <summary>One index per repository: naming, finding, migrating, freshness and the atomic rebuild.</summary>
public sealed class IndexCatalogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("emberops-catalog-").FullName;
    private readonly IndexCatalog _catalog;

    public IndexCatalogTests() => _catalog = new IndexCatalog(Path.Combine(_dir, "indexes"), Path.Combine(_dir, "index.db"));

    [Fact]
    public void PathFor_SpellingsOfTheSameFolder_GiveOneFile()
    {
        var repo = Repo("PaymentsDemo");
        var expected = _catalog.PathFor(repo);

        Assert.Equal(expected, _catalog.PathFor(repo + Path.DirectorySeparatorChar));
        Assert.Equal(expected, _catalog.PathFor(Path.Combine(repo, ".")));
        Assert.Equal(expected, _catalog.PathFor(Path.Combine(repo, "src", "..")));
        Assert.Equal(expected, _catalog.PathFor($"\"{repo}\"")); // pasted with quotes
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(expected, _catalog.PathFor(repo.ToUpperInvariant()));
        }
    }

    [Fact]
    public void PathFor_ASolutionFile_IsItsFolder()
    {
        var repo = Repo("PaymentsDemo");
        var slnx = Path.Combine(repo, "PaymentsDemo.slnx");
        File.WriteAllText(slnx, "<Solution />");

        Assert.Equal(_catalog.PathFor(repo), _catalog.PathFor(slnx));
    }

    [Fact]
    public void PathFor_TwoFoldersWithTheSameName_GiveTwoFiles()
    {
        var a = Repo(Path.Combine("one", "api"));
        var b = Repo(Path.Combine("two", "api"));

        Assert.NotEqual(_catalog.PathFor(a), _catalog.PathFor(b));
        Assert.StartsWith("api-", Path.GetFileName(_catalog.PathFor(a)), StringComparison.Ordinal);
    }

    [Fact]
    public void KeyFor_KeepsTheFileNameSafe()
    {
        var key = IndexCatalog.KeyFor(Repo("My Repo (old)"));
        Assert.Matches("^my-repo--old-[0-9a-f]{12}$", key);
    }

    [Fact]
    public async Task Build_ThenFindAndList_ReturnTheIndex()
    {
        var repo = Repo("PaymentsDemo", "public class Refund { public void Send() { } }");
        Assert.Null(_catalog.Find(repo));
        Assert.Equal(FreshnessState.Missing, _catalog.Check(repo).State);

        var (stats, path) = await IndexBuilder.BuildAsync(_catalog, repo);

        Assert.Equal(_catalog.PathFor(repo), path);
        Assert.Equal(path, _catalog.Find(repo));
        Assert.True(stats.Symbols > 0);
        var info = Assert.Single(_catalog.List());
        Assert.True(IndexCatalog.SamePath(repo, info.RepoPath!));
        Assert.Equal(stats.Symbols, info.Symbols);
        Assert.NotNull(info.IndexedAt);
        Assert.Empty(Directory.EnumerateFiles(_catalog.Root, "*.tmp")); // the temp build was moved, not left behind
    }

    [Fact]
    public async Task IndexingASecondRepo_LeavesTheFirstOneAlone()
    {
        var a = Repo("PaymentsDemo", "public class Refund { }");
        var b = Repo("SBOMViewer", "public class Sbom { }");

        await IndexBuilder.BuildAsync(_catalog, a);
        await IndexBuilder.BuildAsync(_catalog, b);

        Assert.Equal(2, _catalog.List().Count);
        Assert.NotNull(_catalog.Find(a));
        Assert.NotNull(_catalog.Find(b));
        Assert.Null(_catalog.Only());
    }

    [Fact]
    public async Task CancelledRebuild_KeepsThePreviousIndex()
    {
        var repo = Repo("PaymentsDemo", "public class Refund { }");
        var (first, path) = await IndexBuilder.BuildAsync(_catalog, repo);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IndexBuilder.BuildAsync(_catalog, repo, ct: cts.Token));

        Assert.Equal(first.Symbols, IndexCatalog.ReadInfo(path).Symbols);
        Assert.Empty(Directory.EnumerateFiles(_catalog.Root, "*.tmp"));
    }

    [Fact]
    public async Task Rebuild_WhileTheIndexIsOpen_SaysItIsInUse()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // only Windows refuses to replace an open file
        }

        var repo = Repo("PaymentsDemo", "public class Refund { }");
        var (_, path) = await IndexBuilder.BuildAsync(_catalog, repo);

        using (IndexStore.Open(path))
        {
            await Assert.ThrowsAsync<IndexInUseException>(() => IndexBuilder.BuildAsync(_catalog, repo));
        }

        Assert.Empty(Directory.EnumerateFiles(_catalog.Root, "*.tmp"));
    }

    [Fact]
    public async Task Freshness_FollowsTheCode()
    {
        var repo = Repo("PaymentsDemo", "public class Refund { }");
        var file = Path.Combine(repo, "Refund.cs");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5)); // written well before the index
        await IndexBuilder.BuildAsync(_catalog, repo);

        Assert.Equal(FreshnessState.Fresh, _catalog.Check(repo).State);

        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(5)); // edited after
        var edited = _catalog.Check(repo);
        Assert.Equal(FreshnessState.Stale, edited.State);
        Assert.Contains("Refund.cs changed", edited.Reason);

        File.Delete(file);
        var deleted = _catalog.Check(repo);
        Assert.Equal(FreshnessState.Stale, deleted.State);
        Assert.Contains("Refund.cs was deleted", deleted.Reason);
    }

    [Fact]
    public async Task Freshness_ANewFileOrConfigChange_IsStale_ButBinAndObjAreIgnored()
    {
        var repo = Repo("PaymentsDemo", "public class Refund { }");
        File.SetLastWriteTimeUtc(Path.Combine(repo, "Refund.cs"), DateTime.UtcNow.AddMinutes(-5));
        await IndexBuilder.BuildAsync(_catalog, repo);

        Directory.CreateDirectory(Path.Combine(repo, "obj"));
        File.WriteAllText(Path.Combine(repo, "obj", "Generated.cs"), "class G { }");
        File.SetLastWriteTimeUtc(Path.Combine(repo, "obj", "Generated.cs"), DateTime.UtcNow.AddMinutes(5));
        Assert.Equal(FreshnessState.Fresh, _catalog.Check(repo).State);

        File.WriteAllText(Path.Combine(repo, "appsettings.json"), "{}");
        File.SetLastWriteTimeUtc(Path.Combine(repo, "appsettings.json"), DateTime.UtcNow.AddMinutes(5));
        Assert.Contains("appsettings.json", _catalog.Check(repo).Reason);
    }

    [Fact]
    public void MigrateLegacy_MovesTheOldIndexUnderItsRepository()
    {
        var repo = Repo("PaymentsDemo");
        var legacy = Path.Combine(_dir, "index.db");
        WriteIndex(legacy, repo);

        var moved = _catalog.MigrateLegacy();

        Assert.Equal(_catalog.PathFor(repo), moved);
        Assert.False(File.Exists(legacy));
        Assert.True(IndexCatalog.SamePath(repo, _catalog.InfoFor(repo)!.RepoPath!));
        Assert.Null(_catalog.MigrateLegacy()); // once
    }

    [Fact]
    public void MigrateLegacy_WithNoRepositoryRecorded_DeletesIt()
    {
        var legacy = Path.Combine(_dir, "index.db");
        WriteIndex(legacy, repo: null);

        Assert.Null(_catalog.MigrateLegacy());
        Assert.False(File.Exists(legacy));
        Assert.Empty(_catalog.List());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Cleaned up with the temp folder eventually.
        }
    }

    private string Repo(string name, string? code = null)
    {
        var path = Path.Combine(_dir, "repos", name);
        Directory.CreateDirectory(path);
        if (code is not null)
        {
            File.WriteAllText(Path.Combine(path, "Refund.cs"), code);
        }

        return path;
    }

    private static void WriteIndex(string path, string? repo)
    {
        using var store = IndexStore.Open(path);
        using var run = store.BeginRun();
        if (repo is not null)
        {
            store.SetMeta("repo_path", repo);
        }

        store.SetMeta("indexed_at", DateTimeOffset.UtcNow.ToString("O"));
        run.Commit();
    }
}
