using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMultiUserCoreOcrAndSheetScale : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_provisioned_accounts_TenantId",
                table: "provisioned_accounts");

            migrationBuilder.DropIndex(
                name: "IX_ocr_cache_entries_TenantId_ImageHash_Provider_Model",
                table: "ocr_cache_entries");

            migrationBuilder.DropIndex(
                name: "IX_notebooks_TenantId",
                table: "notebooks");

            migrationBuilder.DropIndex(
                name: "IX_documents_TenantId_NotebookId_LogicalDocKey",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_documents_TenantId_NotebookId_LogicalDocKey_Version",
                table: "documents");

            migrationBuilder.AddColumn<string>(
                name: "OwnerUserId",
                table: "studio_artifacts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "system");

            migrationBuilder.AddColumn<int>(
                name: "Visibility",
                table: "studio_artifacts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Currency",
                table: "spreadsheet_sheets",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "UnitScale",
                table: "spreadsheet_sheets",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CacheOwnerKey",
                table: "ocr_cache_entries",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "system");

            migrationBuilder.AddColumn<string>(
                name: "ContentHash",
                table: "ocr_cache_entries",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PageNumber",
                table: "ocr_cache_entries",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OwnerUserId",
                table: "notes",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "system");

            migrationBuilder.AddColumn<int>(
                name: "Visibility",
                table: "notes",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "AgentPrompt",
                table: "notebooks",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AgentPromptHash",
                table: "notebooks",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OwnerUserId",
                table: "notebooks",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "system");

            migrationBuilder.AddColumn<int>(
                name: "Visibility",
                table: "notebooks",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "OwnerUserId",
                table: "ingestion_jobs",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "system");

            migrationBuilder.AddColumn<int>(
                name: "Visibility",
                table: "ingestion_jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "CacheOwnerKey",
                table: "documents",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "system");

            migrationBuilder.AddColumn<int>(
                name: "NeedsReviewPageCount",
                table: "documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "OcrPipelineMode",
                table: "documents",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "layout_v1");

            migrationBuilder.AddColumn<string>(
                name: "OcrQualityIssuesJson",
                table: "documents",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OcrQualityStatus",
                table: "documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "OwnerUserId",
                table: "documents",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "system");

            migrationBuilder.AddColumn<long>(
                name: "RowVersion",
                table: "documents",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "Visibility",
                table: "documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "RowVersion",
                table: "document_chunks",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "OwnerUserId",
                table: "chat_sessions",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "system");

            migrationBuilder.AddColumn<int>(
                name: "Visibility",
                table: "chat_sessions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "admin_audit_events",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActorLabel = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TargetTenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetOwnerUserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Action = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    BeforeHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    AfterHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_admin_audit_events", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ocr_corrections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerUserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChunkId = table.Column<Guid>(type: "uuid", nullable: false),
                    PageNumber = table.Column<int>(type: "integer", nullable: true),
                    OriginalText = table.Column<string>(type: "text", nullable: true),
                    CorrectedText = table.Column<string>(type: "text", nullable: true),
                    ErrorCategory = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OcrProvider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    OcrModel = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    PromptHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ActorAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ocr_corrections", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "tenants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    DefaultAgentPrompt = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    LowOcrQualityAction = table.Column<int>(type: "integer", nullable: false),
                    RequireExplicitDocuments = table.Column<bool>(type: "boolean", nullable: false),
                    MaxDailySpendUsd = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    MaxOcrCallsPerDay = table.Column<int>(type: "integer", nullable: true),
                    SigningKeyRef = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenants", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_provisioned_accounts_TenantId",
                table: "provisioned_accounts",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_ocr_cache_entries_TenantId_CacheOwnerKey_ContentHash_PageNu~",
                table: "ocr_cache_entries",
                columns: new[] { "TenantId", "CacheOwnerKey", "ContentHash", "PageNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_ocr_cache_entries_TenantId_CacheOwnerKey_ImageHash_Provider~",
                table: "ocr_cache_entries",
                columns: new[] { "TenantId", "CacheOwnerKey", "ImageHash", "Provider", "Model" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_notebooks_TenantId_OwnerUserId",
                table: "notebooks",
                columns: new[] { "TenantId", "OwnerUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_documents_TenantId_NotebookId_CacheOwnerKey_LogicalDocKey",
                table: "documents",
                columns: new[] { "TenantId", "NotebookId", "CacheOwnerKey", "LogicalDocKey" },
                unique: true,
                filter: "\"IsActive\"");

            migrationBuilder.CreateIndex(
                name: "IX_documents_TenantId_NotebookId_CacheOwnerKey_LogicalDocKey_V~",
                table: "documents",
                columns: new[] { "TenantId", "NotebookId", "CacheOwnerKey", "LogicalDocKey", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_documents_TenantId_OwnerUserId_NeedsReviewPageCount",
                table: "documents",
                columns: new[] { "TenantId", "OwnerUserId", "NeedsReviewPageCount" });

            migrationBuilder.CreateIndex(
                name: "IX_admin_audit_events_DocumentId_CreatedAtUtc",
                table: "admin_audit_events",
                columns: new[] { "DocumentId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_admin_audit_events_TargetTenantId_CreatedAtUtc",
                table: "admin_audit_events",
                columns: new[] { "TargetTenantId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ocr_corrections_DocumentId_PageNumber",
                table: "ocr_corrections",
                columns: new[] { "DocumentId", "PageNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_ocr_corrections_TenantId_OwnerUserId_CreatedAtUtc",
                table: "ocr_corrections",
                columns: new[] { "TenantId", "OwnerUserId", "CreatedAtUtc" });

            // Idempotent backfill: seed tenants from existing accounts/notebooks/documents and
            // populate OwnerUserId / CacheOwnerKey for pre-existing 1-user-per-tenant rows.
            migrationBuilder.Sql("""
                INSERT INTO tenants ("Id", "Name", "LowOcrQualityAction", "RequireExplicitDocuments", "CreatedAtUtc", "UpdatedAtUtc")
                SELECT DISTINCT "TenantId", COALESCE(MAX("Label"), 'Tenant'), 0, false, MIN("CreatedAtUtc"), clock_timestamp()
                FROM provisioned_accounts
                GROUP BY "TenantId"
                ON CONFLICT ("Id") DO NOTHING;

                UPDATE notebooks n
                SET "OwnerUserId" = a."Id"::text
                FROM provisioned_accounts a
                WHERE n."TenantId" = a."TenantId" AND n."OwnerUserId" = 'system';

                UPDATE documents d
                SET "OwnerUserId" = a."Id"::text,
                    "CacheOwnerKey" = CASE WHEN d."Visibility" = 1 THEN '__shared__' ELSE a."Id"::text END
                FROM provisioned_accounts a
                WHERE d."TenantId" = a."TenantId" AND d."OwnerUserId" = 'system';

                UPDATE chat_sessions s
                SET "OwnerUserId" = a."Id"::text
                FROM provisioned_accounts a
                WHERE s."TenantId" = a."TenantId" AND s."OwnerUserId" = 'system';

                UPDATE notes n
                SET "OwnerUserId" = a."Id"::text
                FROM provisioned_accounts a
                WHERE n."TenantId" = a."TenantId" AND n."OwnerUserId" = 'system';

                UPDATE studio_artifacts s
                SET "OwnerUserId" = a."Id"::text
                FROM provisioned_accounts a
                WHERE s."TenantId" = a."TenantId" AND s."OwnerUserId" = 'system';

                UPDATE ingestion_jobs j
                SET "OwnerUserId" = COALESCE(j."AccountId"::text, a."Id"::text)
                FROM provisioned_accounts a
                WHERE j."TenantId" = a."TenantId" AND j."OwnerUserId" = 'system';

                UPDATE ocr_cache_entries c
                SET "CacheOwnerKey" = a."Id"::text
                FROM provisioned_accounts a
                WHERE c."TenantId" = a."TenantId" AND c."CacheOwnerKey" = 'system';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "admin_audit_events");

            migrationBuilder.DropTable(
                name: "ocr_corrections");

            migrationBuilder.DropTable(
                name: "tenants");

            migrationBuilder.DropIndex(
                name: "IX_provisioned_accounts_TenantId",
                table: "provisioned_accounts");

            migrationBuilder.DropIndex(
                name: "IX_ocr_cache_entries_TenantId_CacheOwnerKey_ContentHash_PageNu~",
                table: "ocr_cache_entries");

            migrationBuilder.DropIndex(
                name: "IX_ocr_cache_entries_TenantId_CacheOwnerKey_ImageHash_Provider~",
                table: "ocr_cache_entries");

            migrationBuilder.DropIndex(
                name: "IX_notebooks_TenantId_OwnerUserId",
                table: "notebooks");

            migrationBuilder.DropIndex(
                name: "IX_documents_TenantId_NotebookId_CacheOwnerKey_LogicalDocKey",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_documents_TenantId_NotebookId_CacheOwnerKey_LogicalDocKey_V~",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_documents_TenantId_OwnerUserId_NeedsReviewPageCount",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "studio_artifacts");

            migrationBuilder.DropColumn(
                name: "Visibility",
                table: "studio_artifacts");

            migrationBuilder.DropColumn(
                name: "Currency",
                table: "spreadsheet_sheets");

            migrationBuilder.DropColumn(
                name: "UnitScale",
                table: "spreadsheet_sheets");

            migrationBuilder.DropColumn(
                name: "CacheOwnerKey",
                table: "ocr_cache_entries");

            migrationBuilder.DropColumn(
                name: "ContentHash",
                table: "ocr_cache_entries");

            migrationBuilder.DropColumn(
                name: "PageNumber",
                table: "ocr_cache_entries");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "notes");

            migrationBuilder.DropColumn(
                name: "Visibility",
                table: "notes");

            migrationBuilder.DropColumn(
                name: "AgentPrompt",
                table: "notebooks");

            migrationBuilder.DropColumn(
                name: "AgentPromptHash",
                table: "notebooks");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "notebooks");

            migrationBuilder.DropColumn(
                name: "Visibility",
                table: "notebooks");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "ingestion_jobs");

            migrationBuilder.DropColumn(
                name: "Visibility",
                table: "ingestion_jobs");

            migrationBuilder.DropColumn(
                name: "CacheOwnerKey",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "NeedsReviewPageCount",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "OcrPipelineMode",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "OcrQualityIssuesJson",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "OcrQualityStatus",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "RowVersion",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "Visibility",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "RowVersion",
                table: "document_chunks");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "chat_sessions");

            migrationBuilder.DropColumn(
                name: "Visibility",
                table: "chat_sessions");

            migrationBuilder.CreateIndex(
                name: "IX_provisioned_accounts_TenantId",
                table: "provisioned_accounts",
                column: "TenantId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ocr_cache_entries_TenantId_ImageHash_Provider_Model",
                table: "ocr_cache_entries",
                columns: new[] { "TenantId", "ImageHash", "Provider", "Model" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_notebooks_TenantId",
                table: "notebooks",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_documents_TenantId_NotebookId_LogicalDocKey",
                table: "documents",
                columns: new[] { "TenantId", "NotebookId", "LogicalDocKey" },
                unique: true,
                filter: "\"IsActive\"");

            migrationBuilder.CreateIndex(
                name: "IX_documents_TenantId_NotebookId_LogicalDocKey_Version",
                table: "documents",
                columns: new[] { "TenantId", "NotebookId", "LogicalDocKey", "Version" },
                unique: true);
        }
    }
}
