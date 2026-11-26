using EmberOps.Agent.Human;
using EmberOps.Execution;
using Spectre.Console;

namespace EmberOps.Cli;

/// <summary>
/// The terminal side of <see cref="IHumanChannel"/>: questions and command approvals as Spectre prompts.
/// The loop awaits these calls; a prompt blocking on the console is simply a slow await.
/// </summary>
internal sealed class SpectreHumanChannel : IHumanChannel
{
    public Task<IReadOnlyList<Answer>> AskAsync(IReadOnlyList<Question> questions, CancellationToken ct)
    {
        AnsiConsole.Write(new Rule("[yellow]The agent has questions[/]").LeftJustified());
        var answers = new List<Answer>();
        foreach (var q in questions)
        {
            ct.ThrowIfCancellationRequested();
            var body = new Rows(
                new Text(q.Text, new Style(decoration: Decoration.Bold)),
                new Text($"Why: {q.Why}", new Style(Color.Grey)),
                new Text($"Kind: {q.Kind}", new Style(Color.Grey)));
            AnsiConsole.Write(new Panel(body).Header(q.Id).Border(BoxBorder.Rounded));

            var reply = AnsiConsole.Prompt(new TextPrompt<string>("Answer ([dim]text, a file path, or[/] skip):").AllowEmpty()).Trim();
            if (reply.Length == 0 || reply.Equals("skip", StringComparison.OrdinalIgnoreCase))
            {
                answers.Add(Answer.Skip(q.Id));
            }
            else if (File.Exists(reply.Trim('"')))
            {
                answers.Add(new Answer(q.Id, FilePath: Path.GetFullPath(reply.Trim('"'))));
            }
            else
            {
                answers.Add(new Answer(q.Id, Text: reply));
            }
        }

        return Task.FromResult<IReadOnlyList<Answer>>(answers);
    }

    public Task<CommandDecision> ApproveAsync(CommandRequest request, bool onAllowList, string? warning, CancellationToken ct)
    {
        var rows = new List<Spectre.Console.Rendering.IRenderable>
        {
            new Text(request.Display, new Style(Color.Aqua, decoration: Decoration.Bold)),
            new Text($"Reason: {request.Reason}"),
            new Text($"Runs in: {request.WorkingDir}", new Style(Color.Grey)),
        };
        if (!onAllowList)
        {
            rows.Add(new Text($"⚠️  Not on the allow-list: {warning}", new Style(Color.Yellow, decoration: Decoration.Bold)));
            rows.Add(new Text("This command was suggested by the model. Read it before approving.", new Style(Color.Yellow)));
        }

        AnsiConsole.Write(new Panel(new Rows(rows)).Header("The agent wants to run a command").Border(BoxBorder.Rounded));

        var choice = AnsiConsole.Prompt(new TextPrompt<string>("Run it? [green]y[/] / [red]n[/] / [blue]edit[/]")
            .DefaultValue(onAllowList ? "y" : "n")
            .Validate(s => s.Trim().ToLowerInvariant() is "y" or "n" or "edit" or "yes" or "no" or "e"
                ? ValidationResult.Success()
                : ValidationResult.Error("Type y, n or edit.")));

        switch (choice.Trim().ToLowerInvariant())
        {
            case "y" or "yes":
                return Task.FromResult(CommandDecision.Approve);
            case "n" or "no":
                return Task.FromResult(CommandDecision.Deny);
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var edited = AnsiConsole.Prompt(new TextPrompt<string>("Command to run instead:").DefaultValue(request.Display));
            try
            {
                return Task.FromResult(CommandDecision.Edit(CommandRequest.Parse(edited, request.WorkingDir, request.Reason)));
            }
            catch (FormatException ex)
            {
                AnsiConsole.MarkupLineInterpolated($"[red]{ex.Message}[/]");
            }
        }
    }
}
