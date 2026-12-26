using System.Text.RegularExpressions;

namespace DocMind.UnitTests;

public sealed partial class NamingConventionsTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocMind.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Fact]
    public void AbstractionsFilesFollowNamingRule()
    {
        var dir = Path.Combine(RepoRoot(), "src", "DocMind.Application", "Abstractions");
        var files = Directory.GetFiles(dir, "*.cs");

        Assert.DoesNotContain(files, f =>
        {
            var name = Path.GetFileName(f);
            return name.StartsWith('I') && name.EndsWith("Abstractions.cs", StringComparison.Ordinal);
        });
        Assert.True(File.Exists(Path.Combine(dir, "RagAbstractions.cs")), "Expected RagAbstractions.cs to exist.");

        foreach (var file in files)
        {
            var baseName = Path.GetFileNameWithoutExtension(file);
            if (!baseName.StartsWith('I')) continue;

            var content = File.ReadAllText(file);
            Assert.Contains($"public interface {baseName}", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SplitAggregatesOptionsAndAdaptersHaveDedicatedFiles()
    {
        var root = RepoRoot();

        string[] expectedFiles =
        [
            "src/DocMind.Domain/Entities/KnowledgeDocument.cs",
            "src/DocMind.Domain/Entities/Notebook.cs",
            "src/DocMind.Domain/Entities/IngestionJob.cs",
            "src/DocMind.Domain/Entities/ProvisionedAccount.cs",
            "src/DocMind.Domain/Entities/StudioArtifact.cs",
            "src/DocMind.Domain/Entities/Note.cs",
            "src/DocMind.Domain/Entities/ChatSession.cs",
            "src/DocMind.Domain/Entities/StoredChatMessage.cs",
            "src/DocMind.Domain/Entities/EvalRun.cs",
            "src/DocMind.Infrastructure/Options/AuthOptions.cs",
            "src/DocMind.Infrastructure/Options/IngestionOptions.cs",
            "src/DocMind.Infrastructure/Options/ApiOptions.cs",
            "src/DocMind.Infrastructure/Options/EmbeddingOptions.cs",
            "src/DocMind.Infrastructure/Options/RagOptions.cs",
            "src/DocMind.Infrastructure/Auth/AuthTokenService.cs",
            "src/DocMind.Infrastructure/Auth/DbQuotaService.cs",
            "src/DocMind.Infrastructure/AI/MockOcrService.cs",
            "src/DocMind.Infrastructure/AI/MockEmbeddingGenerator.cs",
            "src/DocMind.Infrastructure/AI/MockChatClient.cs",
            "src/DocMind.Infrastructure/AI/AiProviderCatalog.cs",
            "src/DocMind.Infrastructure/Parsing/IPdfPageRenderer.cs",
            "src/DocMind.Infrastructure/Persistence/DocumentChunkEntity.cs"
        ];

        foreach (var rel in expectedFiles)
        {
            var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(full), $"Expected dedicated file {rel} to exist.");

            var typeName = Path.GetFileNameWithoutExtension(full);
            var text = File.ReadAllText(full);
            Assert.Matches($@"public\s+(?:sealed\s+|static\s+|abstract\s+)?(?:partial\s+)?(?:class|interface|record)\s+{Regex.Escape(typeName)}\b", text);
        }

        Assert.False(File.Exists(Path.Combine(root, "src", "DocMind.Infrastructure", "Options", "AuthAndIngestionOptions.cs")));
        Assert.False(File.Exists(Path.Combine(root, "src", "DocMind.Infrastructure", "AI", "MockAiProvider.cs")));

        var knowledgeDoc = File.ReadAllText(Path.Combine(root, "src", "DocMind.Domain", "Entities", "KnowledgeDocument.cs"));
        foreach (var extracted in new[] { "Notebook", "IngestionJob", "ProvisionedAccount", "StudioArtifact", "Note", "ChatSession", "StoredChatMessage", "EvalRun" })
        {
            Assert.DoesNotContain($"class {extracted}", knowledgeDoc, StringComparison.Ordinal);
        }

        var httpTenant = File.ReadAllText(Path.Combine(root, "src", "DocMind.Infrastructure", "Auth", "HttpTenantContext.cs"));
        Assert.DoesNotContain("class AuthTokenService", httpTenant, StringComparison.Ordinal);
        Assert.DoesNotContain("class DbQuotaService", httpTenant, StringComparison.Ordinal);

        var aiOptions = File.ReadAllText(Path.Combine(root, "src", "DocMind.Infrastructure", "Options", "AiOptions.cs"));
        Assert.DoesNotContain("class RagOptions", aiOptions, StringComparison.Ordinal);
        Assert.DoesNotContain("class EmbeddingOptions", aiOptions, StringComparison.Ordinal);

        var visionOcr = File.ReadAllText(Path.Combine(root, "src", "DocMind.Infrastructure", "AI", "VisionLlmOcrService.cs"));
        Assert.DoesNotContain("class MockOcrService", visionOcr, StringComparison.Ordinal);

        var router = File.ReadAllText(Path.Combine(root, "src", "DocMind.Infrastructure", "AI", "AiModelRouter.cs"));
        Assert.DoesNotContain("class AiProviderCatalog", router, StringComparison.Ordinal);

        var poppler = File.ReadAllText(Path.Combine(root, "src", "DocMind.Infrastructure", "Parsing", "PopplerPdfRenderer.cs"));
        Assert.DoesNotContain("interface IPdfPageRenderer", poppler, StringComparison.Ordinal);

        var dbContext = File.ReadAllText(Path.Combine(root, "src", "DocMind.Infrastructure", "Persistence", "DocMindDbContext.cs"));
        Assert.DoesNotContain("class DocumentChunkEntity", dbContext, StringComparison.Ordinal);
    }

    [Fact]
    public void PartialClassesUseClassFeatureNaming()
    {
        var srcDir = Path.Combine(RepoRoot(), "src");
        var migrationsSegment = $"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}";

        foreach (var file in Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(migrationsSegment, StringComparison.OrdinalIgnoreCase)) continue;

            var baseName = Path.GetFileNameWithoutExtension(file);
            var text = File.ReadAllText(file);
            foreach (Match match in PartialClassRegex().Matches(text))
            {
                var className = match.Groups[1].Value;
                Assert.True(
                    baseName.Equals(className, StringComparison.Ordinal)
                    || baseName.StartsWith(className + ".", StringComparison.Ordinal),
                    $"Partial class '{className}' in '{Path.GetRelativePath(srcDir, file)}' must use '{className}.cs' or '{className}.<Feature>.cs'.");
            }
        }
    }

    [GeneratedRegex(@"^\s*(?:public|internal)\s+(?:sealed\s+|static\s+|abstract\s+)?partial\s+class\s+([A-Za-z_][A-Za-z0-9_]*)\b", RegexOptions.Multiline)]
    private static partial Regex PartialClassRegex();
}
