using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.IntegrationTests;

public sealed class LiveV2RemediationTests
{
    private sealed class CancelLogoutRequestFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (ctx, inner) =>
            {
                if (HttpMethods.IsPost(ctx.Request.Method)
                    && ctx.Request.Path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase)
                    && ctx.Request.Headers.ContainsKey("X-Test-Abort-Logout"))
                {
                    using var cts = new CancellationTokenSource();
                    cts.Cancel();
                    ctx.RequestAborted = cts.Token;
                }
                await inner();
            });
            next(app);
        };
    }

    [PostgresFact]
    public async Task Logout_RevokesAccountTokens_EvenWhenRequestAbortedIsCancelled()
    {
        using var root = new EnforcedAuthWebFactory().WithWebHostBuilder(b =>
        {
            b.ConfigureServices(s => s.AddSingleton<IStartupFilter, CancelLogoutRequestFilter>());
        });

        using var admin = root.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Admin-Key", "test-admin-key");

        var email = $"logout-abort-{Guid.NewGuid():N}@docmind.local";
        var create = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Logout Abort Guard",
            email,
            password = "StrongPassword!2026",
            ttlHours = 24,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var userClient = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var login = await userClient.PostAsJsonAsync("/api/auth/login", new { email, password = "StrongPassword!2026" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = await login.Content.ReadFromJsonAsync<JsonElement>();
        var token = loginBody.GetProperty("token").GetString()!;

        using var beforeLogout = new HttpRequestMessage(HttpMethod.Get, "/api/notebooks");
        beforeLogout.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await root.CreateClient().SendAsync(beforeLogout)).StatusCode);

        // Simulate browser navigating away and aborting the logout HTTP connection mid-flight.
        using var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        logoutReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        logoutReq.Headers.Add("X-Test-Abort-Logout", "1");
        var logoutResp = await userClient.SendAsync(logoutReq);
        Assert.Equal(HttpStatusCode.NoContent, logoutResp.StatusCode);

        using var afterLogout = new HttpRequestMessage(HttpMethod.Get, "/api/notebooks");
        afterLogout.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var reuseResp = await root.CreateClient().SendAsync(afterLogout);
        Assert.Equal(HttpStatusCode.Unauthorized, reuseResp.StatusCode);
    }

    private sealed class FixedPlanChatClient(string planJson) : DelegatingChatClient(new MockChatClient())
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, planJson)));

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Overview summary [1]");
        }
    }

    [PostgresFact]
    public async Task OverviewQuery_CoalescesPlannerFileFilteredOverviews_IntoFullNotebookInventory()
    {
        const string threePdfOverviewPlan = """
            {
              "steps": [
                {"tool": "get_document_overview", "fileName": "01_w9.pdf"},
                {"tool": "get_document_overview", "fileName": "02_rag.pdf"},
                {"tool": "get_document_overview", "fileName": "03_nist.pdf"}
              ]
            }
            """;

        using var plannerClient = new FixedPlanChatClient(threePdfOverviewPlan);
        using var root = new DocMindWebFactory();
        using var app = root.WithWebHostBuilder(b => b
            .UseSetting("Rag:EnableAgentPlanner", "true")
            .UseSetting("Rag:FullContextMaxTokens", "0")
            .ConfigureTestServices(s =>
            {
                s.AddKeyedSingleton<IChatClient>("bounded-retry", plannerClient);
                s.AddSingleton<IChatClient>(plannerClient);
            }));

        using var scope = app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<IDocumentStore>();
        var notebook = await store.EnsureDefaultNotebookAsync();

        var files = new[] { "01_w9.pdf", "02_rag.pdf", "03_nist.pdf", "04_budget.xlsx", "05_team.md" };
        var docIds = new List<Guid>();
        foreach (var file in files)
        {
            var doc = new KnowledgeDocument
            {
                FileName = file,
                ContentHash = $"hash-{file}",
                ContentType = "application/octet-stream",
                TenantId = notebook.TenantId,
                NotebookId = notebook.Id,
                Status = DocumentStatus.Indexed
            };
            var rootNode = DocumentTreeBuilder.CreateRoot(doc) with { SummaryText = $"Summary for {file}" };
            doc.Nodes.Add(rootNode);
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id,
                NodeId = rootNode.Id,
                ChunkIndex = 0,
                Content = $"First passage of {file}"
            });
            await store.SaveAsync(doc);
            docIds.Add(doc.Id);
        }

        var chat = sp.GetRequiredService<RagChatService>();

        // 1. Whole-notebook inventory query MUST cover all 5 files even when planner emitted 3 file-filtered overviews.
        IReadOnlyList<Citation> allHits = [];
        await foreach (var ev in chat.StreamAnswerAsync(new ChatRequest(
            "Trong các tài liệu mình vừa tải lên có những gì? Tóm tắt ngắn gọn từng tài liệu giúp mình.",
            NotebookId: notebook.Id, DocumentIds: docIds, TopK: 5), "Mock"))
        {
            if (ev.Citations is not null) allHits = ev.Citations;
        }
        var coveredFiles = allHits.Select(c => c.FileName).Distinct().OrderBy(n => n).ToArray();
        Assert.Equal(files.OrderBy(n => n).ToArray(), coveredFiles);

        // 2. When user explicitly names a specific file, keep the planner's file-scoped overview filter.
        const string singleFilePlan = """{"steps":[{"tool":"get_document_overview","fileName":"01_w9.pdf"}]}""";
        using var singleClient = new FixedPlanChatClient(singleFilePlan);
        using var singleApp = root.WithWebHostBuilder(b => b
            .UseSetting("Rag:EnableAgentPlanner", "true")
            .UseSetting("Rag:FullContextMaxTokens", "0")
            .ConfigureTestServices(s =>
            {
                s.AddKeyedSingleton<IChatClient>("bounded-retry", singleClient);
                s.AddSingleton<IChatClient>(singleClient);
            }));
        using var singleScope = singleApp.Services.CreateScope();
        var singleStore = singleScope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var singleNb = await singleStore.EnsureDefaultNotebookAsync();
        var singleIds = new List<Guid>();
        foreach (var file in new[] { "01_w9.pdf", "04_budget.xlsx" })
        {
            var doc = new KnowledgeDocument
            {
                FileName = file, ContentHash = $"s-{file}", ContentType = "application/octet-stream",
                TenantId = singleNb.TenantId, NotebookId = singleNb.Id, Status = DocumentStatus.Indexed
            };
            var rootNode = DocumentTreeBuilder.CreateRoot(doc) with { SummaryText = $"Summary for {file}" };
            doc.Nodes.Add(rootNode);
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id, NodeId = rootNode.Id,
                ChunkIndex = 0, Content = $"Passage of {file}"
            });
            await singleStore.SaveAsync(doc);
            singleIds.Add(doc.Id);
        }
        var singleChat = singleScope.ServiceProvider.GetRequiredService<RagChatService>();
        IReadOnlyList<Citation> namedHits = [];
        await foreach (var ev in singleChat.StreamAnswerAsync(new ChatRequest(
            "Tóm tắt tài liệu 01_w9.pdf giúp mình.",
            NotebookId: singleNb.Id, DocumentIds: singleIds, TopK: 5), "Mock"))
        {
            if (ev.Citations is not null) namedHits = ev.Citations;
        }
        Assert.Equal(["01_w9.pdf"], namedHits.Select(c => c.FileName).Distinct().ToArray());
    }

    private sealed class ThreeStepSearchPlannerAndCapturer(string planJson) : DelegatingChatClient(new MockChatClient())
    {
        public string ReferenceData { get; private set; } = string.Empty;

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, planJson)));

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ReferenceData = messages.ElementAt(1).Text ?? string.Empty;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Verified answer [1]");
        }
    }

    private sealed class ConditionalTranslator : ITableQueryTranslator
    {
        public Task<TableQueryPlan?> TranslateAsync(string query, IReadOnlyList<TableSheetEvidence> sheets, CancellationToken ct = default)
            => Task.FromResult<TableQueryPlan?>(query.Contains("lương", StringComparison.OrdinalIgnoreCase)
                ? new TableQueryPlan("SUM", "ThucNhan_VND", "NhanSu_Luong", GroupBy: "PhongBan")
                : null);
    }

    [PostgresFact]
    public async Task AutoInjectedQueryTables_RunsWhenPlannerOmitsIt_PreservesAllThreeSearchSteps_AndSeparatesMetrics()
    {
        const string threeSearchPlan = """
            {
              "steps": [
                {"tool": "search_documents", "queries": ["policy"], "fileName": "p1.pdf"},
                {"tool": "search_documents", "queries": ["policy"], "fileName": "p2.pdf"},
                {"tool": "search_documents", "queries": ["policy"], "fileName": "p3.pdf"}
              ]
            }
            """;

        using var chatClient = new ThreeStepSearchPlannerAndCapturer(threeSearchPlan);
        using var root = new DocMindWebFactory();
        using var app = root.WithWebHostBuilder(b => b
            .UseSetting("Rag:EnableAgentPlanner", "true")
            .UseSetting("Rag:FullContextMaxTokens", "0")
            .ConfigureTestServices(s =>
            {
                s.AddKeyedSingleton<IChatClient>("bounded-retry", chatClient);
                s.AddSingleton<IChatClient>(chatClient);
                s.AddScoped<ITableQueryTranslator, ConditionalTranslator>();
            }));

        using var scope = app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<IDocumentStore>();
        var notebook = await store.EnsureDefaultNotebookAsync();

        var docIds = new List<Guid>();
        foreach (var pdf in new[] { "p1.pdf", "p2.pdf", "p3.pdf" })
        {
            var doc = new KnowledgeDocument
            {
                FileName = pdf, ContentHash = $"h-{pdf}", ContentType = "application/pdf",
                TenantId = notebook.TenantId, NotebookId = notebook.Id, Status = DocumentStatus.Indexed
            };
            var rootNode = DocumentTreeBuilder.CreateRoot(doc) with { SummaryText = $"Summary {pdf}" };
            doc.Nodes.Add(rootNode);
            doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = rootNode.Id, ChunkIndex = 0, Content = $"HR policy in {pdf}" });
            await store.SaveAsync(doc);
            docIds.Add(doc.Id);
        }

        // Persist a real spreadsheet with NhanSu_Luong so PlannerSourcesAsync reports HasTables = true.
        var xlsx = new KnowledgeDocument
        {
            FileName = "payroll.xlsx", ContentHash = "h-payroll",
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            TenantId = notebook.TenantId, NotebookId = notebook.Id, Status = DocumentStatus.Indexed
        };
        var sheetNodeId = Guid.NewGuid();
        var xlsxRoot = DocumentTreeBuilder.CreateRoot(xlsx) with { SummaryText = "Payroll sheet" };
        var tableNode = new DocumentNode
        {
            Id = sheetNodeId, TenantId = notebook.TenantId, NotebookId = notebook.Id, DocumentId = xlsx.Id,
            ParentId = xlsxRoot.Id, Path = $"{xlsxRoot.Path}.t1", NodeType = DocumentNodeType.Table,
            Title = "NhanSu_Luong", Depth = 1, OrderIndex = 1
        };
        xlsx.Nodes.Add(xlsxRoot);
        xlsx.Nodes.Add(tableNode);
        var chunk = new DocumentChunk
        {
            DocumentId = xlsx.Id, NodeId = sheetNodeId, ChunkIndex = 0, Content = "NhanSu_Luong rows",
            SourceMetaJson = DocumentSourceMeta.Serialize(new DocumentSourceMeta(Sheet: "NhanSu_Luong", RowStart: 1, RowEnd: 3))
        };
        xlsx.Chunks.Add(chunk);
        var parsed = new ParsedSheet("NhanSu_Luong", [
            new ParsedTableRow(1, ["MaNV", "PhongBan", "ThucNhan_VND"]),
            new ParsedTableRow(2, ["NV-101", "Kỹ thuật", "100"]),
            new ParsedTableRow(3, ["NV-102", "Kỹ thuật", "200"])
        ]);
        xlsx.Sheets.AddRange(SpreadsheetProfiles.Create(xlsx, [parsed]));
        await store.SaveAsync(xlsx);
        docIds.Add(xlsx.Id);

        var chat = sp.GetRequiredService<RagChatService>();

        // 1. Analytical query when planner omitted query_tables: must auto-inject query_tables AND keep all 3 search steps!
        IReadOnlyList<Citation> hits = [];
        RetrievalMetrics? metrics = null;
        await foreach (var ev in chat.StreamAnswerAsync(new ChatRequest(
            "Thống kê tổng lương thực nhận theo từng phòng ban giúp mình",
            NotebookId: notebook.Id, DocumentIds: docIds, TopK: 5), "OpenAI"))
        {
            if (ev.Citations is not null) hits = ev.Citations;
            if (ev.Metrics is not null) metrics = ev.Metrics;
        }

        Assert.Contains("SUM(ThucNhan_VND) = 300\n  (non-empty numeric cells: 2)", chatClient.ReferenceData, StringComparison.Ordinal);
        Assert.Contains(hits, c => c.FileName == "p3.pdf"); // 3rd planner step MUST NOT be dropped by .Take(3)!
        Assert.NotNull(metrics);
        Assert.True(metrics!.TableCalculationUsed);
        Assert.Equal("AgentRetrieval", metrics.ContextStrategy);

        // 2. Plain text query in the same notebook: must NOT fabricate a table calculation!
        RetrievalMetrics? textMetrics = null;
        await foreach (var ev in chat.StreamAnswerAsync(new ChatRequest(
            "Chính sách nghỉ phép năm của công ty là gì?",
            NotebookId: notebook.Id, DocumentIds: docIds, TopK: 5), "OpenAI"))
        {
            if (ev.Metrics is not null) textMetrics = ev.Metrics;
        }
        Assert.NotNull(textMetrics);
        Assert.False(textMetrics!.TableCalculationUsed);
        Assert.Equal("AgentRetrieval", textMetrics.ContextStrategy);
    }

    private sealed class CapturingPlanClient(string responseJson) : DelegatingChatClient(new MockChatClient())
    {
        public string SystemPrompt { get; private set; } = string.Empty;

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            SystemPrompt = messages.First(m => m.Role == ChatRole.System).Text ?? string.Empty;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseJson)));
        }
    }

    [Fact]
    public async Task TableQueryTranslator_PromptOverridesExternalFxContradiction_AndParsesCurrencyPlan()
    {
        const string fxJson = """
            {"isTableQuery":true,"operation":"sum","column":"Price","sheet":"BaoGia_ThietBi","groupBy":null,"filters":null,"targetCurrency":"VND","asOfDate":"2026-12-30"}
            """;
        using var client = new CapturingPlanClient(fxJson);
        var prompts = new PromptSession(FixedPromptSource.FromSeed(), NullLogger<PromptSession>.Instance, "OpenAI", "gpt-4.1-mini");
        var translator = new TableQueryTranslator(client, NullLogger<TableQueryTranslator>.Instance, useMock: false, prompts: prompts);

        var nodeId = Guid.NewGuid();
        var doc = new KnowledgeDocument
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            NotebookId = Guid.NewGuid(),
            FileName = "bang_luong_nhan_su_q4_2026.xlsx",
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ContentHash = "h-fx"
        };
        doc.Chunks.Add(new DocumentChunk
        {
            DocumentId = doc.Id,
            NodeId = nodeId,
            ChunkIndex = 0,
            Content = "BaoGia_ThietBi",
            SourceMetaJson = DocumentSourceMeta.Serialize(new DocumentSourceMeta(Sheet: "BaoGia_ThietBi", RowStart: 1, RowEnd: 2))
        });
        var sheet = SpreadsheetProfiles.Create(doc, [
            new ParsedSheet("BaoGia_ThietBi", [
                new ParsedTableRow(1, ["SKU", "ItemName", "Price", "Currency", "Unit", "VAT Basis", "Scale"]),
                new ParsedTableRow(2, ["PUMP-8840", "Booster Pump", "420.5", "USD", "unit", "exclusive", "1"])
            ])
        ]).Single();
        var evidence = new TableSheetEvidence(sheet, doc.FileName, sheet.Rows, []);

        var outcome = await translator.TranslateDetailedAsync(
            "Tính tổng đơn giá thiết bị quy đổi sang tiền Việt theo tỷ giá ngày 2026-12-30 giúp mình",
            [evidence]);

        Assert.Contains("external", client.SystemPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("do NOT set isTableQuery", client.SystemPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Currency", client.SystemPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TableTranslationStatus.Planned, outcome.Status);
        Assert.NotNull(outcome.Plan);
        Assert.Equal("BaoGia_ThietBi", outcome.Plan!.Sheet);
        Assert.Equal("VND", outcome.Plan.TargetCurrency);
        Assert.Equal("2026-12-30", outcome.Plan.AsOfDate);
    }
}
