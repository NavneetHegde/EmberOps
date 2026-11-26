using EmberOps.Core.Code;
using EmberOps.Indexing.Extraction;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace EmberOps.Indexing.Tests.Extraction;

public class SymbolExtractorTests
{
    // Line numbers matter in these tests: line 1 is "namespace Payments;".
    private const string Source = """
        namespace Payments;

        public interface ILookup { void Find(string id); }

        public sealed class RefundProcessor : ILookup
        {
            public void Find(string id) { }

            public void Process(string orderId)
            {
                Find(orderId);
                Log("Refund operation skipped for {OrderId}", orderId);
                var message = $"Refund {orderId} done";
            }

            public void Process(string orderId, int attempt) { }

            private static void Log(string template, object arg) { }
        }

        public class RefundTests
        {
            [Xunit.Fact]
            public void Refund_IsSkipped() { }
        }
        """;

    [Fact]
    public void SyntaxOnly_FindsMethodsLineRangesAndLiterals()
    {
        var tree = CSharpSyntaxTree.ParseText(Source, path: "RefundProcessor.cs");

        var result = new SymbolExtractor().Extract(tree, model: null, "src/RefundProcessor.cs");

        var process = Assert.Single(result.Symbols, s => s.Id == "M:Payments.RefundProcessor.Process/1");
        Assert.Equal(CodeSymbolKind.Method, process.Kind);
        Assert.Equal("Payments.RefundProcessor", process.ContainingType);
        Assert.Equal("src/RefundProcessor.cs", process.File);
        Assert.Equal((9, 14), (process.StartLine, process.EndLine));

        // Overloads get distinct IDs from the parameter count.
        Assert.Contains(result.Symbols, s => s.Id == "M:Payments.RefundProcessor.Process/2");

        // The log template is a plain literal; the interpolated string contributes its text parts.
        Assert.Contains(result.Literals, l => l.SymbolId == process.Id && l.Text == "Refund operation skipped for {OrderId}" && l.Line == 12);
        Assert.Contains(result.Literals, l => l.SymbolId == process.Id && l.Text == "Refund ");

        Assert.Contains(result.Symbols, s => s.Id == "T:Payments.RefundProcessor" && s.Kind == CodeSymbolKind.Type);
        Assert.Equal(CodeSymbolKind.Test, Assert.Single(result.Symbols, s => s.Name == "Refund_IsSkipped").Kind);

        // No semantic model, so nothing that needs resolved symbols.
        Assert.Empty(result.Calls);
        Assert.Empty(result.Implements);
    }

    [Fact]
    public void Semantic_RecordsCallEdgesAndImplementsWithDocCommentIds()
    {
        var tree = CSharpSyntaxTree.ParseText(Source, path: "RefundProcessor.cs");
        var compilation = CSharpCompilation.Create(
            "Test",
            [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var result = new SymbolExtractor().Extract(tree, compilation.GetSemanticModel(tree), "src/RefundProcessor.cs");

        const string process = "M:Payments.RefundProcessor.Process(System.String)";
        Assert.Contains(result.Symbols, s => s.Id == process);
        Assert.Contains(result.Calls, c => c.Caller == process && c.Callee == "M:Payments.RefundProcessor.Find(System.String)");
        Assert.Contains(result.Calls, c => c.Caller == process && c.Callee == "M:Payments.RefundProcessor.Log(System.String,System.Object)");
        Assert.Contains(result.Implements, e => e.Type == "T:Payments.RefundProcessor" && e.Interface == "T:Payments.ILookup");
    }
}
