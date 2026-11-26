using EmberOps.Indexing.Search;

namespace EmberOps.Indexing.Tests.Search;

public class NameSplitterTests
{
    [Theory]
    [InlineData("TransactionLookup", "transaction lookup")]   // plain PascalCase
    [InlineData("findAsync", "find async")]                   // camelCase
    [InlineData("HTTPClient", "http client")]                 // acronym followed by a word
    [InlineData("ParseHTTP", "parse http")]                   // acronym at the end
    [InlineData("ITransactionLookup", "i transaction lookup")] // interface prefix is a one-letter acronym
    [InlineData("Sha256Hash", "sha 256 hash")]                // digits
    [InlineData("Utf8", "utf 8")]
    [InlineData("order_id", "order id")]                      // separators
    [InlineData("Lookup", "lookup")]                          // single word
    [InlineData("", "")]
    public void Split_ProducesLowerCaseWords(string name, string expected) =>
        Assert.Equal(expected, NameSplitter.Split(name));
}
