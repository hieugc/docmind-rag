using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspaceSoftDeleteAndModelRouting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ChatContextWindowTokens",
                table: "system_settings",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ChatMaxOutputTokens",
                table: "system_settings",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChatModel",
                table: "system_settings",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChatProvider",
                table: "system_settings",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmbeddingModel",
                table: "system_settings",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmbeddingProvider",
                table: "system_settings",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FullContextMaxTokens",
                table: "system_settings",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OcrModel",
                table: "system_settings",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OcrProvider",
                table: "system_settings",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedFromWorkspaceAtUtc",
                table: "documents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_documents_TenantId_NotebookId_DeletedFromWorkspaceAtUtc",
                table: "documents",
                columns: new[] { "TenantId", "NotebookId", "DeletedFromWorkspaceAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_documents_TenantId_NotebookId_DeletedFromWorkspaceAtUtc",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "ChatContextWindowTokens",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "ChatMaxOutputTokens",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "ChatModel",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "ChatProvider",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "EmbeddingModel",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "EmbeddingProvider",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "FullContextMaxTokens",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "OcrModel",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "OcrProvider",
                table: "system_settings");

            migrationBuilder.DropColumn(
                name: "DeletedFromWorkspaceAtUtc",
                table: "documents");
        }
    }
}
