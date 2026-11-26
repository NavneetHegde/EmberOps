using EmberOps.Core.Code;
using EmberOps.Indexing.Search;
using EmberOps.Indexing.Store;

namespace EmberOps.Indexing.Tests.Search;

public sealed class SqliteSymbolLookupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("emberops-lookup-").FullName;
    private readonly IndexStore _store;

    public SqliteSymbolLookupTests()
    {
        _store = IndexStore.Open(Path.Combine(_dir, "index.db"));

        using var run = _store.BeginRun();
        _store.UpsertFile(new FileRow("src/Payments/RefundProcessor.cs", "Payments", null, "now"));
        _store.UpsertSymbol(new CodeSymbol("T:Payments.RefundProcessor", CodeSymbolKind.Type, "RefundProcessor", null,
            "src/Payments/RefundProcessor.cs", 6, 58, "public sealed class RefundProcessor"));
        Method("M:Payments.RefundProcessor.ProcessAsync(Payments.RefundRequest)", "ProcessAsync", 15, 49);
        Method("M:Payments.RefundProcessor.ProcessAsync(Payments.RefundRequest,System.Boolean)", "ProcessAsync", 60, 70);
        _store.AddLiteral(new LiteralRow("M:Payments.RefundProcessor.ProcessAsync(Payments.RefundRequest)", "Refund operation skipped for {OrderId}", 40));
        _store.AddLiteral(new LiteralRow("M:Payments.RefundProcessor.ProcessAsync(Payments.RefundRequest)", "Refund request initiated for {OrderId} transCookie={TransCookie}", 28));
        _store.AddLiteral(new LiteralRow("M:Payments.RefundProcessor.ProcessAsync(Payments.RefundRequest)", "100%_done", 30));
        run.Commit();
    }

    [Theory]
    [InlineData("Payments.RefundProcessor")]
    [InlineData("RefundProcessor")]
    public void FindByTypeAndMethod_ReturnsAllOverloads(string type) =>
        Assert.Equal(2, new SqliteSymbolLookup(_store).FindByTypeAndMethod(type, "ProcessAsync").Count);

    [Fact]
    public void FindByTypeAndMethod_WrongNamespace_FindsNothing() =>
        Assert.Empty(new SqliteSymbolLookup(_store).FindByTypeAndMethod("Other.RefundProcessor", "ProcessAsync"));

    [Fact]
    public void FindByLiterals_RanksByPartsMatched_AndReturnsLiteralLine()
    {
        var hits = new SqliteSymbolLookup(_store).FindByLiterals(["Refund request initiated for", "transCookie="]);

        Assert.Equal(28, hits[0].Line);
        Assert.Equal(2, hits[0].PartsMatched);
        Assert.Equal("ProcessAsync", hits[0].Symbol.Name);
    }

    [Fact]
    public void FindByLiterals_LikeWildcardsAreLiteral()
    {
        var lookup = new SqliteSymbolLookup(_store);

        Assert.Equal(30, Assert.Single(lookup.FindByLiterals(["100%_done"])).Line);
        Assert.Empty(lookup.FindByLiterals(["1000done"]));
    }

    [Fact]
    public void FindType_ByFullName()
    {
        var lookup = new SqliteSymbolLookup(_store);

        Assert.Equal("RefundProcessor", lookup.FindType("Payments.RefundProcessor")?.Name);
        Assert.Null(lookup.FindType("RefundProcessor"));
    }

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private void Method(string id, string name, int start, int end) =>
        _store.UpsertSymbol(new CodeSymbol(id, CodeSymbolKind.Method, name, "Payments.RefundProcessor",
            "src/Payments/RefundProcessor.cs", start, end, $"Task<RefundResult> {name}()"));
}
