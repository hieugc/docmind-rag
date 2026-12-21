using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Abstractions;

public interface IDocumentParser
{
    bool CanParse(string fileName, string contentType);
    Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default);
}

public sealed record ParsedSegment(string Text, int? PageNumber, string? SectionTitle);

public interface ITextChunker
{
    IReadOnlyList<ChunkDraft> Chunk(IReadOnlyList<ParsedSegment> segments, int maxChars = 800, int overlapChars = 150);
}

public sealed record ChunkDraft(int Index, string Content, int? PageNumber, string? SectionTitle, int TokenEstimate);

public interface IAudioSpeechSynthesizer
{
    bool IsEnabled { get; }
    Task<byte[]?> SynthesizeDialogueAsync(IReadOnlyList<AudioDialogueTurn> script, CancellationToken ct = default);
}

public interface IDocumentStore
{
    Task<Notebook> EnsureDefaultNotebookAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Notebook>> ListNotebooksAsync(CancellationToken ct = default);
    Task<Notebook?> GetNotebookAsync(Guid id, CancellationToken ct = default);
    Task SaveNotebookAsync(Notebook notebook, CancellationToken ct = default);
    Task<bool> DeleteNotebookAsync(Guid id, CancellationToken ct = default);

    Task<KnowledgeDocument?> FindByHashAsync(string contentHash, Guid notebookId, CancellationToken ct = default);
    Task<KnowledgeDocument?> GetAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<KnowledgeDocument>> ListAsync(Guid? notebookId = null, CancellationToken ct = default);
    Task SaveAsync(KnowledgeDocument document, CancellationToken ct = default);
    Task<bool> SetSelectedAsync(Guid id, bool isSelected, CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<DocumentChunk>> GetChunksByNotebookAsync(
        Guid notebookId,
        IReadOnlyList<Guid>? documentIds = null,
        int limit = 24,
        CancellationToken ct = default);

    Task<IReadOnlyList<StudioArtifact>> ListArtifactsAsync(Guid notebookId, CancellationToken ct = default);
    Task SaveArtifactAsync(StudioArtifact artifact, CancellationToken ct = default);

    Task<IReadOnlyList<Note>> ListNotesAsync(Guid notebookId, CancellationToken ct = default);
    Task<Note?> GetNoteAsync(Guid noteId, CancellationToken ct = default);
    Task SaveNoteAsync(Note note, CancellationToken ct = default);
    Task<bool> DeleteNoteAsync(Guid noteId, CancellationToken ct = default);

    Task<IReadOnlyList<RetrievalResult>> HybridSearchAsync(
        string query,
        float[] queryEmbedding,
        int topK,
        Guid? documentIdFilter = null,
        Guid? notebookId = null,
        IReadOnlyList<Guid>? documentIds = null,
        CancellationToken ct = default);
}
