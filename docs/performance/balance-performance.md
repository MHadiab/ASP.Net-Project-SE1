# CSTAR-17 — Balance lookup performance

**PASS (local, warm steady state).** `GET /api/v1/ledger-accounts/{accountId}/balance` achieved p95 **9.95 ms** and **4.32 ms** against a 100 ms limit at 50 requests/s. Baseline: `09cfbcc`; no application or schema changes.

## Method

Windows PowerShell 5.1, .NET 10 Release, PostgreSQL 17 in Docker on loopback, k6 2.4.0. The local API used Production mode with service authentication enabled (`ledger.read`), demo seeding and outbox disabled. The isolated migrated database contained 10,000 synthetic CUSTOMER accounts and matching zero IRR balances. A smoke request checked HTTP 200, account ID, and zero book, held and available amounts in IRR. Load checks verified HTTP 200 and the requested account ID, not all monetary fields.

## k6 results

### Run 1

`constant-arrival-rate`, one GET per iteration. Warm-up: 15 s, 745 completed, 5 dropped, maximum 522.77 ms. Measurement started at t=19 s, lasted 120 s and excluded warm-up. All measurement thresholds passed.

- 6,000 requests / 120 s = 50 requests/s on average; 0 dropped iterations, 0 HTTP failures, 6,000/6,000 checks passed.
- `http_req_duration{scenario:measure}`: median 5.91 ms, p95 9.95 ms, p99 15.39 ms, maximum 72.24 ms.
- The summary counter rate of 43.167621/s uses the full run (~139 s), not the 120 s measurement window. Combined p95 (11.09 ms) is not the acceptance metric.

### Run 2 — repository runner, same fixture after database restart

Same schedule. Warm-up: 750 completed, none dropped. Measurement: 6,000 requests in 120 s (50 requests/s), all checks passed, zero HTTP failures and zero dropped iterations. Median 3.24 ms, p95 4.32 ms, p99 6.39 ms, maximum 23.54 ms. All measurement thresholds passed.

## PostgreSQL index assessment

After ANALYZE, the following representative lookup (not captured EF SQL) used Limit → Nested Loop → two index scans:

```sql
EXPLAIN (ANALYZE, BUFFERS)
SELECT b.balance_book, b.held_amount, a.currency
FROM account_balances b JOIN ledger_accounts a ON b.account_id = a.id
WHERE b.account_id = 'c5170000-0000-4000-8000-000000005000' LIMIT 1;
```

`PK_account_balances` on `account_id` and `PK_ledger_accounts` on `id` each returned one row with three shared hits. Planning: 0.249 ms; execution: 0.062 ms. No sequential scan. Retain both primary-key indexes; duplicate B-trees would add storage and write maintenance with no demonstrated benefit. No migration proposed.

## Scope

Two local runs, synthetic data, no concurrent posting workload. This is not a production guarantee, a cold-start benchmark, or a measured speedup over a previous release.
