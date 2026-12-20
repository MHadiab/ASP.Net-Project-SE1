# S11 Performance Baseline

## Environment

- Service: Ledger and Inventory Service
- Endpoint: GET /api/v1/accounts/{id}/entries?limit=100
- Load generator: k6 0.54.0
- Executor: constant-arrival-rate
- Ledger CPU limit: 2 CPUs
- PostgreSQL CPU limit: 2 CPUs
- Ledger memory limit: 1 GiB
- PostgreSQL memory limit: 1 GiB
- Preallocated VUs: 80
- Maximum VUs: 200

## Dataset

- Accounts: 2,000
- Journal entries: 500,000
- Journal lines: 1,000,000

## Methodology

- Warm-up: 30 seconds
- Measurement: 180 seconds
- Repetitions: 3
- Aggregation: median of run-level metrics
- Acceptance target: P95 < 200 ms
- No dropped iterations or invalid responses accepted.

## Selected baseline

| Metric | Before |
|---|---:|
| Target RPS | 320 |
| Actual RPS | 319.99 |
| P50 | 5.42 ms |
| P95 | 12.93 ms |
| P99 | 30.57 ms |
| Error rate | 0% |
| Dropped iterations | 0 |

## Capacity exploration

| Target RPS | P95 (ms) | Result |
|---:|---:|---|
| 20 | 10.83 | Pass |
| 40 | 8.46 | Pass |
| 80 | 11.27 | Pass on retry |
| 160 | 8.07 | Pass |
| 320 | 12.93 | Pass |
| 640 | 411.89 | Failed warm-up |

The original 80 and 160 RPS attempts experienced dropped
iterations. VU provisioning was increased before the
successful 160 and 320 RPS measurements.

The 640 RPS result represents a failed 30-second warm-up,
not a completed three-run benchmark.

320 RPS is the highest validated rate tested.
The exact maximum sustainable capacity remains unknown.

## Overload observations

- Target: 640 RPS
- Achieved throughput: 597.44 RPS
- Dropped iterations: 1,164
- Maximum active VUs: 200
- P95: 411.89 ms
- P99: 647.04 ms
- HTTP error rate: 0%

Four resource samples during the failed warm-up showed
both Ledger and PostgreSQL operating near their CPU limits.

No container memory exhaustion was observed.

## Initial database profiling

The main journal query was observed 526,256 times
with a cumulative mean execution time of 0.9880 ms.

The account journal index is actively used.

The reversal index recorded 53,151,856 scans and
zero index tuples read on this dataset.

These are cumulative database statistics, not metrics
isolated to the selected baseline run.

## Comparison requirements

The after benchmark must preserve the same:

- Machine and container resource limits
- Dataset
- Endpoint and authentication
- Load generation configuration
- Target rate of 320 RPS
- Warm-up and measurement durations
- Three-run aggregation method
- Resource monitoring procedure

No service optimization has been applied at this stage.