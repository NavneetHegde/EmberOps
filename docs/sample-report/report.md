# Investigation report: ticket 12345

**Status:** Likely cause

New refund (transCookie ab12) was marked Completed but never sent to the provider. Timeline shows lookup returned Sale 7781, ProcessAsync skipped the connector call, then CompleteAsync still marked it completed. The lookup ignores transCookie and returns any Approved transaction for the order, so a prior approved sale is misinterpreted by ProcessAsync as an already-approved refund. Fixing the lookup to filter by transCookie makes the prior-sale case return no match, so the refund is sent, while the same-cookie approved-refund case still returns a match and is not resent.

## Root cause

TransactionLookup.FindAsync ignores transCookie (src/Payments/TransactionLookup.cs:11-14) and returns any Approved transaction (the Sale 7781), so ProcessAsync misinterprets a prior sale as a duplicate refund.

Confidence: **85 %**

## Evidence

| Ref | Kind | Finding |
| --- | ---- | ------- |
| `E-002:L2700` | log | Refund request initiated for ORD-48213 transCookie=ab12 via RefundProcessor.ProcessAsync src/Payments/RefundProcessor.cs:28 |
| `E-002:L2702` | log | Connector lookup returned Sale 7781 via TransactionLookup.FindAsync src/Payments/TransactionLookup.cs:22 |
| `E-002:L2703` | log | Refund operation skipped for ORD-48213 via RefundProcessor.ProcessAsync src/Payments/RefundProcessor.cs:40 |
| `E-002:L2704` | log | Transaction 7852 marked completed via RefundProcessor.CompleteAsync src/Payments/RefundProcessor.cs:55 despite skip |
| `src/Payments/TransactionLookup.cs:11-14` | code | FindAsync filters only OrderId and Status==Approved, transCookie unused parameter |
| `src/Payments/RefundProcessor.cs:38-45` | code | ProcessAsync skips connector.RefundAsync when lookup returns Approved, otherwise sends |
| `src/Payments/RefundProcessor.cs:47-55` | code | ProcessAsync unconditionally calls CompleteAsync which sets Status.Completed |
| `tests/Payments.Tests/RefundProcessorTests.cs:37-45` | code | Refund_WhenTheSameRefundWasAlreadyApproved_IsNotSentAgain: prior Refund ab12 Approved must not be resent |
| `tests/Payments.Tests/RefundProcessorTests.cs:47-58` | code | Refund_WhenLookupReturnsPriorSale_DoesNotMarkCompleted: prior Sale aa01 Approved must still send refund ab12 to connector |

## Files to change

- `src/Payments/TransactionLookup.cs` `TransactionLookup.FindAsync`: Filter lookup by transCookie as well as OrderId and Status==Approved, so only a prior transaction with the same cookie is returned.

## Proposed patch

```diff
--- a/src/Payments/TransactionLookup.cs
+++ b/src/Payments/TransactionLookup.cs
@@ -11,7 +11,7 @@
         ct.ThrowIfCancellationRequested();
 
         var match = store.All
-            .Where(t => t.OrderId == orderId && t.Status == Status.Approved)
+            .Where(t => t.OrderId == orderId && t.TransCookie == transCookie && t.Status == Status.Approved)
             .OrderByDescending(t => t.CreatedAt)
             .FirstOrDefault();
```

## Tests to add

- `Refund_WhenLookupReturnsPriorSale_DoesNotMarkCompleted (tests/Payments.Tests/RefundProcessorTests.cs:47-58) must pass after fix: prior Sale aa01 Approved, refund ab12 is sent to connector`
- `Refund_WhenTheSameRefundWasAlreadyApproved_IsNotSentAgain (tests/Payments.Tests/RefundProcessorTests.cs:37-45) must still pass: prior Refund ab12 Approved is not resent`

## Still unknown

- Exact stored transCookie for Sale 7781 in production (test analogue is aa01 at tests/Payments.Tests/RefundProcessorTests.cs:52); assumed different from ab12 per ticket repro of a new transCookie
- No command output from running the test suite was obtained

## Rejected hypotheses

- ProcessAsync condition at src/Payments/RefundProcessor.cs:38 is inverted as the root cause *Why rejected:* Fixing lookup to filter by transCookie alone keeps ProcessAsync passing all listed tests (tests/Payments.Tests/RefundProcessorTests.cs:37-45 and tests/Payments.Tests/RefundProcessorTests.cs:47-58); ProcessAsync behaves as written on the wrong input from the lookup, so it is a symptom not the producer.
- CompleteAsync unconditionally marking Completed is the root cause *Why rejected:* CompleteAsync after a real send is intended (tests/Payments.Tests/RefundProcessorTests.cs:28-35 asserts Completed after send); it masks the skip in E-002:L2704 but does not produce the bad Sale 7781 value in E-002:L2702.

## Appendix

Case `20261201-200128-ab9dd5`: 8 steps, 43,977 input and 5,522 output tokens, cost $0.0072.

1. get_timeline T1: 9 events
1. get_method RefundProcessor.ProcessAsync: src/Payments/RefundProcessor.cs:15-49; get_method RefundProcessor.CompleteAsync: src/Payments/RefundProcessor.cs:51-57; get_method TransactionLookup.FindAsync: src/Payments/TransactionLookup.cs:7-26
1. update_hypotheses: 3, top H3 0.60
1. search_code "Refund_WhenLookupReturnsPriorSale": no hits; search_code "TransactionType": 6 hits, top RefundProcessorTests.AddTransaction
1. get_method RefundProcessorTests.Refund_WhenLookupReturnsPriorSale_DoesNotMarkCompleted: tests/Payments.Tests/RefundProcessorTests.cs:47-58; get_method RefundProcessorTests.Refund_WhenTheSameRefundWasAlreadyApproved_IsNotSentAgain: tests/Payments.Tests/RefundProcessorTests.cs:37-45; get_method RefundProcessorTests.Refund_WithNoPriorTransactions_IsSentToTheConnector: tests/Payments.Tests/RefundProcessorTests.cs:28-35
1. get_method DuplicatePaymentGuard.IsDuplicate: src/Payments/DuplicatePaymentGuard.cs:18-41
1. update_hypotheses: 3, top H2 0.85
1. finish_investigation: likely_cause

---

*Findings must be verified against the actual source code and logs.*
