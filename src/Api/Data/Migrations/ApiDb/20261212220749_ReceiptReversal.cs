using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Api.Data.Migrations.ApiDb
{
    /// <inheritdoc />
    public partial class ReceiptReversal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ReversalDate",
                table: "SalesReceiptHeader",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReversalGeneralLedgerHeaderId",
                table: "SalesReceiptHeader",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReversalReason",
                table: "SalesReceiptHeader",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReversedAt",
                table: "SalesReceiptHeader",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReversesAllocationId",
                table: "CustomerAllocation",
                type: "int",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SalesReceiptHeader_ReversalGeneralLedgerHeaderId",
                table: "SalesReceiptHeader",
                column: "ReversalGeneralLedgerHeaderId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerAllocation_ReversesAllocationId",
                table: "CustomerAllocation",
                column: "ReversesAllocationId");

            migrationBuilder.AddForeignKey(
                name: "FK_SalesReceiptHeader_GeneralLedgerHeader_ReversalGeneralLedgerHeaderId",
                table: "SalesReceiptHeader",
                column: "ReversalGeneralLedgerHeaderId",
                principalTable: "GeneralLedgerHeader",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_SalesReceiptHeader_GeneralLedgerHeader_ReversalGeneralLedgerHeaderId",
                table: "SalesReceiptHeader");

            migrationBuilder.DropIndex(
                name: "IX_SalesReceiptHeader_ReversalGeneralLedgerHeaderId",
                table: "SalesReceiptHeader");

            migrationBuilder.DropIndex(
                name: "IX_CustomerAllocation_ReversesAllocationId",
                table: "CustomerAllocation");

            migrationBuilder.DropColumn(
                name: "ReversalDate",
                table: "SalesReceiptHeader");

            migrationBuilder.DropColumn(
                name: "ReversalGeneralLedgerHeaderId",
                table: "SalesReceiptHeader");

            migrationBuilder.DropColumn(
                name: "ReversalReason",
                table: "SalesReceiptHeader");

            migrationBuilder.DropColumn(
                name: "ReversedAt",
                table: "SalesReceiptHeader");

            migrationBuilder.DropColumn(
                name: "ReversesAllocationId",
                table: "CustomerAllocation");
        }
    }
}
