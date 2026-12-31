using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class AdaptiveChunkingIntegrationTests
{
    [PostgresFact]
    public async Task Quotation_RecordsQuotationStrategyAndKeepsVatFootnoteBoundToTable()
    {
        using var factory = new DocMindWebFactory();
        using var client = factory.CreateClient();

        var docId = await UploadMarkdownAsync(client, "bao_gia_tuabin_2027.md", """
            # BAO GIA THIET BI TUABIN 2027

            | SKU | Ten hang | Don vi | Don gia (VND) |
            | --- | --- | --- | --- |
            | WIND-01 | Canh quat tuabin | Bo | 120.000.000 |
            | WIND-02 | Dich vu dao tao | Khoa | 15.000.000 |

            Ghi chu VAT: Tat ca don gia tren chua bao gom thue VAT 8%. Rieng ma WIND-02 thuoc dien mien VAT.
            """);

        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var chunks = await store.ListChunksByDocumentAsync(docId);
        Assert.NotEmpty(chunks);

        var metas = chunks
            .Select(c => DocumentSourceMeta.Deserialize(c.SourceMetaJson))
            .Where(m => m is not null)
            .ToArray();
        Assert.NotEmpty(metas);
        Assert.All(metas, m => Assert.Equal("Quotation", m!.ChunkingStrategy));
        Assert.All(metas, m => Assert.Equal("adaptive-v1", m!.ChunkingStrategyVersion));
        Assert.Contains(chunks, c => c.Content.Contains("WIND-01", StringComparison.Ordinal)
            && c.Content.Contains("VAT 8%", StringComparison.Ordinal)
            && c.Content.Contains("WIND-02", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task Contract_RecordsContractStrategyAndKeepsChapterArticleHierarchyPerDocument()
    {
        using var factory = new DocMindWebFactory();
        using var client = factory.CreateClient();

        var contractA = await UploadMarkdownAsync(client, "hop_dong_alpha.md", """
            # HOP DONG CUNG CAP THIET BI ALPHA

            ## Chuong II: Nghia vu thanh toan

            ### Dieu 5: Thoi han thanh toan
            Khoan 1. Ben mua thanh toan trong 30 ngay theo Phu luc A-01.
            """);
        var contractB = await UploadMarkdownAsync(client, "hop_dong_beta.md", """
            # HOP DONG BAO TRI BETA

            ## Chuong II: Nghia vu thanh toan

            ### Dieu 5: Thoi han thanh toan
            Khoan 1. Ben mua thanh toan trong 60 ngay theo Phu luc B-02.
            """);

        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var chunksA = await store.ListChunksByDocumentAsync(contractA);
        var chunksB = await store.ListChunksByDocumentAsync(contractB);

        Assert.All(chunksA, c => Assert.Equal("Contract", DocumentSourceMeta.Deserialize(c.SourceMetaJson)?.ChunkingStrategy));
        Assert.All(chunksB, c => Assert.Equal("Contract", DocumentSourceMeta.Deserialize(c.SourceMetaJson)?.ChunkingStrategy));

        var clauseA = Assert.Single(chunksA, c => c.Content.Contains("Phu luc A-01", StringComparison.Ordinal));
        var clauseB = Assert.Single(chunksB, c => c.Content.Contains("Phu luc B-02", StringComparison.Ordinal));
        Assert.Contains("Dieu 5", clauseA.SectionTitle ?? clauseA.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Chuong II", clauseA.SectionTitle ?? clauseA.Content, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(clauseA.DocumentId, clauseB.DocumentId);
    }

    [PostgresFact]
    public async Task FinancialReport_RecordsFinancialStrategyAndPreservesPeriodAndScaleUnit()
    {
        using var factory = new DocMindWebFactory();
        using var client = factory.CreateClient();

        var docId = await UploadMarkdownAsync(client, "bao_cao_tai_chinh_2026.md", """
            # BAO CAO TAI CHINH HOP NHAT NAM 2026
            Ky bao cao: Nam 2026
            Don vi tinh: trieu dong

            ## Bang can doi ke toan

            | Chi tieu | 2026 | 2025 |
            | --- | --- | --- |
            | Doanh thu thuan | 450.200 | 390.100 |
            | Loi nhuan sau thue | 62.400 | 51.800 |
            """);

        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var chunks = await store.ListChunksByDocumentAsync(docId);

        Assert.All(chunks, c => Assert.Equal("FinancialReport", DocumentSourceMeta.Deserialize(c.SourceMetaJson)?.ChunkingStrategy));
        Assert.Contains(chunks, c => c.Content.Contains("450.200", StringComparison.Ordinal)
            && c.Content.Contains("trieu dong", StringComparison.OrdinalIgnoreCase)
            && c.Content.Contains("2026", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task GeneralNote_FallsBackToGeneralStrategyWithoutOverclassifying()
    {
        using var factory = new DocMindWebFactory();
        using var client = factory.CreateClient();

        var docId = await UploadMarkdownAsync(client, "engineering_notes.md", """
            # Deployment Notes

            Run migrations before restarting workers and verify PostgreSQL connection pool headroom.
            """);

        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var chunks = await store.ListChunksByDocumentAsync(docId);

        Assert.All(chunks, c => Assert.Equal("General", DocumentSourceMeta.Deserialize(c.SourceMetaJson)?.ChunkingStrategy));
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
