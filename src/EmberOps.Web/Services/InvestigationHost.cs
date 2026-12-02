using System.Collections.Concurrent;
using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Model;
using EmberOps.Indexing.Store;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace EmberOps.Web.Services;

/// <summary>The New investigation page can't start a run with these inputs. The message is shown on the page.</summary>
public sealed class InvestigationInputException(string message) : Exception(message);

/// <summary>
/// Keeps the running investigations, by case ID. A singleton: a run outlives the page (and the circuit) that started
/// it, so a refresh or a closed tab doesn't kill it.
/// </summary>
/// <remarks>
/// One process-wide list with no notion of users: anyone who can reach the page sees and answers every run. Fine
/// for a local, single-developer tool; a shared server would need per-user runs and authorization.
/// </remarks>
public sealed class InvestigationHost : IDisposable
{
    private readonly ConcurrentDictionary<string, InvestigationRun> _runs = new(StringComparer.Ordinal);
    private readonly RunServices _services;

    public InvestigationHost(
        IChatClient ember,
        CaseStore cases,
        IOptions<PricingOptions> pricing,
        IOptions<BudgetOptions> budget,
        IOptions<OutboundOptions> outbound,
        ILogger<InvestigationHost> log,
        IOptions<EmberOptions>? models = null)
    {
        _services = new RunServices(ember, cases, pricing.Value, budget.Value, outbound.Value, models?.Value ?? new EmberOptions(), log);
    }

    /// <summary>Offline and replay runs never call the model, so they spend nothing.</summary>
    public static bool IsFree(InvestigationRequest request) => request.Mode == OutboundMode.Offline || request.ReplayCassette is not null;

    /// <summary>What's left of the global cap, from <c>.emberops/spend.json</c>.</summary>
    public decimal GlobalLeft()
    {
        var cap = _services.Budget.GlobalUsd;
        return Math.Max(0, cap - new SpendLedger(SpendLedger.DefaultPath, cap).Total);
    }

    /// <summary>Most recent first.</summary>
    public IReadOnlyList<InvestigationRun> Runs => _runs.Values.OrderByDescending(r => r.StartedAt).ToList();

    /// <summary>
    /// Checks the inputs, starts the run on a background task and returns its ID at once. Starting the same case
    /// twice (a double click) returns the run already going.
    /// </summary>
    /// <exception cref="InvestigationInputException">The inputs can't make an investigation.</exception>
    public string Start(InvestigationRequest request)
    {
        if (_runs.ContainsKey(request.CaseId))
        {
            return request.CaseId;
        }

        Validate(request);
        var run = new InvestigationRun(request, _services);
        if (_runs.TryAdd(request.CaseId, run))
        {
            run.Start();
        }

        return request.CaseId;
    }

    public InvestigationRun? Get(string caseId) => _runs.GetValueOrDefault(caseId);

    /// <summary>True while a run that uses <paramref name="repo"/>'s index is still going: its index file is open.</summary>
    public bool IsUsing(string repo) =>
        _runs.Values.Any(r => r.Snapshot.IsActive && r.Request.RepoPath is { } used && IndexCatalog.SamePath(used, repo));

    /// <summary>Cancels a run and stops tracking it once it has ended. False if there's no such run.</summary>
    public async Task<bool> CancelAsync(string caseId, bool forget = false)
    {
        if (!_runs.TryGetValue(caseId, out var run))
        {
            return false;
        }

        run.Cancel();
        await run.Completion;
        if (forget)
        {
            _runs.TryRemove(caseId, out _);
        }

        return true;
    }

    public void Dispose()
    {
        foreach (var run in _runs.Values)
        {
            run.Cancel();
        }
    }

    private void Validate(InvestigationRequest request)
    {
        // Checked here, not only on the form: the page's values come from the browser.
        if (request.BudgetUsd is { } cap && _services.Budget.Check(cap, GlobalLeft(), IsFree(request)) is { } problem)
        {
            throw new InvestigationInputException(problem);
        }

        if (_services.Models.Find(request.Model) is null)
        {
            throw new InvestigationInputException($"Model '{request.Model}' isn't one of the configured models (Ember:Models).");
        }

        if (!File.Exists(request.TicketPath))
        {
            throw new InvestigationInputException("Add the support ticket: type it in or upload a file.");
        }

        if (request.LogPaths.Count == 0)
        {
            throw new InvestigationInputException("Upload at least one log file.");
        }

        if (request.ReplayCassette is { } cassette && !Directory.Exists(Path.Combine(Agent.Model.Replay.ReplayStore.DefaultRoot, cassette)))
        {
            throw new InvestigationInputException($"No replay cassette named '{cassette}' in {Path.GetFullPath(Agent.Model.Replay.ReplayStore.DefaultRoot)}.");
        }

        // Throws when the repository has no index (or none was named and several are indexed). Stale is allowed:
        // sometimes you want to investigate the code as it was indexed.
        CodeIndexFiles.Check(request.RepoPath);
    }
}
