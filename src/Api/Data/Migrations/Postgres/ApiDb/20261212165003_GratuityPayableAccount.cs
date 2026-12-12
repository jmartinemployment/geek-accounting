using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Api.Data.Migrations.Postgres.ApiDb
{
    /// <inheritdoc />
    public partial class GratuityPayableAccount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "GratuityPayableAccountId",
                table: "GeneralLedgerSetting",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_GeneralLedgerSetting_GratuityPayableAccountId",
                table: "GeneralLedgerSetting",
                column: "GratuityPayableAccountId");

            migrationBuilder.AddForeignKey(
                name: "FK_GeneralLedgerSetting_Account_GratuityPayableAccountId",
                table: "GeneralLedgerSetting",
                column: "GratuityPayableAccountId",
                principalTable: "Account",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_GeneralLedgerSetting_Account_GratuityPayableAccountId",
                table: "GeneralLedgerSetting");

            migrationBuilder.DropIndex(
                name: "IX_GeneralLedgerSetting_GratuityPayableAccountId",
                table: "GeneralLedgerSetting");

            migrationBuilder.DropColumn(
                name: "GratuityPayableAccountId",
                table: "GeneralLedgerSetting");
        }
    }
}
