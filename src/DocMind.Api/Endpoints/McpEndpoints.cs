using System.Text.Json;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Api.Endpoints;

public static class McpEndpoints
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private static readonly object[] ToolDefinitions =
    [
        new
        {
            name = "list_notebooks",
            description = "List notebooks owned by the authenticated tenant (read-only; never creates a default notebook).",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "list_documents",
            description = "List active indexed documents for the authenticated tenant, optionally filtered by notebookId.",
            inputSchema = new
            {
                type = "object",
                properties = new { notebookId = new { type = "string", format = "uuid" } },
                additionalProperties = false
            }
        },
        new
        {
            name = "search_documents",
            description = "Search scoped documents using hybrid retrieval without mutating workspace state.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "query" },
                properties = new
                {
                    query = new { type = "string" },
                    notebookId = new { type = "string", format = "uuid" },
                    documentIds = new { type = "array", items = new { type = "string", format = "uuid" } },
                    selectedNodeIds = new { type = "array", items = new { type = "string", format = "uuid" } },
                    topK = new { type = "integer", minimum = 1, maximum = 15 }
                },
                additionalProperties = false
            }
        },
        new
        {
            name = "get_citation",
            description = "Re-verify permissions and fetch a single citation chunk by chunkId for the authenticated tenant.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "chunkId" },
                properties = new { chunkId = new { type = "string", format = "uuid" } },
                additionalProperties = false
            }
        },
        new
        {
            name = "ask_documents",
            description = "Stateless grounded Q&A over scoped documents (consumes request quota once; never persists sessions or messages).",
            inputSchema = new
            {
                type = "object",
                required = new[] { "query" },
                properties = new
                {
                    query = new { type = "string" },
                    notebookId = new { type = "string", format = "uuid" },
                    documentIds = new { type = "array", items = new { type = "string", format = "uuid" } },
                    selectedNodeIds = new { type = "array", items = new { type = "string", format = "uuid" } },
                    topK = new { type = "integer", minimum = 1, maximum = 15 },
                    retrievalMode = new { type = "string", @enum = new[] { "Fast", "Auto" } }
                },
                additionalProperties = false
            }
        },
        new
        {
            name = "query_tables",
            description = "Stateless deterministic structured table calculation over scoped spreadsheets and OCR tables.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "query" },
                properties = new
                {
                    query = new { type = "string" },
                    notebookId = new { type = "string", format = "uuid" },
                    documentIds = new { type = "array", items = new { type = "string", format = "uuid" } },
                    selectedNodeIds = new { type = "array", items = new { type = "string", format = "uuid" } }
                },
                additionalProperties = false
            }
        }
    ];

    public static void MapMcpEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/mcp", async (
            HttpContext httpContext,
            ReadOnlyMcpService mcp,
            AiModelRouter router,
            IOptions<RagOptions> ragOptions,
            CancellationToken ct) =>
        {
            JsonDocument body;
            try
            {
                body = await JsonDocument.ParseAsync(httpContext.Request.Body, cancellationToken: ct);
            }
            catch (JsonException)
            {
                return Results.Ok(JsonRpcError(null, -32700, "Parse error."));
            }

            using (body)
            {
                var root = body.RootElement;
                var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null;
                object? id = hasId ? ExtractId(idEl) : null;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("jsonrpc", out var ver) || ver.GetString() != "2.0"
                    || !root.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String)
                {
                    return Results.Ok(JsonRpcError(id, -32600, "Invalid JSON-RPC 2.0 request."));
                }

                var method = methodEl.GetString()!;
                // MCP 2025-03-26 Streamable HTTP transport: accepted JSON-RPC notifications (no id) return HTTP 202 with an empty body.
                if (!hasId && method.StartsWith("notifications/", StringComparison.Ordinal))
                {
                    return Results.StatusCode(StatusCodes.Status202Accepted);
                }

                return method switch
                {
                    "initialize" => Results.Ok(JsonRpcResult(id, new
                    {
                        protocolVersion = "2025-03-26",
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "docmind-rag-mcp", version = "1.0.0" }
                    })),
                    "ping" => Results.Ok(JsonRpcResult(id, new { })),
                    "tools/list" => Results.Ok(JsonRpcResult(id, new { tools = ToolDefinitions })),
                    "tools/call" => await HandleToolCallAsync(id, root, mcp, router, ragOptions.Value, ct),
                    _ => Results.Ok(JsonRpcError(id, -32601, $"Method '{method}' not found."))
                };
            }
        }).RequireRateLimiting("rag-api");
    }

    private static async Task<IResult> HandleToolCallAsync(
        object? id,
        JsonElement root,
        ReadOnlyMcpService mcp,
        AiModelRouter router,
        RagOptions ragOptions,
        CancellationToken ct)
    {
        if (!root.TryGetProperty("params", out var @params) || @params.ValueKind != JsonValueKind.Object
            || !@params.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
        {
            return Results.Ok(JsonRpcError(id, -32602, "Tool name is required."));
        }

        var toolName = nameEl.GetString()!;
        JsonElement args = default;
        var hasArgs = @params.TryGetProperty("arguments", out args) && args.ValueKind == JsonValueKind.Object;
        if (hasArgs && HasForbiddenTenantArgument(args))
        {
            return Results.Ok(JsonRpcError(id, -32602, "tenantId cannot be specified by MCP clients."));
        }

        switch (toolName)
        {
            case "list_notebooks":
            {
                var payload = await mcp.ListNotebooksAsync(ct);
                return Results.Ok(JsonRpcResult(id, ToolOk(payload)));
            }
            case "list_documents":
            {
                if (!TryReadOptionalGuid(hasArgs, args, "notebookId", out var notebookId))
                    return Results.Ok(JsonRpcError(id, -32602, "Invalid notebookId."));
                var payload = await mcp.ListDocumentsAsync(notebookId, ct);
                return Results.Ok(JsonRpcResult(id, ToolOk(payload)));
            }
            case "search_documents":
            {
                var query = TryReadString(hasArgs, args, "query");
                if (ChatAndEvalEndpoints.UnsafeQuery(query, ragOptions.MaxQueryChars))
                    return Results.Ok(JsonRpcError(id, -32602, "Invalid query."));
                if (!TryReadOptionalGuid(hasArgs, args, "notebookId", out var notebookId)
                    || !TryReadOptionalGuidList(hasArgs, args, "documentIds", out var docIds)
                    || !TryReadOptionalGuidList(hasArgs, args, "selectedNodeIds", out var nodeIds))
                    return Results.Ok(JsonRpcError(id, -32602, "Invalid scope identifier."));
                var topK = TryReadOptionalInt(hasArgs, args, "topK") ?? 5;
                var (ok, payload, _) = await mcp.SearchDocumentsAsync(query!, notebookId, docIds, nodeIds, topK, ct);
                return Results.Ok(JsonRpcResult(id, ok ? ToolOk(payload) : ToolError(payload)));
            }
            case "get_citation":
            {
                if (!TryReadOptionalGuid(hasArgs, args, "chunkId", out var chunkId) || chunkId is null)
                    return Results.Ok(JsonRpcError(id, -32602, "Valid chunkId is required."));
                var payload = await mcp.GetCitationAsync(chunkId.Value, ct);
                return Results.Ok(JsonRpcResult(id, ToolOk(payload)));
            }
            case "ask_documents":
            {
                var query = TryReadString(hasArgs, args, "query");
                if (ChatAndEvalEndpoints.UnsafeQuery(query, ragOptions.MaxQueryChars))
                    return Results.Ok(JsonRpcError(id, -32602, "Invalid query."));
                if (!TryReadOptionalGuid(hasArgs, args, "notebookId", out var notebookId)
                    || !TryReadOptionalGuidList(hasArgs, args, "documentIds", out var docIds)
                    || !TryReadOptionalGuidList(hasArgs, args, "selectedNodeIds", out var nodeIds))
                    return Results.Ok(JsonRpcError(id, -32602, "Invalid scope identifier."));
                var topK = TryReadOptionalInt(hasArgs, args, "topK") ?? 5;
                RetrievalMode? mode = TryReadString(hasArgs, args, "retrievalMode") switch
                {
                    "Auto" or "auto" => RetrievalMode.Auto,
                    "Fast" or "fast" => RetrievalMode.Fast,
                    null or "" => null,
                    _ => null
                };
                var resolvedChat = await router.ResolveRoleSettingsAsync(AiRoutingRole.Chat, ct);
                var provider = resolvedChat.IsMock ? "Mock" : resolvedChat.Provider;
                var (ok, payload, _) = await mcp.AskDocumentsAsync(query!, provider, notebookId, docIds, nodeIds, topK, mode, ct);
                return Results.Ok(JsonRpcResult(id, ok ? ToolOk(payload) : ToolError(payload)));
            }
            case "query_tables":
            {
                var query = TryReadString(hasArgs, args, "query");
                if (ChatAndEvalEndpoints.UnsafeQuery(query, ragOptions.MaxQueryChars))
                    return Results.Ok(JsonRpcError(id, -32602, "Invalid query."));
                if (!TryReadOptionalGuid(hasArgs, args, "notebookId", out var notebookId)
                    || !TryReadOptionalGuidList(hasArgs, args, "documentIds", out var docIds)
                    || !TryReadOptionalGuidList(hasArgs, args, "selectedNodeIds", out var nodeIds))
                    return Results.Ok(JsonRpcError(id, -32602, "Invalid scope identifier."));
                var (ok, payload, _) = await mcp.QueryTablesAsync(query!, notebookId, docIds, nodeIds, ct);
                return Results.Ok(JsonRpcResult(id, ok ? ToolOk(payload) : ToolError(payload)));
            }
            default:
                return Results.Ok(JsonRpcError(id, -32601, $"Unknown tool '{toolName}'."));
        }
    }

    private static bool HasForbiddenTenantArgument(JsonElement args)
    {
        foreach (var prop in args.EnumerateObject())
        {
            if (prop.Name.Equals("tenantId", StringComparison.OrdinalIgnoreCase)
                || prop.Name.Equals("tenant_id", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string? TryReadString(bool hasArgs, JsonElement args, string name)
        => hasArgs && args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int? TryReadOptionalInt(bool hasArgs, JsonElement args, string name)
        => hasArgs && args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val)
            ? val
            : null;

    private static bool TryReadOptionalGuid(bool hasArgs, JsonElement args, string name, out Guid? value)
    {
        value = null;
        if (!hasArgs || !args.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind == JsonValueKind.String && Guid.TryParse(el.GetString(), out var parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    private static bool TryReadOptionalGuidList(bool hasArgs, JsonElement args, string name, out IReadOnlyList<Guid>? list)
    {
        list = null;
        if (!hasArgs || !args.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.Array)
            return false;
        var parsed = new List<Guid>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var id))
                return false;
            parsed.Add(id);
        }
        list = parsed;
        return true;
    }

    private static object? ExtractId(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number when el.TryGetInt64(out var n) => n,
        _ => null
    };

    private static object JsonRpcResult(object? id, object result)
        => new { jsonrpc = "2.0", id, result };

    private static object JsonRpcError(object? id, int code, string message)
        => new { jsonrpc = "2.0", id, error = new { code, message } };

    private static object ToolOk(object structured)
        => new
        {
            content = new[] { new { type = "text", text = JsonSerializer.Serialize(structured, JsonOpts) } },
            structuredContent = structured,
            isError = false
        };

    private static object ToolError(object structured)
        => new
        {
            content = new[] { new { type = "text", text = JsonSerializer.Serialize(structured, JsonOpts) } },
            structuredContent = structured,
            isError = true
        };
}
