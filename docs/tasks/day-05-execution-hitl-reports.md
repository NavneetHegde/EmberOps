# Day 5 – Execution, human-in-the-loop and reports (Nov 29)

## Goal

**The first full run.** From the CLI, with the live model: the agent investigates PaymentsDemo, asks you questions, proposes `dotnet test --filter Refund`, you approve it, and it writes a Markdown report whose citations all exist.

## Why this day matters

Today the system becomes a real investigation partner instead of a script. Three new things happen:

1. **The loop pauses for a person** and resumes with their answer as new evidence.
2. **The agent can gather evidence by running code**, but only what you approve.
3. **The output is checked.** The report can't cite a file, line or log event that doesn't exist.

This is also the build plan's most important milestone. If tonight's run works, you have a demo, even if the Web UI never ships.

## Concepts to learn today

* **Pausing an async loop.** The loop `await`s an interface (`IHumanChannel`). The CLI implementation blocks on a prompt; the Web implementation (Day 6) waits on a `TaskCompletionSource`. The loop doesn't know which.
* **Process control in .NET.** `ProcessStartInfo.ArgumentList` (no shell, no string quoting bugs), redirected output read asynchronously, timeouts, and `Kill(entireProcessTree: true)`.
* **Untrusted input.** A command suggested by the model may have been copied from a log line. A person must see every command before it runs.
* **Structured output through a tool.** The final report is the JSON arguments of `finish_investigation`. Its schema decides what the model is able to say.

## Tasks

### 1. Command runner: `EmberOps.Execution`

- [x] `CommandRequest(executable, args, workingDir, reason)` and `CommandResult(exitCode, stdout, stderr, duration, timedOut)`.
- [x] `CommandRunner.RunAsync` with `ArgumentList`, `UseShellExecute = false`, both streams read concurrently, a timeout (default 120 s) that kills the whole process tree.
- [x] Cap captured output (e.g. last 2,000 lines) and redact it before it becomes evidence.
- [x] `AllowList` – `dotnet build`, `dotnet test` (with `--filter`), `git log`, `git diff`, `git blame`. Match on executable **and** first argument, never on a string prefix.
- [x] `DotnetTestRunner` – runs `dotnet test --filter X --logger trx` and parses the `.trx` file into passed/failed test names. Clearer evidence than raw console output.

> **Pitfall:** Reading stdout to the end and then stderr can deadlock when stderr's buffer fills. Read both at the same time (`BeginOutputReadLine`/`BeginErrorReadLine`, or two tasks).

### 2. Human channel: `EmberOps.Agent/Human`

- [x] `IHumanChannel` with:
  - `Task<IReadOnlyList<Answer>> AskAsync(IReadOnlyList<Question> questions, CancellationToken ct)`
  - `Task<CommandDecision> ApproveAsync(CommandRequest request, bool onAllowList, CancellationToken ct)` – returns `Approve`, `Deny` or `Edit(newCommand)`.
- [x] Register `request_evidence` (schema from the guide, max 3 questions) and `propose_command(command, reason)`.
- [x] Change the loop so a pausing tool **awaits** the channel and continues, instead of stopping (yesterday's behaviour).
- [x] Each answer becomes a new `EvidenceItem` (`E-009`). If the answer is a file, run it through the Day 3 parsers.
- [x] A denied command returns "Developer denied this command" to the model, so it can choose another path.

### 3. CLI channel: `EmberOps.Cli/SpectreHumanChannel.cs`

- [x] Questions: show each question with its `why` and `kind` in a panel. Let the user type an answer, give a file path, or type `skip`.
- [x] Commands: show the command, the reason, and a ⚠️ warning when it's not on the allow-list. Prompt `y / n / edit`.
- [x] `Review` gate mode: show the payload summary and token estimate; wait for Enter.

### 4. Report: `EmberOps.Reports`

- [x] `InvestigationReport` model matching the guide's JSON schema. Register `finish_investigation` with that schema as its parameters.
- [x] `CitationValidator` checks every `ref`:
  - `E-002:L118` → evidence exists and has that line,
  - `src/x.cs:88-104` → file is in the index and the range is inside it,
  - `E-009` → evidence exists.
- [x] If any ref is invalid, return the list of bad refs to the model as the tool result, and let it call `finish_investigation` again (once). After that, render and mark bad refs ⚠️.
- [x] Reverse pseudonyms (`PseudonymMap`) before rendering. The model saw `[CUST:3]`; the developer reads the real value.
- [x] `MarkdownRenderer` with the sections from the guide, the appendix (steps, tokens, cost), and the required footer: *"Findings must be verified against the actual source code and logs."*
- [x] Write to `.emberops/cases/<id>/report.md`.

### 5. Full live run

- [x] `emberops investigate --ticket samples/PaymentsDemo/logs/ticket-12345.md --logs samples/PaymentsDemo/logs --repo samples/PaymentsDemo`
- [x] Use the recording client, so this run can be replayed for free tomorrow.
- [ ] Answer the questions as in the demo script: "transCookie differs, Duplicate Payment Check is disabled."
- [ ] Approve the `dotnet test` command. Read the report.
- [ ] Write down: number of steps, total tokens, cost, and anything the agent did that you didn't expect.

## Done when

- [ ] A live run completes and `report.md` names `TransactionLookup.FindAsync` as the root cause.
- [x] Every citation in the report is valid.
- [ ] The duplicate-check hypothesis appears under rejected hypotheses.
- [x] Cost of the run is under $0.50 (target ≈ $0.07).
- [x] The run is recorded for replay.

## Check your understanding

1. Why use `ArgumentList` instead of building one command string?
2. Why match the allow-list on executable and first argument instead of `command.StartsWith("dotnet test")`?
3. The model cites `RefundProcessor.cs:63` but the method ends at line 58. Walk through what happens.
4. Why do denied commands go back to the model instead of ending the run?
5. Why does `IHumanChannel` make the Web UI on Day 6 a "thin layer"?

## Journal

*Record the run's numbers here. What surprised you? What would you change?*
