using System.Collections.Frozen;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.UnitTests;

public sealed class UpgradeWaveTests
{
    private static PromptSession CreatePromptSession()
    {
        var entries = new Dictionary<string, PromptVersion>(StringComparer.Ordinal)
        {
            ["agent.planner"] = MakePrompt("agent.planner", "Plan evidence collection."),
            ["retrieval.crag_rewrite"] = MakePrompt("retrieval.crag_rewrite", "Rewrite missing query.")
        };
        return new PromptSession(new StubPromptSource(entries.ToFrozenDictionary()), NullLogger<PromptSession>.Instance, "Mock", "mock");
    }

    private static PromptVersion MakePrompt(string task, string body)
    {
        var tpl = new PromptTemplate(body);
        return new PromptVersion(task, 1, tpl.ValidateAndHash(task), 1, tpl);
    }

    [Fact]
    public async Task AgentPlanner_ParsesNeedsTableQueryAndStandaloneQuery_FromJsonAndToolCalls()
    {
        var prompts = CreatePromptSession();
        var history = new[]
        {
            new ChatTurn("user", "Cho tôi biết thông tin về IRS Form 2848."),
            new ChatTurn("assistant", "IRS Form 2848 là mẫu giấy ủy quyền thuế.")
        };

        // 1) JSON response with explicit needs_table_query=false and standalone_query
        const string jsonReply = """
            {
              "needs_table_query": false,
              "standalone_query": "Mã OMB của IRS Form 2848 là gì?",
              "steps": [
                { "tool": "search_documents", "queries": ["OMB number IRS Form 2848"] }
              ]
            }
            """;
        var jsonClient = new ScriptedChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, jsonReply)));
        var planner = new AgentPlanner(jsonClient, prompts);
        var plan = await planner.PlanAsync(
            "Mã OMB của mẫu đó là gì?",
            [new ScopedSource(Guid.NewGuid(), "form2848.pdf", HasTables: true)],
            history,
            CancellationToken.None);

        Assert.Single(plan.Steps);
        Assert.False(plan.NeedsTableQuery);
        Assert.Equal("Mã OMB của IRS Form 2848 là gì?", plan.StandaloneQuery);
        Assert.Contains("IRS Form 2848", jsonClient.LastUserPayload, StringComparison.Ordinal);

        // 2) Native tool call with explicit needsTableQuery=false and standaloneQuery
        var nativeMsg = new ChatMessage(ChatRole.Assistant, [
            new FunctionCallContent("call_1", "search_documents", new Dictionary<string, object?>
            {
                ["queries"] = new[] { "OMB number IRS Form 2848" },
                ["needsTableQuery"] = false,
                ["standaloneQuery"] = "Mã OMB của IRS Form 2848 là gì?"
            })
        ]);
        var toolClient = new ScriptedChatClient(_ => new ChatResponse(nativeMsg));
        var toolPlanner = new AgentPlanner(toolClient, prompts);
        var toolPlan = await toolPlanner.PlanAsync(
            "Mã OMB của mẫu đó là gì?",
            [new ScopedSource(Guid.NewGuid(), "form2848.pdf", HasTables: true)],
            history,
            CancellationToken.None);

        Assert.Single(toolPlan.Steps);
        Assert.False(toolPlan.NeedsTableQuery);
        Assert.Equal("Mã OMB của IRS Form 2848 là gì?", toolPlan.StandaloneQuery);

        // 3) Legacy plan omitting needsTableQuery keeps NeedsTableQuery=null for L1 backward compatibility.
        const string legacyJson = """{"steps":[{"tool":"search_documents","queries":["total salary"]}]}""";
        var legacyPlanner = new AgentPlanner(
            new ScriptedChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, legacyJson))),
            prompts);
        var legacyPlan = await legacyPlanner.PlanAsync(
            "Tổng lương phòng kỹ thuật?",
            [new ScopedSource(Guid.NewGuid(), "payroll.xlsx", HasTables: true)],
            history: null,
            CancellationToken.None);
        Assert.Null(legacyPlan.NeedsTableQuery);
        Assert.Null(legacyPlan.StandaloneQuery);
    }

    [Fact]
    public void VisualCodeEnrichment_SanitizesDeduplicatesAndAppendsOnlyMissingCodes()
    {
        var raw = new[]
        {
            new ExtractedVisualCode("EAN_13", "8938505974192"),
            new ExtractedVisualCode("EAN_13", "8938505974192"),
            new ExtractedVisualCode("QR_CODE", "https://example.test/doc\n\t\0ignore"),
            new ExtractedVisualCode("CODE_128", "SKU-7788-99")
        };

        var sanitized = VisualCodeEnrichment.Sanitize(raw);
        Assert.Equal(3, sanitized.Count);
        Assert.DoesNotContain("\n", sanitized[1].Value, StringComparison.Ordinal);
        Assert.DoesNotContain("\0", sanitized[1].Value, StringComparison.Ordinal);

        // SKU-7788-99 already appears (even without hyphens) -> must NOT be duplicated.
        var enriched = VisualCodeEnrichment.AppendMissingCodes(
            "Packing list item SKU778899 verified.",
            raw);
        Assert.Contains("[Detected Visual Codes]", enriched);
        Assert.Contains("- EAN_13: 8938505974192", enriched);
        Assert.Contains("- QR_CODE: https://example.test/doc ignore", enriched);
        Assert.DoesNotContain("CODE_128", enriched);

        // When all codes already appear in OCR text, return original unchanged.
        var alreadyPresent = VisualCodeEnrichment.AppendMissingCodes(
            "Barcode 8938505974192 present.",
            [new ExtractedVisualCode("EAN_13", "8938505974192")]);
        Assert.Equal("Barcode 8938505974192 present.", alreadyPresent);
    }

    [Fact]
    public void OcrCerCalculator_ComputesExactNormalizedLevenshteinCer()
    {
        Assert.Equal(0.0, OcrCerCalculator.ComputeCer("1,850,000 VND", "1,850,000   VND"));
        // 1 substituted digit out of 10 characters -> CER = 0.1
        Assert.Equal(0.1, OcrCerCalculator.ComputeCer("1850000000", "1950000000"));
        Assert.Equal(1.0, OcrCerCalculator.ComputeCer("Non-empty", ""));
        Assert.Equal(0.0, OcrCerCalculator.ComputeCer("", "   "));
    }

    [Fact]
    public async Task AgentPlanner_SetsReasoningEffortNoneOnTools_AndFallsBackToJsonWhenToolsRejected()
    {
        var prompts = CreatePromptSession();
        var seenOptions = new List<ChatOptions?>();
        var calls = 0;
        var client = new ScriptedChatClient((_, opts) =>
        {
            seenOptions.Add(opts);
            calls++;
            if (calls == 1)
                throw new InvalidOperationException("Simulated provider rejecting tool call schema");
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, """
                {"needs_table_query": false, "standalone_query": "OMB IRS Form 2848", "steps": [{"tool": "search_documents", "queries": ["OMB 2848"]}]}
                """));
        });

        var planner = new AgentPlanner(client, prompts);
        var plan = await planner.PlanAsync(
            "Mã OMB là gì?",
            [new ScopedSource(Guid.NewGuid(), "form2848.pdf", HasTables: true)],
            [new ChatTurn("user", "IRS Form 2848")],
            CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Equal(ReasoningEffort.None, seenOptions[0]?.Reasoning?.Effort);
        Assert.NotNull(seenOptions[0]?.Tools);
        Assert.Null(seenOptions[1]?.Tools);
        Assert.Null(seenOptions[1]?.Reasoning);
        Assert.False(plan.NeedsTableQuery);
        Assert.Equal("OMB IRS Form 2848", plan.StandaloneQuery);
        Assert.Single(plan.Steps);
    }

    private sealed class StubPromptSource(FrozenDictionary<string, PromptVersion> versions) : IPromptSource
    {
        public Task<FrozenDictionary<string, PromptVersion>> ReadAsync(CancellationToken ct) => Task.FromResult(versions);
    }

    private sealed class ScriptedChatClient(Func<IEnumerable<ChatMessage>, ChatOptions?, ChatResponse> handler) : IChatClient
    {
        public ScriptedChatClient(Func<IEnumerable<ChatMessage>, ChatResponse> handler)
            : this((msgs, _) => handler(msgs)) { }

        public string LastUserPayload { get; private set; } = string.Empty;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            LastUserPayload = list.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
            return Task.FromResult(handler(list, options));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, resp.Text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
