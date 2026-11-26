// Generates the demo evidence in ../logs: app.log, errors.log, requests.csv and ticket-12345.md.
//
//   cd samples/PaymentsDemo/tools
//   dotnet run loggen.cs              (writes to ../logs)
//   dotnet run loggen.cs -- <outDir>
//
// The random seed is fixed, so every run writes byte-identical files: tests and recorded agent runs can
// cite line numbers (E-002:L118) and they stay valid.
//
// The four key events use the exact message templates in RefundProcessor and TransactionLookup, so
// EmberOps can map each one back to its log call through the `literals` table.

using System.Globalization;
using System.Text;

const int Seed = 20261120;
const int TargetAppLines = 5000;
const string KeyOrder = "ORD-48213";
const string KeyCookie = "ab12";
const string KeySaleId = "7781";

var outDir = args.Length > 0
    ? args[0]
    : Path.Combine(AppContext.GetData("EntryPointFileDirectoryPath") as string ?? Directory.GetCurrentDirectory(), "..", "logs");
outDir = Path.GetFullPath(outDir);
Directory.CreateDirectory(outDir);

var rng = new Random(Seed);
var start = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);
var end = start.AddHours(1);
var keyStart = new DateTimeOffset(2026, 11, 20, 10, 32, 14, 101, TimeSpan.Zero);

var app = new List<Entry>();      // app.log: events without exceptions
var errors = new List<Entry>();   // errors.log: events with exceptions (a second, filtered Serilog sink)
var requests = new List<Request>();
var requestSeq = 0;
var nextTransactionId = 7782;     // 7781 is the earlier approved SALE for ORD-48213

string NewRequestId() => $"0HNA3K9Q1V7L2:{++requestSeq:X8}";

string NewCookie()
{
    string cookie;
    do
    {
        cookie = rng.Next(0x1000, 0xFFFF).ToString("x4", CultureInfo.InvariantCulture);
    }
    while (cookie == KeyCookie);
    return cookie;
}

string NewOrder()
{
    string order;
    do
    {
        order = $"ORD-{rng.Next(40000, 60000)}";
    }
    while (order == KeyOrder);
    return order;
}

string Amount() => (rng.Next(500, 25000) / 100m).ToString("0.00", CultureInfo.InvariantCulture);

DateTimeOffset RandomTime() => start.AddMilliseconds(rng.NextDouble() * (end - start).TotalMilliseconds);

// Keeps random noise that carries no IDs out of the key flow's ±2 s window, apart from the few
// background lines added deliberately below. Without this, the demo output would change with the seed.
bool NearKeyFlow(DateTimeOffset t) => t > keyStart.AddSeconds(-2.5) && t < keyStart.AddSeconds(3.5);

void Log(List<Entry> sink, DateTimeOffset t, string level, string message, string sourceContext,
    string? requestId = null, string? exception = null)
{
    var props = new StringBuilder($"{{\"SourceContext\": \"{sourceContext}\"");
    if (requestId is not null)
    {
        props.Append($", \"RequestId\": \"{requestId}\", \"RequestPath\": \"/refunds\"");
    }

    props.Append('}');
    sink.Add(new Entry(t, level, message, props.ToString(), exception));
}

// --- Background noise with no correlation IDs ------------------------------------------------------

for (var t = start; t < end; t = t.AddSeconds(5))
{
    var at = t.AddMilliseconds(rng.Next(0, 40));
    Log(app, at, "INF", $"Health check self completed with status Healthy in {rng.Next(1, 9)}.{rng.Next(0, 9)}ms",
        "Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService");
}

for (var t = start.AddSeconds(3); t < end; t = t.AddSeconds(30))
{
    Log(app, t.AddMilliseconds(rng.Next(0, 200)), "INF", $"Merchant cache refreshed: {rng.Next(38, 45)} merchants",
        "Payments.Caching.MerchantCache");
}

for (var t = start.AddSeconds(7); t < end; t = t.AddSeconds(10))
{
    Log(app, t.AddMilliseconds(rng.Next(0, 100)), "INF", $"Flushed {rng.Next(80, 400)} metrics to collector",
        "Payments.Telemetry.MetricsExporter");
}

// --- Other refunds that work (and a few the duplicate guard blocks) --------------------------------

void RefundFlow(DateTimeOffset t, string order, string cookie, string amount, bool duplicate, bool transientFailure)
{
    var rid = NewRequestId();
    var txn = (nextTransactionId++).ToString(CultureInfo.InvariantCulture);
    var t0 = t;

    Log(app, t, "INF", $"Refund request initiated for {order} transCookie={cookie}", "Payments.RefundProcessor", rid);
    if (duplicate)
    {
        Log(app, t = t.AddMilliseconds(rng.Next(2, 9)), "WRN", $"Duplicate refund blocked for {order} amount={amount}",
            "Payments.DuplicatePaymentGuard", rid);
        requests.Add(new Request(t0, rid, order, cookie, "POST /refunds", 200, (int)(t - t0).TotalMilliseconds + rng.Next(3, 9)));
        return;
    }

    Log(app, t = t.AddMilliseconds(rng.Next(15, 120)), "INF", $"Connector lookup found no approved transaction for {order}",
        "Payments.TransactionLookup", rid);

    if (transientFailure)
    {
        Log(errors, t = t.AddMilliseconds(rng.Next(300, 900)), "WRN", "Connector call failed, retry 1 of 2 in 200ms",
            "Payments.RetryPolicy", rid, TimeoutTrace());
        t = t.AddMilliseconds(200);
    }

    Log(app, t = t.AddMilliseconds(rng.Next(120, 700)), "INF", $"Connector refund sent for {order} transCookie={cookie} amount={amount}",
        "Payments.FakePaymentConnector", rid);
    Log(app, t = t.AddMilliseconds(rng.Next(3, 12)), "INF", $"Transaction {txn} marked completed", "Payments.RefundProcessor", rid);
    requests.Add(new Request(t0, rid, order, cookie, "POST /refunds", 200, (int)(t - t0).TotalMilliseconds + rng.Next(2, 6)));
}

for (var i = 0; i < 70; i++)
{
    DateTimeOffset t;
    do
    {
        t = RandomTime();
    }
    while (NearKeyFlow(t) || t > end.AddSeconds(-5));

    RefundFlow(t, NewOrder(), NewCookie(), Amount(), duplicate: i % 23 == 7, transientFailure: i % 31 == 12);
}

// --- The incident: refund for ORD-48213 with a new transCookie --------------------------------------
// The lookup ignores transCookie, finds the earlier approved SALE 7781, and the refund is skipped
// but still marked completed.

{
    var rid = NewRequestId();
    var refundId = (nextTransactionId++).ToString(CultureInfo.InvariantCulture);
    var t0 = keyStart.AddMilliseconds(-6);

    Log(app, keyStart, "INF", $"Refund request initiated for {KeyOrder} transCookie={KeyCookie}", "Payments.RefundProcessor", rid);
    Log(app, keyStart.AddMilliseconds(919), "INF", $"Connector lookup returned Sale {KeySaleId}", "Payments.TransactionLookup", rid);
    Log(app, keyStart.AddMilliseconds(921), "WRN", $"Refund operation skipped for {KeyOrder}", "Payments.RefundProcessor", rid);
    Log(app, keyStart.AddMilliseconds(929), "INF", $"Transaction {refundId} marked completed", "Payments.RefundProcessor", rid);
    requests.Add(new Request(t0, rid, KeyOrder, KeyCookie, "POST /refunds", 200, 938));

    // Background lines inside the ±2 s window, no IDs: the timeline picks them up by time but they score low.
    Log(app, keyStart.AddMilliseconds(-1350), "INF", "Flushed 212 metrics to collector", "Payments.Telemetry.MetricsExporter");
    Log(app, keyStart.AddMilliseconds(1480), "INF", "Health check self completed with status Healthy in 2.1ms",
        "Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService");
}

// --- Decoy exceptions in errors.log ------------------------------------------------------------------

// 1. Inside the key window, but on a different request: shares no ID with the incident.
{
    var rid = NewRequestId();
    var t = keyStart.AddMilliseconds(1712);
    var order = NewOrder();
    var cookie = NewCookie();
    Log(errors, t, "WRN", "Connector call failed, retry 1 of 2 in 200ms", "Payments.RetryPolicy", rid, TimeoutTrace());
    requests.Add(new Request(t.AddMilliseconds(-640), rid, order, cookie, "POST /refunds", 200, 1180));
}

// 2. An unhandled exception on another request, with old-style async state machine frames.
{
    var rid = NewRequestId();
    var t = new DateTimeOffset(2026, 11, 20, 10, 47, 3, 418, TimeSpan.Zero);
    Log(errors, t, "ERR", "An unhandled exception has occurred while executing the request.",
        "Microsoft.AspNetCore.Diagnostics.DeveloperExceptionPageMiddleware", rid, """
        System.Net.Http.HttpRequestException: Connection refused (connector.sandbox.local:443)
         ---> System.Net.Sockets.SocketException (10061): Connection refused
           at System.Net.Sockets.Socket.AwaitableSocketAsyncEventArgs.ThrowException(SocketError error, CancellationToken cancellationToken)
           at System.Net.Http.HttpConnectionPool.ConnectToTcpHostAsync(String host, Int32 port, HttpRequestMessage initialRequest, Boolean async, CancellationToken cancellationToken)
           --- End of inner exception stack trace ---
           at Payments.FakePaymentConnector.RefundAsync(RefundRequest request, CancellationToken ct) in C:\src\PaymentsDemo\src\Payments\IPaymentConnector.cs:line 22
           at Payments.RetryPolicy.<ExecuteAsync>d__2.MoveNext() in C:\src\PaymentsDemo\src\Payments\RetryPolicy.cs:line 19
        --- End of stack trace from previous location ---
           at Payments.RefundProcessor.<ProcessAsync>d__4.MoveNext() in C:\src\PaymentsDemo\src\Payments\RefundProcessor.cs:line 44
        --- End of stack trace from previous location ---
           at Microsoft.AspNetCore.Http.RequestDelegateFactory.ExecuteTaskResult[T](Task`1 task, HttpContext httpContext)
           at Microsoft.AspNetCore.Diagnostics.DeveloperExceptionPageMiddlewareImpl.Invoke(HttpContext context)
        """);
    requests.Add(new Request(t.AddMilliseconds(-2210), rid, NewOrder(), NewCookie(), "POST /refunds", 500, 2214));
}

// 3. A background job failure with no IDs, far from the incident.
Log(errors, new DateTimeOffset(2026, 11, 20, 10, 5, 12, 77, TimeSpan.Zero), "ERR", "Failed to refresh merchant cache",
    "Payments.Caching.MerchantCache", exception: """
    System.NullReferenceException: Object reference not set to an instance of an object.
       at Payments.Caching.MerchantCache.<>c__DisplayClass6_0.<RefreshAsync>b__0(Merchant m) in C:\src\PaymentsDemo\src\Payments\Caching\MerchantCache.cs:line 58
       at System.Linq.Enumerable.WhereSelectListIterator`2.MoveNext()
       at Payments.Caching.MerchantCache.RefreshAsync(CancellationToken ct) in C:\src\PaymentsDemo\src\Payments\Caching\MerchantCache.cs:line 51
    """);

// 4. A settlement batch that timed out talking to the database.
Log(errors, new DateTimeOffset(2026, 11, 20, 10, 18, 40, 902, TimeSpan.Zero), "ERR", "Settlement batch 311 failed after 30000ms",
    "Payments.Settlement.SettlementJob", exception: """
    System.TimeoutException: The operation has timed out.
       at Payments.Settlement.SettlementJob.ExecuteBatchAsync(Int32 batchId, CancellationToken ct) in C:\src\PaymentsDemo\src\Payments\Settlement\SettlementJob.cs:line 87
       at Payments.Settlement.SettlementJob.ExecuteAsync(CancellationToken stoppingToken) in C:\src\PaymentsDemo\src\Payments\Settlement\SettlementJob.cs:line 42
    """);

// --- Fill app.log up to ~5,000 lines with outbox polling (no IDs) ----------------------------------

while (app.Count < TargetAppLines)
{
    var t = RandomTime();
    if (NearKeyFlow(t))
    {
        continue;
    }

    var count = rng.Next(0, 10) < 8 ? 0 : rng.Next(1, 6);
    Log(app, t, count == 0 ? "DBG" : "INF", $"Outbox dispatcher polled {count} messages", "Payments.Messaging.OutboxDispatcher");
}

// --- Write ------------------------------------------------------------------------------------------

WriteLog(Path.Combine(outDir, "app.log"), app);
WriteLog(Path.Combine(outDir, "errors.log"), errors);

using (var csv = new StreamWriter(Path.Combine(outDir, "requests.csv"), false, new UTF8Encoding(false)) { NewLine = "\n" })
{
    csv.WriteLine("timestamp,requestId,orderId,transCookie,endpoint,status,durationMs");
    foreach (var r in requests.OrderBy(r => r.Time))
    {
        csv.WriteLine(string.Join(',',
            r.Time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            r.RequestId, r.OrderId, r.TransCookie, r.Endpoint,
            r.Status.ToString(CultureInfo.InvariantCulture), r.DurationMs.ToString(CultureInfo.InvariantCulture)));
    }
}

File.WriteAllText(Path.Combine(outDir, "ticket-12345.md"), $"""
    # Ticket #12345: Refund marked successful but never processed

    **Customer:** Northwind Outfitters
    **Contact:** dana.whitfield@northwind-outfitters.example, +1 425 555 0142
    **Priority:** High
    **Reported:** 2026-11-20 11:05 UTC

    Refund transaction is marked successful, but the customer says the refund was never processed.

    The refund for order {KeyOrder} was submitted at about 10:32 UTC on Nov 20. The connector issued a new
    cookie for it (transCookie={KeyCookie}). Our admin screen shows the refund as Completed, but the
    payment provider has no record of it and the customer's card was never credited.

    **Expected:** The refund is sent to the payment provider and the customer is credited.
    **Actual:** The refund is marked Completed, but nothing was sent to the provider.

    ## Steps to reproduce

    1. Take an order with an approved sale.
    2. Submit a refund for it through POST /refunds with the new transCookie.
    3. Check the refund status and the provider's refund list.

    """.ReplaceLineEndings("\n"), new UTF8Encoding(false));

Console.WriteLine($"app.log       {app.Count,5} lines");
Console.WriteLine($"errors.log    {errors.Count,5} events");
Console.WriteLine($"requests.csv  {requests.Count,5} rows");
Console.WriteLine($"Wrote to {outDir}");

static void WriteLog(string path, List<Entry> entries)
{
    using var w = new StreamWriter(path, false, new UTF8Encoding(false)) { NewLine = "\n" };
    foreach (var e in entries.OrderBy(e => e.Time))
    {
        // Serilog: {Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}
        w.WriteLine($"{e.Time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)} [{e.Level}] {e.Message} {e.Props}");
        if (e.Exception is not null)
        {
            w.WriteLine(e.Exception.ReplaceLineEndings("\n"));
        }
    }
}

static string TimeoutTrace() => """
    System.TimeoutException: The connector did not respond within 5000ms.
       at Payments.FakePaymentConnector.RefundAsync(RefundRequest request, CancellationToken ct) in C:\src\PaymentsDemo\src\Payments\IPaymentConnector.cs:line 22
       at Payments.RetryPolicy.ExecuteAsync(Func`1 operation, CancellationToken ct) in C:\src\PaymentsDemo\src\Payments\RetryPolicy.cs:line 19
    """;

record Entry(DateTimeOffset Time, string Level, string Message, string Props, string? Exception);

record Request(DateTimeOffset Time, string RequestId, string OrderId, string TransCookie, string Endpoint, int Status, int DurationMs);
