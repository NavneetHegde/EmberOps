using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EmberOps.Indexing.Store;

/// <summary>What one index file holds, read from its <c>meta</c> table.</summary>
public sealed record IndexInfo(
    string DatabasePath,
    string? RepoPath,
    string? Solution,
    string? Mode,
    long Files,
    long Symbols,
    DateTimeOffset? IndexedAt,
    string? GitHead);

/// <summary>
/// One code index per repository, under <c>.emberops/indexes/</c>. A repository's file is named after its folder and
/// a hash of its normalized full path (<c>paymentsdemo-1a2b3c4d5e6f.db</c>), so finding it is a calculation, and
/// indexing one repository never touches another's index.
/// </summary>
public sealed class IndexCatalog
{
    /// <summary>Relative to the current directory, like the rest of <c>.emberops/</c>.</summary>
    public const string DefaultRoot = ".emberops/indexes";

    /// <summary>The single index used before the catalog. <see cref="MigrateLegacy"/> moves it in.</summary>
    public const string DefaultLegacyPath = ".emberops/index.db";

    private const int HashChars = 12;

    private readonly string _legacyPath;

    public IndexCatalog(string? root = null, string? legacyPath = null)
    {
        Root = Path.GetFullPath(root ?? DefaultRoot);
        _legacyPath = Path.GetFullPath(legacyPath ?? DefaultLegacyPath);
    }

    /// <summary>Full path of the folder holding the index files.</summary>
    public string Root { get; }

    /// <summary>
    /// The repository folder for <paramref name="repo"/>: the folder itself, or the folder of a <c>.sln</c>,
    /// <c>.slnx</c> or <c>.csproj</c> file. Full path, no trailing separator.
    /// </summary>
    public static string RepoRoot(string repo)
    {
        var full = Path.GetFullPath(repo.Trim().Trim('"'));
        var folder = File.Exists(full) ? Path.GetDirectoryName(full)! : full;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }

    /// <summary>True when both name the same repository folder (case-insensitive on Windows).</summary>
    public static bool SamePath(string a, string b) =>
        string.Equals(RepoRoot(a), RepoRoot(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The file name (without <c>.db</c>) for a repository: <c>&lt;folder&gt;-&lt;hash&gt;</c>.</summary>
    public static string KeyFor(string repo)
    {
        var root = RepoRoot(repo);
        var normalized = OperatingSystem.IsWindows() ? root.ToLowerInvariant() : root;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..HashChars].ToLowerInvariant();
        return $"{Slug(Path.GetFileName(root))}-{hash}";
    }

    /// <summary>Where the index for <paramref name="repo"/> lives, whether or not it exists yet.</summary>
    public string PathFor(string repo) => Path.Combine(Root, KeyFor(repo) + ".db");

    /// <summary>The index file for <paramref name="repo"/>, or null when it hasn't been indexed.</summary>
    public string? Find(string repo)
    {
        var path = PathFor(repo);
        return File.Exists(path) ? path : null;
    }

    /// <summary>The index for <paramref name="repo"/>, or null when it hasn't been indexed.</summary>
    public IndexInfo? InfoFor(string repo) => Find(repo) is { } path ? ReadInfo(path) : null;

    /// <summary>Every index in the catalog, most recently built first. Unreadable files are skipped.</summary>
    public IReadOnlyList<IndexInfo> List()
    {
        if (!Directory.Exists(Root))
        {
            return [];
        }

        var list = new List<IndexInfo>();
        foreach (var path in Directory.EnumerateFiles(Root, "*.db"))
        {
            try
            {
                list.Add(ReadInfo(path));
            }
            catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                // A file being written or not an index: leave it out of the list.
            }
        }

        return list.OrderByDescending(i => i.IndexedAt ?? DateTimeOffset.MinValue).ToList();
    }

    /// <summary>The only index in the catalog, or null when there are none or several.</summary>
    public IndexInfo? Only() => List() is [var only] ? only : null;

    public static IndexInfo ReadInfo(string path)
    {
        using var store = IndexStore.Open(path);
        return new IndexInfo(
            store.DatabasePath,
            store.GetMeta("repo_path"),
            store.GetMeta("solution"),
            store.GetMeta("mode"),
            store.Count("files"),
            store.Count("symbols"),
            DateTimeOffset.TryParse(store.GetMeta("indexed_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null,
            store.GetMeta("git_head"));
    }

    /// <summary>Is the index for <paramref name="repo"/> missing, up to date, or older than the code?</summary>
    public IndexFreshness Check(string repo) =>
        InfoFor(repo) is { } info ? IndexFreshness.Check(info, RepoRoot(repo)) : IndexFreshness.Missing;

    /// <summary>
    /// Moves the pre-catalog <c>.emberops/index.db</c> into the catalog under its repository's name. Does nothing
    /// when there's no legacy file. A legacy file with no repository recorded, or for a repository the catalog
    /// already has, is deleted: it can't be used.
    /// </summary>
    /// <returns>The catalog path it was moved to, or null.</returns>
    public string? MigrateLegacy()
    {
        if (!File.Exists(_legacyPath))
        {
            return null;
        }

        string? repo;
        using (var store = IndexStore.Open(_legacyPath))
        {
            repo = store.GetMeta("repo_path");
        } // closed before the move: Windows won't move an open file

        if (repo is null || File.Exists(PathFor(repo)))
        {
            File.Delete(_legacyPath);
            return null;
        }

        var target = PathFor(repo);
        Directory.CreateDirectory(Root);
        File.Move(_legacyPath, target);
        return target;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.ToLowerInvariant())
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' ? c : '-');
        }

        var slug = sb.ToString().Trim('-', '.');
        return slug.Length == 0 ? "repo" : slug;
    }
}
