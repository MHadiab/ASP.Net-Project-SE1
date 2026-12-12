using Ledger_and_Inventory_Service.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Ledger_and_Inventory_Service.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261212130000_AddReversalCaseId")]
public class AddReversalCaseId : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.AddColumn<string>(
        name: "reversal_case_id", table: "journal_entries", type: "character varying(128)", maxLength: 128, nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(
        name: "reversal_case_id", table: "journal_entries");
}
