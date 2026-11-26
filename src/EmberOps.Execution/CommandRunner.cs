using System.Diagnostics;
using System.Text;

namespace EmberOps.Execution;

/// <summary>A command to run: an executable and its arguments, never one shell string.</summary>
/// <param name="Reason">Why the agent wants it run, shown to the developer.</param>
public sealed record CommandRequest(string Executable, IReadOnlyList<string> Args, string WorkingDir, string Reason)
{
    /// <summary>For display only: <c>dotnet test --filter Refund</c>. Never executed as text.</summary>
    public string Display => string.Join(' ', new[] { Executable }.Concat(Args).Select(Quote));

    /// <summary>
    /// Splits a command line into executable and arguments: whitespace separates, double quotes group,
    /// <c>\"</c> is a literal quote. No variables, pipes or redirection: those mean nothing without a shell.
    /// </summary>
    /// <exception cref="FormatException">Empty, or an unclosed quote.</exception>
    public static CommandRequest Parse(string commandLine, string workingDir, string reason)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        var hasToken = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (c == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
            {
                sb.Append('"');
                i++;
                hasToken = true;
            }
            else if (c == '"')
            {
                quoted = !quoted;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (hasToken)
                {
                    parts.Add(sb.ToString());
                    sb.Clear();
                    hasToken = false;
                }
            }
            else
            {
                sb.Append(c);
                hasToken = true;
            }
        }

        if (quoted)
        {
            throw new FormatException("The command has an unclosed quote.");
        }

        if (hasToken)
        {
            parts.Add(sb.ToString());
        }

        return parts.Count == 0
            ? throw new FormatException("The command is empty.")
            : new CommandRequest(parts[0], parts[1..], workingDir, reason);
    }

    private static string Quote(string arg) =>
        arg.Length == 0 || arg.Any(char.IsWhiteSpace) || arg.Contains('"') ? $"\"{arg.Replace("\"", "\\\"")}\"" : arg;
}

/// <summary>What a command did. Output is capped to the last lines; <see cref="TruncatedLines"/> says how many were dropped.</summary>
public sealed record CommandResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    TimeSpan Duration,
    bool TimedOut,
    int TruncatedLines = 0)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

/// <summary>
/// Runs a process without a shell: arguments go through <see cref="ProcessStartInfo.ArgumentList"/>, so there is
/// no quoting to get wrong and no <c>;</c> or <c>&amp;&amp;</c> that could chain a second command.
/// </summary>
public sealed class CommandRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Keep this many of the last lines of each stream. Test failures and errors come at the end.</summary>
    public int MaxLines { get; init; } = 2_000;

    public async Task<CommandResult> RunAsync(CommandRequest request, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(request.Executable)
        {
            WorkingDirectory = request.WorkingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in request.Args)
        {
            psi.ArgumentList.Add(arg);
        }

        // Keep tool output plain: no colour codes, no "welcome to .NET" banner, no telemetry.
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["GIT_PAGER"] = "cat";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";

        var stdout = new TailBuffer(MaxLines);
        var stderr = new TailBuffer(MaxLines);
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

        // Both streams are read at the same time, through events. Reading stdout to the end before stderr
        // deadlocks once the child fills stderr's pipe buffer and blocks waiting for someone to read it.
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.Add(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.Add(e.Data); };

        var started = Stopwatch.StartNew();
        process.Start();
        process.StandardInput.Close(); // nothing to type: a command that waits for input fails instead of hanging
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? DefaultTimeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;

            // The whole tree: dotnet test starts a test host and build servers that would outlive the parent.
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            await process.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
        }

        // WaitForExitAsync returns after the output events have drained, so the buffers are complete here.
        return new CommandResult(
            timedOut ? -1 : process.ExitCode,
            stdout.ToString(),
            stderr.ToString(),
            started.Elapsed,
            timedOut,
            stdout.Dropped + stderr.Dropped);
    }

    /// <summary>The last N lines of a stream, thread-safe (the two streams' events run on pool threads).</summary>
    private sealed class TailBuffer(int max)
    {
        private readonly Queue<string> _lines = new();
        private readonly Lock _gate = new();

        public int Dropped { get; private set; }

        public void Add(string line)
        {
            lock (_gate)
            {
                _lines.Enqueue(line);
                if (_lines.Count > max)
                {
                    _lines.Dequeue();
                    Dropped++;
                }
            }
        }

        public override string ToString()
        {
            lock (_gate)
            {
                return string.Join('\n', _lines);
            }
        }
    }
}
