using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

builder.Services.AddOpenApi();
builder.Services.AddDocMindServices(builder.Configuration);
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins("http://localhost:3000", "http://127.0.0.1:3000")
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials());
});

var app = builder.Build();

if (!app.Configuration.GetValue<bool>("Persistence:UseInMemoryStore"))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
    await db.Database.MigrateAsync();
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

app.UseCors();

// Auth & Tenant Context Middleware
app.Use(async (context, next) =>
{
    var authOpts = context.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value;
    var tokenSvc = context.RequestServices.GetRequiredService<AuthTokenService>();
    var store = context.RequestServices.GetRequiredService<IDocumentStore>();

    AuthClaimPayload? claims = null;

    if (context.Request.Headers.TryGetValue("X-Admin-Key", out var adminKeyHeader)
        && !string.IsNullOrWhiteSpace(authOpts.AdminApiKey)
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(adminKeyHeader.ToString()),
            Encoding.UTF8.GetBytes(authOpts.AdminApiKey)))
    {
        claims = new AuthClaimPayload(null, authOpts.DemoTenantId, "Admin", "Admin", DateTimeOffset.UtcNow.AddDays(1));
    }
    else
    {
        string? rawToken = null;
        if (context.Request.Headers.Authorization.FirstOrDefault() is { } authHeader
            && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            rawToken = authHeader["Bearer ".Length..].Trim();
        }
        else if (context.Request.Cookies.TryGetValue(AuthItemKeys.CookieName, out var cookieToken))
        {
            rawToken = cookieToken;
        }

        if (!string.IsNullOrWhiteSpace(rawToken))
        {
            var parsed = tokenSvc.ValidateToken(rawToken);
            if (parsed is not null)
            {
                if (parsed.AccountId is { } acctId)
                {
                    var acct = await store.GetAccountByIdAsync(acctId, context.RequestAborted);
                    if (acct is not null && !acct.IsRevoked && acct.ExpiresAtUtc > DateTimeOffset.UtcNow)
                        claims = parsed;
                }
                else
                {
                    claims = parsed;
                }
            }
        }
    }

    if (claims is not null)
    {
        context.Items[AuthItemKeys.Claims] = claims;
    }

    var path = context.Request.Path.Value ?? string.Empty;
    var isEnforced = authOpts.Mode.Equals("Enforced", StringComparison.OrdinalIgnoreCase);
    var isPublic = path.Equals("/api/health", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/auth/redeem", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase)
        || !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);

    if (isEnforced && !isPublic && claims is null)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { error = "Authentication required.", code = "auth_required" });
        return;
    }

    if (path.StartsWith("/api/admin/", StringComparison.OrdinalIgnoreCase) && isEnforced && claims?.Role != "Admin")
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { error = "Admin role required.", code = "admin_required" });
        return;
    }

    await next();
});

app.MapOpenApi();
app.MapScalarApiReference();

app.MapGet("/api/health", (IOptions<AiOptions> ai, IOptions<AuthOptions> auth, IReranker reranker, IConfiguration cfg) =>
{
    var effectiveProvider = string.IsNullOrWhiteSpace(ai.Value.ApiKey) ? "Mock" : ai.Value.Provider;
    var storeType = cfg.GetValue<bool>("Persistence:UseInMemoryStore") ? "InMemory" : "PostgreSQL+pgvector";
    return Results.Ok(new
    {
        status = "healthy",
        provider = effectiveProvider,
        chatModel = ai.Value.ChatModel,
        embeddingModel = ai.Value.EmbeddingModel,
        store = storeType,
        authMode = auth.Value.Mode,
        rerankEnabled = reranker.IsEnabled
    });
});

// Auth & Admin Provisioned Accounts
app.MapGet("/api/auth/me", async (IQuotaService quotaService, IOptions<AuthOptions> auth, CancellationToken ct) =>
{
    var quota = await quotaService.GetCurrentQuotaAsync(ct);
    if (quota is null) return Results.Unauthorized();
    return Results.Ok(new { authMode = auth.Value.Mode, quota });
});

app.MapPost("/api/auth/redeem", async (
    RedeemInviteRequest req,
    IDocumentStore store,
    AuthTokenService tokenSvc,
    HttpResponse response,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.InviteToken))
        return Results.BadRequest(new { error = "Invite token is required." });

    var tokenHash = AuthTokenService.HashToken(req.InviteToken.Trim());
    var account = await store.GetAccountByTokenHashAsync(tokenHash, ct);
    if (account is null || account.IsRevoked)
        return Results.Json(new { error = "Invalid or revoked invite token.", code = "account_revoked" }, statusCode: 401);

    if (account.ExpiresAtUtc <= DateTimeOffset.UtcNow)
        return Results.Json(new { error = "Invite token has expired.", code = "account_expired" }, statusCode: 401);

    if (account.InviteRedeemedAtUtc is null)
    {
        account.InviteRedeemedAtUtc = DateTimeOffset.UtcNow;
        await store.SaveAccountAsync(account, ct);
    }

    var claims = new AuthClaimPayload(account.Id, account.TenantId, account.Role.ToString(), account.Label, account.ExpiresAtUtc);
    var jwt = tokenSvc.CreateSignedToken(claims);

    response.Cookies.Append(AuthItemKeys.CookieName, jwt, new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Expires = account.ExpiresAtUtc
    });

    return Results.Ok(new
    {
        token = jwt,
        tenantId = account.TenantId,
        role = account.Role.ToString(),
        label = account.Label,
        expiresAtUtc = account.ExpiresAtUtc
    });
});

app.MapPost("/api/auth/logout", (HttpResponse response) =>
{
    response.Cookies.Delete(AuthItemKeys.CookieName);
    return Results.NoContent();
});

app.MapGet("/api/admin/accounts", async (IDocumentStore store, CancellationToken ct) =>
{
    var accounts = await store.ListAccountsAsync(ct);
    return Results.Ok(accounts.Select(a => new
    {
        a.Id,
        a.Label,
        role = a.Role.ToString(),
        a.TenantId,
        a.MaxNotebooks,
        a.MaxDocuments,
        a.MaxFileSizeBytes,
        a.MaxRequestsPerDay,
        a.RequestsUsedToday,
        a.QuotaResetAtUtc,
        a.ExpiresAtUtc,
        a.IsRevoked,
        a.InviteRedeemedAtUtc,
        a.CreatedAtUtc
    }));
});

app.MapPost("/api/admin/accounts", async (
    CreateAccountRequest req,
    IDocumentStore store,
    DocumentIngestionService ingestion,
    MutableTenantContext mutableTenant,
    IWebHostEnvironment env,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Label))
        return Results.BadRequest(new { error = "Account label is required." });

    var rawToken = $"dm_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
    var account = new ProvisionedAccount
    {
        Label = req.Label.Trim(),
        Role = AccountRole.Recruiter,
        InviteTokenHash = AuthTokenService.HashToken(rawToken),
        MaxNotebooks = Math.Clamp(req.MaxNotebooks, 1, 50),
        MaxDocuments = Math.Clamp(req.MaxDocuments, 1, 200),
        MaxFileSizeBytes = Math.Clamp(req.MaxFileSizeBytes, 1024, 50 * 1024 * 1024),
        MaxRequestsPerDay = Math.Clamp(req.MaxRequestsPerDay, 1, 1000),
        ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(Math.Clamp(req.TtlHours, 1, 24 * 30))
    };

    await store.SaveAccountAsync(account, ct);

    if (req.SeedSampleDocs)
    {
        var sampleDir = Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "..", "docs", "sample-docs"));
        if (Directory.Exists(sampleDir))
        {
            var prevTenant = mutableTenant.TenantId;
            var prevAuth = mutableTenant.IsAuthenticated;
            mutableTenant.Set(account.TenantId, account.Id, "Recruiter", true);
            try
            {
                var nb = await store.EnsureDefaultNotebookAsync(ct);
                foreach (var path in Directory.GetFiles(sampleDir, "*.md"))
                {
                    await using var fs = File.OpenRead(path);
                    await ingestion.IngestAsync(fs, Path.GetFileName(path), "text/markdown", fs.Length, nb.Id, ct);
                }
            }
            finally
            {
                mutableTenant.Set(prevTenant, null, "Admin", prevAuth);
            }
        }
    }

    return Results.Created($"/api/admin/accounts/{account.Id}", new
    {
        account.Id,
        account.Label,
        account.TenantId,
        inviteToken = rawToken,
        account.MaxNotebooks,
        account.MaxDocuments,
        account.MaxFileSizeBytes,
        account.MaxRequestsPerDay,
        account.ExpiresAtUtc
    });
});

app.MapPost("/api/admin/accounts/{id:guid}/revoke", async (Guid id, IDocumentStore store, CancellationToken ct) =>
{
    var account = await store.GetAccountByIdAsync(id, ct);
    if (account is null) return Results.NotFound();
    account.IsRevoked = true;
    await store.SaveAccountAsync(account, ct);
    return Results.Ok(new { account.Id, account.IsRevoked });
});

// Notebooks
app.MapGet("/api/notebooks", async (IDocumentStore store, CancellationToken ct) =>
{
    await store.EnsureDefaultNotebookAsync(ct);
    var notebooks = await store.ListNotebooksAsync(ct);
    return Results.Ok(notebooks);
});

app.MapPost("/api/notebooks", async (
    CreateNotebookRequest req,
    IDocumentStore store,
    IQuotaService quotaService,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Title))
        return Results.BadRequest(new { error = "Notebook title is required." });

    var quota = await quotaService.GetCurrentQuotaAsync(ct);
    if (quota is not null && !quota.IsBypass)
    {
        var existing = await store.ListNotebooksAsync(ct);
        if (existing.Count >= quota.MaxNotebooks)
            return Results.Json(new { error = $"Notebook limit ({quota.MaxNotebooks}) reached.", code = "notebook_limit_exceeded" }, statusCode: 429);
    }

    var notebook = new Notebook { Title = req.Title.Trim(), Description = req.Description?.Trim() };
    await store.SaveNotebookAsync(notebook, ct);
    return Results.Created($"/api/notebooks/{notebook.Id}", notebook);
});

app.MapDelete("/api/notebooks/{id:guid}", async (Guid id, IDocumentStore store, CancellationToken ct) =>
{
    var deleted = await store.DeleteNotebookAsync(id, ct);
    return deleted ? Results.NoContent() : Results.NotFound();
});

// Documents & Async Ingestion Jobs
app.MapGet("/api/documents", async (Guid? notebookId, IDocumentStore store, CancellationToken ct) =>
{
    var docs = await store.ListAsync(notebookId, ct);
    return Results.Ok(docs.Select(d => new
    {
        d.Id,
        d.NotebookId,
        d.FileName,
        d.ContentType,
        d.FileSizeBytes,
        status = d.Status.ToString(),
        d.IsSelected,
        d.ChunkCount,
        d.ErrorMessage,
        d.CreatedAtUtc
    }));
});

app.MapPost("/api/documents", async (
    IFormFile file,
    Guid? notebookId,
    DocumentIngestionService ingestion,
    IDocumentStore store,
    IQuotaService quotaService,
    IOptions<IngestionOptions> ingestionOpts,
    CancellationToken ct) =>
{
    if (file.Length == 0)
        return Results.BadRequest(new { error = "Uploaded file is empty." });

    var quota = await quotaService.GetCurrentQuotaAsync(ct);
    var maxBytes = quota is not null && !quota.IsBypass ? quota.MaxFileSizeBytes : ingestionOpts.Value.MaxFileSizeBytes;
    if (file.Length > maxBytes)
        return Results.BadRequest(new { error = $"File exceeds max size limit ({maxBytes / (1024 * 1024)} MB).", code = "file_too_large" });

    if (quota is not null && !quota.IsBypass)
    {
        var docs = await store.ListAsync(null, ct);
        if (docs.Count >= quota.MaxDocuments)
            return Results.Json(new { error = $"Document limit ({quota.MaxDocuments}) reached.", code = "document_limit_exceeded" }, statusCode: 429);
    }

    var check = await quotaService.TryConsumeRequestAsync(ct);
    if (!check.Allowed)
        return MapQuotaFailure(check);

    await using var stream = file.OpenReadStream();
    var outcome = await ingestion.EnqueueAsync(
        stream,
        file.FileName,
        file.ContentType ?? "application/octet-stream",
        file.Length,
        ingestionOpts.Value.StagingPath,
        notebookId,
        ct);

    var d = outcome.Document;
    if (outcome.Deduplicated)
    {
        return Results.Ok(new
        {
            d.Id,
            d.NotebookId,
            d.FileName,
            d.IsSelected,
            d.ChunkCount,
            status = d.Status.ToString(),
            deduplicated = true,
            jobId = (Guid?)null
        });
    }

    return Results.Accepted($"/api/jobs/{outcome.Job!.Id}", new
    {
        d.Id,
        d.NotebookId,
        d.FileName,
        d.IsSelected,
        d.ChunkCount,
        status = outcome.Job.Status.ToString(),
        deduplicated = false,
        jobId = outcome.Job.Id
    });
}).DisableAntiforgery();

app.MapGet("/api/jobs/{id:guid}", async (Guid id, IDocumentStore store, CancellationToken ct) =>
{
    var job = await store.GetJobAsync(id, ct);
    if (job is null) return Results.NotFound();

    return Results.Ok(new
    {
        job.Id,
        job.DocumentId,
        job.NotebookId,
        job.FileName,
        status = job.Status.ToString(),
        job.Attempts,
        job.ErrorMessage,
        job.CreatedAtUtc,
        job.CompletedAtUtc
    });
});

app.MapPatch("/api/documents/{id:guid}/toggle", async (
    Guid id,
    bool isSelected,
    IDocumentStore store,
    CancellationToken ct) =>
{
    var updated = await store.SetSelectedAsync(id, isSelected, ct);
    return updated ? Results.Ok(new { id, isSelected }) : Results.NotFound();
});

app.MapDelete("/api/documents/{id:guid}", async (Guid id, IDocumentStore store, CancellationToken ct) =>
{
    var removed = await store.DeleteAsync(id, ct);
    return removed ? Results.NoContent() : Results.NotFound();
});

// Chunks & OCR Review / Re-embed
app.MapGet("/api/documents/{documentId:guid}/chunks", async (
    Guid documentId,
    IDocumentStore store,
    CancellationToken ct) =>
{
    var chunks = await store.ListChunksByDocumentAsync(documentId, ct);
    return Results.Ok(chunks.Select(c => new
    {
        c.Id,
        c.DocumentId,
        c.ChunkIndex,
        c.Content,
        c.SectionTitle,
        c.PageNumber,
        c.TokenEstimate,
        c.IsOcr,
        c.OcrConfidence,
        c.NeedsReview
    }));
});

app.MapPatch("/api/chunks/{chunkId:guid}", async (
    Guid chunkId,
    UpdateChunkRequest req,
    DocumentIngestionService ingestion,
    CancellationToken ct) =>
{
    try
    {
        var updated = await ingestion.ReindexChunkAsync(chunkId, req.Content, req.MarkReviewed, ct);
        if (updated is null) return Results.NotFound();

        return Results.Ok(new
        {
            updated.Id,
            updated.DocumentId,
            updated.ChunkIndex,
            updated.Content,
            updated.SectionTitle,
            updated.PageNumber,
            updated.TokenEstimate,
            updated.IsOcr,
            updated.OcrConfidence,
            updated.NeedsReview
        });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Grounded SSE Chat
app.MapPost("/api/chat/stream", async (
    ChatRequest request,
    RagChatService chatService,
    IQuotaService quotaService,
    IOptions<AiOptions> ai,
    HttpResponse response,
    CancellationToken ct) =>
{
    var check = await quotaService.TryConsumeRequestAsync(ct);
    if (!check.Allowed)
    {
        response.StatusCode = check.ErrorCode == "quota_exceeded" ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized;
        await response.WriteAsJsonAsync(new { error = "Quota or session limit reached.", code = check.ErrorCode, check.ResetAtUtc }, ct);
        return;
    }

    response.Headers.ContentType = "text/event-stream";
    response.Headers.CacheControl = "no-cache";
    response.Headers.Connection = "keep-alive";

    var provider = string.IsNullOrWhiteSpace(ai.Value.ApiKey) ? "Mock" : ai.Value.Provider;
    var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

    await foreach (var evt in chatService.StreamAnswerAsync(request, provider, ct))
    {
        var payload = JsonSerializer.Serialize(evt, jsonOptions);
        await response.WriteAsync($"data: {payload}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
});

// Persistent Chat Sessions
app.MapGet("/api/notebooks/{notebookId:guid}/sessions", async (
    Guid notebookId,
    IDocumentStore store,
    CancellationToken ct) =>
{
    var sessions = await store.ListChatSessionsAsync(notebookId, ct);
    return Results.Ok(sessions);
});

app.MapGet("/api/sessions/{sessionId:guid}/messages", async (
    Guid sessionId,
    IDocumentStore store,
    CancellationToken ct) =>
{
    var session = await store.GetChatSessionAsync(sessionId, ct);
    if (session is null) return Results.NotFound();

    var msgs = await store.ListChatMessagesAsync(sessionId, ct);
    var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    return Results.Ok(msgs.Select(m => new
    {
        m.Id,
        m.SessionId,
        m.Role,
        m.Content,
        citations = string.IsNullOrWhiteSpace(m.CitationsJson)
            ? null
            : JsonSerializer.Deserialize<IReadOnlyList<Citation>>(m.CitationsJson, jsonOpts),
        metrics = string.IsNullOrWhiteSpace(m.MetricsJson)
            ? null
            : JsonSerializer.Deserialize<RetrievalMetrics>(m.MetricsJson, jsonOpts),
        m.CreatedAtUtc
    }));
});

app.MapDelete("/api/sessions/{sessionId:guid}", async (
    Guid sessionId,
    IDocumentStore store,
    CancellationToken ct) =>
{
    var deleted = await store.DeleteChatSessionAsync(sessionId, ct);
    return deleted ? Results.NoContent() : Results.NotFound();
});

// Studio Artifacts & Audio Overview
app.MapGet("/api/notebooks/{notebookId:guid}/studio", async (
    Guid notebookId,
    IDocumentStore store,
    CancellationToken ct) =>
{
    var artifacts = await store.ListArtifactsAsync(notebookId, ct);
    return Results.Ok(artifacts.Select(a => new
    {
        a.Id,
        a.NotebookId,
        type = a.Type.ToString(),
        a.Title,
        a.Content,
        a.CreatedAtUtc
    }));
});

app.MapPost("/api/notebooks/{notebookId:guid}/studio", async (
    Guid notebookId,
    StudioGenerateRequest request,
    StudioService studio,
    IQuotaService quotaService,
    CancellationToken ct) =>
{
    var check = await quotaService.TryConsumeRequestAsync(ct);
    if (!check.Allowed) return MapQuotaFailure(check);

    try
    {
        var artifact = await studio.GenerateArtifactAsync(notebookId, request, ct);
        return Results.Ok(new
        {
            artifact.Id,
            artifact.NotebookId,
            type = artifact.Type.ToString(),
            artifact.Title,
            artifact.Content,
            artifact.CreatedAtUtc
        });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/notebooks/{notebookId:guid}/audio-overview", async (
    Guid notebookId,
    IReadOnlyList<Guid>? documentIds,
    StudioService studio,
    IQuotaService quotaService,
    CancellationToken ct) =>
{
    var check = await quotaService.TryConsumeRequestAsync(ct);
    if (!check.Allowed) return MapQuotaFailure(check);

    try
    {
        var result = await studio.GenerateAudioOverviewAsync(notebookId, documentIds, ct);
        return Results.Ok(result);
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/audio/{id:guid}.mp3", (Guid id, StudioService studio) =>
{
    var bytes = studio.GetAudioBytes(id);
    return bytes is null ? Results.NotFound() : Results.File(bytes, "audio/mpeg");
});

// Notes & Pin-to-Source
app.MapGet("/api/notebooks/{notebookId:guid}/notes", async (
    Guid notebookId,
    IDocumentStore store,
    CancellationToken ct) =>
{
    var notes = await store.ListNotesAsync(notebookId, ct);
    return Results.Ok(notes);
});

app.MapPost("/api/notebooks/{notebookId:guid}/notes", async (
    Guid notebookId,
    CreateNoteRequest request,
    IDocumentStore store,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Content))
        return Results.BadRequest(new { error = "Note content cannot be empty." });

    var note = new Note
    {
        NotebookId = notebookId,
        Title = string.IsNullOrWhiteSpace(request.Title) ? "Saved Note" : request.Title.Trim(),
        Content = request.Content.Trim()
    };
    await store.SaveNoteAsync(note, ct);
    return Results.Created($"/api/notebooks/{notebookId}/notes/{note.Id}", note);
});

app.MapPost("/api/notes/{noteId:guid}/pin", async (
    Guid noteId,
    IDocumentStore store,
    DocumentIngestionService ingestion,
    CancellationToken ct) =>
{
    var note = await store.GetNoteAsync(noteId, ct);
    if (note is null) return Results.NotFound();

    if (note.IsPinnedAsSource && note.SourceDocumentId.HasValue)
        return Results.Ok(new { note, alreadyPinned = true });

    var markdown = $"# {note.Title}\n\n{note.Content}";
    var bytes = Encoding.UTF8.GetBytes(markdown);
    await using var stream = new MemoryStream(bytes);
    var fileName = $"note-{note.Id.ToString()[..8]}.md";

    var outcome = await ingestion.IngestAsync(stream, fileName, "text/markdown", bytes.Length, note.NotebookId, ct);
    note.IsPinnedAsSource = true;
    note.SourceDocumentId = outcome.Document.Id;
    await store.SaveNoteAsync(note, ct);

    return Results.Ok(new { note, documentId = outcome.Document.Id, alreadyPinned = false });
});

app.MapDelete("/api/notes/{noteId:guid}", async (Guid noteId, IDocumentStore store, CancellationToken ct) =>
{
    var removed = await store.DeleteNoteAsync(noteId, ct);
    return removed ? Results.NoContent() : Results.NotFound();
});

// Demo Seed & Evaluation
app.MapPost("/api/demo/seed", async (
    Guid? notebookId,
    DocumentIngestionService ingestion,
    IDocumentStore store,
    IWebHostEnvironment env,
    CancellationToken ct) =>
{
    var targetNotebookId = notebookId ?? (await store.EnsureDefaultNotebookAsync(ct)).Id;
    var sampleDir = Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "..", "docs", "sample-docs"));
    if (!Directory.Exists(sampleDir))
        return Results.NotFound(new { error = $"Sample directory not found at {sampleDir}" });

    var seeded = new List<object>();
    foreach (var path in Directory.GetFiles(sampleDir, "*.md"))
    {
        await using var fs = File.OpenRead(path);
        var outcome = await ingestion.IngestAsync(fs, Path.GetFileName(path), "text/markdown", fs.Length, targetNotebookId, ct);
        seeded.Add(new { outcome.Document.Id, outcome.Document.FileName, outcome.Document.ChunkCount, outcome.Deduplicated });
    }

    return Results.Ok(new { notebookId = targetNotebookId, seeded });
});

app.MapGet("/api/eval/runs", async (IDocumentStore store, CancellationToken ct) =>
{
    var runs = await store.ListEvalRunsAsync(20, ct);
    var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    return Results.Ok(runs.Select(r => new
    {
        r.Id,
        r.Provider,
        r.RerankEnabled,
        r.TopK,
        r.RecallAtK,
        r.MeanReciprocalRank,
        r.AvgRetrievalMs,
        report = JsonSerializer.Deserialize<EvalReport>(r.ReportJson, jsonOpts),
        r.CreatedAtUtc
    }));
});

app.MapPost("/api/eval/run", async (
    RetrievalEvaluator evaluator,
    IDocumentStore store,
    IReranker reranker,
    IOptions<AiOptions> ai,
    IReadOnlyList<EvalQuery>? queries,
    CancellationToken ct) =>
{
    var evalSet = queries is { Count: > 0 }
        ? queries
        : [
            new EvalQuery("What is the remote work and core collaboration hours policy?", "engineering-handbook.md", ["10:00", "15:00"]),
            new EvalQuery("How are production incidents escalated and what is the P1 SLA?", "incident-runbook.md", ["15 minutes", "P1"]),
            new EvalQuery("What database and vector index does DocMind use?", "engineering-handbook.md", ["pgvector", "HNSW"])
        ];

    var report = await evaluator.EvaluateAsync(evalSet, topK: 5, ct);
    var provider = string.IsNullOrWhiteSpace(ai.Value.ApiKey) ? "Mock" : ai.Value.Provider;
    var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    await store.SaveEvalRunAsync(new EvalRun
    {
        Provider = provider,
        RerankEnabled = reranker.IsEnabled,
        TopK = report.TopK,
        RecallAtK = report.RecallAtK,
        MeanReciprocalRank = report.MeanReciprocalRank,
        AvgRetrievalMs = report.AvgRetrievalMs,
        ReportJson = JsonSerializer.Serialize(report, jsonOpts)
    }, ct);

    return Results.Ok(report);
});

app.Run();

static IResult MapQuotaFailure(QuotaCheckResult check)
{
    var status = check.ErrorCode == "quota_exceeded"
        ? StatusCodes.Status429TooManyRequests
        : StatusCodes.Status401Unauthorized;
    return Results.Json(new
    {
        error = check.ErrorCode switch
        {
            "quota_exceeded" => "Daily request quota exceeded.",
            "account_expired" => "Recruiter account has expired.",
            _ => "Recruiter account is revoked or invalid."
        },
        code = check.ErrorCode,
        resetAtUtc = check.ResetAtUtc,
        expiresAtUtc = check.ExpiresAtUtc
    }, statusCode: status);
}

public partial class Program;
