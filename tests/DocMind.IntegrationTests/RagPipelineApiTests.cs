using System.ClientModel;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenAI;

namespace DocMind.IntegrationTests;

public sealed class RagPipelineApiTests : IClassFixture<DocMindWebFactory>
{
    private readonly HttpClient _client;

    public RagPipelineApiTests(DocMindWebFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Theory]
    [InlineData("Development", null, HttpStatusCode.OK)]
    [InlineData("Production", null, HttpStatusCode.NotFound)]
    [InlineData("Production", "true", HttpStatusCode.OK)]
    public async Task ApiReferenceIsOptInOutsideDevelopment(string environment, string? enabled, HttpStatusCode expected)
    {
        using var factory = new EnforcedAuthWebFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment)
                .UseSetting("Auth:SigningKey", "api-reference-integration-test-signing-key")
                .UseSetting("Auth:AdminApiKey", "api-reference-integration-test-admin-key-24b");
            if (enabled is not null) builder.UseSetting("OpenApi:Enabled", enabled);
        });
        using var client = factory.CreateClient();
        using var schema = await client.GetAsync("/openapi/v1.json");
        using var scalar = await client.GetAsync("/scalar/v1");

        Assert.Equal(expected, schema.StatusCode);
        Assert.Equal(expected, scalar.StatusCode);
    }

    [Fact]
    public async Task Health_ReturnsHealthyMockPostgres()
    {
        var resp = await _client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("healthy", body);
        Assert.Contains("PostgreSQL+pgvector", body);
    }

    [Fact]
    public async Task Upload_Deduplicate_And_StreamChatWithCitations_WorksEndToEnd()
    {
        const string markdown = """
            # Leave Policy
            Full-time employees receive 18 days of paid annual leave per calendar year.
            Unused leave up to 5 days can be carried over into Q1 of the following year.
            """;

        using var form1 = CreateFileForm("leave-policy.md", markdown, "text/markdown");
        var upload1 = await _client.PostAsync("/api/documents", form1);
        Assert.Equal(HttpStatusCode.Accepted, upload1.StatusCode);
        var json1 = await upload1.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(json1.GetProperty("deduplicated").GetBoolean());
        var jobId = json1.GetProperty("jobId").GetGuid();
        await WaitForJobReadyAsync(_client, jobId);

        var documentId = json1.GetProperty("id").GetGuid();
        var documents = await _client.GetFromJsonAsync<JsonElement>("/api/documents");
        var document = Assert.Single(documents.EnumerateArray(), d => d.GetProperty("id").GetGuid() == documentId);
        var chunks = await _client.GetFromJsonAsync<JsonElement>($"/api/documents/{documentId}/chunks");
        Assert.Equal("Indexed", document.GetProperty("status").GetString());
        Assert.Equal(chunks.GetArrayLength(), document.GetProperty("chunkCount").GetInt32());
        Assert.True(chunks.GetArrayLength() > 0);

        using var form2 = CreateFileForm("leave-policy.md", markdown, "text/markdown");
        var upload2 = await _client.PostAsync("/api/documents", form2);
        upload2.EnsureSuccessStatusCode();
        var json2 = await upload2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json2.GetProperty("deduplicated").GetBoolean());

        var chatResp = await _client.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("How many days of paid annual leave do employees receive?"));
        chatResp.EnsureSuccessStatusCode();
        var ssePayload = await chatResp.Content.ReadAsStringAsync();

        Assert.Equal("text/event-stream", chatResp.Content.Headers.ContentType?.MediaType);
        Assert.EndsWith("\n\n", ssePayload);
        var frames = ssePayload.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(frame =>
        {
            Assert.StartsWith("data:", frame);
            return JsonSerializer.Deserialize<JsonElement>(frame["data:".Length..]);
        }).ToArray();
        Assert.True(frames.Length >= 3);
        Assert.Equal("citations", frames[0].GetProperty("type").GetString());
        Assert.Contains(frames[0].GetProperty("citations").EnumerateArray(),
            citation => citation.GetProperty("fileName").GetString() == "leave-policy.md");
        Assert.All(frames[1..^1], token =>
        {
            Assert.Equal("token", token.GetProperty("type").GetString());
            Assert.False(string.IsNullOrEmpty(token.GetProperty("delta").GetString()));
        });
        Assert.Equal("done", frames[^1].GetProperty("type").GetString());
    }

    [Fact]
    public async Task NotebookLmWorkflow_Sources_Studio_Audio_And_PinNote_WorksEndToEnd()
    {
        var nbResp = await _client.PostAsJsonAsync("/api/notebooks", new CreateNotebookRequest("Q4 Product Launch"));
        nbResp.EnsureSuccessStatusCode();
        var notebook = await nbResp.Content.ReadFromJsonAsync<Notebook>();
        Assert.NotNull(notebook);

        const string csv = "Plan,Price,Users\nStarter,29,5\nEnterprise,299,Unlimited\n";
        using var form = CreateFileForm("pricing.csv", csv, "text/csv");
        var upload = await _client.PostAsync($"/api/documents?notebookId={notebook.Id}", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var docJson = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = docJson.GetProperty("id").GetGuid();
        var jobId = docJson.GetProperty("jobId").GetGuid();
        await WaitForJobReadyAsync(_client, jobId);

        var preview = await _client.GetFromJsonAsync<JsonElement>($"/api/documents/{docId}/table-preview?firstRow=3");
        var previewRow = Assert.Single(preview.GetProperty("rows").EnumerateArray());
        Assert.Equal(3, previewRow.GetProperty("rowNumber").GetInt32());
        Assert.Equal("Enterprise", previewRow.GetProperty("cells")[0].GetString());

        var toggleOff = await _client.PatchAsync($"/api/documents/{docId}/toggle?isSelected=false", null);
        toggleOff.EnsureSuccessStatusCode();
        var toggleOn = await _client.PatchAsync($"/api/documents/{docId}/toggle?isSelected=true", null);
        toggleOn.EnsureSuccessStatusCode();

        var studioResp = await _client.PostAsJsonAsync(
            $"/api/notebooks/{notebook.Id}/studio",
            new StudioGenerateRequest(StudioArtifactType.Summary));
        studioResp.EnsureSuccessStatusCode();
        var studioJson = await studioResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Summary", studioJson.GetProperty("type").GetString());
        Assert.Contains("Plan | Price | Users", studioJson.GetProperty("content").GetString());

        var tree = await _client.GetFromJsonAsync<JsonElement>($"/api/documents/{docId}/tree");
        var sheetId = tree.GetProperty("nodes").EnumerateArray().Single(node => node.GetProperty("nodeType").GetString() == "Sheet").GetProperty("id").GetGuid();
        var mindmapResponse = await _client.PostAsJsonAsync($"/api/notebooks/{notebook.Id}/studio",
            new StudioGenerateRequest(StudioArtifactType.Mindmap, [docId], [sheetId]));
        mindmapResponse.EnsureSuccessStatusCode();
        var mindmap = await mindmapResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.StartsWith("mindmap\n", mindmap.GetProperty("content").GetString());

        var audioResp = await _client.PostAsJsonAsync<IReadOnlyList<Guid>?>(
            $"/api/notebooks/{notebook.Id}/audio-overview", null);
        audioResp.EnsureSuccessStatusCode();
        var audio = await audioResp.Content.ReadFromJsonAsync<AudioOverviewResult>();
        Assert.NotNull(audio);
        Assert.True(audio.Script.Count >= 2);

        var noteResp = await _client.PostAsJsonAsync(
            $"/api/notebooks/{notebook.Id}/notes",
            new CreateNoteRequest("Pricing Summary", "Enterprise plan is 299 USD with unlimited users."));
        noteResp.EnsureSuccessStatusCode();
        var note = await noteResp.Content.ReadFromJsonAsync<Note>();
        Assert.NotNull(note);

        var pinResp = await _client.PostAsync($"/api/notes/{note.Id}/pin", null);
        pinResp.EnsureSuccessStatusCode();
        var pinJson = await pinResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(pinJson.GetProperty("note").GetProperty("isPinnedAsSource").GetBoolean());

        var edited = await _client.PatchAsJsonAsync($"/api/notes/{note.Id}",
            new CreateNoteRequest("Pricing Summary", "Enterprise now costs 349 USD."));
        edited.EnsureSuccessStatusCode();
        var repinned = await _client.PostAsync($"/api/notes/{note.Id}/pin", null);
        repinned.EnsureSuccessStatusCode();
        var updatedPin = await repinned.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual(pinJson.GetProperty("documentId").GetGuid(), updatedPin.GetProperty("documentId").GetGuid());
    }

    [Fact]
    public async Task SeedAndEval_ReturnsRecallMetrics()
    {
        var seedResp = await _client.PostAsync("/api/demo/seed", content: null);
        seedResp.EnsureSuccessStatusCode();

        var evalResp = await _client.PostAsJsonAsync<IReadOnlyList<EvalQuery>?>("/api/eval/run", null);
        evalResp.EnsureSuccessStatusCode();

        var report = await evalResp.Content.ReadFromJsonAsync<EvalReport>();
        Assert.NotNull(report);
        Assert.Equal(3, report.TotalQueries);
        Assert.True(report.RecallAtK >= 0.66);
        Assert.True(report.MeanReciprocalRank > 0);

        var runsResp = await _client.GetAsync("/api/eval/runs");
        runsResp.EnsureSuccessStatusCode();
        var runs = await runsResp.Content.ReadFromJsonAsync<JsonElement[]>();
        Assert.NotNull(runs);
        Assert.NotEmpty(runs);
    }

    [Fact]
    public async Task PersistentChatSession_PreservesHistoryAndCitations_EvenAfterSourceDeleted()
    {
        var nbResp = await _client.PostAsJsonAsync("/api/notebooks", new CreateNotebookRequest("Session Test NB"));
        nbResp.EnsureSuccessStatusCode();
        var notebook = await nbResp.Content.ReadFromJsonAsync<Notebook>();
        Assert.NotNull(notebook);

        using var form = CreateFileForm("retention.md", "# Retention\nLogs are retained for 90 days.", "text/markdown");
        var upload = await _client.PostAsync($"/api/documents?notebookId={notebook.Id}", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var uploadJson = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploadJson.GetProperty("id").GetGuid();
        await WaitForJobReadyAsync(_client, uploadJson.GetProperty("jobId").GetGuid());

        var chatResp = await _client.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("How long are logs retained?", NotebookId: notebook.Id));
        chatResp.EnsureSuccessStatusCode();

        var sessionsResp = await _client.GetAsync($"/api/notebooks/{notebook.Id}/sessions");
        sessionsResp.EnsureSuccessStatusCode();
        var sessions = await sessionsResp.Content.ReadFromJsonAsync<JsonElement[]>();
        Assert.NotNull(sessions);
        Assert.Single(sessions);
        var sessionId = sessions[0].GetProperty("id").GetGuid();

        // Delete source document; persisted citation snapshot must remain intact
        var delDoc = await _client.DeleteAsync($"/api/documents/{docId}");
        Assert.Equal(HttpStatusCode.NoContent, delDoc.StatusCode);

        var msgsResp = await _client.GetAsync($"/api/sessions/{sessionId}/messages");
        msgsResp.EnsureSuccessStatusCode();
        var msgs = await msgsResp.Content.ReadFromJsonAsync<JsonElement[]>();
        Assert.NotNull(msgs);
        Assert.Equal(2, msgs.Length);
        Assert.Equal("user", msgs[0].GetProperty("role").GetString());
        Assert.Equal("assistant", msgs[1].GetProperty("role").GetString());
        Assert.True(msgs[1].GetProperty("citations").GetArrayLength() >= 1);

        var delSession = await _client.DeleteAsync($"/api/sessions/{sessionId}");
        Assert.Equal(HttpStatusCode.NoContent, delSession.StatusCode);
    }

    [Fact]
    public async Task OcrImageUpload_FlagsNeedsReview_And_ReindexChunkClearsFlag()
    {
        var nbResp = await _client.PostAsJsonAsync("/api/notebooks", new CreateNotebookRequest("OCR Test NB"));
        nbResp.EnsureSuccessStatusCode();
        var notebook = await nbResp.Content.ReadFromJsonAsync<Notebook>();
        Assert.NotNull(notebook);

        // Minimal 1x1 PNG bytes
        var pngBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(pngBytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(content, "file", "scanned-invoice.png");

        var upload = await _client.PostAsync($"/api/documents?notebookId={notebook.Id}", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var uploadJson = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploadJson.GetProperty("id").GetGuid();
        await WaitForJobReadyAsync(_client, uploadJson.GetProperty("jobId").GetGuid());

        var chunksResp = await _client.GetAsync($"/api/documents/{docId}/chunks");
        chunksResp.EnsureSuccessStatusCode();
        var chunks = await chunksResp.Content.ReadFromJsonAsync<JsonElement[]>();
        Assert.NotNull(chunks);
        Assert.Single(chunks);
        Assert.True(chunks[0].GetProperty("isOcr").GetBoolean());
        Assert.True(chunks[0].GetProperty("needsReview").GetBoolean());
        var chunkId = chunks[0].GetProperty("id").GetGuid();

        // Edit & re-embed chunk -> NeedsReview cleared
        var patchResp = await _client.PatchAsJsonAsync(
            $"/api/chunks/{chunkId}",
            new UpdateChunkRequest("Invoice #INV-2026 Total: $4,500", MarkReviewed: true));
        patchResp.EnsureSuccessStatusCode();
        var updated = await patchResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(updated.GetProperty("needsReview").GetBoolean());
        Assert.Contains("INV-2026", updated.GetProperty("content").GetString());
    }

    [Fact]
    public async Task Upload_SpoofedPdfSignature_ReturnsBadRequest()
    {
        using var form = CreateFileForm("fake.pdf", "not-a-pdf-header", "application/pdf");
        var resp = await _client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("invalid_file_signature", body);
    }

    [Fact]
    public async Task EnforcedAuth_AdminProvisionsRecruiter_WithQuotaAndTenantIsolation()
    {
        using var factory = new EnforcedAuthWebFactory();
        var anon = factory.CreateClient();

        // 1. Unauthenticated access rejected
        var unauthResp = await anon.GetAsync("/api/notebooks");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        // 2. Admin provisions Recruiter A (quota 2/day) and Recruiter B
        var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Admin-Key", "test-admin-key");

        var createA = await admin.PostAsJsonAsync("/api/admin/accounts",
            new CreateAccountRequest("Recruiter A", MaxNotebooks: 2, MaxDocuments: 5, MaxRequestsPerDay: 2, TtlHours: 24, SeedSampleDocs: true));
        createA.EnsureSuccessStatusCode();
        var acctA = await createA.Content.ReadFromJsonAsync<JsonElement>();
        var idA = acctA.GetProperty("id").GetGuid();
        var inviteA = acctA.GetProperty("inviteToken").GetString()!;

        var createB = await admin.PostAsJsonAsync("/api/admin/accounts",
            new CreateAccountRequest("Recruiter B", MaxNotebooks: 2, MaxDocuments: 5, MaxRequestsPerDay: 5, TtlHours: 24, SeedSampleDocs: false));
        createB.EnsureSuccessStatusCode();
        var acctB = await createB.Content.ReadFromJsonAsync<JsonElement>();
        var inviteB = acctB.GetProperty("inviteToken").GetString()!;

        // 3. Redeem tokens
        var clientA = factory.CreateClient();
        var redeemA = await clientA.PostAsJsonAsync("/api/auth/redeem", new RedeemInviteRequest(inviteA));
        redeemA.EnsureSuccessStatusCode();
        var tokenA = (await redeemA.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);

        var clientB = factory.CreateClient();
        var redeemB = await clientB.PostAsJsonAsync("/api/auth/redeem", new RedeemInviteRequest(inviteB));
        redeemB.EnsureSuccessStatusCode();
        var tokenB = (await redeemB.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);

        var seededA = await clientA.GetFromJsonAsync<JsonElement[]>("/api/documents");
        Assert.Contains(seededA!, doc => doc.GetProperty("fileName").GetString() == "engineering-handbook.md");
        Assert.Empty((await clientB.GetFromJsonAsync<JsonElement[]>("/api/documents"))!);
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement[]>("/api/documents"))!);

        // 4. Recruiter A uploads a document (uses 1 of 2 daily requests)
        using var formA = CreateFileForm("secret-a.md", "# Recruiter A\nConfidential notes.", "text/markdown");
        var uploadA = await clientA.PostAsync("/api/documents", formA);
        Assert.Equal(HttpStatusCode.Accepted, uploadA.StatusCode);
        var uploadAJson = await uploadA.Content.ReadFromJsonAsync<JsonElement>();
        var docIdA = uploadAJson.GetProperty("id").GetGuid();
        await WaitForJobReadyAsync(clientA, uploadAJson.GetProperty("jobId").GetGuid());

        // 5. Cross-tenant IDOR check: Recruiter B cannot toggle or delete Recruiter A's document
        var crossToggle = await clientB.PatchAsync($"/api/documents/{docIdA}/toggle?isSelected=false", null);
        Assert.Equal(HttpStatusCode.NotFound, crossToggle.StatusCode);
        var crossDelete = await clientB.DeleteAsync($"/api/documents/{docIdA}");
        Assert.Equal(HttpStatusCode.NotFound, crossDelete.StatusCode);

        // 6. Recruiter A uses 2nd request (chat), then 3rd request hits 429 quota_exceeded
        var chat1 = await clientA.PostAsJsonAsync("/api/chat/stream", new ChatRequest("Summarize"));
        Assert.Equal(HttpStatusCode.OK, chat1.StatusCode);

        var chat2 = await clientA.PostAsJsonAsync("/api/chat/stream", new ChatRequest("Another query"));
        Assert.Equal(HttpStatusCode.TooManyRequests, chat2.StatusCode);

        // 7. Admin revokes Recruiter A -> subsequent requests return 401
        var revokeResp = await admin.PostAsync($"/api/admin/accounts/{idA}/revoke", null);
        revokeResp.EnsureSuccessStatusCode();

        var afterRevoke = await clientA.GetAsync("/api/notebooks");
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
    }

    [Fact]
    public async Task CrossEncoderCutoff_ScoresSingleCandidate_AndTriggersHardAbstentionWithoutCallingChatLlm()
    {
        var rerankCalls = 0;
        using var rerankHandler = new StubRerankHandler(_ =>
        {
            var call = Interlocked.Increment(ref rerankCalls);
            // Call 1: quantum trap chunks (<0.5); Call 2: broad chunks (<0.5);
            // Call 3: broad tree summary re-score (>=0.5); Call 4: quantum trap eval (<0.5).
            return call == 3 ? """[{"index":0,"score":0.85}]""" : """[{"index":0,"score":0.20}]""";
        });
        var chatSpy = new CountingSpyChatClient();
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Rag:FullContextMaxTokens", "0")
                .UseSetting("Rerank:Provider", "crossencoder")
                .UseSetting("Rerank:Api", "tei")
                .UseSetting("Rerank:Endpoint", "https://rerank.test/rerank")
                .UseSetting("Rerank:MinScore", "0.5");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IHttpClientFactory>(new FixedHttpClientFactory(rerankHandler));
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(chatSpy);
            });
        });
        using var client = factory.CreateClient();

        using var form = CreateFileForm("policy.md", "# Office Hours\nOffice opens at 09:00 UTC.", "text/markdown");
        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var uploaded = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploaded.GetProperty("id").GetGuid();
        await WaitForJobReadyAsync(client, uploaded.GetProperty("jobId").GetGuid());

        chatSpy.Calls = 0;
        var chatResp = await client.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("What is the quantum cryptography key schedule?", DocumentIds: [docId], TopK: 3));
        chatResp.EnsureSuccessStatusCode();
        var ssePayload = await chatResp.Content.ReadAsStringAsync();
        var frames = ssePayload.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(f => JsonSerializer.Deserialize<JsonElement>(f["data:".Length..]))
            .ToArray();

        Assert.Equal(1, rerankCalls);
        Assert.Equal(0, chatSpy.Calls);
        var citationsFrame = Assert.Single(frames, f => f.GetProperty("type").GetString() == "citations");
        Assert.Empty(citationsFrame.GetProperty("citations").EnumerateArray());
        var metrics = citationsFrame.GetProperty("metrics");
        Assert.True(metrics.GetProperty("abstained").GetBoolean());
        Assert.Equal(0.20, metrics.GetProperty("topRerankScore").GetDouble(), precision: 2);
        Assert.Equal(1, metrics.GetProperty("filteredByCutoffCount").GetInt32());

        // Broad query with DocumentTree summary must still recover tree evidence instead of false refusal
        var broadResp = await client.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("Summarize office hours", DocumentIds: [docId], TopK: 3));
        broadResp.EnsureSuccessStatusCode();
        var broadFrames = (await broadResp.Content.ReadAsStringAsync())
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(f => JsonSerializer.Deserialize<JsonElement>(f["data:".Length..]))
            .ToArray();
        var broadCitations = Assert.Single(broadFrames, f => f.GetProperty("type").GetString() == "citations");
        Assert.False(broadCitations.GetProperty("metrics").GetProperty("abstained").GetBoolean());
        Assert.NotEmpty(broadCitations.GetProperty("citations").EnumerateArray());
        Assert.Equal(1, chatSpy.Calls);

        // Eval endpoint records Abstained / Refusal / TopRerankScore when cutoff drops all hits
        var evalResp = await client.PostAsJsonAsync("/api/eval/run?pipeline=TreeRerank",
            new[] { new EvalQuery("What is quantum key?", "policy.md", ["quantum"]) });
        evalResp.EnsureSuccessStatusCode();
        var evalReport = await evalResp.Content.ReadFromJsonAsync<EvalReport>();
        Assert.NotNull(evalReport);
        var evalCase = Assert.Single(evalReport!.Cases);
        Assert.True(evalCase.Abstained);
        Assert.Equal(GroundingStatuses.Refusal, evalCase.GroundingStatus);
        Assert.Equal(0.20, evalCase.TopRerankScore!.Value, precision: 2);
        Assert.Equal(1, evalCase.FilteredByCutoffCount);
    }

    private sealed class StubRerankHandler(Func<HttpRequestMessage, string> jsonFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var payload = jsonFactory(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class FixedHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task CrossEncoderCutoff_BroadTrapQueryDoesNotBypassCutoffWhenSummaryScoresLow()
    {
        using var spyChat = new CountingSpyChatClient();
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b
            .UseSetting("Rerank:Provider", "CrossEncoder")
            .UseSetting("Rerank:Api", "Tei")
            .UseSetting("Rerank:Endpoint", "https://fixture.test/rerank")
            .UseSetting("Rerank:MinScore", "0.6")
            .UseSetting("Rag:FullContextMaxTokens", "0")
            .ConfigureTestServices(s =>
            {
                s.AddHttpClient("CrossEncoder").ConfigurePrimaryHttpMessageHandler(() => new LowScoringTeiHandler());
                s.RemoveAll<IChatClient>();
                s.AddSingleton<IChatClient>(spyChat);
            }));
        using var api = factory.CreateClient();
        using var upload = await api.PostAsync("/api/documents",
            CreateFileForm("hours.md", "Office hours run daily from 09:00 to 17:00 UTC.", "text/markdown"));
        upload.EnsureSuccessStatusCode();
        var queued = await upload.Content.ReadFromJsonAsync<JsonElement>();
        await WaitForJobReadyAsync(api, queued.GetProperty("jobId").GetGuid());
        var docId = queued.GetProperty("id").GetGuid();

        spyChat.Calls = 0;
        using var response = await api.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("Summarize traffic fines in Decree 168", DocumentIds: [docId], TopK: 3));
        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync();
        var citationsEvent = raw.Split('\n')
            .Where(l => l.StartsWith("data:", StringComparison.Ordinal))
            .Select(l => JsonSerializer.Deserialize<JsonElement>(l[5..]))
            .Single(e => e.GetProperty("type").GetString() == "citations");

        Assert.True(citationsEvent.GetProperty("metrics").GetProperty("abstained").GetBoolean());
        Assert.Empty(citationsEvent.GetProperty("citations").EnumerateArray());
        Assert.Equal(0, spyChat.Calls);
    }

    private sealed class LowScoringTeiHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var count = doc.RootElement.GetProperty("texts").GetArrayLength();
            var scores = Enumerable.Range(0, count).Select(i => new { index = i, score = 0.05 });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(scores), Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class CountingSpyChatClient : IChatClient
    {
        public int Calls;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Fallback answer.")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Fallback answer.");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task AudioOverview_FallsBackGracefullyToWebSpeech_WhenTtsReturnsHttpError(int statusCode)
    {
        var serverBuilder = WebApplication.CreateBuilder();
        serverBuilder.Logging.ClearProviders();
        serverBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var ttsServer = serverBuilder.Build();
        ttsServer.MapPost("/v1/audio/speech", () => Results.StatusCode(statusCode));
        await ttsServer.StartAsync();
        var endpoint = ttsServer.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/') + "/v1";

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            TestPostgresDatabase.ConfigureWebHost(builder, enforcedAuth: false);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAudioSpeechSynthesizer>();
                var client = new OpenAIClient(
                    new ApiKeyCredential("sk-restricted-tts-key"),
                    new OpenAIClientOptions { Endpoint = new Uri(endpoint), RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0) });
                services.AddSingleton<IAudioSpeechSynthesizer>(new OpenAiAudioSynthesizer(client));
            });
        });
        using var client = factory.CreateClient();

        var nbResp = await client.PostAsJsonAsync("/api/notebooks", new CreateNotebookRequest("Audio Fallback NB"));
        nbResp.EnsureSuccessStatusCode();
        var notebook = (await nbResp.Content.ReadFromJsonAsync<Notebook>())!;

        using var form = CreateFileForm("notes.md", "# Release\n\nGraceful TTS fallback works cleanly without 500.", "text/markdown");
        var uploadResp = await client.PostAsync($"/api/documents?notebookId={notebook.Id}", form);
        uploadResp.EnsureSuccessStatusCode();
        var jobId = (await uploadResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetGuid();
        await WaitForJobReadyAsync(client, jobId);

        var audioResp = await client.PostAsJsonAsync<IReadOnlyList<Guid>?>(
            $"/api/notebooks/{notebook.Id}/audio-overview", null);
        Assert.Equal(HttpStatusCode.OK, audioResp.StatusCode);

        var json = await audioResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("WebSpeech", json.GetProperty("mode").GetString());
        Assert.True(json.GetProperty("script").GetArrayLength() >= 2);
        Assert.False(string.IsNullOrWhiteSpace(json.GetProperty("fallbackReason").GetString()));
    }

    private static async Task WaitForJobReadyAsync(HttpClient client, Guid jobId)
    {
        for (var i = 0; i < 40; i++)
        {
            var resp = await client.GetAsync($"/api/jobs/{jobId}");
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
            var status = json.GetProperty("status").GetString();
            if (status == "Ready") return;
            if (status == "Failed")
                throw new InvalidOperationException($"Job failed: {json.GetProperty("errorMessage").GetString()}");
            await Task.Delay(50);
        }
        throw new TimeoutException($"Job {jobId} did not complete in time.");
    }

    private static MultipartFormDataContent CreateFileForm(string fileName, string content, string mimeType)
    {
        var form = new MultipartFormDataContent();
        var bytes = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        bytes.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
        form.Add(bytes, "file", fileName);
        return form;
    }
}

public sealed class DocMindWebFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
        => TestPostgresDatabase.ConfigureWebHost(builder, enforcedAuth: false);
}

public sealed class EnforcedAuthWebFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
        => TestPostgresDatabase.ConfigureWebHost(builder, enforcedAuth: true);
}
