using System.Globalization;
using System.Text;
using System.Text.Json;
using EmberOps.Agent.Case;
using EmberOps.Agent.Human;
using EmberOps.Agent.Reporting;
using EmberOps.Core.Evidence;
using EmberOps.Execution;
using EmberOps.Redaction;
using EmberOps.Reports;

namespace EmberOps.Agent.Tools;

/// <summary>What the tools that involve the developer need: where to store answers, and how to run commands.</summary>
/// <param name="WorkingDir">Where approved commands run: the repository root.</param>
public sealed record Interaction(
    CaseStore Store,
    Redactor Redactor,
    string WorkingDir,
    CommandRunner Runner,
    AllowList AllowList,
    TimeSpan? CommandTimeout = null);

/// <summary>
/// Handlers for <c>request_evidence</c>, <c>propose_command</c> and <c>finish_investigation</c>.
/// </summary>
/// <remarks>
/// With a human channel, the pausing tools <b>await</b> it and return its answer: the loop continues as if the tool
/// were slow. Without one (dry-run, Day 4 tests), they return a pause and the loop stops.
/// </remarks>
internal static class HumanTools
{
    /// <summary>Lines of command output shown to the model; the full (capped, redacted) output is an evidence file.</summary>
    private const int ShownOutputLines = 80;

    /// <summary>Lines of an attached non-log file shown to the model.</summary>
    private const int ShownFileLines = 200;

    public static async Task<ToolResult> RequestEvidenceAsync(JsonElement args, ToolContext ctx, Interaction? interaction, LogWorkspace logs, CancellationToken ct)
    {
        var items = Args.RequiredArray(args, "questions").EnumerateArray().ToList();
        if (items.Count is < 1 or > 3) throw new ToolArgumentException("ask 1 to 3 questions.");

        var cf = ctx.Case;
        var step = cf.Steps.Count + 1;
        var questions = new List<Question>();
        foreach (var q in items)
        {
            var question = new Question($"Q{cf.OpenQuestions.Count + 1}", Args.RequiredString(q, "question"),
                Args.RequiredString(q, "why"), Args.OptionalString(q, "kind") ?? "fact");
            cf.OpenQuestions.Add(new OpenQuestion(question.Id, question.Text, question.Why, question.Kind, step));
            questions.Add(question);
        }

        if (ctx.Human is null || interaction is null)
        {
            return new ToolResult("The questions were sent to the developer. Their answers will arrive as new evidence items.",
                $"request_evidence: {items.Count} questions", PausesFor: PauseKind.Evidence);
        }

        var answers = await ctx.Human.AskAsync(questions, ct);
        var sb = new StringBuilder("Developer answers:\n");
        var answered = 0;
        foreach (var question in questions)
        {
            var answer = answers.FirstOrDefault(a => a.QuestionId == question.Id) ?? Answer.Skip(question.Id);
            sb.Append(question.Id).Append(' ').Append(question.Text).Append('\n');

            if (answer.Skipped)
            {
                Update(cf, question.Id, "(skipped)", null);
                sb.AppendLine("-> skipped: the developer doesn't know or chose not to answer.");
                continue;
            }

            answered++;
            sb.AppendLine(answer.FilePath is not null
                ? AddFileAnswer(cf, question, answer.FilePath, interaction, logs)
                : AddTextAnswer(cf, question, answer.Text!, interaction));
        }

        return new ToolResult(sb.ToString(), $"request_evidence: {answered} of {questions.Count} answered");
    }

    public static async Task<ToolResult> ProposeCommandAsync(JsonElement args, ToolContext ctx, Interaction? interaction, CancellationToken ct)
    {
        var command = Args.RequiredString(args, "command");
        var reason = Args.RequiredString(args, "reason");
        if (ctx.Human is null || interaction is null)
        {
            return new ToolResult("The command was proposed to the developer. Its output will arrive as a new evidence item if approved.",
                $"propose_command: {ToolResult.Truncate(command, 80)}", PausesFor: PauseKind.Command);
        }

        CommandRequest request;
        try
        {
            request = CommandRequest.Parse(command, interaction.WorkingDir, reason);
        }
        catch (FormatException ex)
        {
            throw new ToolArgumentException($"'command' can't be parsed: {ex.Message}");
        }

        // The command came from the model, which may have copied it from a log line or a ticket: untrusted text.
        // A person sees every command before it runs; the allow-list only decides whether they see a warning.
        var warning = interaction.AllowList.Explain(request);
        var decision = await ctx.Human.ApproveAsync(request, warning is null, warning, ct);
        if (decision.Kind == CommandDecisionKind.Deny)
        {
            return new ToolResult($"Developer denied this command: {request.Display}. Choose another way to test the hypothesis.",
                $"propose_command: denied {ToolResult.Truncate(request.Display, 60)}");
        }

        if (decision.Kind == CommandDecisionKind.Edit && decision.Edited is { } edited)
        {
            request = edited with { WorkingDir = interaction.WorkingDir, Reason = reason };
        }

        string output;
        string headline;
        try
        {
            (output, headline) = DotnetTestRunner.IsDotnetTest(request)
                ? Describe(await new DotnetTestRunner(interaction.Runner).RunAsync(request, interaction.CommandTimeout, ct))
                : Describe(await interaction.Runner.RunAsync(request, interaction.CommandTimeout, ct));
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return ToolResult.Error($"'{request.Executable}' could not be started: {ex.Message}");
        }

        var text = interaction.Redactor.Redact($"$ {request.Display}\n{output}").Text;
        var id = ctx.Case.NextEvidenceId();
        var path = WriteEvidence(ctx.Case, interaction, id, "command.txt", text);
        ctx.Case.Evidence.Add(new EvidenceItem(id, EvidenceKind.CommandOutput, request.Display, path, DateTimeOffset.UtcNow));
        ctx.Case.EvidenceNotes[id.ToString()] = $"output of `{request.Display}`: {headline}";

        var shown = string.Join('\n', text.Split('\n').TakeLast(ShownOutputLines));
        return new ToolResult($"Command output saved as {id} ({headline}).\n{shown}", $"propose_command: {id} {headline}");
    }

    /// <summary>
    /// Validates the report's citations. The first time any ref is bad, the list goes back to the model as an
    /// error and it may call again; the second time, the report is accepted and the bad refs are marked ⚠️.
    /// </summary>
    public static ToolResult Finish(JsonElement args, ToolContext ctx, CodeIndex? code)
    {
        var status = Args.RequiredString(args, "status");
        _ = Args.RequiredString(args, "summary");
        if (status is not ("likely_cause" or "confirmed_cause" or "blocked"))
        {
            throw new ToolArgumentException("status must be likely_cause, confirmed_cause or blocked.");
        }

        if (!args.TryGetProperty("still_unknown", out var unknown) || unknown.ValueKind != JsonValueKind.Array)
        {
            throw new ToolArgumentException("'still_unknown' must be an array (it may be empty).");
        }

        var report = InvestigationReport.FromJson(args);
        var problems = new CitationValidator(new CaseCitationSource(ctx.Case, code?.Queries)).Validate(report);
        if (problems.Count > 0 && ctx.Case.FinishRejections == 0)
        {
            ctx.Case.FinishRejections++;
            var list = string.Join('\n', problems.Select(p => $"- {p.Ref}: {p.Problem}"));
            return ToolResult.Error(
                $"The report cites references that don't exist:\n{list}\nFix or remove them and call finish_investigation again. " +
                "Code refs are repo-relative paths with lines inside the file (src/Payments/X.cs:40-52); log refs are E-002:L118.");
        }

        var note = problems.Count == 0 ? "All citations verified." : $"{problems.Count} citations could not be verified and are marked in the report.";
        return new ToolResult($"Report received. {note}", $"finish_investigation: {status}", IsFinal: true) { Report = args.Clone() };
    }

    private static string AddTextAnswer(CaseFile cf, Question question, string text, Interaction interaction)
    {
        var id = cf.NextEvidenceId();
        var redacted = interaction.Redactor.Redact(text.Trim()).Text;
        var path = WriteEvidence(cf, interaction, id, "answer.txt", $"Q: {question.Text}\nA: {redacted}\n");
        cf.Evidence.Add(new EvidenceItem(id, EvidenceKind.DeveloperAnswer, $"answer to {question.Id}", path, DateTimeOffset.UtcNow));
        cf.EvidenceNotes[id.ToString()] = $"developer answer to {question.Id}: {ToolResult.Truncate(redacted, 120)}";
        Update(cf, question.Id, redacted, id);
        return $"-> {id}: {redacted}";
    }

    /// <summary>A file answer is copied into the case. A log goes through the Day 3 parsers; anything else is shown as text.</summary>
    private static string AddFileAnswer(CaseFile cf, Question question, string filePath, Interaction interaction, LogWorkspace logs)
    {
        if (!File.Exists(filePath))
        {
            return AddTextAnswer(cf, question, $"(the developer pointed to a file that doesn't exist: {Path.GetFileName(filePath)})", interaction);
        }

        var id = cf.NextEvidenceId();
        var copy = Path.Combine(interaction.Store.DirectoryFor(cf.Id), "evidence", $"{id}-{Path.GetFileName(filePath)}");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(filePath, copy, overwrite: true);

        if (logs.TryAdd(id, copy) is { } log)
        {
            cf.Evidence.Add(new EvidenceItem(id, EvidenceKind.Log, log.Name, copy, DateTimeOffset.UtcNow));
            cf.EvidenceNotes[id.ToString()] = $"{log.Format} log attached by the developer, {log.EventCount:N0} events";
            Update(cf, question.Id, $"attached log {log.Name}", id);
            return $"-> {id}: attached log {Path.GetFileName(filePath)} ({log.Format}, {log.EventCount:N0} events). Use search_logs or get_log_context on {id}.";
        }

        var lines = File.ReadLines(copy).Take(ShownFileLines).ToList();
        var text = interaction.Redactor.Redact(string.Join('\n', lines)).Text;
        cf.Evidence.Add(new EvidenceItem(id, EvidenceKind.DeveloperAnswer, Path.GetFileName(filePath), copy, DateTimeOffset.UtcNow));
        cf.EvidenceNotes[id.ToString()] = $"file attached by the developer for {question.Id}";
        Update(cf, question.Id, $"attached file {Path.GetFileName(filePath)}", id);
        return $"-> {id}: attached file {Path.GetFileName(filePath)}:\n{text}";
    }

    private static void Update(CaseFile cf, string questionId, string answer, EvidenceId? evidence)
    {
        var i = cf.OpenQuestions.FindIndex(q => q.Id == questionId);
        if (i >= 0)
        {
            cf.OpenQuestions[i] = cf.OpenQuestions[i] with { Answer = answer, AnswerEvidence = evidence };
        }
    }

    private static string WriteEvidence(CaseFile cf, Interaction interaction, EvidenceId id, string suffix, string text)
    {
        var path = Path.Combine(interaction.Store.DirectoryFor(cf.Id), "evidence", $"{id}-{suffix}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static (string Output, string Headline) Describe(TestRunResult run)
    {
        var (output, headline) = Describe(run.Command);
        if (run.Tests.Count == 0)
        {
            return (output, headline + ", no test results found");
        }

        var failed = run.Failed.ToList();
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Tests: {run.Passed.Count()} passed, {failed.Count} failed, {run.Tests.Count} total.");
        foreach (var t in failed)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"FAILED {t.Name}: {ToolResult.Truncate(t.Message?.ReplaceLineEndings(" ") ?? "", 400)}");
        }

        foreach (var t in run.Passed)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"passed {t.Name}");
        }

        sb.Append(output);
        return (sb.ToString(), $"{run.Passed.Count()} passed, {failed.Count} failed");
    }

    private static (string Output, string Headline) Describe(CommandResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"exit code {r.ExitCode}{(r.TimedOut ? " (timed out, process tree killed)" : "")}, {r.Duration.TotalSeconds:0.0} s");
        if (r.TruncatedLines > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"[{r.TruncatedLines:N0} earlier output lines dropped]");
        }

        if (r.Stdout.Length > 0) sb.AppendLine("--- stdout ---").AppendLine(r.Stdout);
        if (r.Stderr.Length > 0) sb.AppendLine("--- stderr ---").AppendLine(r.Stderr);
        return (sb.ToString(), r.TimedOut ? "timed out" : $"exit {r.ExitCode}");
    }
}
