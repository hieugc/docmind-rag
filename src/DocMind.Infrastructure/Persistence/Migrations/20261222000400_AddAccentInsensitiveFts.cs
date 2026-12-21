using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAccentInsensitiveFts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $migration$
                DECLARE
                    extension_schema text;
                    installed_here boolean;
                BEGIN
                    installed_here := NOT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'unaccent');
                    IF installed_here THEN
                        CREATE EXTENSION unaccent WITH SCHEMA public;
                    END IF;

                    SELECT namespace.nspname INTO STRICT extension_schema
                    FROM pg_extension extension
                    JOIN pg_namespace namespace ON namespace.oid = extension.extnamespace
                    WHERE extension.extname = 'unaccent';

                    EXECUTE format($definition$
                        CREATE FUNCTION public.immutable_unaccent(text)
                        RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
                        SET search_path TO pg_catalog
                        AS $body$
                            SELECT %I.unaccent(%L::regdictionary, pg_catalog.normalize($1))
                        $body$
                    $definition$, extension_schema, format('%I.unaccent', extension_schema));

                    IF installed_here THEN
                        COMMENT ON FUNCTION public.immutable_unaccent(text) IS 'DocMind migration owns unaccent';
                    END IF;
                END $migration$;

                CREATE INDEX "IX_document_chunks_Content_unaccent"
                ON document_chunks USING gin (to_tsvector('simple', public.immutable_unaccent("Content")));
                """);

            migrationBuilder.AddColumn<double>(
                name: "CitationAccuracy",
                table: "eval_runs",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "FaithfulnessScore",
                table: "eval_runs",
                type: "double precision",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP INDEX "IX_document_chunks_Content_unaccent";
                DO $migration$
                DECLARE
                    installed_here boolean;
                BEGIN
                    installed_here := obj_description('public.immutable_unaccent(text)'::regprocedure, 'pg_proc')
                        = 'DocMind migration owns unaccent';
                    DROP FUNCTION public.immutable_unaccent(text);
                    IF installed_here THEN
                        DROP EXTENSION unaccent;
                    END IF;
                END $migration$;
                """);

            migrationBuilder.DropColumn(
                name: "CitationAccuracy",
                table: "eval_runs");

            migrationBuilder.DropColumn(
                name: "FaithfulnessScore",
                table: "eval_runs");
        }
    }
}
