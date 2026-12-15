# CSTAR-2: reversal policy and first three subtasks

S2 implementation review: December 14, 2026. Applies to the existing full-reversal
flow in the S2/S3 version 2.0.0 contract. This is an S2 implementation baseline,
not evidence of joint S3/S6 approval or deployment.

## Policy

| Case | S2 behavior |
| --- | --- |
| Existing posted non-REVERSAL journal | Can be fully reversed once, subject to funds and authorization |
| Partial reversal | Unsupported; supplied lines must exactly invert every original line |
| Blocked account | Reversal allowed; ordinary posting and Hold/Capture rules remain unchanged |
| Customer funds | Resulting book balance must be at least held_amount; otherwise 422 INSUFFICIENT_FUNDS |
| System funds | Existing SYSTEM allow_negative permission applies; no customer override |
| Reserved funds | Reversal never releases, consumes or modifies unrelated Holds |
| Missing original | 404 NOT_FOUND |
| Original is a reversal | 409 ENTRY_NOT_REVERSIBLE |
| Original already reversed | 409 ENTRY_ALREADY_REVERSED for a new key; original successful key/body replays |
| Altered amount, direction, account, currency or reference | Rejected in PostingService before changing balances |
| Failure at any persistence step | Entire journal, balances, outbox and successful receipt roll back |

A reversal preserves currency, reference_type, reference_id and hold_id. Each
original line has a matching line with the same account/amount and the opposite
direction, including repeated accounts and repeated identical lines. It receives
new journal/line IDs and posting time. Original journal IDs, timestamps, amounts,
directions and balance_after stay immutable. Reason and optional case_id are
persisted on the new entry. Reversal credits run before debits so intermediate
line order does not reject an otherwise valid net-zero account reversal.

Successful posting creates the EntryPosted outbox row atomically. A failed or
rolled-back reversal creates no committed event. Event delivery can be delayed,
duplicated or reordered; this policy does not add a delivery-order guarantee.

## Human approval: explicitly open

The owner confirmed that S3/S6 and S2 have **not yet agreed** on the human-approval
boundary. Do not infer approval from a Bearer token, reason, case_id or correlation
ID. The current endpoint verifies service permissions, not a human decision.

Before enabling the story's human-approved workflow, teams must agree who owns
the approval, what approval evidence S2 validates, its association with entry ID,
amount and requester, and replay/revocation/audit behavior. Implementation of
that boundary belongs to the approval/audit subtask and remains open. No UI or
approval protocol is invented in these first three subtasks.

## Domain and database verification

The existing schema already provides a foreign key to the original journal, a
unique filtered index on reverses_entry_id, a mandatory nonblank reversal reason,
no self-reversal, and size limits for reason/case_id. EF and PostgreSQL guards
reject journal UPDATE/DELETE; the runtime role only has journal SELECT/INSERT.
Derived is_reversed comes from the new reversal, not an update to the original.

Exact inverse-line/reference validation is enforced centrally in PostingService,
including internal callers, not only in the HTTP controller. It is not a new
database trigger claiming to validate arbitrary privileged SQL inserts. The
database independently prevents two reversals referencing the same original.

No new migration is required. ReversalMigrationTests verifies both a database
built from the migrations and upgrade from the pre-case_id schema with an
existing posted journal, then posts a reversal and checks the original data.

## Atomicity and concurrency

ReverseService and PostingService share the transaction-scoped advisory lock
`reverse:<original-entry-id>`. All participating writers take this lock before
account locks. Accounts and balances are then locked in deterministic UUID order.
The database's unique reversal index is an independent final safeguard.

PostingService owns its transaction when called directly and joins a caller's
transaction for the idempotent HTTP path. The idempotency receipt commits with
balances, new journal and outbox. A deliberately injected failure when saving the
receipt verifies rollback even after journal and outbox inserts have executed;
retry with the same key succeeds once the failure is removed.

## Acceptance evidence and status

| Planned subtask | Status of this change |
| --- | --- |
| 1: Policy and acceptance criteria | S2 policy documented; S3/S6 human-approval agreement explicitly remains open |
| 2: Domain, metadata and constraints | Existing schema reviewed; exact inverse/reference validation strengthened; migration and database uniqueness tests added |
| 3: Atomic posting and concurrency | Shared original lock enforced at posting layer; rollback/race/runtime-role and reserved-fund tests added |

Relevant tests: ReversalPostingTests, ReversalMigrationTests, S3ContractTests,
JournalImmutabilityTests and PostingServiceTests. Run with Docker Desktop active:

```powershell
dotnet test .\tests\Ledger.Tests\Ledger.Tests.csproj
```

Jira statuses are not changed automatically. Subtask 1 cannot be called fully
accepted while its agreed approval-boundary criterion remains unresolved.

Validation on December 14, 2026: all **189 tests passed**, with no failures or
skipped tests, including 13 new reversal/migration cases. The local result is
`TestResults/CSTAR2/cstar2-full.trx`. EF reported no pending model changes.
Existing xUnit analyzer warnings in CaptureTests and ConcurrencyTests remain.
