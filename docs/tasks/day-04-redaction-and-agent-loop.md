# Day 4 – Redaction, outbound gate and agent loop (Nov 28)

## Goal

`emberops investigate --ticket ... --logs ... --repo ... --dry-run` runs the agent loop and prints, for each step, the exact payload that would be sent and its token estimate, without calling the API. Agent loop tests pass against a scripted fake model.

## Why this day matters

This is the heart of EmberOps. Days 2 and 3 built tools; today you build the thing that uses them. Two design ideas matter more than any code:

1. **The case file is the memory, not the chat history.** The prompt is rebuilt from the case file every step, so it stays small and cheap no matter how long the investigation runs.
2. **Nothing leaves the machine except through one gate.** Every payload is redacted, measured and logged in one place, so you can prove what was sent.

## Concepts to learn today

* **Agent loop.** Ask the model → it picks a tool → C# runs it → record the result → repeat until a final tool or a limit.
* **Context budget.** Input tokens cost money and the price triples above 200K. Estimate tokens before sending and trim the oldest content first.
* **Prompt caching.** Providers often discount a prefix that is byte-identical to a recent request. Keep the system prompt and tool list first and unchanging; put changing content last.
* **Consistent pseudonyms.** Replacing every email with `[EMAIL]` hides that two lines mention the same person. `[EMAIL:1]` and `[EMAIL:2]` keep that information without revealing the value.
* **Test fakes.** A scripted `IChatClient` returns pre-written responses, so you can test the loop's control flow for free and deterministically.

## Tasks

### 1. Redaction: `EmberOps.Redaction`

- [x] `IRedactionRule` with `string Apply(string text, PseudonymMap map)`.
- [x] Rules, in this order (connection strings first, so the password inside isn't half-matched by a later rule):
  1. Connection strings (`Server=`/`Data Source=` … `Password=`) → `[REDACTED:connstr]`
  2. Tokens: `sk-…`, `AKIA…`, JWTs (`eyJ…\.eyJ…\.…`), `Bearer …` → `[REDACTED:token]`
  3. Card numbers: 13–19 digits **that pass the Luhn check** → `[PAN:****1234]`
  4. Emails and phone numbers → `[EMAIL:n]`, `[PHONE:n]`
- [x] `PseudonymMap` – same input → same pseudonym within a run; can reverse a pseudonym to the original. Save it to `.emberops/cases/<id>/pseudonyms.json`.
- [x] `Redactor` runs all rules and returns the text plus a count per rule.
- [x] Replace the Day 2 config-redaction `TODO` with the shared key pattern from here (add a reference from `Indexing` to `Redaction`).

### 2. Redaction tests: `tests/EmberOps.Redaction.Tests`

- [x] Each rule: a positive match, a near-miss that must **not** match (a 16-digit order number that fails Luhn, an ordinary word that starts with `sk`).
- [x] The demo connection string with `Password=Sup3rS3cret!` is fully removed.
- [x] Same email twice → same pseudonym; reversing gives the original back.

### 3. Outbound gate: `EmberOps.Agent/Model/OutboundGate.cs`

- [x] `OutboundGate` lives in `EmberOps.Agent/Model` and wraps `IChatClient` (a `DelegatingChatClient`, like the recording client). Every request passes through it. It calls the `Redactor` from `EmberOps.Redaction` for the redaction itself.
- [x] Stack it **outside** the recorder: `Gate(Recording(Ember))` and `Gate(Replay)`. The outermost decorator sees the messages first, so `Recording(Gate(Ember))` would write unredacted prompts to disk.
- [x] Modes: `Auto` (redact and send), `Review` (raise an event and wait for approval; the CLI prompts on Day 5), `Offline` (never send; return a "dry-run" turn).
- [x] Deny globs (`**/Secrets/**`, `*.pfx`, `appsettings.Production.json`) – refuse any tool result whose source path matches, before it reaches a prompt.
- [x] Audit log: write `.emberops/outbound/<timestamp>.json` with the redacted payload, token estimate, actual token counts and cost.

> **Design note:** the gate lives in `Agent`, and `Redaction` stays a plain library of rules with no idea a model exists. `IChatClient` comes from `Microsoft.Extensions.AI.Abstractions`, a small package with no transport, so `Core` *could* depend on it now (with the old OpenAI-typed `IModelClient` it couldn't). Should it? Compare this with Day 3's `ISymbolLookup`, where moving the interface to `Core` was the right call: what's different?

### 4. Cost control: `EmberOps.Agent/Budget`

- [x] `TokenEstimator.Estimate(string)` → chars ÷ 3.5. Crude but conservative; tune it later against real `usage` numbers.
- [x] `PricingOptions` from config: input/output rates and the long-context rates above 200K.
- [x] `CostMeter` (injected, not static) – `Record(input, output)` and `Spent`.
- [x] `SpendLedger` – appends to `.emberops/spend.json` and enforces the global cap (default $9.00).
- [x] Budget check **before** each call: estimated cost of this step + `Spent` must stay under the per-investigation cap (default $0.50).

### 5. Case file: `EmberOps.Agent/Case`

- [x] `CaseFile` holds `TicketFacts`, `Evidence`, `Hypotheses`, `Steps`, `OpenQuestions`, `Limits`, `Phase` (`Investigating`, `Concluding`).
- [x] `Step` = tool name, arguments, a one-line summary, and a path to the full result on disk (`.emberops/cases/<id>/steps/007.json`).
- [x] Save the case file to disk after every step, so a crash or a pause loses nothing.

### 6. Tool registry: `EmberOps.Agent/Tools`

- [x] `ToolRegistry.Add(name, description, jsonSchema, handler)` and `ChatTools` (the `ChatTool` list, **always in the same order**).
- [x] `InvokeAsync(call, caseFile, ct)`: parse arguments, run handler, redact the result, apply the tool's output cap, return a `ToolResult` (`Content`, `Summary`, `IsFinal`, `PausesFor`).
- [x] Register the read tools on top of Days 2–3: `search_code`, `find_log_source`, `get_method`, `get_callers`, `get_callees`, `get_implementations`, `get_config`, `get_timeline`, `search_logs`, `get_log_context`, `update_hypotheses`.
- [x] Output caps from the guide: `get_method` ≤ 150 lines, `get_timeline` ≤ 60 events, `search_code` ≤ 10 hits, `search_logs` ≤ 40 lines. When truncating, append a marker that says how to get more.
- [x] A bad tool call (unknown tool, invalid JSON) returns an error result **to the model** instead of throwing.

### 7. Prompt builder: `EmberOps.Agent/Prompting`

Build messages in this exact order every step:

1. System prompt (from the guide; stored as an embedded resource so it's byte-identical every time).
2. Ticket facts.
3. Current hypotheses.
4. Evidence ledger, one line per item.
5. Step ledger: one-line summaries of every step **older than the last 3**, as one user message.
6. The last 3 steps as real pairs: `AssistantChatMessage` with its tool calls, followed by one `ToolChatMessage` per call ID.

- [x] If the estimate is over 180K tokens, move the oldest full step into the step ledger and rebuild. Repeat until it fits.

> **Pitfall:** Item 6 is where APIs return 400 errors. Every tool call ID in an assistant message must have exactly one matching tool message right after it. Write a test for this.

### 8. The loop: `EmberOps.Agent/AgentLoop.cs`

- [x] Follow the guide's `RunAsync`, with the fixes from the build plan:
  - Run every non-pausing call in a turn and answer every call ID; then pause if any call asked to.
  - Check the budget before the call, not after.
  - Effort `Low` while investigating, `High` when concluding.
  - Require `update_hypotheses` at least every 3 steps (add a reminder to the prompt if it's overdue).
  - `ToolChoice` is **`auto`**: Meta rejects `required` (build plan item 17). When a turn has no tool call, add its text as an assistant message plus one user reminder (*"Respond by calling exactly one tool. If you are done, call finish_investigation."*) and count it as a step. After 2 text-only turns in a row, force-conclude.
- [x] For today, a pausing tool (`request_evidence`, `propose_command`) just stops the loop and returns `Paused`. Day 5 makes it wait for an answer.
- [x] `ForceConcludeAsync` – one final call that may only use `finish_investigation`. Named tool choice isn't supported, so send a tool list containing **only** `finish_investigation`. If the reply is still text, build a `blocked` report from it.

### 9. Dry-run and tests

- [x] `investigate --dry-run` uses the gate in `Offline` mode and prints each step's message list and token estimate.
- [x] Create `tests/EmberOps.Agent.Tests` with a `ScriptedModelClient` (a queue of turns). Test:
  - a normal run ending with `finish_investigation`,
  - the step cap triggering force-conclude,
  - the budget cap triggering force-conclude,
  - two tool calls in one turn, one of them pausing,
  - an unknown tool name,
  - a text-only reply, which gets one reminder and then a tool call,
  - two text-only replies in a row, which force-conclude,
  - the prompt builder's call-ID pairing.

## Done when

- [x] Dry-run prints a payload that contains no secret from `appsettings.json` or the logs.
- [x] Dry-run step 1 is under 25K tokens.
- [x] All Redaction and Agent tests pass.
- [x] An audit file is written for every step.

## Check your understanding

1. Why rebuild the prompt every step instead of appending to the chat history? What do you lose?
2. Why does the system prompt need to be byte-identical across steps?
3. Why does the gate redact tool results *before* they go into the case file prompt, not only just before sending?
4. What happens to cost if one tool returns 300K tokens and there's no output cap?
5. What does the fake model client let you test that a live run never could?

## Journal

*What surprised you? What would you change? What did you skip?*
