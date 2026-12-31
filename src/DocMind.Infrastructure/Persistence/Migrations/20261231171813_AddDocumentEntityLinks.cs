using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDocumentEntityLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "document_entity_links",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    NotebookId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentVersion = table.Column<int>(type: "integer", nullable: false),
                    ChunkId = table.Column<Guid>(type: "uuid", nullable: false),
                    NodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    EntityType = table.Column<int>(type: "integer", nullable: false),
                    NormalizedKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    DisplayValue = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    VendorHint = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    PageNumber = table.Column<int>(type: "integer", nullable: true),
                    SectionPath = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_document_entity_links", x => x.Id);
                    table.ForeignKey(
                        name: "FK_document_entity_links_documents_TenantId_NotebookId_Documen~",
                        columns: x => new { x.TenantId, x.NotebookId, x.DocumentId },
                        principalTable: "documents",
                        principalColumns: new[] { "TenantId", "NotebookId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_document_entity_links_DocumentId_ChunkId",
                table: "document_entity_links",
                columns: new[] { "DocumentId", "ChunkId" });

            migrationBuilder.CreateIndex(
                name: "IX_document_entity_links_TenantId_NotebookId_DocumentId",
                table: "document_entity_links",
                columns: new[] { "TenantId", "NotebookId", "DocumentId" });

            migrationBuilder.CreateIndex(
                name: "IX_document_entity_links_TenantId_NotebookId_EntityType_Normal~",
                table: "document_entity_links",
                columns: new[] { "TenantId", "NotebookId", "EntityType", "NormalizedKey" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "document_entity_links");
        }
    }
}
