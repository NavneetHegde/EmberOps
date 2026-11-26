using Payments;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<PaymentsOptions>(builder.Configuration.GetSection(PaymentsOptions.SectionName));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ => new InMemoryTransactionStore());
builder.Services.AddSingleton<ITransactionLookup, TransactionLookup>();
builder.Services.AddSingleton<IPaymentConnector, FakePaymentConnector>();
builder.Services.AddSingleton<DuplicatePaymentGuard>();
builder.Services.AddSingleton<RetryPolicy>();
builder.Services.AddSingleton<RefundProcessor>();

var app = builder.Build();

app.MapPost("/refunds", async (RefundRequest request, RefundProcessor processor, CancellationToken ct) =>
    Results.Ok(await processor.ProcessAsync(request, ct)));

app.Run();
