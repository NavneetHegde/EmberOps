using System.Globalization;
using System.Text;
using System.Text.Json;
using EmberOps.Core.Code;
using EmberOps.Core.Evidence;
using EmberOps.Core.Investigation;
using EmberOps.Core.Logs;
using EmberOps.Indexing.Search;
using EmberOps.Logs;
using EmberOps.Logs.Correlation;
using EmberOps.Logs.Mapping;
using EmberOps.Logs.Timelines;
using EmberOps.Redaction;

namespace EmberOps.Agent.Tools;

/// <summary>Where the code tools read from. Null members mean "no index": those tools explain that instead of failing.</summary>
public sealed record CodeIndex(CodeQueries Queries, CodeSearch Search, ISymbolLookup Symbols);

/// <summary>
/// Registers EmberOps' tools on a <see cref="ToolRegistry"/>. Order here is the order the model sees,
/// and must not change between steps.
/// </summary>
public static class InvestigationTools
{
    public const string FinishInvestigation = "finish_investigation";
    public const string UpdateHypotheses = "update_hypotheses";
    public const string RequestEvidence = "request_evidence";
    public const string ProposeCommand = "propose_command";

    // Output caps from the guide.
    public const int MaxMethodLines = 150;
    public const int MaxSearchHits = 10;
    public const int MaxLogLines = 40;
    public const int MaxContextRadius = 20;

    private const string NoIndex = "No code index is available. Ask the developer to run `emberops index <repo>`.";

    public static ToolRegistry AddInvestigationTools(this ToolRegistry registry, CodeIndex? code, LogWorkspace logs, PathDenyList denyList)
    {
        AddCodeTools(registry, code, denyList);
        AddLogTools(registry, logs);
        AddCaseTools(registry);
        return registry;
    }

    private static void AddCodeTools(ToolRegistry registry, CodeIndex? code, PathDenyList denyList)
    {
        registry.Add("search_code",
            "Keyword search over the code index (names, signatures, bodies, string literals). Returns up to 10 symbols with a 3-line preview.",
            """{"type":"object","properties":{"query":{"type":"string","description":"Words to search for, e.g. \"transaction lookup\""},"limit":{"type":"integer","minimum":1,"maximum":10}},"required":["query"]}""",
            (args, _, _) =>
            {
                if (code is null) return Task.FromResult(ToolResult.Error(NoIndex));
                var query = Args.RequiredString(args, "query");
                var hits = code.Search.Search(query, Args.Int(args, "limit", MaxSearchHits, 1, MaxSearchHits));
                if (hits.Count == 0) return Done($"No symbols match \"{query}\". Try other words, or find_log_source with a log message.", $"search_code \"{query}\": no hits");

                var sb = new StringBuilder();
                var n = 0;
                foreach (var h in hits)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"{++n}. {Display(h.Symbol)} [{Kind(h.Symbol)}] {h.Symbol.Location}  id={h.Symbol.Id}");
                    foreach (var p in h.Preview)
                    {
                        sb.AppendLine(CultureInfo.InvariantCulture, $"   {p.Number,4}  {p.Text.Trim()}");
                    }
                }

                return Done(sb.ToString(), $"search_code \"{query}\": {hits.Count} hits, top {Display(hits[0].Symbol)}",
                    hits.Select(h => h.Symbol.File));
            });

        registry.Add("find_log_source",
            "Find the code that writes a log message. Pass the message as it appears in the log; values are matched against the log call's template.",
            """{"type":"object","properties":{"message":{"type":"string","description":"A log message, e.g. \"Refund operation skipped for ORD-48213\""}},"required":["message"]}""",
            (args, _, _) =>
            {
                if (code is null) return Task.FromResult(ToolResult.Error(NoIndex));
                var message = Args.RequiredString(args, "message");
                var template = Templatizer.Templatize(message);
                var e = new LogEvent(new EvidenceId(1), 0, null, LogLevels.Info, null, message, template, new Dictionary<string, string>(), null);
                var mapping = new CodeMapper(code.Symbols).Map(e);
                var candidates = code.Symbols.FindByLiterals(Templatizer.FixedParts(template)).Take(5).ToList();

                var sb = new StringBuilder();
                sb.AppendLine(CultureInfo.InvariantCulture, $"Template: {template}");
                sb.AppendLine(mapping is null
                    ? "Best match: none."
                    : $"Best match: {mapping.ShortName} {mapping.Location} (matched by {mapping.Kind.ToString().ToLowerInvariant()}: \"{mapping.Detail}\")  id={mapping.Symbol.Id}");
                foreach (var c in candidates)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- \"{c.Text}\" in {Display(c.Symbol)} {c.Symbol.File}:{c.Line}");
                }

                return Done(sb.ToString(), mapping is null ? $"find_log_source: no match" : $"find_log_source: {mapping.ShortName} {mapping.Location}",
                    candidates.Select(c => c.Symbol.File));
            });

        registry.Add("get_method",
            "Read a method's source with line numbers (at most 150 lines). Accepts a symbol id from search_code, or Type.Method.",
            """{"type":"object","properties":{"symbol":{"type":"string","description":"e.g. TransactionLookup.FindAsync or M:Payments.TransactionLookup.FindAsync(...)"},"context_lines":{"type":"integer","minimum":0,"maximum":20}},"required":["symbol"]}""",
            (args, _, _) =>
            {
                if (code is null) return Task.FromResult(ToolResult.Error(NoIndex));
                var symbol = ResolveOne(code, Args.RequiredString(args, "symbol"), out var error);
                if (symbol is null) return Task.FromResult(error!);
                if (denyList.Match(symbol.File) is { } pattern) return Task.FromResult(ToolResult.Error($"{symbol.File} matches the deny list ({pattern})."));

                var source = code.Queries.Source(symbol, Args.Int(args, "context_lines", 0, 0, 20), MaxMethodLines);
                if (source is null) return Task.FromResult(ToolResult.Error($"Source file {symbol.File} isn't readable. Re-index the repository."));

                var sb = new StringBuilder();
                sb.AppendLine(CultureInfo.InvariantCulture, $"{symbol.Signature}  ({symbol.Location})");
                foreach (var line in source.Lines)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"{line.Number,4}  {line.Text}");
                }

                if (source.Truncated)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"[truncated at {MaxMethodLines} lines; the method ends at line {symbol.EndLine}. Ask about a callee instead of reading further.]");
                }

                return Done(sb.ToString(), $"get_method {Display(symbol)}: {symbol.Location}", [symbol.File]);
            });

        registry.Add("get_callers",
            "Methods that call the given method (one hop). Calls made through an interface are included.",
            SymbolSchema,
            (args, _, _) => CallGraph(code, args, callers: true));

        registry.Add("get_callees",
            "Methods the given method calls in this repository (one hop). Interface calls list their implementations.",
            SymbolSchema,
            (args, _, _) => CallGraph(code, args, callers: false));

        registry.Add("get_implementations",
            "Concrete types that implement an interface, e.g. ITransactionLookup.",
            """{"type":"object","properties":{"interface":{"type":"string"}},"required":["interface"]}""",
            (args, _, _) =>
            {
                if (code is null) return Task.FromResult(ToolResult.Error(NoIndex));
                var name = Args.RequiredString(args, "interface");
                var type = code.Queries.Resolve(name).FirstOrDefault(s => s.Kind == CodeSymbolKind.Type);
                if (type is null) return Task.FromResult(ToolResult.Error($"No type named '{name}'. Try search_code."));

                var impls = code.Queries.Implementations(type.Id);
                var content = impls.Count == 0
                    ? $"No implementations of {type.Name} in the index."
                    : string.Join('\n', impls.Select(i => $"- {i.Name} {i.Location}  id={i.Id}"));
                return Done(content, $"get_implementations {type.Name}: {impls.Count}", impls.Select(i => i.File));
            });

        registry.Add("get_config",
            "Configuration keys (appsettings*.json, launchSettings.json) whose names contain the pattern. Secret values are redacted.",
            """{"type":"object","properties":{"key_pattern":{"type":"string","description":"Part of a key, e.g. \"DuplicatePayment\" or \"Payments:*\""}},"required":["key_pattern"]}""",
            (args, _, _) =>
            {
                if (code is null) return Task.FromResult(ToolResult.Error(NoIndex));
                var pattern = Args.RequiredString(args, "key_pattern");
                var rows = code.Queries.Config(pattern).Where(r => !denyList.IsDenied(r.File)).ToList();
                var content = rows.Count == 0
                    ? $"No config keys contain \"{pattern}\"."
                    : string.Join('\n', rows.Select(r => $"{r.Key} = {(r.Redacted ? "[REDACTED:config]" : r.Value ?? "null")}   ({r.File})"));
                return Done(content, $"get_config \"{pattern}\": {rows.Count} keys", rows.Select(r => r.File));
            });
    }

    private const string SymbolSchema = """{"type":"object","properties":{"symbol":{"type":"string","description":"Type.Method or a symbol id"}},"required":["symbol"]}""";

    private static Task<ToolResult> CallGraph(CodeIndex? code, JsonElement args, bool callers)
    {
        if (code is null) return Task.FromResult(ToolResult.Error(NoIndex));
        var symbol = ResolveOne(code, Args.RequiredString(args, "symbol"), out var error);
        if (symbol is null) return Task.FromResult(error!);

        var sb = new StringBuilder();
        var count = 0;
        if (callers)
        {
            // TransactionLookup.FindAsync is only ever called as ITransactionLookup.FindAsync: include those callers.
            var targets = new List<CodeSymbol> { symbol };
            targets.AddRange(InterfaceMethodsOf(code, symbol));
            foreach (var target in targets)
            {
                foreach (var c in code.Queries.Callers(target.Id))
                {
                    count++;
                    var via = target == symbol ? "" : $" (via {Display(target)})";
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- {Display(c)} {c.Location}{via}  id={c.Id}");
                }
            }
        }
        else
        {
            foreach (var c in code.Queries.Callees(symbol.Id))
            {
                count++;
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {Display(c)} {c.Location}  id={c.Id}");
                foreach (var impl in code.Queries.ImplementingMethods(c))
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"    implemented by {Display(impl)} {impl.Location}  id={impl.Id}");
                }
            }
        }

        var what = callers ? "callers" : "callees";
        return Done(count == 0 ? $"No {what} of {Display(symbol)} in the index." : sb.ToString(),
            $"get_{what} {Display(symbol)}: {count}");
    }

    /// <summary>Interface methods that <paramref name="method"/> implements (same name, on an interface its type implements).</summary>
    private static IEnumerable<CodeSymbol> InterfaceMethodsOf(CodeIndex code, CodeSymbol method)
    {
        if (method.ContainingType is null)
        {
            return [];
        }

        var self = "T:" + method.ContainingType;
        return code.Queries.Resolve(method.Name, limit: 50)
            .Where(m => m.ContainingType is { } t && t != method.ContainingType
                && code.Queries.Implementations("T:" + t).Any(i => i.Id == self));
    }

    private static void AddLogTools(ToolRegistry registry, LogWorkspace logs)
    {
        registry.Add("get_timeline",
            "The correlation timeline built from the ticket's IDs: up to 60 key events in time order, each mapped to the code that wrote it. Start here.",
            """{"type":"object","properties":{"id":{"type":"string","description":"Timeline key (T1) or an ID it contains (transCookie value). Omit for all timelines."}}}""",
            (args, _, _) =>
            {
                var id = Args.OptionalString(args, "id");
                var picked = logs.Timelines
                    .Where(t => id is null || t.Key.Equals(id, StringComparison.OrdinalIgnoreCase)
                        || t.Ids.Any(i => i.EndsWith("=" + id, StringComparison.OrdinalIgnoreCase) || i.Equals(id, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                if (picked.Count == 0)
                {
                    return Done(logs.Timelines.Count == 0
                        ? "No timelines: no log event shares an ID with the ticket. Use search_logs."
                        : $"No timeline matches '{id}'. Timelines: {string.Join(", ", logs.Timelines.Select(t => $"{t.Key} ({string.Join(' ', t.Seeds)})"))}.",
                        "get_timeline: none");
                }

                var content = string.Join('\n', picked.Select(t => CorrelationTable.Format(t, logs.Names)));
                return Done(content, $"get_timeline {string.Join(',', picked.Select(t => t.Key))}: {picked.Sum(t => t.Events.Count)} events");
            });

        registry.Add("search_logs",
            "Search every log line by text (case-insensitive) and optional minimum level. Returns at most 40 lines with their refs.",
            """{"type":"object","properties":{"query":{"type":"string"},"level":{"type":"string","enum":["TRACE","DEBUG","INFO","WARN","ERROR"]},"limit":{"type":"integer","minimum":1,"maximum":40}},"required":["query"]}""",
            (args, _, _) =>
            {
                var query = Args.RequiredString(args, "query");
                var minLevel = Rank(Args.OptionalString(args, "level") ?? LogLevels.Trace);
                var limit = Args.Int(args, "limit", MaxLogLines, 1, MaxLogLines);

                var matches = logs.Events
                    .Where(e => Rank(e.Level) >= minLevel)
                    .Where(e => e.Message.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || e.Ids.Values.Any(v => v.Equals(query, StringComparison.OrdinalIgnoreCase))
                        || (e.Exception?.Type.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                    .ToList();

                var sb = new StringBuilder();
                foreach (var e in matches.Take(limit))
                {
                    sb.Append(e.Ref).Append(' ').Append(CorrelationTable.Time(e.Timestamp)).Append(' ').Append(e.Level.PadRight(5)).Append(' ')
                      .Append(CorrelationTable.FirstLine(e.Message));
                    if (e.Exception is { } ex)
                    {
                        sb.Append("  [").Append(ex.Type).Append(ex.Frames.Count > 0 ? $" at {ex.Frames[0].Method}" : "").Append(']');
                    }

                    sb.AppendLine();
                }

                if (matches.Count > limit)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"[{matches.Count - limit} more matches not shown. Use a more specific query or a level filter.]");
                }

                return Done(matches.Count == 0 ? $"No log lines contain \"{query}\"." : sb.ToString(),
                    $"search_logs \"{query}\": {matches.Count} matches");
            });

        registry.Add("get_log_context",
            "Raw lines around one log line, e.g. to read a full stack trace. radius is lines before and after (max 20).",
            """{"type":"object","properties":{"evidence_id":{"type":"string","description":"e.g. E-002"},"line":{"type":"integer","minimum":1},"radius":{"type":"integer","minimum":0,"maximum":20}},"required":["evidence_id","line"]}""",
            (args, _, ct) =>
            {
                var idText = Args.RequiredString(args, "evidence_id");
                if (!EvidenceId.TryParse(idText.Split(':')[0], out var id) || logs.File(id) is not { } file)
                {
                    return Task.FromResult(ToolResult.Error($"No log file {idText}. Log files: {string.Join(", ", logs.Files.Select(f => $"{f.Id} {f.Name}"))}."));
                }

                var line = Args.Int(args, "line", 1, 1, int.MaxValue);
                var radius = Args.Int(args, "radius", 5, 0, MaxContextRadius);
                var sb = new StringBuilder();
                var n = 0;
                foreach (var text in File.ReadLines(file.Path))
                {
                    ct.ThrowIfCancellationRequested();
                    n++;
                    if (n > line + radius) break;
                    if (n >= line - radius)
                    {
                        sb.AppendLine(CultureInfo.InvariantCulture, $"{(n == line ? ">" : " ")}{n,6}  {text}");
                    }
                }

                return Done(sb.Length == 0 ? $"{file.Name} has only {n} lines." : sb.ToString(),
                    $"get_log_context {file.Id}:L{line} ±{radius}", [file.Path]);
            });
    }

    private static void AddCaseTools(ToolRegistry registry)
    {
        registry.Add(UpdateHypotheses,
            "Replace the current hypotheses (1-4). Call after every new piece of evidence. Cite evidence refs (E-002:L118, src/x.cs:40, E-009).",
            """
            {"type":"object","properties":{"hypotheses":{"type":"array","minItems":1,"maxItems":4,"items":{"type":"object","properties":{
              "id":{"type":"string","description":"H1, H2..."},
              "statement":{"type":"string"},
              "confidence":{"type":"number","minimum":0,"maximum":1},
              "supporting":{"type":"array","items":{"type":"string"}},
              "contradicting":{"type":"array","items":{"type":"string"}},
              "status":{"type":"string","enum":["open","confirmed","rejected"]}},
              "required":["id","statement","confidence","status"]}}},
             "required":["hypotheses"]}
            """,
            (args, ctx, _) =>
            {
                var items = Args.RequiredArray(args, "hypotheses");
                var list = items.EnumerateArray().Select(ParseHypothesis).ToList();
                if (list.Count is < 1 or > 4) throw new ToolArgumentException("send 1 to 4 hypotheses.");

                ctx.Case.Hypotheses = list;
                ctx.Case.LastHypothesisStep = ctx.Case.Steps.Count + 1; // the step being run now
                if (list.Any(h => h.Status != HypothesisStatus.Rejected && h.Confidence >= 0.8))
                {
                    ctx.Case.Phase = Case.Phase.Concluding;
                }

                var top = list.MaxBy(h => h.Confidence)!;
                return Done($"Hypotheses updated ({list.Count}).", $"update_hypotheses: {list.Count}, top {top.Id} {top.Confidence:0.00}");
            });

        registry.Add(RequestEvidence,
            "Ask the developer or Tech Support for information you cannot get from the code or logs. Ask at most 3 specific questions. The investigation pauses until they answer.",
            """
            {"type":"object","properties":{"questions":{"type":"array","minItems":1,"maxItems":3,"items":{"type":"object","properties":{
              "question":{"type":"string"},
              "why":{"type":"string","description":"Which hypothesis this confirms or rules out"},
              "kind":{"type":"string","enum":["fact","log","config","command_output","repro"]}},
              "required":["question","why","kind"]}}},
             "required":["questions"]}
            """,
            (args, ctx, _) =>
            {
                var items = Args.RequiredArray(args, "questions").EnumerateArray().ToList();
                if (items.Count is < 1 or > 3) throw new ToolArgumentException("ask 1 to 3 questions.");

                var step = ctx.Case.Steps.Count + 1;
                foreach (var q in items)
                {
                    ctx.Case.OpenQuestions.Add(new Case.OpenQuestion(
                        $"Q{ctx.Case.OpenQuestions.Count + 1}", Args.RequiredString(q, "question"), Args.RequiredString(q, "why"),
                        Args.OptionalString(q, "kind") ?? "fact", step));
                }

                return Task.FromResult(new ToolResult(
                    "The questions were sent to the developer. Their answers will arrive as new evidence items.",
                    $"request_evidence: {items.Count} questions", PausesFor: PauseKind.Evidence));
            },
            pausesFor: PauseKind.Evidence);

        registry.Add(ProposeCommand,
            "Propose a local command (a test or diagnostic) whose output would change your confidence. The developer approves or denies it; the investigation pauses until then.",
            """{"type":"object","properties":{"command":{"type":"string","description":"e.g. dotnet test --filter RefundProcessorTests"},"reason":{"type":"string"}},"required":["command","reason"]}""",
            (args, _, _) =>
            {
                var command = Args.RequiredString(args, "command");
                _ = Args.RequiredString(args, "reason");
                return Task.FromResult(new ToolResult(
                    "The command was proposed to the developer. Its output will arrive as a new evidence item if approved.",
                    $"propose_command: {ToolResult.Truncate(command, 80)}", PausesFor: PauseKind.Command));
            },
            pausesFor: PauseKind.Command);

        registry.Add(FinishInvestigation,
            "End the investigation with a structured report. Call when one hypothesis is >= 0.8 with code and log support, or when blocked. Every evidence ref must exist.",
            ReportSchema,
            (args, _, _) =>
            {
                var summary = Args.RequiredString(args, "summary");
                var status = Args.RequiredString(args, "status");
                if (status is not ("likely_cause" or "confirmed_cause" or "blocked"))
                {
                    throw new ToolArgumentException("status must be likely_cause, confirmed_cause or blocked.");
                }

                if (!args.TryGetProperty("still_unknown", out var unknown) || unknown.ValueKind != JsonValueKind.Array)
                {
                    throw new ToolArgumentException("'still_unknown' must be an array (it may be empty).");
                }

                return Task.FromResult(new ToolResult("Report received.", $"finish_investigation: {status}", IsFinal: true)
                {
                    Report = args.Clone(),
                });
            });
    }

    /// <summary>The report schema from the guide, sent as <c>finish_investigation</c>'s parameters.</summary>
    public const string ReportSchema = """
        {"type":"object","properties":{
          "ticket_id":{"type":"string"},
          "summary":{"type":"string"},
          "status":{"type":"string","enum":["likely_cause","confirmed_cause","blocked"]},
          "root_cause":{"type":"object","properties":{"statement":{"type":"string"},"confidence":{"type":"number","minimum":0,"maximum":1}},"required":["statement","confidence"]},
          "evidence":{"type":"array","items":{"type":"object","properties":{"ref":{"type":"string"},"kind":{"type":"string","enum":["log","code","developer","command"]},"finding":{"type":"string"}},"required":["ref","kind","finding"]}},
          "files_to_change":{"type":"array","items":{"type":"object","properties":{"path":{"type":"string"},"symbol":{"type":"string"},"change":{"type":"string"}},"required":["path","change"]}},
          "proposed_patch":{"type":"string"},
          "tests_to_add":{"type":"array","items":{"type":"string"}},
          "still_unknown":{"type":"array","items":{"type":"string"}},
          "rejected_hypotheses":{"type":"array","items":{"type":"object","properties":{"statement":{"type":"string"},"why":{"type":"string"}},"required":["statement","why"]}}},
         "required":["summary","status","root_cause","evidence","still_unknown"]}
        """;

    private static Hypothesis ParseHypothesis(JsonElement h)
    {
        var confidence = h.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble()
            : throw new ToolArgumentException("each hypothesis needs a numeric 'confidence' between 0 and 1.");
        var status = (Args.OptionalString(h, "status") ?? "open").ToLowerInvariant() switch
        {
            "open" => HypothesisStatus.Open,
            "confirmed" => HypothesisStatus.Confirmed,
            "rejected" => HypothesisStatus.Rejected,
            var s => throw new ToolArgumentException($"status '{s}' must be open, confirmed or rejected."),
        };

        return new Hypothesis(Args.RequiredString(h, "id"), Args.RequiredString(h, "statement"), Math.Clamp(confidence, 0, 1),
            Strings(h, "supporting"), Strings(h, "contradicting"), status);
    }

    private static List<string> Strings(JsonElement e, string name) =>
        e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];

    private static CodeSymbol? ResolveOne(CodeIndex code, string reference, out ToolResult? error)
    {
        var found = code.Queries.Resolve(reference);
        var methods = found.Where(s => s.Kind != CodeSymbolKind.Type).ToList();
        error = null;
        if (methods.Count == 1 || (methods.Count == 0 && found.Count == 1))
        {
            return methods.Count == 1 ? methods[0] : found[0];
        }

        error = found.Count == 0
            ? ToolResult.Error($"No symbol '{reference}'. Use search_code to find its id.")
            : ToolResult.Error($"'{reference}' is ambiguous. Pass one id:\n" + string.Join('\n', found.Select(s => $"- {s.Id} ({s.Location})")));
        return null;
    }

    private static string Display(CodeSymbol s)
    {
        if (s.Kind == CodeSymbolKind.Type || s.ContainingType is null) return s.Name;
        var dot = s.ContainingType.LastIndexOf('.');
        return $"{s.ContainingType[(dot + 1)..]}.{s.Name}";
    }

    private static string Kind(CodeSymbol s) => s.Kind.ToString().ToLowerInvariant();

    private static int Rank(string level) => level.ToUpperInvariant() switch
    {
        LogLevels.Trace => 0,
        LogLevels.Debug => 1,
        LogLevels.Info => 2,
        LogLevels.Warn => 3,
        LogLevels.Error => 4,
        LogLevels.Fatal => 5,
        _ => 2,
    };

    private static Task<ToolResult> Done(string content, string summary, IEnumerable<string>? sources = null) =>
        Task.FromResult(new ToolResult(content, summary) { SourcePaths = sources?.Distinct().ToList() ?? [] });
}
