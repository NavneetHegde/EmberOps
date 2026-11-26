namespace EmberOps.Indexing.Loading;

/// <summary>Walks a repository's files, skipping build output and tool folders.</summary>
public static class RepoFiles
{
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", ".idea", ".emberops", "node_modules",
    };

    /// <summary>Every file under <paramref name="root"/> matching <paramref name="pattern"/>, outside skipped folders.</summary>
    public static IEnumerable<string> Enumerate(string root, string pattern)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(dir, pattern).Order(StringComparer.Ordinal))
            {
                yield return file;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (!SkippedDirectories.Contains(Path.GetFileName(sub)))
                {
                    pending.Push(sub);
                }
            }
        }
    }

    /// <summary>True if <paramref name="path"/> is a file under <paramref name="root"/> and not inside a skipped folder.</summary>
    public static bool IsRepoSource(string root, string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return false;
        }

        var relative = Path.GetRelativePath(root, path);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            return false;
        }

        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return !segments[..^1].Any(SkippedDirectories.Contains);
    }

    /// <summary>Path relative to <paramref name="root"/> with forward slashes, the form stored in the index and cited in reports.</summary>
    public static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');
}
