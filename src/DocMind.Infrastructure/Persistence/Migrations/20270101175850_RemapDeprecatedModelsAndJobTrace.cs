using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemapDeprecatedModelsAndJobTrace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TraceParent",
                table: "ingestion_jobs",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            // Idempotently remap deprecated chat/OCR models within each provider family so
            // persisted system_settings rows never fail after the 2027-01-14 shutdown.
            migrationBuilder.Sql("""
                UPDATE system_settings
                SET "ChatModel" = 'gpt-6-luna',
                    "ChatProvider" = COALESCE(NULLIF("ChatProvider", ''), 'OpenAI')
                WHERE lower(trim("ChatModel")) IN ('gpt-4.1-mini', 'gpt-4.1', 'gpt-4o-mini');

                UPDATE system_settings
                SET "OcrModel" = 'gpt-6-luna',
                    "OcrProvider" = COALESCE(NULLIF("OcrProvider", ''), 'OpenAI')
                WHERE lower(trim("OcrModel")) IN ('gpt-4.1-mini', 'gpt-4.1', 'gpt-4o-mini');

                UPDATE system_settings
                SET "ChatModel" = 'gemini-3.5-flash-lite',
                    "ChatProvider" = COALESCE(NULLIF("ChatProvider", ''), 'Gemini')
                WHERE lower(trim("ChatModel")) = 'gemini-2.5-flash';

                UPDATE system_settings
                SET "OcrModel" = 'gemini-3.5-flash-lite',
                    "OcrProvider" = COALESCE(NULLIF("OcrProvider", ''), 'Gemini')
                WHERE lower(trim("OcrModel")) = 'gemini-2.5-flash';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TraceParent",
                table: "ingestion_jobs");
        }
    }
}
