using System.Reflection;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.UnitTests;

public sealed class StudioServiceTests
{
    [Fact]
    public async Task GetAudioBytesAsync_FallsBackToObjectStorageWhenMemoryCacheMisses()
    {
        var tenantId = Guid.NewGuid();
        var audioId = Guid.NewGuid();
        var expectedBytes = new byte[] { 0x49, 0x44, 0x33, 0x01, 0x02, 0x03 };
        var storage = new InMemoryObjectStorage();
        var key = $"tenants/{tenantId:N}/audio/{audioId:N}.mp3";
        await using (var ms = new MemoryStream(expectedBytes, writable: false))
        {
            await storage.PutAsync(key, ms, "audio/mpeg");
        }

        var cache = new StudioAudioCache();
        var store = DispatchProxy.Create<IDocumentStore, ThrowingStoreProxy>();
        var promptSource = DispatchProxy.Create<IPromptSource, ThrowingStoreProxy>();
        var service = new StudioService(
            new NullChatClient(),
            store,
            new NullAudioSynthesizer(),
            cache,
            new FixedTenantContext(tenantId),
            new PromptSession(promptSource, NullLogger<PromptSession>.Instance, "Mock", "Mock"),
            storage);

        Assert.Null(service.GetAudioBytes(audioId));

        var loaded = await service.GetAudioBytesAsync(audioId);
        Assert.Equal(expectedBytes, loaded);
        // Populates in-memory L1 cache after reading from object storage.
        Assert.Equal(expectedBytes, service.GetAudioBytes(audioId));
    }

    private sealed class FixedTenantContext(Guid tenantId) : ITenantContext
    {
        public Guid TenantId => tenantId;
        public Guid? AccountId => null;
        public string Role => "Admin";
        public bool IsAdmin => true;
        public bool IsAuthenticated => true;
    }

    private sealed class InMemoryObjectStorage : IObjectStorage
    {
        private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);

        public async Task PutAsync(string key, Stream content, string contentType, string? sha256 = null, CancellationToken ct = default)
        {
            await using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            _objects[key] = ms.ToArray();
        }

        public Task<ObjectInfo?> GetInfoAsync(string key, CancellationToken ct = default)
            => Task.FromResult(_objects.TryGetValue(key, out var bytes) ? new ObjectInfo(bytes.LongLength) : null);

        public Task<ObjectRead?> OpenReadAsync(string key, ObjectRange? range = null, CancellationToken ct = default)
        {
            if (!_objects.TryGetValue(key, out var bytes))
                return Task.FromResult<ObjectRead?>(null);
            return Task.FromResult<ObjectRead?>(new ObjectRead(
                new MemoryStream(bytes, writable: false),
                bytes.LongLength));
        }

        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(_objects.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());

        public Task DeleteAsync(string key, CancellationToken ct = default)
        {
            _objects.Remove(key);
            return Task.CompletedTask;
        }

        public Task DeletePrefixAsync(string documentPrefix, CancellationToken ct = default)
        {
            foreach (var key in _objects.Keys.Where(k => k.StartsWith(documentPrefix, StringComparison.Ordinal)).ToArray())
                _objects.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class NullChatClient : IChatClient
    {
        public ChatClientMetadata Metadata => new("null");
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse([]));
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class NullAudioSynthesizer : IAudioSpeechSynthesizer
    {
        public Task<IReadOnlyList<byte[]>?> SynthesizeDialogueAsync(IReadOnlyList<AudioDialogueTurn> script, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<byte[]>?>(null);
    }

    public class ThrowingStoreProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new NotImplementedException(targetMethod?.Name);
    }
}
