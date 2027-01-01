\set ON_ERROR_STOP on
BEGIN;
SET LOCAL search_path = public, pg_catalog;
SET LOCAL TIME ZONE 'UTC';
SET LOCAL lock_timeout = '5s';
DO $$ BEGIN
 IF current_database() <> 'ledger_s11' OR current_user <> 's11' THEN RAISE EXCEPTION 'Wrong database or user'; END IF;
 IF (SELECT count(*) FROM public."__EFMigrationsHistory" WHERE "MigrationId" IN (
     '20261024203011_AddJournalEntriesAndLines',
     '20261028140625_CreateHoldEntity',
     '20261030185603_AddLedgerAccountsAndBalances',
     '20261113211939_AddCaptureReceipts',
     '20261206175306_AddIdempotencyKeys',
     '20261206191230_AddEntryPostedOutbox',
     '20261212120000_EnforceJournalImmutability',
     '20261212130000_AddReversalCaseId',
     '20261218120000_AddReversalApprovalOperations'
 )) <> 9 THEN RAISE EXCEPTION 'Required baseline migrations are missing'; END IF;
END $$;
LOCK TABLE ledger_accounts,account_balances,journal_entries,journal_lines IN SHARE ROW EXCLUSIVE MODE;
DO $$ BEGIN
 IF (SELECT count(*) FROM ledger_accounts) <> 2
    OR (SELECT count(*) FROM ledger_accounts WHERE account_type = 'SYSTEM' AND system_code IN ('CLEARING', 'CASH_ISSUANCE')) <> 2
    OR (SELECT count(*) FROM account_balances) <> 2
    OR EXISTS(SELECT FROM account_balances WHERE balance_book <> 0 OR held_amount <> 0 OR version <> 0)
    OR EXISTS(SELECT FROM journal_entries) OR EXISTS(SELECT FROM journal_lines)
 THEN RAISE EXCEPTION 'Expected only empty system accounts: refusing to append or overwrite'; END IF;
END $$;
-- 50 circuits: issuance -> customers 1..1999 -> issuance.
CREATE FUNCTION pg_temp.a(i integer) RETURNS uuid LANGUAGE sql STABLE AS $$ SELECT CASE WHEN i = 0 THEN (SELECT id FROM ledger_accounts WHERE system_code = 'CASH_ISSUANCE') ELSE ('11000000-0000-4000-8000-'||lpad(i::text,12,'0'))::uuid END $$;
INSERT INTO ledger_accounts(id,account_type,system_code,currency,posting_allowed,allow_negative,created_at,updated_at)
SELECT pg_temp.a(i), 'CUSTOMER', NULL,'IRR',true,false,'2026-01-01','2026-01-01' FROM generate_series(1,1999) i;
INSERT INTO journal_entries(id,entry_type,reference_type,reference_id,description,currency,total_amount,posted_at,business_date,correlation_id,created_by)
SELECT md5('entry:'||n)::uuid,'TRANSFER_INTERNAL','TRANSFER',md5('ref:'||n)::uuid,'S11 fixture','IRR',1000,t,t::date,'s11-'||n,'s11'
FROM generate_series(1,100000) n CROSS JOIN LATERAL (SELECT timestamptz '2026-01-01 00:00:00+00' + n*interval '1 second' AS t) x ORDER BY n;
INSERT INTO journal_lines(id,entry_id,line_no,account_id,direction,amount,balance_after,posted_at)
SELECT md5('line:'||n||':'||k)::uuid,md5('entry:'||n)::uuid,k,pg_temp.a((n+k-2)%2000),CASE WHEN k=1 THEN 'DEBIT' ELSE 'CREDIT' END,1000,
CASE WHEN k=1 THEN CASE WHEN n%2000=1 THEN -1000 ELSE 0 END ELSE CASE WHEN n%2000=0 THEN 0 ELSE 1000 END END,
timestamptz '2026-01-01 00:00:00+00'+n*interval '1 second'
FROM generate_series(1,100000) n CROSS JOIN (VALUES (1),(2)) v(k);
INSERT INTO account_balances(account_id,balance_book,held_amount,version,updated_at)
SELECT account_id,sum(CASE WHEN direction='CREDIT' THEN amount ELSE -amount END),0,count(*),max(posted_at) FROM journal_lines GROUP BY account_id
ON CONFLICT (account_id) DO UPDATE SET balance_book = EXCLUDED.balance_book, held_amount = EXCLUDED.held_amount, version = EXCLUDED.version, updated_at = EXCLUDED.updated_at;
DO $$ BEGIN
 IF (SELECT count(*) FROM journal_entries)<>100000 OR (SELECT count(*) FROM journal_lines)<>200000 OR (SELECT count(*) FROM account_balances WHERE version=100 AND balance_book=0)<>2000 THEN RAISE EXCEPTION 'Incorrect totals'; END IF;
 IF EXISTS (SELECT 1 FROM journal_entries e LEFT JOIN journal_lines l ON l.entry_id=e.id GROUP BY e.id HAVING count(l.id)<>2 OR sum(l.amount) FILTER(WHERE direction='CREDIT') IS DISTINCT FROM e.total_amount OR sum(l.amount) FILTER(WHERE direction='DEBIT') IS DISTINCT FROM e.total_amount) THEN RAISE EXCEPTION 'Unbalanced entry'; END IF;
END $$;
SELECT count(*) accounts,sum(version) journal_lines,sum(balance_book) net FROM account_balances;
COMMIT;
ANALYZE ledger_accounts,account_balances,journal_entries,journal_lines;
\echo S11 seed complete
