using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Wave3ScaleAndRetrieval : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ActiveEmbeddingSignature",
                table: "system_settings",
                type: "character varying(192)",
                maxLength: 192,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmbeddingSignature",
                table: "documents",
                type: "character varying(192)",
                maxLength: 192,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SummaryAttempts",
                table: "documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "SummaryLeaseId",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SummaryLockedUntilUtc",
                table: "documents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ingestion_jobs_DocumentId_CreatedAtUtc",
                table: "ingestion_jobs",
                columns: new[] { "DocumentId", "CreatedAtUtc" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_ingestion_jobs_NotebookId",
                table: "ingestion_jobs",
                column: "NotebookId");

            migrationBuilder.CreateIndex(
                name: "IX_documents_SummaryPending",
                table: "documents",
                column: "SummaryPending",
                filter: "\"SummaryPending\" = true");

            migrationBuilder.CreateIndex(
                name: "IX_documents_TenantId_ContentHash",
                table: "documents",
                columns: new[] { "TenantId", "ContentHash" });

            migrationBuilder.CreateIndex(
                name: "IX_document_chunks_DocumentId_ChunkIndex",
                table: "document_chunks",
                columns: new[] { "DocumentId", "ChunkIndex" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ingestion_jobs_DocumentId_CreatedAtUtc",
                table: "ingestion_jobs");

            migrationBuilder.DropIndex(
                name: "IX_ingestion_jobs_NotebookId",
                table: "ingestion_jobs");

            migrationBuilder.DropIndex(
                name: "IX_documents_SummaryPending",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_documents_TenantId_ContentHash",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_document_chunks_DocumentId_ChunkIndex",
                table: "document_chunks");

            migrationBuilder.DropColumn(
                name: "ActiveEmbeddingSignature",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "EmbeddingSignature",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "SummaryAttempts",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "SummaryLeaseId",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "SummaryLockedUntilUtc",
                table: "documents");
        }
    }
}
