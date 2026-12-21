using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStructuredSpreadsheetRows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "spreadsheet_sheets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    NotebookId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    HeaderRow = table.Column<int>(type: "integer", nullable: false),
                    ColumnsJson = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_spreadsheet_sheets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_spreadsheet_sheets_documents_TenantId_NotebookId_DocumentId",
                        columns: x => new { x.TenantId, x.NotebookId, x.DocumentId },
                        principalTable: "documents",
                        principalColumns: new[] { "TenantId", "NotebookId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "spreadsheet_rows",
                columns: table => new
                {
                    SheetId = table.Column<Guid>(type: "uuid", nullable: false),
                    RowNumber = table.Column<int>(type: "integer", nullable: false),
                    NodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    CellsJson = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_spreadsheet_rows", x => new { x.SheetId, x.RowNumber });
                    table.ForeignKey(
                        name: "FK_spreadsheet_rows_spreadsheet_sheets_SheetId",
                        column: x => x.SheetId,
                        principalTable: "spreadsheet_sheets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_spreadsheet_rows_NodeId",
                table: "spreadsheet_rows",
                column: "NodeId");

            migrationBuilder.CreateIndex(
                name: "IX_spreadsheet_sheets_DocumentId_Name",
                table: "spreadsheet_sheets",
                columns: new[] { "DocumentId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_spreadsheet_sheets_TenantId_NotebookId_DocumentId",
                table: "spreadsheet_sheets",
                columns: new[] { "TenantId", "NotebookId", "DocumentId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "spreadsheet_rows");

            migrationBuilder.DropTable(
                name: "spreadsheet_sheets");
        }
    }
}
