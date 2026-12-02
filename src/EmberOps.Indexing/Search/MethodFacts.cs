using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EmberOps.Indexing.Search;

/// <summary>
/// Cheap, syntax-only facts about one method's source that are easy for a reader to miss, such as a parameter the
/// body never uses. <c>get_method</c> shows them under the source.
/// </summary>
public static class MethodFacts
{
    /// <summary>
    /// Parameters the body never mentions, in declaration order. Empty when the text isn't one method with a body
    /// (an interface or abstract member, or text that doesn't parse), so a wrong guess is never reported.
    /// </summary>
    public static IReadOnlyList<string> UnusedParameters(string methodSource)
    {
        if (SyntaxFactory.ParseMemberDeclaration(methodSource) is not BaseMethodDeclarationSyntax method)
        {
            return [];
        }

        SyntaxNode? body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
        if (body is null || method.ContainsDiagnostics)
        {
            return [];
        }

        var used = body.DescendantNodesAndSelf()
            .OfType<IdentifierNameSyntax>()
            .Select(i => i.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);

        return method.ParameterList.Parameters
            .Select(p => p.Identifier.ValueText)
            .Where(name => name.Length > 0 && name != "_" && !used.Contains(name))
            .ToList();
    }

    /// <summary>True for a file in a test project: a <c>test</c>/<c>tests</c> folder, or a folder or file ending in <c>Tests</c>.</summary>
    public static bool IsTestFile(string repoRelativePath)
    {
        var segments = repoRelativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        // Folders as they are (Payments.Tests), the file without its extension (RefundProcessorTests).
        var names = segments[..^1].Append(Path.GetFileNameWithoutExtension(segments[^1]));
        return names.Any(s =>
            s.Equals("test", StringComparison.OrdinalIgnoreCase)
            || s.Equals("tests", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("Tests", StringComparison.Ordinal)
            || s.EndsWith(".Test", StringComparison.Ordinal));
    }
}
