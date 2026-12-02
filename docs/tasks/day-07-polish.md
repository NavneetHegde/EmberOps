# Day 7 – Polish and proof (Dec 1)

## Goal

The demo is reliable and convincing: the agent reaches the right root cause in few steps, the patch turns the test green, the report looks good in HTML, the audit log and spend are visible, and the README explains it all.

## Why this day matters

A demo that works 7 times out of 10 is a demo that fails on stage. Today you make the run **repeatable** (tuned prompts, replay as a fallback) and make the **evidence visible** (red-to-green test, audit log, cost). Judges trust what they can verify.

## Concepts to learn today

* **Evaluating an agent.** Don't judge one run. Run the same case several times and measure: steps, tokens, cost, right answer or not. Change one thing at a time.
* **Replay for iteration.** Replays are free and deterministic, but they only replay *recorded* answers. A prompt change creates new hashes, so tuning needs live runs (or dry-runs for payload size).
* **Showing provenance.** Every claim in the report links to its source. That's EmberOps's main promise; the HTML report should make it obvious.

## Tasks

### 1. Prompt and tool tuning

- [x] Run the live investigation 3 times. Record steps, tokens, cost and whether the root cause was right in a table in this file.
- [x] Look at where steps were wasted (repeated searches, reading unrelated methods). Fix the cause: a tool description, the system prompt, an output cap, or a ranking weight.
- [x] Use `--dry-run` to check payload size after each change, for free.
- [x] Run 3 more times after tuning. Keep the changes only if the numbers improved.

### 2. Red to green

- [x] Apply the report's `proposed_patch` to PaymentsDemo (`git apply`, or by hand if the diff is rough).
- [x] Run the regression test: it goes green. Then revert, so the demo can show it again.
- [x] Optional: an `emberops apply-patch <case>` command that applies the patch and reruns the test, for a cleaner demo step.

### 3. HTML report

- [x] `HtmlRenderer` in `EmberOps.Reports`: same sections as Markdown, with a status badge, a confidence bar, and an evidence table where each ref expands to show the log lines or code it cites.
- [x] One self-contained file (inline CSS), so it opens anywhere.
- [x] Web UI's report page uses it.

### 4. Audit and spend view

- [x] `emberops audit <case>`: table of every outbound request – time, tokens in/out, cost, how many items were redacted.
- [x] The same table on the Web run page.
- [x] Show the total at the end of every run: *"This investigation cost $0.0X."*

### 5. Demo safety net

- [x] Record one complete, good live run for replay. Tag it `demo` so you don't overwrite it.
- [x] Add `--replay <name>` to `investigate`, which uses `ReplayChatClient`.
- [ ] Practise switching from live to replay in under 10 seconds. *(Replay runs in about 3 s. The practice is yours.)*

### 6. README

- [x] What EmberOps is (2 sentences), the architecture diagram, setup (`MODEL_API_KEY`, .NET 10), the demo commands, a sample report (link to a committed copy), how redaction and the outbound gate work, and the cost per run.
- [x] Follow the README yourself in a fresh clone. Fix every step that doesn't work.

## Done when

- [x] 3 of the last 3 live runs reach the right root cause.
- [x] The patch turns the test green.
- [x] HTML report, audit table and spend line all work.
- [x] A fresh clone works by following the README. *(Checked on an export of the working tree, since this work isn't committed yet. Do it again on a real clone after committing.)*

## Check your understanding

1. Why measure several runs instead of the best one?
2. Which change helped most during tuning? Why do you think it worked?
3. What can't the replay fallback do that a live run can?
4. If a judge asks "how do I know the model didn't make this up?", what do you show them?

## Journal

The right root cause is the planted bug: `TransactionLookup.FindAsync` ignores `transCookie` and returns the prior approved Sale (Implementation Guide, "Seeded bug"). A report that blames the "inverted" Approved guard in `RefundProcessor.ProcessAsync` is wrong. Its patch would break `Refund_WhenTheSameRefundWasAlreadyApproved_IsNotSentAgain`. All earlier runs (Nov 26 to Dec 1) gave that wrong answer.

Prices: $0.10 per million input tokens, $0.50 per million output (`muse-ember-1.0`). Changes are cumulative.

| Run | Change | Steps | Tokens in/out | Cost | Right cause? |
| --- | ------ | ----- | ------------- | ---- | ------------ |
| 1 | baseline | 5 | 19,358 / 2,186 | $0.0030 | No: inverted guard |
| 2 | baseline | 5 | 18,928 / 1,827 | $0.0028 | No: inverted guard |
| 3 | baseline | 5 | 19,585 / 2,828 | $0.0034 | No: inverted guard |
| 4 | A: `get_method` lists unused parameters and the tests that call the method | 6 | 25,892 / 3,237 | $0.0042 | Partly: blames both |
| 5 | A | 4 | 14,893 / 1,843 | $0.0024 | No |
| 6 | A | 6 | 24,015 / 2,317 | $0.0036 | No |
| 7 | A+B: prompt rules 4–5 (trace the bad value to its producer; check a condition's tests before calling it wrong) | 15 | 77,962 / 12,870 | $0.0142 | Yes |
| 8 | A+B | 10 | 54,328 / 6,628 | $0.0087 | Yes |
| 9 | A+B | 12 | 56,304 / 5,348 | $0.0083 | Partly: right cause, fix in the guard |
| 10 | A+B+C: steps that only call `update_hypotheses` don't count towards the 3 full steps | 11 | 55,727 / 6,736 | $0.0089 | Yes |
| 11 | A+B+C | 9 | 45,698 / 4,976 | $0.0071 | Yes |
| 12 | A+B+C | 23 | 138,561 / 14,433 | $0.0211 | Yes |
| 13 | A+B+C + `proposed_patch` must be a unified diff (schema) | 9 | 44,759 / 5,381 | $0.0072 | Yes |
| 14 | same | 21 | 120,206 / 16,622 | $0.0203 | Yes |
| 15 | same | 25 (hit the limit) | 149,110 / 12,908 | $0.0214 | Yes |
| 16 | D: `CaseLimits.FullSteps` 3 → 6 | 11 | 61,619 / 6,793 | $0.0096 | Yes |
| 17 | D (recorded as the `demo` cassette) | 8 | 43,977 / 5,522 | $0.0072 | Yes |
| 18 | D | 11 (force-concluded: two text replies) | 59,122 / 9,070 | $0.0104 | Yes |

Where steps were wasted:
- **Baseline:** 5 steps, cheap, and wrong. The model read `FindAsync`, even listed "ignores transCookie" as H2 at 0.4, then rejected it, assuming the Approved-skip guard was the bug. Nothing it saw showed that the guard is intended.
- **After B:** right, but it re-read `ProcessAsync`, `FindAsync` and the timeline 3 to 4 times. Only the last 3 steps are sent in full. A hypothesis update used up one of them, and the evidence set (timeline, 2 methods, 2 tests) is about 6 reads, so content kept dropping out of view.
- **C** helped a little. **D** fixed most of it: about 10 steps instead of up to 25, and cheaper per run despite the larger prompts.
- All four changes were kept, because each improved correctness or steps. A cost $0.0000 extra per request. B and the patch schema changed the prompt prefix, so cassettes recorded before them no longer replay. Only `demo` and `final4`–`final6` match the current prompt.
