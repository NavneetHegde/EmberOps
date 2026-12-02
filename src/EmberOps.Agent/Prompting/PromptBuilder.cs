using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Core.Investigation;
using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Prompting;

/// <summary>The messages for one request, and what went into them.</summary>
/// <param name="FullSteps">How many recent steps were sent as complete tool-call pairs.</param>
/// <param name="LedgerSteps">How many older steps were folded into the one-line step ledger.</param>
public sealed record PromptBuild(IReadOnlyList<ChatMessage> Messages, int EstimatedTokens, int FullSteps, int LedgerSteps);

/// <summary>
/// Rebuilds the prompt from the case file every step. The case file is the memory, not a growing chat history,
/// so step 20 costs about what step 2 does.
/// </summary>
/// <remarks>
/// Message order, stable parts first so a provider's prompt cache can reuse the prefix:
/// <list type="number">
/// <item>System prompt (embedded resource: byte-identical every time).</item>
/// <item>Ticket facts.</item>
/// <item>Current hypotheses.</item>
/// <item>Evidence ledger and open questions, one line each.</item>
/// <item>Step ledger: one line per step older than the last <see cref="CaseLimits.FullSteps"/>.</item>
/// <item>The last steps as real pairs: an assistant message with its tool calls, then one tool message per call ID.</item>
/// <item>Status: steps left, and a reminder when <c>update_hypotheses</c> is overdue.</item>
/// </list>
/// </remarks>
public sealed class PromptBuilder(CaseStore store)
{
    public const string ToolReminder = "Respond by calling exactly one tool. If you are done, call finish_investigation.";

    public static string SystemPrompt { get; } = LoadSystemPrompt();

    /// <param name="tools">Counted in the token estimate; sent separately in <see cref="ChatOptions.Tools"/>.</param>
    /// <param name="finalInstruction">Appended as the last user message (force-conclude uses this).</param>
    public PromptBuild Build(CaseFile cf, IReadOnlyList<AITool> tools, string? finalInstruction = null)
    {
        var full = FullStepCount(cf.Steps, cf.Limits.FullSteps);
        while (true)
        {
            var messages = Compose(cf, full, finalInstruction);
            var estimate = TokenEstimator.Estimate(messages, tools);

            // Over the cap: move the oldest full step into the one-line ledger and try again.
            if (estimate <= cf.Limits.MaxInputTokens || full == 0)
            {
                return new PromptBuild(messages, estimate, full, cf.Steps.Count - full);
            }

            full--;
        }
    }

    /// <summary>
    /// How many trailing steps to send in full: enough to hold the last <paramref name="wanted"/> steps that read
    /// something. A step that only called <c>update_hypotheses</c> doesn't count, because its content is already in the
    /// Hypotheses message; counting it pushed a method the model had just read out of view, and it read it again.
    /// </summary>
    public static int FullStepCount(IReadOnlyList<Step> steps, int wanted)
    {
        var count = 0;
        var reads = 0;
        for (var i = steps.Count - 1; i >= 0 && reads < wanted; i--)
        {
            count++;
            if (!steps[i].Calls.All(c => c.Tool == Tools.InvestigationTools.UpdateHypotheses) || steps[i].IsTextOnly)
            {
                reads++;
            }
        }

        return count;
    }

    private List<ChatMessage> Compose(CaseFile cf, int fullSteps, string? finalInstruction)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, SystemPrompt),
            new(ChatRole.User, Ticket(cf)),
            new(ChatRole.User, Hypotheses(cf.Hypotheses)),
            new(ChatRole.User, Evidence(cf)),
        };

        var older = cf.Steps.Take(cf.Steps.Count - fullSteps).ToList();
        if (older.Count > 0)
        {
            messages.Add(new ChatMessage(ChatRole.User, StepLedger(older)));
        }

        foreach (var step in cf.Steps.Skip(cf.Steps.Count - fullSteps))
        {
            if (step.IsTextOnly)
            {
                messages.Add(new ChatMessage(ChatRole.Assistant, step.Text ?? string.Empty));
                messages.Add(new ChatMessage(ChatRole.User, ToolReminder));
                continue;
            }

            // Every call ID in the assistant message is answered by exactly one tool message, in the same order.
            messages.Add(new ChatMessage(ChatRole.Assistant,
                [.. step.Calls.Select(c => (AIContent)new FunctionCallContent(c.CallId, c.Tool, ParseArguments(c.ArgumentsJson)))]));
            foreach (var call in step.Calls)
            {
                var content = call.ResultPath is null ? "(no result stored)" : store.ReadStepResult(cf.Id, call.ResultPath).Content;
                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, content)]));
            }
        }

        messages.Add(new ChatMessage(ChatRole.User, Status(cf)));
        if (finalInstruction is not null)
        {
            messages.Add(new ChatMessage(ChatRole.User, finalInstruction));
        }

        return messages;
    }

    private static string Ticket(CaseFile cf)
    {
        var t = cf.Ticket;
        var sb = new StringBuilder("## Ticket ").AppendLine(t.TicketId);
        sb.Append("Symptom: ").AppendLine(t.Symptom);
        if (t.Expected is not null) sb.Append("Expected: ").AppendLine(t.Expected);
        if (t.Actual is not null) sb.Append("Actual: ").AppendLine(t.Actual);
        if (t.ReproSteps.Count > 0)
        {
            sb.AppendLine("Repro steps:");
            for (var i = 0; i < t.ReproSteps.Count; i++)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"{i + 1}. {t.ReproSteps[i]}");
            }
        }

        // Sorted so the text is identical however the dictionary was built.
        sb.Append("IDs: ").AppendLine(t.Ids.Count == 0 ? "(none)" : string.Join(", ", t.Ids.OrderBy(i => i.Key, StringComparer.Ordinal).Select(i => $"{i.Key}={i.Value}")));
        return sb.ToString();
    }

    private static string Hypotheses(IReadOnlyList<Hypothesis> hypotheses)
    {
        if (hypotheses.Count == 0)
        {
            return "## Hypotheses\n(none yet: form 1-4 after your first look at the evidence)";
        }

        var sb = new StringBuilder("## Hypotheses\n");
        foreach (var h in hypotheses)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{h.Id} [{h.Status.ToString().ToLowerInvariant()} {h.Confidence:0.00}] {h.Statement}");
            if (h.Supporting.Count > 0) sb.Append(" | supporting: ").Append(string.Join(", ", h.Supporting));
            if (h.Contradicting.Count > 0) sb.Append(" | contradicting: ").Append(string.Join(", ", h.Contradicting));
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string Evidence(CaseFile cf)
    {
        var sb = new StringBuilder("## Evidence\n");
        foreach (var e in cf.Evidence)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{e.Id} {e.Kind.ToString().ToLowerInvariant()} {e.Name}");
            if (cf.EvidenceNotes.TryGetValue(e.Id.ToString(), out var note)) sb.Append(": ").Append(note);
            sb.AppendLine();
        }

        if (cf.OpenQuestions.Count > 0)
        {
            sb.AppendLine("## Questions asked");
            foreach (var q in cf.OpenQuestions)
            {
                var answer = q.Answer is null ? "unanswered" : $"answered in {q.AnswerEvidence}: {q.Answer}";
                sb.AppendLine(CultureInfo.InvariantCulture, $"{q.Id} {q.Question} ({answer})");
            }
        }

        return sb.ToString();
    }

    private static string StepLedger(IEnumerable<Step> steps)
    {
        var sb = new StringBuilder("## Earlier steps (full results stored locally; call the tool again to see one)\n");
        foreach (var s in steps)
        {
            if (s.IsTextOnly)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"{s.Number}. (text reply, no tool call)");
                continue;
            }

            foreach (var c in s.Calls)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"{s.Number}. {c.Tool} {c.ArgumentsJson} -> {c.Summary}");
            }
        }

        return sb.ToString();
    }

    private static string Status(CaseFile cf)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"## Status\nStep {cf.Steps.Count + 1} of {cf.Limits.MaxSteps}. Phase: {cf.Phase.ToString().ToLowerInvariant()}.");
        if (cf.Steps.Count > 0 && cf.StepsSinceHypotheses >= cf.Limits.HypothesisEvery)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"\nReminder: {cf.StepsSinceHypotheses} steps since update_hypotheses. Call it now with your current confidences.");
        }

        if (cf.Phase == Phase.Concluding)
        {
            sb.Append("\nYou have enough to conclude, or few steps left: call finish_investigation unless one more check would change the answer.");
        }

        return sb.ToString();
    }

    private static Dictionary<string, object?> ParseArguments(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(json, AIJsonUtilities.DefaultOptions) ?? [];

    private static string LoadSystemPrompt()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("EmberOps.Agent.Prompting.SystemPrompt.md")
            ?? throw new InvalidOperationException("SystemPrompt.md is not embedded in EmberOps.Agent.");
        using var reader = new StreamReader(stream);

        // Normalized line endings: a Git checkout with autocrlf must not change the bytes the model sees.
        return reader.ReadToEnd().ReplaceLineEndings("\n").Trim();
    }
}
