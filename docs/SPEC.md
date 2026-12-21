# DocMind RAG — Software Specification (v2.0 Baseline + v2.1+ Design)

> **Document Status:**
> - **Section 2 (v2.0 Baseline):** Shipped and verified against the current codebase (`main`).
> - **Section 3 & 4 (v2.1+ Design & Stitch UI Workflow):** Proposed technical specification for upcoming iterations; not yet implemented unless explicitly noted.

---

## 1. System Overview & Architecture

**DocMind RAG** is a NotebookLM-inspired Enterprise Knowledge Base & Document Q&A platform built with **.NET 10 (Clean Architecture)**, **PostgreSQL 17 (`pgvector` + GIN Full-Text Search)**, **`Microsoft.Extensions.AI`**, and **Next.js (TypeScript)**.

```mermaid
flowchart LR
    UI["Next.js Web UI (web/)"] -->|REST + SSE + Auth| API["ASP.NET Core 10 Minimal API (DocMind.Api)"]
    API -->|ITenantContext + IQuotaService| APP["DocMind.Application Services"]
    APP -->|v2.0 Sync / v2.1b Channel + Staging| ING["Ingestion & Chunking Pipeline"]
    APP -->|RRF k=60 + v2.2 IReranker| RET["Hybrid Retrieval & RAG Chat"]
    ING -->|Embeddings| AI["Microsoft.Extensions.AI (OpenAI / Gemini / Ollama / Mock)"]
    RET -->|Streaming + Rerank + TTS| AI
    ING -->|Chunks + Vectors + IngestionJob| PG[("PostgreSQL 17 + pgvector / InMemory")]
    RET -->|Cosine + GIN FTS + ChatSession| PG
```

---

## 2. v2.0 Shipped Baseline (Implemented)

### 2.1 Solution & Layering
- **`DocMind.Domain`**: Entities (`Notebook`, `KnowledgeDocument`, `DocumentChunk`, `StudioArtifact`, `Note`) and contracts (`RetrievalResult`, `Citation`, `ChatTurn`, `ChatRequest`, `RetrievalMetrics`, `ChatStreamEvent`, `EvalQuery`, `EvalCaseResult`, `EvalReport`).
- **`DocMind.Application`**: Abstractions (`IDocumentParser`, `ITextChunker`, `IAudioSpeechSynthesizer`, `IDocumentStore`) and services (`DocumentIngestionService`, `RecursiveTextChunker`, `ReciprocalRankFusion`, `RagChatService`, `StudioService`, `RetrievalEvaluator`).
- **`DocMind.Infrastructure`**: EF Core `DocMindDbContext`, `PostgresDocumentStore`, `InMemoryDocumentStore`, parsers (`PdfDocumentParser`, `DocxDocumentParser`, `SpreadsheetDocumentParser`, `MarkdownAndTextParser`), `MockAiProvider`, and `OpenAiAudioSynthesizer`.
- **`DocMind.Api`**: Minimal API endpoints, SSE streaming, OpenAPI/Scalar.

### 2.2 Supported Document Formats & Chunking
| Format | Parser | Chunking & Metadata Strategy |
|---|---|---|
| `.pdf` | `PdfDocumentParser` (`UglyToad.PdfPig`) | Page-by-page extraction preserving `PageNumber` |
| `.docx` | `DocxDocumentParser` (`DocumentFormat.OpenXml`) | Heading-aware sections (`Heading1`–`Heading3`) + Word tables converted to Markdown |
| `.xlsx`, `.csv` | `SpreadsheetDocumentParser` (`DocumentFormat.OpenXml` + CSV) | Batched Markdown tables (20 rows/segment) with repeated headers & `Sheet` metadata |
| `.md`, `.txt` | `MarkdownAndTextParser` | Heading-aware sections (`SectionTitle`) |

- **Chunker Defaults (`ITextChunker`):** `maxChars = 800`, `overlapChars = 150`.
- **Deduplication:** SHA-256 `ContentHash` scoped per `NotebookId` (`HasIndex(x => new { x.NotebookId, x.ContentHash }).IsUnique()`).

### 2.3 Persistence & Runtime Modes
- **PostgreSQL Tables (`DocMindDbContext`):** `notebooks`, `documents`, `document_chunks` (with `vector` column + GIN `tsvector` index `ix_document_chunks_fts`), `studio_artifacts`, `notes`.
- **AI Configuration (`AiOptions`):** `Ai:Provider` supports `Mock` (default for zero-config local/CI runs), `OpenAI`, `Gemini`, and `Ollama`, with `ChatModel` (`gpt-4o-mini`), `EmbeddingModel` (`text-embedding-3-small`), and `EmbeddingDimensions` (`1536`).
- **Store Toggle:** `Persistence:UseInMemoryStore=true` selects `InMemoryDocumentStore` instead of `PostgresDocumentStore`.

### 2.4 Shipped HTTP & SSE API Surface
- **Health:** `GET /api/health`
- **Notebooks:** `GET /api/notebooks`, `POST /api/notebooks`, `DELETE /api/notebooks/{id:guid}`
- **Documents:** `GET /api/documents`, `POST /api/documents`, `PATCH /api/documents/{id:guid}/toggle`, `DELETE /api/documents/{id:guid}`
- **Grounded Chat (SSE):** `POST /api/chat/stream` — emits `citations` + `metrics` (`RetrievalMetrics`), then `token` deltas with `[1]`, `[2]` inline references, or `error`.
- **Studio & Audio Overview:** `GET /api/notebooks/{notebookId:guid}/studio`, `POST /api/notebooks/{notebookId:guid}/studio` (`Summary`, `Faq`, `StudyGuide`, `Mindmap`), `POST /api/notebooks/{notebookId:guid}/audio-overview`, `GET /api/audio/{id:guid}.mp3` (OpenAI `tts-1` when configured; browser Web Speech fallback in Mock/local mode).
- **Notes & Pin-to-Source:** `GET /api/notebooks/{notebookId:guid}/notes`, `POST /api/notebooks/{notebookId:guid}/notes`, `POST /api/notes/{noteId:guid}/pin`, `DELETE /api/notes/{noteId:guid}`.
- **Demo & Eval:** `POST /api/demo/seed`, `POST /api/eval/run` (reports `Recall@K`, `MeanReciprocalRank`, `AvgRetrievalMs`).

---

## 3. v2.1+ Proposed Design (Unimplemented)

> **Migration Prerequisite (Critical):** `src/DocMind.Api/Program.cs` currently calls `await db.Database.EnsureCreatedAsync()` on startup without EF Core Migrations. Before adding any v2.1+ schema changes, the platform **must** migrate to `db.Database.MigrateAsync()` with an initial v2.0 baseline migration so existing PostgreSQL volumes upgrade safely.

---

### 3.1 Auth, Multi-Tenancy & Admin-Provisioned Recruiter Accounts (v2.1a)

#### Scope & Goal
Enable an **Admin** to provision time-boxed, quota-capped **Recruiter** accounts for CV/portfolio evaluation without adding public self-registration or breaking zero-config local demos.

#### Data Model
- **`Auth:Mode` Configuration:** `DemoBypass` (default for local dev/CI) | `Enforced` (required for hosted/recruiter demos).
- **`ProvisionedAccount` (`provisioned_accounts`):**
  - `Id` (`Guid`, PK), `Label` (`string`, e.g., `"Acme Corp Recruiter"`), `Role` (`Admin` | `Recruiter`), `TenantId` (`Guid`, unique per recruiter), `InviteTokenHash` (`string?`), `InviteRedeemedAtUtc` (`DateTimeOffset?`), `MaxNotebooks` (`int`), `MaxDocuments` (`int`), `MaxFileSizeBytes` (`long`), `MaxRequestsPerDay` (`int`), `RequestsUsedToday` (`int`), `QuotaResetAtUtc` (`DateTimeOffset`), `ExpiresAtUtc` (`DateTimeOffset`), `IsRevoked` (`bool`), `CreatedAtUtc` (`DateTimeOffset`).
- **Tenant Isolation:** Add `TenantId` (`Guid`) to `Notebook`, `KnowledgeDocument`, `StudioArtifact`, `Note`, `IngestionJob`, `ChatSession`, and `StudioAudioCache` entries. Enforce via `ITenantContext` + EF Core Global Query Filters and explicit ownership checks on all flat routes (`PATCH /api/documents/{id}/toggle`, `DELETE /api/documents/{id}`, `POST /api/notes/{noteId}/pin`, `GET /api/audio/{id}.mp3`).

#### API / Event Contracts
- `POST /api/admin/accounts` *(Admin only)*: Creates a `ProvisionedAccount` with `{ label, maxNotebooks, maxDocuments, maxFileSizeBytes, maxRequestsPerDay, ttlHours, seedSampleDocs }` and returns a one-time `inviteToken` / URL.
- `GET /api/admin/accounts` *(Admin only)*: Lists provisioned accounts, quota usage, and expiration status.
- `POST /api/admin/accounts/{id:guid}/revoke` *(Admin only)*: Immediately revokes access (`IsRevoked = true`).
- `POST /api/auth/redeem`: Exchanges `inviteToken` for a signed JWT / HttpOnly cookie carrying `sub`, `tenant_id`, `role`, and `exp = ExpiresAtUtc`.
- `GET /api/auth/me`: Returns current `role`, `tenantId`, remaining daily quota, and `expiresAtUtc`.

#### Failure Modes & Fallbacks
- **Atomic Quota Check:** Daily request quotas must be incremented atomically in PostgreSQL (`UPDATE provisioned_accounts SET requests_used_today = requests_used_today + 1 WHERE id = @id AND is_revoked = false AND expires_at_utc > now() AND requests_used_today < max_requests_per_day`) to prevent concurrent request races.
- **HTTP & SSE Error Mapping:** Expired or revoked accounts return `401 Unauthorized` (`account_expired` / `account_revoked`); quota exhaustion returns `429 Too Many Requests` (`quota_exceeded`, `resetAtUtc`); cross-tenant resource access returns `404 Not Found` or `403 Forbidden`. If quota/expiry triggers during an SSE stream, emit `{ "type": "error", "error": "quota_exceeded" }`.

#### Mock / InMemory Behavior
- When `Auth:Mode = DemoBypass`, `ITenantContext` resolves all requests to a seeded `demo-tenant` (`Admin` role, unlimited quota), keeping `dotnet run` + `Mock` AI zero-config.
- `InMemoryDocumentStore` enforces `TenantId` filtering and atomic `Interlocked`/`lock` quota checks when `Auth:Mode = Enforced` (enabling full integration testing without Docker).

#### Acceptance Criteria
- Recruiter A cannot read, toggle, pin, delete, or fetch audio from Recruiter B's `TenantId`.
- Requests exceeding `MaxRequestsPerDay` or past `ExpiresAtUtc` are rejected deterministically with `429` / `401`.
- `Auth:Mode = DemoBypass` passes all existing v2.0 integration tests without auth headers.

---

### 3.2 Background Ingestion Queue (v2.1b)

#### Scope & Goal
Move document parsing, chunking, and embedding generation off the HTTP request thread using `Channel<Guid>` + `BackgroundService` so large PDFs/spreadsheets do not time out HTTP requests and survive process restarts.

#### Data Model
- **`IngestionJob` (`ingestion_jobs`):**
  - `Id` (`Guid`, PK), `TenantId` (`Guid`), `NotebookId` (`Guid`), `DocumentId` (`Guid`), `FileName` (`string`), `ContentHash` (`string`), `StagingPath` (`string`), `Status` (`Queued` | `Processing` | `Ready` | `Failed`), `Attempts` (`int`), `ErrorMessage` (`string?`), `CreatedAtUtc` (`DateTimeOffset`), `CompletedAtUtc` (`DateTimeOffset?`).

#### API / Event Contracts
- `POST /api/documents`: Validates file size/type and tenant document quota, computes SHA-256 hash (returning existing doc if deduplicated), writes uploaded bytes to `Ingestion:StagingPath` (since `IFormFile` streams do not outlive the HTTP request), inserts `IngestionJob` (`Status = Queued`), pushes `JobId` to bounded `Channel<Guid>`, and returns `202 Accepted` with `{ jobId, documentId, status: "Queued" }`.
- `GET /api/jobs/{id:guid}` *(Tenant-scoped)*: Returns `{ jobId, documentId, status, chunkCount, errorMessage, completedAtUtc }`.
- `POST /api/notes/{noteId:guid}/pin` & `POST /api/demo/seed`: Enqueue via the same staging/job pipeline (or await job completion for small seed payloads) so all ingestion paths share one idempotent pipeline.

#### Failure Modes & Fallbacks
- **Crash Recovery:** On startup, `IngestionBackgroundService` scans `ingestion_jobs` for rows in `Queued` or `Processing` state and re-enqueues them into `Channel<Guid>`.
- **Bounded Backpressure:** `Channel.CreateBounded<Guid>(capacity)` prevents unbounded memory growth; staging files are deleted after `Ready` or terminal `Failed` state.
- **Retry Policy:** Transient embedding/DB errors retry up to `3` times with exponential backoff before marking `Status = Failed` and recording `ErrorMessage`.

#### Mock / InMemory Behavior
- `InMemoryDocumentStore` stores `IngestionJob` records in a `ConcurrentDictionary`, and `BackgroundService` processes them asynchronously using `MockAiProvider`.

#### Acceptance Criteria
- `POST /api/documents` returns `202 Accepted` immediately; polling `GET /api/jobs/{id}` transitions `Queued` → `Processing` → `Ready`.
- Restarting the API while a job is `Queued` recovers and completes the job from `StagingPath`.

---

### 3.3 Persistent Multi-Turn Chat Sessions (v2.1b)

#### Scope & Goal
Persist multi-turn conversations per `Notebook` in PostgreSQL with deterministic history truncation and immutable citation snapshots.

#### Data Model
- **`ChatSession` (`chat_sessions`):** `Id` (`Guid`, PK), `TenantId` (`Guid`), `NotebookId` (`Guid`, FK), `Title` (`string`), `CreatedAtUtc` (`DateTimeOffset`), `UpdatedAtUtc` (`DateTimeOffset`).
- **`ChatMessage` (`chat_messages`):** `Id` (`Guid`, PK), `SessionId` (`Guid`, FK), `Role` (`user` | `assistant`), `Content` (`string`), `CitationsJson` (`jsonb?`), `MetricsJson` (`jsonb?`), `TokenEstimate` (`int`), `CreatedAtUtc` (`DateTimeOffset`).

#### API / Event Contracts
- `GET /api/notebooks/{notebookId:guid}/sessions`: Lists sessions ordered by `UpdatedAtUtc DESC`.
- `GET /api/sessions/{sessionId:guid}/messages`: Returns persisted turns with `Citations` and `Metrics`.
- `DELETE /api/sessions/{sessionId:guid}`: Deletes a session and its messages.
- `POST /api/chat/stream`: Accepts optional `sessionId`. If omitted, creates a new `ChatSession` (auto-titled from the first query) and emits `sessionId` in the initial SSE metadata event; appends both `user` and completed `assistant` turns with `CitationsJson` upon completion.

#### Failure Modes & Fallbacks
- **Context Window Truncation:** Before calling `IChatClient`, `RagChatService` reserves budget for the system prompt + retrieved RAG chunks, then packs the newest prior turns up to `Chat:MaxHistoryTokens` (e.g., `2000` tokens), dropping oldest turns first.
- **Stale / Deleted Citations:** `CitationsJson` stores an immutable snapshot (`DocumentId`, `FileName`, `PageNumber`, `SectionTitle`, `Snippet`, `Score`) so historical chat threads remain readable even if a source document is toggled off or deleted later.

#### Mock / InMemory Behavior
- `InMemoryDocumentStore` stores sessions/messages in memory per `TenantId` and `NotebookId`.

#### Acceptance Criteria
- Reloading the browser restores past `ChatSession` threads and their inline `[1]`, `[2]` citation cards.
- Toggling off or deleting a document does not break citation rendering on previously saved messages.

---

### 3.4 Post-RRF Reranking Stage (v2.2)

#### Scope & Goal
Improve top-K precision by reranking the top-N candidates produced by RRF (`k = 60`) before prompt assembly.

#### Data Model & Abstractions
- **`IReranker` (`DocMind.Application.Abstractions`):**
  - `Task<IReadOnlyList<RetrievalResult>> RerankAsync(string query, IReadOnlyList<RetrievalResult> candidates, int topK, CancellationToken ct)`
- **Adapters (`DocMind.Infrastructure`):**
  - `LlmReranker`: Uses `Microsoft.Extensions.AI` `IChatClient` to score/order candidates.
  - `HttpCrossEncoderReranker` *(optional)*: Calls an external cross-encoder endpoint (e.g., Cohere Rerank / HuggingFace TEI).
  - `NoOpReranker`: Pass-through used when `Ai:Provider = Mock` or `Rerank:Enabled = false`.
- **`RetrievalMetrics` Extension:** Add `RerankMs` (`long`), `Reranked` (`bool`), `RerankFallback` (`bool`).

#### API / Event Contracts
- No breaking route changes; `POST /api/chat/stream` and `POST /api/eval/run` execute `RRF (topN = 20) → IReranker (topK = req.TopK)` when `Rerank:Enabled = true`.

#### Failure Modes & Fallbacks
- **Hard Latency & Token Budget:** `IReranker` runs under a `CancellationTokenSource` timeout (`Rerank:TimeoutMs = 2000`) and truncates each candidate snippet to `Rerank:MaxCandidateChars = 600`.
- **Graceful Degradation:** On timeout, malformed LLM output, or provider failure, log a warning, fall back to the original RRF top-K order, and emit `reranked: false, rerankFallback: true` in SSE `metrics`.

#### Mock / InMemory Behavior
- `Ai:Provider = Mock` binds `NoOpReranker` (`Reranked = false`, `RerankMs = 0`).

#### Acceptance Criteria
- Reranking improves or preserves `Recall@K` / `MRR` on `POST /api/eval/run` without exceeding the `2000ms` timeout budget on failure.

---

### 3.5 Observability & Evaluation Dashboard (v2.2)

#### Scope & Goal
Expose end-to-end RAG latency/token telemetry via OpenTelemetry and provide a `/eval` UI backed by persisted evaluation runs.

#### Data Model
- **`EvalRun` (`eval_runs`):** `Id` (`Guid`, PK), `TenantId` (`Guid`), `Provider` (`string`), `RerankEnabled` (`bool`), `TopK` (`int`), `RecallAtK` (`double`), `MeanReciprocalRank` (`double`), `AvgRetrievalMs` (`double`), `ReportJson` (`jsonb`), `CreatedAtUtc` (`DateTimeOffset`).
- **OpenTelemetry (`DocMind.Rag`):** `ActivitySource` spans for `ingestion.parse`, `ingestion.embed`, `retrieval.hybrid_rrf`, `retrieval.rerank`, `chat.stream`, plus `Meter` counters/histograms (`docmind.chat.requests`, `docmind.retrieval.duration_ms`, `docmind.quota.rejected`).

#### API / Event Contracts
- `POST /api/eval/run`: Executes `RetrievalEvaluator`, persists `EvalRun`, and returns the `EvalReport`.
- `GET /api/eval/runs`: Lists historical `EvalRun` summaries for comparison across configurations (e.g., RRF-only vs. RRF + Reranker).

#### Failure Modes & Fallbacks
- If no OTLP collector endpoint (`OTEL_EXPORTER_OTLP_ENDPOINT`) is configured, OpenTelemetry runs with local in-process spans only (no startup failure).

- **Mock / InMemory Behavior:**
  - `InMemoryDocumentStore` stores `EvalRun` history in memory; `/eval` works in `Mock` mode for UI demonstration.

#### Acceptance Criteria
- `/eval` displays historical runs, side-by-side `Recall@K` / `MRR` / `AvgRetrievalMs` comparisons, and triggers new runs via `POST /api/eval/run`.

---

### 3.6 Cross-Cutting Security, Upload & Cleanup Guardrails (v2.1+)

- **Upload & Abuse Guardrails:** Enforce `MaxFileSizeBytes` (default `25 MB` for Admin, configurable per Recruiter quota), validate file extensions and magic bytes/MIME headers on upload, and apply ASP.NET Core `RateLimiter` (per-minute sliding window per `TenantId`) on `/api/chat/stream` and `/api/documents`.
- **Deletion Cleanup:** `DELETE /api/documents/{id}` must cascade-delete `document_chunks`, remove any pending `IngestionJob` staging file, and invalidate affected `StudioAudioCache` entries; historical `ChatMessage.CitationsJson` snapshots remain intact.
- **Prompt-Injection & Token Guardrails:** System prompts in `RagChatService` and `StudioService` must wrap retrieved chunk content in explicit data delimiters (`<context>...</context>`) instructing the model to treat document text strictly as untrusted reference data, and `StudioService` documents its `GetChunksByNotebookAsync(limit = 24)` cap.

---

## 4. Frontend UI Workflow (`@stitch:` Design-to-Code Standard)

All new or modified UI views in v2.1+ **must** follow the Stitch-first workflow so visual quality stays consistent with the NotebookLM-inspired workspace in `web/`:

1. **Generate / Edit View in Stitch (`@stitch:`):**
   - Create or update the target screen in Stitch before writing frontend layout code:
     - **v2.1a:** Recruiter Invite Redemption / Login view, Admin Account & Quota Management modal/page, Quota & Expiry status banner in the header.
     - **v2.1b:** Async Ingestion status badges (`Queued` / `Processing` / `Failed`) in the Sources panel, Persistent Chat Session history sidebar.
     - **v2.2:** `/eval` Evaluation Dashboard view (metrics cards, run history table, RRF vs. Rerank comparison).
2. **Download Source from Stitch:**
   - Export/download the generated HTML/React/Tailwind source from Stitch.
3. **Adapt & Fix into `web/`:**
   - Port the downloaded layout, spacing, and Tailwind classes into `web/app/` and `web/components/`.
   - Wire all interactive elements to the existing TypeScript types, `NEXT_PUBLIC_API_URL` fetch/SSE handlers, and `401`/`403`/`429` error states without breaking existing v2.0 flows.
4. **Verify Frontend Build:**
   - Run `pnpm lint` and `pnpm build` inside `web/` and verify the rendered UI against the Stitch screen.

---

## 5. Phased Delivery Roadmap

| Phase | Backend & Data | Frontend (`@stitch:` → `web/`) |
|---|---|---|
| **v2.1a — Foundation & Isolation** | EF Core Migrations (`MigrateAsync`), `Auth:Mode`, `ProvisionedAccount` (quotas + TTL), `ITenantContext` + Query Filters, Admin/Auth endpoints | Invite/Login screen, Admin Account & Quota manager, Quota/Expiry banner |
| **v2.1b — Async & Persistence** | `IngestionJob` + `Channel<Guid>` + `BackgroundService` + file staging; `ChatSession` / `ChatMessage` + token truncation + citation snapshots | Source job status badges (`Queued`/`Processing`/`Failed`), Chat Session history sidebar |
| **v2.2 — Quality & Observability** | `IReranker` post-RRF stage + fallback metrics, OpenTelemetry `ActivitySource`/`Meter`, `EvalRun` persistence | `/eval` Evaluation Dashboard & comparison view |
