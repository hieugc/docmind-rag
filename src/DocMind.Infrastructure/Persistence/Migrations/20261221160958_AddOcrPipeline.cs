using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOcrPipeline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsOcr",
                table: "document_chunks",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "NeedsReview",
                table: "document_chunks",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<double>(
                name: "OcrConfidence",
                table: "document_chunks",
                type: "double precision",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsOcr",
                table: "document_chunks");

            migrationBuilder.DropColumn(
                name: "NeedsReview",
                table: "document_chunks");

            migrationBuilder.DropColumn(
                name: "OcrConfidence",
                table: "document_chunks");
        }
    }
}
