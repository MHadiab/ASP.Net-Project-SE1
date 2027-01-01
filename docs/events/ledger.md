# Ledger events: EntryPosted v1

S2 publishes one `EntryPosted` event for every journal entry posted through
`PostingService`, including internal and external hold capture. Hold creation
and release do not post journal entries and therefore do not emit this event.

## Transport

| Setting | Value |
| --- | --- |
| Broker | RabbitMQ, configured by `RABBITMQ_URL` |
| Exchange | `labbank.events`, topic, durable |
| Routing key | `ledger.EntryPosted` |
| Content type | `application/json` |
| Delivery mode | Persistent (2) |
| Message ID | Envelope `event_id` |
| Correlation ID | Envelope `correlation_id` |
| S4 queue | `risk.velocity-counters`, durable, declared and bound by S4 |

S2 declares the exchange. S4 must provision its queue and binding before joint
testing. Confirmed mandatory publishing leaves an event pending if it cannot
be routed to any queue. A confirm proves broker acceptance, not S4 processing.
Once a durable S4 queue exists, messages can accumulate while S4 is offline.

## Envelope and data

The schema is `entry-posted.schema.json`. This contract is ready to copy into
`labbank-contracts/events/ledger.md` with its schema; it has not been published
to that repository automatically.

```json
{
  "event_id": "019a0000-0000-7000-8000-000000000001",
  "event_type": "EntryPosted",
  "event_version": 1,
  "occurred_at": "2026-12-06T18:00:00Z",
  "producer": "ledger",
  "correlation_id": "transfer-example",
  "aggregate_id": "019a0000-0000-7000-8000-000000000002",
  "data": {
    "entry_id": "019a0000-0000-7000-8000-000000000002",
    "entry_number": 123,
    "entry_type": "TRANSFER_INTERNAL",
    "reference_id": "019a0000-0000-7000-8000-000000000003",
    "posted_at": "2026-12-06T18:00:00Z",
    "reverses_entry_id": null,
    "currency": "IRR",
    "lines": [
      { "account_id": "019a0000-0000-7000-8000-000000000004", "direction": "DEBIT", "amount": 100000 },
      { "account_id": "019a0000-0000-7000-8000-000000000005", "direction": "CREDIT", "amount": 100000 }
    ]
  }
}
```

`aggregate_id` equals `data.entry_id`. `occurred_at` and `data.posted_at` both
represent the UTC ledger posting timestamp, at PostgreSQL microsecond precision.
They are not delivery times. The event is created after the database assigns
`entry_number`, but before the surrounding transaction commits.

Amounts are positive JSON integers in IRR, represented by signed 64-bit integers
in S2. Consumers must preserve integer precision. `reference_id` may be null for
manual entries. No account numbers, IBANs, or credentials are included.

## S4 counting agreement

- Count debit movements of `TRANSFER_INTERNAL` and `TRANSFER_EXTERNAL` only.
- Group lines by account within an entry: one transfer counts once per debit
  account, with its debit amounts summed.
- Do not independently count `OPENING_BALANCE`, `ADJUSTMENT`, or `REVERSAL`.
- A full reversal identifies its original entry through `reverses_entry_id`.
  Remove the original contribution from its original day/window, not the
  reversal's day. Do not count the reversal as a new transfer.
- Version 1 defines full reversals only. Partial reversal is not supported.
  S6 can request a full reversal through the implemented HTTP endpoint after
  human approval; see `../contracts/cstar-2-reversal-handoff.md`.
- Delivery order is not guaranteed. S4 must handle a reversal arriving before
  the original, and deduplicate by `event_id` in the same transaction as its
  counter changes. Acknowledge only after committing.

## Atomicity and recovery

The journal, balances, and `outbox` row use one PostgreSQL transaction. Capture
also includes the hold transition and receipt in that transaction. A rollback
removes the journal and event together. Replaying an idempotent request does
not create another event.

The relay polls every 500 ms by default and sends up to 100 events per cycle.
It atomically claims an eligible row with a time-limited lease, commits the claim,
publishes with confirms, and records `published_at` only if it still owns the lease.
No database transaction remains open while waiting for the broker. Failed events
use exponential backoff so other eligible events can proceed. After the configured
maximum attempts, an event is quarantined and requires operator intervention.
An expired lease can be claimed again after a worker crash.

If the relay stops after a broker confirm but before committing `published_at`,
the event is delivered again. Its saved payload, occurrence time, and event ID
stay unchanged. This is at-least-once delivery, with no strict delivery order or
maximum delivery delay. Published rows are currently
retained; there is no automatic cleanup or historical journal backfill.

## Configuration and checks

- `RABBITMQ_URL`: AMQP connection URL for the running process.
- `Outbox__Enabled`: optional explicit relay switch; otherwise enabled when a
  nonempty URL exists. Disabling the relay still stores events.
- `Outbox__PollIntervalMs`: default `500`.
- `Outbox__PublishTimeoutMs`: default `5000`, including connection and confirm.
- `Outbox__RetryBaseDelayMs`, `Outbox__RetryMaxDelayMs`: defaults `1000` and `300000`.
- `Outbox__MaxAttempts`: default `20`; reaching this limit quarantines the event,
  including after prolonged broker outages. Monitor `outbox.quarantined_at` and
  alert an operator; quarantine preserves the row but stops automatic delivery.
- Docker Compose passes `LEDGER_RABBITMQ_URL` into the container as
  `RABBITMQ_URL`. Its default points to the local `rabbitmq` service.

After fixing the cause, an operator can requeue a quarantined event with
`UPDATE outbox SET quarantined_at = NULL, attempt_count = 0, next_attempt_at = NULL, last_error = NULL WHERE event_id = '<event UUID>' AND published_at IS NULL;`.
Confirm the cause is fixed before requeueing. Redelivery can duplicate an event;
consumers must deduplicate by `event_id`.

`OutboxTests` check event contents, transaction visibility, rollback, failed
outbox insertion, and competing relay locks. Capture and idempotency tests
check that replays produce one event. `RabbitMqOutboxTests` uses real PostgreSQL
and RabbitMQ containers to check unroutable publishing, persistent confirmed
delivery, duplicate delivery after an interrupted relay, and broker recovery.

The real S4 joint test is still required. The shared broker address and access
details have not been assigned; exchange and queue names do not provide network
connectivity between two machines.
