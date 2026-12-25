using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAccountLoginAndDefaultDocLimit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DefaultMaxDocumentsPerAccount",
                table: "system_settings",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Email",
                table: "provisioned_accounts",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PasswordHash",
                table: "provisioned_accounts",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_provisioned_accounts_Email",
                table: "provisioned_accounts",
                column: "Email",
                unique: true,
                filter: "\"Email\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_provisioned_accounts_Email",
                table: "provisioned_accounts");

            migrationBuilder.DropColumn(
                name: "DefaultMaxDocumentsPerAccount",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "Email",
                table: "provisioned_accounts");

            migrationBuilder.DropColumn(
                name: "PasswordHash",
                table: "provisioned_accounts");
        }
    }
}
