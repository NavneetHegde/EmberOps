namespace EmberOps.Core.Investigation;

/// <summary>Where a hypothesis stands.</summary>
public enum HypothesisStatus
{
    Open,
    Confirmed,
    Rejected,
}

/// <summary>
/// One candidate explanation the agent is tracking. The agent keeps 1–4 of these and
/// updates them with <c>update_hypotheses</c> as evidence arrives.
/// </summary>
/// <param name="Id">Short ID the agent uses to refer to it, e.g. <c>H1</c>.</param>
/// <param name="Statement">The explanation, in one sentence.</param>
/// <param name="Confidence">0 to 1. The agent may finish once one hypothesis reaches 0.8 with code and log support.</param>
/// <param name="Supporting">Citations that support it: <c>E-002:L118</c>, <c>src/x.cs:88-104</c>, <c>E-009</c>.</param>
/// <param name="Contradicting">Citations that argue against it.</param>
/// <param name="Status">Open, confirmed or rejected.</param>
public sealed record Hypothesis(
    string Id,
    string Statement,
    double Confidence,
    IReadOnlyList<string> Supporting,
    IReadOnlyList<string> Contradicting,
    HypothesisStatus Status);
