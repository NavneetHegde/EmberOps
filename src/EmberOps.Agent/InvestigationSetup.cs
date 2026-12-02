using System.Globalization;
using EmberOps.Agent.Case;
using EmberOps.Agent.Tools;
using EmberOps.Core.Evidence;
using EmberOps.Logs.Tickets;
using EmberOps.Redaction;

namespace EmberOps.Agent;

/// <summary>Everything one investigation needs, built from a ticket and its logs.</summary>
public sealed record Investigation(CaseFile Case, LogWorkspace Logs, ToolRegistry Tools, Redactor Redactor, IReadOnlyList<string> SkippedFiles);

/// <summary>
/// Turns a ticket file and log files into a new case: parses the ticket (E-001) and logs (E-002...), builds the
/// timelines, and registers the tools. Local and free; the model isn't involved yet.
/// </summary>
public static class InvestigationSetup
{
    public static Investigation Create(
        string ticketPath,
        IReadOnlyList<string> logPaths,
        CodeIndex? code,
        CaseStore store,
        CaseLimits? limits = null,
        PathDenyList? denyList = null,
        string? caseId = null,
        string? workingDir = null,
        string? repoPath = null)
    {
        var ticketText = File.ReadAllText(ticketPath);
        var ticket = TicketParser.Parse(ticketText, Path.GetFileName(ticketPath));
        var id = caseId ?? CaseStore.NewId();
        var now = DateTimeOffset.UtcNow;

        var cf = new CaseFile { Id = id, Ticket = ticket, RepoPath = repoPath, Limits = limits ?? new CaseLimits(), CreatedAt = now };
        var ticketId = new EvidenceId(1);
        cf.Evidence.Add(new EvidenceItem(ticketId, EvidenceKind.Ticket, Path.GetFileName(ticketPath), Path.GetFullPath(ticketPath), now));
        cf.EvidenceNotes[ticketId.ToString()] = $"support ticket {ticket.TicketId}";

        var logs = LogWorkspace.Load(ticket, logPaths, new EvidenceId(2), code?.Symbols, out var skipped);
        foreach (var f in logs.Files)
        {
            cf.Evidence.Add(new EvidenceItem(f.Id, EvidenceKind.Log, f.Name, f.Path, now));
            var range = f.First is { } a && f.Last is { } b
                ? $", {a.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} to {b.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} UTC"
                : "";
            cf.EvidenceNotes[f.Id.ToString()] = $"{f.Format} log, {f.EventCount.ToString("N0", CultureInfo.InvariantCulture)} events{range}";
        }

        var map = PseudonymMap.Load(store.PseudonymPath(id));
        var redactor = new Redactor(map);
        var deny = denyList ?? new PathDenyList();
        // Approved commands run in the repository root, never wherever the CLI happened to be started.
        var interaction = new Interaction(store, redactor, workingDir ?? code?.Queries.RepoRoot ?? Directory.GetCurrentDirectory(),
            new EmberOps.Execution.CommandRunner(), new EmberOps.Execution.AllowList());
        var tools = new ToolRegistry(redactor, deny).AddInvestigationTools(code, logs, deny, interaction);

        store.Save(cf, map);
        return new Investigation(cf, logs, tools, redactor, skipped);
    }
}
