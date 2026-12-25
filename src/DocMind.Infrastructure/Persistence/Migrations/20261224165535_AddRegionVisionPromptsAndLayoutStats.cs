using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRegionVisionPromptsAndLayoutStats : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LayoutStatsJson",
                table: "ingestion_jobs",
                type: "text",
                nullable: true);

            foreach (var pair in FixedPromptSource.RegionVisionSeeds)
            {
                var task = pair.Key.Replace("'", "''");
                var body = pair.Value.Replace("'", "''");
                migrationBuilder.Sql($"""
                    INSERT INTO docmind_prompts.versions(task, version, body, hash) VALUES ('{task}', 1, '{body}', '');
                    INSERT INTO docmind_prompts.heads VALUES ('{task}', 1, 1);
                    INSERT INTO docmind_prompts.activations(operation, task, revision, version, action)
                        VALUES(gen_random_uuid(), '{task}', 1, 1, 'seed');
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE docmind_prompts.heads, docmind_prompts.versions, docmind_prompts.activations IN ACCESS EXCLUSIVE MODE;
                DO $guard$
                BEGIN
                    IF EXISTS (SELECT FROM docmind_prompts.versions WHERE task IN ('ocr.vision.text','ocr.vision.table','ocr.vision.formula','ocr.vision.figure') AND version<>1)
                        OR EXISTS (SELECT FROM docmind_prompts.activations WHERE task IN ('ocr.vision.text','ocr.vision.table','ocr.vision.formula','ocr.vision.figure') AND action<>'seed')
                    THEN RAISE EXCEPTION 'Preserve region OCR prompt history before downgrade'; END IF;
                END $guard$;
                ALTER TABLE docmind_prompts.activations DISABLE TRIGGER audit_guard;
                DELETE FROM docmind_prompts.activations WHERE task IN ('ocr.vision.text','ocr.vision.table','ocr.vision.formula','ocr.vision.figure');
                ALTER TABLE docmind_prompts.activations ENABLE TRIGGER audit_guard;
                DELETE FROM docmind_prompts.heads WHERE task IN ('ocr.vision.text','ocr.vision.table','ocr.vision.formula','ocr.vision.figure');
                ALTER TABLE docmind_prompts.versions DISABLE TRIGGER version_guard;
                DELETE FROM docmind_prompts.versions WHERE task IN ('ocr.vision.text','ocr.vision.table','ocr.vision.formula','ocr.vision.figure');
                ALTER TABLE docmind_prompts.versions ENABLE TRIGGER version_guard;
                """);

            migrationBuilder.DropColumn(
                name: "LayoutStatsJson",
                table: "ingestion_jobs");
        }
    }
}
