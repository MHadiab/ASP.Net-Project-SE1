# CSTAR-7 — S2 audit and reconciliation guide for S6

S6 can retrieve posted journals, trace entries to a source request and check the ledger trial balance. S2 does not fetch settlement data or certify that an external report agrees with the ledger. All three GET routes below require `ServicePermissions.Read`. Use the service's configured authentication; never store credentials in audit evidence.

## Retrieve a posting window

For 12 December 2026 in Tehran, request:

```http
GET /api/v1/journal-entries?from=2026-12-12&to=2026-12-13&limit=200
```

- The window applies to `PostedAt`: `from` is inclusive and `to` is exclusive. When both are provided, `from` must precede `to`. Date-only values (`yyyy-MM-dd`) mean midnight in `Asia/Tehran`. For absolute instants use ISO 8601 UTC timestamps ending in `Z`.
- Optional filters: `entry_type`, `reference_id` and `account_id`. IDs must be non-empty UUIDs. The account filter selects **entries** containing that account, retaining both sides. For a single account's turnover, sum only its own lines.
- `limit` defaults to 50; valid range 1–200. Order is `PostedAt DESC, EntryNumber DESC`. For each page process `items`, then URL-encode `next_cursor` as `cursor` on the same filtered request. Stop at a null or absent continuation. Treat cursors as opaque. Invalid or mismatched cursors can return 400.
- Keep the same bounds across pages. A cursor is not a frozen snapshot. If postings can arrive late, repeat the closed window and compare entry IDs before finalizing. Do not count the same entry twice across retries.

## Trace a discrepancy

```http
GET /api/v1/journal-entries?reference_id={source-uuid}
GET /api/v1/journal-entries/{entry-uuid}
```

Replace placeholders with real identifiers. Preserve the source reference and entry IDs. Inspect `is_reversed` on an original and `reverses_entry_id` on a reversal. Keep both entries in gross turnover; a reversal offsets the net effect rather than removing history. A reference lookup is a list, not a uniqueness guarantee.

The optional journal header `X-Correlation-ID` identifies the HTTP request, not the transaction. If supplied it must be nonblank and at most 64 characters. Record the returned header for diagnostics.

## Check the trial balance

```http
GET /api/v1/reports/trial-balance?as_of_date=2026-12-12
```

Supply one `yyyy-MM-dd` date for reproducible selection. Omission defaults to the current Tehran date. The service aggregates journal lines whose entry has `BusinessDate <= as_of_date`, not current book balances. It includes all currently registered accounts, even those without qualifying movements, ordered by account ID. This is not a historical reconstruction of the account registry.

For each account, `balance = total_credit - total_debit`. Check the sums of account debits and credits against the report totals, then check `is_balanced` and equality of the two gross totals. Zero net movement does not imply zero turnover.

Account aggregates come from one PostgreSQL statement; both report totals derive from those rows. This consistency guarantee is per report, not across requests, journal pages or external reports. Later backdated postings may change a repeated historical report.

## End-of-day comparison

1. Record the cutoff, time zone, currency, settlement scope and identifiers. Retrieve every journal page and retain both posting timestamps and business dates.
2. Compare the relevant lines with the external source by reference, account, direction and amount. Flag missing, repeated or unmatched records. An internally balanced ledger can still omit a settlement.
3. For business-day turnover, subtract the previous business-date cutoff's cumulative debit and credit totals separately from those at the target cutoff. Use consecutive calendar dates for a single calendar day. Compare with journal movements only after aligning the business dates, scope and data cutoff. A posting window can include entries assigned to another business date and omit entries posted outside the window.
4. Trace mismatches through entry details and reversal links. Record exceptions and retry incomplete reads rather than interpreting missing pages or an unavailable report as zero activity.

## Failure handling

- `400 ERROR_VALIDATION`: correct invalid dates, bounds, IDs, filters, limit or cursor before retrying. For an unusable cursor restart the original window with deduplication.
- `404 NOT_FOUND`: a well-formed entry ID was not found. Check the source mapping.
- `503 SERVICE_UNAVAILABLE`: transient database failure. Retry with bounded backoff and flag unresolved gaps.

## Regression evidence

Selected local integration regression for the test set committed in `294d927`: 49 passed, 0 failed, 0 skipped across 12 classes. This is not the full suite or a latency benchmark.

- `AuditReconciliationTests`: compares journal lines, trial balance and database book balances before and after a reversal using real posting and reversal services. No external settlement feed is involved.
- `JournalVolumeTests`: 453 seeded entries, three tied timestamp groups and pages of 200, 200 and 53. Checks order, completeness, uniqueness and continuation.
- `TrialBalanceVolumeTests`: 201 new accounts, 600 entries, 1,200 lines and four historical cutoffs. Checks account membership, zero movement, per-account values and gross totals. Both volume tests seed the database directly to exercise reads.

To rerun only these three tests from the repository root with the Ledger integration-test environment configured (.NET 10, Docker, PostgreSQL Testcontainers and application bootstrap configuration):

```powershell
dotnet test .\tests\Ledger.Tests\Ledger.Tests.csproj --filter 'FullyQualifiedName~Ledger.Tests.AuditReconciliationTests.|FullyQualifiedName~Ledger.Tests.JournalVolumeTests.|FullyQualifiedName~Ledger.Tests.TrialBalanceVolumeTests.'
```

The fixture supplies the test database. Do not use production credentials. The local run temporarily disabled Ryuk after a registry 403; this is not a project requirement. Prefer normal automatic cleanup when available.
