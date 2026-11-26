namespace EmberOps.Execution.Tests;

public sealed class CommandRequestTests
{
    [Fact]
    public void Parse_SplitsOnWhitespace_AndHonoursQuotes()
    {
        var r = CommandRequest.Parse("dotnet test --filter \"FullyQualifiedName~Refund Tests\"", ".", "why");

        Assert.Equal("dotnet", r.Executable);
        Assert.Equal(["test", "--filter", "FullyQualifiedName~Refund Tests"], r.Args);
        Assert.Equal("dotnet test --filter \"FullyQualifiedName~Refund Tests\"", r.Display);
    }

    [Fact]
    public void Parse_ShellOperators_AreJustArguments()
    {
        // No shell: "&&" is passed to dotnet as a literal argument, so it can't chain a second command.
        var r = CommandRequest.Parse("dotnet test --filter X && rm -rf /", ".", "why");

        Assert.Equal("dotnet", r.Executable);
        Assert.Contains("&&", r.Args);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("dotnet \"unclosed")]
    public void Parse_Invalid_Throws(string line) =>
        Assert.Throws<FormatException>(() => CommandRequest.Parse(line, ".", "why"));
}

public sealed class AllowListTests
{
    private static CommandRequest Cmd(string line) => CommandRequest.Parse(line, ".", "why");

    [Theory]
    [InlineData("dotnet build")]
    [InlineData("dotnet test --filter Refund")]
    [InlineData("dotnet test --filter=Refund")]
    [InlineData("git log -5 --oneline")]
    [InlineData("git diff HEAD~1")]
    [InlineData("git blame src/Payments/TransactionLookup.cs")]
    [InlineData("dotnet.exe build")]
    public void Allowed(string line) => Assert.True(new AllowList().IsAllowed(Cmd(line)));

    [Theory]
    [InlineData("dotnet test")]                       // needs --filter
    [InlineData("dotnet test-evil --filter x")]       // a prefix match would accept this
    [InlineData("dotnet run")]
    [InlineData("git push")]
    [InlineData("rm -rf /")]
    [InlineData(@"C:\tools\dotnet.exe build")]        // a path, not the command from PATH
    [InlineData("./git log")]
    [InlineData("powershell -c dotnet build")]
    public void NotAllowed(string line) => Assert.NotNull(new AllowList().Explain(Cmd(line)));
}

public sealed class CommandRunnerTests
{
    [Fact]
    public async Task Run_CapturesStdout_AndExitCode()
    {
        var result = await new CommandRunner().RunAsync(new CommandRequest("dotnet", ["--version"], Directory.GetCurrentDirectory(), "test"));

        Assert.True(result.Succeeded);
        Assert.Matches(@"^\d+\.\d+\.\d+", result.Stdout.Trim());
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task Run_Failure_CapturesStderr()
    {
        var result = await new CommandRunner().RunAsync(new CommandRequest("dotnet", ["no-such-command-xyz"], Directory.GetCurrentDirectory(), "test"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Stdout + result.Stderr));
    }

    [Fact]
    public async Task Run_Timeout_KillsTheProcess()
    {
        var sleep = OperatingSystem.IsWindows()
            ? new CommandRequest("ping", ["-n", "30", "127.0.0.1"], ".", "test")
            : new CommandRequest("sleep", ["30"], ".", "test");

        var started = DateTime.UtcNow;
        var result = await new CommandRunner().RunAsync(sleep, TimeSpan.FromSeconds(1));

        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Run_KeepsOnlyTheLastLines()
    {
        // "dotnet --help" prints dozens of lines; keep 5.
        var result = await new CommandRunner { MaxLines = 5 }.RunAsync(new CommandRequest("dotnet", ["--help"], ".", "test"));

        Assert.True(result.Stdout.Split('\n').Length <= 5);
        Assert.True(result.TruncatedLines > 0);
    }
}

public sealed class DotnetTestRunnerTests
{
    [Fact]
    public void Parse_Trx_ReadsOutcomesAndFailureMessages()
    {
        const string trx = """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testName="Payments.Tests.RefundProcessorTests.Refund_WhenLookupReturnsPriorSale_DoesNotMarkCompleted" outcome="Failed">
                  <Output><ErrorInfo><Message>Assert.NotEqual() Failure: Values are equal</Message></ErrorInfo></Output>
                </UnitTestResult>
                <UnitTestResult testName="Payments.Tests.RefundProcessorTests.Refund_NoPriorSale_SendsToConnector" outcome="Passed" />
              </Results>
            </TestRun>
            """;

        var tests = DotnetTestRunner.Parse(trx);

        Assert.Equal(2, tests.Count);
        Assert.Equal("Failed", tests[0].Outcome);
        Assert.Equal("Assert.NotEqual() Failure: Values are equal", tests[0].Message);
        Assert.Equal("Passed", tests[1].Outcome);
        Assert.Null(tests[1].Message);
    }

    [Theory]
    [InlineData("dotnet test --filter X", true)]
    [InlineData("dotnet build", false)]
    [InlineData("git log", false)]
    public void IsDotnetTest(string line, bool expected) =>
        Assert.Equal(expected, DotnetTestRunner.IsDotnetTest(CommandRequest.Parse(line, ".", "why")));
}
