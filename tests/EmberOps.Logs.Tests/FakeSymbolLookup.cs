using EmberOps.Core.Code;

namespace EmberOps.Logs.Tests;

/// <summary>
/// In-memory <see cref="ISymbolLookup"/> holding the PaymentsDemo symbols and log literals the tests need,
/// with the same files and lines as the real sample.
/// </summary>
internal sealed class FakeSymbolLookup : ISymbolLookup
{
    private readonly List<CodeSymbol> _symbols = [];
    private readonly List<(string SymbolId, string Text, int Line)> _literals = [];

    public static FakeSymbolLookup PaymentsDemo()
    {
        var f = new FakeSymbolLookup();
        f.Type("Payments.RefundProcessor", "src/Payments/RefundProcessor.cs", 6, 58);
        f.Method("Payments.RefundProcessor", "ProcessAsync", "src/Payments/RefundProcessor.cs", 15, 49,
            ("Refund request initiated for {OrderId} transCookie={TransCookie}", 28),
            ("Refund operation skipped for {OrderId}", 40));
        f.Method("Payments.RefundProcessor", "CompleteAsync", "src/Payments/RefundProcessor.cs", 51, 57,
            ("Transaction {TransactionId} marked completed", 55));
        f.Method("Payments.TransactionLookup", "FindAsync", "src/Payments/TransactionLookup.cs", 7, 26,
            ("Connector lookup found no approved transaction for {OrderId}", 18),
            ("Connector lookup returned {TransactionType} {TransactionId}", 22));
        f.Method("Payments.RetryPolicy", "ExecuteAsync", "src/Payments/RetryPolicy.cs", 11, 30,
            ("Connector call failed, retry {Attempt} of {MaxAttempts} in {DelayMs}ms", 25));
        f.Method("Payments.FakePaymentConnector", "RefundAsync", "src/Payments/IPaymentConnector.cs", 20, 27,
            ("Connector refund sent for {OrderId} transCookie={TransCookie} amount={Amount}", 24));
        return f;
    }

    public void Type(string fullName, string file, int start, int end) =>
        _symbols.Add(new CodeSymbol($"T:{fullName}", CodeSymbolKind.Type, fullName[(fullName.LastIndexOf('.') + 1)..], null, file, start, end, fullName));

    public void Method(string type, string name, string file, int start, int end, params (string Text, int Line)[] literals)
    {
        var id = $"M:{type}.{name}@{start}";
        _symbols.Add(new CodeSymbol(id, CodeSymbolKind.Method, name, type, file, start, end, $"{type}.{name}()"));
        foreach (var (text, line) in literals)
        {
            _literals.Add((id, text, line));
        }
    }

    public IReadOnlyList<CodeSymbol> FindByTypeAndMethod(string type, string method) =>
        _symbols.Where(s => s.Kind == CodeSymbolKind.Method && s.Name == method
                && (s.ContainingType == type || (!type.Contains('.') && s.ContainingType?.EndsWith("." + type) == true)))
            .ToList();

    public CodeSymbol? FindType(string type) => _symbols.FirstOrDefault(s => s.Id == "T:" + type);

    public IReadOnlyList<LiteralMatch> FindByLiterals(IReadOnlyList<string> fixedParts) =>
        _literals
            .Select(l => (l, Matched: fixedParts.Count(p => l.Text.Contains(p, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Matched > 0)
            .OrderByDescending(x => x.Matched)
            .Select(x => new LiteralMatch(_symbols.Single(s => s.Id == x.l.SymbolId), x.l.Text, x.l.Line, x.Matched))
            .ToList();
}
