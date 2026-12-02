using EmberOps.Agent.Human;
using EmberOps.Agent.Model;
using EmberOps.Execution;

namespace EmberOps.Web.Services;

/// <summary>Something the run is waiting on a person for. The page shows it; a button completes it.</summary>
public abstract record PendingRequest;

/// <summary><c>request_evidence</c>: up to three questions.</summary>
public sealed record PendingQuestions(IReadOnlyList<Question> Questions) : PendingRequest;

/// <summary><c>propose_command</c>: a command to approve, deny or edit.</summary>
public sealed record PendingCommand(CommandRequest Request, bool OnAllowList, string? Warning) : PendingRequest;

/// <summary>Review mode: one outbound request, already redacted, waiting to be sent.</summary>
public sealed record PendingPayload(int Sequence, int Messages, int EstimatedInputTokens, IReadOnlyDictionary<string, int> Redactions, string LastMessage)
    : PendingRequest;

/// <summary>
/// The browser side of <see cref="IHumanChannel"/>. Each ask stores what is being asked and a
/// <see cref="TaskCompletionSource{T}"/>, tells the run, and awaits the task. A button click completes it, and the
/// loop carries on from there.
/// </summary>
/// <remarks>
/// <para>Every <see cref="TaskCompletionSource{T}"/> uses <see cref="TaskCreationOptions.RunContinuationsAsynchronously"/>.
/// Without it, completing the task from the click handler would run the rest of the loop (the next model call, the
/// next tools) on the circuit's thread, inside the click, and the page would hang until the next pause.</para>
/// <para>The loop is sequential, so there is at most one pending request at a time.</para>
/// </remarks>
public sealed class WebHumanChannel(Action<PendingRequest?> pendingChanged) : IHumanChannel
{
    private readonly Lock _sync = new();
    private PendingRequest? _pending;
    private TaskCompletionSource<IReadOnlyList<Answer>>? _answers;
    private TaskCompletionSource<CommandDecision>? _decision;
    private TaskCompletionSource<bool>? _send;

    public PendingRequest? Pending
    {
        get
        {
            lock (_sync)
            {
                return _pending;
            }
        }
    }

    public Task<IReadOnlyList<Answer>> AskAsync(IReadOnlyList<Question> questions, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<Answer>>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Wait(new PendingQuestions(questions), tcs, () => _answers = tcs, ct);
    }

    public Task<CommandDecision> ApproveAsync(CommandRequest request, bool onAllowList, string? warning, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<CommandDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Wait(new PendingCommand(request, onAllowList, warning), tcs, () => _decision = tcs, ct);
    }

    /// <summary>The <see cref="OutboundGate.Review"/> handler for Review mode.</summary>
    public Task<bool> ReviewAsync(OutboundRequest request, CancellationToken ct)
    {
        var last = request.Messages.LastOrDefault(m => m.Role != Microsoft.Extensions.AI.ChatRole.System);
        var preview = last?.Contents.FirstOrDefault() switch
        {
            Microsoft.Extensions.AI.TextContent t => t.Text,
            Microsoft.Extensions.AI.FunctionResultContent r => $"tool result for {r.CallId}: {r.Result}",
            _ => "",
        };
        preview = preview.ReplaceLineEndings(" ");
        var pending = new PendingPayload(request.Sequence, request.Messages.Count, request.EstimatedInputTokens, request.Redactions,
            preview.Length <= 400 ? preview : preview[..400] + "...");

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Wait(pending, tcs, () => _send = tcs, ct);
    }

    /// <summary>Answers the pending questions. False when no questions are pending (a double click, a stale page).</summary>
    public bool Answer(IReadOnlyList<Answer> answers) => Complete(ref _answers, answers);

    public bool Decide(CommandDecision decision) => Complete(ref _decision, decision);

    public bool DecidePayload(bool send) => Complete(ref _send, send);

    private async Task<T> Wait<T>(PendingRequest pending, TaskCompletionSource<T> tcs, Action store, CancellationToken ct)
    {
        lock (_sync)
        {
            _pending = pending;
            store();
        }

        // Cancelling the run must also release an await nobody will answer.
        // Clear first, so the page's last word comes from the loop ("Cancelled"), not from this callback.
        await using var registration = ct.Register(() =>
        {
            if (!tcs.Task.IsCompleted)
            {
                Clear();
                tcs.TrySetCanceled(ct);
            }
        });

        pendingChanged(pending); // on the loop's thread, while the case file isn't changing
        return await tcs.Task;
    }

    private bool Complete<T>(ref TaskCompletionSource<T>? field, T value)
    {
        TaskCompletionSource<T>? tcs;
        lock (_sync)
        {
            tcs = field;
            if (tcs is null)
            {
                return false;
            }

            field = null;
            _pending = null;
        }

        // Clear the request on the page before the loop continues, then let it go.
        pendingChanged(null);
        return tcs.TrySetResult(value);
    }

    private void Clear()
    {
        lock (_sync)
        {
            _pending = null;
            _answers = null;
            _decision = null;
            _send = null;
        }

        pendingChanged(null);
    }
}
