using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace DocMind.Infrastructure.AI;

public sealed class TableQueryTranslator(
    IChatClient chat,
    ILogger<TableQueryTranslator> logger,
    bool useMock,
    PromptSession? prompts = null,
    RagContextPolicy? ragPolicy = null,
    Func<CancellationToken, ValueTask<bool>>? isMockResolver = null) : ITableQueryTranslator
{
    private const int MaxQueryChars = 2000;
    private const int MaxSchemaChars = 48_000;
    private const int MaxColumnsPerSheet = 60;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<TableQueryPlan?> TranslateAsync(
        string query,
        IReadOnlyList<TableSheetEvidence> sheets,
        CancellationToken ct = default)
        => (await TranslateDetailedAsync(query, sheets, ct)).Plan;

    public async Task<TableTranslationOutcome> TranslateDetailedAsync(
        string query,
        IReadOnlyList<TableSheetEvidence> sheets,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query) || query.Length > MaxQueryChars || sheets.Count == 0)
            return new(TableTranslationStatus.NotTableQuery);
        if (prompts is null)
        {
            logger.LogWarning(new EventId(42702, "TableTranslateFallback"),
                "Table translation skipped because no prompt session is available for table.plan");
            return new(TableTranslationStatus.NotTableQuery);
        }

        var effectiveMock = isMockResolver is not null ? await isMockResolver(ct) : useMock;
        if (effectiveMock)
            return new(TableTranslationStatus.NotTableQuery);

        if (sheets.Count > 64) return new(TableTranslationStatus.NotTableQuery);
        var schemaPayload = sheets.Select(s => new
        {
            sheet = s.Profile.Name,
            file = s.FileName,
            sampleRows = s.Rows.Take(3).Select(row => SpreadsheetProfiles.ReadCells(row)
                .Take(MaxColumnsPerSheet).Select(cell => cell.Text is { Length: > 64 } text ? text[..64] : cell.Text)),
            columns = SpreadsheetProfiles.ReadColumns(s.Profile)
                .Take(MaxColumnsPerSheet)
                .Select(c => new { name = c.Name, type = c.Type.ToString() })
                .ToArray()
        }).ToArray();

        var schema = JsonSerializer.Serialize(schemaPayload, JsonOptions);
        if (schema.Length > MaxSchemaChars) return new(TableTranslationStatus.NotTableQuery);
        var prompt = $"""
            <schema>
            {schema}
            </schema>
            <question>
            {JsonSerializer.Serialize(query, JsonOptions)}
            </question>
            """;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeoutMs = Math.Clamp(ragPolicy?.QueryRewriteTimeoutMs ?? 4000, 500, 30000);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));

        try
        {
            var basePrompt = (await prompts.GetAsync("table.plan", deadline.Token)).Body;
            var systemPrompt = basePrompt +
                " Currency conversion is executed externally by the system using database exchange rates—do NOT set isTableQuery to false merely because exchange rates are absent from <schema>." +
                " Whenever the user asks to aggregate or sum prices/amounts converted into a target currency (e.g. 'tiền Việt'/'VNĐ' -> 'VND', USD, EUR), set isTableQuery to true, operation to the requested aggregate (e.g. 'sum'), sheet to the exact sheet name (not filename; prefer sheets with a Currency column when multiple price sheets exist), column to the price column name, and include targetCurrency (3-letter ISO code) and asOfDate (YYYY-MM-DD if stated, else null).";
            var response = await chat.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, systemPrompt),
                    new ChatMessage(ChatRole.User, prompt)
                ],
                new ChatOptions
                {
                    MaxOutputTokens = 350,
                    ResponseFormat = ChatResponseFormat.Json
                },
                deadline.Token);

            var rawJson = LlmJsonExtractor.TryExtractObject(response.Text);
            if (rawJson is null)
                return new(TableTranslationStatus.NotTableQuery);

            var parsed = JsonSerializer.Deserialize<TranslatedPlan>(rawJson, JsonOptions);
            if (parsed is not { IsTableQuery: true })
                return new(TableTranslationStatus.NotTableQuery);
            if (string.IsNullOrWhiteSpace(parsed.Operation) || string.IsNullOrWhiteSpace(parsed.Column))
                return new(TableTranslationStatus.Failed, Reason: "Missing operation or target column.");

            var plan = new TableQueryPlan(
                parsed.Operation,
                parsed.Column,
                parsed.Sheet,
                parsed.GroupBy,
                parsed.Filters,
                string.IsNullOrWhiteSpace(parsed.TargetCurrency) ? null : parsed.TargetCurrency.Trim(),
                string.IsNullOrWhiteSpace(parsed.AsOfDate) ? null : parsed.AsOfDate.Trim());
            return new(TableTranslationStatus.Planned, plan);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(new EventId(42702, "TableTranslateFallback"),
                "Natural language table translation timed out after {TimeoutMs} ms", timeoutMs);
            return new(TableTranslationStatus.TimedOut, Reason: "Table translation timed out.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(new EventId(42702, "TableTranslateFallback"),
                "Natural language table translation fell back to RAG ({FailureType})", ex.GetType().Name);
            return new(TableTranslationStatus.NotTableQuery);
        }
    }

    private sealed record TranslatedPlan(
        bool IsTableQuery,
        string? Operation,
        string? Column,
        string? Sheet,
        string? GroupBy,
        IReadOnlyList<TableFilterPlan>? Filters,
        string? TargetCurrency = null,
        string? AsOfDate = null);
}
