using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Api.Data.Migrations.ApiDb
{
    /// <inheritdoc />
    public partial class WorkspaceWhitelabel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "WhitelabelJson",
                table: "CompanySetting",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "WhitelabelLogo",
                table: "CompanySetting",
                type: "varbinary(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WhitelabelLogoContentType",
                table: "CompanySetting",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WhitelabelLogoRevision",
                table: "CompanySetting",
                type: "int",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "WhitelabelJson",
                table: "CompanySetting");

            migrationBuilder.DropColumn(
                name: "WhitelabelLogo",
                table: "CompanySetting");

            migrationBuilder.DropColumn(
                name: "WhitelabelLogoContentType",
                table: "CompanySetting");

            migrationBuilder.DropColumn(
                name: "WhitelabelLogoRevision",
                table: "CompanySetting");
        }
    }
}
