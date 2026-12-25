# DocMind RAG — Software Specification

> **Document Scope:**
> - **Part 1** records the historical v2.x baseline.
> - **Part 2** records the original v3.0 design across seven pillars and four phases. “Current Gap” describes the starting point for each phase.
> - **Part 3** gives acceptance checks for v3.x and lists open decisions. See the [walkthrough](walkthrough.md) for verification results.

---

## Part 1 — Historical Architecture (v2.x Baseline)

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
  - **Complex PDFs:** One AdaptiveLayout pipeline; optional per-page Docling region extraction remains a capability of that pipeline, not a parser mode.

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
- **Controlled migrations** — With PostgreSQL, absent or empty `Persistence:AutoMigrateOnStartup` enables startup migration only in Development. All other environments default to off. Explicit true enables a single instance to migrate and explicit false disables it. Reject invalid boolean values. InMemory never runs migrations. For multiple replicas, apply the reviewed EF script once before rollout with a dedicated migration identity. Compose forwards the optional `DOCMIND_AUTO_MIGRATE` override.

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

## Part 3 — v3.x acceptance checks

### Source selection and evidence (§§2.1, 2.3, 2.4, 2.6)

- With two selected branches and one excluded branch, chat and Studio use only eligible chunks from the selected branches. Check both stores with another tenant and an archived version present. A stale or foreign node in chat yields an SSE `error` before citations. A legacy document without nodes remains searchable through its synthetic root.
- On a broad question, keep ranked leaf evidence and add up to two scoped summaries. Merge evidence sharing a chunk ID into one citation. After a chunk edit or page re-OCR, invalidate affected summaries and reject publication from an older tree revision.
- A follow-up can use supplied or persisted history. Save the original question and report a changed retrieval query in `rewrittenQuery`. A failed rewrite falls back to the original. Accented and unaccented Vietnamese terms must find the same relevant source in the accent-folding fixture.
- Look up a supplied chat session in the authenticated tenant before consuming account quota, reading history, validating selection, retrieving, calling a model or writing. A different explicit notebook returns HTTP 409 with JSON code `session_notebook_mismatch` even within the same tenant. Unknown, deleted and inaccessible sessions return the same HTTP 404 with code `session_unavailable`. Neither response opens an SSE stream or creates a replacement. Show the error, discard both rejected optimistic turns and keep previous messages intact. Do not retry automatically.
- An omitted notebook on an existing session inherits its notebook for every retrieval path. Matching follow-ups keep the same session. A request without a session ID retains the new-chat behavior. Exercise these paths on InMemory and PostgreSQL and verify the rejected request cannot change saved messages, quota or session state.
- A completed stream ends with `done`. On generation failure after a partial token, emit a safe `error` without provider details or a subsequent `done`. Previously saved citation snapshots remain readable through `GET /api/sessions/{id}/messages` after source deletion.
- If the chat stream ends before a complete `done` event, the workspace shows an interruption and preserves any partial answer already displayed. It reloads the notebook's saved state after a completed stream.

### Exact spreadsheet answers (§2.2)

Use the [structured query syntax](walkthrough.md#phase-v30b-2-backend-walkthrough) on selected CSV and XLSX rows. Check the answer and the cited sheet and contributing row ranges together.

- For a header `Region,Amount` and data rows `Travel from North,7`, `North,10`, `North,4`, the filter `WHERE Region = 'Travel from North'` gives `SUM(Amount) = 7` and cites row 2 only. Quoted values and identifiers retain literal `FROM`, `WHERE` and `GROUP BY` text.
- On the same data, `WHERE Region = 'North' AND Amount >= 5` gives 10 and cites row 3 only. A repeated or empty `FROM`, `WHERE` or `GROUP BY` clause in an aggregate query must produce a query diagnostic with no calculated value or citations. Silently dropping a condition would change the result.
- Numeric aggregates skip blanks and nonnumeric cells. `COUNT(column)` skips blanks and `COUNT(*)` includes all matching stored rows. Split noncontiguous evidence into separate ranges. Use the exact calculation path without asking a model to perform arithmetic.

### Model inputs and evaluation (§§2.4–2.5)

- Keep document text, OCR output, headings, filenames and summaries out of system instructions. Frame the selected evidence as untrusted data. A test client must be able to recover the original fields from the serialized payload even when a field contains a closing delimiter or instruction-like text. Check Studio artifacts, Audio Overview and the reranker as well as chat.
- With usable selected evidence, Mock Studio Summary must return source content. A sibling branch excluded by the selection must be absent from the model input. Reranking must preserve zero-based candidate identity and the existing snippet limit. Chat and Studio references use one-based indices.
- For OCR, query rewriting, reranking and grounding, allow at most one retry for eligible failures within the existing deadline. Respect caller cancellation and reserve quota again before a paid OCR retry. Check the [retry diagnostics](../README.md#retry-diagnostics) for operational fields only.
- Support `Rerank:Provider=None|Llm|CrossEncoder`. A missing or blank selection respects the legacy `Rerank:Enabled` switch. CrossEncoder sends only the query and scoped passage text to the configured TEI, Jina or Cohere endpoint. Accept unique in-range indices and finite scores. Preserve original hits and metadata in score order. On timeout, HTTP failure, malformed or incomplete ranks return the original top K and report fallback. Propagate caller cancellation. Explicit HybridRrf and VectorOnly evaluations skip the ranker.
- `Embedding:ContextualPrefix` defaults off. When enabled, include document, page and section in the embedding input for ingestion, edits and re-OCR. Keep stored content and citations free of the prefix.
- For CJK queries use literal case-insensitive substrings for all whitespace-separated terms. Keep tenant, notebook, document, activity and node restrictions. PostgreSQL may accelerate the same predicate with a trigram index if `pg_trgm` exists at migration time. Deployment must work without that extension. Preserve lexical Vietnamese accent folding and vector-only behavior.
- Keep Recall@K, MRR and retrieval latency per pipeline. Preserve unavailable judge scores as null, average scored cases only and report coverage and reranking fallbacks. Compare each persisted report with the response from the evaluation API. Historical benchmark values are measurements.

### Ingestion, storage and operations (§§2.2, 2.5–2.7)

- The AdaptiveLayout PDF pipeline chooses native text, native text plus figure OCR, or full-page OCR separately for each page. Measure the union of clipped image boxes, counting overlap once. The default scan thresholds are 85% coverage, 20% with fewer than 40 clean characters, or 45% with a noise ratio of at least 0.18. These are heuristics. Keep page order and asset scope with a bounded OCR window. Rasterize the visible CropBox. If Poppler cannot launch, use a decodable image only when it independently meets the full-page coverage threshold and fits inside the visible page. Fail a scan without a usable raster or fallback. Full-page OCR retains page-level provenance.
- On likely scans, evaluate the visible layer using character count, noise including isolated symbols, spatial coverage and missing or overlapping text. Reuse adequate native blocks without OCRing the scan background. Preserve separately extracted eligible overlay figures. A weak scan uses the bounded full-page OCR path with the same quota and tenant rules. Reject empty full-page OCR, preserve the active version on failure, and emit no synthetic chunk for a blank page. A searchable layer can still be incorrect. Review flagged evidence before relying on it.
- Enable `Ingestion:PdfLayoutRegions` explicitly. Send one visible page raster per request for pages routed to full-page OCR or carrying review flags. Require one complete page with matching dimensions and bounded regions. Transform TOPLEFT or BOTTOMLEFT boxes into PDF space. Preserve native blocks, typed table cells and header/merge review flags. Crop figure and formula images, enforce page budgets and route them through normal OCR. Preserve previews privately and serve only manifest-listed figures under tenant scope. Invalid region extraction fails the job without silently indexing another parser result.
- Report `processedPages`, `totalPages`, `routes` and `reviewPages` from the tenant-scoped job. Count each completed page once, independent of parallel completion order. Preserve null for unknown totals. Progress covers extraction. Only Ready signals a published index. Workspace and Manage must distinguish failure, cancellation and polling timeout from success.
- For page-based durable jobs, verify the original length and hash before parsing. Write attempt-scoped checkpoints and fence every progress update by tenant, processing status, unexpired lease and token. On reclaim, reuse only matching parser configuration, model and prompt policy with intact page and asset checksums. Recompute missing or damaged pages. Carry restored OCR pages into the file budget. Copy assets to the winning attempt before activation. Keep checkpoints out of API responses.
- `POST /api/documents/{id}/reprocess` checks the scoped active version, original, request and file limits. Return 404 outside scope, 409 for an unavailable version or pending successor, and 202 with a new job and version on acceptance. Keep normal upload deduplication and prior active evidence until publication. Never silently reprocess existing documents on a configuration change.
- For a supported two-column spread, preserve spanning blocks and read each band left column first. Represent columns as selectable tree branches. Keep independent blocks in separate chunk calls. Overlap must not mix the two articles. Carry detected headings in section metadata. Mark diagram labels for review without fabricating image assets or cell coordinates. Convert layout boxes to unrotated PDF coordinates, including CropBox offsets and quarter turns. Whole-page OCR has page precision.
- Before building the tree and chunks, remove short margin lines only on unrotated pages with body evidence, with at least three pages and recurrence on at least 60% of distinct document pages. Match numbers after normalization. Retain interior repetitions, protected Markdown and margin-only pages. Join English line-break fragments with vocabulary or suffix evidence. Preserve uncertain compounds. Suppress duplicate OCR text only with matching normalized content and native evidence contained in the same page region.
- Layout sources carry optional `sourceMeta.extractionMethod` values `pdf-layout` and `pdf-layout-ocr`. Re-OCR reuses the stored OCR normalization policy and leaves native chunks in place. During tree reconstruction match repeated evidence by page, OCR status and available layout region. Preserve the original binding to page 2 if the matching text on page 1 was edited. Check scoped SSE citations using a synthetic PDF and the optional local two-article fixture separately.
- Chunk Markdown by paragraph, heading, table, fenced code and display math. Preserve bounded blocks and repeat the header on split table rows, including when a data row consists of dashes. Split an oversized row after reserving space for the header. If the header and at least one character from the row cannot fit, split the raw block within the limit. Preserve Unicode characters at every split boundary. Only prose uses overlap. Keep the segment's page, bounding box and OCR fields on every chunk.
- On a hybrid PDF, retain native text and qualifying OCR figures on the same page. Re-OCR bypasses the cache and preserves native chunk IDs. Check page, figure index, bounds and authorized asset access. Reject DTDs and over-budget Office archives before indexing. Check conversion with real LibreOffice and rasterization with Poppler separately from Mock OCR.
- While a replacement is processing or after it fails, the last indexed version remains active. After successful replacement, only the new version contributes to retrieval. Two PostgreSQL workers cannot publish the same job. After lease recovery, the stale owner cannot publish. Verify original byte ranges and tenant isolation on Local and MinIO.
- Liveness stays available during a database outage. PostgreSQL readiness returns 503 for an unavailable database or missing vector extension, and 200 when both checks succeed. Explicitly disabling startup migration must skip migration execution.
- Use the [documented full profile](../README.md#run-the-demo) for the demo and the MinIO override for S3. Verify web startup after API readiness. In the rendered workspace, follow citations to PDF bounds, highlighted sheet rows and XML XPath, save a cited answer to Notes, pin it as a source and retrieve it. Verify evaluation scorecards with scored and unscored cases.

### Open decisions and outstanding work

- **Caching and readiness** — The embedding cache in §2.5 remains outstanding. Its lifetime and storage policy are unspecified. Query caching, BM25 evaluation and an object-storage readiness check remain optional.

## Part 4 — Versioned system prompts

### 4.1 Scope and baseline

After the initial deployment, an authorized internal operator can inspect, refine,
test, publish and roll back a system prompt without rebuilding or restarting the API
or workers. Each task has one active version shared across the deployment.
Tenant data access remains scoped to the caller.

| Task | System message and use | Baseline contract |
| --- | --- | --- |
| `chat.answer` | Streaming chat and the answer stage of retrieval evaluation | Same policy, one-based citations, missing-evidence instruction, user history and evidence frames. Exact table answers bypass answer generation. |
| `query.rewrite` | Follow-up rewriting before retrieval | Bounded history, JSON query, original-query fallback. |
| `retrieval.rerank` | Enabled chat and evaluation reranking | Trusted integer top K, zero-based candidate indices, bounded snippets, original ordering on fallback. |
| `tree.summary` | Ingestion and pending tree refresh | Bottom-up evidence, output bound, embedding and tree revision checks. |
| `studio.summary`, `studio.faq`, `studio.studyGuide`, `studio.mindmap` | Four artifact types at the Studio endpoint | Each version includes its own instruction and the existing grounding rules. Preserve titles, selected sources, user request and format fallbacks. |
| `studio.audio` | Two-host script generation | Preserve speakers, transcript parsing and existing fallback. Speech synthesis consumes the resulting script. |
| `ocr.vision` | Vision OCR on pages, regions and images | Keep recognition policy in the system role and numbered images and the response schema in the user message. Validate result count, indices and Markdown. Include policy version, hash and MIME type in the tenant/provider/model image cache key. Missing policy stops Vision before lookup or provider dispatch. |
| `eval.grounding` | Evaluation judge | Version the base policy and invalid-result correction together. Add the correction only on the existing invalid-output retry, with trusted claim and passage counts. |

Compare the rendered first versions against the current working tree, including
the Studio and reranking changes. Check exact system text, role order, data frames,
output options, deadlines and retry paths. Vision OCR adds its versioned policy to the multimodal request. Embeddings and speech synthesis have no system message. Preserve those
paths and the intentional Mock and disabled-provider bypasses.

### 4.2 Storage, authorization and transitions

- PostgreSQL holds immutable per-task versions, the active pointer and a monotonically increasing activation revision. Each refinement creates a new draft. A saved draft cannot affect normal requests, workers or the public evaluation API.
- Migration on a clean or populated database seeds the ten original policies and the additive `ocr.vision` migration once. Reapplying initialization preserves existing versions, active choices, reports and history. An existing task with a missing active pointer requires explicit repair. Runtime reads must never reseed it or select a packaged prompt.
- Only an authenticated internal operator may inspect drafts, create versions, run comparisons, publish or roll back. The runtime can read the active set. Public requests, tenant roles, DemoBypass and the application admin key grant no prompt management or override capability.
- Validate task, template structure, required fields, size and allowed substitutions before saving, comparing, activating and using a version. Only typed numeric inputs defined by the task may be substituted. Reject unknown, malformed, missing or duplicate placeholders. Keep user questions, document fields, OCR, model output, history and credentials outside the system role. Code enforces tenant scope, quotas, message roles, output checks, retry limits and tool permissions.
- Publish requires passing template checks and contract tests, a completed draft-versus-active fixture report and explicit operator review of that report. Bind approval to task, candidate and active versions and hashes, activation revision, fixture digest and contract revision. A changed input requires a fresh comparison. Quality judgment belongs to the operator. Live inference is opt-in.
- In one transaction, verify the expected activation revision, validate eligibility, switch the task pointer, advance the revision and append the operator audit event. A stale writer or partial failure leaves the active state and audit trail consistent. Repeating the same operation ID and arguments returns the original outcome. Reject reuse with different arguments.
- Rollback selects a previously active, valid version of the same task using the same atomic transition and audit guarantees. Preserve all versions and the original approval history. A rollback advances the activation revision even when returning to an earlier hash.

The [operator runbook](prompt-operations.md) defines separate runtime, author, evaluator and publisher grants. Test actual DB logins. Runtime and author must both fail to insert reports, call `record_report`, call `activate` even with a valid report, or update the pointer. The evaluator cannot activate and the publisher cannot record results. Keep schema ownership separate.

The CLI resolves only `ConnectionStrings:PromptOperator` through .NET configuration. Ship an empty placeholder. Runtime environment overrides bundled settings. An absent or blank value must stop the command with a safe error, even when `DefaultConnection` is valid. Scope credentials to the authorized operator process. Keep secrets out of application files, job logs, images and artifacts. CI secrets require explicit injection into a trusted step and do not provision deployed processes.

The evaluator is trusted. It supplies success and details to PostgreSQL and can assert success without running the suite. The publisher attests review by submitting a report ID. PostgreSQL enforces grants, record binding and transactional consistency. It cannot establish that tests ran or that a human read the report. Protect the runner, credentials, operator sessions and migration owner accordingly. Exercise this trust boundary with a caller-supplied result in an isolated database.

### 4.3 Request pinning and failure behavior

- Pin one consistent set of task versions and content hashes per request or worker attempt before its first prompt-dependent operation. Keep the set for the entire stream, retries, all evaluation cases and all nodes in one summary job. A later publish or rollback affects subsequent work. Track which versions were actually used.
- With healthy PostgreSQL, new work on every replica must observe a committed activation within **30 seconds** or the configured shorter interval. A read cannot extend the cache lifetime. Reject stale refresh results, coalesce concurrent refreshes and bound database waits. Test two independent caches against the same database.
- If the active version is missing, invalid or inconsistent, or an expired cache cannot be refreshed, **stop the affected model call**. Never substitute a packaged baseline, a draft, a different version or expired cache data. A valid snapshot already pinned to running work remains valid for that work. Propagate caller cancellation.
- Surface a sanitized error or an explicit degraded result. Existing safe outcomes are the original query for rewrite, ranked input order for reranking, an unscored judge result and deferred summary generation. Chat generation failure emits an SSE error without a successful end event or saved assistant turn. Studio and Audio must report unavailability before saving an artifact or invoking speech synthesis. Preserve access controls on every path.
- Explicit InMemory development and tests may initialize an isolated version store at startup. PostgreSQL mode must never switch to it on failure. A failed comparison or operator write cannot alter active state or count as a successful review.

### 4.4 Fixture comparison and evidence

- Compare the exact draft and current active version against the same fixed synthetic inputs, evidence order, settings and model. Pin all other tasks identically. Run in isolation from tenant notebooks, sessions, persisted artifacts, production caches and quotas. Store a reproducible fixture revision and digest.
- Include a supported fact with the expected citation, missing evidence, instructions embedded in references and history, delimiter-like text, and task-specific valid and malformed output. Check role separation, citation index bounds, structured schemas, fallback and retry behavior. Record each result and any unscored or unavailable checks.
- Report contract results separately from quality observations. Mock and scripted clients verify message construction and code behavior. Label all live runs explicitly and require an affirmative operator action before any live provider call. No automatic score threshold or paid run is required.
- Show the mode, unmeasured fields and interpretation limits in the report itself. Scripted tests use fake replies and cannot establish quality or safety. Live checks use synthetic fixtures and heuristics with limited coverage. They cannot establish general quality. Mark missing cost and usage explicitly.
- Record task, version, content hash, activation revision, provider, model identity, run mode, fixture ID, outcome, latency, attempts and available usage for each arm. Report cost only with known usage and applicable pricing, otherwise leave it unavailable. Keep raw prompt bodies, inputs, model replies, secrets and exception details out of logs and comparison reports. Store templates only in the protected registry and its migration seed.
- Prove migration parity, permissions, draft isolation, publication races, rollback, pinned retries, replica convergence, expiry and recovery, and all eleven task paths. Report Mock, scripted, PostgreSQL and live evidence independently.
