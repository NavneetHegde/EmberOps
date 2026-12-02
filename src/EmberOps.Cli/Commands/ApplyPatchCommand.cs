using System.ComponentModel;
using System.Text.Json;
using EmberOps.Agent.Case;
using EmberOps.Cli.Infrastructure;
using EmberOps.Execution;
using EmberOps.Reports;
using Spectre.Console;
using Spectre.Console.Cli;

namespace EmberOps.Cli.Commands;

/// <summary>
/// <c>emberops apply-patch &lt;case&gt;</c>: applies the report's <c>proposed_patch</c> to the repository the case
/// investigated, then runs <c>dotnet test</c> there: the red-to-green step of the demo. <c>--revert</c> puts the
/// files back (and runs the tests again, to show red), so the demo can be shown again.
/// </summary>
internal sealed class ApplyPatchCommand(CaseStore cases) : AsyncCommand<ApplyPatchCommand.Settings>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "<case>")]
        [Description("Case ID, a unique prefix of one, or 'last'.")]
        public string Case { get; set; } = string.Empty;

        [CommandOption("--revert")]
        [Description("Put back the files an earlier apply-patch changed.")]
        public bool Revert { get; set; }

        [CommandOption("--no-test")]
        [Description("Don't run dotnet test afterwards.")]
        public bool NoTest { get; set; }

        [CommandOption("--repo <path>")]
        [Description("Repository to patch. Defaults to the one the case investigated.")]
        public string? Repo { get; set; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken ct)
    {
        if (CliInputs.ResolveCase(cases, settings.Case) is not { } id)
        {
            return 1;
        }

        var cf = cases.Load(id);
        var repo = settings.Repo ?? cf.RepoPath;
        if (repo is null || !Directory.Exists(repo))
        {
            AnsiConsole.MarkupLineInterpolated($"[red]The case doesn't record a repository that exists here ({repo ?? "none"}).[/] Pass --repo <path>.");
            return 1;
        }

        var applied = Path.Combine(cases.DirectoryFor(id), "patch-applied.json");
        int result;
        if (settings.Revert)
        {
            result = Revert(applied, repo);
        }
        else
        {
            result = Apply(id, applied, repo);
        }

        if (result != 0 || settings.NoTest)
        {
            return result;
        }

        return await TestAsync(repo, ct);
    }

    private int Apply(string id, string appliedPath, string repo)
    {
        if (File.Exists(appliedPath))
        {
            AnsiConsole.MarkupLineInterpolated($"[yellow]This case's patch is already applied.[/] Run [bold]emberops apply-patch {id} --revert[/] first.");
            return 1;
        }

        var reportPath = Path.Combine(cases.DirectoryFor(id), "report.json");
        if (!File.Exists(reportPath))
        {
            AnsiConsole.MarkupLineInterpolated($"[red]Case {id} has no report yet.[/]");
            return 1;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
        var report = InvestigationReport.FromJson(doc.RootElement);
        if (report.ProposedPatch is not { } patch)
        {
            AnsiConsole.MarkupLine("[yellow]The report has no proposed patch.[/]");
            return 1;
        }

        // A diff without a file header gets the report's file to change, when there's exactly one.
        var fallback = report.FilesToChange.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is [var only] ? only : null;
        IReadOnlyList<FileEdit> edits;
        try
        {
            edits = PatchApplier.Plan(patch, repo, fallback);
        }
        catch (PatchException ex)
        {
            AnsiConsole.MarkupLineInterpolated($"[red]The patch can't be applied automatically:[/] {ex.Message}");
            AnsiConsole.Write(new Panel(new Text(patch)).Header("proposed_patch").Border(BoxBorder.Rounded));
            AnsiConsole.MarkupLine("[dim]Apply it by hand, then run the tests.[/]");
            return 1;
        }

        PatchApplier.Write(edits, repo);
        File.WriteAllText(appliedPath, JsonSerializer.Serialize(edits, Json));
        foreach (var e in edits)
        {
            AnsiConsole.MarkupLineInterpolated($"[green]Patched[/] {e.Path}");
        }

        AnsiConsole.MarkupLineInterpolated($"[dim]Undo with: emberops apply-patch {id} --revert[/]");
        return 0;
    }

    private static int Revert(string appliedPath, string repo)
    {
        if (!File.Exists(appliedPath))
        {
            AnsiConsole.MarkupLine("[yellow]Nothing to revert: apply-patch hasn't changed any files for this case.[/]");
            return 1;
        }

        var edits = JsonSerializer.Deserialize<List<FileEdit>>(File.ReadAllText(appliedPath), Json) ?? [];

        // Only put a file back if it still holds what apply-patch wrote; otherwise someone edited it since.
        var changed = edits.Where(e => !File.Exists(Path.Combine(repo, e.Path)) || File.ReadAllText(Path.Combine(repo, e.Path)) != e.After).ToList();
        if (changed.Count > 0)
        {
            AnsiConsole.MarkupLineInterpolated(
                $"[red]{string.Join(", ", changed.Select(e => e.Path))} changed after the patch was applied, so it wasn't reverted.[/] Revert it with git instead.");
            return 1;
        }

        PatchApplier.Write(edits, repo, reverse: true);
        File.Delete(appliedPath);
        foreach (var e in edits)
        {
            AnsiConsole.MarkupLineInterpolated($"[green]Reverted[/] {e.Path}");
        }

        return 0;
    }

    private static async Task<int> TestAsync(string repo, CancellationToken ct)
    {
        var request = new CommandRequest("dotnet", ["test"], Path.GetFullPath(repo), "Regression test after apply-patch");
        AnsiConsole.MarkupLineInterpolated($"[dim]Running {request.Display} in {request.WorkingDir}...[/]");
        var run = await new DotnetTestRunner(new CommandRunner()).RunAsync(request, TimeSpan.FromMinutes(5), ct);

        foreach (var t in run.Tests.OrderBy(t => t.Outcome != "Failed").ThenBy(t => t.Name, StringComparer.Ordinal))
        {
            var mark = t.Outcome switch { "Passed" => "[green]✓[/]", "Failed" => "[red]✗[/]", _ => "[yellow]-[/]" };
            AnsiConsole.MarkupLine($"  {mark} {Markup.Escape(t.Name)}");
        }

        if (run.Tests.Count == 0)
        {
            AnsiConsole.WriteLine(run.Command.Stdout.Length > 0 ? run.Command.Stdout : run.Command.Stderr);
        }

        var failed = run.Failed.Count();
        AnsiConsole.MarkupLine(failed == 0 && run.Command.Succeeded
            ? $"[green bold]Green: {run.Passed.Count()} passed.[/]"
            : $"[red bold]Red: {failed} failed, {run.Passed.Count()} passed.[/]");
        return failed == 0 && run.Command.Succeeded ? 0 : 2;
    }
}
