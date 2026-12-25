using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddIngestionPipelineStages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CurrentStage",
                table: "ingestion_jobs",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StageProgressJson",
                table: "ingestion_jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StartStage",
                table: "ingestion_jobs",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CurrentStage",
                table: "ingestion_jobs");

            migrationBuilder.DropColumn(
                name: "StageProgressJson",
                table: "ingestion_jobs");

            migrationBuilder.DropColumn(
                name: "StartStage",
                table: "ingestion_jobs");
        }
    }
}
