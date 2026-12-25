# DocMind RAG — Canonical Business Specification (Immutable Baseline)

> **Change Policy (Non-Negotiable):** This document defines the canonical business rules and product invariants of DocMind RAG. **Do NOT modify this file during routine bugfixes, refactors, or incremental updates.** Only update it when the user explicitly instructs a new versioned system upgrade (for example, a major v3.x/v4.0 business change). Verification results and per-task changes belong in [docs/walkthrough.md](walkthrough.md). Historical v2.x/v3.0 architecture details remain in [docs/SPEC.md](SPEC.md).

---

## 1. Core Product & Business Invariants (v3.1)

1. **Single Production PDF Pipeline:**
   - DocMind RAG uses **one** production PDF ingestion pipeline: **Layout-Decoupled Vision Pipeline** (`PopplerPdfRenderer` -> `OnnxDocLayoutDetector` -> `XyCutReadingOrder` -> `LayoutDecoupledPdfParser` + batched `VisionLlmOcrService` -> `MarkdownAwareTextChunker`).
   - Multi-mode production switches (`HybridPdfPig`, `FullPageVision`, `LayoutSidecar`, `Adaptive`, `AdaptiveLayout`) are retired from production DI.
2. **Strict Fail-Fast (Zero Silent Fallback):**
   - If a real Vision AI provider (`OpenAI` / `Gemini` / `Ollama`), the `doclayout_yolo.onnx` layout model, or the `pdftoppm` renderer is missing or misconfigured in non-test environments:
     - `/health/ready` returns HTTP `503` with `code: "OCR_ENGINE_UNAVAILABLE"`.
     - PDF upload (`POST /api/documents` / `POST /api/notebooks/{id}/documents`) rejects immediately with HTTP `503` (`OCR_ENGINE_UNAVAILABLE`).
   - Production must **never** silently fall back to PdfPig embedded text or `MockOcrService`. `Mock` is permitted only via explicit automated test overrides.
3. **Preserved Core Capabilities (v3.0 Baseline):**
   - Tenant isolation across all queries, storage, and caches (`TenantId` global query filters).
   - PostgreSQL `FOR UPDATE SKIP LOCKED` durable ingestion, versioned documents, and `OcrIngestionScope` file/daily quotas.
   - `DocumentTreeBuilder` (`ltree`), `DocumentTreeSummaryService`, `HybridRrf` (`pgvector` + `unaccent` GIN), deterministic spreadsheet aggregation, XML XPath provenance, and `PromptRegistry`.

## 2. Granular OCR Caching, Chunking & Provenance Contracts

- **Layout Filtering & Reading Order:**
  - `OnnxDocLayoutDetector` discards noise classes (`abandon`, `header`, `footer`) before OCR.
  - `XyCutReadingOrder` orders multi-column pages deterministically and attaches `figure_caption` / `table_caption` to their nearest `figure` / `table`.
- **Granular Cache & Bounded Batching:**
  - `OcrCacheEntry` keys region OCR results by `SHA-256` of `ocr.vision:{version}:{hash}:{mimeType}:{regionType}:{cropped_png_bytes}` (bound to tenant, provider, and model).
  - Uncached regions on a page are batched up to `MaxRegionsPerBatch = 6` per Vision OCR call, and page processing is bounded by `MaxOcrParallelism` (default `3`), preserving strict `1..N` page order.
- **Provenance & Structure-Aware Chunking:**
  - Every `ParsedSegment` and persisted `DocumentChunk` retains accurate `DocumentSourceMeta` (`Page`, PDF-point `Bbox`, `FigureIndex`, `FigureUrl`, `ExtractionMethod`, `RegionType`).
  - `MarkdownAwareTextChunker` keeps `$$...$$` display math, fenced code blocks, and short tables intact; oversized tables split on row boundaries with repeated headers, and EN/VI/CJK sentence boundaries are respected.

## 3. Versioned Upgrade Roadmap (Target Contracts)

- **v3.1 Phase 1 (Implemented):** Single fail-fast `LayoutDecoupledPdfParser`, `PopplerPdfRenderer`, `OnnxDocLayoutDetector`, `XyCutReadingOrder`, `MarkdownAwareTextChunker`, and HTTP `503` readiness/upload guards.
- **v3.1 Phase 2 (Target):** Full-Context Fast Path (`FullContextMaxTokens = 40000`) for scoped sources within token budget; `HttpCrossEncoderReranker` replacing `LlmReranker` as default above threshold with timeout fallback; contextual embedding prefixes.
- **v3.1 Phase 3 (Target):** Per-region-type prompt registry migration (`ocr.vision.text`, `ocr.vision.table`, `ocr.vision.formula`, `ocr.vision.figure`), CJK FTS (`pg_trgm`) support in `PostgresDocumentStore`, live per-page ingestion progress (`ProcessedPages`, `TotalPages`, `LayoutStatsJson`), and frontend fail-fast/progress UI.
