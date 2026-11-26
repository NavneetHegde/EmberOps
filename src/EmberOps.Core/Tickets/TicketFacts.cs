namespace EmberOps.Core.Tickets;

/// <summary>
/// The structured facts pulled out of a support ticket. The agent sees these on every step,
/// so they stay short: the full ticket text is kept as an evidence item.
/// </summary>
/// <param name="TicketId">The ticket's own ID, e.g. <c>12345</c>.</param>
/// <param name="Symptom">What the customer reports, in one or two sentences.</param>
/// <param name="Expected">What should have happened, if the ticket says.</param>
/// <param name="Actual">What did happen, if the ticket says.</param>
/// <param name="ReproSteps">Steps to reproduce, in order. Empty if none were given.</param>
/// <param name="Ids">
/// Identifiers found in the ticket, keyed by kind (<c>transCookie</c>, <c>orderId</c>, ...).
/// These seed log correlation on Day 3.
/// </param>
public sealed record TicketFacts(
    string TicketId,
    string Symptom,
    string? Expected,
    string? Actual,
    IReadOnlyList<string> ReproSteps,
    IReadOnlyDictionary<string, string> Ids);
