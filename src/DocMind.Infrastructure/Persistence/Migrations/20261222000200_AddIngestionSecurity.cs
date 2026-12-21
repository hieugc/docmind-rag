using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddIngestionSecurity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MaxOcrPagesPerDay",
                table: "provisioned_accounts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MaxOcrPagesPerFile",
                table: "provisioned_accounts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AccountId",
                table: "ingestion_jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceMetaJson",
                table: "document_chunks",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ocr_daily_usage",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UtcDay = table.Column<DateOnly>(type: "date", nullable: false),
                    PagesUsed = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ocr_daily_usage", x => new { x.TenantId, x.UtcDay });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ocr_daily_usage");

            migrationBuilder.DropColumn(
                name: "MaxOcrPagesPerDay",
                table: "provisioned_accounts");

            migrationBuilder.DropColumn(
                name: "MaxOcrPagesPerFile",
                table: "provisioned_accounts");

            migrationBuilder.DropColumn(
                name: "AccountId",
                table: "ingestion_jobs");

            migrationBuilder.DropColumn(
                name: "SourceMetaJson",
                table: "document_chunks");
        }
    }
}
