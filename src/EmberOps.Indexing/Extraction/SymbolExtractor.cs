using EmberOps.Core.Code;
using EmberOps.Indexing.Search;
using EmberOps.Indexing.Store;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EmberOps.Indexing.Extraction;

/// <summary>Everything extracted from one file, ready to write to the <see cref="IndexStore"/>.</summary>
public sealed class ExtractionResult
{
    public List<CodeSymbol> Symbols { get; } = [];
    public List<CallEdge> Calls { get; } = [];
    public List<ImplementsEdge> Implements { get; } = [];
    public List<LiteralRow> Literals { get; } = [];
    public List<FtsRow> Fts { get; } = [];
}

/// <summary>
/// Turns a syntax tree (plus its semantic model, when there is one) into index rows:
/// types, methods, test methods, call edges, implements edges and string literals.
/// </summary>
/// <remarks>
/// Use one instance per index run: it remembers the IDs it has handed out, so a partial type declared
/// in two files is stored once, and syntax-only overloads with the same parameter count stay distinct.
/// </remarks>
public sealed class SymbolExtractor
{
    private static readonly HashSet<string> TestAttributes = new(StringComparer.Ordinal)
    {
        "Fact", "Theory", "Test", "TestMethod",
    };

    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

    /// <param name="model">Null in syntax-only mode: no call edges, no implements edges, IDs built from names.</param>
    /// <param name="relativePath">The file's path relative to the repo root, as stored in <c>symbols.file</c>.</param>
    public ExtractionResult Extract(SyntaxTree tree, SemanticModel? model, string relativePath, CancellationToken ct = default)
    {
        var result = new ExtractionResult();
        var root = tree.GetRoot(ct);

        foreach (var type in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            ExtractType(type, model, relativePath, result, ct);
        }

        foreach (var method in root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
        {
            ExtractMethod(method, model, relativePath, result, ct);
        }

        return result;
    }

    private void ExtractType(BaseTypeDeclarationSyntax type, SemanticModel? model, string file, ExtractionResult result, CancellationToken ct)
    {
        var symbol = model?.GetDeclaredSymbol(type, ct);
        var qualifiedName = symbol?.ToDisplayString() ?? SyntaxNames.QualifiedTypeName(type);
        var id = symbol?.GetDocumentationCommentId() ?? $"T:{SyntaxNames.QualifiedTypeId(type)}";

        // A partial type is one symbol declared in several places; keep the first declaration.
        if (!_ids.Add(id))
        {
            return;
        }

        var name = type.Identifier.ValueText;
        var containingType = type.Parent is BaseTypeDeclarationSyntax outer
            ? model?.GetDeclaredSymbol(outer, ct)?.ToDisplayString() ?? SyntaxNames.QualifiedTypeName(outer)
            : null;
        var signature = $"{SyntaxNames.TypeKeyword(type)} {qualifiedName}{(type.BaseList is null ? "" : " " + type.BaseList)}";
        var (start, end) = Lines(type);

        // No FTS row for types: their short name field outranks the methods (bm25 favours short fields),
        // and search should land on code that runs. Every method row carries its type's name instead.
        result.Symbols.Add(new CodeSymbol(id, CodeSymbolKind.Type, name, containingType, file, start, end, Normalize(signature)));

        if (symbol is not null)
        {
            // Only the repo's own interfaces: the point is jumping from ITransactionLookup to TransactionLookup,
            // not recording that every enum implements IComparable.
            foreach (var iface in symbol.AllInterfaces.Where(i => i.Locations.Any(l => l.IsInSource)))
            {
                if (iface.OriginalDefinition.GetDocumentationCommentId() is { } ifaceId)
                {
                    result.Implements.Add(new ImplementsEdge(id, ifaceId));
                }
            }
        }
    }

    private void ExtractMethod(BaseMethodDeclarationSyntax method, SemanticModel? model, string file, ExtractionResult result, CancellationToken ct)
    {
        if (method.Parent is not BaseTypeDeclarationSyntax declaringType)
        {
            return; // Only happens in code that doesn't parse.
        }

        var symbol = model?.GetDeclaredSymbol(method, ct);
        var name = SyntaxNames.MethodName(method);
        var typeName = symbol?.ContainingType.ToDisplayString() ?? SyntaxNames.QualifiedTypeName(declaringType);
        var (start, end) = Lines(method);

        string id;
        if (symbol?.GetDocumentationCommentId() is { } docId)
        {
            id = docId;
            if (!_ids.Add(id))
            {
                return; // The other half of a partial method.
            }
        }
        else
        {
            // Syntax-only: no parameter types, so the parameter count tells overloads apart.
            // Two overloads with the same count still collide; the start line breaks the tie.
            id = $"M:{SyntaxNames.QualifiedTypeId(declaringType)}.{SyntaxNames.MethodIdName(method)}/{method.ParameterList.Parameters.Count}";
            if (!_ids.Add(id))
            {
                id = $"{id}@{start}";
                _ids.Add(id);
            }
        }

        var signature = Normalize(symbol?.ToDisplayString() ?? $"{typeName}.{name}{method.ParameterList}");
        var kind = IsTest(method) ? CodeSymbolKind.Test : CodeSymbolKind.Method;
        result.Symbols.Add(new CodeSymbol(id, kind, name, typeName, file, start, end, signature));

        if (model is not null)
        {
            AddCalls(method, model, id, result, ct);
        }

        var literals = Literals(method).ToList();
        foreach (var (text, line) in literals)
        {
            result.Literals.Add(new LiteralRow(id, text, line));
        }

        result.Fts.Add(new FtsRow(
            id,
            NameField(name, declaringType.Identifier.ValueText),
            signature,
            method.ToString(),
            string.Join('\n', literals.Select(l => l.Text))));
    }

    private static void AddCalls(BaseMethodDeclarationSyntax method, SemanticModel model, string callerId, ExtractionResult result, CancellationToken ct)
    {
        foreach (var invocation in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol callee)
            {
                continue; // Unresolved, or ambiguous between overloads.
            }

            // x.Ext() is bound to a "reduced" copy of the extension method; ReducedFrom is the declared one.
            // OriginalDefinition maps List<int>.Add and List<string>.Add to the one List<T>.Add.
            var definition = (callee.ReducedFrom ?? callee).OriginalDefinition;

            // Only edges into this repo's own code: "who calls LogWarning" isn't a question the agent needs
            // the call graph for (the literals table answers it), and local functions have no symbol row.
            if (definition.MethodKind == MethodKind.LocalFunction || !definition.Locations.Any(l => l.IsInSource))
            {
                continue;
            }

            if (definition.GetDocumentationCommentId() is { } calleeId)
            {
                result.Calls.Add(new CallEdge(callerId, calleeId));
            }
        }
    }

    /// <summary>String literals and the text parts of interpolated strings, with their 1-based line.</summary>
    private static IEnumerable<(string Text, int Line)> Literals(SyntaxNode method)
    {
        foreach (var node in method.DescendantNodes())
        {
            var text = node switch
            {
                LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression)
                                              || lit.IsKind(SyntaxKind.Utf8StringLiteralExpression) => lit.Token.ValueText,
                InterpolatedStringTextSyntax part => part.TextToken.ValueText,
                _ => null,
            };

            if (!string.IsNullOrWhiteSpace(text))
            {
                yield return (text, Lines(node).Start);
            }
        }
    }

    private static bool IsTest(BaseMethodDeclarationSyntax method) =>
        method.AttributeLists
            .SelectMany(list => list.Attributes)
            .Select(a => SyntaxNames.AttributeName(a))
            .Any(TestAttributes.Contains);

    /// <summary>
    /// The FTS <c>name</c> column: the original name and its split words, plus the declaring type (both forms)
    /// and <c>Type.Method</c>. Searching "transaction lookup" or "TransactionLookup.FindAsync" then finds the method.
    /// </summary>
    private static string NameField(string name, string typeName) =>
        $"{name} {NameSplitter.Split(name)} {typeName} {NameSplitter.Split(typeName)} {typeName}.{name}";

    private static (int Start, int End) Lines(SyntaxNode node)
    {
        var span = node.SyntaxTree.GetLineSpan(node.Span);
        return (span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1);
    }

    /// <summary>Collapses whitespace runs, so a parameter list split over lines reads as one line.</summary>
    private static string Normalize(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
