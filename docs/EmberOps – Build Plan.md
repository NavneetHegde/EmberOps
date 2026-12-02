# EmberOps – Build Plan

*Companion to [EmberOps – Implementation Guide](EmberOps%20–%20Implementation%20Guide.md). Written Nov 25, 2026.*

Starting point: the nine projects under `src/` exist and build, but they are empty. There are no packages, domain records, tests or samples yet.

## Changes to the guide

### API and agent loop

1. **Test Muse Ember first.** The guide's design assumed `api.meta.ai/v1` accepts four things through the OpenAI SDK: `tools`, `tool_choice: required`, `reasoning_effort` and the `usage` fields. Prove all four with a 20-line test on day 1, before writing any other code.
   * **Result, Nov 26:** `tool_choice: required` is rejected with HTTP 400 (*"only `auto` is supported"*; named-function choices and `none` aren't supported either). The loop uses `auto` instead, described in item 17. `reasoning_effort` and `usage` still need a live re-run of `emberops ping`.
2. **Rebuilding the prompt each step can break the message format.** OpenAI-style APIs reject a tool result that isn't paired with the assistant message that requested it. Re-send the last 3 steps as complete pairs (assistant request plus tool result). Fold older steps into one plain-text "step ledger" message.
3. **Several tool calls can come back in one turn.** Run every call that doesn't pause, and answer every call ID. Only then pause for `request_evidence` or `propose_command`.
4. **Check the budget before each call, using the token estimate.** The guide checks after the call, so one large step can overshoot the cap.
5. **Make `CostMeter` an injected service with rates from config, not a static class.** The guide already says rates should come from config. A static class also makes it hard to test with the fake model client.
6. **Treat a bad citation as an error the model can fix.** When a `ref` in `finish_investigation` doesn't exist, return the error to the model and let it retry once before rendering.
7. **Reverse the redaction pseudonyms when rendering the report.** The model's report will contain `[CUST:3]` and similar tokens; the developer needs the real values back.

17. **Use `tool_choice: auto`, not `required`.** Meta rejects `required`, so the model may sometimes reply in plain text instead of calling a tool. The loop handles it:
    * The system prompt says to act only through tools, and that `finish_investigation` is the way to end.
    * A turn with no tool call is sent back with one reminder message (*"Respond by calling exactly one tool. If you are done, call finish_investigation."*). It still counts as a step, so it can't loop forever.
    * After 2 text-only turns in a row, conclude.
    * Force-conclude can't name `finish_investigation` either, so it sends a request whose tool list contains **only** `finish_investigation`. If the model still answers in text, the report is built from that text with status `blocked`.

### Gaps and inconsistencies

8. **`find_log_source` is missing from the tool registry table.** It's listed under the search API but not registered. Add it.
9. **Drop `Microsoft.Build.Locator`.** With Roslyn 5.x, `MSBuildWorkspace` loads projects in its own build-host process, so the Locator isn't needed. Adding it makes every project that depends on Indexing fail with error `MSBL001` (verified Nov 25). Still keep indexing in the CLI and have the Web project read `index.db`, so the web server never starts MSBuild.
10. **Drop EF Core from the demo repo.** Back `TransactionLookup` with an in-memory list. The bug is the same, but the repo loads cleanly in Roslyn and the test needs no database.
11. **Blazor Server needs the agent run outside the page component.** Run it in a singleton service, and have the human-in-the-loop step wait on a `TaskCompletionSource`. Otherwise the run is lost when the SignalR connection drops. Use one `IHumanChannel` interface with a CLI version and a Web version.
12. **Add `EmberOps.Redaction.Tests`.** The redaction rules (Luhn check, JWTs, connection strings) are the security claim in the demo, and they're cheap to test.
13. **Add a record/replay model client now.** The "cache one run for replay" risk mitigation becomes a decorator around the model client (`IChatClient` since Nov 26). You get free re-runs while tuning prompts and a fallback for the live demo.
18. **Index schema differs from the guide's Step 3 (Nov 26).**
    * FTS tokenizer is `unicode61 tokenchars '_'`. With the guide's `'_.'`, `log.LogWarning` and a sentence-final `done.` become single tokens, so searches for `LogWarning` or `done` miss them.
    * `code_fts` has one row per **method** only. A type's short name field outranked its own methods under bm25. Each method's `name` column carries its declaring type instead.
    * `calls` and `implements` only hold targets defined in the repo (no `LogInformation`, no `IComparable` on every enum). `implements` has a primary key.
    * There's a `meta` table (`repo_path`, `solution`, `mode`, `indexed_at`), and indexes on `symbols(name)`, `calls(callee)` and `literals(symbol_id)`.
    * Every run drops and recreates the schema (full re-index, item 14), child tables first: the SQLite bundle enforces foreign keys.
19. **Give MSBuildWorkspace a deadline.** It hung once on Nov 26 right after a `dotnet build`. Semantic loading now times out after 2 minutes and falls back to syntax-only, so `index` can't hang a demo.

### Scope cuts

14. **Skip incremental re-indexing.** `PaymentsDemo` is tiny, so a full re-index takes seconds. Build the change detector only if time is left.
15. **Make EVTX optional.** Use XML/CSV export only, and only if time allows. The demo doesn't need it.
16. **Aspire isn't in the guide.** Either leave the app host running only `EmberOps.Web`, or drop it.

## Schedule

Target: working end-to-end by Nov 30. Submit by Dec 2, 6:00 PM ET.

| Day | Build | Done when |
| --- | ----- | --------- |
| **Nov 25** | Central package versions (`Directory.Packages.props`) and packages; Core records; `IModelClient`, `EmberClient` and the replay client; API test; `samples/PaymentsDemo` with the bug and a failing `Refund_*` test | A live tool call works; the demo test is red |
| **Nov 26** (light) | Indexing: MSBuildWorkspace with the syntax-only fallback, SQLite schema, FTS5 with PascalCase splitting, config flattening, `emberops index` | `index` prints file, symbol and edge counts |
| **Nov 27** | Logs: JSON, text and stack-trace parsers; ID extraction, templates, timelines, scoring, mapping to code; demo log generator (5k lines of noise plus the 4 key events) | `get_timeline` prints the correlation table from the guide |
| **Nov 28** | Redaction and `OutboundGate` (auto/review/offline modes, audit log); `CaseFile`, `PromptBuilder`, tool registry, loop, cost meter, `--dry-run`; agent tests with the fake model client | Dry-run shows the payloads and token counts; loop tests pass |
| **Nov 29** | Execution (allow-list, timeout, output saved as evidence); human-in-the-loop in the CLI with Spectre prompts; report schema, citation check, Markdown render | **Full CLI run on PaymentsDemo with the live model** |
| **Nov 30** | Blazor UI: upload, chat panel, approve/deny, report view | **Checkpoint:** both front ends work end-to-end. If the UI isn't working, demo from the CLI |
| **Dec 1** | Prompt tuning on replayed runs, HTML report, audit log and spend view, README | The patch turns the test green |
| **Dec 2** | Buffer, demo video, submit by 6:00 PM ET | Submitted |

## If behind schedule

Cut in this order: EVTX → Git commit history → HTML report → Web UI.

Keep the CLI, redaction and the red-to-green test no matter what, because those three carry the demo.
