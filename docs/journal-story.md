# Double-entry posting: CSTAR-23 through CSTAR-26

## Delivered behavior

| Task | Implementation | Verification |
| --- | --- | --- |
| CSTAR-23 | `POST /api/v1/holds/{holdId}/capture` posts internal or external transfers, consumes the reservation, changes the hold, stores the capture receipt, and writes the outbox event in one transaction. External captures credit CLEARING. | `CaptureTests`: both transfer types, replay, concurrent requests, blocked/expired holds, posting rejection, and failure after posting. `PostingServiceTests`: caller-owned transactions and preservation of other holds. |
| CSTAR-24 | `JournalImmutabilityInterceptor` rejects tracked UPDATE/DELETE on entries and lines in synchronous and asynchronous SaveChanges. Migration `20261212120000_EnforceJournalImmutability` rejects UPDATE/DELETE/TRUNCATE in PostgreSQL, including raw SQL and bulk operations. A separate runtime-role grants script removes journal mutation privileges. | `JournalImmutabilityInterceptorTests` and `JournalImmutabilityTests`: tracked changes, raw SQL, bulk operations, and successful posting with a restricted database role. |
| CSTAR-25 | Direct posting accepts OPENING_BALANCE and ADJUSTMENT at `POST /api/v1/journal-entries` (alias `/api/v1/entries`). `GET /api/v1/journal-entries/{entryId}` returns the complete entry. `GET /api/v1/journal-entries` filters by range, type, reference, and account with cursor pagination. | `IdempotencyTests` and `JournalReadTests`: both POST routes, replay, POST-to-GET round trip, reversal visibility, ordering, filters, date boundaries, pagination, and validation errors. |
| CSTAR-26 | Posting and capture preserve atomic balances, hold state, journal lines, idempotency records, and outbox writes. Unbalanced requests fail before any financial effect. | `PostingServiceTests`, `CaptureTests`, `IdempotencyTests`, `JournalEntryValidatorTests`, and `OutboxTests`. |

Corrections append new entries; they never edit the original journal. Read
responses compute `is_reversed` from the entry referencing the original via
`reverses_entry_id`. The implemented Reverse endpoint and S3 recovery contract
are now documented in [S2/S3 version 2.0.0](contracts/s2-s3-v2.md).

## Database setup

Apply migrations using the database owner/migration connection:

```powershell
dotnet ef database update --project ".\src\Ledger_and_Inventory_Service\Ledger and Inventory Service.csproj"
```

The immutability triggers protect existing as well as new records, even when the
development connection owns the tables. Mutation attempts raise PostgreSQL
`23514` with constraint name `journal_immutable`. INSERT and SELECT remain allowed;
balance updates and hold transitions remain available.

For deployment, use a dedicated runtime LOGIN role created by the database
administrator. It must not own the database/tables, be a superuser, have
CREATEROLE, or inherit an owner/privileged role. Set its password through the
administrator's normal credential process. Apply the checked-in grants script
as the migration owner or administrator, against the ledger database:

```powershell
psql -h localhost -p 5433 -U <migration-user> -d <ledger-database> -v ON_ERROR_STOP=1 -v runtime_role=ledger_runtime -f scripts/grant-ledger-runtime.sql
```

Use this runtime role in `ConnectionStrings__Default` and in the Compose
`LEDGER_CONNECTION_STRING`. Keep migration credentials separate. The script grants
SELECT/INSERT on journal tables, denies UPDATE/DELETE/TRUNCATE on them, and grants
the required business-table and sequence access. Re-run it if future migrations
add tables needed by the application. Runtime credentials cannot run migrations.
The grants script is tested against PostgreSQL; creating deployment credentials
and applying them to an existing environment is a deployment step.

## Reading entries

List ordering is `(posted_at DESC, entry_number DESC)`. Dates use the half-open
range `[from, to)`; `yyyy-MM-dd` means midnight in Asia/Tehran, while timestamp
values must be UTC with a `Z` suffix. `limit` defaults to 50 and cannot exceed 200.
Every item's lines are ordered by `line_no` and contain their stored
`balance_after`. An unmatched list returns `200` with empty `items`; an unknown
entry ID returns `404 NOT_FOUND`. Malformed IDs/filters/cursors return
`400 ERROR_VALIDATION`. Transient database failures return `503 SERVICE_UNAVAILABLE`,
verified by `JournalAvailabilityTests` with injected connection failures.

Each page is read with one SQL statement and therefore one database snapshot.
The cursor records the final timestamp/entry number and the normalized filters;
reuse it with those same filters. Separate page requests do not share a snapshot.
Neither GET endpoint requires an Idempotency-Key. The response header identifies
the current read request, while an entry's `correlation_id` identifies its original
posting request.

## Validation

Docker must be running. Tests create isolated PostgreSQL/RabbitMQ containers and
do not migrate or mutate the development database:

```powershell
dotnet test ".\tests\Ledger.Tests\Ledger.Tests.csproj"
```

For just the story's posting, capture, read, and immutability checks:

```powershell
dotnet test ".\tests\Ledger.Tests\Ledger.Tests.csproj" --filter "FullyQualifiedName~CaptureTests|FullyQualifiedName~PostingServiceTests|FullyQualifiedName~IdempotencyTests|FullyQualifiedName~JournalReadTests|FullyQualifiedName~JournalAvailabilityTests|FullyQualifiedName~JournalImmutability|FullyQualifiedName~JournalEntryValidatorTests|FullyQualifiedName~OutboxTests"
```

Verified on December 12, 2026:

- All 106 tests in `Ledger.Tests` passed, with no failures or skipped tests.
- Redocly CLI validated the source OpenAPI contract.
- Frontend API types were regenerated and the production build passed.
- EF reported no pending model changes after the new migration.
- The S3 contract follow-up removes the unreachable return in `HoldController`.
  The two existing xUnit analyzer warnings in `CaptureTests` remain.
