using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Persistence;
using DocMind.Infrastructure.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.IntegrationTests;

public sealed class RerankerFallbackAnd40kCliffTests
{
    [Fact]
    public async Task GroundingJudge_LiveMode_UsesStructuredAnswerDispositionEnumForMultilingualRefusals()
    {
        // Japanese refusal with no EN/VI keywords must be classified as Refusal via structured answer_disposition enum.
        var judgeClient = new StaticChatClient("""{"answer_disposition":"refusal","items":[]}""");
        var judge = new GroundingJudge(
            judgeClient,
            NullLogger<GroundingJudge>.Instance,
            useMock: false,
            prompts: PromptBaselineTests.Session());

        var evidence = new[]
        {
            new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "manual.pdf", 0, "Operating temperature is 25C.", null, 1, 0.9, 0.8, 0.85)
        };
        var result = await judge.JudgeDetailedAsync(
            "この製品の保証期間は何年ですか？",
            "提供された資料には保証期間に関する記載が見当たりません。",
            evidence);

        Assert.Equal(GroundingStatuses.Refusal, result.Status);
        Assert.Null(result.Scores);
        Assert.Equal(1, judgeClient.Calls);
    }

    [PostgresFact]
    public async Task AboveFullContextBudget_AttachesBoundedCorpusOverviewBackbone_AndPlannerFileNameIsSoftBoost()
    {
        var seenPrompts = new ConcurrentBag<string>();
        var planner = new ScriptedPlannerAndCaptureClient(
            """{"steps":[{"tool":"search_documents","query":"PUMP-X500","fileName":"alpha_base.md"}]}""",
            seenPrompts);

        using var factory = new DocMindWebFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Rag:EnableAgentPlanner", "true");
            // Force scoped corpus above FullContextMaxTokens so the 40k backbone triggers cleanly.
            builder.UseSetting("Rag:FullContextMaxTokens", "120");
            builder.UseSetting("Rag:RetrievalMode", "Fast");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(planner);
                services.AddKeyedSingleton<IChatClient>("bounded-retry", planner);
                services.AddKeyedSingleton<IChatClient>("ocr-vision-bounded-retry", planner);
            });
        });
        using var client = factory.CreateClient();

        var padding = string.Join(' ', Enumerable.Repeat("technical specification paragraph for turbine maintenance", 30));
        var docBase = await UploadMarkdownAsync(client, "alpha_base.md",
            $"# Alpha Base Catalog\nSKU: PUMP-X500\nAmount: 45,000,000 VND\n{padding}");
        var docAddendum = await UploadMarkdownAsync(client, "beta_revision.md",
            $"# Beta Revision Schedule\nSKU: PUMP-X500\nUpdated Amount: 51,500,000 VND\n{padding}");

        var res = await client.PostAsJsonAsync("/api/chat/stream", new ChatRequest(
            "What are the listed amounts for PUMP-X500?",
            DocumentIds: [docBase, docAddendum],
            TopK: 4));
        var raw = await res.EnsureSuccessStatusCode().Content.ReadAsStringAsync();

        // Both documents must be retrieved (planner fileName was a soft boost, NOT a hard filter!).
        Assert.Contains("alpha_base.md", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("beta_revision.md", raw, StringComparison.OrdinalIgnoreCase);

        // Above FullContext budget, <corpus_overview> root summaries must be attached before <source>.
        var answerPrompt = Assert.Single(seenPrompts, p => p.Contains("<reference_data>", StringComparison.Ordinal));
        var overviewIdx = answerPrompt.IndexOf("<corpus_overview>", StringComparison.Ordinal);
        var sourceIdx = answerPrompt.IndexOf("<source ", StringComparison.Ordinal);
        Assert.True(overviewIdx >= 0 && sourceIdx > overviewIdx,
            $"Expected <corpus_overview> before <source> above FullContextMaxTokens. Prompt:\n{answerPrompt}");
    }

    [PostgresFact]
    public async Task StructuredTable_UsesPersistedUnitScaleAndCurrency_InsteadOfRawMagnitudeBillionGuess()
    {
        using var factory = new DocMindWebFactory();
        using var client = factory.CreateClient();

        var csv = "Department,Budget (thousand USD)\nR&D,600000000\nOps,600000000\n";
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(csv));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(content, "file", "budget_thousands.csv");
        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var json = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = json.GetProperty("id").GetGuid();
        var jobId = json.GetProperty("jobId").GetGuid();
        for (var i = 0; i < 60; i++)
        {
            var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
            if (job.GetProperty("status").GetString() == "Ready") break;
            await Task.Delay(50);
        }

        using var scope = factory.Services.CreateScope();
        var tableSvc = scope.ServiceProvider.GetRequiredService<IStructuredTableQueryService>();
        var answer = await tableSvc.TryAnswerAsync(
            "SUM(Budget (thousand USD))",
            new RetrievalScope(null, null, [docId], null));

        Assert.NotNull(answer);
        Assert.DoesNotContain("tỷ", answer!.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("USD", answer.Text, StringComparison.Ordinal);
        Assert.Contains("1,000", answer.Text, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task TreeSummaryWorker_DoesNotGloballyPauseWhenAnotherTenantHasActiveIngestionJob()
    {
        using var factory = new DocMindWebFactory();
        using var client = factory.CreateClient();
        var docId = await UploadMarkdownAsync(client, "summary_target.md", "# Target\n\nSection A details.\n\n## Sub\n\nMore text.");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var doc = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == docId);
            doc.SummaryPending = true;
            await db.Nodes.IgnoreQueryFilters()
                .Where(n => n.DocumentId == docId)
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.SummaryText, (string?)null));

            // Insert an active Queued ingestion job for a completely different tenant.
            var otherTenant = Guid.NewGuid();
            var otherNb = new Notebook { TenantId = otherTenant, Title = "Other Tenant NB" };
            var otherDoc = new KnowledgeDocument
            {
                TenantId = otherTenant,
                NotebookId = otherNb.Id,
                FileName = "busy.pdf",
                ContentType = "application/pdf",
                ContentHash = "other-busy-hash",
                Status = DocumentStatus.Processing
            };
            db.Notebooks.Add(otherNb);
            db.Documents.Add(otherDoc);
            db.IngestionJobs.Add(new IngestionJob
            {
                TenantId = otherTenant,
                NotebookId = otherNb.Id,
                DocumentId = otherDoc.Id,
                FileName = "busy.pdf",
                ContentType = "application/pdf",
                ContentHash = "other-busy-hash",
                StagingPath = "s3://other/busy.pdf",
                Status = IngestionJobStatus.Processing
            });
            await db.SaveChangesAsync();
        }

        var worker = new DocumentTreeSummaryWorker(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DocumentTreeSummaryWorker>.Instance);
        var ran = await worker.RunPendingPassAsync(CancellationToken.None);
        Assert.True(ran);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var doc = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == docId);
            Assert.False(doc.SummaryPending);
        }
    }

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

    private sealed class StaticChatClient(string response) : IChatClient
    {
        public int Calls { get; private set; }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, response)));
        }
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ScriptedPlannerAndCaptureClient(string planJson, ConcurrentBag<string> seenPrompts) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, planJson)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            seenPrompts.Add(string.Join("\n", messages.Select(m => m.Text)));
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Listed amounts are shown in [1] and [2].");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
