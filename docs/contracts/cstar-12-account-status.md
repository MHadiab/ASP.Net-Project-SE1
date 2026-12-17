# CSTAR-12: account status and closure boundary

S1 owns account lifecycle decisions. PATCH /api/v1/accounts/{account_id}/status
with an active boolean updates S2 posting_allowed and returns 204. The request
cannot distinguish a temporary block from closure. A repeated value leaves
reason, updated_at and xmin untouched. Explicit PUT permission edits remain
possible. Duplicate suppression does not order conflicting notifications.

A block prevents ordinary posting, new holds and capture (422 ACCOUNT_BLOCKED).
Balance reads and release remain available. Reversal exemptions are unchanged.

Before closure S1 must require zero book.amount and zero held.amount from
GET /api/v1/ledger-accounts/{account_id}/balance and ensure no active holds.
Zero available alone is insufficient. A balance snapshot is not an atomic
closure authorization: coordinate concurrent writes, including reversals,
before finalizing closure. This contract does not implement an atomic close.
