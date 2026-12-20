# S11 H1 decision: reject for release

Candidate ffd95c9: correlated EXISTS for reversal status. Target: 320 RPS.
Baseline: results/before-320-20261220-172743 (median p95 12.93 ms).

Both attempts stopped in the first 30 s warm-up:
- After rebuild: 106.11 RPS, p95 3029.99 ms, 6251 dropped. See profiling/after-h1-20261220-182329.
- No rebuild: 277.36 RPS, p95 1131.64 ms, 1272 dropped, 8329 requests, zero HTTP errors or invalid responses. See results/after-320-20261220-183036/warm-1.json and results/resources-h1-retry-20261220-183032.csv.

No valid measurement series or median reduction. Drops violate acceptance criteria. Reversal index activity remained consistent with roughly one probe per returned SQL row. Cumulative SQL statistics and sparse CPU samples do not establish causality. Check the restored control before attributing the failure to the query.