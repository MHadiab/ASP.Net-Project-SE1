# Ledger operator dashboard

This is a separate Blazor Server dashboard for the existing Ledger API. It is intended for local development and demonstrations; it does not implement operator authentication or authorization and must not be exposed to untrusted users or deployed as a production financial interface.

Start PostgreSQL and the backend as documented in the root README, then run:

```powershell
dotnet run --project ".\src\Ledger_and_Inventory_Service\Ledger and Inventory Service.csproj" --launch-profile http
dotnet run --project ".\src\LedgerDashboard\LedgerDashboard.csproj" --launch-profile http
```

Open `http://localhost:5174`. The backend defaults to `http://localhost:8082`; override it with `Ledger__BaseUrl`. Development backend service authentication is disabled by default. If the backend has service authentication enabled, set `Ledger__ServiceToken` in the dashboard process environment to a dedicated service token configured on the backend with the required scopes. The token stays on the server; do not commit it or put it in browser storage. This service credential does not authenticate the operator.

The holds list supports account ID, transfer ID, status and page size filters; cursor navigation retains the filters from the submitted search.

Hold, capture, release and direct journal requests are retained in the browser tab's session storage before sending. Retry uses the same URL, body, correlation ID and idempotency key. An unresolved request must be investigated before the operator discards it. Closing the tab clears session storage, so save the displayed key when an outcome is uncertain. Direct posting supports one balanced debit/credit pair; transfers use the hold workflow. The Reverse workflow belongs to S6's approved service-to-service flow and is not offered here.

The dashboard intentionally refuses to start outside `Development` until operator identity and authorization are implemented. Do not bind it to a public interface.

Run frontend component and API-client tests:

```powershell
dotnet test ".\tests\LedgerDashboard.Tests\LedgerDashboard.Tests.csproj"
```
