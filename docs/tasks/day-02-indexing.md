# Day 2 – Local indexing (Nov 26, light day)

## Status (Nov 26, end of day)

| Task | Status | Notes |
| ---- | ------ | ----- |
| 1. Store | ✅ Done | Schema is dropped and recreated on every run (every run is a full index). Tokenizer is `'_'` only, see Task 5 |
| 2. Loader with fallback | ✅ Done | 2-minute limit on semantic loading, then syntax-only (one hang seen) |
| 3. Extract symbols | ✅ Done | Enums are indexed too. Call and implements edges only point at code in the repo |
| 4. Config flattening | ✅ Done | `// TODO Day 4` left in `ConfigFlattener` |
| 5. Full-text search | ✅ Done | One FTS row per method, no type rows. Weighted bm25, falls back from AND to OR |
| 6. CLI commands | ✅ Done | `index` also shows implements edges, the repo path and the database path |
| 7. Tests | ✅ Done | 21 tests pass (NameSplitter, syntax and semantic extraction, config, search) |
| Done when | ✅ All pass | Semantic mode, 15 call edges, 7–14 s on PaymentsDemo (re-verified from a clean build, Nov 26) |
| Commit | ☐ Open | Nothing committed yet |
| Check your understanding, Journal | ☐ Open | |

## Goal

`emberops index samples/PaymentsDemo` builds `.emberops/index.db` with files, symbols, call edges, string literals and config. `emberops search "transaction lookup"` finds `TransactionLookup.FindAsync`.

## Why this day matters

The agent can't read the whole repo; it would blow the context budget. Instead it asks small questions ("where is this log message written?", "who calls this method?") and gets small answers. The index is what makes those answers fast, free and local. Every code tool on Day 4 is a query against this database.

Thanksgiving is today, so the scope is kept to the minimum: a full index (no incremental re-index) and only the tables the agent needs.

## Concepts to learn today

* **Roslyn syntax tree vs semantic model.** The syntax tree is the parsed text: it knows a method is called `FindAsync`. The semantic model knows *which* `FindAsync` a call refers to, across files and projects. Call edges need the semantic model; method names and line ranges don't.
* **MSBuildWorkspace.** Loads a `.sln`/`.slnx` the way the compiler sees it, with references resolved. It can fail (missing SDKs, private feeds), hence the syntax-only fallback.
* **The build host.** `MSBuildWorkspace` doesn't run MSBuild inside your process. It starts a separate BuildHost process that evaluates the projects with your installed .NET SDK and sends back the results. That's why the guide's `MSBuildLocator.RegisterDefaults()` call isn't needed (build plan item 9).
* **Documentation comment IDs.** `M:Payments.TransactionLookup.FindAsync(System.String,System.String)` is stable across builds, so it's a good primary key.
* **SQLite FTS5.** A full-text index inside SQLite. `MATCH` finds rows; `bm25(code_fts)` ranks them (lower is better). The tokenizer decides what counts as a word.

## Tasks

### 1. Store: `EmberOps.Indexing/Store`

- [x] `IndexStore` opens `.emberops/index.db` with `Microsoft.Data.Sqlite` and creates the schema from the guide if it doesn't exist. Skip `commits` and `file_commits` for now.
- [x] Write methods: `UpsertFile`, `UpsertSymbol`, `AddCall`, `AddImplements`, `AddLiteral`, `AddConfig`, `AddFts`. Wrap a whole index run in **one transaction**. Without it, inserts are 100× slower. *(`store.BeginRun()` returns an `IndexRun`. It starts the transaction and drops and recreates every table. Disposing it without `Commit()` rolls back. Insert commands are cached per SQL text. `implements` has a primary key, so duplicate rows are ignored.)*
- [x] Add a `meta` table (`key TEXT PRIMARY KEY, value TEXT`) to store the repo path and when it was indexed. *(Also stores `solution` and `mode`.)*

> **Hint:** Check FTS5 is available with `SELECT sqlite_compileoption_used('ENABLE_FTS5');`. The default `Microsoft.Data.Sqlite` native bundle includes it.

> **Found Nov 26:** the `e_sqlite3` bundle **enforces foreign keys by default**. On the second run, `DROP TABLE files` failed with *"FOREIGN KEY constraint failed"* because `symbols.file` references it. Drop child tables first.

### 2. Loader with fallback: `EmberOps.Indexing/Loading`

- [x] `SolutionLoader.LoadAsync(path)` finds the `.sln`/`.slnx` in the folder, opens it with `MSBuildWorkspace`, and logs every `WorkspaceFailed` diagnostic without stopping. *(Generated files such as `obj/GlobalUsings.g.cs` are skipped. A file that shows up in more than one target framework is indexed once.)*
- [x] If opening fails or produces zero documents, fall back to `CSharpSyntaxTree.ParseText` over every `*.cs` file (skip `bin/` and `obj/`). *(Also skips `.git`, `.vs`, `.emberops`, `node_modules`. Shared walker: `RepoFiles`.)*
- [x] Return which mode was used, so `index` can print it. *(`LoadResult.Mode` plus `FallbackReason`.)*
- [x] Use `ws.RegisterWorkspaceFailedHandler(...)` to log diagnostics. The guide's `ws.WorkspaceFailed +=` event is obsolete in Roslyn 5.x.

> **Pitfall:** The build host evaluates projects with the SDK chosen by `global.json` *in the indexed repo's folder*. If the demo repo pins an SDK you don't have, loading fails and you land in syntax-only mode. Check which mode `index` reports.

> **Found Nov 26:** one `index` run right after a `dotnet build` hung inside MSBuildWorkspace for over 5 minutes. It didn't happen again, but a hang would kill a live demo, so semantic loading now times out after 2 minutes and falls back to syntax-only, giving the reason.

### 3. Extract symbols: `EmberOps.Indexing/Extraction`

- [x] For each method (`BaseMethodDeclarationSyntax`): symbol row, as in the guide's Step 1. *(`Name` is the readable name: the type name for a constructor, `operator +` for an operator.)*
- [x] For each type (`TypeDeclarationSyntax`): symbol row with `Kind = "type"`, plus an `implements` row per interface in `AllInterfaces` (semantic mode only). *(Uses `BaseTypeDeclarationSyntax`, so enums like `Status` are included. Only interfaces defined in the repo get a row; otherwise every enum adds `IComparable`, `IConvertible`... A partial type is stored once.)*
- [x] Call edges from `InvocationExpressionSyntax` (semantic mode only). Use `callee.OriginalDefinition` so generic calls map to one ID. *(Also `ReducedFrom` for extension methods. Only callees defined in the repo: the literals table, not the call graph, answers "who logs this". Local functions are skipped because they have no symbol row.)*
- [x] String literals inside each method. Also take the text parts of interpolated strings (`InterpolatedStringTextSyntax`). Log templates like `"Refund operation skipped for {OrderId}"` are plain literals and need nothing special.
- [x] Tag test methods: attribute named `Fact`, `Theory`, `Test` or `TestMethod` → `Kind = "test"`. *(`[Xunit.FactAttribute]` counts too.)*
- [x] In syntax-only mode there's no `ISymbol`, so build the ID yourself: `M:{Namespace}.{Type}.{Method}`. Overloads collide; append the parameter count. *(Format: `M:Payments.RefundProcessor.Process/2`. If two overloads have the same count, the second gets `@<line>` added. Constructors use `#ctor` as doc IDs do.)*

### 4. Config flattening: `EmberOps.Indexing/Config`

- [x] Find `appsettings*.json` and `launchSettings.json`. Flatten nested JSON into `Section:Key = value` rows, matching how `IConfiguration` names keys. *(Array items get their index as the key, `Hosts:0`. Comments and trailing commas are allowed. A file that isn't valid JSON is skipped with a diagnostic.)*
- [x] If the key matches `password|secret|token|key|connectionstring` (case-insensitive), store `value = NULL` and `redacted = 1`.

> **Note:** This is a temporary rule. On Day 4 the Redaction project gives the real rules. Leave a `// TODO Day 4` comment.

### 5. Full-text search: `EmberOps.Indexing/Search`

- [x] `NameSplitter.Split("TransactionLookup")` → `"transaction lookup"`. Handle acronyms (`HTTPClient` → `http client`) and digits.
- [x] For each method, insert one FTS row: `name` = original name + split name, `signature`, `body` = method source text, `literals` = its literals joined. *(`name` also holds the declaring type in both forms and `Type.Method`, e.g. `FindAsync find async TransactionLookup transaction lookup TransactionLookup.FindAsync`. Types get no FTS row. When they had one, their short name field ranked first and pushed `FindAsync` to #4.)*
- [x] `CodeSearch.Search(query, limit)` runs `MATCH` with `ORDER BY bm25(code_fts)` and returns symbol, file, line range and a 3-line preview (read from the file on disk). *(Columns are weighted: name 10, signature 4, literals 3, body 1. If no row has every word, the search runs again with any word (OR). The preview is centred on the first line that contains a query word. `limit` is clamped to 1–50.)*
- [x] Escape the user's query: wrap each word in double quotes. Otherwise `-`, `:` or `*` become FTS operators and cause syntax errors. *(Quotes inside a word are doubled. Words with no letter or digit are dropped.)*

> **Changed Nov 26: tokenizer is `unicode61 tokenchars '_'`, not the guide's `'_.'`.** With `.` as a word character, `log.LogWarning` is one token, and so is `done.` at the end of a log message. Then a search for `LogWarning` or `done` finds nothing. `TransactionLookup.FindAsync` still matches because it's stored in the `name` column.

### 6. CLI commands

- [x] `emberops index <repoPath>` prints a Spectre table: mode (semantic or syntax-only), files, symbols, call edges, literals, config keys, elapsed time. *(Also shows implements edges, the first 15 diagnostics, and the repo and database paths. The database goes in `.emberops/index.db` under the current directory, next to `.emberops/replay`.)*
- [x] `emberops search <query> [--limit 10]` prints ranked hits.

### 7. Tests: `tests/EmberOps.Indexing.Tests`

- [x] Create with `dotnet new xunit` and add it to the solution under `/tests/`. *(The `.csproj` was written by hand to match `EmberOps.Agent.Tests`, with central package versions and no `Version` attributes.)*
- [x] `NameSplitter` cases (plain, acronym, digits, single word).
- [x] Syntax-only extraction on a C# string: finds methods, line ranges and the log literal.
- [x] Search round trip in a temp database: insert two symbols, search a split word, get the right one first.
- [x] *(Extra)* Semantic extraction over an in-memory `CSharpCompilation`: call edges and implements edges with doc-comment IDs. Config flattening and redaction. FTS operator characters in the query don't throw.

## Done when

- [x] `emberops index samples/PaymentsDemo` runs in **semantic** mode and reports non-zero call edges. *(12 files, 32 symbols, 15 call edges, 2 implements edges, 14 literals, 11 config keys, 7–14 s; the first run after a clean build is the slow one.)*
- [x] `emberops search "transaction lookup"` lists `TransactionLookup.FindAsync` in the top 3. *(#2, after `ITransactionLookup.FindAsync`.)*
- [x] `emberops search "skipped"` finds `RefundProcessor.ProcessAsync` through its literal. *(#1; the preview shows the `LogWarning` line.)*
- [x] The connection string appears in the index as redacted, not as plain text. *(`ConnectionStrings:Payments` has `value NULL, redacted 1`. The password doesn't appear anywhere in the index.)*
- [x] Indexing tests pass. *(21 pass.)*

## Check your understanding

1. Which index features are lost in syntax-only mode, and which agent tools does that weaken?
2. Why insert the split name *and* the original name into FTS?
3. Why is one transaction around the whole run so much faster in SQLite?
4. A log says "Connector lookup returned SALE 7781". Which tables and columns would you query to find where it was written?
5. What would incremental re-indexing need that you skipped today, and why is skipping it safe for the demo?

## Journal

*What surprised you? What would you change? What did you skip?*
