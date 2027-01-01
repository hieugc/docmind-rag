using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DocMind.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocMind.IntegrationTests;

public sealed class BoundedSupplementaryRetrievalTests
{
    [PostgresFact]
    public async Task AutoMode_ContractCodeInRound1_RecoversAppendixInRound2_WithSingleCitationsEventBeforeTokens()
    {
        var planner = new ScriptedPlannerClient(
            round1Plan: """{"steps":[{"tool":"search_documents","query":"hop dong chinh","fileName":"hop_dong_chinh.md"}]}""",
            round2Rewrite: "PL-2027-09 VAT gia dieu chinh");

        using var factory = CreateFactory(planner, retrievalMode: "Auto");
        using var client = factory.CreateClient();

        var contractId = await UploadMarkdownAsync(client, "hop_dong_chinh.md",
            "# Hop dong khung HD-2027-01\nDieu 4: Gia dieu chinh va thue suat duoc quy dinh tai Phu luc PL-2027-09.");
        var appendixId = await UploadMarkdownAsync(client, "phu_luc_PL_2027_09.md",
            "# Phu luc PL-2027-09\nAp dung cho Hop dong HD-2027-01.\nGia hieu luc: 55.000.000 VND\nThue VAT: 8%");
        var outsideId = await UploadMarkdownAsync(client, "outside_secret.md",
            "# Tai lieu ngoai pham vi\nPhu luc PL-2027-09 gia gia mao 1 VND VAT 0%");

        var events = await StreamEventsAsync(client, new ChatRequest(
            "Gia hieu luc va VAT theo hop dong HD-2027-01 la bao nhieu?",
            DocumentIds: [contractId, appendixId],
            TopK: 3));

        var citationEvents = events.Where(e => e.GetProperty("type").GetString() == "citations").ToArray();
        Assert.Single(citationEvents);
        var citationsIndex = events.FindIndex(e => e.GetProperty("type").GetString() == "citations");
        var firstTokenIndex = events.FindIndex(e => e.GetProperty("type").GetString() == "token");
        Assert.True(citationsIndex >= 0 && firstTokenIndex > citationsIndex);

        var metrics = citationEvents[0].GetProperty("metrics");
        Assert.True(metrics.TryGetProperty("retrievalMode", out var modeProp), "N3 must expose metrics.retrievalMode.");
        Assert.Equal("Auto", modeProp.GetString());
        Assert.True(metrics.TryGetProperty("retrievalRounds", out var roundsProp), "N3 must expose metrics.retrievalRounds.");
        Assert.Equal(2, roundsProp.GetInt32());
        Assert.True(metrics.TryGetProperty("toolCallsExecuted", out var toolsProp) && toolsProp.GetInt32() >= 2,
            "N3 must track toolCallsExecuted separately from retrievalRounds.");
        Assert.Equal("recovered", metrics.GetProperty("supplementaryStopReason").GetString());

        var citedFiles = citationEvents[0].GetProperty("citations").EnumerateArray()
            .Select(c => c.GetProperty("fileName").GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("phu_luc_PL_2027_09.md", citedFiles);
        Assert.DoesNotContain("outside_secret.md", citedFiles);
        Assert.NotEqual(Guid.Empty, outsideId);
    }

    [PostgresFact]
    public async Task AutoMode_WhenCragConsumesRound2_NeverOpensRound3EvenIfVatStillMissing()
    {
        var planner = new ScriptedPlannerClient(
            round1Plan: """{"requireCoverage":true,"steps":[{"tool":"search_documents","query":"ALPHA-ITEM"}]}""",
            round2Rewrite: "BETA-ITEM");

        using var factory = CreateFactory(planner, retrievalMode: "Auto");
        using var client = factory.CreateClient();

        var docA = await UploadMarkdownAsync(client, "quote_a.md", "# Quote A\nALPHA-ITEM price 10.000.000 VND");
        var docB = await UploadMarkdownAsync(client, "quote_b.md", "# Quote B\nBETA-ITEM price 12.000.000 VND");

        var events = await StreamEventsAsync(client, new ChatRequest(
            "So sanh gia va VAT giua Quote A va Quote B",
            DocumentIds: [docA, docB],
            TopK: 1));

        var citationsEvent = Assert.Single(events, e => e.GetProperty("type").GetString() == "citations");
        var metrics = citationsEvent.GetProperty("metrics");
        Assert.Equal("Auto", metrics.GetProperty("retrievalMode").GetString());
        Assert.Equal(2, metrics.GetProperty("retrievalRounds").GetInt32());
        Assert.Equal("crag_used_round2", metrics.GetProperty("supplementaryStopReason").GetString());
        Assert.True(planner.PlanCalls <= 2, "Must never invoke a third retrieval/rewrite round after CRAG.");
    }

    [PostgresFact]
    public async Task AutoMode_WhenRound1IsSufficient_StopsAtRound1_AndGreetingPreserved()
    {
        var planner = new ScriptedPlannerClient(
            round1Plan: """{"steps":[{"tool":"search_documents","query":"COMPLETE-1"}]}""",
            round2Rewrite: "unused");

        using var factory = CreateFactory(planner, retrievalMode: "Auto");
        using var client = factory.CreateClient();

        var doc = await UploadMarkdownAsync(client, "complete_quote.md",
            "# Complete Quote\nSKU: COMPLETE-1\nGia hieu luc: 20.000.000 VND\nThue VAT: 10%");

        var events = await StreamEventsAsync(client, new ChatRequest(
            "Gia va VAT cua COMPLETE-1 la bao nhieu?",
            DocumentIds: [doc],
            TopK: 3));

        var citationsEvent = Assert.Single(events, e => e.GetProperty("type").GetString() == "citations");
        var metrics = citationsEvent.GetProperty("metrics");
        Assert.Equal("Auto", metrics.GetProperty("retrievalMode").GetString());
        Assert.Equal(1, metrics.GetProperty("retrievalRounds").GetInt32());
        Assert.Equal("sufficient", metrics.GetProperty("supplementaryStopReason").GetString());

        // Standalone greeting bypasses retrieval completely even in Auto mode.
        var greetEvents = await StreamEventsAsync(client, new ChatRequest("Xin chào bạn"));
        var greetCitations = Assert.Single(greetEvents, e => e.GetProperty("type").GetString() == "citations");
        Assert.Empty(greetCitations.GetProperty("citations").EnumerateArray());
    }

    [PostgresFact]
    public async Task AutoMode_WhenRound2FindsNoNewEvidence_StopsWithNoNewEvidenceReason()
    {
        var planner = new ScriptedPlannerClient(
            round1Plan: """{"steps":[{"tool":"search_documents","query":"PUMP-882"}]}""",
            round2Rewrite: "PUMP-882");

        using var factory = CreateFactory(planner, retrievalMode: "Auto");
        using var client = factory.CreateClient();

        var doc = await UploadMarkdownAsync(client, "missing_tax_only.md",
            "# Quote Sheet\nSKU: PUMP-882\nGia hieu luc: 9.000.000 VND");

        var events = await StreamEventsAsync(client, new ChatRequest(
            "Gia va thue VAT cua PUMP-882 la bao nhieu?",
            DocumentIds: [doc],
            TopK: 3));

        var citationsEvent = Assert.Single(events, e => e.GetProperty("type").GetString() == "citations");
        var metrics = citationsEvent.GetProperty("metrics");
        Assert.Equal(2, metrics.GetProperty("retrievalRounds").GetInt32());
        Assert.Equal("no_new_evidence", metrics.GetProperty("supplementaryStopReason").GetString());
    }

    [PostgresFact]
    public async Task V4Review_CragAndAuto_RespectOneRoundAndOneToolCallBudget()
    {
        var planner = new ScriptedPlannerClient(
            round1Plan: """{"requireCoverage":true,"steps":[{"tool":"search_documents","query":"ALPHA-ITEM"}]}""",
            round2Rewrite: "BETA-ITEM");
        using var parent = CreateFactory(planner, retrievalMode: "Auto");
        using var app = parent.WithWebHostBuilder(b =>
            b.UseSetting("Rag:MaxRetrievalRounds", "1").UseSetting("Rag:MaxToolCallsPerRequest", "1"));
        using var client = app.CreateClient();

        var a = await UploadMarkdownAsync(client, "a.md", "# Quote A\nALPHA-ITEM price 10.000.000 VND");
        var b = await UploadMarkdownAsync(client, "b.md", "# Quote B\nBETA-ITEM price 12.000.000 VND");

        using var scope = app.Services.CreateScope();
        var policy = scope.ServiceProvider.GetRequiredService<DocMind.Application.Services.RagContextPolicy>();
        Assert.Equal(1, policy.MaxRetrievalRounds);
        Assert.Equal(1, policy.MaxToolCallsPerRequest);

        var events = await StreamEventsAsync(client, new ChatRequest(
            "So sanh gia va VAT giua Quote A va Quote B", DocumentIds: [a, b], TopK: 1));
        var metrics = Assert.Single(events, e => e.GetProperty("type").GetString() == "citations").GetProperty("metrics");
        Assert.True(metrics.GetProperty("retrievalRounds").GetInt32() <= 1,
            $"Expected rounds <= 1, got {metrics.GetProperty("retrievalRounds").GetInt32()}");
        Assert.True(metrics.GetProperty("toolCallsExecuted").GetInt32() <= 1,
            $"Expected toolCalls <= 1, got {metrics.GetProperty("toolCallsExecuted").GetInt32()}");
        Assert.Equal("budget_exhausted", metrics.GetProperty("supplementaryStopReason").GetString());
    }

    [PostgresFact]
    public async Task V4Review_AutoNoNewEvidenceRound2_RecordedInFullPipelineTraceAsSupplementaryRetrieval()
    {
        var planner = new ScriptedPlannerClient(
            round1Plan: """{"steps":[{"tool":"search_documents","query":"PUMP-882"}]}""",
            round2Rewrite: "PUMP-882");
        using var factory = CreateFactory(planner, retrievalMode: "Auto");
        using var client = factory.CreateClient();

        await UploadMarkdownAsync(client, "missing_tax_only.md",
            "# Quote Sheet\nSKU: PUMP-882\nGia hieu luc: 9.000.000 VND");
        const string question = "Gia va thue VAT cua PUMP-882 la bao nhieu?";
        var events = await StreamEventsAsync(client, new ChatRequest(question, TopK: 3));
        var metrics = Assert.Single(events, e => e.GetProperty("type").GetString() == "citations").GetProperty("metrics");
        Assert.Equal(2, metrics.GetProperty("retrievalRounds").GetInt32());
        Assert.Equal("no_new_evidence", metrics.GetProperty("supplementaryStopReason").GetString());

        planner.PlanCalls = 0;
        using var scope = factory.Services.CreateScope();
        var evaluator = scope.ServiceProvider.GetRequiredService<DocMind.Application.Services.RetrievalEvaluator>();
        var report = await evaluator.EvaluateAsync([new(question, "missing_tax_only.md", [])],
            3, pipeline: EvaluationPipeline.FullPipeline);
        var trace = Assert.Single(report.Cases).Retrieval!;
        var round2 = Assert.Single(trace.Steps, step => step.Round == 2);
        Assert.Equal("supplementary_retrieval", round2.Tool);
    }

    [PostgresFact]
    public async Task V4Review_PlannerSingleFileFilter_WithMultiFileEntitySku_ExpandsScopeAndDetectsConflict()
    {
        // Simulates Live V4 Q5.1: planner narrows to bang_gia_goc.md even though PUMP-X500 also appears in phu_luc_dieu_chinh.md.
        var planner = new ScriptedPlannerClient(
            round1Plan: """{"steps":[{"tool":"search_documents","query":"PUMP-X500","fileName":"bang_gia_goc.md"}]}""",
            round2Rewrite: "PUMP-X500");
        using var factory = CreateFactory(planner, retrievalMode: "Fast");
        using var client = factory.CreateClient();

        var docBase = await UploadMarkdownAsync(client, "bang_gia_goc.md",
            "# Bang gia goc 2027\nSKU: PUMP-X500\nDon gia: 45,000,000 VND (chua VAT 10%)");
        var docAddendum = await UploadMarkdownAsync(client, "phu_luc_dieu_chinh.md",
            "# Phu luc dieu chinh 01\nSKU: PUMP-X500\nDon gia moi: 51,500,000 VND (chua VAT 10%)");

        var events = await StreamEventsAsync(client, new ChatRequest(
            "Don gia niem yet cua may bom PUMP-X500 la bao nhieu VND?",
            DocumentIds: [docBase, docAddendum],
            TopK: 5));

        var citationsEvent = Assert.Single(events, e => e.GetProperty("type").GetString() == "citations");
        var citedFiles = citationsEvent.GetProperty("citations").EnumerateArray()
            .Select(c => c.GetProperty("fileName").GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("bang_gia_goc.md", citedFiles);
        Assert.Contains("phu_luc_dieu_chinh.md", citedFiles);
        Assert.True(citationsEvent.GetProperty("metrics").GetProperty("evidenceAssessment").GetProperty("hasConflicts").GetBoolean());
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> CreateFactory(
        ScriptedPlannerClient planner, string retrievalMode)
        => new DocMindWebFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Rag:EnableAgentPlanner", "true");
            builder.UseSetting("Rag:FullContextMaxTokens", "0");
            builder.UseSetting("Rag:RetrievalMode", retrievalMode);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(planner);
                services.AddKeyedSingleton<IChatClient>("bounded-retry", planner);
                services.AddKeyedSingleton<IChatClient>("ocr-vision-bounded-retry", planner);
            });
        });

    private static async Task<Guid> UploadMarkdownAsync(HttpClient client, string fileName, string markdown)
    {
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(markdown));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(content, "file", fileName);
        var uploadRes = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadRes.StatusCode);
        var json = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
        var docId = json.GetProperty("id").GetGuid();
        var jobId = json.GetProperty("jobId").GetGuid();
        for (var i = 0; i < 60; i++)
        {
            var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
            var status = job.GetProperty("status").GetString();
            if (status == "Ready") return docId;
            if (status == "Failed") throw new InvalidOperationException($"Upload failed: {job}");
            await Task.Delay(50);
        }
        throw new TimeoutException($"Upload job {jobId} did not finish.");
    }

    private static async Task<List<JsonElement>> StreamEventsAsync(HttpClient client, ChatRequest request)
    {
        var res = await client.PostAsJsonAsync("/api/chat/stream", request);
        var raw = await res.EnsureSuccessStatusCode().Content.ReadAsStringAsync();
        var list = new List<JsonElement>();
        foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            list.Add(JsonDocument.Parse(line["data: ".Length..]).RootElement.Clone());
        }
        return list;
    }

    private sealed class ScriptedPlannerClient(string round1Plan, string round2Rewrite) : IChatClient
    {
        public int PlanCalls;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref PlanCalls);
            var text = call == 1
                ? round1Plan
                : JsonSerializer.Serialize(new { query = round2Rewrite });
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Tra loi co can cu theo nguon [1].");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
