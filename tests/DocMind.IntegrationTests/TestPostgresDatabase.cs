using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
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
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
[assembly: TestFramework("DocMind.IntegrationTests.PostgresCleanupTestFramework", "DocMind.IntegrationTests")]

namespace DocMind.IntegrationTests;

internal sealed class TestPostgresDatabase : IDisposable
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly ConcurrentDictionary<string, byte> ActiveDatabases = new(StringComparer.Ordinal);
    private static string? _templateName;
    private static string? _adminConnectionString;
    private static int _lifecycleHooksRegistered;
    private static int _stalePruned;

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
            var dbName = $"docmind_t_{Environment.ProcessId}_{Guid.NewGuid():N}";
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
        services.AddScoped<IEmbeddingCacheStore>(sp => sp.GetRequiredService<PostgresDocumentStore>());
        services.AddScoped<IOcrUsageStore>(sp => sp.GetRequiredService<PostgresDocumentStore>());
        services.AddScoped<IAccountUsageStore>(sp => sp.GetRequiredService<PostgresDocumentStore>());
        services.AddScoped<IAccountLifecycleStore>(sp => sp.GetRequiredService<PostgresDocumentStore>());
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
        var objectRoot = Directory.CreateTempSubdirectory("docmind-test-objects-");
        builder.UseSetting("Ai:Provider", "Mock");
        builder.UseSetting("Ai:ApiKey", "");
        builder.UseSetting("Persistence:AutoMigrateOnStartup", "false");
        builder.UseSetting("Storage:LocalRoot", objectRoot.FullName);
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
            services.AddSingleton<IHostedService>(_ => new DatabaseLifetimeGuard(db, objectRoot.FullName));
        });
    }

    public static string? ResolveConnectionString(IConfiguration configuration)
        => configuration["ConnectionStrings:DefaultConnection"];

    private static void EnsureTemplate(string raw)
    {
        if (_templateName is not null) return;

        var adminBuilder = new NpgsqlConnectionStringBuilder(raw) { Pooling = false };
        _adminConnectionString = adminBuilder.ConnectionString;

        if (Interlocked.Exchange(ref _stalePruned, 1) == 0)
            PruneStaleDatabases(raw);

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
        if (Interlocked.Exchange(ref _lifecycleHooksRegistered, 1) == 0)
        {
            // Keep ProcessExit / Unloading fallbacks alongside xUnit assembly teardown in case a host aborts early.
            AssemblyLoadContext.Default.Unloading += _ => CleanupCurrentProcess();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupCurrentProcess();
        }
    }

    internal static void CleanupCurrentProcess()
    {
        Gate.Wait();
        try
        {
            if (string.IsNullOrWhiteSpace(_adminConnectionString)) return;
            NpgsqlConnection.ClearAllPools();

            foreach (var remaining in ActiveDatabases.Keys)
            {
                if (ActiveDatabases.TryRemove(remaining, out _))
                    DropDatabaseQuietly(_adminConnectionString, remaining);
            }

            if (!string.IsNullOrWhiteSpace(_templateName))
            {
                var template = _templateName;
                _templateName = null;
                DropDatabaseQuietly(_adminConnectionString, template);
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    internal static int PruneStaleDatabases(string raw)
    {
        var adminBuilder = new NpgsqlConnectionStringBuilder(raw) { Pooling = false };
        var candidates = new List<string>();
        using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            admin.Open();
            using var cmd = new NpgsqlCommand(
                """
                SELECT datname
                FROM pg_database
                WHERE NOT datistemplate
                  AND (datname LIKE 'docmind\_tpl\_%' ESCAPE '\' OR datname LIKE 'docmind\_t\_%' ESCAPE '\')
                """,
                admin);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                candidates.Add(reader.GetString(0));
        }

        var dropped = 0;
        var currentPid = Environment.ProcessId;
        foreach (var name in candidates)
        {
            if (!TryGetOwnerPid(name, out var ownerPid)) continue;
            if (ownerPid == currentPid || IsProcessAlive(ownerPid)) continue;
            DropDatabaseQuietly(adminBuilder.ConnectionString, name);
            dropped++;
        }

        return dropped;
    }

    internal static bool TryGetOwnerPid(string databaseName, out int pid)
    {
        pid = 0;
        ReadOnlySpan<char> rest;
        if (databaseName.StartsWith("docmind_tpl_", StringComparison.Ordinal))
            rest = databaseName.AsSpan("docmind_tpl_".Length);
        else if (databaseName.StartsWith("docmind_t_", StringComparison.Ordinal))
            rest = databaseName.AsSpan("docmind_t_".Length);
        else
            return false;

        var underscoreIndex = rest.IndexOf('_');
        if (underscoreIndex <= 0) return false;
        return int.TryParse(rest[..underscoreIndex], out pid) && pid > 0;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception)
        {
            // Conservative fallback if OS permissions prevent inspecting another process.
            return true;
        }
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

    private sealed class DatabaseLifetimeGuard(TestPostgresDatabase database, string? objectRoot = null) : IHostedService, IDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose()
        {
            database.Dispose();
            if (!string.IsNullOrWhiteSpace(objectRoot) && Directory.Exists(objectRoot))
            {
                try { Directory.Delete(objectRoot, recursive: true); }
                catch { /* best-effort temp cleanup */ }
            }
        }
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

public sealed class PostgresCleanupTestFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName)
    {
        DisposalTracker.Add(new CleanupDisposable());
        return new CleanupExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);
    }

    private sealed class CleanupExecutor(
        AssemblyName assemblyName,
        ISourceInformationProvider sourceInformationProvider,
        IMessageSink diagnosticMessageSink)
        : XunitTestFrameworkExecutor(assemblyName, sourceInformationProvider, diagnosticMessageSink)
    {
        protected override void RunTestCases(
            IEnumerable<IXunitTestCase> testCases,
            IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions)
        {
            base.RunTestCases(testCases, new CleanupOnFinishMessageSink(executionMessageSink), executionOptions);
        }
    }

    private sealed class CleanupOnFinishMessageSink(IMessageSink inner) : LongLivedMarshalByRefObject, IMessageSink
    {
        public bool OnMessage(IMessageSinkMessage message)
        {
            if (message is ITestAssemblyFinished)
                TestPostgresDatabase.CleanupCurrentProcess();
            return inner.OnMessage(message);
        }
    }

    private sealed class CleanupDisposable : IDisposable
    {
        public void Dispose() => TestPostgresDatabase.CleanupCurrentProcess();
    }
}
