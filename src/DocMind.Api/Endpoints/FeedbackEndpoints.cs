using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;

namespace DocMind.Api.Endpoints;

internal static class FeedbackEndpoints
{
    internal sealed record VoteRequest(string? Vote, string? Comment = null);
    internal sealed record ReviewedCase(Guid FeedbackId, string? ExpectedSourceFile, string[]? ExpectedKeywords = null);

    internal static void MapFeedbackEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPut("/api/chat/messages/{messageId:guid}/feedback", async (
            Guid messageId, VoteRequest request, IChatFeedbackStore feedback, TimeProvider clock, CancellationToken ct) =>
        {
            if (request.Vote is not ("up" or "down") || request.Comment is { Length: > 2000 }
                || request.Comment?.Contains('\0') == true)
                return Results.BadRequest(new { error = "Choose up or down and use at most 2000 characters." });
            var comment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment.Trim();
            var id = await feedback.SaveVoteAsync(messageId, request.Vote == "up", comment, clock.GetUtcNow(), ct);
            return id.HasValue ? Results.Ok(new { id }) : Results.NotFound();
        }).RequireRateLimiting("rag-api");

        app.MapGet("/api/chat/feedback", async (IChatFeedbackStore feedback, CancellationToken ct,
            Guid? notebookId = null, string? vote = null, int limit = 50) =>
        {
            var normalizedVote = vote?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(normalizedVote) && normalizedVote is not ("up" or "down"))
                return Results.BadRequest(new { error = "Choose up or down." });
            bool? positive = normalizedVote switch { "up" => true, "down" => false, _ => null };
            return Results.Ok(await feedback.ListFeedbackAsync(null, limit, ct, notebookId, positive));
        }).RequireRateLimiting("rag-api");

        app.MapGet("/api/admin/feedback", async (IChatFeedbackStore feedback, CancellationToken ct,
            Guid? tenantId = null, Guid? notebookId = null, string? vote = null, int limit = 50) =>
        {
            var normalizedVote = vote?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(normalizedVote) && normalizedVote is not ("up" or "down"))
                return Results.BadRequest(new { error = "Choose up or down." });
            bool? positive = normalizedVote switch { "up" => true, "down" => false, _ => null };
            return Results.Ok(await feedback.ListAdminFeedbackAsync(tenantId, notebookId, positive, limit, ct));
        }).RequireRateLimiting("rag-api");

        app.MapPost("/api/eval/feedback/run", RunReviewedAsync).RequireRateLimiting("rag-api");
    }

    private static async Task<IResult> RunReviewedAsync(
        ReviewedCase[] cases, IChatFeedbackStore feedback, RetrievalEvaluator evaluator,
        IDocumentStore store, IReranker reranker, IQuotaService quotaService, AiModelRouter router,
        EvalExecutionGate evalGate,
        CancellationToken ct, EvaluationPipeline pipeline = EvaluationPipeline.Default, int topK = 5)
    {
        if (cases.Length is 0 or > 25 || cases.Any(c => c is null))
            return Results.BadRequest(new { error = "Select 1 to 25 reviewed cases with an expected source file." });
        var normalized = cases.Select(c => c with { ExpectedSourceFile = c.ExpectedSourceFile?.Trim() }).ToArray();
        if (normalized.Any(c => c.FeedbackId == Guid.Empty
            || string.IsNullOrWhiteSpace(c.ExpectedSourceFile) || c.ExpectedSourceFile.Length > 512
            || c.ExpectedSourceFile.Contains('\0') || c.ExpectedKeywords is { Length: > 20 }
            || c.ExpectedKeywords?.Any(k => string.IsNullOrWhiteSpace(k) || k.Length > 200) == true))
            return Results.BadRequest(new { error = "Select 1 to 25 reviewed cases with an expected source file." });

        var ids = normalized.Select(c => c.FeedbackId).ToArray();
        if (ids.Distinct().Count() != ids.Length)
            return Results.BadRequest(new { error = "Select each feedback item once." });
        var samples = (await feedback.ListFeedbackAsync(ids, ids.Length, ct)).ToDictionary(s => s.Id);
        if (samples.Count != ids.Length) return Results.NotFound();
        var book = samples[ids[0]].NotebookId;
        if (samples.Values.Any(s => s.NotebookId != book || string.IsNullOrWhiteSpace(s.Query)))
            return Results.BadRequest(new { error = "Choose linked questions from one notebook." });
        if (!await feedback.HasSourcesAsync(book, normalized.Select(c => c.ExpectedSourceFile!).ToArray(), ct))
            return Results.BadRequest(new { error = "Expected sources must be indexed in the original notebook." });

        var queries = normalized.Select(c => new EvalQuery(samples[c.FeedbackId].Query!,
            c.ExpectedSourceFile!, c.ExpectedKeywords ?? [])).ToArray();
        return await ChatAndEvalEndpoints.RunEvaluationAsync(evaluator, store, reranker, quotaService, router,
            evalGate, queries, ct, pipeline, book, topK, persist: true, feedbackIds: ids);
    }
}
