using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DocMind.IntegrationTests;

public sealed class RagPipelineApiTests : IClassFixture<DocMindWebFactory>
{
    private readonly HttpClient _client;

    public RagPipelineApiTests(DocMindWebFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Health_ReturnsHealthyMockInMemory()
    {
        var resp = await _client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("healthy", body);
        Assert.Contains("InMemory", body);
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
        upload1.EnsureSuccessStatusCode();
        var json1 = await upload1.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(json1.GetProperty("deduplicated").GetBoolean());

        using var form2 = CreateFileForm("leave-policy.md", markdown, "text/markdown");
        var upload2 = await _client.PostAsync("/api/documents", form2);
        upload2.EnsureSuccessStatusCode();
        var json2 = await upload2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json2.GetProperty("deduplicated").GetBoolean());

        var chatResp = await _client.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("How many days of paid annual leave do employees receive?"));
        chatResp.EnsureSuccessStatusCode();
        var ssePayload = await chatResp.Content.ReadAsStringAsync();

        Assert.Contains("\"type\":\"citations\"", ssePayload);
        Assert.Contains("leave-policy.md", ssePayload);
        Assert.Contains("\"type\":\"token\"", ssePayload);
        Assert.Contains("\"type\":\"done\"", ssePayload);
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
        upload.EnsureSuccessStatusCode();
        var docJson = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = docJson.GetProperty("id").GetGuid();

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
    {
        builder.UseSetting("Persistence:UseInMemoryStore", "true");
        builder.UseSetting("Ai:Provider", "Mock");
        builder.UseSetting("Ai:ApiKey", "");
    }
}
