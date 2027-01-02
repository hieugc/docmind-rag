namespace DocMind.Application.Abstractions;

public sealed record FeedbackSample(
    Guid Id, Guid MessageId, Guid SessionId, Guid NotebookId,
    string Vote, string? Comment, DateTimeOffset UpdatedAtUtc, string? Query);

public sealed record MessageFeedback(Guid Id, string Vote, string? Comment, DateTimeOffset UpdatedAtUtc);

public interface IChatFeedbackStore
{
    Task<Guid?> SaveVoteAsync(Guid messageId, bool positive, string? comment, DateTimeOffset now, CancellationToken ct);
    Task<IReadOnlyList<FeedbackSample>> ListFeedbackAsync(Guid[]? selected, int limit, CancellationToken ct,
        Guid? notebookId = null, bool? positive = null);
    Task<IReadOnlyList<FeedbackSample>> ListAdminFeedbackAsync(
        Guid? tenantId, Guid? notebookId, bool? positive, int limit, CancellationToken ct)
        => ListFeedbackAsync(null, limit, ct, notebookId, positive);
    Task<IReadOnlyDictionary<Guid, MessageFeedback>> ListMessageFeedbackAsync(
        IReadOnlyCollection<Guid> messageIds, CancellationToken ct);
    Task<bool> HasSourcesAsync(Guid notebookId, string[] files, CancellationToken ct);
}
