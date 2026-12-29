using System.Net;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace DocMind.IntegrationTests;

public sealed class PostgresIngestionSecurityTests
{
    [PostgresFact]
    public async Task ProductionStartupLeavesMigrationHistoryToSeparateStep()
    {
        var name = $"startup_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("DOCMIND_TEST_POSTGRES"))
            { Pooling = false };
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        await new NpgsqlCommand($"CREATE DATABASE {name}", admin).ExecuteNonQueryAsync();
        try
        {
            settings.Database = name;
            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(TestPdfEngine.Configure);
                TestPostgresDatabase.ConfigureEnforcedDefaults(builder);
                builder.UseEnvironment("Production")
                    .UseSetting("ConnectionStrings:DefaultConnection", settings.ConnectionString)
                    .UseSetting("Auth:SigningKey", "isolated-integration-test-signing-key")
                    .UseSetting("Auth:AdminApiKey", "isolated-integration-test-admin-key-24b");
            });
            using var client = factory.CreateClient();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
            const string exists = """SELECT to_regclass('public."__EFMigrationsHistory"') IS NOT NULL""";
            Assert.Equal(false, await new NpgsqlCommand(exists, connection).ExecuteScalarAsync());
            var options = new DbContextOptionsBuilder<DocMindDbContext>()
                .UseNpgsql(settings.ConnectionString, pg => pg.UseVector()).Options;
            await using var db = new DocMindDbContext(options, new Tenant(Guid.NewGuid()));
            await db.Database.MigrateAsync();
            Assert.Equal(true, await new NpgsqlCommand(exists, connection).ExecuteScalarAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        }
        finally
        {
            await new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", admin).ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task ProbesTrackVectorAndStartupSwitchAndQuotaReservationIsAtomic()
    {
        var databaseName = $"docmind_ingestion_{Guid.NewGuid():N}";
        var adminSettings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("DOCMIND_TEST_POSTGRES"))
        {
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(adminSettings.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {databaseName}", admin))
            await create.ExecuteNonQueryAsync();

        try
        {
            var settings = new NpgsqlConnectionStringBuilder(adminSettings.ConnectionString) { Database = databaseName };
            var connection = settings.ConnectionString;
            using (var factory = CreateFactory(connection, migrate: false))
            using (var client = factory.CreateClient())
            {
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
            }

            var tenant = new Tenant(Guid.NewGuid());
            var dbOptions = new DbContextOptionsBuilder<DocMindDbContext>()
                .UseNpgsql(connection, npgsql => npgsql.UseVector()).Options;

            await using (var db = new DocMindDbContext(dbOptions, tenant))
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync("20261222000100_AddVectorHnswIndex");
                Assert.DoesNotContain("20261222000200_AddIngestionSecurity", await db.Database.GetAppliedMigrationsAsync());
                await migrator.MigrateAsync("20261222000200_AddIngestionSecurity");
                await migrator.MigrateAsync("20261222000100_AddVectorHnswIndex");
                Assert.DoesNotContain("20261222000200_AddIngestionSecurity", await db.Database.GetAppliedMigrationsAsync());
            }

            using (var factory = CreateFactory(connection, migrate: true))
            using (var client = factory.CreateClient())
            {
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
                var today = new DateOnly(2026, 12, 22);
                var reservations = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
                {
                    await using var db = new DocMindDbContext(dbOptions, tenant);
                    return await new PostgresDocumentStore(db, tenant).TryReservePageAsync(today, 4);
                }));
                Assert.Equal(4, reservations.Count(allowed => allowed));
                await using var nextDay = new DocMindDbContext(dbOptions, tenant);
                Assert.True(await new PostgresDocumentStore(nextDay, tenant).TryReservePageAsync(today.AddDays(1), 4));

                var other = new Tenant(Guid.NewGuid());
                await using var otherDb = new DocMindDbContext(dbOptions, other);
                Assert.True(await new PostgresDocumentStore(otherDb, other).TryReservePageAsync(today, 4));
            }
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {databaseName} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static WebApplicationFactory<Program> CreateFactory(string connection, bool migrate)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .ConfigureServices(TestPdfEngine.Configure)
            .UseSetting("Persistence:AutoMigrateOnStartup", migrate.ToString())
            .UseSetting("ConnectionStrings:DefaultConnection", connection)
            .UseSetting("Ai:Provider", "Mock")
            .UseSetting("Ai:ApiKey", "")
            .UseSetting("Auth:Mode", "Enforced"));

    private sealed record Tenant(Guid TenantId) : ITenantContext
    {
        public Guid? AccountId => null;
        public string Role => "Admin";
        public bool IsAdmin => true;
        public bool IsAuthenticated => true;
    }
}

public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOCMIND_TEST_POSTGRES")))
            Skip = "Set DOCMIND_TEST_POSTGRES to a disposable pgvector server.";
    }
}
