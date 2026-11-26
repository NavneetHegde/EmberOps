# Ticket #12345: Refund marked successful but never processed

**Customer:** Northwind Outfitters
**Contact:** dana.whitfield@northwind-outfitters.example, +1 425 555 0142
**Priority:** High
**Reported:** 2026-11-20 11:05 UTC

Refund transaction is marked successful, but the customer says the refund was never processed.

The refund for order ORD-48213 was submitted at about 10:32 UTC on Nov 20. The connector issued a new
cookie for it (transCookie=ab12). Our admin screen shows the refund as Completed, but the
payment provider has no record of it and the customer's card was never credited.

**Expected:** The refund is sent to the payment provider and the customer is credited.
**Actual:** The refund is marked Completed, but nothing was sent to the provider.

## Steps to reproduce

1. Take an order with an approved sale.
2. Submit a refund for it through POST /refunds with the new transCookie.
3. Check the refund status and the provider's refund list.
