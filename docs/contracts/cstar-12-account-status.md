# CSTAR-12: account status and closure boundary

S1 owns account lifecycle decisions. PATCH /api/v1/accounts/{account_id}/status
with an active boolean updates S2 posting_allowed and returns 204. The request
cannot distinguish a temporary block from closure. A repeated value leaves
reason, updated_at and xmin untouched. Explicit PUT permission edits remain
possible. Duplicate suppression does not order conflicting notifications.
S1 notifications do not provide a reason and therefore preserve the existing
reason even when the permission changes. This reason may describe an earlier
restriction; S1 remains the owner of lifecycle state and its current rationale.

Each actual permission or reason change writes `account_permission_audit` in the
same transaction as the account update, recording previous and new values,
source, authenticated service identity, correlation ID and time. Duplicate S1
notifications create no audit row. When authentication is disabled for local
testing, the recorded actor is `authentication-disabled`. The runtime role needs
SELECT and INSERT on the audit table; UPDATE, DELETE and TRUNCATE are revoked by
`scripts/grant-ledger-runtime.sql`.

A block prevents ordinary posting, new holds and capture (422 ACCOUNT_BLOCKED).
Balance reads and release remain available. Reversal exemptions are unchanged.

Before closure S1 must require zero book.amount and zero held.amount from
GET /api/v1/ledger-accounts/{account_id}/balance and ensure no active holds.
Zero available alone is insufficient. A balance snapshot is not an atomic
closure authorization: coordinate concurrent writes, including reversals,
before finalizing closure. This contract does not implement an atomic close.
