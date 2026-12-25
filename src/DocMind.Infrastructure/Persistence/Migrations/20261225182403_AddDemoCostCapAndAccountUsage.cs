using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDemoCostCapAndAccountUsage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MaxTotalOcrPages",
                table: "provisioned_accounts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TotalOcrPagesUsed",
                table: "provisioned_accounts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "OcrCallsUsed",
                table: "ocr_daily_usage",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "IndexedPageCount",
                table: "documents",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OriginalPageCount",
                table: "documents",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "account_daily_usage",
                columns: table => new
                {
                    ScopeId = table.Column<Guid>(type: "uuid", nullable: false),
                    UtcDay = table.Column<DateOnly>(type: "date", nullable: false),
                    AccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    OcrPagesReserved = table.Column<int>(type: "integer", nullable: false),
                    OcrApiCalls = table.Column<int>(type: "integer", nullable: false),
                    OcrInputTokens = table.Column<long>(type: "bigint", nullable: false),
                    OcrOutputTokens = table.Column<long>(type: "bigint", nullable: false),
                    ChatCalls = table.Column<int>(type: "integer", nullable: false),
                    ChatInputTokens = table.Column<long>(type: "bigint", nullable: false),
                    ChatOutputTokens = table.Column<long>(type: "bigint", nullable: false),
                    EmbeddingCalls = table.Column<int>(type: "integer", nullable: false),
                    EmbeddingTokens = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_account_daily_usage", x => new { x.ScopeId, x.UtcDay });
                });

            migrationBuilder.CreateIndex(
                name: "IX_account_daily_usage_AccountId_UtcDay",
                table: "account_daily_usage",
                columns: new[] { "AccountId", "UtcDay" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "account_daily_usage");

            migrationBuilder.DropColumn(
                name: "MaxTotalOcrPages",
                table: "provisioned_accounts");

            migrationBuilder.DropColumn(
                name: "TotalOcrPagesUsed",
                table: "provisioned_accounts");

            migrationBuilder.DropColumn(
                name: "OcrCallsUsed",
                table: "ocr_daily_usage");

            migrationBuilder.DropColumn(
                name: "IndexedPageCount",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "OriginalPageCount",
                table: "documents");
        }
    }
}
