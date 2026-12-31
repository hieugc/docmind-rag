using System.Runtime.CompilerServices;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Persistence;
using Microsoft.Extensions.AI;

namespace DocMind.IntegrationTests;

public sealed partial class V3Wave1And2ATests
{
    private sealed class CountingReranker : IReranker
    {
        public bool IsEnabled => true;
        public int Calls { get; private set; }
        public Task<RerankOutcome> RerankAsync(string query, IReadOnlyList<RetrievalResult> candidates,
            int topK, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new RerankOutcome(candidates.Reverse().ToArray(), 27, true, false));
        }
    }

    private sealed class CountingTables : IStructuredTableQueryService
    {
        public int Calls { get; private set; }
        public Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult<StructuredTableAnswer?>(null);
        }
    }

    private static async Task AddFileAsync(PostgresDocumentStore store, Notebook notebook, string file, int count)
    {
        var doc = Document(notebook, file);
        doc.Nodes.Add(DocumentTreeBuilder.CreateRoot(doc) with { SummaryText = $"Summary {file}" });
        for (var i = 0; i < count; i++)
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id, NodeId = doc.Id, ChunkIndex = i, Content = $"Raw passage {file} {i}", TokenEstimate = 8
            });
        doc.ChunkCount = count;
        await store.SaveAsync(doc);
    }

    private const string MixedPlan = """
        {"steps":[{"tool":"get_document_overview"},{"tool":"query_tables"},{"tool":"search_documents"}]}
        """;

    [PostgresFact]
    public async Task PureInventoryBypassesPlannerRerankerAndFullContextButStillStreamsFiveSummaries()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        string[] names = ["01_form.pdf", "02_paper.pdf", "03_nist.pdf", "04_budget.xlsx", "05_notes.md"];
        foreach (var file in names.Reverse()) await AddFileAsync(f.Store, notebook, file, 6);
        var reranker = new CountingReranker();
        var tables = new CountingTables();
        using var client = new ScriptedChat(MixedPlan);
        var chat = f.Chat(client, 40000, reranker, tables: tables);
        var result = await AskAsync(chat, new(
            "Trong các tài liệu mình vừa tải lên có những gì? Tóm tắt ngắn gọn từng tài liệu giúp mình.",
            NotebookId: notebook.Id, TopK: 5));
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, reranker.Calls);
        Assert.Equal(0, tables.Calls);
        Assert.Equal("Overview", result.Metrics.ContextStrategy);
        Assert.Equal(5, result.Metrics.CandidateCount);
        Assert.Equal(0, result.Metrics.RerankMs);
        Assert.False(result.Metrics.FullContextUsed);
        Assert.Equal(names, result.Citations.Select(c => c.FileName));
        Assert.Equal([1, 2, 3, 4, 5], result.Citations.Select(c => c.Index));
        Assert.Equal(1, client.Streams);
        Assert.Equal("Tổng quan [1] [2] [3] [4] [5]", result.Text);
        var passages = ReferenceDataFormat.TryParse(client.References)!;
        Assert.Equal(names.Select(n => $"Summary {n}"), passages.Select(p => p.Content));
        Assert.DoesNotContain("Raw passage", client.References);
        Assert.All(result.Citations, c => Assert.StartsWith("Raw passage", c.Snippet));
    }

    [PostgresFact]
    public async Task InventoryCanSpecifySummaryLengthOrLanguageWithoutRequestingSpecificEvidence()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "notes.md", 3);
        using var client = new ScriptedChat(MixedPlan);
        var chat = f.Chat(client, 40000);
        foreach (var query in new[]
        {
            "Tóm tắt các tài liệu, mỗi file 1–2 câu bằng tiếng Việt.",
            "List all files with a brief summary of each.",
            "Tổng quan các tài liệu trong notebook này."
        })
        {
            var result = await AskAsync(chat, new(query, NotebookId: notebook.Id));
            Assert.Equal("Overview", result.Metrics.ContextStrategy);
            Assert.Single(result.Citations);
        }
        Assert.Equal(0, client.Calls);
    }

    [PostgresFact]
    public async Task InventoryFallsBackToScopedEvidenceWhenSelectedNodeHasNoSummary()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        var doc = Document(notebook, "manual.pdf");
        var tree = new DocumentTreeBuilder(doc);
        var other = tree.Add(new("Outside", 1, "Other"), 0);
        var selected = tree.Add(new("Selected", 2, "Allowed"), 1);
        doc.Nodes.AddRange(tree.Build().Select(n => n.Id == doc.Id ? n with { SummaryText = "Outside summary" } : n));
        doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = other, ChunkIndex = 0, Content = "Outside" });
        doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = selected, ChunkIndex = 1, Content = "Selected" });
        doc.ChunkCount = 2;
        await f.Store.SaveAsync(doc);
        using var client = new ScriptedChat(MixedPlan);
        var result = await AskAsync(f.Chat(client, 40000), new("Tóm tắt các tài liệu",
            NotebookId: notebook.Id, SelectedNodeIds: [selected]));
        Assert.Equal(0, client.Calls);
        Assert.Equal(doc.Chunks[1].Id, Assert.Single(result.Citations).ChunkId);
        Assert.Equal("Selected", Assert.Single(ReferenceDataFormat.TryParse(client.References)!).Content);
        Assert.DoesNotContain("Outside", client.References);
    }

    [PostgresFact]
    public async Task MixedOverviewStillRunsPlannerTableAndSearch()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "budget.xlsx", 6);
        var tables = new CountingTables();
        using var client = new ScriptedChat(MixedPlan);
        var chat = f.Chat(client, 40000, new CountingReranker(), tables: tables);
        string[] queries =
        [
            "Trong các file có những gì và tổng chi phí là bao nhiêu?",
            "Tóm tắt các tài liệu và quy đổi USD sang VND theo tỷ giá 25000",
            "Tóm tắt các file về mã SKU-123 và SKU-456",
            "Tóm tắt các tài liệu về mục 9a",
            "Summarize the documents and compare their prices"
        ];
        foreach (var query in queries)
        {
            var result = await AskAsync(chat, new(query, NotebookId: notebook.Id));
            Assert.True(result.Metrics.FullContextUsed, query);
            Assert.Contains("Raw passage", client.References);
        }
        Assert.Equal(queries.Length, client.Calls);
        Assert.Equal(queries.Length, tables.Calls);
    }

    [PostgresFact]
    public async Task MixedOverviewDoesNotEvictCalculationFromAFullPlannerSchedule()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "a.pdf", 2);
        await AddFileAsync(f.Store, notebook, "b.pdf", 2);
        var tables = new CountingTables();
        using var client = new ScriptedChat("""
            {"steps":[{"tool":"search_documents","fileName":"a.pdf"},
                      {"tool":"search_documents","fileName":"b.pdf"},{"tool":"query_tables"}]}
            """);
        var result = await AskAsync(f.Chat(client, 40000, tables: tables),
            new("Trong các file có những gì và tổng chi phí bao nhiêu?", NotebookId: notebook.Id));
        Assert.Equal(1, tables.Calls);
        Assert.Equal(2, result.Citations.Count(c => c.FileName == "a.pdf"));
        Assert.Equal(2, result.Citations.Count(c => c.FileName == "b.pdf"));
    }

    [PostgresFact]
    public async Task NamedOverviewChecksBeyondTwentyPlannerSources()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        for (var i = 0; i < 20; i++) await AddFileAsync(f.Store, notebook, $"file{i:D2}.pdf", 1);
        await AddFileAsync(f.Store, notebook, "zebra.pdf", 1);
        using var client = new ScriptedChat("""{"steps":[{"tool":"get_document_overview","fileName":"zebra.pdf"}]}""");
        var result = await AskAsync(f.Chat(client, 40000), new("Trong các file hãy tóm tắt zebra.pdf", NotebookId: notebook.Id));
        Assert.Equal(1, client.Calls);
        Assert.Equal("zebra.pdf", Assert.Single(result.Citations).FileName);
    }

    [PostgresFact]
    public async Task GreetingsSkipRetrievalAndGeneration()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        using var client = new ScriptedChat(MixedPlan);
        var chat = f.Chat(client, 40000);
        foreach (var greeting in new[] { "Xin chào bạn!", "Hello there!" })
        {
            var result = await AskAsync(chat, new(greeting, NotebookId: notebook.Id));
            Assert.Empty(result.Citations);
            Assert.Contains("DocMind", result.Text);
        }
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, client.Streams);
    }

    [PostgresFact]
    public async Task DisabledAndEmptyPlansUseTheSameAutomaticRoutes()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "budget.xlsx", 3);
        foreach (var enabled in new[] { false, true })
        {
            using var client = new ScriptedChat("""{"steps":[]}""");
            var tables = new CountingTables();
            var reranker = new CountingReranker();
            var chat = new RagChatService(f.Embeddings, client, f.Store, reranker, f.Tenant, f.Prompts,
                f.Store, tableQuery: tables, ragPolicy: new RagContextPolicy(FullContextMaxTokens: 40000),
                agentPlanner: new AgentPlanner(client, f.Prompts, _ => ValueTask.FromResult(enabled)));

            var named = await AskAsync(chat, new("Trong các file tóm tắt budget.xlsx", NotebookId: notebook.Id));
            Assert.Equal("Overview", named.Metrics.ContextStrategy);
            Assert.Single(named.Citations);
            Assert.Equal(0, tables.Calls);
            Assert.Equal(1, reranker.Calls);
            Assert.Equal(27, named.Metrics.RerankMs);

            var mixed = await AskAsync(chat, new("Tóm tắt các file và tính tổng chi phí", NotebookId: notebook.Id));
            Assert.Equal("FullContext", mixed.Metrics.ContextStrategy);
            Assert.Equal(3, mixed.Citations.Count);
            Assert.Equal(1, tables.Calls);
            Assert.Equal(2, reranker.Calls);

            var ordinary = await AskAsync(chat, new("How much is the budget?", NotebookId: notebook.Id));
            Assert.Equal("FullContext", ordinary.Metrics.ContextStrategy);
            Assert.Equal(3, ordinary.Citations.Count);
            Assert.Equal(2, tables.Calls);
            Assert.Equal(2, reranker.Calls);
            Assert.Equal(enabled ? 3 : 0, client.Calls);
            Assert.Equal(3, client.Streams);
        }
    }

    [PostgresFact]
    public async Task EmptyTableFilterSkipsCalculationButSearchFallsBackOnlyToSelection()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "allowed.pdf", 2);
        await AddFileAsync(f.Store, notebook, "other.pdf", 1);
        var sources = await f.Store.SourcesAsync(new(notebook.Id, null, null, null), CancellationToken.None);
        var selected = sources.Single(s => s.FileName == "allowed.pdf");
        var tables = new CountingTables();
        using var client = new ScriptedChat("""
            {"steps":[{"tool":"query_tables","fileName":"other.pdf"},
                      {"tool":"search_documents","fileName":"other.pdf"}]}
            """);
        var result = await AskAsync(f.Chat(client, 40000, tables: tables),
            new("Compare the expenses", NotebookId: notebook.Id, DocumentIds: [selected.Id]));
        Assert.Equal(0, tables.Calls);
        Assert.Equal(1, client.Calls);
        Assert.Equal(2, result.Citations.Count);
        Assert.All(result.Citations, c => Assert.Equal(selected.Id, c.DocumentId));
        Assert.False(result.Metrics.RerankFallback);
        Assert.False(result.Metrics.Abstained);
        Assert.DoesNotContain("other.pdf", client.References);
    }

    [PostgresFact]
    public async Task GreetingAndFollowUpPersistLinkedTurnsBeforeDoneAndKeepAllStreamCitations()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "book.pdf", 43);
        using var client = new ScriptedChat("""{"steps":[{"tool":"search_documents"}]}""");
        var chat = f.Chat(client, 40000);
        Guid? sessionId = null;
        foreach (var query in new[] { "Xin chào bạn!", "Xin chào bạn, giá bao nhiêu?" })
        {
            f.Db.ChangeTracker.Clear();
            var greeting = sessionId is null;
            var events = new List<ChatStreamEvent>();
            await foreach (var ev in chat.StreamAnswerAsync(new(query, NotebookId: notebook.Id, SessionId: sessionId), "Mock"))
            {
                events.Add(ev);
                if (ev.Type != "done") continue;
                sessionId ??= ev.SessionId;
                Assert.NotNull(sessionId);
                Assert.NotNull(ev.MessageId);
                var saved = await f.Store.ListChatMessagesAsync(sessionId.Value);
                Assert.Equal(greeting ? 2 : 4, saved.Count);
                var reply = Assert.Single(saved, m => m.Id == ev.MessageId);
                var question = Assert.Single(saved, m => m.Id == reply.InReplyToId);
                Assert.Equal("user", question.Role);
                Assert.Equal(query, question.Content);
                Assert.Equal("assistant", reply.Role);
                Assert.Equal(string.Concat(events.Select(e => e.Delta)), reply.Content);
                Assert.Equal(EmbeddingBatchExecutor.EstimateTokens(reply.Content), reply.TokenEstimate);
                Assert.All(saved, m => Assert.Equal(f.Tenant.TenantId, m.TenantId));
                Assert.Equal(ev.Metrics, System.Text.Json.JsonSerializer.Deserialize<RetrievalMetrics>(
                    reply.MetricsJson!, System.Text.Json.JsonSerializerOptions.Web));
                if (greeting) Assert.Equal("[]", reply.CitationsJson);
                var persisted = System.Text.Json.JsonSerializer.Deserialize<Citation[]>(reply.CitationsJson!,
                    System.Text.Json.JsonSerializerOptions.Web)!;
                Assert.Equal(Enumerable.Range(1, greeting ? 0 : 24), persisted.Select(c => c.Index));
            }
            Assert.Equal("citations", events[0].Type);
            Assert.Equal("done", events[^1].Type);
            Assert.All(events, e => Assert.Equal(sessionId, e.SessionId));
            Assert.NotEmpty(events[1..^1]);
            Assert.All(events[1..^1], e => Assert.Equal("token", e.Type));
            Assert.Equal(Enumerable.Range(1, greeting ? 0 : 43), events[0].Citations!.Select(c => c.Index));
        }
        Assert.Equal(1, client.Calls);
        Assert.Equal(1, client.Streams);
    }

    private sealed class StreamProbe(params ChatResponseUpdate[] updates) : DelegatingChatClient(new MockChatClient())
    {
        public int OpeningFailures { get; init; }
        public bool FailAfterUpdates { get; init; }
        public bool WaitForCancellation { get; init; }
        public int Opened { get; private set; }
        public int Disposed { get; private set; }
        public CancellationToken ProviderToken { get; private set; }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Opened++;
            ProviderToken = cancellationToken;
            try
            {
                if (Opened <= OpeningFailures)
                    throw new HttpRequestException("Overloaded", null, System.Net.HttpStatusCode.ServiceUnavailable);
                foreach (var update in updates) yield return update;
                if (FailAfterUpdates)
                    throw new HttpRequestException("Rate limited", null, System.Net.HttpStatusCode.TooManyRequests);
                if (WaitForCancellation)
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            finally { Disposed++; }
        }
    }

    private sealed class RetryClock : TimeProvider
    {
        public int Delays { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays++;
            return TimeProvider.System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private static RagChatService StreamingChat(Fixture f, StreamProbe probe, TimeProvider? clock = null)
        => new(f.Embeddings, probe, f.Store, new NoOpReranker(), f.Tenant, f.Prompts, f.Store,
            ragPolicy: new(FullContextMaxTokens: 40000, CloudFirstTokenTimeoutSec: 1), timeProvider: clock);

    [PostgresFact]
    public async Task StreamRecordsFirstVisibleTextOnlyOnceIncludingFlushAndCombinesUsage()
    {
        using var f = new Fixture();
        var book = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, book, "guide.pdf", 1);
        var request = new ChatRequest("Explain the guide", NotebookId: book.Id);
        var measurements = new List<double>();
        var currentTest = new AsyncLocal<bool> { Value = true };
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument == DocMindTelemetry.FirstTokenDurationMs) owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, _, _) =>
        {
            if (currentTest.Value) measurements.Add(value);
        });
        listener.Start();
        using var empty = new StreamProbe();
        var noText = await AskAsync(StreamingChat(f, empty), request);
        Assert.Empty(noText.Text);
        Assert.Null(noText.Metrics.TtftMs);
        Assert.NotNull(noText.Metrics.GenerationMs);
        Assert.Empty(measurements);
        Assert.Equal(1, empty.Disposed);

        static ChatResponseUpdate Usage(long count) => new()
        {
            Contents = [new UsageContent(new UsageDetails { CachedInputTokenCount = count })]
        };
        using var tail = new StreamProbe(Usage(3), new(ChatRole.Assistant, "["),
            new(ChatRole.Assistant, "1]"), Usage(5));
        var flushed = await AskAsync(StreamingChat(f, tail), request);
        Assert.Equal("[1]", flushed.Text);
        Assert.Equal(8, flushed.Metrics.CachedInputTokens);
        Assert.Equal(flushed.Metrics.TtftMs!.Value, Assert.Single(measurements));
        Assert.Equal(1, tail.Disposed);
        measurements.Clear();

        var clock = new RetryClock();
        using var retries = new StreamProbe(new(ChatRole.Assistant, "One "), new(ChatRole.Assistant, "[1"),
            new(ChatRole.Assistant, "] two [9]")) { OpeningFailures = 3 };
        var success = await AskAsync(StreamingChat(f, retries, clock), request);
        Assert.Equal("One [1] two ", success.Text);
        Assert.Equal(success.Metrics.TtftMs!.Value, Assert.Single(measurements));
        Assert.Equal(4, retries.Opened);
        Assert.Equal(4, retries.Disposed);
        Assert.Equal(3, clock.Delays);
    }

    [PostgresFact]
    public async Task StreamStopsAfterFourAttemptsOrFirstEventAndDoesNotPersistIncompleteTurns()
    {
        using var f = new Fixture();
        var book = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, book, "guide.pdf", 1);
        var request = new ChatRequest("Explain the guide", NotebookId: book.Id);
        foreach (var scenario in new[] { "exhausted", "metadata", "partial", "cancel", "timeout" })
        {
            var clock = new RetryClock();
            using var probe = scenario switch
            {
                "exhausted" => new StreamProbe { OpeningFailures = 5 },
                "metadata" => new StreamProbe(new ChatResponseUpdate()) { FailAfterUpdates = true },
                "partial" => new StreamProbe(new ChatResponseUpdate(ChatRole.Assistant, "first")) { FailAfterUpdates = true },
                "cancel" => new StreamProbe(new ChatResponseUpdate(ChatRole.Assistant, "first")) { WaitForCancellation = true },
                _ => new StreamProbe { WaitForCancellation = true }
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var events = new List<ChatStreamEvent>();
            var error = await Record.ExceptionAsync(async () =>
            {
                await foreach (var ev in StreamingChat(f, probe, clock).StreamAnswerAsync(request, "Mock", cts.Token))
                {
                    events.Add(ev);
                    if (scenario == "cancel" && ev.Type == "token") cts.Cancel();
                }
            });
            if (scenario == "cancel")
            {
                Assert.IsAssignableFrom<OperationCanceledException>(error);
                Assert.True(probe.ProviderToken.IsCancellationRequested);
            }
            else if (scenario == "timeout")
                Assert.Contains("5s", Assert.IsType<TimeoutException>(error).Message);
            else
                Assert.IsType<HttpRequestException>(error);

            Assert.Equal(scenario == "exhausted" ? 4 : 1, probe.Opened);
            Assert.Equal(probe.Opened, probe.Disposed);
            Assert.Equal(probe.Opened - 1, clock.Delays);
            Assert.Equal("citations", events[0].Type);
            Assert.DoesNotContain(events, e => e.Type == "done");
            Assert.Equal(scenario is "partial" or "cancel" ? "first" : "", string.Concat(events.Select(e => e.Delta)));
            Assert.Empty(await f.Store.ListChatMessagesAsync(events[0].SessionId!.Value));
        }
    }
}
