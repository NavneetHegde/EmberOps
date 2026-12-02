# Day 9 – One index per repo, freshness, and indexing from the Web UI (extra)

## Goal

Every repository gets its own code index. EmberOps can tell when an index no longer matches the code. You can build, update or rebuild any repo's index with one button on the New investigation page, without going to the terminal.

> **Scope:** This is an extra day and isn't in the build plan. Day 8 (ship) comes first. If you start it before the demo, do Tasks 1–2 and the button for the repo you typed (part of Task 6), and cut the rest.

## Why this day matters

Today `.emberops/index.db` holds one repo. Switching repos means re-indexing from the CLI, and that throws away the previous index. The Web app can only show this error:

> The code index is for C:\code\EmberOps\samples\PaymentsDemo. Run `emberops index C:\code\gitRepos\SBOMViewer` first, then start again.

The single index causes two more problems you may not have noticed:

* **`ReportLoader` validates citations against whatever index is current** (`src/EmberOps.Web/Services/ReportLoader.cs:58`). If you open an old PaymentsDemo report after indexing SBOMViewer, its code citations are checked against the wrong repo and get flagged as wrong.
* **An index built from an old commit fails without any warning.** The agent cites line numbers that have moved, and `CitationValidator` checks them against the old index, so the mistake gets past it.

## Concepts to learn today

* **Keyed storage.** Name each index file after a stable key derived from the repo path, so finding an index is a calculation, not a search.
* **Path normalization.** `C:\Repo`, `c:\repo\` and `C:\Repo\.` are the same folder on Windows. The key must come out the same for all three.
* **Checking freshness cheaply.** A full re-hash on every page load is too slow. Git HEAD plus file timestamps is cheap and catches most cases.
* **Atomic replace.** Build into a temp file and move it into place, so a reader never sees a half-written index.
* **Process isolation.** Day 6 kept MSBuild out of the web server. A child process lets the Web UI index without breaking that rule.

## Tasks

### 1. `IndexCatalog` in `EmberOps.Indexing`

- [x] Add a `IndexCatalog` class over `.emberops/indexes/`. The file name is `<slug>-<hash>.db`. The slug is the repo folder name, lower-cased (e.g. `sbomviewer`). The hash is the first 8–12 hex characters of a SHA-256 of the normalized full path. The slug is for people reading the folder; the hash keeps two folders that are both called `api` apart.
- [x] Normalize the path before hashing: `Path.GetFullPath`, `Path.TrimEndingDirectorySeparator`, and lower-case it on Windows only (`OperatingSystem.IsWindows()`). If the user passes a `.sln`/`.slnx`/`.csproj`, use the folder it's in.
- [x] Methods to provide (pick your own names): get the path for a repo, find an existing index for a repo, and list all indexes with their `meta` (repo path, solution, file and symbol counts, `indexed_at`).
- [x] Move `RepoRoot` and `SamePath` here. They're copied today in `CodeIndexFiles` (Web) and `CliInputs` (CLI). After this task, one copy remains.
- [x] **Migration:** if a legacy `.emberops/index.db` exists, read its `repo_path` meta and move the file into the catalog under the right name. Do it once, at startup or on first use.

> **Hint:** `Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..12]`.

### 2. Point every reader and writer at the catalog

- [x] Find every use of `IndexStore.DefaultPath` with `grep`: `IndexCommand`, `SearchCommand`, `CliInputs.OpenIndexAsync`, `CodeIndexFiles`, `InvestigationRun`, `ReportLoader`. Each one should ask the catalog instead.
- [x] `search` needs to know which repo. Add `--repo <path>`. With no `--repo`: if exactly one index exists, use it; otherwise list the indexes and ask the user to choose.
- [x] **Save the repo path in the `CaseFile`** (e.g. `RepoPath`), so `ReportLoader` opens *that case's* index rather than the current one. Old cases have no value: fall back to skipping code-citation checks, and say so on the page.
- [x] Keep `CliInputs.OpenIndexAsync`'s behaviour of indexing automatically when the index is missing. It now creates a new catalog entry and leaves the other repos' indexes alone.

> **Pitfall:** Don't add a repo parameter to any agent tool schema. The tools already get their `IndexStore` from the run, so the model never needs to know which file it is. Changing a schema changes the prompt prefix and breaks every cassette (see CLAUDE.md).

### 3. Freshness

- [x] When indexing, record `git_head` in `meta` if the repo is a git repo. Run `git rev-parse HEAD` through `CommandRunner`, or read `.git/HEAD` and follow the ref. Also record a `dirty` flag (`git status --porcelain` printed anything).
- [x] Add a cheap check that returns a status such as `Missing`, `Fresh`, `Stale(reason)` or `Unknown`. It's `Stale` when:
  - HEAD has moved, or
  - any `*.cs`/`*.csproj` under the repo has a last-write time newer than `indexed_at`. Skip `bin/` and `obj/`.
- [x] It must be fast enough to run on page load. Stop at the first newer file you find. Don't hash files here.
- [x] Optional: fill the `files.sha` column (it exists and is always `null` today) so a later version can re-index only the files that changed.

> **Hint:** `Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)` together with `.Any(f => File.GetLastWriteTimeUtc(f) > indexedAt)` stops at the first match.

### 4. Atomic rebuild and a single writer

- [x] Build into `<name>.db.tmp`, dispose the store, then `File.Move(tmp, final, overwrite: true)`. A crash halfway through then leaves the old index usable.
- [x] **Windows:** the move fails if anything still has the old file open. `Pooling = false` already releases the lock on `Dispose`, but a **running investigation** keeps its store open. Decide on a rule and write it down in the journal. Either refuse to re-index a repo while a run is using it, or keep timestamped versions and switch to the newest when the next run starts. Refusing is simpler.
- [x] Only one index job per repo at a time. A second click on the button should attach to the running job, not start another.

### 5. `IndexingService` in `EmberOps.Web/Services`

- [x] A singleton, like `InvestigationHost`. `Start(repo)` returns a job ID straight away. The job exposes its status (queued, running, done, failed), the latest progress line and a `Changed` event. It can be cancelled.
- [x] **Decision: child process or in-process?**
  - **Child process** (recommended): run the CLI's `index <repo>` and stream its stdout as progress. This keeps the Day 6 rule that MSBuild never loads in the web server. You need a way to find the CLI: a config key such as `Indexing:CliCommand`, defaulting to `dotnet <path to EmberOps.Cli.dll>`. The Aspire AppHost can pass it as well.
  - **In-process:** call `RepositoryIndexer.IndexAsync` directly. It's simpler, but `MSBuildLocator` registers once per process, and memory is never released.
  - Whichever you choose, update the comments in `CodeIndexFiles.cs` and `EmberOpsServiceCollectionExtensions.cs`. Both say indexing is CLI-only.
- [x] The child process's working directory must be the workspace, so it writes to the same `.emberops/`. `Workspace.Find` already sets this for the Web app; pass `Directory.GetCurrentDirectory()`.
- [x] Refuse to start (with a clear message) when `InvestigationHost` has an active run for that repo. This is the Task 4 rule.

> **Hint:** `ProcessStartInfo { RedirectStandardOutput = true }` with `process.OutputDataReceived` + `BeginOutputReadLine()`, or check whether `CommandRunner` already streams output.

### 6. New investigation page

- [x] Change `CodeIndexFiles.Check` from *throwing* to *returning a status* that the page can act on. `InvestigationHost.StartAsync` still checks again before it starts (never trust the page).
- [x] Below the repo box, show the status of the repo you typed. Check it when the box loses focus, not on every keystroke.

  | Status | Show | Button |
  | --- | --- | --- |
  | Missing | "This repository has no index yet." | **Index repository** |
  | Stale | "Index is out of date: HEAD moved (a1b2c3 → d4e5f6)" or "Files changed since Nov 26 14:02" | **Update index** |
  | Fresh | "Indexed Nov 26 14:02 · 412 files · 3,108 symbols" | **Reindex** (secondary style) |
  | Indexing | progress line + spinner | **Cancel** |

- [x] Disable **Start** while the typed repo is `Missing` or `Indexing`. When it's `Stale`, allow Start but show the warning. Sometimes you want to investigate the code as it was.
- [x] **Known repositories** list, from `IndexCatalog`: one row per index showing the repo path, when it was indexed, its status and a **Reindex** button. Clicking the path fills the repo box.
- [x] The page subscribes to `IndexingService.Changed` and unsubscribes in `Dispose`, the same way as the Run page.

### 7. Tests

- [x] `IndexCatalog`: the same key for `C:\Repo`, `c:\repo\` and `C:\Repo\.` on Windows. Different keys for two folders called `api`. A `.slnx` path maps to its folder.
- [x] Migration: a temp workspace with a legacy `index.db` ends up with one catalog entry and no `index.db`.
- [x] Freshness: create a temp folder, index it (or write `meta` directly), touch a `.cs` file → `Stale`. For HEAD, either `git init` in the temp folder or fake the git lookup behind an interface.
- [x] `IndexingService` with a fake runner: a second `Start` for the same repo returns the same job, and starting while a run is active is refused.
- [x] `ReportLoader` validates against the case's own repo index after another repo has been indexed. This is the bug from "Why this day matters".

### 8. Docs

- [x] Update `CLAUDE.md`: the `.emberops/index.db` mentions, the `search --repo` command, and the "indexing stays a CLI job" line, if you went in-process.
- [x] Update the README and `docs/EmberOps – Data Flow.html` (index node → catalog).
- [ ] Record `docs/emberops-data-flow.gif` again.

## Done when

- [ ] Index PaymentsDemo, then SBOMViewer. Both indexes exist, and an investigation on either one starts without re-indexing.
- [ ] Editing a `.cs` file in PaymentsDemo makes the page show **Stale** with **Update index**. Clicking it brings the status back to **Fresh** without a terminal.
- [x] A repo you've never indexed can be indexed from the page, with progress shown, and then investigated.
- [x] Old PaymentsDemo reports still validate correctly after SBOMViewer is indexed.
- [x] `investigate --replay demo` still runs to the same report. The prompt prefix hasn't changed.
- [x] `dotnet build EmberOps.slnx` is green and `dotnet test EmberOps.slnx` passes.

## Check your understanding

1. Why hash the *normalized* path instead of the path the user typed? What breaks if you don't?
2. Why is "file timestamp newer than `indexed_at`" a good-enough staleness check, and when does it give the wrong answer, in either direction?
3. A cassette recorded before a re-index is replayed after it, and the code didn't change. Will the request hashes match? What if a method moved down by one line?
4. Why build into a temp file and move it, instead of re-indexing the live file in place? What does a reader see in each case?
5. Child process versus in-process indexing: what did you pick, and what would make you change your mind?

## Journal

*Your decisions on the re-index-during-a-run rule and child process versus in-process, and why. What surprised you?*

**Implementation notes (Dec 1, written by Claude on request):**

* **In-process, not a child process.** `SolutionLoader` already runs MSBuild in Roslyn's BuildHost process (no `MSBuildLocator`), and the BuildHost folders are in the Web output. So the Day 6 reason for keeping indexing in the CLI mostly no longer applies, and there's no CLI path to find or configure.
* **Re-index during a run: refused.** `IndexingService.Start` checks `InvestigationHost.IsUsing(repo)`. If a run starts while a build is going, the final move fails with `IndexInUseException` and the job shows that message. The old index stays.
* **Freshness compares files, not commits (change from Task 3).** `samples/PaymentsDemo` sits inside the EmberOps git repo, so HEAD moves on every EmberOps commit even when PaymentsDemo didn't change. Git rewrites the files a checkout or pull touches, so "newer than the build" plus "an indexed file is gone" catches commits, branch switches and edits. HEAD (`GitHead`, read from `.git` without running git) is only used to word the reason. `files.sha` is still empty.
* **Older cases** have no `RepoPath`. `ReportLoader` gives them the only index if there's exactly one, as before; with several, their code citations can't be checked.
* **Stale is allowed to start**, with the warning shown. The CLI never rebuilds a stale index by itself either, because that would change what a replayed run sees.
