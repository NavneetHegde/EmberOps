using EmberOps.Execution;

namespace EmberOps.Agent.Human;

/// <summary>A question from <c>request_evidence</c>.</summary>
/// <param name="Why">Which hypothesis the answer confirms or rules out.</param>
/// <param name="Kind">fact, log, config, command_output or repro.</param>
public sealed record Question(string Id, string Text, string Why, string Kind);

/// <summary>The developer's answer: typed text, a file, or skipped.</summary>
public sealed record Answer(string QuestionId, string? Text = null, string? FilePath = null)
{
    public bool Skipped => Text is null && FilePath is null;

    public static Answer Skip(string questionId) => new(questionId);
}

public enum CommandDecisionKind
{
    Approve,
    Deny,
    Edit,
}

/// <summary>What the developer decided about a proposed command. <see cref="Edited"/> is set for <see cref="CommandDecisionKind.Edit"/>.</summary>
public sealed record CommandDecision(CommandDecisionKind Kind, CommandRequest? Edited = null)
{
    public static CommandDecision Approve { get; } = new(CommandDecisionKind.Approve);

    public static CommandDecision Deny { get; } = new(CommandDecisionKind.Deny);

    public static CommandDecision Edit(CommandRequest edited) => new(CommandDecisionKind.Edit, edited);
}

/// <summary>
/// How the loop reaches a person. The loop awaits it and doesn't know who is on the other side: the CLI
/// implementation blocks on a console prompt; the Web one (Day 6) waits on a <c>TaskCompletionSource</c>
/// that a button click completes.
/// </summary>
public interface IHumanChannel
{
    /// <summary>Asks up to 3 questions. Returns one answer per question, in order (skipped ones included).</summary>
    Task<IReadOnlyList<Answer>> AskAsync(IReadOnlyList<Question> questions, CancellationToken ct);

    /// <summary>Asks whether a proposed command may run.</summary>
    /// <param name="onAllowList">False means the UI must show a warning before asking.</param>
    /// <param name="warning">Why it isn't on the allow-list, when it isn't.</param>
    Task<CommandDecision> ApproveAsync(CommandRequest request, bool onAllowList, string? warning, CancellationToken ct);
}
