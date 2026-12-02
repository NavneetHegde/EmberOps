# EmberOps – Implementation Guide

*From Support Ticket to Root Cause — Your AI Engineering Investigation Partner*

Nov 24, 2026 · @Navneet Hegde

## Overview

EmberOps turns a support ticket, its log files and a local C# repository into a root-cause report. All indexing, parsing and search run locally at $0. Muse Ember gets only a small, redacted bundle of evidence (15–30K tokens) per reasoning step.

**Hackathon scope (v1)**

1. Upload one support ticket (text or JSON).
2. Upload several log files (app logs, exception logs, stack traces, Windows Event Log exports, request logs).
3. Select a local Git repository.
4. The agent investigates, asks follow-up questions and requests more evidence.
5. Log events are mapped to real source files and methods.
6. A root-cause report with a proposed fix and tests to add is generated.

**Design principles**

* **Local-first.** Repository, logs and index never leave the machine. Only snippets you approve are sent.
* **Deterministic work in C#, judgment in Ember.** Parsing, search, symbol lookup and test runs are tools. The model plans, correlates and explains.
* **The agent asks for evidence.** When the evidence is thin, it says what is missing and asks the developer, instead of guessing.
* **Every claim is traceable.** Each finding in the report cites a log line, a file and line range, or a developer answer.
* **No production access.** No cloud credentials, no customer systems, no live connectors.

## Architecture

Eight components sit behind one orchestrator. Seven are plain C# services that cost nothing to run. The Ember Agent is the only part that calls the network. It reaches the rest of the system only through typed tools.

[embedded content: EmberOps architecture · 8 components, 1 network boundary]

Inputs flow down into the case file. The agent works only through tools, and every model call passes the outbound gate.

| Component | Responsibility | Runs where | Key tech |
| --------- | -------------- | ---------- | -------- |
| Ticket Intake | Parse the ticket into a `TicketFacts` record (symptom, expected vs actual, repro steps, IDs) | Local | C#, regex, optional 1 Ember call |
| Evidence Manager | Store uploaded logs and developer answers, give each item a stable ID (`E-001`) | Local | SQLite, file store |
| Repository Analyzer | Index projects, files, types, methods, call edges, config keys | Local | Roslyn (`MSBuildWorkspace`), LibGit2Sharp |
| Code Search Engine | Keyword, symbol and string-literal search; return ranked snippets | Local | SQLite FTS5 |
| Log Correlation Engine | Normalize logs, build a timeline per transaction, map frames and messages to methods | Local | C# parsers |
| Ember Agent | Plan, call tools, form hypotheses, request evidence, decide when done | Muse Ember API | OpenAI .NET SDK |
| Local Execution Engine | Run approved `dotnet test` filters and allow-listed commands | Local, sandboxed | `Process`, allow-list |
| Report Generator | Render the final investigation report with citations | Local + 1 Ember call | Markdown / HTML |

**Solution layout**

```
EmberOps.sln
  src/
    EmberOps.Core/            Domain records: Ticket, EvidenceItem, Symbol, LogEvent, Hypothesis, Finding
    EmberOps.Indexing/        Roslyn indexer, Git change detector, SQLite store, FTS search
    EmberOps.Logs/            Log parsers (Serilog/NLog text, JSON, EVTX export, stack traces), timeline builder
    EmberOps.Agent/           Agent loop, tool registry, prompt builder, context budget, Ember client
    EmberOps.Execution/       Approved command runner, dotnet test wrapper, output capture
    EmberOps.Redaction/       Secret and PII scrubbers, outbound audit log
    EmberOps.Reports/         Report model + Markdown/HTML renderer
    EmberOps.Cli/             Spectre.Console CLI (fastest demo path)
    EmberOps.Web/             Blazor Server UI (upload, chat, approve, report)
  tests/
    EmberOps.Indexing.Tests/
    EmberOps.Logs.Tests/
    EmberOps.Agent.Tests/     Agent loop tests with a fake IChatClient
  samples/
    PaymentsDemo/             Seeded buggy repo + ticket + logs for the demo
```

**Recommended packages:** `Microsoft.CodeAnalysis.CSharp.Workspaces`, `Microsoft.CodeAnalysis.Workspaces.MSBuild`, `Microsoft.Build.Locator`, `Microsoft.Data.Sqlite`, `LibGit2Sharp`, `OpenAI` (official .NET SDK, pointed at Meta's endpoint), `Spectre.Console`, `Microsoft.Extensions.Hosting`. Target .NET 10 or later.

## Local indexing

The first investigation builds a full index of the repository into one SQLite file (`.emberops/index.db`). Later runs re-index only the files Git reports as changed. No embeddings or vector store are needed for v1.

**Step 1: Load the solution with Roslyn**

```csharp
MSBuildLocator.RegisterDefaults();
using var ws = MSBuildWorkspace.Create();
ws.WorkspaceFailed += (_, e) => log.Warn(e.Diagnostic.Message); // keep going on partial loads
var solution = await ws.OpenSolutionAsync(slnPath);

foreach (var project in solution.Projects)
{
    var compilation = await project.GetCompilationAsync();
    foreach (var tree in compilation!.SyntaxTrees)
    {
        var model = compilation.GetSemanticModel(tree);
        var root = await tree.GetRootAsync();
        foreach (var m in root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
        {
            var sym = model.GetDeclaredSymbol(m)!;
            var span = m.GetLocation().GetLineSpan();
            store.UpsertSymbol(new SymbolRow(
                Id: sym.GetDocumentationCommentId()!,      // stable key, e.g. M:Payments.RefundProcessor.ProcessAsync(...)
                Kind: "method",
                Name: sym.Name,
                ContainingType: sym.ContainingType.ToDisplayString(),
                File: tree.FilePath,
                StartLine: span.StartLinePosition.Line + 1,
                EndLine: span.EndLinePosition.Line + 1,
                Signature: sym.ToDisplayString()));

            // call edges
            foreach (var inv in m.DescendantNodes().OfType<InvocationExpressionSyntax>())
                if (model.GetSymbolInfo(inv).Symbol is IMethodSymbol callee)
                    store.AddCall(sym.GetDocumentationCommentId()!, callee.OriginalDefinition.GetDocumentationCommentId()!);

            // log templates and string literals inside the method
            foreach (var lit in m.DescendantNodes().OfType<LiteralExpressionSyntax>()
                         .Where(l => l.IsKind(SyntaxKind.StringLiteralExpression)))
                store.AddLiteral(sym.GetDocumentationCommentId()!, lit.Token.ValueText, lit.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
        }
    }
}
```

If MSBuild cannot load a project (missing SDK, private feeds), fall back to syntax-only parsing with `CSharpSyntaxTree.ParseText`. You lose resolved call targets but keep types, methods, line ranges and literals, which is enough for most investigations.

**Step 2: Index the extras**

* **Config:** flatten `appsettings*.json`, `*.config` and `launchSettings.json` into `key = value` rows. Redact values whose key matches `password|secret|token|key|connectionstring`.
* **Interfaces:** record `implements` edges so the agent can jump from `ITransactionLookup` to `TransactionLookup`.
* **Tests:** tag methods with `[Fact]`, `[Test]` or `[TestMethod]` and store which production types they touch.
* **Git:** for each indexed file, store last commit SHA, author date and message (LibGit2Sharp `repo.Commits.QueryBy(path)`).

**Step 3: SQLite schema**

```sql
CREATE TABLE files    (path TEXT PRIMARY KEY, project TEXT, sha TEXT, indexed_at TEXT);
CREATE TABLE symbols  (id TEXT PRIMARY KEY, kind TEXT, name TEXT, containing_type TEXT,
                       file TEXT REFERENCES files(path), start_line INT, end_line INT, signature TEXT);
CREATE TABLE calls    (caller TEXT, callee TEXT, PRIMARY KEY (caller, callee));
CREATE TABLE implements (type TEXT, interface TEXT);
CREATE TABLE literals (symbol_id TEXT, text TEXT, line INT);
CREATE TABLE config   (file TEXT, key TEXT, value TEXT, redacted INT);
CREATE TABLE commits  (sha TEXT PRIMARY KEY, author_date TEXT, message TEXT);
CREATE TABLE file_commits (path TEXT, sha TEXT);
CREATE VIRTUAL TABLE code_fts USING fts5(symbol_id UNINDEXED, name, signature, body, literals,
                                         tokenize = 'unicode61 tokenchars ''_.''');
```

Split PascalCase names into extra tokens (`TransactionLookup` → `transaction lookup`) before inserting into `code_fts`, so log wording like "transaction lookup" still finds the class.

**Step 4: Incremental re-index**

1. Store the HEAD SHA from the last index run.
2. On the next run, diff `lastSha..HEAD` plus the working tree (`repo.RetrieveStatus()`).
3. Delete rows for changed or removed files, then re-parse only those files.
4. Re-resolve call edges only for changed callers. Callers into changed files keep their edges because the doc-comment IDs are stable.

**Search API exposed to the agent**

| Tool | Returns |
| ---- | ------- |
| `search_code(query, limit)` | Ranked symbols with file, line range and a 3-line preview (FTS5 `bm25`) |
| `find_log_source(message)` | Methods whose literals match a log template (see next section) |
| `get_method(symbol_id, context_lines)` | The method body, trimmed and redacted |
| `get_callers(symbol_id)` / `get_callees(symbol_id)` | One hop of the call graph |
| `get_implementations(interface)` | Concrete types |
| `get_config(key_pattern)` | Matching config keys and redacted values |
| `recent_changes(path or symbol, days)` | Commits touching that code, with messages |

## Log ingestion and correlation

Megabytes of logs shrink to a timeline of 20–60 relevant events before Ember sees anything. Every event links to the method that most likely emitted it.

**Normalized event record**

```csharp
public sealed record LogEvent(
    string EvidenceId,        // E-003 (which uploaded file)
    int LineNo,
    DateTimeOffset? Timestamp,
    string Level,             // INFO, WARN, ERROR, Event Log level
    string? Logger,           // source / category / class name
    string Message,           // rendered message
    string? Template,         // message with values replaced by {placeholders}
    IReadOnlyDictionary<string,string> Ids,  // transactionId, transCookie, correlationId, requestId, orderId
    ExceptionInfo? Exception);

public sealed record ExceptionInfo(string Type, string Message, IReadOnlyList<StackFrame> Frames);
public sealed record StackFrame(string Method, string? File, int? Line);
```

**Parsers (pick by sniffing the first 50 lines)**

| Format | How to detect | Notes |
| ------ | ------------- | ----- |
| JSON lines (Serilog compact, structured) | Line starts with `{` | Read `@t`, `@mt` (template), `@l`, `@x`, properties |
| Text logs (Serilog, NLog, log4net) | Leading timestamp regex | Configurable layout regexes in `emberops.json` |
| .NET stack traces | `   at Namespace.Type.Method(` | Join continuation lines; parse `in File.cs:line N` |
| Windows Event Logs | `.evtx` or exported `.xml`/`.csv` | Use `System.Diagnostics.Eventing.Reader` on Windows; accept XML/CSV exports elsewhere |
| Request / transaction logs | CSV/TSV header row | Map columns to `Ids` |

**Correlation pipeline**

1. **Extract IDs.** Run named regexes over every message (`transCookie=(\S+)`, GUIDs, `TXN-\d+`). Seed from IDs found in the ticket.
2. **Templatize.** Replace numbers, GUIDs, amounts and quoted strings with placeholders. This turns `Refund 8812 skipped` into `Refund {n} skipped`.
3. **Group into timelines.** One timeline per transaction or correlation ID, sorted by timestamp. Keep events within ±2 s of the ticket's IDs when no shared ID exists.
4. **Score relevance.** Score = ID match with ticket (+5), ERROR/WARN (+3), exception (+3), template rare in the file (+2), keyword from ticket (+1). Keep the top N per timeline.
5. **Map to code.**
    * Stack frames: match `Namespace.Type.Method` to `symbols.containing_type + name`. Use the line number to pick the right overload.
    * Messages: search `literals` for the template's fixed parts (`"Refund"`, `"skipped"`). Interpolated strings and message templates (`"Refund {RefundId} skipped"`) both work because the literal text survives.
    * Logger name: Serilog `SourceContext` or the NLog logger usually equals the class name.
6. **Emit a correlation table.** This is what the agent receives, not the raw log.

```
T1 transCookie=ab12  (E-002 app.log)
10:32:14.101 INFO  Refund request initiated            -> RefundProcessor.ProcessAsync   (src/Payments/RefundProcessor.cs:41)
10:32:15.020 INFO  Connector lookup returned SALE 7781  -> TransactionLookup.FindAsync    (src/Payments/TransactionLookup.cs:88)
10:32:15.022 WARN  Refund operation skipped            -> RefundProcessor.ProcessAsync   (src/Payments/RefundProcessor.cs:63)
10:32:15.030 INFO  Transaction marked completed        -> RefundProcessor.CompleteAsync  (src/Payments/RefundProcessor.cs:97)
```

Expose this as two agent tools: `get_timeline(id)` and `search_logs(query, level, limit)`. The agent can also ask for the raw lines around an event with `get_log_context(evidence_id, line, radius)`.

## Ember agent loop

The agent is a tool-calling loop over a local **case file**. Ember picks the next tool. C# runs it and writes the result into the case file. The loop pauses whenever Ember asks the developer for evidence or for approval to run a command.

**Connecting to Muse Ember**

Meta's Model API is [OpenAI-compatible](https://ai.developer.meta.com/docs/features/chat-completion) at `https://api.meta.ai/v1`, so the official `OpenAI` .NET package works unchanged. EmberOps reaches it through `IChatClient` from `Microsoft.Extensions.AI` (`Microsoft.Extensions.AI.OpenAI` adapts one to the other). The model ID is `muse-ember-1.0`. [Meta's model page](https://dev.meta.ai/docs/muse-ember) lists tool calling, structured output, a 1M-token context and a `reasoning_effort` from `minimal` to `max` (default `max`).

```csharp
IChatClient ember = new OpenAI.Chat.ChatClient(
        model: "muse-ember-1.0",
        credential: new ApiKeyCredential(Environment.GetEnvironmentVariable("MODEL_API_KEY")!),
        options: new OpenAIClientOptions { Endpoint = new Uri("https://api.meta.ai/v1") })
    .AsIChatClient();

// Decorators wrap it; the outermost sees each request first (see Day 4).
IChatClient model = new OutboundGate(new RecordingChatClient(ember, store), redactor);
```

Keep `IChatClient` as the seam: tests use a scripted fake, decorators (`DelegatingChatClient`) add recording, redaction and cost metering, and you can swap providers without touching the loop. Don't add `UseFunctionInvocation()`: the loop runs tools itself.

**Tool registry**

| Tool | Kind | Pauses loop? |
| ---- | ---- | ------------ |
| `search_code`, `get_method`, `get_callers`, `get_callees`, `get_implementations` | Read code index | No |
| `get_config`, `recent_changes` | Read config and Git | No |
| `get_timeline`, `search_logs`, `get_log_context` | Read logs | No |
| `update_hypotheses(list)` | Write to case file | No |
| `request_evidence(questions[])` | Ask the developer | **Yes**, waits for answers |
| `propose_command(command, reason)` | Run a test or diagnostic | **Yes**, waits for approval |
| `finish_investigation(report)` | End the loop with a structured report | Ends |

Define each tool as a C# method plus a JSON schema, registered once:

```csharp
registry.Add("request_evidence",
    "Ask the developer or Tech Support for information you cannot get from the code or logs. Ask at most 3 specific questions.",
    schema: """
    { "type":"object", "properties": {
        "questions": { "type":"array", "maxItems":3, "items": { "type":"object", "properties": {
            "question": {"type":"string"},
            "why": {"type":"string", "description":"Which hypothesis this confirms or rules out"},
            "kind": {"type":"string", "enum":["fact","log","config","command_output","repro"]} },
          "required":["question","why","kind"] } } },
      "required":["questions"] }
    """,
    handler: async (args, ctx) => await ctx.Human.AskAsync(args));   // pauses until answered
```

**The loop**

```csharp
public async Task<InvestigationReport> RunAsync(CaseFile cf, CancellationToken ct)
{
    for (int step = 0; step < cf.Limits.MaxSteps; step++)          // e.g. 25
    {
        var messages = PromptBuilder.Build(cf);                     // rebuilt every step, see cost section
        var opts = new ChatOptions
        {
            Reasoning = new ReasoningOptions
            {
                Effort = cf.Phase == Phase.Concluding ? ReasoningEffort.High : ReasoningEffort.Low,
            },
            MaxOutputTokens = 2_000,
            ToolMode = ChatToolMode.Auto,                           // Meta only accepts auto; see build plan item 17
            Tools = [.. registry.Declarations],
        };

        var turn = ModelTurn.FromResponse(await model.GetResponseAsync(messages, opts, ct));
        foreach (var call in turn.ToolCalls)
        {
            var result = await registry.InvokeAsync(call, cf, ct);   // redacted + truncated
            cf.AppendStep(call, result);                            // the case file is the memory
            if (result.IsFinal) return result.Report!;
        }
        if (CostMeter.Spent >= cf.Limits.BudgetUsd) return await ForceConcludeAsync(cf, ct);
    }
    return await ForceConcludeAsync(cf, ct);                        // write what is known + what is missing
}
```

**Case file (local state, the agent's memory)**

* `TicketFacts`: symptom, expected vs actual, IDs, repro steps.
* `Evidence[]`: every uploaded file and developer answer, each with an ID (`E-007`).
* `Hypotheses[]`: statement, confidence (0–1), supporting evidence IDs, contradicting evidence IDs, status (`open`, `confirmed`, `rejected`).
* `Steps[]`: tool call, short result summary, full result stored on disk.
* `OpenQuestions[]`: what was asked and whether it was answered.

**System prompt (stable, so it caches)**

```
You are EmberOps, a senior .NET engineer investigating a support ticket.
You work only from the case file and tools. You have no production access.

Rules:
1. Every claim cites evidence: a log event (E-002:L118), a code location (RefundProcessor.cs:63), or a developer answer (E-009).
2. Keep 1-4 hypotheses. After each new piece of evidence, call update_hypotheses with new confidences.
3. Prefer cheap tools first: get_timeline, search_code, get_method. Read at most 3 methods per step.
4. If a question can only be answered by a person, call request_evidence. Ask at most 3 specific questions, and say which hypothesis each one tests.
5. Only propose a command when its output would change your confidence. Explain why.
6. Call finish_investigation when one hypothesis is >= 0.8 confidence with code and log support,
   or when you are blocked. Always list what is still unknown.
```

**Human-in-the-loop flow**

1. Ember calls `request_evidence` with up to 3 questions.
2. The CLI or UI shows the questions with their "why" and three ways to answer: type text, attach a file, or paste command output.
3. The answer becomes a new evidence item (`E-009`) and is parsed by the same log or config pipeline if it is a file.
4. The loop resumes with the updated case file. Ember re-scores hypotheses.

For the refund demo, this is exactly the exchange in the brief: Ember asks whether the transCookie differs, for the lookup implementation, and whether Duplicate Payment Check is on. The answers drive it to `TransactionLookup.FindAsync`.

## Context budget and cost guardrails

A typical investigation should cost about $0.07, so the $10 credit covers well over 100 full runs. The real risks are resending a growing chat history every step, crossing the 200K-token price tier, and leaving reasoning effort at its `max` default.

**Estimate per investigation** (using the rates confirmed in your Meta Model API console: $0.10 per 1M input, $0.50 per 1M output, up to 200K context)

| Item | Assumption | Tokens | Cost |
| ---- | ---------- | ------ | ---- |
| Agent steps | 20 steps × 25K input | 500K in | $0.050 |
| Step output incl. reasoning | 20 steps × 1.5K | 30K out | $0.015 |
| Final report | 1 call, 30K in, 4K out | 34K | $0.005 |
| **Total** |  |  | **≈ $0.07** |

**Rules the code enforces**

1. **Rebuild the prompt each step; don't append forever.** `PromptBuilder` sends: system prompt + tool schemas (stable prefix) → ticket facts → current hypotheses → the evidence ledger as one-line summaries → full results of only the last 3 steps. Older results stay on disk and can be re-fetched by ID.
2. **Hard input cap of 180K tokens.** Above 200K the higher rate applies to the whole request, not just the excess. Count with a tokenizer estimate (chars / 3.5 for code is a safe first pass) and trim the oldest step results first.
3. **Per-tool output caps.** `get_method` ≤ 150 lines, `get_timeline` ≤ 60 events, `search_code` ≤ 10 hits with 3-line previews, `search_logs` ≤ 40 lines. Truncate with a marker telling the model how to get more.
4. **Reasoning effort by phase.** Tool picking and routine steps run at `low`. Hypothesis evaluation and the final report run at `high`. Never rely on the `max` default.
5. **Stable prefix for caching.** Keep the system prompt and tool list byte-identical across steps and put changing content last. Meta's Muse Ember page does not document caching rules, so treat cache discounts as a bonus and verify them in the `usage` fields.
6. **Budgets.** Per-investigation cap (default $0.50) and a global cap stored in `.emberops/spend.json` (default $9.00, leaving a $1 buffer). On hitting a cap, `ForceConcludeAsync` writes the best report so far.
7. **Dry-run mode.** `emberops investigate --dry-run` prints the exact payload and token estimate for each step without calling the API. Use this to tune prompts for free.

**Cost meter**

```csharp
public static class CostMeter
{
    const decimal In = 0.10m / 1_000_000, Out = 0.50m / 1_000_000;
    const decimal InLong = 0.30m / 1_000_000, OutLong = 1.50m / 1_000_000;
    public static decimal Spent { get; private set; }

    public static void Record(int input, int output)
    {
        bool longCtx = input > 200_000;
        Spent += input * (longCtx ? InLong : In) + output * (longCtx ? OutLong : Out);
        SpendLedger.Append(DateTimeOffset.UtcNow, input, output, Spent);   // persisted across runs
    }
}
```

These rates match the Meta Model API console as of Nov 24, 2026. Read them from config rather than constants, so a price change needs no rebuild.

## Security: redaction, outbound control, execution approval

Nothing leaves the machine except through one `OutboundGate`, which redacts, records and (optionally) asks before sending. Indexing locally doesn't keep code private once snippets go to the API, so the gate is the only place that decision is made.

**Redaction pipeline (runs on every tool result before it enters a prompt)**

| Rule | Example match | Replacement |
| ---- | ------------- | ----------- |
| Connection strings | `Server=...;Password=...` | `[REDACTED:connstr]` |
| Keys and tokens | `sk-...`, `AKIA...`, JWTs (`eyJ...`), `Bearer ...` | `[REDACTED:token]` |
| Config secrets | value of keys matching `password|secret|apikey|token` | `[REDACTED:config]` |
| Card numbers | 13–19 digits passing Luhn | `[PAN:****1234]` |
| Emails, phone numbers | `jane@contoso.com` | `[EMAIL:1]` (stable per run) |
| Customer-specific IDs | patterns in `emberops.json` | consistent pseudonyms (`[CUST:3]`) |

Use consistent pseudonyms, not blanks, so the model can still see that two log lines refer to the same transaction. Keep the pseudonym map local so the report can be de-pseudonymized for the developer.

**Outbound gate**

* **Modes:** `auto` (redact and send), `review` (show each payload and wait for Enter), `offline` (dry-run only).
* **Allow/deny lists:** glob patterns for paths that may never be sent (`**/Secrets/**`, `*.pfx`, `appsettings.Production.json`).
* **Audit log:** every request is written to `.emberops/outbound/<timestamp>.json` with token count and cost. This is also a strong demo point.

**Local execution approval**

* Ember can only *propose* commands. The developer approves each one (`y / n / edit`).
* Allow-list by default: `dotnet build`, `dotnet test --filter ...`, `git log`, `git diff`, `git blame`. Anything else needs explicit approval with a warning.
* Run in the repo directory with a timeout (default 120 s), no network flag where possible, and capture stdout/stderr into a new evidence item.
* Never run commands found inside logs, tickets or repository files without the developer seeing them first: those are untrusted text.

## Report generation

The report is a JSON object produced by `finish_investigation` under a strict schema, then rendered locally to Markdown and HTML. C# checks every citation before rendering, so the report cannot point at a file, line or log event that doesn't exist.

**Report schema (structured output)**

```json
{
  "ticket_id": "12345",
  "summary": "Refund incorrectly reported as completed.",
  "status": "likely_cause | confirmed_cause | blocked",
  "root_cause": {
    "statement": "TransactionLookup.FindAsync matches on order ID only, so it returns the earlier approved SALE instead of the REFUND with the new transCookie.",
    "confidence": 0.85
  },
  "evidence": [
    { "ref": "E-002:L118", "kind": "log",  "finding": "Refund initiated, transCookie=ab12" },
    { "ref": "E-002:L121", "kind": "log",  "finding": "Lookup returned SALE 7781" },
    { "ref": "src/Payments/TransactionLookup.cs:88-104", "kind": "code", "finding": "Query filters on OrderId and Status=Approved, ignores TransCookie" },
    { "ref": "E-009", "kind": "developer", "finding": "transCookie differs; Duplicate Payment Check disabled" }
  ],
  "files_to_change": [
    { "path": "src/Payments/TransactionLookup.cs", "symbol": "FindAsync", "change": "Filter by TransCookie and TransactionType" },
    { "path": "src/Payments/RefundProcessor.cs", "symbol": "ProcessAsync", "change": "Fail instead of skipping when lookup type != Refund" }
  ],
  "proposed_patch": "unified diff, optional",
  "tests_to_add": [ "Refund_WhenLookupReturnsPriorSale_DoesNotMarkCompleted" ],
  "still_unknown": [ "Whether other connectors share this lookup path" ],
  "rejected_hypotheses": [ { "statement": "Duplicate Payment Check suppressed the refund", "why": "Disabled per E-009" } ]
}
```

**Rendered sections:** summary and status; likely root cause with confidence; evidence table (each row links to the log line or file); files and methods to change; proposed patch; tests to add; still unknown; rejected hypotheses; and an appendix with steps taken, tokens used and cost.

Always print the footer: "Findings must be verified against the actual source code and logs."

## Demo scenario: the refund bug

Build a small seeded repo (`samples/PaymentsDemo`) where the bug is real, so the demo ends with a failing test that turns green. Judges trust a red-to-green test more than a confident paragraph.

**Seeded bug**

```csharp
// TransactionLookup.cs  (buggy)
public Task<Transaction?> FindAsync(string orderId, string transCookie) =>
    _db.Transactions
       .Where(t => t.OrderId == orderId && t.Status == Status.Approved)   // transCookie ignored
       .OrderByDescending(t => t.CreatedAt)
       .FirstOrDefaultAsync();

// RefundProcessor.cs
var txn = await _lookup.FindAsync(req.OrderId, req.TransCookie);
if (txn is { Status: Status.Approved })
{
    _log.LogWarning("Refund operation skipped for {OrderId}", req.OrderId);   // treats the prior sale as "already done"
}
else
{
    await _connector.RefundAsync(req);
}
await CompleteAsync(req);                                                      // always marks completed
```

**Demo assets**

* `ticket-12345.md`: "Refund transaction is marked successful, but the customer says the refund was never processed."
* `app.log` (\~5,000 lines of noise + the 4 key events), `errors.log`, `requests.csv`.
* `appsettings.json` with `DuplicatePaymentCheck: false` and a fake connection string (to show redaction).
* 2–3 decoy classes (`DuplicatePaymentGuard`, `RetryPolicy`) so the agent has to rule things out.

**Demo script (3 minutes)**

1. `emberops index samples/PaymentsDemo`: shows files, symbols and edges indexed in seconds, $0.
2. `emberops investigate --ticket ticket-12345.md --logs ./logs`: timeline appears, then a first hypothesis.
3. Agent pauses and asks the three questions. Presenter answers: "transCookie differs, Duplicate Payment Check is disabled."
4. Agent reads `TransactionLookup.FindAsync`, rejects the duplicate-check hypothesis, and proposes `dotnet test --filter Refund`.
5. Approve, then show the report: evidence table, files to change, proposed patch.
6. Apply the patch and rerun the test: red to green.
7. Close on the outbound audit log and the spend line ("this investigation cost $0.06").

Present steps 2–7 in the Blazor UI: ticket and log upload, the agent's questions as a chat panel, approve/deny buttons for commands, and the rendered report. Keep step 1 and the CLI commands as the fallback if the UI fails on stage. Both front ends call the same `EmberOps.Agent` services, so the UI is a thin layer, not a second implementation.

## Hackathon build plan

You have eight build days, and submissions are due Dec 2 at 9:00 PM ET. The plan gets a working end-to-end demo by Nov 30 and leaves two days for polish and buffer. The [event page](https://cerebralvalley.ai/e/muse-ember-hackathon) says projects are solo only, must run on Muse Ember through the Meta Model API, and must stay within the $10 credit. Applications close Nov 25 at 12:00 PM ET (or earlier if the 1,000-person cap fills).

[embedded content: Build plan · Nov 25 to Dec 2, 2026]

Nov 26 is Thanksgiving, so the indexing day is kept small. If the gate slips past Nov 30, cut the Web UI and demo from the CLI.

**Risks**

| Risk | Mitigation |
| ---- | ---------- |
| MSBuildWorkspace fails to load the solution | Syntax-only fallback; keep the demo repo SDK-style and simple |
| Agent loops without converging | Step cap 25, require `update_hypotheses` every 3 steps, force conclude |
| Output tokens balloon from `max` reasoning | Set effort per phase; cap `MaxOutputTokenCount` |
| Model cites code that doesn't exist | Validate every `ref` against the index before rendering |
| Credits run out during testing | Dry-run mode, a fake `IChatClient` for unit tests, global $9 cap |
| Live demo flakes | Record a backup video; cache one full run's responses for replay |

**Submission checklist**

* [x] Application submitted and accepted (by Nov 25, 12:00 PM ET)
* [ ] `MODEL_API_KEY` works against `muse-ember-1.0`
* [ ] Index, investigate, ask, approve, report work end-to-end in both the CLI and the Blazor UI on `PaymentsDemo`
* [ ] Failing regression test turns green after the proposed patch
* [ ] Redaction shown on the fake connection string
* [ ] Outbound audit log and total spend shown
* [ ] README with setup, architecture diagram and a sample report
* [ ] 2–3 minute demo video recorded
* [ ] Submitted by Dec 2, 6:00 PM ET (3-hour buffer before the deadline)