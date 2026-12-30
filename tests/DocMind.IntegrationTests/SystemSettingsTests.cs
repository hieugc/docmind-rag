using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Persistence;
using DocMind.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using DocMind.Infrastructure.Parsing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace DocMind.IntegrationTests;

public sealed class SystemSettingsTests
{
    [PostgresFact]
    public async Task EnforcedAdminSettings_RequireAuth_PersistOverrides_ValidateBounds_AndReset()
    {
        using var root = new EnforcedAuthWebFactory();
        using var client = root.CreateClient();

        var unauth = await client.GetAsync("/api/admin/settings");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        var recruiterRes = await SendAdminPostAsync(client, "/api/admin/accounts", new
        {
            label = "Settings Guard Recruiter",
            maxNotebooks = 2,
            maxDocuments = 10,
            maxFileSizeBytes = 1024 * 1024,
            maxRequestsPerDay = 20,
            ttlHours = 24,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, recruiterRes.StatusCode);
        var inviteToken = (await recruiterRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("inviteToken").GetString()!;

        var redeemRes = await client.PostAsJsonAsync("/api/auth/redeem", new { inviteToken });
        Assert.Equal(HttpStatusCode.OK, redeemRes.StatusCode);
        var jwt = (await redeemRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        using (var forbiddenReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/settings"))
        {
            forbiddenReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            var forbidden = await client.SendAsync(forbiddenReq);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }

        using (var getReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/settings"))
        {
            getReq.Headers.Add("X-Admin-Key", "test-admin-key");
            var res = await client.SendAsync(getReq);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var payload = await res.Content.ReadFromJsonAsync<JsonElement>();
            var settings = payload.GetProperty("settings");
            Assert.Equal(2000, settings.GetProperty("renderScalePx").GetInt32());
            Assert.Equal(0.25, settings.GetProperty("layoutConfidenceThreshold").GetDouble(), 3);
            Assert.Equal(6, settings.GetProperty("maxRegionsPerBatch").GetInt32());
            Assert.Equal(0.75, settings.GetProperty("needsReviewThreshold").GetDouble(), 3);
            Assert.Equal(200, settings.GetProperty("inspectorListLimit").GetInt32());
            Assert.Equal(4L * 1024 * 1024, settings.GetProperty("maxDiagnosticsBytes").GetInt64());
            var baseline = payload.GetProperty("baseline");
            Assert.False(baseline.GetProperty("contextualPrefix").GetBoolean());
            Assert.Equal(800, baseline.GetProperty("chunkMaxChars").GetInt32());
            Assert.Equal(150, baseline.GetProperty("chunkOverlapChars").GetInt32());
        }

        // Invalid range -> 400
        using (var badReq = new HttpRequestMessage(HttpMethod.Put, "/api/admin/settings"))
        {
            badReq.Headers.Add("X-Admin-Key", "test-admin-key");
            badReq.Content = JsonContent.Create(new { maxRegionsPerBatch = 99, layoutConfidenceThreshold = 2.5 });
            var badRes = await client.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
        }

        // Upload 2 documents to verify InspectorListLimit live override
        await UploadMarkdownAsync(client, jwt, "doc-one.md", "# First\n\nAlpha document.");
        await UploadMarkdownAsync(client, jwt, "doc-two.md", "# Second\n\nBeta document.");

        using (var putReq = new HttpRequestMessage(HttpMethod.Put, "/api/admin/settings"))
        {
            putReq.Headers.Add("X-Admin-Key", "test-admin-key");
            putReq.Content = JsonContent.Create(new
            {
                renderScalePx = 1600,
                inspectorListLimit = 1,
                layoutConfidenceThreshold = 0.4,
                needsReviewThreshold = 0.85
            });
            var putRes = await client.SendAsync(putReq);
            Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
            var updated = await putRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1600, updated.GetProperty("settings").GetProperty("renderScalePx").GetInt32());
            Assert.Equal(1, updated.GetProperty("settings").GetProperty("inspectorListLimit").GetInt32());
            Assert.Equal(1600, updated.GetProperty("overrides").GetProperty("renderScalePx").GetInt32());
        }

        using (var listReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/ocr-inspector/documents"))
        {
            listReq.Headers.Add("X-Admin-Key", "test-admin-key");
            var listRes = await client.SendAsync(listReq);
            Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
            var docs = (await listRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("documents").EnumerateArray().ToArray();
            Assert.Single(docs);
        }

        using (var resetReq = new HttpRequestMessage(HttpMethod.Post, "/api/admin/settings/reset"))
        {
            resetReq.Headers.Add("X-Admin-Key", "test-admin-key");
            var resetRes = await client.SendAsync(resetReq);
            Assert.Equal(HttpStatusCode.OK, resetRes.StatusCode);
            var body = await resetRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(2000, body.GetProperty("settings").GetProperty("renderScalePx").GetInt32());
            Assert.Equal(200, body.GetProperty("settings").GetProperty("inspectorListLimit").GetInt32());
            Assert.Equal(JsonValueKind.Null, body.GetProperty("overrides").GetProperty("renderScalePx").ValueKind);
        }

        using (var listAfterResetReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/ocr-inspector/documents"))
        {
            listAfterResetReq.Headers.Add("X-Admin-Key", "test-admin-key");
            var listRes = await client.SendAsync(listAfterResetReq);
            Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
            var docs = (await listRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("documents").EnumerateArray().ToArray();
            Assert.Equal(2, docs.Length);
        }
    }

    [PostgresFact]
    public async Task EmbeddingOptions_DecouplesFromVisionProvider_AndDefaultsToOpenAiCheapestModel()
    {
        using var root = new EnforcedAuthWebFactory();
        using var splitFactory = root.WithWebHostBuilder(b => b
            .UseSetting("Ai:Provider", "Gemini")
            .UseSetting("Ai:ApiKey", "gemini-only-key")
            .UseSetting("Ai:ChatModel", "gemini-3.8-flash")
            .UseSetting("Embedding:ApiKey", "openai-emb-key"));
        using var client = splitFactory.CreateClient();

        var health = await client.GetFromJsonAsync<JsonElement>("/api/health");
        Assert.Equal("Gemini", health.GetProperty("provider").GetString());
        Assert.Equal("gemini-3.8-flash", health.GetProperty("chatModel").GetString());
        Assert.Equal("OpenAI", health.GetProperty("embeddingProvider").GetString());
        Assert.Equal("text-embedding-3-small", health.GetProperty("embeddingModel").GetString());

        // Missing separate Embedding:ApiKey while OCR uses non-OpenAI provider must fail-fast instead of sending Gemini key to OpenAI.
        using var db = TestPostgresDatabase.Create();
        using var missingEmbKeyFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseEnvironment("Development")
            .UseSetting("Persistence:AutoMigrateOnStartup", "false")
            .UseSetting("ConnectionStrings:DefaultConnection", db.ConnectionString)
            .UseSetting("Ai:Provider", "Gemini")
            .UseSetting("Ai:ApiKey", "gemini-only-key")
            .UseSetting("Ai:ChatModel", "gemini-3.8-flash")
            .UseSetting("Embedding:ApiKey", "")
            .ConfigureTestServices(services =>
            {
                services.RemoveAll<ILayoutDetector>();
                services.AddSingleton<ILayoutDetector>(new ReadyLayoutDetector());
            }));
        var readiness = missingEmbKeyFactory.Services.GetRequiredService<PdfEngineReadiness>();
        var unavailableReason = await readiness.GetUnavailableReasonAsync();
        Assert.NotNull(unavailableReason);
        Assert.Contains("Embedding", unavailableReason, StringComparison.OrdinalIgnoreCase);

        // Mock provider preserves Mock embeddings cleanly
        using var mockClient = root.CreateClient();
        var mockHealth = await mockClient.GetFromJsonAsync<JsonElement>("/api/health");
        Assert.Equal("Mock", mockHealth.GetProperty("provider").GetString());
        Assert.Equal("Mock", mockHealth.GetProperty("embeddingProvider").GetString());
    }

    [PostgresFact]
    public async Task IngestionOptions_ChunkMaxCharsAndOverlap_AppliedByDocumentIngestionService()
    {
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b
            .UseSetting("Ingestion:ChunkMaxChars", "180")
            .UseSetting("Ingestion:ChunkOverlapChars", "30"));
        using var client = factory.CreateClient();

        var sentences = string.Join(" ", Enumerable.Range(1, 20)
            .Select(i => $"Sentence number {i} describes configurable chunk budgets across DocMind."));
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes($"# Config\n\n{sentences}"));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(content, "file", "chunk-budget.md");

        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var uploaded = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploaded.GetProperty("id").GetGuid();
        var jobId = uploaded.GetProperty("jobId").GetGuid();

        for (var i = 0; i < 60; i++)
        {
            var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
            var status = job.GetProperty("status").GetString();
            if (status == "Ready") break;
            if (status == "Failed")
                Assert.Fail($"Upload failed: {job.GetProperty("errorMessage").GetString()}");
            await Task.Delay(50);
        }

        var chunks = await client.GetFromJsonAsync<JsonElement[]>($"/api/documents/{docId}/chunks");
        Assert.NotNull(chunks);
        Assert.True(chunks.Length >= 4, $"Expected >= 4 chunks at maxChars=180, got {chunks.Length}.");
        Assert.All(chunks, c =>
        {
            var text = c.GetProperty("content").GetString()!;
            Assert.True(text.Length <= 180, $"Chunk length {text.Length} exceeded configured maxChars 180.");
        });
    }

    private static async Task<HttpResponseMessage> SendAdminPostAsync(HttpClient client, string url, object body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        req.Headers.Add("X-Admin-Key", "test-admin-key");
        return await client.SendAsync(req);
    }

    private static async Task UploadMarkdownAsync(HttpClient client, string jwt, string fileName, string markdown)
    {
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(markdown));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(content, "file", fileName);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents") { Content = form };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        var upload = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var jobId = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetGuid();

        for (var i = 0; i < 60; i++)
        {
            using var jobReq = new HttpRequestMessage(HttpMethod.Get, $"/api/jobs/{jobId}");
            jobReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            var job = await (await client.SendAsync(jobReq)).Content.ReadFromJsonAsync<JsonElement>();
            var st = job.GetProperty("status").GetString();
            if (st == "Ready") return;
            if (st == "Failed")
                Assert.Fail($"Upload failed: {job.GetProperty("errorMessage").GetString()}");
            await Task.Delay(50);
        }
    }

    [PostgresFact]
    public async Task SystemSettingsProvider_HotUpdatesParserDiagnosticsAndNeedsReviewThreshold()
    {
        using var root = new DocMindWebFactory();
        using var client = root.CreateClient();

        using var putRes = await client.PutAsJsonAsync("/api/admin/settings", new
        {
            renderScalePx = 1440,
            needsReviewThreshold = 0.98,
            regionCropPaddingPx = 4,
            maxRegionsPerBatch = 2
        });
        Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);

        var provider = root.Services.GetRequiredService<ISystemSettingsProvider>();
        var current = await provider.GetCurrentAsync();
        Assert.Equal(1440, current.RenderScalePx);
        Assert.Equal(0.98, current.NeedsReviewThreshold, 3);
        Assert.Equal(4, current.RegionCropPaddingPx);
        Assert.Equal(2, current.MaxRegionsPerBatch);

        var ocr = new StubLowConfidenceOcr();
        var renderer = new StubRenderer();
        var detector = new StubSingleDetector();
        var parser = new LayoutDecoupledPdfParser(
            detector,
            ocr,
            renderer,
            new ReadyEngine(),
            new NoOpStorage(),
            Options.Create(new IngestionOptions()),
            diagnostics: null,
            settingsProvider: provider);

        await using var pdf = new MemoryStream(CreateTinyPdf());
        var segments = await parser.ParseAsync(pdf, "settings-parser.pdf");
        var segment = Assert.Single(segments);
        Assert.True(segment.NeedsReview); // 0.88 < hot-tuned 0.98 threshold

        using var resetRes = await client.PostAsync("/api/admin/settings/reset", null);
        Assert.Equal(HttpStatusCode.OK, resetRes.StatusCode);
    }

    [PostgresFact]
    public async Task DemoBypass_EnforcesDefaultMaxDocumentsPerAccount_AndAllowsSettingsOverride()
    {
        using var root = new DocMindWebFactory();
        using var client = root.CreateClient();

        var initialMe = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        var initialQuota = initialMe.GetProperty("quota");
        Assert.Equal(10, initialQuota.GetProperty("maxDocuments").GetInt32());
        Assert.Equal(0, initialQuota.GetProperty("documentsUsed").GetInt32());

        for (var i = 0; i < 10; i++)
        {
            using var form = new MultipartFormDataContent();
            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes($"# Doc {i}\n\nQuota content item {i}."));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form.Add(content, "file", $"quota-doc-{i}.md");
            var res = await client.PostAsync("/api/documents", form);
            Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        }

        using (var form11 = new MultipartFormDataContent())
        using (var content11 = new ByteArrayContent(Encoding.UTF8.GetBytes("# Doc 10\n\nExceeds default 10-doc limit.")))
        {
            content11.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form11.Add(content11, "file", "quota-doc-10.md");
            var limitRes = await client.PostAsync("/api/documents", form11);
            Assert.Equal(HttpStatusCode.TooManyRequests, limitRes.StatusCode);
            var limitBody = await limitRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("document_limit_exceeded", limitBody.GetProperty("code").GetString());
        }

        var meAfter10 = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(10, meAfter10.GetProperty("quota").GetProperty("documentsUsed").GetInt32());

        // Increasing DefaultMaxDocumentsPerAccount hot in DB unlocks the 11th upload and updates account creation default.
        using (var putRes = await client.PutAsJsonAsync("/api/admin/settings", new { defaultMaxDocumentsPerAccount = 12 }))
        {
            Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
            var updated = await putRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(12, updated.GetProperty("settings").GetProperty("defaultMaxDocumentsPerAccount").GetInt32());
        }

        var meAfterUpdate = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(12, meAfterUpdate.GetProperty("quota").GetProperty("maxDocuments").GetInt32());

        using (var form11Retry = new MultipartFormDataContent())
        using (var content11Retry = new ByteArrayContent(Encoding.UTF8.GetBytes("# Doc 10\n\nNow allowed under raised limit.")))
        {
            content11Retry.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form11Retry.Add(content11Retry, "file", "quota-doc-10.md");
            var okRes = await client.PostAsync("/api/documents", form11Retry);
            Assert.Equal(HttpStatusCode.Accepted, okRes.StatusCode);
        }

        using (var set7Res = await client.PutAsJsonAsync("/api/admin/settings", new { defaultMaxDocumentsPerAccount = 7 }))
        {
            Assert.Equal(HttpStatusCode.OK, set7Res.StatusCode);
        }

        var createdDefaultRes = await client.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Inherited Default Cap",
            maxNotebooks = 2,
            maxFileSizeBytes = 1048576,
            maxRequestsPerDay = 20,
            ttlHours = 24,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createdDefaultRes.StatusCode);
        var createdAccount = await createdDefaultRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(7, createdAccount.GetProperty("maxDocuments").GetInt32());
    }

    [PostgresFact]
    public async Task EmbeddingSignature_SwitchRequiresConfirmReindex_AndNewIngestUsesDynamicSignature()
    {
        using var root = new DocMindWebFactory();
        using var client = root.CreateClient();

        using (var form1 = new MultipartFormDataContent())
        using (var content1 = new ByteArrayContent(Encoding.UTF8.GetBytes("# Before Switch\n\nIndexed under legacy embedding.")))
        {
            content1.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form1.Add(content1, "file", "before-switch.md");
            var upload1 = await client.PostAsync("/api/documents", form1);
            Assert.Equal(HttpStatusCode.Accepted, upload1.StatusCode);
            var body1 = await upload1.Content.ReadFromJsonAsync<JsonElement>();
            var doc1Id = body1.GetProperty("id").GetGuid();
            await WaitForJobReadyAsync(client, body1.GetProperty("jobId").GetString()!);

            // Simulate document previously indexed under a different embedding space (e.g., OpenAI).
            await using var setupScope = root.Services.CreateAsyncScope();
            var setupDb = setupScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            await setupDb.Documents.IgnoreQueryFilters()
                .Where(d => d.Id == doc1Id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.EmbeddingSignature, "OpenAI:text-embedding-3-small:1536"));
        }

        using (var blockedRes = await client.PutAsJsonAsync("/api/admin/settings", new
        {
            embeddingProvider = "Mock",
            embeddingModel = "Mock",
            confirmReindex = false
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, blockedRes.StatusCode);
        }

        using (var okSwitchRes = await client.PutAsJsonAsync("/api/admin/settings", new
        {
            embeddingProvider = "Mock",
            embeddingModel = "Mock",
            confirmReindex = true
        }))
        {
            Assert.Equal(HttpStatusCode.OK, okSwitchRes.StatusCode);
            var snapshot = await okSwitchRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Mock:Mock:1536", snapshot.GetProperty("activeEmbeddingSignature").GetString());
            Assert.True(snapshot.GetProperty("pendingReindexCount").GetInt32() >= 1);
        }

        // Altering ActiveEmbeddingSignature out-of-band without changing the actual pinned generator
        // must NOT cause ingestion to stamp a mismatched signature onto Mock-generated vectors.
        await using (var sigScope = root.Services.CreateAsyncScope())
        {
            var sigDb = sigScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            await sigDb.SystemSettings
                .Where(s => s.Id == DocMind.Domain.Entities.SystemSettings.SingletonId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ActiveEmbeddingSignature, "Custom:out-of-band:1536"));
            sigScope.ServiceProvider.GetRequiredService<ISystemSettingsProvider>().Invalidate();
        }

        Guid secondDocId;
        using (var form2 = new MultipartFormDataContent())
        using (var content2 = new ByteArrayContent(Encoding.UTF8.GetBytes("# After Switch\n\nIndexed under pinned Mock embedding.")))
        {
            content2.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form2.Add(content2, "file", "after-switch.md");
            var upload2 = await client.PostAsync("/api/documents", form2);
            Assert.Equal(HttpStatusCode.Accepted, upload2.StatusCode);
            var body2 = await upload2.Content.ReadFromJsonAsync<JsonElement>();
            secondDocId = body2.GetProperty("id").GetGuid();
            await WaitForJobReadyAsync(client, body2.GetProperty("jobId").GetString()!);
        }

        await using var scope = root.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var savedSig = await db.Documents.IgnoreQueryFilters()
            .Where(d => d.Id == secondDocId)
            .Select(d => d.EmbeddingSignature)
            .SingleAsync();
        Assert.Equal("Mock:Mock:1536", savedSig);
    }

    [PostgresFact]
    public async Task MidJobEmbeddingModelSwitch_LocksOriginalModelAndSignatureForEntireJob()
    {
        using var server = new LoopbackEmbeddingServer();
        using var factory = new RoutedEmbeddingWebFactory(server.BaseUrl);
        using var client = factory.CreateClient();

        var switchCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switchTriggered = 0;
        var smallNonProbeCalls = 0;
        var largeNonProbeCallsDuringJob1 = 0;
        var job1Complete = 0;
        server.OnRequestAsync = async (model, inputs) =>
        {
            var isDimensionProbe = inputs.Length == 1 && inputs[0] == "dimension check";
            if (isDimensionProbe) return;

            if (model == "text-embedding-3-small")
            {
                var callNum = Interlocked.Increment(ref smallNonProbeCalls);
                // Trigger a live switch from small -> large AFTER the first embedding batch has run
                // and BEFORE subsequent chunk batches run inside Job 1.
                if (callNum == 2 && Interlocked.Exchange(ref switchTriggered, 1) == 0)
                {
                    using var switchRes = await client.PutAsJsonAsync("/api/admin/settings", new
                    {
                        embeddingProvider = "OpenAI",
                        embeddingModel = "text-embedding-3-large",
                        confirmReindex = true
                    });
                    Assert.Equal(HttpStatusCode.OK, switchRes.StatusCode);
                    switchCompleted.TrySetResult();
                }
            }
            else if (model == "text-embedding-3-large" && Volatile.Read(ref job1Complete) == 0)
            {
                Interlocked.Increment(ref largeNonProbeCallsDuringJob1);
            }
        };

        var markdown1 = string.Join("\n\n",
            "# Alpha\n\nALPHA-SECTION " + new string('a', 600),
            "# Beta\n\nBETA-SECTION " + new string('b', 600),
            "# Gamma\n\nGAMMA-SECTION " + new string('c', 600));

        Guid doc1Id;
        using (var form = new MultipartFormDataContent())
        using (var content = new ByteArrayContent(Encoding.UTF8.GetBytes(markdown1)))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form.Add(content, "file", "mid-job-switch-1.md");
            var upload = await client.PostAsync("/api/documents", form);
            Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
            var body = await upload.Content.ReadFromJsonAsync<JsonElement>();
            doc1Id = body.GetProperty("id").GetGuid();
            await WaitForJobReadyAsync(client, body.GetProperty("jobId").GetString()!);
        }

        await switchCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Volatile.Write(ref job1Complete, 1);
        Assert.True(smallNonProbeCalls >= 4, $"Expected >= 4 small-model batch calls in Job 1, got {smallNonProbeCalls}.");
        Assert.Equal(0, largeNonProbeCallsDuringJob1);

        await using (var scope1 = factory.Services.CreateAsyncScope())
        {
            var db1 = scope1.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var doc1 = await db1.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == doc1Id);
            var doc1Chunks = await db1.Chunks.IgnoreQueryFilters().Where(c => c.DocumentId == doc1Id).ToListAsync();
            var doc1Nodes = await db1.Nodes.IgnoreQueryFilters().Where(n => n.DocumentId == doc1Id).ToListAsync();

            Assert.Equal("OpenAI:text-embedding-3-small:1536", doc1.EmbeddingSignature);
            Assert.True(doc1Chunks.Count >= 3, $"Expected >= 3 chunks to span multiple batches, got {doc1Chunks.Count}.");
            Assert.All(doc1Chunks, c =>
            {
                var vec = c.Embedding!.ToArray();
                Assert.Equal(1f, vec[0]);
                Assert.Equal(0f, vec[1]);
            });
            Assert.All(doc1Nodes.Where(n => n.SummaryEmbedding is not null), n =>
            {
                var vec = n.SummaryEmbedding!.ToArray();
                Assert.Equal(1f, vec[0]);
                Assert.Equal(0f, vec[1]);
            });
        }

        // Next job started AFTER the live switch must pin text-embedding-3-large and store its vectors + signature.
        Guid doc2Id;
        using (var form2 = new MultipartFormDataContent())
        using (var content2 = new ByteArrayContent(Encoding.UTF8.GetBytes("# Post Switch\n\nDELTA-SECTION post-switch content.")))
        {
            content2.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form2.Add(content2, "file", "mid-job-switch-2.md");
            var upload2 = await client.PostAsync("/api/documents", form2);
            Assert.Equal(HttpStatusCode.Accepted, upload2.StatusCode);
            var body2 = await upload2.Content.ReadFromJsonAsync<JsonElement>();
            doc2Id = body2.GetProperty("id").GetGuid();
            await WaitForJobReadyAsync(client, body2.GetProperty("jobId").GetString()!);
        }

        await using var scope2 = factory.Services.CreateAsyncScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var doc2 = await db2.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == doc2Id);
        var doc2Chunks = await db2.Chunks.IgnoreQueryFilters().Where(c => c.DocumentId == doc2Id).ToListAsync();
        Assert.Equal("OpenAI:text-embedding-3-large:1536", doc2.EmbeddingSignature);
        Assert.NotEmpty(doc2Chunks);
        Assert.All(doc2Chunks, c =>
        {
            var vec = c.Embedding!.ToArray();
            Assert.Equal(0f, vec[0]);
            Assert.Equal(1f, vec[1]);
        });
    }

    [PostgresFact]
    public async Task UnsignedLegacyDocument_RequiresConfirmReindex_AndExcludedFromVectorSearchOnceActiveSignatureSet()
    {
        using var root = new DocMindWebFactory();
        using var client = root.CreateClient();

        Guid legacyDocId;
        Guid signedDocId;
        var extraDocIds = new List<Guid>();

        async Task<Guid> UploadAsync(string name, string text)
        {
            using var form = new MultipartFormDataContent();
            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form.Add(content, "file", name);
            var res = await client.PostAsync("/api/documents", form);
            Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
            var body = await res.Content.ReadFromJsonAsync<JsonElement>();
            await WaitForJobReadyAsync(client, body.GetProperty("jobId").GetString()!);
            return body.GetProperty("id").GetGuid();
        }

        legacyDocId = await UploadAsync("legacy-unsigned.md", "# Legacy\n\nLegacy unsigned vector policy.");
        signedDocId = await UploadAsync("signed-active.md", "# Signed\n\nActive signed vector policy.");
        // Add 2 more signed docs so RouteDocumentScoresAsync (> 3 docs) is also exercised.
        extraDocIds.Add(await UploadAsync("extra-1.md", "# Extra 1\n\nAdditional reference alpha."));
        extraDocIds.Add(await UploadAsync("extra-2.md", "# Extra 2\n\nAdditional reference beta."));

        // Simulate legacy pre-migration state: EmbeddingSignature = NULL on legacyDocId, ActiveEmbeddingSignature = NULL.
        Guid notebookId;
        float[] queryVector;
        await using (var setupScope = root.Services.CreateAsyncScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            await db.Documents.IgnoreQueryFilters()
                .Where(d => d.Id == legacyDocId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.EmbeddingSignature, (string?)null));
            var legacyChunk = await db.Chunks.IgnoreQueryFilters()
                .Include(c => c.Document)
                .FirstAsync(c => c.DocumentId == legacyDocId);
            notebookId = legacyChunk.Document!.NotebookId;
            queryVector = legacyChunk.Embedding!.ToArray();

            // Before any switch (ActiveEmbeddingSignature == null), unsigned legacy docs stay searchable.
            var store = setupScope.ServiceProvider.GetRequiredService<IDocumentStore>();
            var beforeHits = await store.HybridSearchAsync("Legacy unsigned", queryVector, 5,
                notebookId: notebookId, vectorOnly: true);
            Assert.Contains(beforeHits, h => h.DocumentId == legacyDocId);
        }

        // Switching/locking active embedding model must reject without confirmReindex because unsigned doc exists.
        using (var blockedRes = await client.PutAsJsonAsync("/api/admin/settings", new
        {
            embeddingProvider = "Mock",
            embeddingModel = "Mock",
            confirmReindex = false
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, blockedRes.StatusCode);
        }

        using (var okRes = await client.PutAsJsonAsync("/api/admin/settings", new
        {
            embeddingProvider = "Mock",
            embeddingModel = "Mock",
            confirmReindex = true
        }))
        {
            Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
            var snapshot = await okRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Mock:Mock:1536", snapshot.GetProperty("activeEmbeddingSignature").GetString());
            Assert.True(snapshot.GetProperty("pendingReindexCount").GetInt32() >= 1);
        }

        // Once ActiveEmbeddingSignature is set, unsigned legacy docs must be excluded from ALL vector search paths.
        await using (var verifyScope = root.Services.CreateAsyncScope())
        {
            var store = verifyScope.ServiceProvider.GetRequiredService<IDocumentStore>();
            var treeStore = verifyScope.ServiceProvider.GetRequiredService<IDocumentTreeStore>();
            var vectorHits = await store.HybridSearchAsync("Legacy unsigned", queryVector, 5,
                notebookId: notebookId, vectorOnly: true);
            Assert.DoesNotContain(vectorHits, h => h.DocumentId == legacyDocId);
            Assert.Contains(vectorHits, h => h.DocumentId == signedDocId || extraDocIds.Contains(h.DocumentId));

            var summaryHits = await treeStore.SearchSummariesAsync(queryVector, new RetrievalScope(notebookId, null, null, null), 5);
            Assert.DoesNotContain(summaryHits, h => h.DocumentId == legacyDocId);

            var routed = await treeStore.RouteDocumentScoresAsync("Legacy unsigned", queryVector,
                new RetrievalScope(notebookId, null, null, null), 4);
            Assert.DoesNotContain(routed, r => r.DocumentId == legacyDocId);
        }
    }

    private sealed class RoutedEmbeddingWebFactory(string openAiBaseUrl) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestPostgresDatabase.ConfigureWebHost(builder, enforcedAuth: false);
            builder.UseSetting("Providers:OpenAI:ApiKey", "test-openai-key");
            builder.UseSetting("Providers:OpenAI:BaseUrl", $"{openAiBaseUrl}/v1");
            builder.UseSetting("Embedding:Provider", "OpenAI");
            builder.UseSetting("Embedding:Model", "text-embedding-3-small");
            builder.UseSetting("Embedding:MaxBatchInputs", "1");
            builder.UseSetting("Embedding:Dimensions", "1536");
        }
    }

    private sealed class LoopbackEmbeddingServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public string BaseUrl { get; }
        public Func<string, string[], Task>? OnRequestAsync { get; set; }

        public LoopbackEmbeddingServer()
        {
            int port;
            using (var tcp = new TcpListener(IPAddress.Loopback, 0))
            {
                tcp.Start();
                port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            }

            BaseUrl = $"http://127.0.0.1:{port}";
            _listener = new HttpListener();
            _listener.Prefixes.Add($"{BaseUrl}/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }

                // Dispatch concurrently so OnRequestAsync can call PUT /api/admin/settings,
                // which triggers a dimension probe request back to this loopback server.
                _ = Task.Run(() => HandleContextAsync(ctx));
            }
        }

        private async Task HandleContextAsync(HttpListenerContext ctx)
        {
            try
            {
                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync(_cts.Token);
                using var json = JsonDocument.Parse(body);
                var model = json.RootElement.TryGetProperty("model", out var m) ? m.GetString() ?? "" : "";
                var inputs = new List<string>();
                if (json.RootElement.TryGetProperty("input", out var inputEl))
                {
                    if (inputEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in inputEl.EnumerateArray())
                            inputs.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.GetRawText());
                    }
                    else if (inputEl.ValueKind == JsonValueKind.String)
                    {
                        inputs.Add(inputEl.GetString() ?? "");
                    }
                }

                if (OnRequestAsync is not null)
                    await OnRequestAsync(model, inputs.ToArray());

                var isLarge = model.Contains("large", StringComparison.OrdinalIgnoreCase);
                var vector = new float[1536];
                if (isLarge) vector[1] = 1f;
                else vector[0] = 1f;

                var data = inputs.Select((_, idx) => new
                {
                    @object = "embedding",
                    index = idx,
                    embedding = vector
                }).ToArray();

                var payload = JsonSerializer.Serialize(new
                {
                    @object = "list",
                    data,
                    model,
                    usage = new { prompt_tokens = inputs.Count * 8, total_tokens = inputs.Count * 8 }
                });
                var bytes = Encoding.UTF8.GetBytes(payload);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, _cts.Token);
                ctx.Response.Close();
            }
            catch
            {
                try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }

    private static async Task WaitForJobReadyAsync(HttpClient client, string jobId)
    {
        for (var i = 0; i < 60; i++)
        {
            var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
            var status = job.GetProperty("status").GetString();
            if (status == "Ready") return;
            if (status == "Failed") Assert.Fail($"Job {jobId} failed: {job.GetProperty("errorMessage").GetString()}");
            await Task.Delay(50);
        }
        Assert.Fail($"Job {jobId} timed out.");
    }

    private sealed class ReadyLayoutDetector : ILayoutDetector
    {
        public string? UnavailableReason => null;
        public Task<IReadOnlyList<LayoutRegion>> DetectAsync(byte[] pagePng, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LayoutRegion>>([]);
    }

    private sealed class ReadyEngine() : PdfEngineReadiness(null!, null!, Options.Create(new AiOptions()))
    {
        public override ValueTask<string?> GetUnavailableReasonAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(null);
    }

    private sealed class StubRenderer : IPdfPageRenderer
    {
        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop = null)
        {
            using var bitmap = new SKBitmap(200, 200);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.White);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult(new OcrPageImageData(encoded.ToArray(), "image/png"));
        }
    }

    private sealed class StubSingleDetector : ILayoutDetector
    {
        public string? UnavailableReason => null;
        public Task<IReadOnlyList<LayoutRegion>> DetectAsync(byte[] pagePng, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LayoutRegion>>([new LayoutRegion("plain_text", 10, 10, 150, 80, 0.92)]);
    }

    private sealed class StubLowConfidenceOcr : IOcrService
    {
        public Task<OcrResult> ExtractMarkdownAsync(byte[] imageBytes, string mimeType, string contextHint, CancellationToken ct = default)
            => Task.FromResult(new OcrResult("Threshold test content.", 0.88));
    }

    private sealed class NoOpStorage : IOcrPageStorage
    {
        public Task SavePageImagesAsync(Guid documentId, int pageNumber, IReadOnlyList<OcrPageImageData> images, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task<IReadOnlyList<OcrPageImageData>> GetPageImagesAsync(Guid documentId, int pageNumber, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OcrPageImageData>>([]);
        public Task<IReadOnlyList<int>> ListStoredPageNumbersAsync(Guid documentId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<int>>([]);
        public Task DeleteDocumentPagesAsync(Guid documentId, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private static byte[] CreateTinyPdf()
    {
        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Write(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));
        void Object(string text)
        {
            offsets.Add(pdf.Position);
            Write($"{offsets.Count} 0 obj\n{text}\nendobj\n");
        }
        Write("%PDF-1.4\n");
        Object("<< /Type /Catalog /Pages 2 0 R >>");
        Object("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        const string content = "q 1 0 0 1 0 0 cm Q\n";
        Object("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R >>");
        Object($"<< /Length {content.Length} >>\nstream\n{content}endstream");
        var xref = pdf.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }
}
