using System.ComponentModel;
using System.Globalization;
using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Model;
using EmberOps.Cli.Infrastructure;
using Microsoft.Extensions.Options;
using Spectre.Console;
using Spectre.Console.Cli;

namespace EmberOps.Cli.Commands;

/// <summary>
/// <c>emberops audit &lt;case&gt;</c>: every request the case sent through the outbound gate, from the audit files in
/// <c>.emberops/outbound/</c>: when, how many tokens went each way, what it cost and how much was redacted.
/// </summary>
internal sealed class AuditCommand(CaseStore cases, IOptions<OutboundOptions> outbound) : Command<AuditCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "<case>")]
        [Description("Case ID, a unique prefix of one, or 'last'.")]
        public string Case { get; set; } = string.Empty;
    }

    public override int Execute(CommandContext context, Settings settings, CancellationToken ct)
    {
        if (CliInputs.ResolveCase(cases, settings.Case) is not { } id)
        {
            return 1;
        }

        var cf = cases.Load(id);
        var saved = File.GetLastWriteTimeUtc(Path.Combine(cases.DirectoryFor(id), "case.json"));
        var entries = AuditLog.ForCase(outbound.Value.AuditDirectory, cf, new DateTimeOffset(saved, TimeSpan.Zero));

        AnsiConsole.MarkupLineInterpolated($"Case [bold]{id}[/]: ticket {cf.Ticket.TicketId}, {cf.Steps.Count} steps.");
        if (entries.Count == 0)
        {
            AnsiConsole.MarkupLineInterpolated($"[yellow]No audit records for this case in {Path.GetFullPath(outbound.Value.AuditDirectory)}.[/]");
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("#")
            .AddColumn("Time")
            .AddColumn("Mode")
            .AddColumn(new TableColumn("Tokens in").RightAligned())
            .AddColumn(new TableColumn("Tokens out").RightAligned())
            .AddColumn(new TableColumn("Cost").RightAligned())
            .AddColumn(new TableColumn("Redacted").RightAligned())
            .AddColumn("Rules");

        foreach (var e in entries)
        {
            var mode = e.Sent ? e.Mode : $"{e.Mode} (not sent)";
            var tokensIn = e.Sent ? e.InputTokens.ToString("N0", CultureInfo.InvariantCulture) : $"~{e.EstimatedInputTokens:N0}";
            var rules = e.Redactions.Count == 0 ? "" : string.Join(", ", e.Redactions.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key} {r.Value}"));
            table.AddRow(
                e.Sequence.ToString(CultureInfo.InvariantCulture),
                e.At.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                Markup.Escape(mode),
                tokensIn,
                e.OutputTokens.ToString("N0", CultureInfo.InvariantCulture),
                SpendLine.Usd(e.CostUsd),
                e.RedactedItems.ToString(CultureInfo.InvariantCulture),
                Markup.Escape(rules));
        }

        var sent = entries.Where(e => e.Sent).ToList();
        table.AddEmptyRow();
        table.AddRow(
            "[bold]Total[/]",
            $"{sent.Count} of {entries.Count} sent",
            "",
            $"[bold]{sent.Sum(e => e.InputTokens):N0}[/]",
            $"[bold]{sent.Sum(e => e.OutputTokens):N0}[/]",
            $"[bold]{SpendLine.Usd(entries.Sum(e => e.CostUsd))}[/]",
            $"[bold]{entries.Sum(e => e.RedactedItems)}[/]",
            "");

        AnsiConsole.Write(table);
        AnsiConsole.MarkupLineInterpolated($"[dim]Audit files: {Path.GetFullPath(outbound.Value.AuditDirectory)}. Each holds the full redacted request.[/]");
        return 0;
    }
}
