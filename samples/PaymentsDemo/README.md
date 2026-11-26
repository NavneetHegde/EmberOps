# Payments

Refund processing for the payments platform.

* `src/Payments` – refund workflow, transaction lookup, connector client
* `src/Payments.Api` – HTTP API (`POST /refunds`)
* `tests/Payments.Tests` – unit tests

```
dotnet test PaymentsDemo.slnx
dotnet run --project src/Payments.Api
```
