using Ledger_and_Inventory_Service.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Ledger_and_Inventory_Service.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261212120000_EnforceJournalImmutability")]
public class EnforceJournalImmutability : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION reject_journal_mutation() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'Posted journal entries and lines are immutable'
                    USING ERRCODE = '23514', CONSTRAINT = 'journal_immutable';
            END;
            $$;
            CREATE TRIGGER journal_entries_immutable
                BEFORE UPDATE OR DELETE OR TRUNCATE ON journal_entries
                FOR EACH STATEMENT EXECUTE FUNCTION reject_journal_mutation();
            CREATE TRIGGER journal_lines_immutable
                BEFORE UPDATE OR DELETE OR TRUNCATE ON journal_lines
                FOR EACH STATEMENT EXECUTE FUNCTION reject_journal_mutation();
            REVOKE UPDATE, DELETE, TRUNCATE ON journal_entries, journal_lines FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER journal_lines_immutable ON journal_lines;
            DROP TRIGGER journal_entries_immutable ON journal_entries;
            DROP FUNCTION reject_journal_mutation();
            """);
    }
}
