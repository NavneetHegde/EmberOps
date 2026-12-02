# EmberOps – Daily Tasks

One file per build day, following [EmberOps – Build Plan](../EmberOps%20–%20Build%20Plan.md). Each day adds one layer of the system, and every layer uses the ones before it.

| Day | Date | File | You build | You learn | Status |
| --- | ---- | ---- | --------- | --------- | ------ |
| 1 | Nov 25 | [day-01-foundations.md](day-01-foundations.md) | Packages, domain records, model client, demo repo | Central package management, records, OpenAI-compatible tool calling | ◐ Tasks 2–4, 6, 7 done; still open: first commit, live `ping` re-run |
| 2 | Nov 26 | [day-02-indexing.md](day-02-indexing.md) | Roslyn indexer, SQLite store, code search | Roslyn syntax vs semantic model, FTS5 and bm25 | ◐ Tasks 1–7 and Done when complete; still open: commit, understanding questions, journal |
| 3 | Nov 27 | [day-03-logs.md](day-03-logs.md) | Log parsers, timelines, mapping logs to code | Parsing strategy, templating, dependency inversion | ◐ Tasks 1–7 and Done when complete; still open: commit, understanding questions, journal |
| 4 | Nov 28 | [day-04-redaction-and-agent-loop.md](day-04-redaction-and-agent-loop.md) | Redaction, outbound gate, agent loop, dry-run | Agent loops, context budgets, prompt caching, test fakes | ◐ Tasks 1–9 and Done when complete; still open: live run, understanding questions, design note, journal |
| 5 | Nov 29 | [day-05-execution-hitl-reports.md](day-05-execution-hitl-reports.md) | Command runner, human-in-the-loop, reports | Process control, pausing an async loop, structured output | ◐ Tasks 1–4 done, live run recorded (`day5`); still open: a run that asks questions and proposes `dotnet test`, root cause naming `TransactionLookup.FindAsync`, run notes, journal |
| 6 | Nov 30 | [day-06-web-ui.md](day-06-web-ui.md) | Blazor Server UI | Blazor circuits, long-running work outside components | ◐ Tasks 1–4 done; still open: browser end-to-end (Task 5), checkpoint decision, understanding questions, journal |
| 7 | Dec 1 | [day-07-polish.md](day-07-polish.md) | Prompt tuning, HTML report, README | Evaluating an agent, presenting evidence | ☐ |
| 8 | Dec 2 | [day-08-ship.md](day-08-ship.md) | Demo video, submission | Rehearsing and cutting scope | ☐ |
| 9 | Dec 1 (with Day 7) | [day-09-repo-indexes.md](day-09-repo-indexes.md) | One index per repo, freshness, index/reindex from the Web UI | Keyed storage, staleness checks, atomic replace, process isolation | ◐ Built and tested; still open: SBOMViewer end-to-end, stale check in the browser, GIF, understanding questions |

## How to use a task file

1. **Read "Why this day matters" first.** It explains where the day's work fits in the system.
2. **Work through the tasks in order.** Tick each `[ ]` box as you finish it. The hints give the API names and shapes, not finished code. Write it yourself; that's where the learning happens.
3. **Check "Done when" before stopping.** If a check fails, the next day will be harder.
4. **Answer the "Check your understanding" questions** in your own words. You'll be asked the same kind of question by judges.
5. **Write the day's journal notes** at the bottom of the file: what surprised you, what you'd change, what you skipped.

## Rules for the whole build

* Commit at the end of every task, not just every day. Small commits make it easy to see how the solution grew.
* Keep `dotnet build EmberOps.slnx` green. Fix warnings when you see them.
* Never put a real secret in the repo. `MODEL_API_KEY` lives in an environment variable only.
* When you are behind, use the cut list in the build plan rather than skipping tests on the parts you keep.

## How the pieces connect

```
Ticket + logs + repo
        │
        ▼
 Indexing (Day 2) ──► index.db ◄── Logs (Day 3) map events to symbols
        │                                  │
        └──────────────► Agent tools ◄─────┘
                              │
                    Agent loop (Day 4) ──► OutboundGate ──► Muse Ember
                              │              (Redaction)
              ┌───────────────┼───────────────┐
              ▼               ▼               ▼
     Human answers     Execution (Day 5)   Reports (Day 5)
              │               │               │
              └────── CLI (Days 1–5) / Web (Day 6) ──────┘
```
