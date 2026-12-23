using System.Text;
using DocMind.Api.Security;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace DocMind.IntegrationTests;

public sealed class SecurityAndIdempotencyTests
{
    [Fact]
    public async Task ProcessStagedJobAsync_RetryAfterCrash_DoesNotDuplicateChunks()
    {
        var stagingDir = Path.Combine(Path.GetTempPath(), $"docmind-idempotent-{Guid.NewGuid():N}");
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton<ITenantContext>(new FixedTenantContext());
            services.AddSingleton(new InMemoryStoreState());
            services.AddScoped<InMemoryDocumentStore>();
            services.AddScoped<IDocumentStore>(sp => sp.GetRequiredService<InMemoryDocumentStore>());
            services.AddSingleton<IDocumentParser, MarkdownAndTextParser>();
            services.AddSingleton<ITextChunker, RecursiveTextChunker>();
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new MockEmbeddingGenerator(1536));
            services.AddSingleton(new IngestionQueue(16));
            services.AddScoped<DocumentIngestionService>();

            await using var sp = services.BuildServiceProvider();
            using var scope = sp.CreateScope();
            var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();

            var md = "# Section 1\n\nDocMind idempotent retry test content.";
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(md));
            var queued = await ingestion.EnqueueAsync(stream, "guide.md", "text/markdown", md.Length, stagingDir);
            Assert.NotNull(queued.Job);

            // Simulate first run
            await ingestion.ProcessStagedJobAsync(queued.Job!.Id);
            var afterFirst = await store.ListChunksByDocumentAsync(queued.Document.Id);
            Assert.Single(afterFirst);

            // Simulate crash recovery where job was reset to Processing while chunks already existed
            queued.Job.Status = IngestionJobStatus.Processing;
            await File.WriteAllTextAsync(queued.Job.StagingPath, md);
            await store.SaveJobAsync(queued.Job);

            await ingestion.ProcessStagedJobAsync(queued.Job.Id);
            var afterRetry = await store.ListChunksByDocumentAsync(queued.Document.Id);
            Assert.Single(afterRetry);
        }
        finally
        {
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Development", null, true)]
    [InlineData("Development", "", true)]
    [InlineData("Development", "false", false)]
    [InlineData("Production", null, false)]
    [InlineData("Production", "", false)]
    [InlineData("Production", "true", true)]
    [InlineData("Production", "false", false)]
    [InlineData("Staging", null, false)]
    public void StartupMigrationPolicy(string environment, string? setting, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        if (setting != null) configuration["Persistence:AutoMigrateOnStartup"] = setting;
        Assert.Equal(expected, Program.ShouldMigrateOnStartup(configuration,
            new FakeHostEnvironment { EnvironmentName = environment }));
    }

    [Fact]
    public void StartupMigrationPolicyRejectsInvalidOverride()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        configuration["Persistence:AutoMigrateOnStartup"] = "typo";
        Assert.Throws<InvalidOperationException>(() => Program.ShouldMigrateOnStartup(configuration, new FakeHostEnvironment()));
    }

    [Fact]
    public void ValidateProductionSecurity_ThrowsOnDemoBypassOrDefaultSecrets()
    {
        var prodEnv = new FakeHostEnvironment { EnvironmentName = Environments.Production };

        var demoBypassCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:Mode"] = "DemoBypass",
                ["Auth:SigningKey"] = "prod-signing-key-at-least-32-characters-long!",
                ["Auth:AdminApiKey"] = "prod-admin-key-123"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() => Program.ValidateProductionSecurity(demoBypassCfg, prodEnv));

        var defaultSecretCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:Mode"] = "Enforced",
                ["Auth:SigningKey"] = "docmind-dev-signing-key-change-in-production-32bytes!",
                ["Auth:AdminApiKey"] = "prod-admin-key-123"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() => Program.ValidateProductionSecurity(defaultSecretCfg, prodEnv));

        var validProdCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:Mode"] = "Enforced",
                ["Auth:SigningKey"] = "prod-signing-key-at-least-32-characters-long!",
                ["Auth:AdminApiKey"] = "prod-admin-key-123"
            })
            .Build();
        Program.ValidateProductionSecurity(validProdCfg, prodEnv);
    }

    [Fact]
    public void DotEnvLoader_StripsMatchingSingleAndDoubleQuotes()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"docmind-dotenv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var keySingle = $"DOCMIND_TEST_SINGLE_{Guid.NewGuid():N}";
        var keyDouble = $"DOCMIND_TEST_DOUBLE_{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(
                Path.Combine(dir, ".env.local"),
                $"{keySingle}='single-quoted-value'\n{keyDouble}=\"double-quoted-value\"\n");

            DotEnvLoader.LoadEnvLocal(dir);

            Assert.Equal("single-quoted-value", Environment.GetEnvironmentVariable(keySingle));
            Assert.Equal("double-quoted-value", Environment.GetEnvironmentVariable(keyDouble));
        }
        finally
        {
            Environment.SetEnvironmentVariable(keySingle, null);
            Environment.SetEnvironmentVariable(keyDouble, null);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class FixedTenantContext : ITenantContext
    {
        public Guid TenantId => Guid.Parse("11111111-1111-1111-1111-111111111111");
        public Guid? AccountId => null;
        public string Role => "Admin";
        public bool IsAdmin => true;
        public bool IsAuthenticated => true;
    }

    private sealed class FakeHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "DocMind.Api";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
