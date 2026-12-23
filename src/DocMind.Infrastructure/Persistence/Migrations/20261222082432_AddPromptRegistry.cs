using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations;

public partial class AddPromptRegistry : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // These tables belong to a separate privileged schema. EF runtime access is through the active view.
        migrationBuilder.Sql("""
            CREATE SCHEMA docmind_prompts;
            REVOKE ALL ON SCHEMA docmind_prompts FROM PUBLIC;

            CREATE TABLE docmind_prompts.versions (
                task text NOT NULL,
                version bigint NOT NULL CHECK (version > 0),
                body text NOT NULL CHECK (length(btrim(body)) BETWEEN 1 AND 16384),
                correction text,
                hash text NOT NULL,
                author name NOT NULL DEFAULT session_user,
                created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                PRIMARY KEY (task, version),
                CHECK ((task = 'eval.grounding') = (correction IS NOT NULL)),
                CHECK (length(btrim(correction)) BETWEEN 1 AND 16384)
            );
            CREATE TABLE docmind_prompts.heads (
                task text PRIMARY KEY, version bigint NOT NULL, revision bigint NOT NULL CHECK (revision > 0),
                FOREIGN KEY (task, version) REFERENCES docmind_prompts.versions
            );
            CREATE VIEW docmind_prompts.active AS
                SELECT task, version, revision, body, correction, hash
                FROM docmind_prompts.heads JOIN docmind_prompts.versions USING (task, version);

            CREATE TABLE docmind_prompts.reports (
                id uuid PRIMARY KEY, task text NOT NULL, candidate bigint NOT NULL, previous bigint NOT NULL,
                revision bigint NOT NULL, candidate_hash text NOT NULL, previous_hash text NOT NULL,
                fixture text NOT NULL, contract integer NOT NULL, passed boolean NOT NULL, results jsonb NOT NULL,
                evaluator name NOT NULL DEFAULT session_user, created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                FOREIGN KEY (task, candidate) REFERENCES docmind_prompts.versions,
                FOREIGN KEY (task, previous) REFERENCES docmind_prompts.versions
            );
            CREATE TABLE docmind_prompts.activations (
                operation uuid PRIMARY KEY, task text NOT NULL, revision bigint NOT NULL, version bigint NOT NULL,
                action text NOT NULL, report uuid REFERENCES docmind_prompts.reports,
                actor name NOT NULL DEFAULT session_user, created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                UNIQUE (task, revision), FOREIGN KEY (task, version) REFERENCES docmind_prompts.versions
            );

            CREATE FUNCTION docmind_prompts.check_version() RETURNS trigger
            LANGUAGE plpgsql SET search_path = pg_catalog AS $check$
            DECLARE stripped text;
            BEGIN
                IF TG_OP <> 'INSERT' THEN RAISE EXCEPTION 'immutable record'; END IF;
                IF NEW.body !~ '[^[:space:]]' THEN RAISE EXCEPTION 'empty body'; END IF;
                stripped := NEW.body;
                IF NEW.task = 'retrieval.rerank' THEN
                    IF position('{{topK}}' in stripped) = 0 THEN RAISE EXCEPTION 'missing topK'; END IF;
                    stripped := regexp_replace(stripped, '\{\{topK\}\}', '');
                END IF;
                IF stripped ~ '[{}]' THEN RAISE EXCEPTION 'invalid body'; END IF;
                IF NEW.correction IS NOT NULL THEN
                    IF position('{{claimCount}}' in NEW.correction) = 0 OR position('{{passageCount}}' in NEW.correction) = 0
                    THEN RAISE EXCEPTION 'missing correction slots'; END IF;
                    stripped := regexp_replace(NEW.correction, '\{\{claimCount\}\}', '');
                    IF regexp_replace(stripped, '\{\{passageCount\}\}', '') ~ '[{}]' THEN RAISE EXCEPTION 'invalid correction'; END IF;
                END IF;
                NEW.hash := encode(sha256(convert_to('1:' || NEW.task || ':' ||
                    octet_length(convert_to(NEW.body, 'UTF8')) || ':' || NEW.body || ':' || coalesce(NEW.correction, ''), 'UTF8')), 'hex');
                RETURN NEW;
            END $check$;
            CREATE TRIGGER version_guard BEFORE INSERT OR UPDATE OR DELETE ON docmind_prompts.versions
                FOR EACH ROW EXECUTE FUNCTION docmind_prompts.check_version();
            CREATE TRIGGER report_guard BEFORE UPDATE OR DELETE ON docmind_prompts.reports
                FOR EACH ROW EXECUTE FUNCTION docmind_prompts.check_version();
            CREATE TRIGGER audit_guard BEFORE UPDATE OR DELETE ON docmind_prompts.activations
                FOR EACH ROW EXECUTE FUNCTION docmind_prompts.check_version();
            """);

        using var stream = typeof(AddPromptRegistry).Assembly.GetManifestResourceStream(
            "DocMind.Infrastructure.Persistence.Migrations.PromptSeedV1.json");
        using var reader = new StreamReader(stream);
        var seed = reader.ReadToEnd().Replace("'", "''");
        migrationBuilder.Sql($"""
            INSERT INTO docmind_prompts.versions(task, version, body, correction)
                SELECT key, 1, value->>'body', value->>'correction' FROM jsonb_each('{seed}'::jsonb);
            INSERT INTO docmind_prompts.heads SELECT task, 1, 1 FROM docmind_prompts.versions;
            INSERT INTO docmind_prompts.activations(operation, task, revision, version, action)
                SELECT gen_random_uuid(), task, 1, 1, 'seed' FROM docmind_prompts.heads;
            """);

        migrationBuilder.Sql("""
            CREATE FUNCTION docmind_prompts.draft(t text, content text, retry text) RETURNS bigint
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, docmind_prompts, pg_temp AS $draft$
            DECLARE next_version bigint;
            BEGIN
                PERFORM 1 FROM heads WHERE task = t FOR UPDATE;
                IF NOT FOUND THEN RAISE EXCEPTION 'unknown task'; END IF;
                SELECT max(version)+1 INTO next_version FROM versions WHERE task = t;
                INSERT INTO versions(task, version, body, correction) VALUES(t, next_version, content, retry);
                RETURN next_version;
            END $draft$;

            CREATE FUNCTION docmind_prompts.record_report(
                report_id uuid, t text, target bigint, expected bigint, digest text,
                contract_id integer, success boolean, details jsonb) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, docmind_prompts, pg_temp AS $report$
            BEGIN
                PERFORM 1 FROM heads WHERE task=t AND revision=expected FOR UPDATE;
                IF NOT FOUND THEN RAISE EXCEPTION 'stale comparison'; END IF;
                INSERT INTO reports(id, task, candidate, previous, revision, candidate_hash, previous_hash,
                                    fixture, contract, passed, results)
                    SELECT report_id, t, target, a.version, expected, v.hash, a.hash, digest, contract_id, success, details
                    FROM active a JOIN versions v ON v.task=a.task
                    WHERE a.task=t AND v.version=target AND target<>a.version;
                IF NOT FOUND THEN RAISE EXCEPTION 'invalid comparison'; END IF;
            END $report$;

            CREATE FUNCTION docmind_prompts.activate(
                op uuid, t text, target bigint, expected bigint, reviewed uuid, digest text, contract_id integer)
            RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, docmind_prompts, pg_temp AS $activate$
            DECLARE head heads%ROWTYPE; prior activations%ROWTYPE; event text;
            BEGIN
                SELECT * INTO STRICT head FROM heads WHERE task=t FOR UPDATE;
                SELECT * INTO prior FROM activations WHERE operation=op;
                IF FOUND THEN
                    IF prior.task=t AND prior.version=target AND prior.revision=expected+1
                       AND prior.report IS NOT DISTINCT FROM reviewed AND prior.actor=session_user
                       AND prior.action IN ('publish','rollback')
                    THEN RETURN prior.revision; END IF;
                    RAISE EXCEPTION 'operation conflict';
                END IF;
                IF head.revision<>expected OR head.version=target THEN RAISE EXCEPTION 'activation conflict'; END IF;
                IF reviewed IS NULL THEN
                    event := 'rollback';
                    PERFORM 1 FROM activations WHERE task=t AND version=target;
                    IF NOT FOUND THEN RAISE EXCEPTION 'target never active'; END IF;
                ELSE
                    event := 'publish';
                    PERFORM 1 FROM reports r JOIN active a ON a.task=r.task
                        JOIN versions v ON v.task=t AND v.version=target
                        WHERE r.id=reviewed AND r.task=t AND r.revision=expected AND r.previous=head.version
                          AND r.candidate=target AND r.candidate_hash=v.hash AND r.previous_hash=a.hash
                          AND r.fixture=digest AND r.contract=contract_id AND r.passed;
                    IF NOT FOUND THEN RAISE EXCEPTION 'valid reviewed comparison required'; END IF;
                END IF;
                UPDATE heads SET version=target, revision=expected+1 WHERE task=t;
                INSERT INTO activations(operation, task, revision, version, action, report)
                    VALUES(op, t, expected+1, target, event, reviewed);
                RETURN expected+1;
            END $activate$;

            REVOKE ALL ON ALL FUNCTIONS IN SCHEMA docmind_prompts FROM PUBLIC;
            REVOKE ALL ON ALL TABLES IN SCHEMA docmind_prompts FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $guard$
            BEGIN
                IF EXISTS (SELECT FROM docmind_prompts.versions WHERE version<>1)
                    OR EXISTS (SELECT FROM docmind_prompts.reports)
                    OR EXISTS (SELECT FROM docmind_prompts.activations WHERE action<>'seed')
                THEN RAISE EXCEPTION 'Preserve prompt history before downgrade'; END IF;
            END $guard$;
            DROP FUNCTION docmind_prompts.activate, docmind_prompts.record_report, docmind_prompts.draft;
            DROP VIEW docmind_prompts.active;
            DROP TABLE docmind_prompts.activations, docmind_prompts.reports, docmind_prompts.heads, docmind_prompts.versions;
            DROP FUNCTION docmind_prompts.check_version;
            DROP SCHEMA docmind_prompts;
            """);
    }
}
