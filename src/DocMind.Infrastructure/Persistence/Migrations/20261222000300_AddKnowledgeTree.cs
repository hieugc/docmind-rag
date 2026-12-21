using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddKnowledgeTree : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:ltree", ",,")
                .Annotation("Npgsql:PostgresExtension:vector", ",,")
                .OldAnnotation("Npgsql:PostgresExtension:vector", ",,");

            migrationBuilder.AddColumn<bool>(
                name: "SummaryPending",
                table: "documents",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "TreeRevision",
                table: "documents",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<Guid>(
                name: "NodeId",
                table: "document_chunks",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_documents_TenantId_NotebookId_Id",
                table: "documents",
                columns: new[] { "TenantId", "NotebookId", "Id" });

            migrationBuilder.CreateTable(
                name: "document_nodes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    NotebookId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Path = table.Column<string>(type: "ltree", nullable: false),
                    NodeType = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Depth = table.Column<int>(type: "integer", nullable: false),
                    OrderIndex = table.Column<int>(type: "integer", nullable: false),
                    SummaryText = table.Column<string>(type: "text", nullable: true),
                    SummaryEmbedding = table.Column<Vector>(type: "vector(1536)", nullable: true),
                    SourceMetaJson = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_document_nodes", x => x.Id);
                    table.UniqueConstraint("AK_document_nodes_DocumentId_Id", x => new { x.DocumentId, x.Id });
                    table.ForeignKey(
                        name: "FK_document_nodes_document_nodes_DocumentId_ParentId",
                        columns: x => new { x.DocumentId, x.ParentId },
                        principalTable: "document_nodes",
                        principalColumns: new[] { "DocumentId", "Id" });
                    table.ForeignKey(
                        name: "FK_document_nodes_documents_TenantId_NotebookId_DocumentId",
                        columns: x => new { x.TenantId, x.NotebookId, x.DocumentId },
                        principalTable: "documents",
                        principalColumns: new[] { "TenantId", "NotebookId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_document_chunks_DocumentId_NodeId",
                table: "document_chunks",
                columns: new[] { "DocumentId", "NodeId" });

            migrationBuilder.CreateIndex(
                name: "IX_document_nodes_DocumentId_ParentId",
                table: "document_nodes",
                columns: new[] { "DocumentId", "ParentId" });

            migrationBuilder.CreateIndex(
                name: "IX_document_nodes_Path",
                table: "document_nodes",
                column: "Path")
                .Annotation("Npgsql:IndexMethod", "gist");

            migrationBuilder.CreateIndex(
                name: "IX_document_nodes_SummaryEmbedding",
                table: "document_nodes",
                column: "SummaryEmbedding")
                .Annotation("Npgsql:IndexMethod", "hnsw")
                .Annotation("Npgsql:IndexOperators", new[] { "vector_cosine_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_document_nodes_TenantId_NotebookId_DocumentId",
                table: "document_nodes",
                columns: new[] { "TenantId", "NotebookId", "DocumentId" });

            migrationBuilder.AddForeignKey(
                name: "FK_document_chunks_document_nodes_DocumentId_NodeId",
                table: "document_chunks",
                columns: new[] { "DocumentId", "NodeId" },
                principalTable: "document_nodes",
                principalColumns: new[] { "DocumentId", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_document_chunks_document_nodes_DocumentId_NodeId",
                table: "document_chunks");

            migrationBuilder.DropTable(
                name: "document_nodes");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_documents_TenantId_NotebookId_Id",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "IX_document_chunks_DocumentId_NodeId",
                table: "document_chunks");

            migrationBuilder.DropColumn(
                name: "SummaryPending",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "TreeRevision",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "NodeId",
                table: "document_chunks");

            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:vector", ",,")
                .OldAnnotation("Npgsql:PostgresExtension:ltree", ",,")
                .OldAnnotation("Npgsql:PostgresExtension:vector", ",,");
        }
    }
}
