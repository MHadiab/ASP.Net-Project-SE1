# S11 Performance Optimization Hypothesis

## Scope

GET /api/v1/accounts/{id}/entries?limit=100

## Baseline

- Target: 320 RPS
- P50: 5.42 ms
- P95: 12.93 ms
- P99: 30.57 ms
- Throughput: 319.99 RPS
- Error rate: 0%
- Dropped iterations: 0

## Profiling evidence

The application currently determines reversal status
through an optional EF Core navigation property.

The generated SQL uses a LEFT JOIN against journal_entries
to determine whether a reversing entry exists.

The sampled execution plan showed:

- Incremental Sort using 33 kB peak memory.
- Account index scan returning 101 rows.
- 101 journal entry primary-key lookups.
- 100 reversal index lookups.
- 200 shared buffer hits for reversal checks.
- No matching reversal rows in the sampled query.

The sampled EXPLAIN used LIMIT 100, whereas the actual
application requests 101 rows for cursor pagination.

Cumulative PostgreSQL statistics recorded 53,151,856
reversal index scans with zero index tuples read on
the current seeded dataset.

During the failed 640 RPS warm-up, both Ledger and
PostgreSQL operated near their configured CPU limits.

## Hypothesis H1

Replacing the navigation-based reversal check with an
explicit correlated existence predicate may allow
PostgreSQL to evaluate reversal status more efficiently.

The expected benefit is reduced database work and
potentially lower request latency under sustained load.

This is an experimental hypothesis.
The reversal lookup is not proven to be the dominant
bottleneck, and PostgreSQL may retain equivalent work.

## Proposed change

Use LINQ Any over JournalEntries to determine whether a
row exists whose ReversesEntryId equals the original
journal entry identifier.

No schema or resource configuration changes are planned.

## Correctness constraints

- Preserve reversal status for reversed entries.
- Preserve non-reversed entry behavior.
- Preserve account isolation.
- Preserve filtering and ordering.
- Preserve cursor pagination.
- Preserve limit-plus-one behavior.
- Preserve authentication and authorization.
- Preserve response structure.
- Preserve financial data integrity.

## Experimental controls

- Same machine and resource limits.
- Same seeded database.
- Same k6 script and VU configuration.
- Same target rate of 320 RPS.
- Same 30-second warm-up.
- Same 180-second measurement.
- Three independent measurements.
- Same resource monitoring procedure.

## Evaluation

Compare median P50, P95, P99, throughput, error rate,
dropped iterations, database execution statistics
and container resource consumption.

Primary success criterion:
At least 5% lower median P95 without correctness failures,
dropped iterations or throughput regression.

A 5% difference is an experimental acceptance threshold,
not proof of statistical significance.

If no meaningful improvement is observed, reject H1
and investigate an alternative optimization.

## Status

Proposed before implementation.