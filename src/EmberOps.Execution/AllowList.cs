namespace EmberOps.Execution;

/// <summary>
/// Commands that are safe to suggest without a warning. Anything else can still run, but only after the
/// developer has seen a warning and approved it explicitly.
/// </summary>
/// <remarks>
/// Matching is on the executable <b>and</b> the first argument, as separate tokens. A string prefix check like
/// <c>command.StartsWith("dotnet test")</c> would also accept <c>dotnet test-evil</c>, or <c>dotnet test; rm -rf /</c>
/// if the command ever reached a shell.
/// </remarks>
public sealed class AllowList
{
    /// <param name="RequiredArg">An argument that must also be present, e.g. <c>--filter</c> so a test run stays targeted.</param>
    public sealed record Rule(string Executable, string FirstArg, string? RequiredArg = null);

    public static IReadOnlyList<Rule> DefaultRules { get; } =
    [
        new("dotnet", "build"),
        new("dotnet", "test", RequiredArg: "--filter"),
        new("git", "log"),
        new("git", "diff"),
        new("git", "blame"),
    ];

    private readonly IReadOnlyList<Rule> _rules;

    public AllowList(IReadOnlyList<Rule>? rules = null) => _rules = rules ?? DefaultRules;

    public bool IsAllowed(CommandRequest request) => Explain(request) is null;

    /// <summary>Null when the command is on the list; otherwise why it isn't, for the warning.</summary>
    public string? Explain(CommandRequest request)
    {
        // A path ("C:\tools\dotnet.exe", "./git") is never on the list: only the bare name resolved from PATH.
        if (request.Executable.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            return $"'{request.Executable}' is a path, not a command name from the allow-list.";
        }

        var exe = Path.GetFileNameWithoutExtension(request.Executable);
        var first = request.Args.Count > 0 ? request.Args[0] : null;
        var rule = _rules.FirstOrDefault(r =>
            r.Executable.Equals(exe, StringComparison.OrdinalIgnoreCase) && string.Equals(r.FirstArg, first, StringComparison.Ordinal));

        if (rule is null)
        {
            return $"'{exe} {first}' is not on the allow-list ({string.Join(", ", _rules.Select(r => $"{r.Executable} {r.FirstArg}"))}).";
        }

        if (rule.RequiredArg is { } required && !request.Args.Any(a => a == required || a.StartsWith(required + "=", StringComparison.Ordinal)))
        {
            return $"'{rule.Executable} {rule.FirstArg}' is only allowed with {required}.";
        }

        return null;
    }
}
