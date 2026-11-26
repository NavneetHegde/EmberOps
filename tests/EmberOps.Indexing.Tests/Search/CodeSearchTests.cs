using EmberOps.Core.Code;
using EmberOps.Indexing.Search;
using EmberOps.Indexing.Store;

namespace EmberOps.Indexing.Tests.Search;

public sealed class CodeSearchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("emberops-index-").FullName;
    private readonly IndexStore _store;

    public CodeSearchTests()
    {
        _store = IndexStore.Open(Path.Combine(_dir, "index.db"));

        using var run = _store.BeginRun();
        _store.UpsertFile(new FileRow("src/A.cs", "Payments", null, "now"));
        Add("M:Payments.TransactionLookup.FindAsync", "FindAsync", "TransactionLookup", "FindAsync find async TransactionLookup transaction lookup", body: "return store.Find(orderId);");
        Add("M:Payments.RefundProcessor.ProcessAsync", "ProcessAsync", "RefundProcessor", "ProcessAsync process async RefundProcessor refund processor", body: "await lookup.FindAsync(orderId); // transaction");
        run.Commit();
    }

    [Fact]
    public void Search_SplitWords_RanksTheNameMatchFirst()
    {
        var hits = new CodeSearch(_store).Search("transaction lookup");

        Assert.Equal("M:Payments.TransactionLookup.FindAsync", hits[0].Symbol.Id);
        Assert.Equal(CodeSymbolKind.Method, hits[0].Symbol.Kind);
    }

    [Fact]
    public void Search_NoRowHasEveryWord_FallsBackToAnyWord()
    {
        var hits = new CodeSearch(_store).Search("refund nonexistentword");

        Assert.Equal("M:Payments.RefundProcessor.ProcessAsync", Assert.Single(hits).Symbol.Id);
    }

    [Theory]
    [InlineData("order-id")]
    [InlineData("Payments:Mode")]
    [InlineData("find*")]
    [InlineData("\"unbalanced")]
    [InlineData("NOT AND OR")]
    [InlineData("-")]
    public void Search_OperatorCharacters_DoNotThrow(string query) =>
        _ = new CodeSearch(_store).Search(query);

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private void Add(string id, string name, string type, string nameField, string body)
    {
        _store.UpsertSymbol(new CodeSymbol(id, CodeSymbolKind.Method, name, $"Payments.{type}", "src/A.cs", 1, 3, $"Payments.{type}.{name}()"));
        _store.AddFts(new FtsRow(id, nameField, $"Payments.{type}.{name}()", body, Literals: string.Empty));
    }
}
