using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSystemSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "system_settings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    RenderScalePx = table.Column<int>(type: "integer", nullable: true),
                    PopplerTimeoutSeconds = table.Column<int>(type: "integer", nullable: true),
                    LayoutConfidenceThreshold = table.Column<double>(type: "double precision", nullable: true),
                    RegionCropPaddingPx = table.Column<int>(type: "integer", nullable: true),
                    MaxRegionsPerBatch = table.Column<int>(type: "integer", nullable: true),
                    MaxRegionsPerPage = table.Column<int>(type: "integer", nullable: true),
                    NeedsReviewThreshold = table.Column<double>(type: "double precision", nullable: true),
                    VisionOcrTimeoutSeconds = table.Column<int>(type: "integer", nullable: true),
                    MaxOcrParallelism = table.Column<int>(type: "integer", nullable: true),
                    MaxOcrPagesPerFile = table.Column<int>(type: "integer", nullable: true),
                    MaxOcrPagesPerDay = table.Column<int>(type: "integer", nullable: true),
                    InspectorListLimit = table.Column<int>(type: "integer", nullable: true),
                    MaxDiagnosticsBytes = table.Column<long>(type: "bigint", nullable: true),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_system_settings", x => x.Id);
                    table.CheckConstraint("CK_system_settings_singleton", "\"Id\" = 1");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "system_settings");
        }
    }
}
