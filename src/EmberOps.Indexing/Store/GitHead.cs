namespace EmberOps.Indexing.Store;

/// <summary>
/// The commit a working tree is on, read from the files under <c>.git</c>: no <c>git</c> process, so it's cheap and
/// works where git isn't installed. Handles a nested folder, a worktree (<c>.git</c> file) and packed refs.
/// </summary>
public static class GitHead
{
    /// <summary>The 40-character commit ID, or null when the folder isn't in a git repository or HEAD can't be read.</summary>
    public static string? Read(string folder)
    {
        try
        {
            return GitDir(folder) is { } gitDir ? Resolve(gitDir) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? GitDir(string folder)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(folder)); dir is not null; dir = dir.Parent)
        {
            var dotGit = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(dotGit))
            {
                return dotGit;
            }

            if (File.Exists(dotGit))
            {
                // A worktree or submodule: ".git" is a file with "gitdir: <path>".
                var line = File.ReadLines(dotGit).FirstOrDefault() ?? "";
                return line.StartsWith("gitdir:", StringComparison.Ordinal)
                    ? Path.GetFullPath(line["gitdir:".Length..].Trim(), dir.FullName)
                    : null;
            }
        }

        return null;
    }

    private static string? Resolve(string gitDir)
    {
        var head = Path.Combine(gitDir, "HEAD");
        if (!File.Exists(head))
        {
            return null;
        }

        var text = File.ReadAllText(head).Trim();
        if (!text.StartsWith("ref:", StringComparison.Ordinal))
        {
            return text; // detached HEAD
        }

        var name = text["ref:".Length..].Trim();

        // A worktree keeps its own HEAD but shares refs with the main repository, named in "commondir".
        var commonFile = Path.Combine(gitDir, "commondir");
        var common = File.Exists(commonFile) ? Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDir) : gitDir;

        foreach (var dir in new[] { gitDir, common })
        {
            var loose = Path.Combine(dir, name.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(loose))
            {
                return File.ReadAllText(loose).Trim();
            }
        }

        var packed = Path.Combine(common, "packed-refs");
        if (File.Exists(packed))
        {
            foreach (var line in File.ReadLines(packed))
            {
                var space = line.IndexOf(' ');
                if (space == 40 && line.AsSpan(space + 1).SequenceEqual(name))
                {
                    return line[..40];
                }
            }
        }

        return null; // a branch with no commits yet
    }
}
