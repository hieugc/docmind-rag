using System.Collections.Concurrent;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace DocMind.IntegrationTests;

internal sealed class TestPostgresDatabase : IDisposable
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly ConcurrentDictionary<string, byte> ActiveDatabases = new(StringComparer.Ordinal);
    private static string? _templateName;
    private static string? _adminConnectionString;

    public string ConnectionString { get; }
    public string AdminConnectionString => _adminConnection;

    private readonly string _adminConnection;
    private readonly string _databaseName;
    private int _disposed;

    private TestPostgresDatabase(string adminConnection, string databaseName, string connectionString)
    {
        _adminConnection = adminConnection;
        _databaseName = databaseName;
        ConnectionString = connectionString;
    }

    public static TestPostgresDatabase Create()
    {
        var raw = Environment.GetEnvironmentVariable("DOCMIND_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("Set DOCMIND_TEST_POSTGRES to a running PostgreSQL+pgvector server.");

        Gate.Wait();
        try
        {
            EnsureTemplate(raw);
            var dbName = $"docmind_t_{Guid.NewGuid():N}";
            using var admin = new NpgsqlConnection(_adminConnectionString);
            admin.Open();
            using (var create = new NpgsqlCommand($"CREATE DATABASE \"{dbName}\" TEMPLATE \"{_templateName}\"", admin))
                create.ExecuteNonQuery();

            var appBuilder = new NpgsqlConnectionStringBuilder(raw) { Database = dbName, Pooling = false };
            ActiveDatabases.TryAdd(dbName, 0);
            return new TestPostgresDatabase(_adminConnectionString!, dbName, appBuilder.ConnectionString);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static void AddPostgresStores(IServiceCollection services, string connectionString, bool includeDurableStore = true)
    {
        services.AddDbContext<DocMindDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql => npgsql.UseVector()));
        services.AddScoped<PostgresDocumentStore>();
        services.AddScoped<IDocumentStore>(sp => sp.GetRequiredService<PostgresDocumentStore>());
        services.AddScoped<IOcrCacheStore>(sp => sp.GetRequiredService<PostgresDocumentStore>());
        services.AddScoped<IOcrUsageStore>(sp => sp.GetRequiredService<PostgresDocumentStore>());
        services.AddScoped<IPageChunkStore>(sp => sp.GetRequiredService<PostgresDocumentStore>());
        services.AddScoped<IDocumentTreeStore>(sp => sp.GetRequiredService<PostgresDocumentStore>());
        if (includeDurableStore)
            services.AddScoped<IDurableIngestionStore>(sp => sp.GetRequiredService<PostgresDocumentStore>());
        services.AddScoped<IStructuredTableStore>(sp => sp.GetRequiredService<PostgresDocumentStore>());
    }

    public static void ConfigureEnforcedDefaults(IWebHostBuilder builder)
    {
        builder.UseSetting("Ai:Provider", "Mock");
        builder.UseSetting("Ai:ApiKey", "");
        builder.UseSetting("Persistence:AutoMigrateOnStartup", "false");
        builder.UseSetting("Auth:Mode", "Enforced");
        builder.UseSetting("Auth:AdminApiKey", "test-admin-key");
    }

    public static void ConfigureWebHost(IWebHostBuilder builder, bool enforcedAuth)
    {
        var db = Create();
        builder.UseSetting("Ai:Provider", "Mock");
        builder.UseSetting("Ai:ApiKey", "");
        builder.UseSetting("Persistence:AutoMigrateOnStartup", "false");
        builder.UseSetting("ConnectionStrings:DefaultConnection", db.ConnectionString);
        if (enforcedAuth)
        {
            builder.UseSetting("Auth:Mode", "Enforced");
            builder.UseSetting("Auth:AdminApiKey", "test-admin-key");
        }
        builder.ConfigureServices(services =>
        {
            TestPdfEngine.Configure(services);
            services.AddSingleton(db);
            // DI does not dispose pre-built AddSingleton instances; hosted service ensures WebApplicationFactory teardown disposes db.
            services.AddSingleton<IHostedService>(_ => new DatabaseLifetimeGuard(db));
        });
    }

    public static string? ResolveConnectionString(IConfiguration configuration)
        => configuration["ConnectionStrings:DefaultConnection"];

    private static void EnsureTemplate(string raw)
    {
        if (_templateName is not null) return;

        var adminBuilder = new NpgsqlConnectionStringBuilder(raw) { Pooling = false };
        _adminConnectionString = adminBuilder.ConnectionString;
        var templateName = $"docmind_tpl_{Environment.ProcessId}_{Guid.NewGuid():N}";

        using (var admin = new NpgsqlConnection(_adminConnectionString))
        {
            admin.Open();
            using var create = new NpgsqlCommand($"CREATE DATABASE \"{templateName}\"", admin);
            create.ExecuteNonQuery();
        }

        var tplBuilder = new NpgsqlConnectionStringBuilder(raw) { Database = templateName, Pooling = false };
        var dbOptions = new DbContextOptionsBuilder<DocMindDbContext>()
            .UseNpgsql(tplBuilder.ConnectionString, npgsql => npgsql.UseVector()).Options;
        using (var db = new DocMindDbContext(dbOptions, new MigrationTenant()))
        {
            db.Database.Migrate();
        }

        _templateName = templateName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            NpgsqlConnection.ClearAllPools();
            foreach (var remaining in ActiveDatabases.Keys)
            {
                if (ActiveDatabases.TryRemove(remaining, out _))
                    DropDatabaseQuietly(_adminConnectionString!, remaining);
            }
            DropDatabaseQuietly(_adminConnectionString!, _templateName);
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ActiveDatabases.TryRemove(_databaseName, out _);
        // Tests run non-parallelized; draining all pools prevents idle sockets from blocking DROP DATABASE.
        NpgsqlConnection.ClearAllPools();
        DropDatabaseQuietly(_adminConnection, _databaseName);
    }

    private static void DropDatabaseQuietly(string adminConnection, string databaseName)
    {
        try
        {
            using var admin = new NpgsqlConnection(adminConnection);
            admin.Open();
            using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", admin);
            drop.ExecuteNonQuery();
        }
        catch (NpgsqlException)
        {
            // Best-effort cleanup during test shutdown.
        }
    }

    private sealed class DatabaseLifetimeGuard(TestPostgresDatabase database) : IHostedService, IDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() => database.Dispose();
    }

    private sealed class MigrationTenant : ITenantContext
    {
        public Guid TenantId => Guid.Empty;
        public Guid? AccountId => null;
        public string Role => "System";
        public bool IsAdmin => true;
        public bool IsAuthenticated => false;
    }
}
