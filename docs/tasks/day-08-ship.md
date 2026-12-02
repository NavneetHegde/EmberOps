# Day 8 – Ship (Dec 2)

## Goal

Submitted by **6:00 PM ET**, with a 3-hour buffer before the 9:00 PM ET deadline.

## Why this day matters

Today is for the deadline, not for features. Anything you build today is untested on stage. If something isn't done, cut it and say so in the README.

## Tasks

### 1. Morning: freeze

- [ ] No new features after 12:00 PM ET. Bug fixes only.
- [ ] Clean clone → follow the README → full demo. Fix anything that breaks.
- [ ] Check the spend: `.emberops/spend.json` total is well under the $10 credit.

### 2. Demo video (2–3 minutes)

Follow the guide's demo script:

1. `emberops index samples/PaymentsDemo` – files, symbols and edges, in seconds, $0.
2. Start the investigation (Web or CLI, per your Day 6 decision). Timeline, then the first hypothesis.
3. The agent asks its three questions; answer them.
4. It reads `TransactionLookup.FindAsync`, rejects the duplicate-check hypothesis, proposes `dotnet test --filter Refund`.
5. Approve; show the report – evidence table, files to change, patch.
6. Apply the patch; the test goes red to green.
7. Close on the audit log and the cost line.

- [ ] Write the narration first, one sentence per step.
- [ ] Record a live run. Keep the replay run as a backup take.
- [ ] Watch it once at full speed as if you were a judge. Cut anything that doesn't help.

### 3. Submission checklist (from the guide)

- [ ] `MODEL_API_KEY` works against `muse-ember-1.0`
- [ ] Index, investigate, ask, approve, report work end-to-end on `PaymentsDemo` (CLI, and Web if kept)
- [ ] Failing regression test turns green after the proposed patch
- [ ] Redaction shown on the fake connection string
- [ ] Outbound audit log and total spend shown
- [ ] README with setup, architecture diagram and a sample report
- [ ] 2–3 minute demo video recorded
- [ ] Repository is public (or shared as required), and has no secrets: search the history for `MODEL_API_KEY` values and `.emberops/`
- [ ] Submitted by 6:00 PM ET

## Retrospective

Answer these after submitting, while it's fresh:

1. Which layer did you understand least on Day 1 and best now?
2. Which design decision paid off most? Which one would you change?
3. What was cut, and what would it take to add it back?
4. If you rebuilt EmberOps from scratch, what would you do in a different order?

## Journal

*How did it go?*
