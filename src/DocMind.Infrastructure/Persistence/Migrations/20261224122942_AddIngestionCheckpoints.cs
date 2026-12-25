using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddIngestionCheckpoints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CheckpointJson",
                table: "ingestion_jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ProcessedPages",
                table: "ingestion_jobs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RouteSummaryJson",
                table: "ingestion_jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TotalPages",
                table: "ingestion_jobs",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CheckpointJson",
                table: "ingestion_jobs");

            migrationBuilder.DropColumn(
                name: "ProcessedPages",
                table: "ingestion_jobs");

            migrationBuilder.DropColumn(
                name: "RouteSummaryJson",
                table: "ingestion_jobs");

            migrationBuilder.DropColumn(
                name: "TotalPages",
                table: "ingestion_jobs");
        }
    }
}
