using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OptionalUnaccentTrigrams : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql("""
                DO $trgm$
                DECLARE schema_name text;
                BEGIN
                    SELECT n.nspname INTO schema_name FROM pg_extension e
                        JOIN pg_namespace n ON n.oid=e.extnamespace WHERE e.extname='pg_trgm';
                    IF FOUND THEN
                        EXECUTE format('CREATE INDEX IF NOT EXISTS "IX_document_chunks_Content_unaccent_trgm" ON document_chunks USING gin (public.immutable_unaccent("Content") %I.gin_trgm_ops)', schema_name);
                    END IF;
                END $trgm$;
                """);

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_document_chunks_Content_unaccent_trgm";""");
    }
}
