using Microsoft.EntityFrameworkCore.Migrations;

namespace DocMind.Infrastructure.Persistence.Migrations;

public partial class OptionalCjkTrigrams : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""
            DO $cjk$
            DECLARE schema_name text;
            BEGIN
                SELECT n.nspname INTO schema_name FROM pg_extension e
                    JOIN pg_namespace n ON n.oid=e.extnamespace WHERE e.extname='pg_trgm';
                IF FOUND THEN
                    EXECUTE format('CREATE INDEX "IX_document_chunks_Cjk" ON document_chunks USING gin ("Content" %I.gin_trgm_ops)', schema_name);
                END IF;
            END $cjk$;
            """);

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_document_chunks_Cjk";""");
}
