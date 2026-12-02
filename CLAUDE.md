# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

EmberOps is an incident-investigation agent in .NET 10. It takes a support ticket, log files and a C# repository, gathers evidence with local deterministic code, then runs a tool-calling agent loop against Muse Ember (Meta's OpenAI-compatible API, through `Microsoft.Extensions.AI.IChatClient`). The output is a root-cause report in which every citation has been checked.

The project is being built day by day from `docs/tasks/day-NN-*.md`, following `docs/EmberOps – Build Plan.md` and `docs/EmberOps – Implementation Guide.md`. The task files are the spec. The owner writes the code to learn, so give hints and point to APIs unless they ask for finished code. `docs/EmberOps – Data Flow.html` is an animated map of the whole pipeline. `docs/emberops-data-flow.gif` is a recording of it, shown in the README. If the pipeline changes, update the HTML and record the GIF again.

## Commands

```bash
dotnet build EmberOps.slnx                      # keep this green, warnings included
dotnet test EmberOps.slnx                       # xUnit, all test projects
dotnet test tests/EmberOps.Agent.Tests          # one project
dotnet test tests/EmberOps.Agent.Tests --filter "FullyQualifiedName~ReplayTests"   # one class / test

# CLI (run from the repo root: state lives in ./.emberops/)
dotnet run --project src/EmberOps.Cli -- ping
dotnet run --project src/EmberOps.Cli -- index samples/PaymentsDemo     # one index per repo in .emberops/indexes/
dotnet run --project src/EmberOps.Cli -- index --list                    # indexed repos and whether each is up to date
dotnet run --project src/EmberOps.Cli -- search "transaction lookup"     # add --repo <path> when several are indexed
dotnet run --project src/EmberOps.Cli -- timeline --ticket samples/PaymentsDemo/logs/ticket-12345.md --logs samples/PaymentsDemo/logs
dotnet run --project src/EmberOps.Cli -- investigate --ticket samples/PaymentsDemo/logs/ticket-12345.md --logs samples/PaymentsDemo/logs --repo samples/PaymentsDemo --dry-run
dotnet run --project src/EmberOps.Cli -- audit last                      # outbound requests of a case: tokens, cost, redacted values
dotnet run --project src/EmberOps.Cli -- apply-patch last                # apply the report's patch, run the repo's tests; --revert undoes it

# Web UI (Blazor Server)
dotnet run --project src/EmberOps.Web
```

`investigate` modes, at most one at a time (`--review` may go with `--record`):
- `--dry-run`: nothing is sent and no money is spent. The gate runs offline and prints each request with its token estimate.
- `--review`: asks before each request is sent.
- `--record <name>` / `--replay <name>`: save responses to `.emberops/replay/<name>`, or answer requests from that cassette with no network and no cost. Use replay to rerun a live run deterministically. A `.locked` file in a cassette folder blocks `--record` (the `demo` cassette has one).

`samples/PaymentsDemo` is the target repo for the demo. It has its own solution and tests (`dotnet test samples/PaymentsDemo/PaymentsDemo.slnx`), and `logs/` holds a ticket plus JSON, text and CSV logs. `aspire/` has an Aspire AppHost (`aspire-run.ps1`, Windows, needs Docker).

## Configuration

- The CLI reads `emberops.json` in the current directory, then `EMBEROPS_`-prefixed env vars (e.g. `EMBEROPS_Ember__Model`). The Web app reads the same sources on top of `appsettings.json`, after `Workspace.Find` changes the current directory to the workspace. This way both front ends share one `.emberops/` folder: index, cases, ledger.
- The API key is only ever read from the env var named by `Ember:ApiKeyEnvVar` (default `MODEL_API_KEY`). Never put it in a config file.
- Sections: `Ember` (endpoint, model, `Models` list), `Pricing`, `Budget` (per-investigation / global caps), `Outbound` (audit dir, path deny globs). The shared DI wiring is `AddEmberOps` in `src/EmberOps.Agent/EmberOpsServiceCollectionExtensions.cs`.
- `.emberops/` (indexes/, cases, outbound audit, replay cassettes, spend.json) is gitignored. Cassettes hold prompts with code and log snippets, so never commit them.

## Architecture

Dependencies flow inward. `Core` holds the shared records (evidence IDs, LogEvent, CodeSymbol, TicketFacts, hypotheses) and the `ISymbolLookup` abstraction. `Indexing`, `Logs`, `Redaction`, `Execution` and `Reports` are independent libraries. `Agent` composes them. `Cli` (Spectre.Console) and `Web` (Blazor Server) are thin front ends over the same `Agent` pieces. `Web/Services/InvestigationRun.cs` only wires what `InvestigateCommand` already uses.

**Deterministic preparation (free, local).** `RepositoryIndexer` uses Roslyn (MSBuildWorkspace) to fill a SQLite store with FTS5 search. Each repository has its own file in `.emberops/indexes/`, named `<folder>-<hash of the normalized path>.db` by `IndexCatalog`. `IndexBuilder` builds into a temp file and moves it into place. `IndexFreshness` marks an index stale when an indexed file was deleted or any source, project or appsettings file is newer than the build. A legacy `.emberops/index.db` is moved into the catalog on first use. The Web app indexes in-process through `IndexingService`; MSBuild itself runs in Roslyn's BuildHost process. `CaseFile.RepoPath` records which index a case used, so `ReportLoader` checks citations against that one. `TicketParser` produces `TicketFacts`. `ParserSelector` picks a JSON-lines, text or CSV parser and produces `LogEvent`s. `TimelinePipeline` correlates events by the ticket's IDs, scores them with `RelevanceScorer`, keeps the top 60 per timeline, and maps each one to code through `CodeMapper` and `ISymbolLookup`. `InvestigationSetup.Create` builds the `CaseFile`: the ticket is evidence `E-001`, each log file is `E-002` onward. It also builds the `ToolRegistry` and a per-case `Redactor`/`PseudonymMap`. The model sees only what these produce.

**Agent loop (`AgentLoop.RunAsync`).** Each step does the following:
1. `PromptBuilder` rebuilds the whole request from the `CaseFile`. There is no growing chat history.
2. The budget is checked *before* the call, using the token estimate, against both `BudgetUsd` and the global `SpendLedger`.
3. `IChatClient` is called. The loop ends when `finish_investigation` succeeds, when a human tool pauses (`PauseKind`), or when a limit forces a conclusion. Limits are max steps, budget, or two text-only replies in a row. `ForceConcludeAsync` then makes one last call that offers only `finish_investigation`, and builds a local `blocked` report if that also fails.

The case is saved after every step, and each tool result is written to the case folder.

Invariants that are easy to break:
- **`OutboundGate` must be the outermost `IChatClient`.** It wraps the recording or replay client, which wraps the real `EmberClient`. Only redacted text gets past it, cassettes included. It writes an audit file for every request.
- **The prompt prefix must be byte-stable.** That covers the system prompt (`Prompting/SystemPrompt.md`) and the tool schemas, which stay in registration order. Prompt caching and replay request hashes depend on it, and so do the existing cassettes. The default model is stored as `null` in `CaseLimits.Model` for the same reason.
- **`ToolRegistry.InvokeAsync` never throws for a bad call.** Unknown tools, bad JSON, `ToolArgumentException` and handler failures all become error `ToolResult`s that the model can correct. Results are redacted, checked against `PathDenyList`, and capped at 24,000 characters. Every call ID in a turn must get exactly one result, even when one of them pauses or finishes.
- **Use `ChatToolMode.Auto`.** Meta rejects `required` and can't be forced to call a named tool. That's why text-only turns are counted and why force-conclude narrows the tool list instead.
- Reasoning effort is low while investigating and high in the `Concluding` phase.
- Pseudonyms are restored to real values only for display: the CLI report panel and `ReportWriter`.

**People and results.** `request_evidence` and `propose_command` go through `IHumanChannel` (`SpectreHumanChannel`, `WebHumanChannel`). With no channel (dry-run) the loop returns `Paused`. Approved commands run through `Execution` (`AllowList`, `CommandRunner`) in the repo root. `finish_investigation` passes its report through `CitationValidator` with `CaseCitationSource`: evidence IDs must exist and lines must be in range. A failing report goes back to the model as an error, and after a forced conclusion bad refs are kept but marked. `ReportWriter` produces `.emberops/cases/<id>/report.md` (`MarkdownRenderer`) and `report.html` (`HtmlRenderer`: self-contained, evidence refs expand to the cited lines via `CaseCitationSource.Excerpt`). The Web `Report` page loads them through `ReportLoader`, and `/runs/{id}/report.html` renders the HTML on demand. Audit files carry the case ID; `AuditLog.ForCase` reads them for `emberops audit` and the Web run page.

## Conventions

- Central package management: versions live in `Directory.Packages.props`, and `.csproj` files have `PackageReference` with no version. `Directory.Build.props` sets net10.0, nullable and implicit usings for every project.
- `.editorconfig`: CRLF line endings, 4-space indent, `var` for built-in and apparent types.
- Tests use hand-written fakes for `IChatClient` and replay cassettes. They never call the live model.
- `docs/tasks/README.md` asks for small commits (one per task) and a green build.
