using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class EntityIndexAndPageIndexTests
{
    [PostgresFact]
    public async Task EntityIndex_SameSkuAcrossTwoVendors_ReturnsBothDistinctSources_AndExcludesStudioOutput()
    {
        using var factory = new DocMindWebFactory();
        using var client = factory.CreateClient();

        var docAlpha = await UploadMarkdownAsync(client, "vendor_alpha_quote.md", """
            # Bao gia Alpha Energy
            Vendor: Alpha Energy Corp
            Contract: HD-2027-01
            SKU: TURB-900X
            Price: 120.000.000 VND
            """);
        var docBeta = await UploadMarkdownAsync(client, "vendor_beta_quote.md", """
            # Bao gia Beta Power
            Vendor: Beta Power Ltd
            Contract: HD-2027-02
            SKU: TURB-900X
            Price: 118.000.000 VND
            """);

        var lookupRes = await client.GetAsync("/api/entities/lookup?key=TURB-900X&type=Sku");
        Assert.Equal(HttpStatusCode.OK, lookupRes.StatusCode);
        var hits = await lookupRes.Content.ReadFromJsonAsync<JsonElement[]>();
        Assert.NotNull(hits);
        Assert.Equal(2, hits!.Select(h => h.GetProperty("documentId").GetGuid()).Distinct().Count());
        var files = hits.Select(h => h.GetProperty("fileName").GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("vendor_alpha_quote.md", files);
        Assert.Contains("vendor_beta_quote.md", files);
        Assert.All(hits, h => Assert.Equal(1, h.GetProperty("documentVersion").GetInt32()));
        Assert.NotEqual(docAlpha, docBeta);

        // Studio outputs must never enter the retrieval Entity Index.
        var docs = await client.GetFromJsonAsync<JsonElement[]>("/api/documents");
        var notebookId = docs![0].GetProperty("notebookId").GetGuid();
        var studioRes = await client.PostAsJsonAsync($"/api/notebooks/{notebookId}/studio",
            new StudioGenerateRequest(StudioArtifactType.StudyGuide));
        Assert.Equal(HttpStatusCode.OK, studioRes.StatusCode);

        var studioCheck = await client.GetFromJsonAsync<JsonElement[]>("/api/entities/lookup?key=STUDY-GUIDE");
        Assert.Empty(studioCheck!);
    }

    [PostgresFact]
    public async Task EntityIndex_ExcludesSupersededV1DeletedDocsAndUnselectedBranches()
    {
        using var factory = new DocMindWebFactory();
        using var client = factory.CreateClient();

        // Upload v1 with SKU OLD-SKU-100
        var v1 = await UploadMarkdownAsync(client, "versioned_catalog.md", """
            # Catalog v1
            Vendor: Wind Supply Co
            SKU: OLD-SKU-100
            Price: 10.000.000 VND
            """);
        var v1Hits = await client.GetFromJsonAsync<JsonElement[]>("/api/entities/lookup?key=OLD-SKU-100&type=Sku");
        Assert.Single(v1Hits!);

        // Replace with v2 (same fileName -> LogicalDocKey -> v1 becomes inactive)
        var v2 = await UploadMarkdownAsync(client, "versioned_catalog.md", """
            # Catalog v2
            Vendor: Wind Supply Co
            SKU: NEW-SKU-200
            Price: 11.000.000 VND
            """);
        Assert.NotEqual(v1, v2);

        // Old v1 SKU must no longer be returned; active v2 SKU must be returned with version 2.
        var staleHits = await client.GetFromJsonAsync<JsonElement[]>("/api/entities/lookup?key=OLD-SKU-100&type=Sku");
        Assert.Empty(staleHits!);

        var activeHits = await client.GetFromJsonAsync<JsonElement[]>("/api/entities/lookup?key=NEW-SKU-200&type=Sku");
        var activeHit = Assert.Single(activeHits!);
        Assert.Equal(v2, activeHit.GetProperty("documentId").GetGuid());
        Assert.Equal(2, activeHit.GetProperty("documentVersion").GetInt32());

        // Branch selection scoping: selecting another document's node must exclude v2's entity link.
        var otherDoc = await UploadMarkdownAsync(client, "other_branch.md", "# Other Branch\nSKU: OTHER-300");
        var otherTree = await client.GetFromJsonAsync<JsonElement>($"/api/documents/{otherDoc}/tree");
        var otherRootNodeId = otherTree.GetProperty("nodes")[0].GetProperty("id").GetGuid();
        var branchScoped = await client.GetFromJsonAsync<JsonElement[]>(
            $"/api/entities/lookup?key=NEW-SKU-200&type=Sku&selectedNodeIds={otherRootNodeId}");
        Assert.Empty(branchScoped!);

        // Deleting v2 immediately removes it from entity lookup.
        var delRes = await client.DeleteAsync($"/api/documents/{v2}");
        Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);
        var afterDelete = await client.GetFromJsonAsync<JsonElement[]>("/api/entities/lookup?key=NEW-SKU-200&type=Sku");
        Assert.Empty(afterDelete!);
    }

    [PostgresFact]
    public async Task V4Review_EntityIndex_PatchChunkUpdatesSkuAndVendorHintAtomically()
    {
        using var factory = new DocMindWebFactory();
        using var client = factory.CreateClient();

        await UploadMarkdownAsync(client, "catalog.md",
            "# Catalog\nVendor: Wind Supply Co\nSKU: OLD-SKU-100\nPrice: 10.000.000 VND");
        async Task<JsonElement[]> Lookup(string key)
            => (await client.GetFromJsonAsync<JsonElement[]>($"/api/entities/lookup?key={key}&type=Sku"))!;

        var row = Assert.Single(await Lookup("OLD-SKU-100"));
        var chunkId = row.GetProperty("chunkId").GetGuid();

        var patch = await client.PatchAsJsonAsync($"/api/chunks/{chunkId}",
            new UpdateChunkRequest("# Catalog\nVendor: Renewed Wind Corp\nSKU: NEW-SKU-200\nPrice: 10.000.000 VND"));
        patch.EnsureSuccessStatusCode();

        var oldHits = await Lookup("OLD-SKU-100");
        var newHits = await Lookup("NEW-SKU-200");
        Assert.Empty(oldHits);
        var updated = Assert.Single(newHits);
        Assert.Contains("Renewed Wind Corp", updated.GetProperty("vendorHint").GetString() ?? "", StringComparison.OrdinalIgnoreCase);

        // Also verify ReplacePageChunksAsync (used by ReOcrPageAsync) atomically replaces stale entity links.
        var docId = updated.GetProperty("documentId").GetGuid();
        using var scope = factory.Services.CreateScope();
        var pageStore = scope.ServiceProvider.GetRequiredService<IPageChunkStore>();
        var docStore = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var existingChunks = await docStore.ListChunksByDocumentAsync(docId);
        var pageNum = existingChunks[0].PageNumber ?? 1;
        // Mark chunk as OCR so ReplacePageChunksAsync replaces page chunks on that page.
        await pageStore.ReplacePageChunksAsync(docId, pageNum,
        [
            new DocumentChunk
            {
                Id = Guid.NewGuid(),
                DocumentId = docId,
                ChunkIndex = 0,
                NodeId = existingChunks[0].NodeId,
                Content = "# Re-OCR Catalog\nVendor: ReOcr Vendor LLC\nSKU: REOCR-SKU-300\nPrice: 20.000.000 VND",
                SectionTitle = "Catalog",
                PageNumber = pageNum,
                TokenEstimate = 30,
                IsOcr = true,
                OcrConfidence = 0.96,
                NeedsReview = false,
                Embedding = new float[1536]
            }
        ]);
        var reOcrHits = await Lookup("REOCR-SKU-300");
        var reOcrHit = Assert.Single(reOcrHits);
        Assert.Contains("ReOcr Vendor LLC", reOcrHit.GetProperty("vendorHint").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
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
}
