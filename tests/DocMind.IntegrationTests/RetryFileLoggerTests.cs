using System.Text.Json;
using DocMind.Api;
using Microsoft.Extensions.Logging;

namespace DocMind.IntegrationTests;

public class RetryFileLoggerTests
{
    [Fact]
    public void PersistsOnlyTaggedSafeFieldsAcrossProviderInstances()
    {
        var dir = Path.Combine(Path.GetTempPath(), "docmind-retry-test-" + Guid.NewGuid());
        var path = Path.Combine(dir, "retry.jsonl");
        var operation = Guid.NewGuid();
        try
        {
            using (var provider = new RetryFileLoggerProvider(path))
            {
                var logger = provider.CreateLogger("query");
                logger.LogWarning("unrelated {Raw}", "secret-1");
                logger.LogWarning(new EventId(RetryFileLoggerProvider.RetryEventId), "{OperationId} {Attempt} {Outcome} {FailureType} {Raw}", operation, 1, "retry", "InvalidData", "secret-2");
            }
            using (var provider = new RetryFileLoggerProvider(path))
                provider.CreateLogger("query").LogWarning(new EventId(RetryFileLoggerProvider.RetryEventId), "{OperationId} {Attempt} {Outcome}", operation, 2, "success");
            var lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length);
            Assert.DoesNotContain("secret", string.Join("", lines));
            using var first = JsonDocument.Parse(lines[0]);
            Assert.Equal(operation.ToString(), first.RootElement.GetProperty("fields").GetProperty("OperationId").GetString());
            Assert.Equal(1, first.RootElement.GetProperty("fields").GetProperty("Attempt").GetInt32());
            using var second = JsonDocument.Parse(lines[1]);
            Assert.Equal("success", second.RootElement.GetProperty("fields").GetProperty("Outcome").GetString());
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }
}
