using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EmberOps.Indexing.Extraction;

/// <summary>Names built from syntax alone, for syntax-only mode where there is no <c>ISymbol</c>.</summary>
internal static class SyntaxNames
{
    /// <summary><c>Payments.TransactionLookup</c>; nested types joined with dots.</summary>
    public static string QualifiedTypeName(BaseTypeDeclarationSyntax type) => Qualify(type, withArity: false);

    /// <summary>
    /// Like <see cref="QualifiedTypeName"/>, but generic types carry their arity the way documentation IDs do:
    /// <c>Payments.Cache`1</c>. Keeps syntax-only type IDs shaped like semantic ones.
    /// </summary>
    public static string QualifiedTypeId(BaseTypeDeclarationSyntax type) => Qualify(type, withArity: true);

    public static string TypeKeyword(BaseTypeDeclarationSyntax type) => type switch
    {
        RecordDeclarationSyntax r when r.ClassOrStructKeyword.ValueText is { Length: > 0 } k => $"record {k}",
        TypeDeclarationSyntax t => t.Keyword.ValueText,
        EnumDeclarationSyntax => "enum",
        _ => "type",
    };

    /// <summary>The name a person would use: <c>FindAsync</c>, the type name for a constructor, <c>operator +</c>.</summary>
    public static string MethodName(BaseMethodDeclarationSyntax method) => method switch
    {
        MethodDeclarationSyntax m => m.Identifier.ValueText,
        ConstructorDeclarationSyntax c => c.Identifier.ValueText,
        DestructorDeclarationSyntax d => $"~{d.Identifier.ValueText}",
        OperatorDeclarationSyntax o => $"operator {o.OperatorToken.ValueText}",
        ConversionOperatorDeclarationSyntax c => $"{c.ImplicitOrExplicitKeyword.ValueText} operator {c.Type}",
        _ => method.Kind().ToString(),
    };

    /// <summary>The member name used inside a syntax-only ID, following doc-ID conventions where it matters.</summary>
    public static string MethodIdName(BaseMethodDeclarationSyntax method) => method switch
    {
        ConstructorDeclarationSyntax c when c.Modifiers.Any(m => m.ValueText == "static") => "#cctor",
        ConstructorDeclarationSyntax => "#ctor",
        DestructorDeclarationSyntax => "Finalize",
        _ => MethodName(method).Replace(" ", string.Empty),
    };

    /// <summary><c>[Xunit.FactAttribute]</c> → <c>Fact</c>.</summary>
    public static string AttributeName(AttributeSyntax attribute)
    {
        var name = attribute.Name switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
            SimpleNameSyntax s => s.Identifier.ValueText,
            _ => attribute.Name.ToString(),
        };

        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
    }

    private static string Qualify(BaseTypeDeclarationSyntax type, bool withArity)
    {
        var parts = new List<string>();
        for (var node = type.Parent; node is not null; node = node.Parent)
        {
            if (node is BaseNamespaceDeclarationSyntax ns)
            {
                parts.Add(ns.Name.ToString());
            }
        }

        parts.Reverse();

        var types = new List<string>();
        for (BaseTypeDeclarationSyntax? t = type; t is not null; t = t.Parent as BaseTypeDeclarationSyntax)
        {
            var arity = (t as TypeDeclarationSyntax)?.TypeParameterList?.Parameters.Count ?? 0;
            types.Add(withArity && arity > 0 ? $"{t.Identifier.ValueText}`{arity}" : t.Identifier.ValueText);
        }

        types.Reverse();
        parts.AddRange(types);
        return string.Join('.', parts);
    }
}
