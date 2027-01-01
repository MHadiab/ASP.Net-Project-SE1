using Ledger_and_Inventory_Service.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Ledger_and_Inventory_Service.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20270102120000_UnifyCaptureReceipts")]
public sealed class UnifyCaptureReceipts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            LOCK TABLE capture_receipts IN ACCESS EXCLUSIVE MODE;
            INSERT INTO idempotency_keys (operation, key, request_hash, response_json, status_code, created_at, retain_until)
            SELECT 'capture', key, request_hash, response_json, 200, now(), 'infinity'::timestamptz
            FROM capture_receipts;
            DROP TABLE capture_receipts;
            CREATE INDEX ix_holds_active_account_expiry ON holds (account_id, expires_at) WHERE status = 'Active';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP INDEX ix_holds_active_account_expiry;
            CREATE TABLE capture_receipts (
                key character varying(128) PRIMARY KEY,
                request_hash character varying(64) NOT NULL,
                response_json text NOT NULL
            );
            INSERT INTO capture_receipts (key, request_hash, response_json)
            SELECT key, request_hash, response_json FROM idempotency_keys WHERE operation = 'capture';
            DELETE FROM idempotency_keys WHERE operation = 'capture';
            """);
    }
}
