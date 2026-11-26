namespace EmberOps.Core.Investigation;

/// <summary>What kind of source a finding cites. Matches the report schema's <c>kind</c> field.</summary>
public enum FindingKind
{
    Log,
    Code,
    Developer,
    Command,
}

/// <summary>
/// One cited piece of evidence in the final report. Every claim in the report is a finding,
/// and the citation validator checks each <see cref="Ref"/> exists before rendering.
/// </summary>
/// <param name="Ref">
/// What is cited: a log line (<c>E-002:L118</c>), a code range (<c>src/Payments/TransactionLookup.cs:88-104</c>)
/// or a whole evidence item (<c>E-009</c>).
/// </param>
/// <param name="Kind">What kind of source <see cref="Ref"/> points at.</param>
/// <param name="Text">What this evidence shows, in one sentence.</param>
public sealed record Finding(
    string Ref,
    FindingKind Kind,
    string Text);
