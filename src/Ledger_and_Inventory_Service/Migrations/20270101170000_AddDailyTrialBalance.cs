using Ledger_and_Inventory_Service.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Ledger_and_Inventory_Service.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20270101170000_AddDailyTrialBalance")]
public class AddDailyTrialBalance : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE INDEX ix_idempotency_keys_retention ON idempotency_keys (retain_until)
                WHERE response_json IS NOT NULL;
            LOCK TABLE journal_lines IN SHARE ROW EXCLUSIVE MODE;
            CREATE TABLE daily_trial_balance (
                business_date date NOT NULL,
                account_id uuid NOT NULL REFERENCES ledger_accounts(id) ON DELETE RESTRICT,
                debit numeric NOT NULL,
                credit numeric NOT NULL,
                PRIMARY KEY (business_date, account_id)
            );
            INSERT INTO daily_trial_balance (business_date, account_id, debit, credit)
            SELECT entry.business_date, line.account_id,
                SUM(CASE WHEN line.direction = 'DEBIT' THEN line.amount ELSE 0 END),
                SUM(CASE WHEN line.direction = 'CREDIT' THEN line.amount ELSE 0 END)
            FROM journal_lines AS line JOIN journal_entries AS entry ON entry.id = line.entry_id
            GROUP BY entry.business_date, line.account_id;
            CREATE FUNCTION update_daily_trial_balance() RETURNS trigger LANGUAGE plpgsql
            SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
            BEGIN
                INSERT INTO public.daily_trial_balance (business_date, account_id, debit, credit)
                SELECT entry.business_date, line.account_id,
                    SUM(CASE WHEN line.direction = 'DEBIT' THEN line.amount ELSE 0 END),
                    SUM(CASE WHEN line.direction = 'CREDIT' THEN line.amount ELSE 0 END)
                FROM new_journal_lines AS line JOIN public.journal_entries AS entry ON entry.id = line.entry_id
                GROUP BY entry.business_date, line.account_id
                ORDER BY entry.business_date, line.account_id
                ON CONFLICT (business_date, account_id) DO UPDATE
                SET debit = daily_trial_balance.debit + EXCLUDED.debit,
                    credit = daily_trial_balance.credit + EXCLUDED.credit;
                RETURN NULL;
            END;
            $$;
            CREATE TRIGGER journal_lines_daily_trial_balance
                AFTER INSERT ON journal_lines REFERENCING NEW TABLE AS new_journal_lines
                FOR EACH STATEMENT EXECUTE FUNCTION update_daily_trial_balance();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER journal_lines_daily_trial_balance ON journal_lines;
            DROP FUNCTION update_daily_trial_balance();
            DROP TABLE daily_trial_balance;
            DROP INDEX ix_idempotency_keys_retention;
            """);
    }
}
