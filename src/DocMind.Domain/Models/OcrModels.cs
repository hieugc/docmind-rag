namespace DocMind.Domain.Models;

/// <summary>
/// Raw image bytes and MIME type extracted from a scanned document page for OCR or Re-OCR.
/// </summary>
public sealed record OcrPageImageData(byte[] Bytes, string MimeType, DocumentSourceMeta? SourceMeta = null);

/// <summary>
/// Summary of a stored OCR-able document page.
/// </summary>
public sealed record OcrPageInfo(int PageNumber, int ImageCount, bool NeedsReview);

/// <summary>
/// Result returned when a single page is re-OCR'd and its chunks are re-embedded.
/// </summary>
public sealed record ReOcrPageResult(
    Guid DocumentId,
    int PageNumber,
    double Confidence,
    bool NeedsReview,
    IReadOnlyList<Entities.DocumentChunk> UpdatedChunks);
