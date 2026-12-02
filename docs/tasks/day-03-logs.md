# Day 3 – Log ingestion and correlation (Nov 27)

## Goal

`emberops timeline --ticket ticket-12345.md --logs ./logs --repo samples/PaymentsDemo` prints the correlation table from the guide: 4 key events picked out of ~5,000 lines, each mapped to a source file and line.

## Why this day matters

This is where "megabytes of logs" become "20–60 events" the model can afford to read. It's also the most deterministic part of the system: parsing, grouping and scoring are plain C#. The better this works, the less the model has to guess, and the cheaper each step is.

## Concepts to learn today

* **Format sniffing.** Look at the first ~50 lines and pick a parser, instead of asking the user what format a file is.
* **Message templates.** `Refund 8812 skipped` and `Refund 9931 skipped` are the same event. Replacing values with placeholders (`Refund {n} skipped`) lets you count how rare a message is and match it to code.
* **Correlation IDs.** One request leaves lines in several files. A shared ID (`transCookie`, `correlationId`) joins them into one timeline.
* **Dependency inversion.** `EmberOps.Logs` needs to look up symbols, but it doesn't reference `EmberOps.Indexing`. Define an interface in `Core`, implement it in `Indexing`, and connect them in the CLI. Both projects stay independent and testable.

## Tasks

### 1. Demo logs: `samples/PaymentsDemo/logs`

Generate them first; you'll test every parser against them.

- [x] Write a .NET 10 file-based app at `samples/PaymentsDemo/tools/loggen.cs` (run with `dotnet run loggen.cs`). Use a **fixed random seed** so the output is the same every run.
- [x] `app.log`: ~5,000 lines in Serilog text format (`2026-11-20 10:32:14.101 +00:00 [INF] Message {Props}`) of realistic noise (health checks, other orders, other refunds that work), plus the 4 key events from the guide with `transCookie=ab12`.
- [x] `errors.log`: a few unrelated exceptions with full .NET stack traces (`   at Payments.RetryPolicy.ExecuteAsync(...) in C:\...\RetryPolicy.cs:line 42`), so the agent has decoys to rule out.
- [x] `requests.csv`: header row, then `timestamp,requestId,orderId,transCookie,endpoint,status,durationMs`.
- [x] `ticket-12345.md`: the ticket text from the guide, with the order ID and `transCookie=ab12` mentioned.

> **Hint:** Make sure the key log messages are exactly the templates in `RefundProcessor` and `TransactionLookup`. Mapping on task 6 depends on it.

### 2. Ticket intake: `EmberOps.Logs/Tickets`

- [x] `TicketParser.Parse(text)` → `TicketFacts`. Pull the ticket ID, `Expected`/`Actual` if labelled, and IDs using the extractor from task 4.
- [x] Accept plain text, Markdown and JSON (read fields if it parses as an object).

### 3. Parsers: `EmberOps.Logs/Parsing`

- [x] `ILogParser` with `bool CanParse(IReadOnlyList<string> firstLines)` and `IEnumerable<LogEvent> Parse(EvidenceId id, TextReader reader)`. Stream; don't load whole files.
- [x] `JsonLinesParser` – Serilog compact (CLEF): `@t`, `@mt`, `@m`, `@l` (missing means Information), `@x`; all other properties go into `Ids` if they look like IDs.
- [x] `TextLogParser` – a leading-timestamp regex. Lines without a timestamp are **continuations** of the previous event (this is how stack traces attach to errors).
- [x] `StackTraceParser` – parse `at Namespace.Type.Method(args) in File.cs:line N` into frames. Used by the other parsers when an event has continuation lines.
- [x] `CsvRequestParser` – header row; map columns whose names look like IDs into `Ids`.
- [x] `ParserSelector` tries parsers in order: JSON, CSV, text.

> **Pitfall:** Async state machines produce frames like `Payments.RefundProcessor.<ProcessAsync>d__4.MoveNext()`. Normalize them to `Payments.RefundProcessor.ProcessAsync`, or the mapping won't find them.

### 4. ID extraction and templating: `EmberOps.Logs/Correlation`

- [x] `IdExtractor` with named regexes: `transCookie=(\S+)`, `correlationId`, `requestId`, GUIDs, `TXN-\d+`, order IDs. Load extra patterns from `emberops.json` later; hard-code for now.
- [x] `Templatizer.Templatize(message)` → replace GUIDs, numbers, amounts, quoted strings and known IDs with `{guid}`, `{n}`, `{amount}`, `{str}`, `{id}`. If the event already has a template (Serilog JSON `@mt`), keep that one.
- [x] Unit tests for both, using lines copied from your generated logs.

### 5. Timelines and scoring

- [x] `TimelineBuilder` groups events by shared ID into timelines sorted by timestamp. Seed with the ticket's IDs. For events with no shared ID, include those within ±2 s of a seeded event.
- [x] `RelevanceScorer` applies the guide's scores: ticket ID match +5, ERROR/WARN +3, exception +3, rare template +2, ticket keyword +1.
- [x] Keep the top 60 events per timeline (the `get_timeline` cap from the guide).

### 6. Mapping events to code

- [x] In `EmberOps.Core`, add `ISymbolLookup` with `FindByTypeAndMethod(type, method)` and `FindByLiterals(IReadOnlyList<string> fixedParts)`.
- [x] Implement it in `EmberOps.Indexing` as `SqliteSymbolLookup`, using the `symbols` and `literals` tables.
- [x] `CodeMapper` in `EmberOps.Logs`, in this order:
  1. Stack frames → type + method (use the line number to pick an overload).
  2. Template's fixed parts (`"Refund operation skipped for"`) → literals.
  3. Logger name (Serilog `SourceContext`, NLog logger) → type name.
- [x] Store the match and **how** it was found (`frame`, `literal`, `logger`). The agent should know how much to trust each mapping.

### 7. CLI and tests

- [x] `emberops timeline` prints the correlation table in the guide's format, one Spectre panel per timeline.
- [x] Create `tests/EmberOps.Logs.Tests`: one test per parser, the async frame normalizer, and an end-to-end test on a small slice of the generated logs.

## Done when

- [x] The timeline for `transCookie=ab12` shows the 4 key events, in order, each mapped to the right file and line.
- [x] The decoy exceptions in `errors.log` appear in search but don't outrank the key events.
- [x] All Logs tests pass.

## Check your understanding

1. Why is a line without a timestamp treated as part of the previous event?
2. What breaks if you templatize *before* extracting IDs?
3. Why does `ISymbolLookup` live in `Core` and not in `Indexing`?
4. A Serilog JSON event has both `@mt` and `@m`. Which do you match against code literals, and why?
5. Which of the three mapping strategies is most reliable? Which is the weakest?

## Journal

*What surprised you? What would you change? What did you skip?*
