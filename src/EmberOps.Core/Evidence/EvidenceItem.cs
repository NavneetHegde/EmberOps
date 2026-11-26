namespace EmberOps.Core.Evidence;

/// <summary>Where a piece of evidence came from.</summary>
public enum EvidenceKind
{
    Ticket,
    Log,
    DeveloperAnswer,
    CommandOutput,
    Config,
}

/// <summary>
/// One item in the case file's evidence ledger: an uploaded file, a developer's answer, or captured command output.
/// </summary>
/// <param name="Id">Stable ID used in citations (<c>E-007</c>).</param>
/// <param name="Kind">Where the evidence came from.</param>
/// <param name="Name">Short display name, e.g. <c>app.log</c> or the question that was answered.</param>
/// <param name="Path">Local file holding the full content. Never sent to the model as-is.</param>
/// <param name="AddedAt">When the item entered the case file.</param>
public sealed record EvidenceItem(
    EvidenceId Id,
    EvidenceKind Kind,
    string Name,
    string Path,
    DateTimeOffset AddedAt);
