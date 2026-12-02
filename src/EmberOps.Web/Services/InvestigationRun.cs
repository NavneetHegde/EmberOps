using EmberOps.Agent;
using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Human;
using EmberOps.Agent.Model;
using EmberOps.Agent.Model.Replay;
using EmberOps.Agent.Prompting;
using EmberOps.Agent.Reporting;
using EmberOps.Agent.Tools;
using EmberOps.Indexing.Search;
using EmberOps.Indexing.Store;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace EmberOps.Web.Services;

/// <summary>What the New investigation page collected.</summary>
/// <param name="CaseId">Chosen before the uploads, so they can be saved under <c>.emberops/cases/&lt;id&gt;/uploads/</c>.</param>
/// <param name="RepoPath">The repository whose index the run uses. Null uses the only indexed repository, if there's one.</param>
/// <param name="ReplayCassette">Answer every request from <c>.emberops/replay/&lt;name&gt;</c>: free and offline.</param>
/// <param name="RecordCassette">Call the model and save every response to <c>.emberops/replay/&lt;name&gt;</c>.</param>
/// <param name="BudgetUsd">This run's spending cap. Null uses <c>Budget:PerInvestigationUsd</c>.</param>
/// <param name="Model">A model ID from <c>Ember:Models</c>. Null uses <c>Ember:Model</c>.</param>
public sealed record InvestigationRequest(
    string CaseId,
    string TicketPath,
    IReadOnlyList<string> LogPaths,
    string? RepoPath,
    OutboundMode Mode,
    string? ReplayCassette = null,
    string? RecordCassette = null,
    int MaxSteps = 25,
    decimal? BudgetUsd = null,
    string? Model = null);

/// <summary>The shared services one run needs, resolved once by <see cref="InvestigationHost"/>.</summary>
internal sealed record RunServices(
    IChatClient Ember, CaseStore Cases, PricingOptions Pricing, BudgetOptions Budget, OutboundOptions Outbound, EmberOptions Models, ILogger Log)
{
    /// <summary>The cap for this run: the one asked for, else the configured default.</summary>
    public decimal BudgetFor(InvestigationRequest request) => request.BudgetUsd ?? Budget.PerInvestigationUsd;

    /// <summary>
    /// The model ID to put in the case limits: null for the default model, so requests (and replay hashes) look the
    /// same as before models could be picked.
    /// </summary>
    public string? ModelFor(InvestigationRequest request) => Models.IsDefault(request.Model) ? null : Models.Find(request.Model)?.Id;
}

/// <summary>
/// One investigation running on a background task. It belongs to <see cref="InvestigationHost"/>, not to a page, so
/// closing or refreshing the tab doesn't stop it. Pages read <see cref="Snapshot"/> and subscribe to <see cref="Changed"/>.
/// </summary>
/// <remarks>
/// This class only wires the pieces the CLI already uses (setup, gate, meter, loop, report writer) and reports
/// progress. Every investigation decision is in <c>EmberOps.Agent</c>.
/// </remarks>
public sealed class InvestigationRun
{
    private readonly InvestigationRequest _request;
    private readonly RunServices _services;
    private readonly CancellationTokenSource _cts = new();
    private readonly WebHumanChannel _channel;
    private readonly Lock _sync = new();

    private RunSnapshot _snapshot;
    private Investigation? _investigation;
    private CostMeter? _meter;
    private PayloadSummary? _lastPayload;
    private IReadOnlyList<AuditEntry> _audit = [];
    private Task _task = Task.CompletedTask;

    internal InvestigationRun(InvestigationRequest request, RunServices services)
    {
        _request = request;
        _services = services;
        _channel = new WebHumanChannel(OnPendingChanged);
        _snapshot = new RunSnapshot(RunState.Preparing, "Reading the ticket and logs, building timelines.", "", "New investigation",
            request.Mode, request.ReplayCassette ?? request.RecordCassette, 0, request.MaxSteps, 0, services.BudgetFor(request), 0, 0,
            [], [], [], [], null, null, false, []);
    }

    public string Id => _request.CaseId;

    public InvestigationRequest Request => _request;

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>The latest state. Replaced, never changed, so reading it from the page is always safe.</summary>
    public RunSnapshot Snapshot
    {
        get
        {
            lock (_sync)
            {
                return _snapshot;
            }
        }
    }

    /// <summary>
    /// Raised after <see cref="Snapshot"/> changes, on whatever thread changed it (usually the loop's). Handlers in
    /// components must go through <c>InvokeAsync(StateHasChanged)</c>.
    /// </summary>
    public event Action? Changed;

    /// <summary>Completes when the run ends, however it ends. Never faults.</summary>
    public Task Completion => _task;

    public bool Answer(IReadOnlyList<Answer> answers) => _channel.Answer(answers);

    public bool Decide(CommandDecision decision) => _channel.Decide(decision);

    public bool DecidePayload(bool send) => _channel.DecidePayload(send);

    /// <summary>Stops the run. A pending question or approval is released, and the loop stops at its next await.</summary>
    public void Cancel()
    {
        if (Snapshot.IsActive)
        {
            _cts.Cancel();
        }
    }

    internal void Start() => _task = Task.Run(ExecuteAsync);

    private async Task ExecuteAsync()
    {
        var ct = _cts.Token;
        var (cases, budget) = (_services.Cases, _services.Budget);
        var model = _services.ModelFor(_request);
        var pricing = _services.Models.PricingFor(model, _services.Pricing); // each model is billed at its own rates
        IndexStore? index = null;
        try
        {
            index = CodeIndexFiles.Open(_request.RepoPath);
            var code = index is null ? null : new CodeIndex(new CodeQueries(index), new CodeSearch(index), new SqliteSymbolLookup(index));
            var outbound = _services.Outbound.WithMode(_request.Mode);
            var limits = new CaseLimits { MaxSteps = _request.MaxSteps, BudgetUsd = _services.BudgetFor(_request), Model = model };

            _investigation = InvestigationSetup.Create(_request.TicketPath, _request.LogPaths, code, cases, limits,
                new EmberOps.Redaction.PathDenyList(outbound.DenyGlobs), caseId: _request.CaseId, repoPath: index?.GetMeta("repo_path"));
            ct.ThrowIfCancellationRequested();

            var workingDir = Directory.GetCurrentDirectory();
            if (_request.RecordCassette is { } recordTo && ReplayStore.ForCassette(workingDir, recordTo).IsLocked)
            {
                throw new InvalidOperationException($"Cassette '{recordTo}' is locked, so it can't be recorded over. Replay it, or record to another name.");
            }

            IChatClient inner = _request.ReplayCassette is { } replay
                ? new ReplayChatClient(ReplayStore.ForCassette(workingDir, replay))
                : _request.RecordCassette is { } record
                    ? new RecordingChatClient(_services.Ember, ReplayStore.ForCassette(workingDir, record))
                    : _services.Ember;

            // Outermost, as on the CLI: everything inside the gate only sees redacted messages.
            var gate = new OutboundGate(inner, _investigation.Redactor, outbound, pricing, _investigation.Case.Id);
            gate.Prepared += r => _lastPayload = new PayloadSummary(r.Sequence, r.EstimatedInputTokens, r.Redactions.Values.Sum());
            gate.Audited += e =>
            {
                lock (_sync)
                {
                    _audit = [.. _audit, e];
                }
            };
            if (_request.Mode == OutboundMode.Review)
            {
                gate.Review = _channel.ReviewAsync;
            }

            var free = _request.Mode == OutboundMode.Offline || _request.ReplayCassette is not null;
            var ledger = free ? null : new SpendLedger(SpendLedger.DefaultPath, budget.GlobalUsd);
            _meter = new CostMeter(Options.Create(pricing), ledger);

            var loop = new AgentLoop(gate, _investigation.Tools, new PromptBuilder(cases), cases, _meter, ledger, _investigation.Redactor.Map);
            loop.StepCompleted += _ => Publish(RunState.Running, null);
            Publish(RunState.Running, null);

            // Offline has nobody to ask, like the CLI's dry-run: request_evidence and propose_command pause the loop.
            var human = _request.Mode == OutboundMode.Offline ? null : _channel;
            var outcome = await loop.RunAsync(_investigation.Case, human, ct);

            if (outcome.Report is not null)
            {
                ReportWriter.Write(outcome.Case, cases, code?.Queries, _investigation.Redactor.Map, pricing, outcome.Reason);
            }

            Publish(outcome.Kind switch
            {
                AgentOutcomeKind.Finished => RunState.Finished,
                AgentOutcomeKind.ForceConcluded => RunState.ForceConcluded,
                _ => RunState.Paused,
            }, outcome.Kind switch
            {
                AgentOutcomeKind.ForceConcluded => $"Stopped early: {outcome.Reason}.",
                AgentOutcomeKind.Paused => "Paused: Offline mode has nobody to answer. Start again in Auto or Review mode to continue.",
                _ => null,
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Publish(RunState.Cancelled, "Cancelled.");
        }
        catch (OutboundDeniedException ex)
        {
            Publish(RunState.Cancelled, ex.Message);
        }
        catch (Exception ex)
        {
            _services.Log.LogError(ex, "Investigation {CaseId} failed", Id);
            Publish(RunState.Failed, ex.Message);
        }
        finally
        {
            index?.Dispose();
        }
    }

    /// <summary>
    /// Something now waits for a person, or stopped waiting. A new request arrives on the loop's thread while the
    /// case file is still, so the snapshot is rebuilt from it. A cleared one comes from the click (or the cancel), while
    /// the loop may already be changing the case file again, so only the pending part of the snapshot changes.
    /// </summary>
    private void OnPendingChanged(PendingRequest? pending)
    {
        if (pending is not null)
        {
            Publish(RunState.WaitingForYou, null);
            return;
        }

        Update(s => s with
        {
            Pending = null,
            State = s.State == RunState.WaitingForYou ? RunState.Running : s.State,
        });
    }

    /// <summary>Rebuilds the snapshot from the case file. Call only from the loop's thread.</summary>
    private void Publish(RunState state, string? detail)
    {
        var next = _investigation is { } inv ? Build(inv, state, detail) : Snapshot with { State = state, Detail = detail };
        Update(_ => next);
    }

    private void Update(Func<RunSnapshot, RunSnapshot> change)
    {
        lock (_sync)
        {
            _snapshot = change(_snapshot);
        }

        Changed?.Invoke();
    }

    private IReadOnlyList<AuditEntry> Audit()
    {
        lock (_sync)
        {
            return _audit;
        }
    }

    private RunSnapshot Build(Investigation inv, RunState state, string? detail)
    {
        var cf = inv.Case;
        var map = inv.Redactor.Map;

        // The case file holds pseudonyms (what the model saw). This screen is the developer's, so show real values.
        string? Real(string? text) => text is null ? null : map.Restore(text);

        var evidence = cf.Evidence
            .Select(e => new EvidenceRow(e.Id.ToString(), e.Name, Real(cf.EvidenceNotes.GetValueOrDefault(e.Id.ToString()))))
            .Concat(inv.SkippedFiles.Select(f => new EvidenceRow("—", Path.GetFileName(f), "skipped: unrecognized format")))
            .ToList();

        var hypotheses = cf.Hypotheses.Select(h => h with { Statement = Real(h.Statement)! }).ToList();

        var feed = cf.Steps.Select(s => new FeedItem(
                s.Number,
                Real(s.Text),
                s.Calls.Select(c => new FeedCall(c.Tool, Real(c.Summary)!, c.IsError)).ToList(),
                cf.OpenQuestions.Where(q => q.AskedAtStep == s.Number && q.Answer is not null)
                    .Select(q => new AnsweredQuestion(q.Id, Real(q.Question)!, Real(q.Answer)!)).ToList()))
            .ToList();

        var symptom = cf.Ticket.Symptom.ReplaceLineEndings(" ");
        return new RunSnapshot(
            state,
            detail,
            cf.Ticket.TicketId,
            symptom.Length <= 90 ? symptom : symptom[..90] + "...",
            _request.Mode,
            _request.ReplayCassette ?? _request.RecordCassette,
            cf.Steps.Count,
            cf.Limits.MaxSteps,
            _meter?.Spent ?? 0,
            cf.Limits.BudgetUsd,
            _meter?.InputTokens ?? 0,
            _meter?.OutputTokens ?? 0,
            evidence,
            inv.Logs.Timelines,
            hypotheses,
            feed,
            _channel.Pending,
            _lastPayload,
            File.Exists(Path.Combine(_services.Cases.DirectoryFor(cf.Id), "report.md")),
            Audit());
    }
}
