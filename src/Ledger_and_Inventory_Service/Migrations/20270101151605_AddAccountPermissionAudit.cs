using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ledger_and_Inventory_Service.Migrations
{
    /// <inheritdoc />
    public partial class AddAccountPermissionAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "last_failure_code", table: "reversal_approval_operations",
                type: "character varying(64)", maxLength: 64, nullable: true);
            migrationBuilder.CreateTable(
                name: "account_permission_audit",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    old_allowed = table.Column<bool>(type: "boolean", nullable: false),
                    new_allowed = table.Column<bool>(type: "boolean", nullable: false),
                    old_reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    new_reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    actor = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    correlation_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_account_permission_audit", x => x.id);
                    table.ForeignKey(
                        name: "FK_account_permission_audit_ledger_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "ledger_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_account_permission_audit_account_id_occurred_at",
                table: "account_permission_audit",
                columns: new[] { "account_id", "occurred_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "last_failure_code", table: "reversal_approval_operations");
            migrationBuilder.DropTable(
                name: "account_permission_audit");
        }
    }
}
