# DocMind RAG — Software Specification

> **Document Scope:**
> - **Part 1 — Current Shipped Architecture (v2.x Baseline):** Implemented in the repository (`DocMind.Domain`, `DocMind.Application`, `DocMind.Infrastructure`, `DocMind.Api`, `web/`).
> - **Part 2 — v3.0 Target Design:** Proposed architecture to evolve DocMind RAG into a hierarchical, multi-format, NotebookLM-style knowledge platform across 4 engineering pillars and 3 delivery phases.

---

## Part 1 — Current Shipped Architecture (v2.x Baseline)

### 1.1 Solution Structure & Layering
- **`DocMind.Domain`**: Entities (`Notebook`, `KnowledgeDocument`, `DocumentChunk`, `IngestionJob`, `ProvisionedAccount`, `StudioArtifact`, `Note`, `ChatSession`, `StoredChatMessage`, `EvalRun`, `OcrCacheEntry`) and contracts (`RetrievalResult`, `Citation`, `ChatRequest`, `RetrievalMetrics`, `ChatStreamEvent`, `EvalReport`, `OcrPageImageData`, `ReOcrPageResult`).
- **`DocMind.Application`**: Abstractions (`IDocumentParser`, `ITextChunker`, `IOcrService`, `ICacheableOcrService`, `IOcrCacheStore`, `IOcrPageStorage`, `IPageChunkStore`, `IDocumentStore`, `IReranker`, `ITenantContext`, `IQuotaService`, `IAudioSpeechSynthesizer`) and services (`DocumentIngestionService`, `RecursiveTextChunker`, `ReciprocalRankFusion`, `RagChatService`, `StudioService`, `RetrievalEvaluator`, `OcrIngestionScope`).
- **`DocMind.Infrastructure`**:
  - Persistence: `DocMindDbContext` (EF Core `MigrateAsync()`, PostgreSQL 17 + `pgvector` + GIN `tsvector`), `PostgresDocumentStore`, and `InMemoryDocumentStore`.
  - Parsers: `PdfDocumentParser` (`UglyToad.PdfPig`), `ImageDocumentParser`, `DocxDocumentParser` (`DocumentFormat.OpenXml`), `SpreadsheetDocumentParser`, `MarkdownAndTextParser`.
  - AI & OCR: `Microsoft.Extensions.AI` (`OpenAI`, `Gemini` via OpenAI-compatible endpoint, `Ollama`, `Mock`), `VisionLlmOcrService` (with SHA-256 `OcrCacheEntry` lookup), `MockOcrService`, `FileSystemOcrPageStorage`, `LlmReranker` / `NoOpReranker`, `OpenAiAudioSynthesizer`.
  - Background & Auth: `IngestionBackgroundService` (`Channel<Guid>` + staging recovery), `AuthTokenService`, `DbQuotaService`.
- **`DocMind.Api`**: ASP.NET Core 10 Minimal APIs, `RateLimiter`, tenant/auth middleware, SSE streaming, OpenAPI + Scalar.
- **`web/`**: Next.js 16 (TypeScript + Tailwind CSS) with Chat (`/`), Management Console (`/manage` with 4 tabs: `Notebooks & OCR`, `Notes`, `Recruiter Accounts`, `Evaluation`), and Invite Gate (`/invite`).

```mermaid
flowchart LR
    UI["Next.js 16 UI<br/>Chat (/) | Manage (/manage) | Invite (/invite)"] -->|REST + SSE + HttpOnly Cookie| API["DocMind.Api (.NET 10 Minimal APIs)"]
    API --> AUTH["Auth & Quota Middleware<br/>(DemoBypass | Enforced)"]
    AUTH --> APP["DocMind.Application<br/>Ingestion | RagChat | Studio | Eval"]
    APP --> BG["IngestionBackgroundService<br/>(Channel&lt;Guid&gt; + Staging)"]
    APP --> AI["Microsoft.Extensions.AI<br/>(OpenAI / Gemini / Ollama / Mock)"]
    BG --> INFRA["DocMind.Infrastructure"]
    APP --> INFRA
    INFRA --> DB[("PostgreSQL 17 + pgvector + GIN FTS<br/>(or InMemoryDocumentStore)")]
    INFRA --> FS["FileSystemOcrPageStorage<br/>(Per-Page Scanned Images)"]
```

### 1.2 Shipped Ingestion, OCR Cache & Re-OCR Pipeline
| Format | Parser | Current Extraction & Chunking Strategy |
|---|---|---|
| `.pdf` | `PdfDocumentParser` | Per-page check: `>= 40` non-whitespace chars extracts `page.Text`; `< 40` chars extracts `page.GetImages()` and calls `IOcrService` |
| `.png`, `.jpg`, `.jpeg`, `.webp` | `ImageDocumentParser` | Sends image bytes to `IOcrService` (`PageNumber = 1`) |
| `.docx` | `DocxDocumentParser` | Heading-aware sections (`Heading1`–`Heading3`) + Word tables as Markdown |
| `.xlsx`, `.csv` | `SpreadsheetDocumentParser` | Batched Markdown tables (20 rows/segment) with repeated headers & `Sheet` metadata |
| `.md`, `.txt` | `MarkdownAndTextParser` | Heading-aware sections (`SectionTitle`) |

- **Chunking & Deduplication:** `RecursiveTextChunker` (`maxChars = 800`, `overlapChars = 150`); document-level SHA-256 `ContentHash` scoped by `(TenantId, NotebookId)`.
- **Per-Page OCR Cache:** `VisionLlmOcrService` hashes each image (`SHA-256`) and caches results in `ocr_cache_entries` keyed by `(ImageHash, Provider, Model)`.
- **Per-Page Re-OCR:** Scanned page images are persisted under `OcrStorage:PageStorePath` (`{documentId}/page-{pageNumber}/`). `POST /api/documents/{id}/pages/{pageNumber}/re-ocr` bypasses OCR cache, re-runs Vision OCR, re-chunks and re-embeds only that page via `IPageChunkStore.ReplacePageChunksAsync`, and updates `NeedsReview`.

### 1.3 Shipped Retrieval, Multi-Tenancy, Chat & Eval
- **Hybrid Retrieval + Rerank:** `pgvector` cosine similarity + PostgreSQL `tsvector` GIN full-text search fused with RRF (`k = 60`), followed by timeout-bounded `IReranker` (`LlmReranker` / `NoOpReranker`).
- **Multi-Tenancy & Quotas:** `TenantId` enforced via EF Core Global Query Filters; `ProvisionedAccount` supports invite tokens, TTL, and atomic daily request quotas (`429` / `401`).
- **Persistent Chat:** `ChatSession` + `StoredChatMessage` with `2000`-token history truncation and immutable `CitationsJson` snapshots.
- **Observability & Eval:** OpenTelemetry `ActivitySource`/`Meter` (`DocMind.Rag`) and `EvalRun` tracking `Recall@K`, `MeanReciprocalRank`, and `AvgRetrievalMs`.

### 1.4 Shipped HTTP & SSE API Surface
- **Auth & Admin:** `POST /api/admin/accounts`, `GET /api/admin/accounts`, `POST /api/admin/accounts/{id}/revoke`, `POST /api/auth/redeem`, `GET /api/auth/me`
- **Notebooks & Documents:** `GET/POST/DELETE /api/notebooks`, `GET/POST /api/documents`, `GET /api/jobs/{id}`, `PATCH /api/documents/{id}/toggle`, `DELETE /api/documents/{id}`
- **Chunks & Per-Page Re-OCR:** `GET /api/documents/{id}/chunks`, `PATCH /api/chunks/{chunkId}`, `GET /api/documents/{id}/ocr-pages`, `POST /api/documents/{id}/pages/{pageNumber}/re-ocr`
- **Chat, Studio, Notes & Eval:** `POST /api/chat/stream`, `GET /api/notebooks/{id}/sessions`, `GET/DELETE /api/sessions/{id}`, `GET/POST /api/notebooks/{id}/studio`, `POST /api/notebooks/{id}/audio-overview`, `GET /api/audio/{id}.mp3`, `GET/POST /api/notebooks/{id}/notes`, `POST /api/notes/{id}/pin`, `DELETE /api/notes/{id}`, `POST /api/demo/seed`, `POST/GET /api/eval/run(s)`

---

## Part 2 — v3.0 Target Design (Hierarchical Multi-Format NotebookLM Platform)

### 2.1 Pillar 1: Hierarchical Knowledge Tree & Bottom-Up Retrieval

#### Problem
`RecursiveTextChunker` currently produces flat `800`-char chunks, losing `Notebook → File → Chapter/Section/Sheet/XML-Node → Table/Figure/Paragraph` hierarchy and failing on global/cross-document questions (e.g., *"Summarize Chapter 3"* or *"Compare all files in this notebook"*).

#### Data Model (`document_nodes`)
Introduce a hierarchical tree table alongside `document_chunks` using PostgreSQL `ltree` + self-referencing `ParentId`:
- **`DocumentNode` (`document_nodes`):**
  - `Id` (`Guid`, PK), `TenantId` (`Guid`), `NotebookId` (`Guid`), `DocumentId` (`Guid`, FK)
  - `ParentId` (`Guid?`, FK self-reference)
  - `Path` (`ltree`, e.g., `doc_<shortid>.sec_1.sub_2` — indexed with GiST for subtree filtering `<@`)
  - `NodeType` (`Document` | `Chapter` | `Section` | `Sheet` | `XmlElement` | `Table` | `Figure` | `Paragraph`)
  - `Title` (`string`, e.g., heading text, sheet name, or XML tag)
  - `Depth` (`int`), `OrderIndex` (`int`)
  - `SummaryText` (`string?`), `SummaryEmbedding` (`vector?`) — generated bottom-up (leaf chunks → section summary → document summary). When a page is updated via **Per-Page Re-OCR**, mark all ancestor nodes covering that page stale (`SummaryText = null`, `SummaryEmbedding = null`) and enqueue a background bottom-up summary recomputation for those ancestors.
  - `SourceMetaJson` (`jsonb?`) — `{ page, bbox, sheet, rowStart, rowEnd, xpath }`
- **`DocumentChunk` Extension:** Add `NodeId` (`Guid?`, FK → `document_nodes.Id`) and `SourceMetaJson` (`jsonb?`).
- **Legacy documents:** Chunks with `NodeId = null` remain searchable through the existing document and chunk retrieval path. The Tree Sources Explorer can show a synthetic root for a document that has no tree yet. A proposed `POST /api/documents/{id}/rebuild-tree` action would check tenant and notebook access and use the original file from durable storage to reconstruct the hierarchy. v2.x staging files are removed after ingestion, so a document whose original is unavailable may require re-upload for a full rebuild.
- **Embedding dimensions:** Keep `document_chunks.Embedding` and the proposed `document_nodes.SummaryEmbedding` at `vector(1536)` for PostgreSQL cosine search. Both indexed and query vectors must match that size. `Ai:EmbeddingDimensions` controls the mock generator in v2.x. For live providers, verify the model output through the configured adapter before using PostgreSQL. A different dimension requires a schema and re-embedding plan, or can be used locally with the InMemory store.

#### Retrieval Upgrades
1. **Parent-Child Expansion:** When RRF hits a child chunk, automatically fetch its ancestor node titles (`Path @> chunk.Node.Path`) and sibling/parent context window (capped by token budget) so the LLM sees full structural context.
2. **Scoped Subtree Filtering:** Accept `selectedNodeIds: Guid[]?` in `ChatRequest` and filter retrieval via `ltree` (`node.Path <@ selected_path`), enabling branch-level NotebookLM source selection.
3. **Global / Cross-Doc Routing:** Classify broad queries (*summarize*, *compare*, *overview*) and retrieve `Document` / `Chapter` `SummaryText` nodes instead of only `800`-char leaf chunks.

---

### 2.2 Pillar 2: Multi-Format Ingestion & Hybrid PDF Blind-Spot Fixes

#### 1. Hybrid PDF Page Fix (Text + Embedded Figures)
- **Current Gap:** `PdfDocumentParser` skips `page.GetImages()` whenever `nonWsCount >= 40`. Pages containing both prose and architecture diagrams/charts lose all visual information.
- **v3.0 Design:**
  - Always inspect `page.GetImages()` on every PDF page (filtering out tiny decorative/mask images below configurable `MinImageDimensionPx = 64` or `MinImageBytes = 2048`).
  - When both text layer and meaningful images exist on page `N`, produce **both** text segments and `Figure` OCR child nodes (`PageNumber = N`, `NodeType = Figure`), storing the extracted figure images in `IOcrPageStorage` / Object Storage for citation preview and Re-OCR.
  - **Complex Multi-Column / Merged-Table PDFs:** Add an optional `ILayoutPdfExtractor` adapter (e.g., sidecar **Docling** / **PaddleOCR-VL** HTTP service or full-page Vision fallback when `PdfDocumentParser` detects multi-column/table fragmentation) configurable via `Ingestion:PdfLayoutMode` (`HybridPdfPig` | `LayoutSidecar` | `FullPageVision`).

#### 2. `.xml` Parser (`XmlDocumentParser`)
- Parse using `System.Xml.Linq` (`XDocument`).
- Walk the XML element tree recursively, creating `DocumentNode` (`NodeType = XmlElement`) per meaningful branch/record with exact **XPath** (e.g., `/Invoice/Items/Item[3]`) stored in `SourceMetaJson`.
- Preserve attribute key-value pairs and leaf text; chunk oversized XML subtrees while retaining their parent XPath breadcrumb.

#### 3. Legacy `.doc` Parser (`LegacyDocParser`)
- `DocumentFormat.OpenXml` only supports `.docx`.
- Add `LegacyDocParser` supporting `.doc` (`application/msword`) via an external headless converter adapter (**LibreOffice `soffice --headless --convert-to docx`**) piped into `DocxDocumentParser`, or a pure-managed binary extractor fallback with clear error telemetry when LibreOffice is unavailable. Enforce strict process guardrails on `soffice`: a per-conversion timeout (e.g., `15s`), an isolated temporary working directory (cleaned up in `finally`), and a bounded concurrency semaphore (`MaxConcurrentDocConversions = 2`) to prevent runaway processes.
- Update `UploadValidator` to whitelist `.xml` and `.doc` magic bytes/extensions.

#### 4. Structured Query Path for Large `.xlsx` / `.csv`
- **Current Gap:** Markdown table chunks fail on aggregations (`SUM`, `COUNT`, `AVG`, `GROUP BY`, filtering across thousands of rows).
- **v3.0 Design:**
  - During `SpreadsheetDocumentParser` ingestion, profile each sheet's schema (`SheetName`, column names, inferred types) and persist structured rows (or DuckDB/PostgreSQL JSONB/dynamic table per sheet).
  - Add a **Table Query Tool** (`IStructuredTableQueryService`) invoked by `RagChatService` when the user asks analytical/aggregation questions over selected `.xlsx`/`.csv` sources, returning exact computed results + cited `sheet` and `rowRange` in `Citations`.

---

### 2.3 Pillar 3: NotebookLM-Style 3-Column UX & Source Traceability

#### 1. Durable Object Storage & `source_meta`
- Replace ephemeral `StagingPath`-only handling with an `IObjectStorage` abstraction (`LocalFileObjectStorage` for dev, `S3/MinIOObjectStorage` for production) storing original uploaded files (`.pdf`, `.xml`, `.docx`, `.xlsx`, images) and extracted page/figure images.
- Extend `Citation` and `DocumentChunk` with `SourceMeta`:
  ```json
  { "page": 4, "bbox": [72.0, 410.5, 520.0, 615.0], "sheet": null, "rowStart": null, "rowEnd": null, "xpath": null, "figureUrl": "/api/documents/{id}/assets/page-4-img-0.png" }
  ```
- Expose `GET /api/documents/{id}/content` (stream original file for PDF.js / XML / table viewer) and `GET /api/documents/{id}/tree` (returns `DocumentNode` hierarchy).

#### 2. 3-Column Workspace on `/` (`@stitch:` Design-to-Code)
Refactor `/` from 2-column to a collapsible **3-column NotebookLM layout**:
1. **Left Panel — Tree Sources Explorer:** Expandable `File → Chapter / Sheet / XML Branch` tree with checkboxes (`selectedDocumentIds` + `selectedNodeIds`) to scope RAG retrieval live.
2. **Center Panel — Multi-Turn Chat & Studio Actions:** Grounded streaming answers with clickable `[1]`, `[2]` citations, plus **"Pin to Note"** action on any assistant message.
3. **Right Panel — Interactive Source Viewer:** Opens automatically when clicking a citation `[1]`:
   - **PDF:** Renders page `N` (via `pdfjs-dist`) and highlights `bbox` / displays extracted OCR figure + inline **Re-OCR Page** button.
   - **Excel / CSV:** Jumps to `sheet` and highlights `rowStart`–`rowEnd`.
   - **XML:** Renders formatted XML tree scrolled to `xpath`.

#### 3. Bidirectional `Chat ↔ Note ↔ Source` Loop
- Move/expose Notes directly in the `/` workspace drawer (while keeping `/manage` for bulk admin):
  - **Chat → Note:** One-click save answer + citations to a `Note`.
  - **Note → Source:** Existing `POST /api/notes/{id}/pin` surfaced directly in the Sources panel so synthesized notes immediately become queryable `KnowledgeDocument`s.
  - **Tree-Driven Studio:** Generate `Summary`, `FAQ`, `StudyGuide`, and `Mindmap` scoped to selected tree branches (`selectedNodeIds`).

---

### 2.4 Pillar 4: Retrieval Quality & End-to-End Evals

#### 1. Multi-Turn Standalone Query Rewriting
- Before running hybrid retrieval in `RagChatService`, if `history` is non-empty, run a fast LLM rewrite step (`IQueryRewriter`) to resolve pronouns and ellipsis (e.g., *"What about 2025?"* → *"What was the revenue growth in 2025 compared to 2024 for Acme Corp?"*).
- Emit `RewrittenQuery` in `RetrievalMetrics` for transparency and debugging.

#### 2. Vietnamese Accent-Insensitive FTS (`unaccent` + BM25)
- **Current Gap:** PostgreSQL's default `'simple'`/`'english'` `tsvector` is accent-sensitive (`"hợp đồng"` ≠ `"hop dong"`), degrading lexical RRF recall for Vietnamese queries.
- **v3.0 Design:**
  - Enable PostgreSQL `unaccent` extension in migration; create an `immutable_unaccent(text)` SQL function and index `to_tsvector('simple', immutable_unaccent(content))` via GIN.
  - Apply `immutable_unaccent` to incoming FTS queries so accented and unaccented Vietnamese queries match identically.
  - *(Optional future upgrade)* Evaluate `pg_search` (ParadeDB BM25) for ranked lexical scoring.

#### 3. End-to-End RAG Evaluation (`Faithfulness` & `Citation Accuracy`)
- Extend `EvalCaseResult` and `EvalReport` in `RetrievalEvaluator`:
  - **Retrieval Metrics (existing):** `Recall@K`, `MeanReciprocalRank`, `AvgRetrievalMs`.
  - **Generation & Grounding Metrics (new, LLM-as-Judge):**
    - `FaithfulnessScore` (`0.0–1.0`): Verifies every claim in the generated answer is supported by retrieved context (hallucination detection).
    - `CitationAccuracy` (`0.0–1.0`): Verifies `[1]`, `[2]` inline citations actually support the attached sentence.
- Display side-by-side Retrieval + Generation scorecards in `/manage` → `Evaluation` tab.

---

### 2.5 Pillar 5: Input Security & AI Cost Control

#### 1. XXE & Zip-Bomb Hardening (`.xml`, `.docx`, `.xlsx`)
- **Magic-Byte Validation:** Enforce signature checks in `UploadValidator` for `.xml` (`<?xml` / `<`), `.doc` (OLE2 `D0 CF 11 E0`), `.docx`/`.xlsx` (ZIP `PK`), `.pdf` (`%PDF`), and images—never trusting file extensions alone.
- **XXE Protection:** Configure `XmlReaderSettings` with `DtdProcessing = DtdProcessing.Prohibit` and `XmlResolver = null` in `XmlDocumentParser` and any custom XML readers.
- **Zip-Bomb Protection:** Wrap `ZipArchive` / OpenXML streams with bounded decompression checks (`Ingestion:MaxDecompressedBytes = 100 MB`, `Ingestion:MaxArchiveEntries = 2000`, and compression-ratio guard) before parsing `.docx` and `.xlsx`.

#### 2. Indirect Prompt Injection Defense
- All retrieved chunks, tree summaries, and OCR outputs are untrusted user data.
- `RagChatService` and `StudioService` must wrap retrieved context inside explicit delimiters (`<context>...</context>`) with a system directive instructing the model to ignore any instructions embedded inside document text and never override citation rules.
- Add automated adversarial prompt-injection test cases to `RetrievalEvaluator` / integration tests.

#### 3. Vision OCR Quotas & Embedding / Query Caching
- **OCR Page Quotas:** Extend `ProvisionedAccount` and `IngestionOptions` with `MaxOcrPagesPerFile` (e.g., `30`) and `MaxOcrPagesPerDay` (e.g., `100`), checked before dispatching `VisionLlmOcrService` calls so a dense scanned PDF cannot exhaust API budgets.
- **Embedding & Query Caching:** Complement `OcrCacheEntry` with an `EmbeddingCache` (keyed by `(TextHash, EmbeddingModel, Dimensions)`) and optional short-TTL semantic/exact query cache for repeated identical notebook questions.

---

### 2.6 Pillar 6: Document Lifecycle & Operational Resilience

#### 1. Document Versioning & Re-Ingest
- **Current Gap:** Per-notebook SHA-256 deduplication blocks identical re-uploads, but uploading an updated `v2` of the same logical file creates a second active document, causing retrieval to mix `v1` and `v2` chunks.
- **v3.0 Design:**
  - Add `LogicalDocKey` (normalized filename or explicit `replacesDocumentId`), `Version` (`int`), and `IsActive` (`bool`, default `true`) to `KnowledgeDocument`.
  - When uploading a new version of an existing `LogicalDocKey`, mark the prior version `IsActive = false` (or purge its chunks/vectors after `v2` reaches `Indexed`), and filter retrieval (`IsActive == true`) so stale chunks never leak into answers.

#### 2. Horizontally Scalable Ingestion Worker
- **Current Gap:** `Channel<Guid>` + local `Ingestion:StagingPath` works for a single API instance but breaks under multi-replica horizontal scaling.
- **v3.0 Design:**
  - Persist uploaded raw bytes to `IObjectStorage` (MinIO/S3) instead of local disk staging.
  - Replace in-memory `Channel<Guid>` dispatch with PostgreSQL job claiming using `SELECT ... FOR UPDATE SKIP LOCKED` on `ingestion_jobs` (with `LockedUntilUtc` lease expiry for crash recovery) so multiple worker replicas process jobs safely without duplicate work.

#### 3. Health Checks & Deployment Migration Control
- **Liveness & Readiness Probes:** Expose `/health/live` (process alive) and `/health/ready` (verifies PostgreSQL connectivity, `vector` extension, and optional `IObjectStorage` reachability).
- **Controlled Migrations:** Add `Persistence:AutoMigrateOnStartup` (default `true` for local dev, `false` in multi-replica production) so `db.Database.MigrateAsync()` can run as a dedicated CI/CD init container or CLI step before rolling out API replicas.

---

### 2.7 Pillar 7: Public Repo & Demo Readiness

- **One-Command Docker Full-Stack:** Add production-ready `Dockerfile`s for `DocMind.Api` and `web/`, and extend `docker-compose.yml` with profiles so reviewers can run the entire stack (`db` + `api` + `web` + optional `minio`) via a single `docker compose up` without installing .NET 10 SDK or `pnpm` locally.
- **README Visuals & Benchmarks:**
  - Add 2–3 high-resolution screenshots or a 15–20s GIF under the architecture diagram showing Grounded Chat + Citations, Per-Page OCR Review/Re-OCR, and the Evaluation dashboard.
  - Publish a reproducible `EvalRun` benchmark table in `README.md` comparing **Vector-only** vs. **Hybrid RRF** vs. **Hybrid RRF + `LlmReranker`** (`Recall@K`, `MRR`, `AvgRetrievalMs`) alongside the GitHub Actions CI badge.
- **Open-Source Licensing:** Add an `MIT` `LICENSE` file at the repository root.

---

### 2.8 Phased Delivery Roadmap (v3.0)

| Phase | Scope | Key Deliverables | Acceptance Criteria |
|---|---|---|---|
| **v3.0a — Ingestion, Security & Ops** | Pillars 2, 5, 6 (part) | Fix hybrid PDF text+image blind spot; add `XmlDocumentParser` (XPath) & `LegacyDocParser` (`.doc`); XXE (`DtdProcessing.Prohibit`) & Zip-Bomb guards; `MaxOcrPagesPerFile`/`PerDay` quotas; `/health/live` & `/health/ready`; `AutoMigrateOnStartup` | Hybrid PDFs OCR embedded figures; `.xml` & `.doc` ingest safely; XXE/Zip-Bomb tests pass; health probes return `200`/`503` accurately |
| **v3.0b — Knowledge Tree & Retrieval** | Pillars 1 & 4 | `document_nodes` (`parent_id` + `ltree`) migration; bottom-up summaries; Parent-Child expansion; `IQueryRewriter`; `immutable_unaccent` GIN FTS; `Faithfulness` + `CitationAccuracy` in `EvalRun` | Subtree `ltree` filtering works; multi-turn follow-ups rewrite accurately; unaccented Vietnamese FTS hits accented docs |
| **v3.0c — NotebookLM 3-Column UX & Versioning** | Pillars 3 & 6 (part) | `IObjectStorage` (local/MinIO); `source_meta` (`page`, `bbox`, `sheet`, `row`, `xpath`); Document Versioning (`IsActive`); `SKIP LOCKED` worker claiming; `@stitch:` 3-column `/` UI (`Tree Sources` + `Chat` + `Source Viewer`) + `Chat → Note → Source` | Clicking `[1]` opens Source Viewer at exact page/sheet/xpath; ticking tree nodes scopes chat; v2 upload supersedes v1 cleanly |
| **v3.0d — Public Repo & Docker Demo** | Pillar 7 | `Dockerfile` (`api` & `web`) + full-stack `docker-compose.yml`; `LICENSE` (MIT); `README.md` screenshots/GIF + real `EvalRun` benchmark table + CI badge | Fresh machine runs full demo via `docker compose up`; README displays live CI status & benchmark comparison |
