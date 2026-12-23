using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocMind.Application.Services;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace DocMind.Infrastructure.Persistence;

public static class PromptOperator
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async Task<int> RunAsync(string[] args, IConfiguration configuration, TextReader input,
        TextWriter output, CancellationToken ct)
    {
        try
        {
            var connectionString = configuration.GetConnectionString("PromptOperator");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                await output.WriteLineAsync("operator_connection_missing");
                return 1;
            }
            await using var db = new NpgsqlConnection(connectionString);
            await db.OpenAsync(ct);
            const string permission = """
                SELECT NOT pg_has_role(session_user, nspowner, 'MEMBER')
                    AND has_schema_privilege(session_user, oid, 'USAGE')
                    AND has_table_privilege(session_user, 'docmind_prompts.versions', 'SELECT')
                FROM pg_namespace WHERE nspname='docmind_prompts'
                """;
            if (await new NpgsqlCommand(permission, db).ExecuteScalarAsync(ct) is not true)
                throw new UnauthorizedAccessException();
            var result = await ExecuteAsync(db, args, configuration, input, ct);
            await output.WriteLineAsync(result);
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 130; }
        catch (Exception ex)
        {
            var reason = ex switch
            {
                UnauthorizedAccessException or PostgresException { SqlState: "42501" } => "operator_access_denied",
                PostgresException { SqlState: "P0001" or "23505" } => "conflict_or_invalid_review",
                InvalidDataException or JsonException or FormatException or OverflowException => "invalid_input",
                _ => "operation_unavailable"
            };
            await output.WriteLineAsync(reason);
            return 1;
        }
    }

    private static async Task<string> ExecuteAsync(NpgsqlConnection db, string[] args, IConfiguration configuration,
        TextReader input, CancellationToken ct)
    {
        if (args is ["list"])
        {
            const string list = """
                SELECT coalesce(json_agg(info), '[]')::text FROM (
                    SELECT v.task, v.version, v.hash, h.revision, v.version=h.version AS active,
                        EXISTS(SELECT FROM docmind_prompts.activations a WHERE a.task=v.task AND a.version=v.version) AS published
                    FROM docmind_prompts.versions v JOIN docmind_prompts.heads h USING(task)
                    ORDER BY v.task, v.version
                ) info
                """;
            return (string)(await new NpgsqlCommand(list, db).ExecuteScalarAsync(ct))!;
        }
        if (args is ["report", var id])
        {
            await using var command = new NpgsqlCommand(
                "SELECT row_to_json(r)::text FROM docmind_prompts.reports r WHERE id=$1", db);
            command.Parameters.AddWithValue(Guid.Parse(id));
            return await command.ExecuteScalarAsync(ct) as string ?? throw new InvalidDataException();
        }
        if (args.Length < 2 || !PromptTemplate.Tasks.Contains(args[1])) throw new InvalidDataException();
        var task = args[1];
        if (args is ["draft", _])
        {
            var template = JsonSerializer.Deserialize<PromptTemplate>(await input.ReadToEndAsync(ct), Json)
                ?? throw new InvalidDataException();
            var hash = template.ValidateAndHash(task);
            await using var command = new NpgsqlCommand("SELECT docmind_prompts.draft($1,$2,$3)", db);
            command.Parameters.AddWithValue(task);
            command.Parameters.AddWithValue(template.Body);
            command.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)template.Correction ?? DBNull.Value);
            var version = (long)(await command.ExecuteScalarAsync(ct))!;
            return JsonSerializer.Serialize(new { task, version, hash });
        }
        if (args.Length < 3) throw new InvalidDataException();
        var target = await ReadVersionAsync(db, task, long.Parse(args[2]), ct);
        switch (args)
        {
            case ["export", _, _, var path]:
                var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using (var stream = new FileStream(path, file))
                    await JsonSerializer.SerializeAsync(stream, target.Template, Json, ct);
                return target.Hash;
            case ["compare", _, _]:
            case ["compare", _, _, "--live"]:
                return await CompareAsync(db, target, args.Length == 4, configuration, ct);
            case ["publish", _, _, _, _, "--reviewed", _]:
            case ["rollback", _, _, _, _]:
                var revision = long.Parse(args[3]);
                var operation = Guid.Parse(args[4]);
                Guid? reviewed = args[0] == "publish" ? Guid.Parse(args[6]) : null;
                if (reviewed == Guid.Empty || operation == Guid.Empty || revision < 1) throw new InvalidDataException();
                await using (var activate = new NpgsqlCommand("SELECT docmind_prompts.activate($1,$2,$3,$4,$5,$6,$7)", db))
                {
                    activate.Parameters.AddWithValue(operation);
                    activate.Parameters.AddWithValue(task);
                    activate.Parameters.AddWithValue(target.Version);
                    activate.Parameters.AddWithValue(revision);
                    activate.Parameters.AddWithValue(NpgsqlDbType.Uuid, (object?)reviewed ?? DBNull.Value);
                    activate.Parameters.AddWithValue(PromptComparison.Digest);
                    activate.Parameters.AddWithValue(PromptTemplate.Contract);
                    var activated = (long)(await activate.ExecuteScalarAsync(ct))!;
                    return JsonSerializer.Serialize(new { operation, task, version = target.Version, revision = activated });
                }
            default: throw new InvalidDataException();
        }
    }

    private static async Task<PromptVersion> ReadVersionAsync(NpgsqlConnection db, string task, long version, CancellationToken ct)
    {
        const string sql = """
            SELECT v.hash, v.body, v.correction, h.revision
            FROM docmind_prompts.versions v JOIN docmind_prompts.heads h USING(task)
            WHERE v.task=$1 AND v.version=$2
            """;
        await using var command = new NpgsqlCommand(sql, db);
        command.Parameters.AddWithValue(task);
        command.Parameters.AddWithValue(version);
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) throw new InvalidDataException();
        var template = new PromptTemplate(row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2));
        var result = new PromptVersion(task, version, row.GetString(0), row.GetInt64(3), template);
        return result.IsValid() ? result : throw new InvalidDataException();
    }

    private static async Task<string> CompareAsync(NpgsqlConnection db, PromptVersion target, bool live,
        IConfiguration configuration, CancellationToken ct)
    {
        const string check = """
            SELECT has_function_privilege(session_user,
                'docmind_prompts.record_report(uuid,text,bigint,bigint,text,integer,boolean,jsonb)', 'EXECUTE')
            """;
        if (await new NpgsqlCommand(check, db).ExecuteScalarAsync(ct) is not true)
            throw new UnauthorizedAccessException();
        var active = await PostgresPromptSource.LoadAsync(db, ct);
        var options = new AiOptions { Provider = "Scripted", ChatModel = "fixture-v1" };
        var services = new ServiceCollection();
        if (live)
        {
            var ai = configuration.GetRequiredSection(AiOptions.SectionName);
            if (ai["Provider"] is not ("OpenAI" or "Gemini" or "Ollama")
                || string.IsNullOrWhiteSpace(ai["ChatModel"]) || string.IsNullOrWhiteSpace(ai["ApiKey"]))
                throw new InvalidDataException();
            ai.Bind(options);
            DependencyInjection.RegisterAiClients(services, options);
        }
        using var container = services.BuildServiceProvider();
        var client = live ? container.GetRequiredKeyedService<IChatClient>("bounded-retry") : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var comparison = await PromptComparison.RunAsync(active, target, client, options.Provider, options.ChatModel,
            deadline.Token, live ? ReadRates(configuration) : null);
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand("SELECT docmind_prompts.record_report($1,$2,$3,$4,$5,$6,$7,$8)", db);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(target.Task);
        command.Parameters.AddWithValue(target.Version);
        command.Parameters.AddWithValue(target.Revision);
        command.Parameters.AddWithValue(PromptComparison.Digest);
        command.Parameters.AddWithValue(PromptTemplate.Contract);
        command.Parameters.AddWithValue(comparison.Passed);
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(comparison, Json));
        await command.ExecuteNonQueryAsync(ct);
        return JsonSerializer.Serialize(new { id, comparison }, Json);
    }

    private static PromptRates? ReadRates(IConfiguration configuration)
    {
        var input = configuration["Prompts:InputUsdPerMillion"];
        var output = configuration["Prompts:OutputUsdPerMillion"];
        if (input is null && output is null) return null;
        if (!decimal.TryParse(input, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var i)
            || !decimal.TryParse(output, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var o))
            throw new InvalidDataException();
        return new(i, o);
    }

}
