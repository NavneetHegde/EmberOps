using System.Text.Json;
using System.Text.Json.Serialization;
using EmberOps.Core.Evidence;
using EmberOps.Core.Investigation;
using EmberOps.Core.Tickets;

namespace EmberOps.Agent.Case;

/// <summary>Where the investigation is. Concluding switches reasoning effort to high.</summary>
public enum Phase
{
    Investigating,
    Concluding,
}

/// <summary>How a case ended up, so far.</summary>
public enum CaseStatus
{
    Open,
    Paused,
    Finished,
    ForceConcluded,
}

/// <summary>Limits for one investigation.</summary>
public sealed class CaseLimits
{
    public int MaxSteps { get; set; } = 25;

    public decimal BudgetUsd { get; set; } = 0.50m;

    /// <summary>
    /// The model every request asks for (<c>ChatOptions.ModelId</c>). Null means the configured default,
    /// <c>Ember:Model</c>; it's left null for that one, so replay cassettes recorded before this setting still match.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>Hard input cap per request, under the 200K long-context price tier.</summary>
    public int MaxInputTokens { get; set; } = 180_000;

    public int MaxOutputTokens { get; set; } = 2_000;

    /// <summary>Remind the model to call <c>update_hypotheses</c> once this many steps pass without it.</summary>
    public int HypothesisEvery { get; set; } = 3;

    /// <summary>
    /// How many recent steps (not counting update_hypotheses-only ones) are re-sent as full tool-call pairs; older ones
    /// become one-line summaries. 3 was too few on PaymentsDemo: the evidence set is about 6 reads, and the model kept
    /// re-reading what had dropped out (Dec 1 tuning, docs/tasks/day-07-polish.md).
    /// </summary>
    public int FullSteps { get; set; } = 6;
}

/// <summary>One tool call made in a step, and where its full result is stored.</summary>
/// <param name="ResultPath">Relative to the case directory: <c>steps/007.json</c>.</param>
public sealed record StepCall(string CallId, string Tool, string ArgumentsJson, string Summary, string? ResultPath, bool IsError = false);

/// <summary>One model turn: the tool calls it made (usually one), or its plain text when it called none.</summary>
public sealed record Step(int Number, IReadOnlyList<StepCall> Calls, string? Text, long InputTokens = 0, long OutputTokens = 0)
{
    [JsonIgnore]
    public bool IsTextOnly => Calls.Count == 0;
}

/// <summary>A question the agent asked the developer.</summary>
public sealed record OpenQuestion(string Id, string Question, string Why, string Kind, int AskedAtStep, string? Answer = null, EvidenceId? AnswerEvidence = null);

/// <summary>
/// The agent's memory. The prompt is rebuilt from this every step, so it stays small however long the
/// investigation runs. Saved to <c>.emberops/cases/&lt;id&gt;/case.json</c> after every step.
/// </summary>
public sealed class CaseFile
{
    public required string Id { get; init; }

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    public required TicketFacts Ticket { get; init; }

    /// <summary>
    /// The repository whose index the case used, as the index recorded it. Opening a report later checks its code
    /// citations against that repository's index, not whichever was built last. Null: no index, or an older case.
    /// </summary>
    public string? RepoPath { get; init; }

    public List<EvidenceItem> Evidence { get; init; } = [];

    /// <summary>One-line summary per evidence item (format, event count, what it is), keyed by ID text.</summary>
    public Dictionary<string, string> EvidenceNotes { get; init; } = [];

    public List<Hypothesis> Hypotheses { get; set; } = [];

    public List<Step> Steps { get; init; } = [];

    public List<OpenQuestion> OpenQuestions { get; init; } = [];

    public CaseLimits Limits { get; init; } = new();

    public Phase Phase { get; set; } = Phase.Investigating;

    public CaseStatus Status { get; set; } = CaseStatus.Open;

    /// <summary>The step number of the last <c>update_hypotheses</c> call (0 = never).</summary>
    public int LastHypothesisStep { get; set; }

    /// <summary>How many times <c>finish_investigation</c> was rejected for bad citations. One retry is allowed.</summary>
    public int FinishRejections { get; set; }

    /// <summary>The <c>finish_investigation</c> arguments, once the case is finished.</summary>
    public JsonElement? Report { get; set; }

    [JsonIgnore]
    public int StepsSinceHypotheses => Steps.Count - LastHypothesisStep;

    /// <summary>Text-only turns at the end of <see cref="Steps"/>. Two in a row force-conclude.</summary>
    [JsonIgnore]
    public int TrailingTextOnlySteps => Steps.AsEnumerable().Reverse().TakeWhile(s => s.IsTextOnly).Count();

    public EvidenceId NextEvidenceId() => new(Evidence.Count == 0 ? 1 : Evidence.Max(e => e.Id.Value) + 1);
}
