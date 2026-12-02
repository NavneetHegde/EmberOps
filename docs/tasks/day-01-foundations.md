# Day 1 – Foundations (Nov 25)

## Goal

By tonight: packages are managed from one file, the domain records exist, one live tool call to Muse Ember works, and the demo repo has a failing test.

## Status (Nov 26, reviewed before Day 2)

| Task | Status | Notes |
| ---- | ------ | ----- |
| 1. Repository hygiene | ✅ Done | `git init` done (branch `main`), `.emberops/` ignored. First commit `d69d57b` |
| 2. Build settings and packages | ✅ Done | Verified: all 10 projects get `net10.0`, `Nullable`, `ImplicitUsings`; every package version is central |
| 3. Domain records | ✅ Done | |
| 4. Model client | ✅ Done | |
| 5. `emberops ping` | ◐ Built, live check incomplete | First live run: `tool_choice: required` rejected (HTTP 400). `ping` fixed to use `auto`. **Re-run it before Day 4** to check `reasoning_effort` and usage (doesn't block Day 2) |
| 6. Record/replay | ✅ Done | 8 tests pass |
| 7. PaymentsDemo | ✅ Done | Verified red → green → red. Committed failing in `a68b4b1` |
| Extra | ✅ Done | Aspire app host runs `web` and `cli` (Day 6 Task 4, done early) |

Build: `dotnet build EmberOps.slnx` → 0 warnings, 0 errors. Tests: 8/8 pass. PaymentsDemo: 1 fails (on purpose), 2 pass.

**Left for Day 1:** the live `ping` re-run. Everything else is committed.

## Why this day matters

Everything later depends on two things you prove today:

1. **The model API behaves the way the guide assumes.** If `tool_choice: required` or `reasoning_effort` doesn't work on `api.meta.ai`, the agent loop design changes. Finding that out on Day 4 would cost you a day. *(It happened: on Nov 26 `ping` showed that Meta only accepts `tool_choice: auto`. See build plan item 17.)*
2. **There is a real bug to find.** The demo repo is the test case for every later day. The indexer indexes it, the logs describe it, and the agent investigates it.

The domain records are the vocabulary the other eight projects use to talk to each other. Getting them roughly right now saves renames later, but they will change. That's normal.

## Concepts to learn today

* **Central Package Management (CPM).** `Directory.Packages.props` at the repo root holds every package version. Each `.csproj` lists `<PackageReference Include="X" />` with no version. One place to upgrade, no version drift between projects.
* **`Directory.Build.props`.** MSBuild imports it into every project below it. Use it for settings all projects share (`Nullable`, `ImplicitUsings`, `TargetFramework`).
* **C# records.** `sealed record` gives value equality, `with` copies and a readable `ToString()`. Good for data that moves between layers.
* **OpenAI-compatible APIs.** Meta exposes the same HTTP shape as OpenAI, so the official `OpenAI` .NET package works with a different `Endpoint`. Learn the message types: `SystemChatMessage`, `UserChatMessage`, `AssistantChatMessage`, `ToolChatMessage`.
* **Tool calling.** You send a JSON schema per tool. The model replies with `ToolCalls` (name + JSON arguments + call ID) instead of text. You run the tool and send back a `ToolChatMessage` with the same call ID.

## Tasks

### 1. Repository hygiene

- [x] Run `git init` at `C:\code\EmberOps`.
- [x] Make a first commit of what exists.
- [x] Add `.emberops/` to `.gitignore`. This is where index, audit logs and spend will live; it must never be committed.

### 2. Shared build settings and central package versions

- [x] Create `Directory.Build.props` at the repo root with `TargetFramework` `net10.0`, `Nullable` `enable`, `ImplicitUsings` `enable`.
- [x] Remove those three properties from each `src/*/*.csproj` (they now come from the props file). Build to confirm nothing broke.
- [x] Create `Directory.Packages.props` with `<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>` and an empty `<ItemGroup>`.
- [x] Add packages with `dotnet add <project> package <name>`. With CPM on, the SDK writes the version into `Directory.Packages.props` for you. Look at the file after each one.

| Project | Packages |
| ------- | -------- |
| Agent | `OpenAI`, `Microsoft.Extensions.Options`, `Microsoft.Extensions.Logging.Abstractions` |
| Indexing | `Microsoft.CodeAnalysis.CSharp.Workspaces`, `Microsoft.CodeAnalysis.Workspaces.MSBuild`, `Microsoft.Data.Sqlite`, `LibGit2Sharp` |
| Cli | `Spectre.Console`, `Spectre.Console.Cli`, `Microsoft.Extensions.Hosting` |

> **Not `Microsoft.Build.Locator`:** the implementation guide lists it, but with Roslyn 5.x it isn't needed and breaks the build with error `MSBL001`. See build plan item 9.

> **Hint:** Add only today's packages. Adding all of them at once hides which one caused a restore error.

### 3. Domain records in `EmberOps.Core`

Create one file per concept. Start small; add fields when a later day needs them.

- [x] `Evidence/EvidenceId.cs` – a `readonly record struct` wrapping an int, with `ToString()` returning `E-001`. Add a `Parse` method.
- [x] `Evidence/EvidenceItem.cs` – `Id`, `Kind` (enum: `Ticket`, `Log`, `DeveloperAnswer`, `CommandOutput`, `Config`), `Name`, `Path` (on disk), `AddedAt`.
- [x] `Tickets/TicketFacts.cs` – `TicketId`, `Symptom`, `Expected`, `Actual`, `ReproSteps`, `Ids` (`IReadOnlyDictionary<string,string>`).
- [x] `Code/CodeSymbol.cs` – matches the `SymbolRow` in the guide: `Id`, `Kind`, `Name`, `ContainingType`, `File`, `StartLine`, `EndLine`, `Signature`. Named `CodeSymbol`/`CodeSymbolKind` so it doesn't clash with Roslyn's `SymbolKind` in Indexing.
- [x] `Logs/LogEvent.cs`, `ExceptionInfo`, `LogStackFrame` – copy from the guide's "Normalized event record".
- [x] `Investigation/Hypothesis.cs` – `Id`, `Statement`, `Confidence` (double 0–1), `Supporting` and `Contradicting` (lists of evidence refs), `Status` (enum `Open`, `Confirmed`, `Rejected`).
- [x] `Investigation/Finding.cs` – `Ref` (string, e.g. `E-002:L118` or `src/x.cs:88-104`), `Kind`, `Text`.

> **Naming:** `StackFrame` would clash with `System.Diagnostics.StackFrame`, so it's `LogStackFrame`. `LogEvent.Ref` and `CodeSymbol.Location` give the citation strings (`E-002:L118`, `src/x.cs:88-104`) so they're formatted in one place.

### 4. Model client seam in `EmberOps.Agent`

- [x] The seam is `IChatClient` from `Microsoft.Extensions.AI` (`GetResponseAsync(messages, ChatOptions, ct)`). *(Changed Nov 26: this was a home-made `IModelClient` over OpenAI SDK types. `IChatClient` gives decorators via `DelegatingChatClient`, constructible types for fakes, and typed reasoning effort through `ChatOptions.Reasoning`.)*
- [x] `Model/ModelTurn.cs` – `ModelTurn.FromResponse(ChatResponse)` reads what the loop needs: `ToolCalls` (`FunctionCallContent`), `Text`, `FinishReason`, `Usage` (`ModelUsage`: input, output, reasoning and cached tokens). `ToAssistantMessage()` builds the next assistant `ChatMessage` from fresh content objects, so a live and a replayed turn produce the same next request.
- [x] `Model/EmberOptions.cs` – `Endpoint` (default `https://api.meta.ai/v1`), `Model` (default `muse-ember-1.0`), `ApiKeyEnvVar` (default `MODEL_API_KEY`).
- [x] `Model/EmberClient.cs` – an `IChatClient` that builds `new ChatClient(model, new ApiKeyCredential(key), new OpenAIClientOptions { Endpoint = ... }).AsIChatClient()` **lazily, on the first call**, so dry-run and replay work without a key. Throws a clear error if the env var is missing.

> **Hint:** Don't add the cost meter yet; that's Day 4. Just return the token counts in `ModelTurn`.

> **Don't** set request fields through `ChatOptions.RawRepresentationFactory`: it's a delegate, so the replay hash can't see it (the hash refuses it). And don't add `UseFunctionInvocation()`: it would run tools behind the loop's back, skipping approval and the outbound gate.

### 5. API test: `emberops ping`

Make the CLI's first command a check of the four API behaviours the design depends on.

- [x] In `EmberOps.Cli`, set up `Spectre.Console.Cli` with a `CommandApp` and a `PingCommand`.
- [x] `ping` sends one request with:
  - a system message ("You are a test.") and a user message ("Call the echo tool with the word hello."),
  - one tool `echo` with schema `{ "type":"object", "properties": { "word": {"type":"string"} }, "required":["word"] }` (use `AIFunctionFactory.CreateDeclaration`),
  - `ToolMode = ChatToolMode.Auto` (Meta rejects `required`; `ping` probes it separately as an info row),
  - `Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low }`,
  - `MaxOutputTokens = 200`.
- [x] Print a Spectre table with one row per check, each ✅ or ❌: reasoning effort accepted, tool call returned, arguments parse as JSON, usage tokens present, round trip. Plus an ℹ️ row probing `tool_choice: required`.
- [x] Then send the tool result back (`turn.ToAssistantMessage()` + a `ChatRole.Tool` message holding `FunctionResultContent(callId, "hello")`) and print the model's reply. This proves a full round trip.
- [x] Set your key in the shell: `export MODEL_API_KEY=...` (Git Bash) or `setx MODEL_API_KEY ...` (Windows, then reopen the terminal).

> **Built:** `Commands/PingCommand.cs`, `Infrastructure/TypeRegistrar.cs` (Spectre ↔ Microsoft DI) and `Program.cs` (config from `emberops.json` and `EMBEROPS_` env vars). Tested against a local mock server; the live run is yours. Run it with `dotnet run --project src/EmberOps.Cli -- ping`.

> **Live results:**
>
> | Date | Finding | Effect |
> | ---- | ------- | ------ |
> | Nov 26 | HTTP 400: *only `"auto"` is supported for `tool_choice`*. `required`, `none` and named choices are rejected | Loop uses `auto` plus a reminder retry (build plan item 17). `ping` fixed: it had blamed `reasoning_effort` for this error |
> | *next run* | `reasoning_effort`, usage fields, round trip | *fill in* |

> **If something fails:** write down exactly which row failed and what the error body said. A failure today changes the Day 4 design. That's useful to know, not a setback.

### 6. Record/replay client (can slip to Day 4)

- [x] `Model/Replay/RecordingChatClient.cs` – a `DelegatingChatClient`. After each real call, writes request + response to `.emberops/replay/<cassette>/<hash>.json`. The hash is SHA-256 of a canonical JSON of the messages **and the options** (tools, tool mode, reasoning effort, output cap), so changing the effort doesn't replay a stale answer. It leaves out bookkeeping like message IDs and timestamps, and throws on any content or option it can't describe.
- [x] `Model/Replay/ReplayChatClient.cs` – reads the same files; throws `ReplayMissException` if a hash is missing (so you notice prompt changes) and saves the missed request to `misses/` so you can diff it.
- [x] `tests/EmberOps.Agent.Tests/Model/ReplayTests.cs` – 8 tests, including a two-step conversation that replays end to end.

> **Why a whole run replays:** the recorded answer includes the model's tool call IDs. The loop puts those IDs into the next request, so the next request matches its recording too. A timestamp or temp path in the prompt would break that chain.

### 7. Demo repo: `samples/PaymentsDemo`

This is a **separate solution**, not part of `EmberOps.slnx`. Its test is supposed to fail; it must not break your main build.

- [x] Create `samples/PaymentsDemo/PaymentsDemo.slnx` with `src/Payments` (classlib) and `tests/Payments.Tests` (xUnit).
- [x] Types in `Payments`:
  - `Transaction` (`Id`, `OrderId`, `TransCookie`, `Type` = `Sale`/`Refund`, `Status` = `Pending`/`Approved`/`Completed`, `CreatedAt`),
  - `ITransactionLookup` + `TransactionLookup` backed by an in-memory `List<Transaction>` (no EF Core),
  - `IPaymentConnector` + a fake connector,
  - `RefundProcessor` with `ProcessAsync` and `CompleteAsync`, logging through `ILogger<RefundProcessor>`.
- [x] Seed the bug exactly as in the guide: `FindAsync` filters on `OrderId` and `Approved`, ignores `transCookie`; `ProcessAsync` logs "Refund operation skipped for {OrderId}" and still calls `CompleteAsync`.
- [x] Add decoys: `DuplicatePaymentGuard` (reads `DuplicatePaymentCheck` from config) and `RetryPolicy`. They should look plausible but not cause the bug.
- [x] `appsettings.json` with `"DuplicatePaymentCheck": false` and a fake connection string containing `Password=Sup3rS3cret!`.
- [x] Test `Refund_WhenLookupReturnsPriorSale_DoesNotMarkCompleted`: seed one approved Sale for the order, process a refund with a new cookie, assert the connector's refund was called (or the refund wasn't marked completed).
- [x] Run `dotnet test samples/PaymentsDemo/PaymentsDemo.slnx` and **confirm it fails**.
- [x] Commit it failing.
- [x] Write the correct fix on a scratch branch to confirm the test goes green, then delete the branch. You'll want to know the fix works before the demo depends on the agent finding it. *(There was no commit to branch from yet, so the fix was applied to the working tree, tested and reverted.)*

> **What was built (Nov 26):**
>
> * Own `Directory.Build.props`, `Directory.Packages.props` and `global.json`, so the demo repo doesn't inherit EmberOps' build settings (checked: `NoWarn` has no `OPENAI001`).
> * `src/Payments`: `Transaction`, `InMemoryTransactionStore` (IDs start at 7781), `TransactionLookup`, `FakePaymentConnector`, `RefundProcessor`, decoys `DuplicatePaymentGuard` and `RetryPolicy`, `PaymentsOptions`. Uses `TimeProvider` for the clock.
> * `src/Payments.Api`: minimal `POST /refunds` host, which is where `appsettings.json` lives. It also gives the indexer real call edges.
> * `tests/Payments.Tests`: 3 tests. 2 pass (no prior transactions; same refund already approved is not resent), 1 fails: `Assert.Single() Failure: The collection was empty`, so the connector was never called.
> * The guide's `// transCookie ignored` comment is **not** in the code. The agent reads this code; a comment pointing at the bug would spoil the demo.
>
> **Log messages the Day 3 generator must match exactly:**
>
> | Class | Level | Template |
> | ----- | ----- | -------- |
> | `RefundProcessor.ProcessAsync` | Information | `Refund request initiated for {OrderId} transCookie={TransCookie}` |
> | `TransactionLookup.FindAsync` | Information | `Connector lookup returned {TransactionType} {TransactionId}` |
> | `RefundProcessor.ProcessAsync` | Warning | `Refund operation skipped for {OrderId}` |
> | `RefundProcessor.CompleteAsync` | Information | `Transaction {TransactionId} marked completed` |
>
> Plus decoys and noise: `Connector lookup found no approved transaction for {OrderId}`, `Connector refund sent for {OrderId} transCookie={TransCookie} amount={Amount}`, `Duplicate refund blocked for {OrderId} amount={Amount}`, `Connector call failed, retry {Attempt} of {MaxAttempts} in {DelayMs}ms`.
>
> **The verified fix** (keep it out of the demo repo; it's the answer the agent should find). In `TransactionLookup.FindAsync`, match the cookie and the transaction type:
>
> ```csharp
> .Where(t => t.OrderId == orderId && t.TransCookie == transCookie
>             && t.Type == TransactionType.Refund && t.Status == Status.Approved)
> ```
>
> With it, all 3 tests pass; reverted, the one test fails again.

## Done when

- [x] `dotnet build EmberOps.slnx` succeeds with no warnings.
- [ ] `emberops ping` shows ✅ for every check (the `required` row is info only) and a reply after the tool result.
- [x] `dotnet test samples/PaymentsDemo/PaymentsDemo.slnx` shows exactly one failing test.
- [x] Everything is committed.

## Check your understanding

1. Why does `EmberOps.Core` reference nothing, and what would go wrong if it referenced `EmberOps.Indexing`?
2. A tool call comes back with `Id = "call_abc"`. What happens if your `FunctionResultContent` uses a different call ID, or you skip it?
3. Why is the demo repo its own solution instead of a project in `EmberOps.slnx`?
4. What does the `IChatClient` seam buy you that calling the OpenAI `ChatClient` directly from the loop wouldn't?
5. Why does the replay client hash the messages *and* the whole options object (tools, tool mode, reasoning effort, output cap), not just the messages?

## Journal

*What surprised you? What would you change? What did you skip?*
