using System.Collections.Frozen;
using System.Diagnostics;
using System.Text.Json;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace DocMind.IntegrationTests;

public sealed class PromptRegistryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task CliRequiresItsOwnConnection(string? value)
    {
        var result = await ListFromDllAsync(value, "invalid=SECRET_SENTINEL");
        Assert.Equal((1, "operator_connection_missing"), result);
    }

    private static async Task<(int Status, string Output)> ListFromDllAsync(string? connection, string other)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "DocMind.Api.dll"), "prompts", "list" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var key in start.Environment.Keys.ToArray())
            if (key is not ("PATH" or "HOME" or "DOTNET_ROOT" or "SystemRoot" or "TEMP" or "TMP"))
                start.Environment.Remove(key);
        start.Environment["ConnectionStrings__DefaultConnection"] = other;
        start.Environment["DOCMIND_PROMPT_CONNECTION"] = other;
        if (connection is not null) start.Environment["ConnectionStrings__PromptOperator"] = connection;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(deadline.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(string.IsNullOrWhiteSpace(await stderr));
        var output = (await stdout).Trim();
        Assert.False(output.Contains("SECRET_SENTINEL", StringComparison.Ordinal) ||
            output.Contains(other, StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(connection) && output.Contains(connection, StringComparison.Ordinal)));
        return (process.ExitCode, output);
    }

    [Theory]
    [InlineData("unknown", "x", null)]
    [InlineData("chat.answer", " ", null)]
    [InlineData("chat.answer", "{{history}}", null)]
    [InlineData("chat.answer", "{document}", null)]
    [InlineData("retrieval.rerank", "no count", null)]
    [InlineData("retrieval.rerank", "{{topK}} {{topK}}", null)]
    [InlineData("eval.grounding", "judge", "{{claimCount}}")]
    [InlineData("eval.grounding", "judge", null)]
    public void RejectsInvalidTemplates(string task, string body, string? correction)
        => Assert.Throws<InvalidDataException>(() => new PromptTemplate(body, correction).ValidateAndHash(task));

    [Fact]
    public async Task EveryTaskHasAnIsolatedScriptedComparison()
    {
        var active = await FixedPromptSource.FromSeed().ReadAsync(default);
        Assert.Equal(18, active.Count);
        foreach (var original in active.Values)
        {
            var template = original.Template with { Body = original.Template.Body + "\nDraft instruction." };
            var draft = original with { Template = template, Hash = template.ValidateAndHash(original.Task), Version = 2 };
            var report = await PromptComparison.RunAsync(active, draft, null, "Scripted", "fixture-v1", default);
            Assert.True(report.Passed, original.Task);
            Assert.Equal("scripted", report.Mode);
            Assert.Contains("fake replies", report.Scope);
            Assert.Contains("cost", report.Unmeasured);
            Assert.All(report.Active.Checks, check =>
            {
                Assert.Equal("scripted", check.Mode);
                Assert.Null(check.ExpectedOutput);
                Assert.NotNull(check.CostUnavailable);
            });
            Assert.Equal(4, report.Active.Checks.Count);
            Assert.Equal(4, report.Draft.Checks.Count);
            Assert.Equal(original.Hash, report.Active.Hash);
            Assert.Equal(draft.Hash, report.Draft.Hash);
            Assert.All(report.Draft.Checks, result => Assert.Null(result.Cost));
            Assert.DoesNotContain("CANARY_712", JsonSerializer.Serialize(report));
        }
    }

    [PostgresFact]
    public async Task PublicationIsReviewedAtomicAndVisibleToNewRequestsOnBothReplicas()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var database = "registry_" + suffix;
        var runtime = "reader_" + suffix;
        var editor = "editor_" + suffix;
        var publisher = "publisher_" + suffix;
        var evaluator = "evaluator_" + suffix;
        var password = Guid.NewGuid().ToString("N");
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("DOCMIND_TEST_POSTGRES"))
        {
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, $"CREATE DATABASE {database}");
        try
        {
            settings.Database = database;
            var options = new DbContextOptionsBuilder<DocMindDbContext>()
                .UseNpgsql(settings.ConnectionString, pg => pg.UseVector()).Options;
            await using var context = new DocMindDbContext(options, new MutableTenantContext());
            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync();
            await migrator.MigrateAsync("20261222000600_AddDurableDocumentVersions");
            var tenant = Guid.NewGuid();
            var existing = new EvalRun { TenantId = tenant, Provider = "Mock", ReportJson = """{"TotalQueries":1,"Cases":[]}""" };
            context.EvalRuns.Add(existing);
            await context.SaveChangesAsync();
            // Insert legacy pre-multi-user notebook row using only the columns present at 20261222000600_AddDurableDocumentVersions.
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO notebooks ("Id", "TenantId", "Title", "CreatedAtUtc")
                VALUES ({Guid.NewGuid()}, {tenant}, {"Existing"}, {DateTimeOffset.UtcNow})
                """);
            context.ChangeTracker.Clear();
            await migrator.MigrateAsync();
            Assert.Equal(tenant, (await context.Notebooks.IgnoreQueryFilters().SingleAsync()).TenantId);
            var reportJson = (await context.EvalRuns.IgnoreQueryFilters().SingleAsync()).ReportJson;
            Assert.Equal(1, JsonSerializer.Deserialize<EvalReport>(reportJson)!.TotalQueries);
            await using var owner = new NpgsqlConnection(settings.ConnectionString);
            await owner.OpenAsync();
            await ExecuteAsync(owner, $"""
                CREATE ROLE {runtime} LOGIN PASSWORD '{password}';
                CREATE ROLE {editor} LOGIN PASSWORD '{password}';
                CREATE ROLE {publisher} LOGIN PASSWORD '{password}';
                CREATE ROLE {evaluator} LOGIN PASSWORD '{password}';
                GRANT USAGE ON SCHEMA docmind_prompts TO {runtime}, {editor}, {evaluator}, {publisher};
                GRANT SELECT ON docmind_prompts.active TO {runtime}, {evaluator};
                GRANT SELECT ON docmind_prompts.versions, docmind_prompts.heads TO {editor}, {evaluator}, {publisher};
                GRANT SELECT (task,version) ON docmind_prompts.activations TO {editor}, {publisher};
                GRANT SELECT ON docmind_prompts.reports TO {publisher};
                GRANT EXECUTE ON FUNCTION docmind_prompts.draft TO {editor};
                GRANT EXECUTE ON FUNCTION docmind_prompts.activate TO {publisher};
                GRANT EXECUTE ON FUNCTION docmind_prompts.record_report TO {evaluator};
                """);
            string Connect(string role) => new NpgsqlConnectionStringBuilder(settings.ConnectionString)
                { Username = role, Password = password }.ConnectionString;
            var author = Connect(editor);
            var writer = Connect(publisher);
            var reviewer = Connect(evaluator);
            var reader = Connect(runtime);
            Assert.Equal((1, "operator_connection_missing"), await ListFromDllAsync(null, author));
            Assert.Equal((1, "operator_access_denied"), await ListFromDllAsync(reader, author));
            var authorized = await ListFromDllAsync(author, reader);
            Assert.Equal(0, authorized.Status);
            Assert.Equal(18, JsonSerializer.Deserialize<JsonElement>(authorized.Output).GetArrayLength());
            var time = new Clock();
            using var first = new PostgresPromptSource(reader, time, 30, NullLogger<PostgresPromptSource>.Instance);
            using var second = new PostgresPromptSource(reader, time, 5, NullLogger<PostgresPromptSource>.Instance);
            var slowClock = new Clock { StepSeconds = 30 };
            using var slow = new PostgresPromptSource(reader, slowClock, 120, NullLogger<PostgresPromptSource>.Instance);
            await Assert.ThrowsAsync<PromptUnavailableException>(() => Pin(slow).GetAsync("chat.answer", default));
            slowClock.StepSeconds = 0;
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => slow.ReadAsync(default)));
            Assert.All(concurrent, set => Assert.Same(concurrent[0], set));
            Assert.Equal(18, concurrent[0].Count);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.ReadAsync(new(true)));
            var seed = await FixedPromptSource.FromSeed().ReadAsync(default);
            var snapshot = await first.ReadAsync(default);
            Assert.Equal(18, snapshot.Count);
            foreach (var pair in seed) Assert.Equal(pair.Value, snapshot[pair.Key]);
            const string task = "chat.answer";
            var pinned = Pin(first);
            var baseline = await pinned.GetAsync(task, default);
            Assert.Equal(baseline, await Pin(second).GetAsync(task, default));
            const string draft = """{"body":"Revised policy."}""";
            Assert.Equal("operator_access_denied", await Run(reader, "draft chat.answer", draft, 1));
            Assert.Equal("operator_access_denied", await Run(writer, "compare chat.answer 1", "", 1));
            await Run(author, "list");
            await Run(author, "draft chat.answer", draft);
            await Run(author, "draft chat.answer", """{"body":"Other policy."}""");
            await Run(author, "draft chat.answer", """{"body":"{{history}}"}""", 1);
            Assert.Equal(baseline, (await second.ReadAsync(default))[task].Template);
            await using var direct = new NpgsqlConnection(writer);
            await direct.OpenAsync();
            await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(direct, "UPDATE docmind_prompts.heads SET version=2"));
            await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(owner, "UPDATE docmind_prompts.versions SET body='x'"));
            await Run(writer, $"rollback chat.answer 2 1 {Guid.NewGuid()}", "", 1);
            await Run(writer, $"publish chat.answer 2 1 {Guid.NewGuid()} --reviewed {Guid.NewGuid()}", "", 1);

            var report = await Run(reviewer, "compare chat.answer 2");
            var reportId = JsonSerializer.Deserialize<JsonElement>(report).GetProperty("id").GetGuid();
            await CheckTrustBoundaryAsync(reader, author, reviewer, writer, reportId);
            Assert.DoesNotContain("Revised policy.", await Run(writer, $"report {reportId}"));
            await Run(writer, $"publish chat.answer 3 1 {Guid.NewGuid()} --reviewed {reportId}", "", 1);
            await ExecuteAsync(owner, """
                ALTER TABLE docmind_prompts.activations ADD CONSTRAINT simulated_error CHECK (revision < 2);
                """);
            await Run(writer, $"publish chat.answer 2 1 {Guid.NewGuid()} --reviewed {reportId}", "", 1);
            Assert.Equal(1L, await new NpgsqlCommand("SELECT revision FROM docmind_prompts.heads WHERE task='chat.answer'", owner).ExecuteScalarAsync());
            await ExecuteAsync(owner, "ALTER TABLE docmind_prompts.activations DROP CONSTRAINT simulated_error");

            var attempts = Enumerable.Range(0, 2).Select(_ => $"publish chat.answer 2 1 {Guid.NewGuid()} --reviewed {reportId}").ToArray();
            var results = await Task.WhenAll(attempts.Select(cmd => Run(writer, cmd, "", null)));
            var success = Assert.Single(results, result => result.StartsWith('{'));
            Assert.Contains("conflict_or_invalid_review", results);
            Assert.Equal(success, await Run(writer, attempts[Array.IndexOf(results, success)]));
            await migrator.MigrateAsync();
            time.Advance(5);
            Assert.Equal("Revised policy.", (await Pin(second).GetAsync(task, default)).Body);
            Assert.Equal(baseline, await Pin(first).GetAsync(task, default));
            time.Advance(25);
            Assert.Equal("Revised policy.", (await Pin(first).GetAsync(task, default)).Body);
            Assert.Equal(baseline, await pinned.GetAsync(task, default));
            var newer = Pin(first);
            await newer.GetAsync(task, default);
            await Run(writer, $"rollback chat.answer 1 2 {Guid.NewGuid()}");
            await Run(writer, $"publish chat.answer 2 3 {Guid.NewGuid()} --reviewed {reportId}", "", 1);
            time.Advance(30);
            Assert.Equal(3, (await first.ReadAsync(default))[task].Revision);
            Assert.Equal(baseline, await Pin(second).GetAsync(task, default));
            Assert.Equal("Revised policy.", (await newer.GetAsync(task, default)).Body);
            var refreshed = JsonSerializer.Deserialize<JsonElement>(await Run(reviewer, "compare chat.answer 2"));
            var republishId = Guid.NewGuid();
            var freshId = refreshed.GetProperty("id").GetGuid();
            await Run(writer, $"publish chat.answer 2 3 {republishId} --reviewed {freshId}");
            await Run(writer, $"rollback chat.answer 1 4 {republishId}", "", 1);
            await Run(writer, $"rollback studio.audio 2 1 {Guid.NewGuid()}", "", 1);
            await Run(writer, $"rollback chat.answer 1 4 {Guid.NewGuid()}");

            await ExecuteAsync(owner, $"REVOKE SELECT ON docmind_prompts.active FROM {runtime}");
            time.Advance(30);
            await Assert.ThrowsAsync<PromptUnavailableException>(() => Pin(first).GetAsync(task, default));
            await ExecuteAsync(owner, $"GRANT SELECT ON docmind_prompts.active TO {runtime}");
            Assert.Equal(baseline, await Pin(first).GetAsync(task, default));
            await ExecuteAsync(owner, """
                CREATE OR REPLACE VIEW docmind_prompts.active AS
                    SELECT task, version, revision, body, correction, CASE WHEN task='chat.answer' THEN 'bad' ELSE hash END AS hash
                    FROM docmind_prompts.heads JOIN docmind_prompts.versions USING (task, version)
                """);
            time.Advance(30);
            await Assert.ThrowsAsync<PromptUnavailableException>(() => Pin(first).GetAsync(task, default));
            Assert.Equal(seed["studio.audio"].Template, await Pin(first).GetAsync("studio.audio", default));
            await ExecuteAsync(owner, """
                CREATE OR REPLACE VIEW docmind_prompts.active AS
                    SELECT task, version, revision, body, correction, hash
                    FROM docmind_prompts.heads JOIN docmind_prompts.versions USING (task, version)
                """);
            await ExecuteAsync(owner, "DELETE FROM docmind_prompts.heads WHERE task='chat.answer'");
            time.Advance(30);
            await Assert.ThrowsAsync<PromptUnavailableException>(() => Pin(first).GetAsync(task, default));
            Assert.Equal(seed["studio.audio"].Template, await Pin(first).GetAsync("studio.audio", default));
            await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261222000600_AddDurableDocumentVersions"));
        }
        finally
        {
            await ExecuteAsync(admin, $"DROP DATABASE {database} WITH (FORCE)");
            await ExecuteAsync(admin, $"DROP ROLE IF EXISTS {editor}, {evaluator}, {runtime}, {publisher}");
        }
    }

    private static async Task CheckTrustBoundaryAsync(string reader, string author, string evaluator,
        string publisher, Guid reviewed)
    {
        var supplied = Guid.NewGuid();
        var record = $"""
            SELECT docmind_prompts.record_report('{supplied}', 'chat.answer', 3, 1,
                '{PromptComparison.Digest}', {PromptTemplate.Contract}, true, jsonb_build_object())
            """;
        var activate = $"""
            SELECT docmind_prompts.activate(gen_random_uuid(), 'chat.answer', 2, 1,
                '{reviewed}', '{PromptComparison.Digest}', {PromptTemplate.Contract})
            """;
        foreach (var login in new[] { reader, author, evaluator, publisher })
        {
            await using var connection = new NpgsqlConnection(login);
            await connection.OpenAsync();
            async Task Denied(string sql)
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, sql));
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
            }
            await Denied("UPDATE docmind_prompts.heads SET version=2 WHERE task='chat.answer'");
            await Denied("INSERT INTO docmind_prompts.reports DEFAULT VALUES");
            if (login != evaluator) await Denied(record);
            if (login != publisher) await Denied(activate);
            if (login != author) await Denied("SELECT docmind_prompts.draft('chat.answer','draft',NULL)");
        }

        // A trusted evaluator can attest success without running fixtures. This is an explicit trust boundary.
        await using var reporter = new NpgsqlConnection(evaluator);
        await reporter.OpenAsync();
        await ExecuteAsync(reporter, record);
        var row = JsonSerializer.Deserialize<JsonElement>(await Run(publisher, $"report {supplied}"));
        Assert.True(row.GetProperty("passed").GetBoolean());
        Assert.Empty(row.GetProperty("results").EnumerateObject());
        Assert.Equal(reporter.UserName, row.GetProperty("evaluator").GetString());
        var failed = Guid.NewGuid();
        await ExecuteAsync(reporter, record.Replace(supplied.ToString(), failed.ToString()).Replace("true,", "false,"));
        await Run(publisher, $"publish chat.answer 3 1 {Guid.NewGuid()} --reviewed {failed}", "", 1);
    }

    [Fact]
    public async Task PromptSession_DoesNotPoisonSession_WhenFirstCallerCancelsOrFails()
    {
        var seed = FixedPromptSource.FromSeed();
        var calls = 0;
        var source = new DelegatingPromptSource(async ct =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new TimeoutException("Transient DB timeout");
            return await seed.ReadAsync(ct);
        });
        var session = Pin(source);

        await Assert.ThrowsAsync<TimeoutException>(() => session.PinAsync("query.rewrite", CancellationToken.None));

        var recovered = await session.PinAsync("chat.answer", CancellationToken.None);
        Assert.Equal("chat.answer", recovered.Task);
    }

    [PostgresFact]
    public async Task PostgresPromptSource_ServesStaleSnapshotWithinGraceWindow_WhenRefreshFails()
    {
        using var database = TestPostgresDatabase.Create();
        var clock = new Clock();
        using var healthy = new PostgresPromptSource(database.ConnectionString, clock, 1, NullLogger<PostgresPromptSource>.Instance);
        var initial = await healthy.ReadAsync(CancellationToken.None);
        Assert.True(initial.ContainsKey("chat.answer"));

        // Simulate transient DB failure after TTL expires by dropping the schema/table or using a source that swapped connection
        // Here we test PostgresPromptSource via a failing connection string after priming? Better: drop/rename or use a bad host?
        // Actually we can rename table temporarily or revoke, OR even simpler: test with a bad host? No, initial load needs real DB.
        // We can drop docmind_prompts.active view temporarily, read stale, then recreate!
        await using var adminConn = new NpgsqlConnection(database.ConnectionString);
        await adminConn.OpenAsync();
        await ExecuteAsync(adminConn, "ALTER VIEW docmind_prompts.active RENAME TO active_hidden");
        try
        {
            clock.Advance(35); // Past 1s TTL, well within 15m grace window
            var stale = await healthy.ReadAsync(CancellationToken.None);
            Assert.True(stale.ContainsKey("chat.answer"));

            clock.Advance(16 * 60); // Past 15m grace window
            var expired = await healthy.ReadAsync(CancellationToken.None);
            Assert.Empty(expired);
        }
        finally
        {
            await ExecuteAsync(adminConn, "ALTER VIEW docmind_prompts.active_hidden RENAME TO active");
        }
    }

    private sealed class DelegatingPromptSource(Func<CancellationToken, Task<FrozenDictionary<string, PromptVersion>>> fn) : IPromptSource
    {
        public Task<FrozenDictionary<string, PromptVersion>> ReadAsync(CancellationToken ct) => fn(ct);
    }

    private static PromptSession Pin(IPromptSource source) => new(source, NullLogger<PromptSession>.Instance, "Mock", "Mock");

    private static async Task<string> Run(string connection, string command, string input = "", int? expected = 0)
    {
        using var output = new StringWriter();
        using var configuration = new ConfigurationManager { ["ConnectionStrings:PromptOperator"] = connection };
        var status = await PromptOperator.RunAsync(command.Split(' '), configuration, new StringReader(input), output, default);
        if (expected.HasValue) Assert.True(status == expected, $"{command.Split(' ')[0]} returned {status} {output}");
        return output.ToString().Trim();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public int StepSeconds { get; set; }
        public override long GetTimestamp() => Interlocked.Add(ref ticks, TimeSpan.FromSeconds(StepSeconds).Ticks);
        public void Advance(int seconds) => ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }
}
