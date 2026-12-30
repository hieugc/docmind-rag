using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HardenTenantAuthCacheAndIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_document_chunks_documents_DocumentId",
                table: "document_chunks");

            migrationBuilder.DropForeignKey(
                name: "FK_spreadsheet_rows_spreadsheet_sheets_SheetId",
                table: "spreadsheet_rows");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AdminTokensNotBeforeUtc",
                table: "system_settings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                table: "spreadsheet_rows",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TokensNotBeforeUtc",
                table: "provisioned_accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                table: "document_chunks",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<int>(
                name: "TtsCalls",
                table: "account_daily_usage",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "TtsCharacters",
                table: "account_daily_usage",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_spreadsheet_sheets_TenantId_Id",
                table: "spreadsheet_sheets",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_documents_TenantId_Id",
                table: "documents",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_spreadsheet_rows_TenantId_SheetId",
                table: "spreadsheet_rows",
                columns: new[] { "TenantId", "SheetId" });

            migrationBuilder.CreateIndex(
                name: "IX_ocr_cache_entries_CreatedAtUtc",
                table: "ocr_cache_entries",
                column: "CreatedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_embedding_cache_entries_LastAccessedAtUtc",
                table: "embedding_cache_entries",
                column: "LastAccessedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_document_chunks_TenantId_DocumentId",
                table: "document_chunks",
                columns: new[] { "TenantId", "DocumentId" });

            migrationBuilder.Sql("""
                UPDATE document_chunks c
                SET "TenantId" = d."TenantId"
                FROM documents d
                WHERE c."DocumentId" = d."Id"
                  AND c."TenantId" = '00000000-0000-0000-0000-000000000000';
                """);

            migrationBuilder.Sql("""
                UPDATE spreadsheet_rows r
                SET "TenantId" = s."TenantId"
                FROM spreadsheet_sheets s
                WHERE r."SheetId" = s."Id"
                  AND r."TenantId" = '00000000-0000-0000-0000-000000000000';
                """);

            migrationBuilder.AddForeignKey(
                name: "FK_document_chunks_documents_TenantId_DocumentId",
                table: "document_chunks",
                columns: new[] { "TenantId", "DocumentId" },
                principalTable: "documents",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_spreadsheet_rows_spreadsheet_sheets_TenantId_SheetId",
                table: "spreadsheet_rows",
                columns: new[] { "TenantId", "SheetId" },
                principalTable: "spreadsheet_sheets",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_document_chunks_documents_TenantId_DocumentId",
                table: "document_chunks");

            migrationBuilder.DropForeignKey(
                name: "FK_spreadsheet_rows_spreadsheet_sheets_TenantId_SheetId",
                table: "spreadsheet_rows");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_spreadsheet_sheets_TenantId_Id",
                table: "spreadsheet_sheets");

            migrationBuilder.DropIndex(
                name: "IX_spreadsheet_rows_TenantId_SheetId",
                table: "spreadsheet_rows");

            migrationBuilder.DropIndex(
                name: "IX_ocr_cache_entries_CreatedAtUtc",
                table: "ocr_cache_entries");

            migrationBuilder.DropIndex(
                name: "IX_embedding_cache_entries_LastAccessedAtUtc",
                table: "embedding_cache_entries");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_documents_TenantId_Id",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_document_chunks_TenantId_DocumentId",
                table: "document_chunks");

            migrationBuilder.DropColumn(
                name: "AdminTokensNotBeforeUtc",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "TenantId",
                table: "spreadsheet_rows");

            migrationBuilder.DropColumn(
                name: "TokensNotBeforeUtc",
                table: "provisioned_accounts");

            migrationBuilder.DropColumn(
                name: "TenantId",
                table: "document_chunks");

            migrationBuilder.DropColumn(
                name: "TtsCalls",
                table: "account_daily_usage");

            migrationBuilder.DropColumn(
                name: "TtsCharacters",
                table: "account_daily_usage");

            migrationBuilder.AddForeignKey(
                name: "FK_document_chunks_documents_DocumentId",
                table: "document_chunks",
                column: "DocumentId",
                principalTable: "documents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_spreadsheet_rows_spreadsheet_sheets_SheetId",
                table: "spreadsheet_rows",
                column: "SheetId",
                principalTable: "spreadsheet_sheets",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
