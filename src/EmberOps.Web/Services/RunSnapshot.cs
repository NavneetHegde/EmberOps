using EmberOps.Agent.Model;
using EmberOps.Core.Investigation;
using EmberOps.Logs.Timelines;

namespace EmberOps.Web.Services;

public enum RunState
{
    /// <summary>Parsing the ticket and logs, building timelines.</summary>
    Preparing,

    /// <summary>The loop is working: calling the model or running a tool.</summary>
    Running,

    /// <summary>A question, command or payload is waiting for a person.</summary>
    WaitingForYou,

    Finished,

    /// <summary>Stopped by a limit (steps, budget); the report is the best available.</summary>
    ForceConcluded,

    /// <summary>Paused with nobody to ask (Offline mode), as dry-run does on the CLI.</summary>
    Paused,

    Failed,

    Cancelled,
}

public sealed record EvidenceRow(string Id, string Name, string? Note);

public sealed record FeedCall(string Tool, string Summary, bool IsError);

/// <summary>A question the agent asked earlier, with the answer it got.</summary>
public sealed record AnsweredQuestion(string Id, string Question, string Answer);

/// <summary>One agent step, as a short message in the chat panel.</summary>
public sealed record FeedItem(int Step, string? Text, IReadOnlyList<FeedCall> Calls, IReadOnlyList<AnsweredQuestion> Answers);

/// <summary>The last request that went through the outbound gate.</summary>
public sealed record PayloadSummary(int Sequence, int EstimatedInputTokens, int Redactions);

/// <summary>
/// Everything the run page shows, as an immutable copy. The loop's case file changes on a background thread;
/// the page only ever reads one of these, so it never enumerates a list while the loop adds to it.
/// </summary>
public sealed record RunSnapshot(
    RunState State,
    string? Detail,
    string TicketId,
    string Title,
    OutboundMode Mode,
    string? Cassette,
    int Steps,
    int MaxSteps,
    decimal Spent,
    decimal BudgetUsd,
    long InputTokens,
    long OutputTokens,
    IReadOnlyList<EvidenceRow> Evidence,
    IReadOnlyList<Timeline> Timelines,
    IReadOnlyList<Hypothesis> Hypotheses,
    IReadOnlyList<FeedItem> Feed,
    PendingRequest? Pending,
    PayloadSummary? LastPayload,
    bool HasReport,
    IReadOnlyList<AuditEntry> Audit)
{

    public bool IsActive => State is RunState.Preparing or RunState.Running or RunState.WaitingForYou;
}
