# Trial balance and receipt retention

Trial balance reads transactional per-account, per-business-date totals instead of
scanning journal lines for every request. A PostgreSQL statement trigger updates
the totals in the journal transaction, including backdated entries and reversals.
The migration backfills existing journal lines while holding a write-conflicting
lock on `journal_lines`; schedule deployment for a suitable maintenance window.
The runtime role needs the updated grants in `scripts/grant-ledger-runtime.sql`.
The migration owner owns the security-definer trigger function; keep that role
separate from the application runtime role.

The hourly retention worker clears expired idempotency response bodies in batches,
while permanently retaining operation, key and request hash to prevent re-execution.
Receipts are retained at least 24 hours after the operation completes. Expired
replays return `409 IDEMPOTENCY_RESPONSE_EXPIRED`; use transfer inquiry to reconcile.
Incomplete reversal approvals are excluded. Capture receipts are stored in the
same table and remain exempt from pruning. Compact key records still grow and require capacity monitoring.

The capture receipt migration copies existing responses and request hashes into
`idempotency_keys` and removes the old table. Stop all older Ledger instances
before applying it; start only the new version after migration. Older instances
cannot safely run against the migrated schema. Capture response retention and
idempotency fingerprints remain unchanged.
