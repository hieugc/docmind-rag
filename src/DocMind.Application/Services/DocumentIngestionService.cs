using System.Security.Cryptography;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed class DocumentIngestionService(
    IEnumerable<IDocumentParser> parsers,
    ITextChunker chunker,
    IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
    IDocumentStore store)
{
    public async Task<IngestionOutcome> IngestAsync(
        Stream content,
        string fileName,
        string contentType,
        long fileSizeBytes,
        Guid? notebookId = null,
        CancellationToken ct = default)
    {
        var parser = parsers.FirstOrDefault(p => p.CanParse(fileName, contentType))
            ?? throw new NotSupportedException(
                $"Unsupported file format: {fileName} ({contentType}). Supported: .pdf, .docx, .xlsx, .csv, .md, .txt");

        var targetNotebookId = notebookId ?? (await store.EnsureDefaultNotebookAsync(ct)).Id;

        await using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        buffer.Position = 0;

        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(buffer, ct));
        var existing = await store.FindByHashAsync(hash, targetNotebookId, ct);
        if (existing is not null)
        {
            return new IngestionOutcome(existing, Deduplicated: true);
        }

        buffer.Position = 0;
        var segments = await parser.ParseAsync(buffer, fileName, ct);
        var drafts = chunker.Chunk(segments);

        if (drafts.Count == 0)
        {
            throw new InvalidOperationException($"No extractable text found in '{fileName}'.");
        }

        var embeddings = await embeddingGenerator.GenerateAsync(
            drafts.Select(d => d.Content),
            cancellationToken: ct);

        var doc = new KnowledgeDocument
        {
            NotebookId = targetNotebookId,
            FileName = fileName,
            ContentType = contentType,
            ContentHash = hash,
            FileSizeBytes = fileSizeBytes,
            Status = DocumentStatus.Indexed,
            IsSelected = true,
            ChunkCount = drafts.Count
        };

        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id,
                ChunkIndex = draft.Index,
                Content = draft.Content,
                SectionTitle = draft.SectionTitle,
                PageNumber = draft.PageNumber,
                TokenEstimate = draft.TokenEstimate,
                Embedding = embeddings[i].Vector.ToArray()
            });
        }

        await store.SaveAsync(doc, ct);
        return new IngestionOutcome(doc, Deduplicated: false);
    }
}

public sealed record IngestionOutcome(KnowledgeDocument Document, bool Deduplicated);
