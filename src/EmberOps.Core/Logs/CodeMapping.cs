using EmberOps.Core.Code;

namespace EmberOps.Core.Logs;

/// <summary>How a log event was mapped to code. Tells the agent how far to trust the mapping.</summary>
public enum CodeMatchKind
{
    /// <summary>A stack frame named the type and method. Strongest: the runtime said so.</summary>
    Frame,

    /// <summary>The message matched a string literal in the code. Strong when the whole template matches.</summary>
    Literal,

    /// <summary>The logger name equals a type name. Weakest: only the class is known, not the method.</summary>
    Logger,
}

/// <summary>The code location that most likely emitted a log event.</summary>
/// <param name="Symbol">The matched method (or type, for <see cref="CodeMatchKind.Logger"/>).</param>
/// <param name="Line">Line to cite: the frame's line, the literal's line, or the symbol's first line.</param>
/// <param name="Kind">How the match was found.</param>
/// <param name="Detail">What matched: the frame, the literal text or the logger name.</param>
public sealed record CodeMapping(CodeSymbol Symbol, int Line, CodeMatchKind Kind, string Detail)
{
    /// <summary>Citation form: <c>src/Payments/RefundProcessor.cs:40</c>.</summary>
    public string Location => $"{Symbol.File}:{Line}";

    /// <summary>Short display name: <c>RefundProcessor.ProcessAsync</c>, or just <c>RefundProcessor</c> for a type.</summary>
    public string ShortName
    {
        get
        {
            if (Symbol.Kind == CodeSymbolKind.Type || Symbol.ContainingType is null)
            {
                return Symbol.Name;
            }

            var type = Symbol.ContainingType;
            var dot = type.LastIndexOf('.');
            return $"{(dot < 0 ? type : type[(dot + 1)..])}.{Symbol.Name}";
        }
    }
}
