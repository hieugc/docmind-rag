using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDurableDocumentVersions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_documents_TenantId_NotebookId_ContentHash",
                table: "documents");

            migrationBuilder.AddColumn<Guid>(
                name: "LeaseId",
                table: "ingestion_jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LockedUntilUtc",
                table: "ingestion_jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AssetAttemptId",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsActive",
                table: "documents",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "LogicalDocKey",
                table: "documents",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "OriginalObjectKey",
                table: "documents",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReplacesDocumentId",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Version",
                table: "documents",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateTable(
                name: "object_deletion_intents",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_object_deletion_intents", x => new { x.TenantId, x.DocumentId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_ingestion_jobs_Status_LockedUntilUtc_CreatedAtUtc",
                table: "ingestion_jobs",
                columns: new[] { "Status", "LockedUntilUtc", "CreatedAtUtc" });

            migrationBuilder.Sql("""
                WITH keys AS (
                    SELECT "Id", "TenantId", "NotebookId", "CreatedAtUtc", "Status",
                        translate(normalize(btrim(regexp_replace(replace("FileName", chr(92), '/'), '^.*/', '')), NFKC),
                            'abcdefghijklmnopqrstuvwxyz', 'ABCDEFGHIJKLMNOPQRSTUVWXYZ') AS logical_key
                    FROM documents
                ), numbered AS (
                    SELECT *,
                        row_number() OVER family AS version_number,
                        lag("Id") OVER family AS previous_id
                    FROM keys
                    WINDOW family AS (PARTITION BY "TenantId", "NotebookId", logical_key ORDER BY "CreatedAtUtc", "Id")
                ), assigned AS (
                    SELECT *, max(version_number) FILTER (WHERE "Status" = 1)
                        OVER (PARTITION BY "TenantId", "NotebookId", logical_key) AS active_version
                    FROM numbered
                )
                UPDATE documents doc
                SET "LogicalDocKey" = a.logical_key, "Version" = a.version_number::integer,
                    "IsActive" = COALESCE(a.version_number = a.active_version, false),
                    "ReplacesDocumentId" = a.previous_id
                FROM assigned a WHERE doc."Id" = a."Id";
                """);

            migrationBuilder.CreateIndex(
                name: "IX_documents_TenantId_NotebookId_LogicalDocKey",
                table: "documents",
                columns: new[] { "TenantId", "NotebookId", "LogicalDocKey" },
                unique: true,
                filter: "\"IsActive\"");

            migrationBuilder.CreateIndex(
                name: "IX_documents_TenantId_NotebookId_LogicalDocKey_ContentHash",
                table: "documents",
                columns: new[] { "TenantId", "NotebookId", "LogicalDocKey", "ContentHash" });

            migrationBuilder.CreateIndex(
                name: "IX_documents_TenantId_NotebookId_LogicalDocKey_Version",
                table: "documents",
                columns: new[] { "TenantId", "NotebookId", "LogicalDocKey", "Version" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $migration$
                BEGIN
                    IF EXISTS (
                        SELECT FROM documents
                        GROUP BY "TenantId", "NotebookId", "ContentHash" HAVING count(*) > 1
                    ) THEN
                        RAISE EXCEPTION 'Reconcile duplicate hashes in each notebook before rolling back document versioning.';
                    END IF;
                END $migration$;
                """);

            migrationBuilder.DropTable(
                name: "object_deletion_intents");

            migrationBuilder.DropIndex(
                name: "IX_ingestion_jobs_Status_LockedUntilUtc_CreatedAtUtc",
                table: "ingestion_jobs");

            migrationBuilder.DropIndex(
                name: "IX_documents_TenantId_NotebookId_LogicalDocKey",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_documents_TenantId_NotebookId_LogicalDocKey_ContentHash",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_documents_TenantId_NotebookId_LogicalDocKey_Version",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "LeaseId",
                table: "ingestion_jobs");

            migrationBuilder.DropColumn(
                name: "LockedUntilUtc",
                table: "ingestion_jobs");

            migrationBuilder.DropColumn(
                name: "AssetAttemptId",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "IsActive",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "LogicalDocKey",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "OriginalObjectKey",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "ReplacesDocumentId",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "documents");

            migrationBuilder.CreateIndex(
                name: "IX_documents_TenantId_NotebookId_ContentHash",
                table: "documents",
                columns: new[] { "TenantId", "NotebookId", "ContentHash" },
                unique: true);
        }
    }
}
