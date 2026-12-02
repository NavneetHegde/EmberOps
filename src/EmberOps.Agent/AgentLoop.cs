using System.Text.Json;
using System.Text.Json.Nodes;
using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Model;
using EmberOps.Agent.Prompting;
using EmberOps.Agent.Tools;
using EmberOps.Core.Investigation;
using EmberOps.Redaction;
using Microsoft.Extensions.AI;

namespace EmberOps.Agent;

public enum AgentOutcomeKind
{
    /// <summary>The model called <c>finish_investigation</c> with a valid report.</summary>
    Finished,

    /// <summary>A tool needs a person (<c>request_evidence</c>, <c>propose_command</c>). Resume after they answer.</summary>
    Paused,

    /// <summary>A limit was hit (steps, budget, text-only replies); the report is the best available.</summary>
    ForceConcluded,
}

/// <summary>How a run of the loop ended.</summary>
/// <param name="Reason">Why it stopped, when it wasn't a normal finish: <c>step limit</c>, <c>budget</c>...</param>
public sealed record AgentOutcome(AgentOutcomeKind Kind, CaseFile Case, JsonElement? Report, PauseKind PausedFor = PauseKind.None, string? Reason = null);

/// <summary>Raised after every step, for progress output.</summary>
public sealed record StepCompleted(Step Step, IReadOnlyList<ToolResult> Results, int EstimatedInputTokens, decimal SpentUsd);

/// <summary>
/// The investigation loop: build the prompt from the case file → ask the model → run the tools it picked →
/// record the results in the case file → repeat, until it finishes, pauses for a person, or hits a limit.
/// </summary>
public sealed class AgentLoop(
    IChatClient model,
    ToolRegistry tools,
    PromptBuilder prompts,
    CaseStore store,
    CostMeter meter,
    SpendLedger? ledger = null,
    PseudonymMap? pseudonyms = null)
{
    public event Action<StepCompleted>? StepCompleted;

    /// <param name="human">
    /// How to reach the developer. With one, <c>request_evidence</c> and <c>propose_command</c> wait for an answer and the
    /// loop continues; without one (dry-run), they stop the loop with <see cref="AgentOutcomeKind.Paused"/>.
    /// </param>
    public async Task<AgentOutcome> RunAsync(CaseFile cf, Human.IHumanChannel? human = null, CancellationToken ct = default)
    {
        cf.Status = CaseStatus.Open;
        var context = new ToolContext(cf, human);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (cf.Steps.Count >= cf.Limits.MaxSteps)
            {
                return await ForceConcludeAsync(cf, "step limit reached", ct);
            }

            var prompt = prompts.Build(cf, tools.ChatTools);

            // Budget check before the call, with the estimate: checking after would let one big step overshoot.
            var estimatedCost = meter.Pricing.Cost(prompt.EstimatedTokens, cf.Limits.MaxOutputTokens);
            if (meter.Spent + estimatedCost > cf.Limits.BudgetUsd)
            {
                return await ForceConcludeAsync(cf, "investigation budget reached", ct);
            }

            if (ledger is not null && !ledger.Allows(estimatedCost))
            {
                return await ForceConcludeAsync(cf, "global spending cap reached", ct, callModel: false);
            }

            if (cf.Limits.MaxSteps - cf.Steps.Count <= 2)
            {
                cf.Phase = Phase.Concluding;
            }

            var turn = ModelTurn.FromResponse(await model.GetResponseAsync(prompt.Messages, Options(cf, tools.ChatTools), ct));
            meter.Record(turn.Usage.InputTokens, turn.Usage.OutputTokens);
            var number = cf.Steps.Count + 1;

            // tool_choice is "auto" (Meta rejects "required"), so a turn may be plain text. It counts as a step;
            // the prompt builder adds one reminder after it, and two in a row end the investigation.
            if (turn.ToolCalls.Count == 0)
            {
                var textStep = new Step(number, [], turn.Text ?? string.Empty, turn.Usage.InputTokens, turn.Usage.OutputTokens);
                Record(cf, textStep, [], prompt.EstimatedTokens);
                if (cf.TrailingTextOnlySteps >= 2)
                {
                    return await ForceConcludeAsync(cf, "two replies in a row without a tool call", ct);
                }

                continue;
            }

            // Run every call in the turn and answer every call ID, even when one of them pauses or finishes:
            // the next request must pair each call with exactly one result.
            var (calls, results) = await RunCallsAsync(cf, context, number, turn.ToolCalls, ct);
            Record(cf, new Step(number, calls, turn.Text, turn.Usage.InputTokens, turn.Usage.OutputTokens), results, prompt.EstimatedTokens);

            if (results.FirstOrDefault(r => r.IsFinal) is { } final)
            {
                cf.Status = CaseStatus.Finished;
                cf.Report = final.Report;
                Save(cf);
                return new AgentOutcome(AgentOutcomeKind.Finished, cf, final.Report);
            }

            if (results.FirstOrDefault(r => r.PausesFor != PauseKind.None) is { } pause)
            {
                cf.Status = CaseStatus.Paused;
                Save(cf);
                return new AgentOutcome(AgentOutcomeKind.Paused, cf, null, pause.PausesFor);
            }
        }
    }

    /// <summary>
    /// One last request whose tool list holds only <c>finish_investigation</c> (Meta can't be told to call a named
    /// tool, so this is the closest thing). A plain-text reply becomes a <c>blocked</c> report.
    /// </summary>
    public async Task<AgentOutcome> ForceConcludeAsync(CaseFile cf, string reason, CancellationToken ct, bool callModel = true)
    {
        cf.Phase = Phase.Concluding;

        // No citation retry here: this is the last call, so a report with bad refs is kept and the refs are marked.
        cf.FinishRejections = Math.Max(cf.FinishRejections, 1);
        JsonElement? report = null;
        string? text = null;

        if (callModel)
        {
            var only = tools.Only(InvestigationTools.FinishInvestigation);
            var prompt = prompts.Build(cf, only,
                $"Stop investigating ({reason}). Call finish_investigation now with the best report you can. " +
                "Use status \"blocked\" unless a hypothesis is well supported, and list everything still unknown.");

            var turn = ModelTurn.FromResponse(await model.GetResponseAsync(prompt.Messages, Options(cf, only), ct));
            meter.Record(turn.Usage.InputTokens, turn.Usage.OutputTokens);
            text = turn.Text;

            if (turn.ToolCalls.Count > 0)
            {
                var number = cf.Steps.Count + 1;
                var (calls, results) = await RunCallsAsync(cf, new ToolContext(cf), number, turn.ToolCalls, ct);
                Record(cf, new Step(number, calls, turn.Text, turn.Usage.InputTokens, turn.Usage.OutputTokens), results, prompt.EstimatedTokens);
                report = results.FirstOrDefault(r => r.IsFinal)?.Report;
            }
        }

        report ??= BlockedReport(cf, reason, text);
        cf.Status = CaseStatus.ForceConcluded;
        cf.Report = report;
        Save(cf);
        return new AgentOutcome(AgentOutcomeKind.ForceConcluded, cf, report, Reason: reason);
    }

    private async Task<(List<StepCall> Calls, List<ToolResult> Results)> RunCallsAsync(
        CaseFile cf, ToolContext context, int number, IReadOnlyList<FunctionCallContent> toolCalls, CancellationToken ct)
    {
        var calls = new List<StepCall>();
        var results = new List<ToolResult>();
        for (var i = 0; i < toolCalls.Count; i++)
        {
            var call = toolCalls[i];
            var result = await tools.InvokeAsync(call, context, ct);
            var args = call.ArgumentsJson();
            var path = store.WriteStepResult(cf.Id, number, i, new StoredResult(call.CallId, call.Name, args, result.Content));
            calls.Add(new StepCall(call.CallId, call.Name, args, result.Summary, path, result.IsError));
            results.Add(result);
        }

        return (calls, results);
    }

    private void Record(CaseFile cf, Step step, IReadOnlyList<ToolResult> results, int estimate)
    {
        cf.Steps.Add(step);
        Save(cf); // after every step: a crash or a pause loses nothing
        StepCompleted?.Invoke(new StepCompleted(step, results, estimate, meter.Spent));
    }

    private void Save(CaseFile cf) => store.Save(cf, pseudonyms);

    /// <summary>
    /// Reasoning effort by phase: low while picking tools (cheap, frequent), high when concluding. Never the
    /// provider's <c>max</c> default. <c>ToolMode</c> is auto because Meta rejects <c>required</c>.
    /// </summary>
    private static ChatOptions Options(CaseFile cf, IReadOnlyList<AITool> chatTools) => new()
    {
        ModelId = cf.Limits.Model,
        Reasoning = new ReasoningOptions { Effort = cf.Phase == Phase.Concluding ? ReasoningEffort.High : ReasoningEffort.Low },
        MaxOutputTokens = cf.Limits.MaxOutputTokens,
        ToolMode = ChatToolMode.Auto,
        Tools = [.. chatTools],
    };

    /// <summary>A report built locally from what the case file knows, for when the model gave none.</summary>
    private static JsonElement BlockedReport(CaseFile cf, string reason, string? text)
    {
        var top = cf.Hypotheses.Where(h => h.Status != HypothesisStatus.Rejected).MaxBy(h => h.Confidence);
        var report = new JsonObject
        {
            ["ticket_id"] = cf.Ticket.TicketId,
            ["summary"] = string.IsNullOrWhiteSpace(text) ? $"Investigation stopped: {reason}." : text.Trim(),
            ["status"] = "blocked",
            ["root_cause"] = new JsonObject
            {
                ["statement"] = top?.Statement ?? "Unknown.",
                ["confidence"] = top?.Confidence ?? 0,
            },
            ["evidence"] = new JsonArray([.. (top?.Supporting ?? []).Select(r => (JsonNode)new JsonObject
            {
                ["ref"] = r,
                ["kind"] = r.StartsWith("E-", StringComparison.Ordinal) ? "log" : "code",
                ["finding"] = "Supports the leading hypothesis.",
            })]),
            ["still_unknown"] = new JsonArray($"The investigation stopped early ({reason}); the root cause is not confirmed."),
            ["rejected_hypotheses"] = new JsonArray([.. cf.Hypotheses.Where(h => h.Status == HypothesisStatus.Rejected)
                .Select(h => (JsonNode)new JsonObject { ["statement"] = h.Statement, ["why"] = string.Join(", ", h.Contradicting) })]),
        };

        return JsonSerializer.SerializeToElement(report);
    }
}
