using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace EmberOps.Indexing.Loading;

/// <summary>How the source was loaded, which decides what the index can contain.</summary>
public enum LoadMode
{
    /// <summary>Loaded through MSBuildWorkspace: symbols are resolved, so call edges and implements edges exist.</summary>
    Semantic,

    /// <summary>Parsed file by file: types, methods, line ranges and literals only.</summary>
    SyntaxOnly,
}

/// <summary>One C# file to index. <see cref="Model"/> is null in syntax-only mode.</summary>
public sealed record SourceDocument(string FilePath, string Project, SyntaxTree Tree, SemanticModel? Model);

/// <summary>The result of <see cref="SolutionLoader.LoadAsync"/>.</summary>
/// <param name="FallbackReason">Why semantic loading wasn't used. Null in semantic mode.</param>
/// <param name="Diagnostics">Every workspace diagnostic and fallback message, in order.</param>
public sealed record LoadResult(
    LoadMode Mode,
    string RepoRoot,
    string? SolutionPath,
    IReadOnlyList<SourceDocument> Documents,
    IReadOnlyList<string> Diagnostics,
    string? FallbackReason);

/// <summary>
/// Loads a repository's C# code: semantically through <see cref="MSBuildWorkspace"/> when it can,
/// and by parsing every <c>*.cs</c> file when it can't.
/// </summary>
/// <remarks>
/// MSBuildWorkspace evaluates projects in a separate BuildHost process using the SDK that the indexed
/// repo's <c>global.json</c> selects, so no <c>MSBuildLocator</c> call is needed (build plan item 9).
/// </remarks>
public static class SolutionLoader
{
    /// <summary>How long semantic loading may take before falling back to syntax-only.</summary>
    private static readonly TimeSpan SemanticTimeout = TimeSpan.FromMinutes(2);

    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    /// <param name="path">The repository folder, or a <c>.sln</c>/<c>.slnx</c> file directly.</param>
    /// <param name="log">Called for each diagnostic as it happens. Also collected into <see cref="LoadResult.Diagnostics"/>.</param>
    public static async Task<LoadResult> LoadAsync(string path, Action<string>? log = null, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(path);
        var (root, solution) = File.Exists(fullPath)
            ? (Path.GetDirectoryName(fullPath)!, fullPath)
            : (fullPath, null);

        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Repository folder not found: {root}");
        }

        var diagnostics = new List<string>();
        void Log(string message)
        {
            // The workspace raises failures from its own threads.
            lock (diagnostics)
            {
                diagnostics.Add(message);
            }

            log?.Invoke(message);
        }

        solution ??= FindSolution(root, Log);

        string reason;
        if (solution is null)
        {
            reason = "no .sln or .slnx file in the folder";
        }
        else
        {
            // The build host can hang (seen once on Nov 26, right after a `dotnet build`). A slow syntax-only
            // index beats a stuck one, so semantic loading gets a deadline.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(SemanticTimeout);
            try
            {
                var documents = await LoadSemanticAsync(solution, root, Log, deadline.Token);
                if (documents.Count > 0)
                {
                    return new LoadResult(LoadMode.Semantic, root, solution, documents, diagnostics, null);
                }

                reason = "the solution opened but produced no C# documents";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                reason = $"MSBuildWorkspace took longer than {SemanticTimeout.TotalSeconds:N0} s";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                reason = $"MSBuildWorkspace failed: {ex.Message}";
            }
        }

        Log($"Falling back to syntax-only parsing: {reason}");
        var parsed = await LoadSyntaxOnlyAsync(root, ct);
        return new LoadResult(LoadMode.SyntaxOnly, root, solution, parsed, diagnostics, reason);
    }

    private static string? FindSolution(string root, Action<string> log)
    {
        var candidates = Directory.EnumerateFiles(root, "*.slnx")
            .Concat(Directory.EnumerateFiles(root, "*.sln"))
            .ToList();

        if (candidates.Count > 1)
        {
            log($"Several solution files found; using {Path.GetFileName(candidates[0])}.");
        }

        return candidates.FirstOrDefault();
    }

    private static async Task<List<SourceDocument>> LoadSemanticAsync(
        string solutionPath, string root, Action<string> log, CancellationToken ct)
    {
        using var workspace = MSBuildWorkspace.Create();

        // Keep going on partial loads: a project that fails to load still lets the others be indexed.
        using var _ = workspace.RegisterWorkspaceFailedHandler(
            e => log($"{e.Diagnostic.Kind}: {e.Diagnostic.Message}"));

        var solution = await workspace.OpenSolutionAsync(solutionPath, cancellationToken: ct);

        var documents = new List<SourceDocument>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects)
        {
            if (project.Language != LanguageNames.CSharp)
            {
                continue;
            }

            var compilation = await project.GetCompilationAsync(ct);
            if (compilation is null)
            {
                log($"No compilation for project {project.Name}; skipped.");
                continue;
            }

            // The compilation also holds generated files (obj/GlobalUsings.g.cs, source generators).
            // Only real files in the repo are indexed. A multi-targeted project shows up once per
            // target framework, so each file is taken the first time it's seen.
            foreach (var tree in compilation.SyntaxTrees)
            {
                if (RepoFiles.IsRepoSource(root, tree.FilePath) && seen.Add(tree.FilePath))
                {
                    documents.Add(new SourceDocument(tree.FilePath, project.Name, tree, compilation.GetSemanticModel(tree)));
                }
            }
        }

        return documents;
    }

    private static async Task<List<SourceDocument>> LoadSyntaxOnlyAsync(string root, CancellationToken ct)
    {
        var documents = new List<SourceDocument>();
        foreach (var file in RepoFiles.Enumerate(root, "*.cs"))
        {
            var text = await File.ReadAllTextAsync(file, ct);
            var tree = CSharpSyntaxTree.ParseText(text, ParseOptions, path: file, cancellationToken: ct);
            documents.Add(new SourceDocument(file, FindProjectName(root, file), tree, null));
        }

        return documents;
    }

    /// <summary>Name of the nearest <c>.csproj</c> above the file, or empty if there is none inside the repo.</summary>
    private static string FindProjectName(string root, string file)
    {
        for (var dir = Path.GetDirectoryName(file); dir is not null && dir.Length >= root.Length; dir = Path.GetDirectoryName(dir))
        {
            var project = Directory.EnumerateFiles(dir, "*.csproj").FirstOrDefault();
            if (project is not null)
            {
                return Path.GetFileNameWithoutExtension(project);
            }
        }

        return string.Empty;
    }
}
