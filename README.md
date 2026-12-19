# LabBank — S2 Ledger & Balance

Ledger and balance service built with ASP.NET Core, EF Core, and PostgreSQL.
This guide covers local setup and testing of the Session 4 ring endpoint by team S4.

The current S2 payment contract is [version 3.0.0](docs/contracts/s2-s3-v2.md).
It covers service authentication, Hold/Capture/Release/Reverse, inquiry and recovery.
Docker requires valid `S1_SERVICE_TOKEN_SHA256`, `S3_SERVICE_TOKEN_SHA256`,
`S4_SERVICE_TOKEN_SHA256`, and `S6_SERVICE_TOKEN_SHA256` in `.env`; follow that
document to issue separate service tokens before starting `ledger`. Authentication is disabled in the local
Development profile. Do not expose that profile to other machines.

## Prerequisites

- .NET SDK 10 and version 10 of the `dotnet-ef` tool.
- Docker Desktop running with support for Linux containers.
- Node.js and npm to run Redocly and Bruno through `npx.cmd` on Windows.

The commands below use PowerShell and run from the repository root unless stated otherwise.

The local Blazor operator dashboard and its startup instructions are in
[`src/LedgerDashboard`](src/LedgerDashboard/README.md). It requires the backend
running separately and is intended for development, not production use.

## Database Setup

On the first run, if you do not already have a `.env` file:

```powershell
Copy-Item .env.example .env
```

Set `POSTGRES_USER`, `POSTGRES_PASSWORD`, and `POSTGRES_DB` in `.env`.
Use the same values for `Username`, `Password`, and `Database` in
`ConnectionStrings__Default`. When the backend runs on the host, the database
address is `localhost` on port `5433`; the internal container port is `5432`.
Do not commit `.env` or real connection credentials.

```powershell
docker compose up -d db
dotnet ef database update --project ".\src\Ledger_and_Inventory_Service\Ledger and Inventory Service.csproj"
```

If the project database already exists in the volume, use its existing
credentials. Changing `.env` variables alone does not update the user or
password of an existing database.

## Running the Service and Seeding Demo Data

To create demo data, run the service with the following option:

```powershell
dotnet run --project ".\src\Ledger_and_Inventory_Service\Ledger and Inventory Service.csproj" --launch-profile http -- --SeedDemo=true
```

Seeding is only allowed in `Development`. It creates two demo accounts and
three balanced journal entries through `PostingService` in one transaction.
After a successful run, running it again does not create duplicate data.
Seeding fails if the demo account IDs are already in use or only some of
the demo journal entries exist.

| Account | ID | Balance After Seeding |
| --- | --- | ---: |
| A, source | `0192a7d0-0000-7000-8000-000000000001` | 750,000 IRR |
| B, destination | `0192a7d0-0000-7000-8000-000000000002` | 250,000 IRR |

Account A receives an opening balance of 1,000,000 IRR, followed by two
transfers of 100,000 and 150,000 IRR to B. Journal timestamps reflect the
actual seed execution time. These demo entries have not been reversed,
so their `is_reversed` values are `false`.

For subsequent runs without requesting seeding:

```powershell
dotnet run --project ".\src\Ledger_and_Inventory_Service\Ledger and Inventory Service.csproj" --launch-profile http
```

Keep the service terminal open and run the following requests in a second terminal.

## Available Endpoints for Ring Testing

| Route | Purpose |
| --- | --- |
| `GET /health` | Service liveness |
| `GET /ready` | Database connectivity check |
| `GET /api/v1/accounts/{id}/entries` | Read account journal lines from PostgreSQL for S4 |

`POST /api/v1/holds/{holdId}/capture` is also implemented. Apply migrations before
using it; the capture receipt table stores successful idempotent responses.
Send `Idempotency-Key` (maximum 128 characters) and optionally `X-Correlation-ID`.

Internal transfer body:

```json
{
  "transfer_type": "INTERNAL",
  "destination_account_id": "0192a7d0-0000-7000-8000-000000000002",
  "description": "Internal transfer"
}
```

For external transfers send `transfer_type: EXTERNAL`; S2 credits the existing
SYSTEM account with `system_code: CLEARING`. An external destination ID is ignored.
Provision CLEARING with an account balance before using external capture.
The demo seed currently creates CASH_ISSUANCE, not CLEARING.

Capture posts the full hold amount and returns HTTP 200 with `hold` and `entry`.
The reservation, balances, journal, hold state, and successful response are committed
in one transaction. Other holds remain reserved. Retrying the same key and body
returns the original response; a different body or hold with that key returns
409 `IDEMPOTENCY_KEY_REUSED`. A new key for an already captured hold returns
409 `HOLD_ALREADY_CAPTURED`. Released/expired holds cannot be captured.
Keys are stored for this capture endpoint and currently have no automatic expiry;
other endpoints do not use this receipt store.

Run capture API/integration tests (Docker required):

```powershell
dotnet test ".\tests\Ledger.Tests\Ledger.Tests.csproj" --filter "FullyQualifiedName~CaptureTests"
```

Other routes listed in OpenAPI are not necessarily fully implemented.
This list alone does not satisfy the assignment requirement for two endpoints
that access business data in the database.

```powershell
curl.exe -i "http://localhost:8082/ready"
curl.exe -i "http://localhost:8082/api/v1/accounts/0192a7d0-0000-7000-8000-000000000001/entries?direction=DEBIT&limit=50"
```

After seeding and before modifying the demo data, the second request returns
`200` with two debit items, with amounts of 150,000 and 100,000 IRR, in that order.

### Parameters and Reversal State

- `direction`: optional; `DEBIT` or `CREDIT`. Both directions are returned when omitted.
- `from`: optional ISO 8601 UTC timestamp with a `Z` suffix; the lower bound is inclusive.
- `limit`: defaults to 50; minimum 1, maximum 200. This is a per-page limit.
- `cursor`: the previous page's `next_cursor`; the account, direction, and `from` filters must remain unchanged.
- `X-Correlation-ID`: accepted or generated by the service and returned in the response header.

Each item represents one journal line belonging to the account. Results are
ordered by `posted_at`, `entry_number`, and `line_no`, all descending. To read
all results, follow pages until `next_cursor` is `null`. No snapshot across
pages is guaranteed.

The required `is_reversed` field is derived from the existence of a reversal
entry for the item's journal entry, even when the reversing line is excluded
by the direction filter. It reflects the current state, not a historical
as-of state. An item with `entry_type: REVERSAL` does not automatically have
`is_reversed: true`. This endpoint does not apply S4's daily-count policy.

### Pagination

```powershell
$entriesUrl = "http://localhost:8082/api/v1/accounts/0192a7d0-0000-7000-8000-000000000001/entries"
$page1 = Invoke-RestMethod "${entriesUrl}?limit=1"
$page1 | ConvertTo-Json -Depth 10
if ($null -ne $page1.next_cursor) {
    $entriesCursor = [uri]::EscapeDataString($page1.next_cursor)
    $page2 = Invoke-RestMethod "${entriesUrl}?limit=1&cursor=${entriesCursor}"
    $page2 | ConvertTo-Json -Depth 10
}
```

### Errors

```powershell
curl.exe -i "http://localhost:8082/api/v1/accounts/not-a-uuid/entries"
curl.exe -i "http://localhost:8082/api/v1/accounts/0192a7d0-0000-7000-8000-000000000001/entries?limit=0"
curl.exe -i "http://localhost:8082/api/v1/accounts/ffffffff-ffff-ffff-ffff-ffffffffffff/entries"
```

The first two requests return `400 ERROR_VALIDATION`. The third returns
`404 NOT_FOUND` if the account does not exist. An existing account with no
matching journal lines returns `200` with `items: []`. Errors use
`application/problem+json`.

## OpenAPI Contract and Swagger UI

The source of truth for the contract is
`src/Ledger_and_Inventory_Service/OpenApi/OpenApi_LedgerAndInventory.yaml`.

```powershell
npx.cmd --yes @redocly/cli lint src/Ledger_and_Inventory_Service/OpenApi/OpenApi_LedgerAndInventory.yaml
```

To create the Swagger UI container for the first time, run from the repository root:

```powershell
docker run -d --name swagger --restart unless-stopped -p 8088:8080 -v "${PWD}/src/Ledger_and_Inventory_Service/OpenApi:/spec:ro" -e SWAGGER_JSON=/spec/OpenApi_LedgerAndInventory.yaml swaggerapi/swagger-ui
```

If the container already exists, use `docker start swagger` instead of creating
it again. Open `http://localhost:8088` to view the contract; refresh the page
after YAML changes. The backend runs at `http://localhost:8082`, and the
Development CORS policy allows the Swagger UI origin.

For the report, capture one actual `200` response and one error response from
`Try it out` on the ring endpoint. Include the request URL, status code, and
a readable response body.

## Running Bruno Requests

After seeding, with the backend and database running:

```powershell
Push-Location ".\bruno\ledger"
npx.cmd --yes @usebruno/cli run
Pop-Location
```

The collection covers successful debit retrieval, invalid input, and a missing
account. The success test also checks the boolean `is_reversed` field and
that the supplied correlation ID is returned.

## Idempotent Hold Creation and Direct Posting

`POST /api/v1/holds` and `POST /api/v1/entries` require an `Idempotency-Key`
header of at most 128 characters. `/api/v1/journal-entries` is an alias for
direct posting and shares the same key scope. Hold keys have a separate scope.

An identical key and request body replays the original successful `201` response
without changing balances again. Reusing a key with a different body returns
`409` with code `IDEMPOTENCY_KEY_REUSED`. Hashes use the parsed request DTO, so
JSON property order does not matter. Missing or blank keys return `400`.

The key, response, and business changes commit in one PostgreSQL transaction.
Concurrent requests are serialized by `INSERT ... ON CONFLICT DO NOTHING`.
Failed operations roll back their keys and can be retried. Records are retained
for at least 24 hours; automatic cleanup is not currently enabled. Replays
return the saved response even if the hold has subsequently changed state.

Apply the new migration to an existing development database before starting:

```powershell
dotnet ef database update --project ".\src\Ledger_and_Inventory_Service\Ledger and Inventory Service.csproj"
```

## EntryPosted Events and RabbitMQ

Every new journal entry, including hold capture, saves an `EntryPosted` event
in `outbox` in the same transaction as its balances. A background relay publishes
to the durable topic exchange `labbank.events` with routing key
`ledger.EntryPosted`. It uses persistent messages, publisher confirms, and a
stable `event_id` as `message_id`. Failed sends stay pending for retry.

The contract and S4 counting agreement are in [docs/events/ledger.md](docs/events/ledger.md).
The relay is enabled when `RABBITMQ_URL` is set, unless `Outbox__Enabled=false`.
Without a URL, business operations still save events for later delivery.

For local development:

```powershell
docker compose up -d db rabbitmq
dotnet ef database update --project ".\src\Ledger_and_Inventory_Service\Ledger and Inventory Service.csproj"
$env:RABBITMQ_URL = "amqp://labbank:labbank-local@localhost:5672/labbank"
```

Start the service normally after setting the URL. RabbitMQ management is at
`http://localhost:15672`, using the local-only defaults `labbank` / `labbank-local`,
vhost `labbank`. S4 declares and binds its durable `risk.velocity-counters` queue
to `ledger.EntryPosted`. For an isolated manual test, declare that queue and
binding in the management UI before posting an entry. S2 only declares the exchange.

When running Ledger in Compose, `LEDGER_RABBITMQ_URL` supplies the container URL
(default host `rabbitmq`). `LEDGER_CONNECTION_STRING` must also point to `db`
with the actual database credentials. Restart/rebuild Ledger to load code changes.
If changing RabbitMQ credentials, update both connection URLs to match.
Compose publishes the broker ports only on localhost; a cross-machine test
needs an agreed reachable broker and separate access credentials.

To check outage recovery, stop only the broker with `docker compose stop rabbitmq`,
post an entry, then run `docker compose start rabbitmq`. The entry commits while
offline; the relay sends its pending event after recovery. Do not remove broker
volumes during this test. An interruption after confirmation can cause a duplicate,
so S4 must deduplicate by `event_id`.

```powershell
dotnet test ".\tests\Ledger.Tests\Ledger.Tests.csproj" --filter "FullyQualifiedName~Outbox"
```

These tests require Docker and the `postgres:17` and `rabbitmq:4.2-management`
images. They use isolated containers, not the local broker or database.

## Running .NET Tests

For the double-entry posting story (CSTAR-23 through CSTAR-26), journal read
endpoints, immutability migration, and database runtime-role setup, see
[docs/journal-story.md](docs/journal-story.md).

```powershell
dotnet test ".\tests\Ledger.Tests\Ledger.Tests.csproj"
```

Docker must be running for integration tests. All database tests (holds, posting,
and journal history) use Testcontainers to create a separate PostgreSQL 17 database
for each test, apply all EF Core migrations, and remove the container afterward.
They do not require `.env`, `TEST_CONNECTION_STRING`, or a manually created test
database, and do not connect to the local development database. The first run may
need to download the `postgres:17` image.

Run only unit tests (no Docker or database required):

```powershell
dotnet test ".\tests\Ledger.Tests\Ledger.Tests.csproj" --filter "Category=Unit"
```

Run only database integration tests:

```powershell
dotnet test ".\tests\Ledger.Tests\Ledger.Tests.csproj" --filter "Category=Integration"
```

Unit tests cover journal entry validation. Integration tests cover hold creation,
posting balances and transaction rollback, concurrent spending, and journal
reversal history. The reversal test checks both debit and credit cases before
and after posting a reversal.

## Cross-Team Agreement Status

S4 must review and approve the final contract, including `is_reversed`, on the
PR. Daily-count rules and S4's behavior on timeout or `503` must be finalized
with S3; consumer retries and `REVIEW` decisions are not implemented in this
repository. The S1 contract and other Session 4 deliverables, including frontend
contract integration, the sequence diagram, and the ADR, are completed separately.
