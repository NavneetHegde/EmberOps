using System.Xml.Linq;

namespace EmberOps.Execution;

/// <summary>One test from a <c>.trx</c> file.</summary>
public sealed record TestCaseResult(string Name, string Outcome, string? Message);

/// <summary>A <c>dotnet test</c> run: the process result plus the parsed test outcomes.</summary>
public sealed record TestRunResult(CommandResult Command, IReadOnlyList<TestCaseResult> Tests)
{
    public IEnumerable<TestCaseResult> Failed => Tests.Where(t => t.Outcome == "Failed");

    public IEnumerable<TestCaseResult> Passed => Tests.Where(t => t.Outcome == "Passed");
}

/// <summary>
/// Runs <c>dotnet test</c> with a TRX logger and reads which tests passed and failed from the results file.
/// A list of named failures is much clearer evidence than thousands of lines of console output.
/// </summary>
public sealed class DotnetTestRunner(CommandRunner runner)
{
    private static readonly XNamespace Trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    /// <summary>True for <c>dotnet test ...</c>.</summary>
    public static bool IsDotnetTest(CommandRequest request) =>
        Path.GetFileNameWithoutExtension(request.Executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
        && request.Args.Count > 0 && request.Args[0] == "test";

    public async Task<TestRunResult> RunAsync(CommandRequest request, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var resultsDir = Directory.CreateTempSubdirectory("emberops-trx-").FullName;
        try
        {
            var args = request.Args.ToList();
            args.AddRange(["--logger", "trx", "--results-directory", resultsDir]);
            var result = await runner.RunAsync(request with { Args = args }, timeout, ct);

            // One .trx per test project.
            var tests = Directory.EnumerateFiles(resultsDir, "*.trx", SearchOption.AllDirectories)
                .SelectMany(f => Parse(File.ReadAllText(f)))
                .ToList();
            return new TestRunResult(result, tests);
        }
        finally
        {
            try
            {
                Directory.Delete(resultsDir, recursive: true);
            }
            catch (IOException)
            {
                // A test host still holding the file: leave the temp folder behind rather than fail the run.
            }
        }
    }

    /// <summary>Test results from the text of a <c>.trx</c> file.</summary>
    public static IReadOnlyList<TestCaseResult> Parse(string trx)
    {
        var doc = XDocument.Parse(trx);
        return doc.Descendants(Trx + "UnitTestResult")
            .Select(r => new TestCaseResult(
                (string?)r.Attribute("testName") ?? "?",
                (string?)r.Attribute("outcome") ?? "Unknown",
                r.Descendants(Trx + "ErrorInfo").Elements(Trx + "Message").FirstOrDefault()?.Value.Trim()))
            .ToList();
    }
}
