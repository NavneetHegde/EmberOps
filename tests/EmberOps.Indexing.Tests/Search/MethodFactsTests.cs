using EmberOps.Indexing.Search;

namespace EmberOps.Indexing.Tests.Search;

public sealed class MethodFactsTests
{
    [Fact]
    public void UnusedParameters_ListsParametersTheBodyNeverReads()
    {
        const string source = """
            public Task<Transaction?> FindAsync(string orderId, string transCookie, CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(store.All.FirstOrDefault(t => t.OrderId == orderId));
            }
            """;

        Assert.Equal(["transCookie"], MethodFacts.UnusedParameters(source));
    }

    [Theory]
    [InlineData("public int Add(int a, int b) => a + b;")]
    [InlineData("Task<int> FindAsync(string id);")] // interface member: no body, nothing to report
    [InlineData("public void Broken(int a) { if (")] // doesn't parse: no guess
    [InlineData("public void Discard(int _) { }")]
    public void UnusedParameters_ReportsNothingWhenThereIsNothingToSay(string source) =>
        Assert.Empty(MethodFacts.UnusedParameters(source));

    [Theory]
    [InlineData("tests/Payments.Tests/RefundProcessorTests.cs", true)]
    [InlineData("src/Payments.Tests/X.cs", true)]
    [InlineData("test/Foo.cs", true)]
    [InlineData("src/Payments/RefundProcessor.cs", false)]
    [InlineData("src/Payments/Contest.cs", false)]
    public void IsTestFile(string path, bool expected) => Assert.Equal(expected, MethodFacts.IsTestFile(path));
}
