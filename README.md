# EmberOps

EmberOps investigates production incidents. Give it a support ticket, the logs, and the C# repository. It gathers evidence locally, then a tool-calling agent works out the root cause and writes a report in which every claim cites a log line or a line of code.

Built on .NET 10, Roslyn, SQLite, `Microsoft.Extensions.AI`, Spectre.Console and Blazor Server.

## Data flow

![EmberOps data flow: 15 scenes from ticket, logs and repo to a cited report](docs/emberops-data-flow.gif)

The animation plays one investigation in 15 scenes. Orange packets carry data forward and teal packets carry it back. For an interactive version you can pause and step through, with each component's input, output and source files, open [docs/EmberOps – Data Flow.html](docs/EmberOps%20–%20Data%20Flow.html) in a browser. GitHub shows HTML files as source, so use a local clone or download it.

<details>
<summary>Static diagram (Mermaid)</summary>

```mermaid
flowchart LR
    dev([Developer<br/>CLI or web UI])

    subgraph prep[Local preparation: free, nothing sent]
        direction LR
        ticket[TicketParser] -->|TicketFacts| tl[TimelinePipeline<br/>correlate · score · map to code]
        logs[Log parsers<br/>json · text · csv] -->|LogEvent| tl
        repo[RepositoryIndexer<br/>Roslyn] -->|symbols| idx[(indexes/*.db<br/>SQLite, one per repo)]
        idx -->|symbol lookup| tl
        tl -->|timelines| setup[InvestigationSetup]
        ticket -->|E-001| setup
        idx -->|code index| setup
        setup -->|case.json| case[(CaseFile)]
    end

    subgraph loop[Agent loop: one pass per model turn]
        direction LR
        prompt[PromptBuilder] -->|messages| budget[Budget check]
        budget --> gate[OutboundGate<br/>redact · audit]
        gate --> client[Chat client<br/>live · record · replay]
        turn[ModelTurn] -->|tool calls| reg[ToolRegistry<br/>validate · redact · cap]
        reg --> tools[Investigation tools]
        tools -->|ToolResult| step[Step record]
        step -.->|next step| prompt
    end

    llm{{Model API<br/>off the machine}}

    subgraph results[People and results]
        direction LR
        human[Human channel] -->|approved| runner[CommandRunner<br/>allow list]
        cite[CitationValidator] --> writer[ReportWriter<br/>restore real values]
        writer --> report[report.md · Report page]
    end

    dev -->|ticket · logs · repo| ticket & logs & repo
    case --> prompt
    client -->|redacted request| llm
    llm -.->|response| turn
    tools -->|question / command| human
    human -.->|answers| tools
    runner -.->|command output| tools
    reg -->|finish_investigation| cite
    cite -.->|bad refs: retry| reg
    step -.->|live progress| dev
    report -.->|cited report| dev
```

Solid arrows carry data forward and dotted arrows carry it back.

</details>

1. **Preparation** is plain C#. Roslyn indexes the repository into SQLite. The ticket and logs are parsed, correlated by the ticket's IDs, scored, and mapped to the code that wrote each line. The ticket becomes evidence `E-001` and each log file `E-002` onward.
2. **The agent loop** rebuilds the prompt from the case file at every step and checks the budget before each call. Every request passes the outbound gate, which redacts secrets and personal data into stable pseudonyms and writes an audit file. The model picks tools such as `search_code`, `get_method`, `get_timeline` and `search_logs`. Their results go back into the case file.
3. **People and results.** The agent can ask the developer for evidence, or propose a command that only runs after approval and only if it's on the allow list. Its final report is rejected until every citation points at real evidence. Pseudonyms are turned back into real values only on the developer's screen.

## Quick start

Requires the .NET 10 SDK. The live model needs an API key in the `MODEL_API_KEY` environment variable. `--dry-run` and `--replay` don't.

```bash
dotnet build EmberOps.slnx
dotnet test EmberOps.slnx

# Index the demo repository (one index per repo; `index --list` shows them), then investigate its ticket without sending anything
dotnet run --project src/EmberOps.Cli -- index samples/PaymentsDemo
dotnet run --project src/EmberOps.Cli -- investigate \
  --ticket samples/PaymentsDemo/logs/ticket-12345.md \
  --logs samples/PaymentsDemo/logs \
  --repo samples/PaymentsDemo --dry-run

# Web UI
dotnet run --project src/EmberOps.Web
```

Other `investigate` modes: `--review` asks before each request is sent, `--record <name>` saves the model's responses, and `--replay <name>` reruns from those responses with no network and no cost.

Local state lives in `.emberops/`: the index, case files, outbound audit, recordings and the spend ledger. It is gitignored. Recordings contain code and log snippets, so don't commit them.

## The demo: ticket to green test

`samples/PaymentsDemo` is a small refund service with a planted bug and its regression test, which starts red. Ticket #12345 says a refund was marked Completed but never reached the payment provider. The logs hold about 5,000 lines of noise around the 4 events that matter.

```bash
# 0. The regression test is red
dotnet test samples/PaymentsDemo/PaymentsDemo.slnx

# 1. Investigate with the live model (needs MODEL_API_KEY); ends with "This investigation cost $0.0X."
dotnet run --project src/EmberOps.Cli -- investigate   --ticket samples/PaymentsDemo/logs/ticket-12345.md   --logs samples/PaymentsDemo/logs --repo samples/PaymentsDemo

# 2. Every request that left the machine: time, tokens in/out, cost, redacted values
dotnet run --project src/EmberOps.Cli -- audit last

# 3. Apply the report's proposed patch and rerun the tests: green
dotnet run --project src/EmberOps.Cli -- apply-patch last

# 4. Put the file back (the test is red again), ready to show it once more
dotnet run --project src/EmberOps.Cli -- apply-patch last --revert
```

Each case folder `.emberops/cases/<id>/` gets `report.md` and `report.html`. The HTML report is one self-contained file with no scripts or external requests. Every evidence ref in it opens to show the log lines or code it cites. The Web UI's report page has the same expandable rows and an **HTML report** button.

A committed example from a real run: [docs/sample-report/report.html](docs/sample-report/report.html) (download it and open it locally, since GitHub shows HTML as source) and [docs/sample-report/report.md](docs/sample-report/report.md).

### Fallback: replay

If the network or the API fails during a demo, rerun a recorded investigation from a cassette, with no network and no cost:

```bash
dotnet run --project src/EmberOps.Cli -- investigate   --ticket samples/PaymentsDemo/logs/ticket-12345.md   --logs samples/PaymentsDemo/logs --repo samples/PaymentsDemo --replay demo
```

To record a cassette, run once with `--record demo`. A cassette folder that holds a `.locked` file can't be recorded over, which keeps a good demo run safe. Create the file once you have a run you like. Replay only answers requests it has seen: a change to the system prompt, the tool schemas or the code index makes new request hashes, and the replay stops with a miss. Cassettes live in the gitignored `.emberops/replay/`, so a fresh clone has to record its own.

## What leaves the machine

- **Redaction.** Ticket text, log lines, code and tool results pass through `EmberOps.Redaction` before they reach a prompt. Emails, phone numbers, card numbers (Luhn-checked), JWTs, API keys, bearer tokens, connection strings and secret-looking config values become stable pseudonyms like `[EMAIL:1]` or `[REDACTED:token]`. The same value always gets the same placeholder, so the model can still reason about it. Real values come back only on the developer's screen and in the written report.
- **Path deny list.** Tool results from files matching `Outbound:DenyGlobs` (`.env`, keys, secrets files and similar) never reach a prompt.
- **Outbound gate.** `OutboundGate` is the one `IChatClient` the agent talks to. It redacts again, estimates tokens, and writes one audit file per request to `.emberops/outbound/`. The file holds the full redacted payload, the usage, the cost, and the number of redacted values. In `--dry-run` nothing is sent, and `--review` asks before each request. `emberops audit <case>` and the Web run page's *Outbound requests* table read these files.
- **Budget.** Each run has a cap (`--budget`, default $0.50), and the gate checks it before every call, together with a global cap tracked in `.emberops/spend.json`.

## Cost per run

Measured on Dec 1 on the PaymentsDemo ticket with `muse-ember-1.0` ($0.10 per million input tokens, $0.50 per million output). A run takes 8 to 11 steps, about 40,000 to 70,000 input and 5,000 to 8,000 output tokens, and **about $0.01**. A dry-run or a replay costs nothing. The tuning runs and their numbers are in [docs/tasks/day-07-polish.md](docs/tasks/day-07-polish.md).

## Repository layout

| Path | What it holds |
| ---- | ------------- |
| `src/EmberOps.Core` | Shared records: evidence, log events, code symbols, ticket facts, hypotheses |
| `src/EmberOps.Indexing` | Roslyn symbol extraction, SQLite store, code search |
| `src/EmberOps.Logs` | Ticket and log parsers, timelines, log-to-code mapping |
| `src/EmberOps.Redaction` | Redaction rules, pseudonym map, path deny list |
| `src/EmberOps.Agent` | Agent loop, prompt builder, tools, outbound gate, budget, case store |
| `src/EmberOps.Execution` | Allow-listed command runner, `dotnet test` runner, patch applier |
| `src/EmberOps.Reports` | Report model, citation validator, Markdown and HTML renderers |
| `src/EmberOps.Cli` | `emberops` command line |
| `src/EmberOps.Web` | Blazor Server UI |
| `samples/PaymentsDemo` | Demo repository with a planted bug, its ticket and logs |
| `docs/` | Build plan, implementation guide, daily tasks, app designs, data flow |

## License

See [LICENSE](LICENSE).
