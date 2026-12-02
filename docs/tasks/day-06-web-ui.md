# Day 6 – Blazor Server UI (Nov 30) · checkpoint day

## Goal

Run the same investigation from the browser: upload the ticket and logs, pick the repo, watch the timeline and hypotheses update, answer the agent's questions in a chat panel, approve the command with a button, and read the report.

**Checkpoint:** by tonight, both front ends work end-to-end. If the UI isn't working by evening, stop, and plan the demo on the CLI. Days 7–8 are for polish, not for finishing the UI.

## Why this day matters

Judges remember what they see. The UI shows the human-in-the-loop flow (questions, approvals) much better than a terminal. But it must be a **thin layer**: every decision is already made in `EmberOps.Agent`. If you find yourself writing investigation logic in a `.razor` file, move it.

## Concepts to learn today

* **Blazor Server circuits.** Each browser tab has a circuit: a connection over SignalR and the component state on the server. If the connection drops, the circuit and its components go away.
* **Long work outside components.** The investigation can take minutes and may wait on a person. It must live in a service that outlives one component, or it dies with the page.
* **`TaskCompletionSource`.** A `Task` you complete yourself. The agent loop awaits it; a button click completes it. This is how the Web `IHumanChannel` pauses the loop.
* **UI thread rules.** Updates from a background task must go through `InvokeAsync(StateHasChanged)`.

## Tasks

### 1. Shared host setup

- [x] Move the service registration from the CLI into an `AddEmberOps(this IServiceCollection, IConfiguration)` extension in `EmberOps.Agent`. Use it from both the CLI and Web.
- [x] Indexing stays a CLI job. The Web app reads an existing `index.db` and shows "Run `emberops index` first" if it's missing. This avoids loading MSBuild inside the web server.

### 2. Investigation service: `EmberOps.Web/Services`

- [x] `InvestigationHost` (singleton) keeps running investigations by ID. `StartAsync(...)` starts the loop on a background task and returns the ID right away.
- [x] Each run exposes its `CaseFile` plus a `Changed` event the page subscribes to.
- [x] `WebHumanChannel : IHumanChannel` – `AskAsync` stores the questions and a `TaskCompletionSource`, raises `Changed`, and awaits the task. The page completes it when the user submits.
- [x] Use `TaskCreationOptions.RunContinuationsAsynchronously` on every `TaskCompletionSource`, so the loop doesn't continue on the button-click thread.
- [x] Cancel and clean up a run on request.

### 3. Pages: `EmberOps.Web/Components/Pages`

- [x] **New investigation** (`/`): `InputFile` for the ticket and logs (raise `maxAllowedSize`; the default is 512 KB), a text box for the repo path, a Start button. Save uploads to `.emberops/cases/<id>/uploads/`.
- [x] **Run** (`/runs/{id}`), three areas:
  - Timeline table (from `get_timeline`).
  - Hypotheses with confidence bars and status.
  - Chat panel: the agent's steps as short messages; questions with "why" and an answer box; command approvals with Approve / Deny / Edit buttons and an allow-list warning.
- [x] **Report** (`/runs/{id}/report`): render `report.md` to HTML (Markdig is the easy choice).
- [x] Subscribe to `Changed` in `OnInitialized`, call `InvokeAsync(StateHasChanged)`, and **unsubscribe in `Dispose`**.

> **Pitfall:** With interactive server rendering, components prerender once and then render again when the circuit connects. Don't start an investigation in `OnInitializedAsync`, or you'll start two. Start it from the button.

### 4. Aspire (optional, 30 minutes max)

- [x] In `aspire/appHost.cs`, add the Web project so `aspire run` starts it and shows its logs in the dashboard. Skip if it fights you.

> **Done early (Nov 25):** Aspire 17 needed the new style (`#:package Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet`, `AddDotnetProject`). Also added: the `cli` resource (explicit start, runs `ping`) and a secret `model-api-key` parameter passed to both as `MODEL_API_KEY`.

### 5. End-to-end in the browser

- [ ] Run the same investigation as Day 5, with replay so it's free.
- [ ] Refresh the run page mid-investigation: the run should keep going and the page should reload its state.
- [ ] Then one live run.

## Done when

- [ ] Upload → questions → approve → report works in the browser on PaymentsDemo.
- [ ] A page refresh doesn't kill the run.
- [x] No investigation logic lives in `.razor` files.
- [ ] **Checkpoint decision made:** demo on the Web UI, or on the CLI.

## Check your understanding

1. What happens to an investigation started inside a component when the user closes the tab? Why does the singleton fix it?
2. Why `RunContinuationsAsynchronously`? What could go wrong without it?
3. Why call `InvokeAsync(StateHasChanged)` instead of `StateHasChanged()` from the `Changed` handler?
4. What's the downside of a singleton `InvestigationHost` if two people used this app at once? Why is it fine for the hackathon?
5. How much code did the Web UI need that the CLI didn't already have? What does that tell you about the design?

## Journal

*Checkpoint decision and why. What surprised you?*
