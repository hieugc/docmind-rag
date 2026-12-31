using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DocMind.Domain.Models;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocMind.IntegrationTests;

public sealed class EvidenceVerificationIntegrationTests
{
    [PostgresFact]
    public async Task ChatStream_ThreeQuotesWithMissingVatOnVendorC_ReportsEvidenceAssessmentBeforeTokens()
    {
        var seenPrompts = new ConcurrentBag<string>();
        using var factory = CreateFactory(seenPrompts);
        using var client = factory.CreateClient();

        var docA = await UploadMarkdownAsync(client, "vendor_a_quote.md",
            "# Bao gia Vendor A\nSKU: PUMP-500\nDon vi: Bo\nGia hieu luc: 42.000.000 VND\nThue VAT: 8% (chua bao gom VAT)\nBao hanh: 24 thang");
        var docB = await UploadMarkdownAsync(client, "vendor_b_quote.md",
            "# Bao gia Vendor B\nSKU: PUMP-500\nDon vi: Bo\nGia hieu luc: 43.500.000 VND\nThue VAT: 10% (da bao gom VAT)\nBao hanh: 24 thang");
        var docC = await UploadMarkdownAsync(client, "vendor_c_quote.md",
            "# Bao gia Vendor C\nSKU: PUMP-500\nDon vi: Bo\nGia hieu luc: 41.000.000 VND\nBao hanh: 12 thang");

        var events = await StreamEventsAsync(client, new ChatRequest(
            "So sanh gia hieu luc va thue VAT cua ma PUMP-500 giua ba bao gia Vendor A, Vendor B, Vendor C",
            DocumentIds: [docA, docB, docC],
            TopK: 6));

        var citationsIndex = events.FindIndex(e => e.GetProperty("type").GetString() == "citations");
        var firstTokenIndex = events.FindIndex(e => e.GetProperty("type").GetString() == "token");
        Assert.True(citationsIndex >= 0 && firstTokenIndex > citationsIndex,
            "SSE citations with evidence assessment must be emitted before the first token.");

        var metrics = events[citationsIndex].GetProperty("metrics");
        Assert.True(metrics.TryGetProperty("evidenceAssessment", out var assessment)
            && assessment.ValueKind == JsonValueKind.Object,
            "N2 requires metrics.evidenceAssessment on the citations event before tokens.");

        var missingFacts = assessment.GetProperty("missingFacts")
            .EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
        Assert.Contains(missingFacts, f => f.Contains("vendor_c_quote.md", StringComparison.OrdinalIgnoreCase)
            && f.Contains("vat", StringComparison.OrdinalIgnoreCase));

        var coverage = assessment.GetProperty("evidenceCoverage").GetDouble();
        Assert.InRange(coverage, 0.01, 0.99);

        Assert.Contains(seenPrompts, p => p.Contains("<evidence_status>", StringComparison.Ordinal)
            && p.Contains("vendor_c_quote.md", StringComparison.OrdinalIgnoreCase));
    }

    [PostgresFact]
    public async Task ChatStream_ConflictingAppendixAndPriceList_FlagsConflictWithBothLocations()
    {
        var seenPrompts = new ConcurrentBag<string>();
        using var factory = CreateFactory(seenPrompts);
        using var client = factory.CreateClient();

        var priceList = await UploadMarkdownAsync(client, "bang_gia_chinh.md",
            "# Bang gia chinh\nSKU: VALVE-900\nGia hieu luc: 15.000.000 VND\nVAT: 8%");
        var appendix = await UploadMarkdownAsync(client, "phu_luc_dieu_chinh.md",
            "# Phu luc dieu chinh gia\nSKU: VALVE-900\nGia hieu luc: 17.500.000 VND\nVAT: 8%");

        var events = await StreamEventsAsync(client, new ChatRequest(
            "Gia hieu luc cua ma VALVE-900 la bao nhieu?",
            DocumentIds: [priceList, appendix],
            TopK: 6));

        var citationsEvent = Assert.Single(events, e => e.GetProperty("type").GetString() == "citations");
        var metrics = citationsEvent.GetProperty("metrics");
        Assert.True(metrics.TryGetProperty("evidenceAssessment", out var assessment)
            && assessment.ValueKind == JsonValueKind.Object,
            "N2 requires metrics.evidenceAssessment for conflict detection.");
        Assert.True(assessment.GetProperty("hasConflicts").GetBoolean(),
            "Conflicting effective prices between price list and appendix must set hasConflicts=true.");

        var findings = assessment.GetProperty("findings").EnumerateArray().ToArray();
        var conflict = Assert.Single(findings, f =>
            string.Equals(f.GetProperty("status").GetString(), "Conflicting", StringComparison.OrdinalIgnoreCase));
        var files = conflict.GetProperty("locations").EnumerateArray()
            .Select(l => l.GetProperty("fileName").GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("bang_gia_chinh.md", files);
        Assert.Contains("phu_luc_dieu_chinh.md", files);

        Assert.Contains(seenPrompts, p => p.Contains("<evidence_status>", StringComparison.Ordinal)
            && p.Contains("Conflicting", StringComparison.OrdinalIgnoreCase));
    }

    [PostgresFact]
    public async Task ChatStream_SupersededAmountIsNotVerifiedEffectivePrice_AndUnselectedDocNeverLeaks()
    {
        var seenPrompts = new ConcurrentBag<string>();
        using var factory = CreateFactory(seenPrompts);
        using var client = factory.CreateClient();

        var docSelected = await UploadMarkdownAsync(client, "goi_thau_superseded.md",
            "# Bao gia goi thau\nSKU: TURB-10\n~~1.850.000.000 VND~~ SUPERSEDED\nTrang thai: dang cho xac minh");
        var docUnselected = await UploadMarkdownAsync(client, "secret_unselected.md",
            "# Tai lieu ngoai pham vi\nSKU: TURB-10\nGia hieu luc: 999.000.000 VND\nVAT: 10%");

        var events = await StreamEventsAsync(client, new ChatRequest(
            "Gia hieu luc cua TURB-10 la bao nhieu?",
            DocumentIds: [docSelected],
            TopK: 5));

        var citationsEvent = Assert.Single(events, e => e.GetProperty("type").GetString() == "citations");
        var metrics = citationsEvent.GetProperty("metrics");
        Assert.True(metrics.TryGetProperty("evidenceAssessment", out var assessment)
            && assessment.ValueKind == JsonValueKind.Object);

        var findings = assessment.GetProperty("findings").EnumerateArray().ToArray();
        Assert.Contains(findings, f =>
            string.Equals(f.GetProperty("factType").GetString(), "price", StringComparison.OrdinalIgnoreCase)
            && string.Equals(f.GetProperty("status").GetString(), "Uncertain", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(findings, f =>
            string.Equals(f.GetProperty("factType").GetString(), "price", StringComparison.OrdinalIgnoreCase)
            && string.Equals(f.GetProperty("status").GetString(), "Verified", StringComparison.OrdinalIgnoreCase));

        // Unselected document must never leak into prompt, citations, or evidence assessment.
        Assert.DoesNotContain(seenPrompts, p => p.Contains("secret_unselected.md", StringComparison.OrdinalIgnoreCase));
        var citationFiles = citationsEvent.GetProperty("citations").EnumerateArray()
            .Select(c => c.GetProperty("fileName").GetString()).ToArray();
        Assert.DoesNotContain("secret_unselected.md", citationFiles);
        Assert.DoesNotContain("secret_unselected.md", assessment.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(Guid.Empty, docUnselected);
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> CreateFactory(ConcurrentBag<string> seenPrompts)
        => new DocMindWebFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClient>();
                var client = new CaptureChatClient(seenPrompts);
                services.AddSingleton<IChatClient>(client);
                services.AddKeyedSingleton<IChatClient>("bounded-retry", client);
                services.AddKeyedSingleton<IChatClient>("ocr-vision-bounded-retry", client);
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

    private sealed class CaptureChatClient(ConcurrentBag<string> seenPrompts) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            seenPrompts.Add(string.Join("\n", messages.Select(m => m.Text)));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Ket qua da doi chieu theo nguon [1].")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            seenPrompts.Add(string.Join("\n", messages.Select(m => m.Text)));
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Ket qua da doi chieu theo nguon [1].");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
