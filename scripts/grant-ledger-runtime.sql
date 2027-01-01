GRANT USAGE ON SCHEMA public TO :"runtime_role";
GRANT SELECT, INSERT, UPDATE, DELETE ON
    ledger_accounts, account_balances, holds, capture_receipts, idempotency_keys, outbox
    TO :"runtime_role";
GRANT SELECT, INSERT, UPDATE ON reversal_approval_operations TO :"runtime_role";
REVOKE DELETE, TRUNCATE ON reversal_approval_operations FROM :"runtime_role";
GRANT SELECT, INSERT ON journal_entries, journal_lines TO :"runtime_role";
GRANT SELECT ON daily_trial_balance TO :"runtime_role";
REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON daily_trial_balance FROM :"runtime_role";
GRANT SELECT, INSERT ON account_permission_audit TO :"runtime_role";
REVOKE UPDATE, DELETE, TRUNCATE ON account_permission_audit FROM :"runtime_role";
REVOKE UPDATE, DELETE, TRUNCATE ON journal_entries, journal_lines FROM :"runtime_role";
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO :"runtime_role";
