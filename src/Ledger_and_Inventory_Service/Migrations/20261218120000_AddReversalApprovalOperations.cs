using Ledger_and_Inventory_Service.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Ledger_and_Inventory_Service.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261218120000_AddReversalApprovalOperations")]
public class AddReversalApprovalOperations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE reversal_approval_operations (
            idempotency_key varchar(128) PRIMARY KEY,
            approval_id varchar(128) NOT NULL UNIQUE,
            entry_id uuid NOT NULL REFERENCES journal_entries(id),
            request_hash varchar(64) NOT NULL,
            request_json jsonb NOT NULL,
            initiated_by varchar(64) NOT NULL,
            correlation_id varchar(64) NOT NULL,
            created_at timestamptz NOT NULL,
            completed_at timestamptz,
            reversal_id uuid REFERENCES journal_entries(id),
            approved_by text,
            approved_at timestamptz,
            CONSTRAINT ck_reversal_approval_completion CHECK (
                (completed_at IS NULL AND reversal_id IS NULL AND approved_by IS NULL AND approved_at IS NULL)
                OR (completed_at IS NOT NULL AND reversal_id IS NOT NULL AND approved_by IS NOT NULL AND approved_at IS NOT NULL))
        );
        CREATE INDEX ix_reversal_approval_pending ON reversal_approval_operations(created_at) WHERE completed_at IS NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP TABLE reversal_approval_operations;");
}
