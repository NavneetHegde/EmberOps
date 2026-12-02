using EmberOps.Indexing.Store;

namespace EmberOps.Indexing.Tests.Store;

public sealed class GitHeadTests : IDisposable
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    private readonly string _dir = Directory.CreateTempSubdirectory("emberops-git-").FullName;

    [Fact]
    public void Read_ABranchWithALooseRef_FromANestedFolder()
    {
        var git = GitDir(_dir);
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        Directory.CreateDirectory(Path.Combine(git, "refs", "heads"));
        File.WriteAllText(Path.Combine(git, "refs", "heads", "main"), Sha + "\n");
        var nested = Directory.CreateDirectory(Path.Combine(_dir, "samples", "PaymentsDemo")).FullName;

        Assert.Equal(Sha, GitHead.Read(nested));
    }

    [Fact]
    public void Read_APackedRef()
    {
        var git = GitDir(_dir);
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/feature/x\n");
        File.WriteAllText(Path.Combine(git, "packed-refs"), $"# pack-refs with: peeled fully-peeled sorted\n{Sha} refs/heads/feature/x\n");

        Assert.Equal(Sha, GitHead.Read(_dir));
    }

    [Fact]
    public void Read_DetachedHead()
    {
        File.WriteAllText(Path.Combine(GitDir(_dir), "HEAD"), Sha + "\n");
        Assert.Equal(Sha, GitHead.Read(_dir));
    }

    [Fact]
    public void Read_AWorktree_UsesTheSharedRefs()
    {
        var main = GitDir(Path.Combine(_dir, "main"));
        Directory.CreateDirectory(Path.Combine(main, "refs", "heads"));
        File.WriteAllText(Path.Combine(main, "refs", "heads", "topic"), Sha);
        var wtGit = Directory.CreateDirectory(Path.Combine(main, "worktrees", "wt")).FullName;
        File.WriteAllText(Path.Combine(wtGit, "HEAD"), "ref: refs/heads/topic\n");
        File.WriteAllText(Path.Combine(wtGit, "commondir"), "../..\n");
        var worktree = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {wtGit}\n");

        Assert.Equal(Sha, GitHead.Read(worktree));
    }

    [Fact]
    public void Read_ABranchWithNoCommits_IsNull()
    {
        var git = GitDir(_dir);
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        Assert.Null(GitHead.Read(_dir));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string GitDir(string folder) => Directory.CreateDirectory(Path.Combine(folder, ".git")).FullName;
}
