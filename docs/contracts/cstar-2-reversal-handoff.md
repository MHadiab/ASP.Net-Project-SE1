# CSTAR-2 reversal handoff: S2, S3 and S6

S2 contract version **3.0.0** is defined by
`src/Ledger_and_Inventory_Service/OpenApi/OpenApi_LedgerAndInventory.yaml` and
`s2-s3-v2.md`. This document records the implementation and local verification;
it does not certify deployment or acceptance by S3 or S6.

## S3: recovery and compensation

- S3 does not call Reverse directly. When compensation requires reversing a
  posted entry, coordinate the case and human approval with S6. Before capture,
  use Release instead of Reverse.
- Read `GET /api/v1/transfers/{transfer_id}/operations` with `ledger.read` to
  observe committed transfer state. `REVERSED` includes the original capture and
  its linked reversal. The response is a snapshot, not a guarantee that a later
  request cannot change the state.
- A timeout, disconnect or 5xx leaves the outcome unknown. Retain the original
  request and key; reconcile using inquiry and the responsible service before
  attempting any further financial operation. A 404 alone does not prove that
  an in-flight request cannot commit later.

## S6: approval and reversal

- Call `POST /api/v1/journal-entries/{entryId}/reverse` using S6 identity with
  `ledger.reverse`, `Idempotency-Key`, and `X-Correlation-ID`. Send `reason`,
  `case_id`, `approval_id`, `entry_id` and `amount` (`amount` integer and
  `currency: IRR`). The ID must match the path and the amount must equal the
  full debit total of the original entry. Partial reversal is unsupported.
- S2 calls S6 `POST /api/v1/approvals/{approval_id}/consume` with the same key
  and correlation ID and a flat `case_id`, `entry_id`, `amount`, `currency`
  body. A matching 200 `CONSUMED` response must include `approval_id`, the
  same request fields, `approved_by` and `approved_at`. S6 must atomically
  consume an eligible approval and replay the same evidence for the same key
  and body. An approval is valid for one reversal only.
- S2 commits the reversal, balances, outbox, receipt and approval audit together.
- S2 consumes the approval before opening the posting transaction; account balance
  locks are not held during the S6 call. Attempts for one original entry are
  serialized. If consumption succeeds but posting fails, the operation remains
  pending: retry with the same key and body, or reconcile manually with S6.
  A successful receipt can be replayed even when S6 is unavailable.
  S6 rejection or an unavailable/invalid approval response cannot commit the
  reversal. S2 may retain a pending attempt for reconciliation. `409` can mean
  approval rejection, prior reversal, or key conflict; inspect the problem code.
- After timeout or a lost response, retry the identical Reverse request with the
  same key and body. Success replays the original 201 and reversal ID for at
  least 24 hours; a changed request with the same key returns
  `409 IDEMPOTENCY_KEY_REUSED`. `GET /api/v1/reversal-approvals/pending` lists
  uncompleted attempts, but presence does not prove S6 consumed approval. If
  consumption succeeded and S2 did not commit, retry with the same key; where
  retry cannot complete, reconcile manually with S6. No automatic release of
  an approval is implemented.
- `422 INSUFFICIENT_FUNDS` means the new customer book balance would fall below
  held funds; it leaves no financial effect. Reversal is allowed on a blocked
  account, without changing unrelated holds. An already reversed entry and a
  reversal-of-reversal return their respective 409 problem codes.

Configure S6-to-S2 and S2-to-S6 credentials separately; see `s2-s3-v2.md`.
The S6 endpoint, reachable URL, credentials and both teams' deployment settings
must be agreed outside source control before a live joint test.

## Event and verification

A committed reversal creates one `ledger.EntryPosted` outbox event with
`entry_type: REVERSAL`, the original `reference_id` and `reverses_entry_id`.
A rolled-back reversal leaves no committed event or successful receipt.
Delivery is at least once: deduplicate by `event_id`; delivery order and maximum
delay are not guaranteed. See `../events/ledger.md` for the envelope and S4
consumer responsibilities.

S2's PostgreSQL integration tests exercise internal/external reversals, rollback,
retry, races, authorization and approval evidence. S6 is simulated in these
tests; RabbitMQ delivery tests use a test broker. Fresh and upgraded database
migrations are covered by `ReversalMigrationTests`. Prior merged S2 reviews:
CSTAR-2 domain/posting PR #35, approval PR #39, endpoint PR #41 and approval
audit PR #42. The CSTAR-36/37 PR review and merge are still pending.

On December 18, 2026, `dotnet test .\tests\Ledger.Tests\Ledger.Tests.csproj`
passed 297 tests before adding the two missing-approval validation cases. The
subsequent full run passed 298 of 299; the RabbitMQ delivery test failed while
the broker's initial connection was starting. Running `RabbitMqOutboxTests`
separately immediately afterward passed. This is local test evidence, including
the transient failure, rather than an S3/S6 interoperability result.

S3 acceptance: **pending**. S6 acceptance and real consume/retry test: **pending**.
S4 event integration and shared broker test: **pending**. Deployment and live
credentials: **not verified**. Do not treat local tests as evidence of these
external checks or close the story until the team accepts the remaining work.
