using EmberOps.Agent.Tools;
using EmberOps.Indexing.Search;
using EmberOps.Indexing.Store;
using EmberOps.Redaction;
using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Tests.Loop;

/// <summary>
/// The code tools against the PaymentsDemo index in the repository's <c>.emberops/indexes/</c> (or the older
/// <c>.emberops/index.db</c>).
/// Skipped (passes trivially) when that index hasn't been built: run <c>emberops index samples/PaymentsDemo</c>.
/// </summary>
public sealed class RealIndexToolTests
{
    [Fact]
    public async Task CodeTools_OnPaymentsDemo()
    {
        var db = FindIndex();
        if (db is null)
        {
            return;
        }

        // Copy, so the test never locks or changes the developer's index.
        var copy = Path.Combine(Path.GetTempPath(), $"emberops-index-{Guid.NewGuid():N}.db");
        File.Copy(db, copy);
        try
        {
            using var store = IndexStore.Open(copy);
            if (store.GetMeta("repo_path") is not { } root || !root.EndsWith("PaymentsDemo", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var code = new CodeIndex(new CodeQueries(store), new CodeSearch(store), new SqliteSymbolLookup(store));
            var deny = new PathDenyList();
            var tools = new ToolRegistry(new Redactor(new PseudonymMap()), deny).AddInvestigationTools(code, LogWorkspace.Empty, deny);
            var ctx = new ToolContext(AgentLoopTests.NewCase());

            async Task<string> Run(string tool, object args) =>
                (await tools.InvokeAsync(new FunctionCallContent("c", tool, ScriptedArgs(args)), ctx, default)).Content;

            var method = await Run("get_method", new { symbol = "TransactionLookup.FindAsync" });
            Assert.Contains("t.OrderId == orderId && t.Status == Status.Approved", method);
            Assert.Contains("Unused parameters: transCookie", method);

            var process = await Run("get_method", new { symbol = "RefundProcessor.ProcessAsync" });
            Assert.Contains("Refund_WhenTheSameRefundWasAlreadyApproved_IsNotSentAgain", process);
            Assert.DoesNotContain("Unused parameters", process);

            var source = await Run("find_log_source", new { message = "Refund operation skipped for ORD-48213" });
            Assert.Contains("RefundProcessor.ProcessAsync src/Payments/RefundProcessor.cs:40", source);

            var callees = await Run("get_callees", new { symbol = "RefundProcessor.ProcessAsync" });
            Assert.Contains("implemented by TransactionLookup.FindAsync", callees);

            var callers = await Run("get_callers", new { symbol = "TransactionLookup.FindAsync" });
            Assert.Contains("RefundProcessor.ProcessAsync", callers);

            var config = await Run("get_config", new { key_pattern = "Payments" });
            Assert.Contains("Payments:DuplicatePaymentCheck = False", config);
            Assert.DoesNotContain("Sup3rS3cret", config);
            Assert.Contains("ConnectionStrings:Payments = [REDACTED:config]", config);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(copy);
        }
    }

    private static Dictionary<string, object?> ScriptedArgs(object args) =>
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(System.Text.Json.JsonSerializer.Serialize(args), AIJsonUtilities.DefaultOptions)!;

    private static string? FindIndex()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EmberOps.slnx")))
            {
                var catalog = new IndexCatalog(Path.Combine(dir.FullName, IndexCatalog.DefaultRoot));
                var legacy = Path.Combine(dir.FullName, IndexCatalog.DefaultLegacyPath);
                return catalog.Find(Path.Combine(dir.FullName, "samples", "PaymentsDemo")) ?? (File.Exists(legacy) ? legacy : null);
            }
        }

        return null;
    }
}
