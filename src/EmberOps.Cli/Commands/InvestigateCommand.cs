using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using EmberOps.Agent;
using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Model;
using EmberOps.Agent.Model.Replay;
using EmberOps.Agent.Prompting;
using EmberOps.Agent.Reporting;
using EmberOps.Agent.Tools;
using EmberOps.Cli.Infrastructure;
using EmberOps.Indexing.Search;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Spectre.Console;
using Spectre.Console.Cli;

namespace EmberOps.Cli.Commands;

/// <summary>
/// <c>emberops investigate --ticket t.md --logs ./logs [--repo path] [--dry-run]</c>: runs the agent loop.
/// With <c>--dry-run</c> nothing is sent: each request is printed with its token estimate instead.
/// </summary>
internal sealed class InvestigateCommand(
    IChatClient ember,
    CaseStore cases,
    IOptions<PricingOptions> pricingOptions,
    IOptions<BudgetOptions> budgetOptions,
    IOptions<OutboundOptions> outboundOptions,
    IOptions<EmberOptions> emberOptions)
    : AsyncCommand<InvestigateCommand.Settings>
{
    /// <summary>Tool results longer than this are shortened on screen; the audit file has them in full.</summary>
    private const int ShownResultChars = 1_500;

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public sealed class Settings : CommandSettings
    {
        [CommandOption("--ticket <path>")]
        [Description("Support ticket: text, Markdown or JSON.")]
        public string Ticket { get; set; } = string.Empty;

        [CommandOption("--logs <path>")]
        [Description("A log file, or a folder of them.")]
        public string Logs { get; set; } = string.Empty;

        [CommandOption("--repo <path>")]
        [Description("Repository to investigate. Indexed first if it has no index; without it the only indexed repository is used.")]
        public string? Repo { get; set; }

        [CommandOption("--dry-run")]
        [Description("Don't call the model: print each request and its token estimate (outbound gate in offline mode).")]
        public bool DryRun { get; set; }

        [CommandOption("--review")]
        [Description("Show each request and ask before sending it.")]
        public bool Review { get; set; }

        [CommandOption("--record <cassette>")]
        [Description("Call the model and save every response to .emberops/replay/<cassette>.")]
        public string? Record { get; set; }

        [CommandOption("--replay <cassette>")]
        [Description("Answer every request from .emberops/replay/<cassette>: no network, no cost.")]
        public string? Replay { get; set; }

        [CommandOption("--model <id>")]
        [Description("Model to use, from Ember:Models. Defaults to Ember:Model.")]
        public string? Model { get; set; }

        [CommandOption("--budget <usd>")]
        [Description("Spending cap for this investigation, up to Budget:MaxPerInvestigationUsd. Defaults to Budget:PerInvestigationUsd.")]
        public decimal? Budget { get; set; }

        [CommandOption("--max-steps <n>")]
        [Description("Step limit before the investigation must conclude.")]
        [DefaultValue(25)]
        public int MaxSteps { get; set; } = 25;

        public override ValidationResult Validate()
        {
            if (!File.Exists(Ticket)) return ValidationResult.Error($"Ticket not found: '{Ticket}'. Pass --ticket <path>.");
            if (!File.Exists(Logs) && !Directory.Exists(Logs)) return ValidationResult.Error($"Logs not found: '{Logs}'. Pass --logs <file or folder>.");
            if (Repo is not null && !Directory.Exists(Repo) && !File.Exists(Repo)) return ValidationResult.Error($"Repository not found: {Repo}");
            if (new[] { DryRun, Review, Record is not null, Replay is not null }.Count(x => x) > 1 && !(Review && Record is not null))
            {
                return ValidationResult.Error("Use at most one of --dry-run, --replay and --record (--review can go with --record).");
            }

            return MaxSteps is < 1 or > 100 ? ValidationResult.Error("--max-steps must be between 1 and 100.") : ValidationResult.Success();
        }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken ct)
    {
        var budget = budgetOptions.Value;
        var models = emberOptions.Value;
        if (models.Find(settings.Model) is not { } choice)
        {
            AnsiConsole.MarkupLineInterpolated(
                $"[red]Model '{settings.Model}' isn't configured.[/] Choose one of: {string.Join(", ", models.Choices().Select(c => c.Id))} (Ember:Models).");
            return 1;
        }

        // Each model is billed at its own rates. The default model goes in the case as null, so requests (and replay
        // hashes) look the same as before models could be picked.
        var model = models.IsDefault(choice.Id) ? null : choice.Id;
        var pricing = models.PricingFor(choice.Id, pricingOptions.Value);

        var free = settings.DryRun || settings.Replay is not null;
        var globalLeft = budget.GlobalUsd - new SpendLedger(SpendLedger.DefaultPath, budget.GlobalUsd).Total;
        var budgetUsd = settings.Budget ?? budget.DefaultFor(globalLeft, free);
        if (budget.Check(budgetUsd, globalLeft, free) is { } problem)
        {
            AnsiConsole.MarkupLineInterpolated($"[red]{problem}[/]");
            return 1;
        }
        var outbound = outboundOptions.Value.WithMode(settings.DryRun ? OutboundMode.Offline : settings.Review ? OutboundMode.Review : OutboundMode.Auto);

        using var index = await CliInputs.OpenIndexAsync(settings.Repo, ct);
        if (index is null)
        {
            AnsiConsole.MarkupLine("[yellow]![/] [dim]No code index: code tools will be unavailable. Pass --repo <path>.[/]");
        }

        var code = index is null ? null : new CodeIndex(new CodeQueries(index), new CodeSearch(index), new SqliteSymbolLookup(index));
        var limits = new CaseLimits { MaxSteps = settings.MaxSteps, BudgetUsd = budgetUsd, Model = model };
        var investigation = InvestigationSetup.Create(settings.Ticket, CliInputs.LogFiles(settings.Logs, settings.Ticket), code, cases, limits,
            new EmberOps.Redaction.PathDenyList(outbound.DenyGlobs), repoPath: index?.GetMeta("repo_path"));

        foreach (var skipped in investigation.SkippedFiles)
        {
            AnsiConsole.MarkupLineInterpolated($"[yellow]![/] [dim]Skipped {skipped}: unrecognized format.[/]");
        }

        var cf = investigation.Case;
        AnsiConsole.MarkupLineInterpolated(
            $"Case [bold]{cf.Id}[/]: ticket {cf.Ticket.TicketId}, {investigation.Logs.Events.Count:N0} log events, {investigation.Logs.Timelines.Count} timeline(s), {investigation.Tools.Names.Count} tools.");
        AnsiConsole.MarkupLineInterpolated($"[dim]Model {choice.Id}, budget ${budgetUsd:0.00}.[/]");

        if (settings.Record is { } recordTo && ReplayStore.ForCassette(Directory.GetCurrentDirectory(), recordTo).IsLocked)
        {
            AnsiConsole.MarkupLineInterpolated(
                $"[red]Cassette '{recordTo}' is locked, so it can't be recorded over.[/] Replay it with --replay {recordTo}, record to another name, or delete {ReplayStore.LockFileName} from its folder.");
            return 1;
        }

        IChatClient inner = settings.Replay is { } replay
            ? new ReplayChatClient(ReplayStore.ForCassette(Directory.GetCurrentDirectory(), replay))
            : settings.Record is { } record
                ? new RecordingChatClient(ember, ReplayStore.ForCassette(Directory.GetCurrentDirectory(), record))
                : ember;

        // Outermost: everything inside it (the recorder writing to disk) only sees redacted messages.
        var gate = new OutboundGate(inner, investigation.Redactor, outbound, pricing, cf.Id);
        if (settings.DryRun)
        {
            gate.Prepared += r => RenderRequest(r);
        }

        if (settings.Review)
        {
            // Review mode: the summary and token estimate, then wait. The full payload is in the audit file.
            gate.Review = (r, _) =>
            {
                RenderRequestSummary(r);
                return Task.FromResult(AnsiConsole.Confirm("Send this request?", defaultValue: true));
            };
        }

        var ledger = settings.DryRun || settings.Replay is not null ? null : new SpendLedger(SpendLedger.DefaultPath, budget.GlobalUsd);
        var meter = new CostMeter(Options.Create(pricing), ledger);
        var loop = new AgentLoop(gate, investigation.Tools, new PromptBuilder(cases), cases, meter, ledger, investigation.Redactor.Map);
        loop.StepCompleted += RenderStep;

        AgentOutcome outcome;
        try
        {
            // Dry-run has nobody to ask: pausing tools stop the loop there, as on Day 4.
            outcome = await loop.RunAsync(cf, settings.DryRun ? null : new SpectreHumanChannel(), ct);
        }
        catch (OutboundDeniedException ex)
        {
            AnsiConsole.MarkupLineInterpolated($"[yellow]{ex.Message}[/] Case saved in {cases.DirectoryFor(cf.Id)}.");
            return 1;
        }
        catch (ReplayMissException ex)
        {
            AnsiConsole.MarkupLineInterpolated($"[red]{ex.Message}[/]");
            return 1;
        }

        RenderOutcome(outcome, investigation, meter, cases, outbound, settings.Replay is not null);
        if (outcome.Report is not null)
        {
            var path = ReportWriter.Write(outcome.Case, cases, code?.Queries, investigation.Redactor.Map, pricing, outcome.Reason);
            AnsiConsole.MarkupLineInterpolated($"Report written to [bold]{path}[/]");
        }

        return 0;
    }

    private static void RenderRequest(OutboundRequest r)
    {
        var rows = new List<Spectre.Console.Rendering.IRenderable>();
        foreach (var m in r.Messages)
        {
            foreach (var c in m.Contents)
            {
                var (label, text) = c switch
                {
                    TextContent t => (m.Role.Value, t.Text),
                    FunctionCallContent f => ($"{m.Role.Value} -> call", $"{f.Name} {f.ArgumentsJson()}  (id {f.CallId})"),
                    FunctionResultContent res => ($"tool <- {res.CallId}", Shorten(res.Result?.ToString() ?? "")),
                    _ => (m.Role.Value, c.GetType().Name),
                };
                rows.Add(new Text(label, new Style(Color.Grey, decoration: Decoration.Bold)));
                rows.Add(new Text(text));
            }
        }

        var tools = r.Options?.Tools?.Count ?? 0;
        var redactions = r.Redactions.Count == 0 ? "none" : string.Join(", ", r.Redactions.Select(x => $"{x.Key} {x.Value}"));
        AnsiConsole.Write(new Panel(new Rows(rows))
            .Header($"Request {r.Sequence}: ~{r.EstimatedInputTokens:N0} input tokens incl. {tools} tool schemas | redactions: {Markup.Escape(redactions)}")
            .Border(BoxBorder.Rounded)
            .Expand());
    }

    private static void RenderRequestSummary(OutboundRequest r)
    {
        var redactions = r.Redactions.Count == 0 ? "none" : string.Join(", ", r.Redactions.Select(x => $"{x.Key} {x.Value}"));
        var last = r.Messages.LastOrDefault(m => m.Role != ChatRole.System);
        var preview = last?.Contents.FirstOrDefault() switch
        {
            TextContent t => t.Text,
            FunctionResultContent res => $"tool result for {res.CallId}",
            _ => "",
        };
        AnsiConsole.MarkupLineInterpolated(
            $"[bold]Request {r.Sequence}[/]: {r.Messages.Count} messages, ~{r.EstimatedInputTokens:N0} input tokens, redactions: {redactions}");
        var oneLine = preview.ReplaceLineEndings(" ");
        AnsiConsole.MarkupLineInterpolated($"[dim]Last message: {(oneLine.Length <= 200 ? oneLine : oneLine[..200] + "...")}[/]");
    }

    private static void RenderStep(StepCompleted s)
    {
        var what = s.Step.IsTextOnly
            ? "text reply, no tool call"
            : string.Join("; ", s.Step.Calls.Select(c => (c.IsError ? "[error] " : "") + c.Summary));
        AnsiConsole.MarkupLineInterpolated($"[bold]Step {s.Step.Number}[/] [dim](~{s.EstimatedInputTokens:N0} tokens in, ${s.SpentUsd:0.0000} spent)[/] {what}");
    }

    private static void RenderOutcome(AgentOutcome outcome, Investigation investigation, CostMeter meter, CaseStore cases, OutboundOptions outbound, bool replayed)
    {
        var color = outcome.Kind switch
        {
            AgentOutcomeKind.Finished => "green",
            AgentOutcomeKind.Paused => "yellow",
            _ => "red",
        };
        var reason = outcome.Reason is null ? "" : $" ({outcome.Reason})";
        AnsiConsole.MarkupLine($"[{color}]{outcome.Kind}{Markup.Escape(reason)}[/] after {outcome.Case.Steps.Count} steps.");

        if (outcome.Kind == AgentOutcomeKind.Paused)
        {
            foreach (var q in outcome.Case.OpenQuestions.Where(q => q.Answer is null))
            {
                AnsiConsole.MarkupLineInterpolated($"  [bold]{q.Id}[/] {q.Question} [dim](why: {q.Why})[/]");
            }

            AnsiConsole.MarkupLine("[dim]Paused: dry-run has nobody to answer. Run without --dry-run to answer and continue.[/]");
        }

        if (outcome.Report is { } report)
        {
            // Pseudonyms go back to real values only here, on the developer's screen.
            var text = investigation.Redactor.Map.Restore(JsonSerializer.Serialize(report, ReportJson));
            AnsiConsole.Write(new Panel(new Text(text)).Header("Report (finish_investigation)").Border(BoxBorder.Rounded).Expand());
        }

        AnsiConsole.MarkupLineInterpolated(
            $"[dim]Tokens {meter.InputTokens:N0} in / {meter.OutputTokens:N0} out. Case {cases.DirectoryFor(outcome.Case.Id)}. Audit {Path.GetFullPath(outbound.AuditDirectory)} (emberops audit {outcome.Case.Id})[/]");
        AnsiConsole.MarkupLineInterpolated($"[bold]{SpendLine.For(meter.Spent, outbound.Mode, replayed)}[/]");
    }

    private static string Shorten(string text) =>
        text.Length <= ShownResultChars ? text : text[..ShownResultChars] + $"\n... ({text.Length - ShownResultChars:N0} more characters in the audit file)";
}
