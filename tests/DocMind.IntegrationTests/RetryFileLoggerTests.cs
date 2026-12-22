using DocMind.Api;
using Microsoft.Extensions.Logging;

namespace DocMind.IntegrationTests;

public class RetryFileLoggerTests
{
    [Fact]
    public void PersistsOnlyAllowlistedRetryFields()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var path = Path.Combine(dir, "retry.jsonl");
        try
        {
            using (var provider = new RetryFileLoggerProvider(path))
            {
                var log = provider.CreateLogger("test");
                log.LogWarning("unrelated {Secret}", "unrelated-secret");
                log.LogWarning(new EventId(RetryFileLoggerProvider.RetryEventId), new InvalidOperationException("exception-secret"), "Retry {OperationId} {Attempt} {FailureType} {Outcome} {Unsafe}", "op", 1, "Timeout", "retry", "private-secret");
            }
            var line = Assert.Single(File.ReadAllLines(path));
            Assert.Contains("\"OperationId\":\"op\"", line);
            Assert.Contains("\"Attempt\":1", line);
            Assert.Contains("\"FailureType\":\"Timeout\"", line);
            Assert.DoesNotContain("secret", line);
            Assert.DoesNotContain("Unsafe", line);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void InvalidPathDoesNotEscapeLoggingOrDispose()
    {
        using var provider = new RetryFileLoggerProvider("bad\0path");
        provider.CreateLogger("test").LogWarning(new EventId(RetryFileLoggerProvider.RetryEventId), "Retry {Attempt}", 1);
    }

    [Fact]
    public void FullFileIsNotExtended()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var stream = File.OpenWrite(path)) stream.SetLength(10 * 1024 * 1024);
            using (var provider = new RetryFileLoggerProvider(path))
                provider.CreateLogger("test").LogWarning(new EventId(RetryFileLoggerProvider.RetryEventId), "Retry {Attempt}", 1);
            Assert.Equal(10 * 1024 * 1024, new FileInfo(path).Length);
        }
        finally { File.Delete(path); }
    }
}
