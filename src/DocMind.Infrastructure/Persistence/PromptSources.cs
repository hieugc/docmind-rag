using System.Collections.Frozen;
using System.Text.Json;
using DocMind.Application.Services;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocMind.Infrastructure.Persistence;

public sealed class FixedPromptSource(FrozenDictionary<string, PromptVersion> versions) : IPromptSource
{
    public static FixedPromptSource InMemory()
    {
        using var seed = typeof(FixedPromptSource).Assembly.GetManifestResourceStream(
            "DocMind.Infrastructure.Persistence.Migrations.PromptSeedV1.json")!;
        var templates = JsonSerializer.Deserialize<Dictionary<string, PromptTemplate>>(seed, JsonSerializerOptions.Web)!;
        return new(templates.ToFrozenDictionary(pair => pair.Key,
            pair => new PromptVersion(pair.Key, 1, pair.Value.ValidateAndHash(pair.Key), 1, pair.Value)));
    }

    public Task<FrozenDictionary<string, PromptVersion>> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(versions);
    }
}

public sealed class PostgresPromptSource(string connectionString, TimeProvider clock, int refreshSeconds,
    ILogger<PostgresPromptSource> logger) : IPromptSource, IDisposable
{
    private sealed record Snapshot(long Started, FrozenDictionary<string, PromptVersion> Versions);
    private readonly TimeSpan lifetime = TimeSpan.FromSeconds(Math.Clamp(refreshSeconds, 1, 30));
    private readonly SemaphoreSlim refresh = new(1, 1);
    private volatile Snapshot? current;

    public async Task<FrozenDictionary<string, PromptVersion>> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Fresh() is { } cached) return cached.Versions;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await refresh.WaitAsync(deadline.Token);
            try
            {
                if (Fresh() is { } loaded) return loaded.Versions;
                var started = clock.GetTimestamp();
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(deadline.Token);
                var versions = await LoadAsync(connection, deadline.Token);
                if (clock.GetElapsedTime(started) >= lifetime)
                    throw new TimeoutException();
                current = new Snapshot(started, versions);
                return versions;
            }
            finally { refresh.Release(); }
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException
            or InvalidOperationException or InvalidCastException or ArgumentException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning("Prompt refresh failed ({FailureType})", ex.GetType().Name);
            return FrozenDictionary<string, PromptVersion>.Empty;
        }
    }

    private Snapshot? Fresh()
    {
        var snapshot = current;
        return snapshot is not null && clock.GetElapsedTime(snapshot.Started) < lifetime ? snapshot : null;
    }

    internal static async Task<FrozenDictionary<string, PromptVersion>> LoadAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        const string sql = "SELECT task, version, hash, revision, body, correction FROM docmind_prompts.active";
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var entries = new List<PromptVersion>();
        while (await reader.ReadAsync(ct))
        {
            var template = new PromptTemplate(reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5));
            var entry = new PromptVersion(reader.GetString(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetInt64(3), template);
            if (entry.IsValid()) entries.Add(entry);
        }
        return entries.ToFrozenDictionary(entry => entry.Task);
    }

    public void Dispose() => refresh.Dispose();
}
