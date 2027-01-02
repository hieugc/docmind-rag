# DocMind Reusable RAG Core & Full-Page OCR Architecture

*   **Author:** hieugc
*   **Status:** Accepted
*   **Date:** 2027-01-02

--------------------------------------------------------------------------------

## Overview

DocMind currently operates as a **1-user-per-tenant** NotebookLM-style web application tuned around a fixed commercial procurement benchmark and a YOLO-based PDF layout cropper (`doclayout_yolo.onnx`). This design transitions DocMind into a reusable, headless **RAG Core** that external host applications (such as e-commerce websites and internal enterprise portals) can embed for arbitrary end-users uploading arbitrary documents across domains and languages (Vietnamese, English, Japanese, and others).

The urgent `2027-01-14` model deprecation cutover, token budget hardening, step telemetry, SSE keepalive, and reranker fallback safety fix are split into a standalone prerequisite specification: [Phase 0 — Model Deprecation Cutover, Token Budgets & Step Telemetry](phase0-model-cutover-and-telemetry.md). This document covers Phases 1–3 on top of Phase 0.

The upgraded core runs from a single `.NET 10` codebase across two deployment profiles controlled by one boolean (`Workers:Enabled = true | false`):

1. **Cloud-Hybrid Profile:** Cloudflare Edge, WAF, Access, and R2 object storage fronting stateless `.NET 10` API containers (`Workers:Enabled = false`) and dedicated `.NET 10` worker containers (`Workers:Enabled = true`) backed by Managed PostgreSQL 17 (`pgvector`, `ltree`, `pg_trgm`, `unaccent`), OpenAI/Gemini APIs, and a managed HTTP reranker.
2. **Self-Hosted Profile:** A single-host `.NET 10` process (`Workers:Enabled = true`, e.g., an Apple M3 Pro with 18 GB unified memory or a Linux server) running local PostgreSQL 17, `Poppler`, OpenAI/Gemini APIs or OpenAI-compatible local HTTP servers (Ollama or Apple Silicon MLX servers), and optional local Hugging Face Text Embeddings Inference (TEI) reranking.

This design accepts higher OCR latency and token spend in exchange for preserving edge/margin content without layout cropping, keeping pixel-only defense against hidden-text PDF prompt injection, verifying extraction quality without relying on scalar Vision Language Model (VLM) confidence scores, and isolating user data inside shared host tenants.

## The Problem

Five engineering gaps block DocMind from serving arbitrary embedded applications:

1. **1-User-Per-Tenant Data Model and Unaudited Admin Access:** `ProvisionedAccount` enforces a 1:1 unique index on `TenantId`, core tables (`notebooks`, `documents`, `chat_sessions`, `notes`, `studio_artifacts`, `ingestion_jobs`) have no `OwnerUserId`, private OCR caches key only on `(TenantId, ImageHash)`, and `PurgeRecruiterTenantDataAsync` deletes all rows matching `TenantId` (which would wipe out sibling users in a shared host tenant). Admin inspection relies on an anonymous `AdminApiKey` (`AccountId = null`) and in-place `HttpContext.Items` claim swapping with no audit trail.
2. **No Separation Between Immutable Platform Guardrails and Host-App Persona:** Embedded host systems need per-tenant or per-notebook business persona prompts without allowing custom instructions to alter Message 0 `[System]` guardrails (`docs/SPEC.md` §4.2), weaken abstention, or bust multi-turn Key-Value (KV) prompt prefix caching.
3. **Dropped Margin Content from YOLO Cropping:** Cropping PDF pages through `doclayout_yolo.onnx` drops text in headers, footers, stamps, and margins whenever YOLO labels boxes as `abandon` (recorded in Live V3 on VAT footnotes and IRS OMB codes in [walkthrough.md](../walkthrough.md)) and blocks uploads when `doclayout_yolo.onnx` is absent.
4. **Miscalibrated Scalar VLM Confidence and Lost Admin Repair Signals:** At upload time, no ground-truth transcript exists, and VLM scalar confidence is empirically miscalibrated (Live V3 recorded `0.95` confidence on a 100M VND strikethrough misread). When an administrator edits a chunk via OCR Inspector, `UpdateChunkAsync` already runs atomic derived-index resyncs, but does not preserve the before/after correction pair or invalidate stale `ocr_cache_entries` / Stage 3 manifests.
5. **Domain Procurement Heuristics and Query-Path Concurrency Bottlenecks:** `EvidenceCompletenessVerifier` and `GroundingJudge` embed English/Vietnamese procurement keyword regexes (`PriceTermRegex`, `NegatedVatRegex`, `NaturalRefusalPattern`) that misfire on non-commercial homonyms under accent-insensitive matching (e.g., Vietnamese *"tác giả"*, *"gia công"*, *"giá trị cốt lõi"* per [RAG-CONVENTIONS.md](../RAG-CONVENTIONS.md) §3). `ReferenceDataFormat.Format` places per-turn dynamic tags before `<source>`, preventing multi-turn FullContext KV prefix caching; `StructuredTableQueryService` infers Vietnamese `tỷ` scale solely from raw magnitude (`>= 10^9`); and `DocumentTreeSummaryWorker` globally pauses whenever any tenant uploads a file.

## Goals

*   **Multi-User Isolation & Audited GlobalAdmin (Phase 1):** Implement `Tenant -> Notebook -> EndUser (OwnerUserId) -> Document (PrivateOwnerOnly | TenantShared)`, partition private OCR/stage caches by `CacheOwnerKey`, enforce `(TenantId, OwnerUserId)` across EF Core Global Query Filters, raw SQL, durable upload deduplication, and account purges, support host-signed Bearer JWTs alongside `web/` cookies, and route cross-user GlobalAdmin operations through isolated child DI scopes with append-only `admin_audit_events`.
*   **Stateless API vs. Worker Separation (Phase 1):** Separate stateless API containers from background OCR workers using one configuration boolean (`Workers:Enabled = false | true`), decoupling `/health/ready` from `Poppler`/ONNX on API-only nodes and adding Cloudflare R2 S3 checksum/payload-signing compatibility.
*   **Subordinate Tier-2 Agent Prompts & KV Prefix Caching (Phase 1):** Keep `docmind_prompts.active` immutable in Message 0 `[System]`, place bounded subordinate `AgentPrompt` instructions (`Tenant` default / `Notebook` override) in a delimited `User` block *after* deterministically ordered `<source>` blocks, escape `agent_instructions` in `ReferenceDataFormat.EscapeReservedEnvelopeTags`, and move per-turn dynamic tags (`<coverage_notice>`, `<evidence_status>`, `<table_calculation>`) after `</source>`.
*   **Minimal Full-Page Pixel-Only OCR (`fullpage_v2`) & Governed Correction Loop (Phase 2):** Ship a 2-stage pixel-only full-page OCR pipeline behind `Ingestion:OcrPipelineMode = layout_v1 | fullpage_v2` (defaulting to `layout_v1` until an explicit user-authorized v4.0 upgrade of [BUSINESS-SPEC.md](../BUSINESS-SPEC.md) retires YOLO), reusing `MarkdownAwareTextChunker.ParseBlocks` to emit typed segments (`plain_text`, `table`, `isolate_formula`) with page-level citations (`Bbox = null`), removing scalar-confidence routing, applying `Tenant.LowOcrQualityAction` (`serve_with_warning` default), and recording append-only `ocr_corrections` with `(TenantId, CacheOwnerKey, ContentHash, PageNumber)` cache invalidation and optimistic concurrency (`RowVersion` / `If-Match`).
*   **Domain-Agnostic Retrieval, Atomic Verification & Minimal Admin UI (Phase 3):** Delete EN/VI commercial blocklist regexes from `EvidenceCompletenessVerifier` and `GroundingJudge`, compare answer claims against full retrieved `RetrievalResult.Content`, persist table-scoped `UnitScale`/`Currency` on `spreadsheet_sheets`, convert planner-inferred `FileName` into a soft Reciprocal Rank Fusion (RRF) boost paired with bounded root-summary backbones above `EffectiveFullContextMaxTokens`, parallelize same-depth tree summaries without global upload pauses, and update the minimal Admin Workbench in `web/` following `web/AGENTS.md`.

## Non-Goals

*   **No Cloudflare Workers TypeScript Rewrite:** Core remains a single `.NET 10` codebase.
*   **No Native PDF Text Extraction (`PdfPig` Text Layer):** Pixel-only PDF ingestion remains mandatory to block hidden-text prompt injection.
*   **No PostgreSQL RLS in V1:** Multi-user isolation is enforced via EF Core Global Query Filters, raw SQL predicates, ownership-checked mutations, and PostgreSQL integration tests—avoiding `SET LOCAL` autocommit incompatibilities, PgBouncer transaction-pooling overhead, and worker/admin RLS bypass complexity.
*   **No Custom CV / Strip-Slicing / Commercial Cross-Foot Engine in V1:** Do not build custom SkiaSharp blur/gutter/1D-strip engines, commercial `Qty * UnitPrice == LineTotal` checks, or automated Synthetic Twin generators before measuring real full-page OCR baselines.
*   **No Outbound Webhooks, Transactional Outbox, Auth Cache, or Parallel `/api/v1/core/*` Mirror:** Existing polling endpoints, `< 1 ms` PostgreSQL primary-key auth lookups (immediately consistent across API replicas), standard JWT Bearer auth, and additive extensions to `/api/*` + MCP satisfy V1 requirements without distributed cache-invalidation or outbox machinery.
*   **No Routing on Scalar VLM/LLM Confidence:** OCR retry/escalation and grounding verification never branch on `0.0–1.0` self-reported confidence scores.
*   **No Live Auto-Mutating Prompts or Cross-Tenant Learning:** Admin edits never mutate active global prompts in `docmind_prompts`.
*   **No Per-Tenant `TenantAdmin` Split in V1:** Only named `GlobalAdmin` accounts are implemented now; `TenantAdmin` is deferred.
*   **No `Role-Gated General Mode`, English-Only NLI, or Remote-Embedding Semantic Routers:** Preserves zero-parametric-fallback and [RAG-CONVENTIONS.md](../RAG-CONVENTIONS.md) Tier 3 Opt-in Gate.

## Critical User Journeys (CUJs)

### CUJ 1: Embedded End-User Uploads an Arbitrary Document and Queries Selected Files

*   **Given:** Host Application A (`TenantId = T1`) authenticates end-users via Bearer JWT (RS256/HS256), keeps default `LowOcrQualityAction = ServeWithWarning`, and sets a Notebook `AgentPrompt`. User U1 owns `policy.pdf` and User U2 in `T1` owns private `medical_lab.pdf`.
*   **When:** U1 uploads a skewed 2-page PDF (`quote_edge.pdf`) containing a bottom-margin VAT footnote and pricing table, then queries `POST /api/chat/stream` with explicit `documentIds = [quote_edge.pdf]`.
*   **Then:**
    1. Under `OcrPipelineMode = fullpage_v2`, the worker renders uncropped pages via `Poppler`, runs full-page Vision OCR (`MaxOutputTokens = 8192`), splits segments via `MarkdownAwareTextChunker.ParseBlocks`, populates `spreadsheet_sheets`, and validates structural/truncation checks without scalar confidence routing.
    2. If page 2 fails validation after retry, `quote_edge.pdf` records `OcrQualityStatus = NeedsReview` (wire status `ready_with_warnings`) and remains queryable with `documentDiagnostics` surfaced in the initial SSE metadata event.
    3. U1's query never reads U2's `medical_lab.pdf` (even on identical file hashes) and excludes `policy.pdf` via SQL `WHERE document_id = ANY(...)`, computes exact table math via `StructuredTableQueryService`, honors Message 0 `[System]` guardrails above subordinate `<agent_instructions>`, and returns page-level citations (`page 1`, `page 2`).

### CUJ 2: GlobalAdmin Repairs Flagged OCR and Invalidates Stale Cache

*   **Given:** `quote_edge.pdf` (owned by U1 in `T1`) has page 2 flagged `NeedsReview` in the GlobalAdmin OCR Inspector.
*   **When:** Named administrator `admin-1` opens the document, reviews the full-page image alongside the extracted text, corrects a misread digit, selects `ErrorCategory = "digit_strikethrough"`, passes `If-Match`, and clicks `Save & Re-index`.
*   **Then:**
    1. Execution runs inside an isolated `IServiceScopeFactory` child scope bound to `(T1, U1, quote_edge.pdf)` and records an immutable row in `admin_audit_events` attributed to `admin-1`.
    2. Replacement embeddings are computed *before* opening the PostgreSQL transaction. Inside one PostgreSQL transaction, `UpdateChunkAsync` checks `RowVersion`, updates the chunk, appends an `ocr_corrections` row, deletes stale `ocr_cache_entries` for `(T1, CacheOwnerKey, ContentHash, page 2)`, resyncs `DocumentEntityLinks` and `SpreadsheetSheets`, and marks ancestor `DocumentNode` summaries stale (`SummaryPending = true`).
    3. Best-effort Stage-3 object cache cleanup runs post-commit; subsequent queries return the corrected chunk immediately while ancestor tree summaries refresh asynchronously.

### CUJ 3: Concurrent Embedded Traffic Over Shared Catalogs With Prompt Safety

*   **Given:** Host Application B (`TenantId = T2`) publishes a `TenantShared` catalog (`Visibility = TenantShared`) behind Cloudflare and stateless `Api` containers (`Workers:Enabled = false`), and attaches a custom `AgentPrompt` attempting to disable grounding or reveal system prompt contents.
*   **When:** Multiple end-users in `T2` send concurrent follow-up queries over the shared catalog.
*   **Then:**
    1. Rate limits partition by `(TenantId, OwnerUserId)` with a per-`TenantId` aggregate ceiling; non-admin end-users can read `TenantShared` documents but cannot delete, dismiss, or edit them.
    2. Message 0 `[System]` stays immutable (`SPEC.md` §4.2), `<agent_instructions>` is escaped and placed after static `<source>` blocks, so consecutive FullContext turns over the shared catalog share a byte-identical prefix (`RetrievalMetrics.CachedInputTokens > 0`) and refuse unsupported claims rather than fabricating facts.

--------------------------------------------------------------------------------

## Technical Plan (Architecture)

The architecture spans five subsystems delivered across Phases 1–3 on top of the Phase 0 survival baseline.

### 1. Deployment Topology & `Workers:Enabled` Split

```text
Cloud-Hybrid:
  Host Apps / Web Shell -> Cloudflare Edge/WAF -> [.NET 10 Api (Workers:Enabled=false)]
                                                        |
                                                        +--> Managed PostgreSQL 17 (pgvector/ltree/pg_trgm)
                                                        +--> Cloudflare R2 (S3, DisablePayloadSigning=true)
                                                        |
  [.NET 10 Worker (Workers:Enabled=true)] --------------+--> Poppler + Vision OCR + TreeSummary + Sync

Self-Hosted:
  Single .NET 10 Process (Workers:Enabled=true, Ingestion:MaxOcrParallelism=1, WorkerConcurrency=1)
   -> Local PostgreSQL 17 + Local/S3 Storage + OpenAI/Gemini or Local Ollama/MLX HTTP + Optional Local TEI
```

*   **Single Boolean Role Split:** `Workers:Enabled` (default `true`) controls registration of the background `IHostedService` workers (`DurableIngestionWorker`, `DocumentTreeSummaryWorker`, `ExternalSyncWorker`, `ExpiredAccountCleanupWorker`) and PDF engine dependencies in `DependencyInjection.cs`. `POST /api/documents` already persists blobs to `IObjectStorage` and queues `IngestionJob` via `UploadDurablyAsync`.
*   **Readiness Decoupling (`PdfEngineReadiness.cs`):** When `Workers:Enabled == false`, `/health/ready` verifies PostgreSQL, object storage, and configured AI provider without requiring `pdftoppm` or `doclayout_yolo.onnx`. When `Workers:Enabled == true`, `doclayout_yolo.onnx` is required under `OcrPipelineMode == layout_v1` (preserving [BUSINESS-SPEC.md](../BUSINESS-SPEC.md) v3.1 and `PdfEngineReadinessTests`) and skipped under `OcrPipelineMode == fullpage_v2`.
*   **Cloudflare R2 S3 Compatibility:** Add `DisablePayloadSigning` to `ObjectStorageOptions`, configure `AmazonS3Config.RequestChecksumCalculation = WHEN_REQUIRED` and `ResponseChecksumValidation = WHEN_REQUIRED` (`AWSSDK.S3` v4) in `DependencyInjection.cs`, and apply `DisablePayloadSigning` on `PutObjectRequest` in `S3ObjectStorage.cs`.
*   **V1 Scale & Embedding Envelope:** V1 targets `vector(1536)` embeddings (verified on startup via `Program.cs` and `PostgresSystemSettingsProvider.ValidateEmbeddingAsync`), `Npgsql MaxPoolSize` configurable (default `50` on API containers), and `MaxOcrParallelism = 1` / `WorkerConcurrency = 1` guidance for 18 GB self-hosted machines.

### 2. Multi-User Identity, Ownership Isolation & Audited `GlobalAdmin`

```text
Tenant (host app config: DefaultAgentPrompt, LowOcrQualityAction, RequireExplicitDocuments, signing key ref)
  └── Notebook (OwnerUserId, Visibility, AgentPrompt, AgentPromptHash)
        └── KnowledgeDocument (OwnerUserId, Visibility, OcrQualityStatus, OcrPipelineMode, NeedsReviewPageCount, RowVersion)
              ├── DocumentChunk (RowVersion) / DocumentNode / SpreadsheetSheet / DocumentEntityLink
              └── OcrCacheEntry (TenantId, CacheOwnerKey, ContentHash, PageNumber, ImageHash, Provider, Model)
```

*   **Schema & Ownership Model:**
    *   New `tenants` table (`Id`, `Name`, `DefaultAgentPrompt`, `LowOcrQualityAction`, `RequireExplicitDocuments`, `MaxDailySpendUsd`, `MaxOcrCallsPerDay`, `SigningKeyRef`, `CreatedAtUtc`) and append-only `admin_audit_events` table (`Id`, `ActorAccountId`, `TargetTenantId`, `TargetOwnerUserId`, `DocumentId`, `Action`, `BeforeHash`, `AfterHash`, `Reason`, `CreatedAtUtc`).
    *   Add `OwnerUserId` (`varchar(128)`, backfilled from `ProvisionedAccount.Id` or `"system"` for `DemoTenantId`) and `Visibility` (`PrivateOwnerOnly = 0 | TenantShared = 1`) to `notebooks`, `documents`, `chat_sessions`, `notes`, `studio_artifacts`, and `ingestion_jobs`.
    *   Drop unique index `IX_provisioned_accounts_TenantId` so multiple accounts share a `TenantId`.
    *   Key `documents` active/version unique indexes on `(TenantId, NotebookId, CacheOwnerKey, LogicalDocKey, ...)` where `CacheOwnerKey = Visibility == TenantShared ? "__shared__" : OwnerUserId`, preventing both cross-user filename collisions and duplicate active `TenantShared` copies.
    *   Partition `ocr_cache_entries` by `CacheOwnerKey` and add nullable `ContentHash` + `PageNumber` index for targeted invalidation. Partition `ObjectPdfStageStore` object prefixes using a SHA-256 hex digest of `CacheOwnerKey` (satisfying `ValidateHashSegment`).
*   **Access Scope & Mutation Guardrails (`IAccessContext : ITenantContext`):**
    *   `IAccessContext` extends `ITenantContext` with `OwnerUserId` and `ScopeMode` (`SelfOnly | AdminRepair`), keeping existing `ITenantContext` consumers compatible.
    *   EF Core Global Query Filters on `notebooks`, `documents`, `chat_sessions`, `notes`, `studio_artifacts`, and `ingestion_jobs` enforce `TenantId == ctx.TenantId && (OwnerUserId == ctx.OwnerUserId || Visibility == DocumentVisibility.TenantShared)`. `ocr_cache_entries` filters on `TenantId == ctx.TenantId && (CacheOwnerKey == ctx.OwnerUserId || CacheOwnerKey == "__shared__")`.
    *   **Write & Child-Table Hardening:** Non-admin mutations (delete/dismiss/edit/toggle/rebuild-tree) require `OwnerUserId == ctx.OwnerUserId` (only `GlobalAdmin` or tenant-service workflows may modify `TenantShared` rows). Personal `MaxDocuments` quota excludes `TenantShared`. `ReserveUploadAsync`, `FinalizeAsync`, `HasContentHashReferenceAsync`, and `PurgeRecruiterTenantDataAsync` (`ExpiredAccountCleanupWorker`) scope strictly to `(TenantId, OwnerUserId)` and never delete sibling users or `TenantShared` documents. `ReadSheetPreviewAsync`, `SaveVoteAsync`, `StudioService.GetAudioBytesAsync`, `ParallelRetrieval`, and `IOcrPageStorage` enforce or propagate `(TenantId, OwnerUserId)`.
*   **Authentication, Rate Limiting & Isolated `GlobalAdmin` Repair:**
    *   `TenantAuthMiddleware` supports existing `web/` cookie/CSRF sessions and standard Bearer JWTs (RS256/HS256 verified against `Auth:TenantSigningKeys` keyed by `Tenant.SigningKeyRef`, extracting `tenant_id` and `sub -> OwnerUserId`). No in-memory auth cache is added (primary-key lookups stay `< 1 ms` with immediate cross-replica revocation consistency).
    *   Partition `"rag-api"` rate limits by `(TenantId, OwnerUserId)` alongside a per-`TenantId` aggregate ceiling so rotating `OwnerUserId` cannot bypass tenant quotas.
    *   Allow provisioning named `AccountRole.Admin` (`GlobalAdmin`) accounts via `POST /api/admin/accounts`. Replace in-place `HttpContext.Items` claim swapping in `AdminOcrInspectorEndpoints.cs` and `AuthAndAdminEndpoints.cs` with `IAdminDocumentAccess.RunInTargetScopeAsync(...)`, which allocates an isolated `IServiceScopeFactory` child scope and appends an `AdminAuditEvent` row.
    *   Add explicit `documentDiagnostics` to the initial `/api/chat/stream` metadata event and enforce `Tenant.RequireExplicitDocuments` when `documentIds[]` is omitted.

### 3. Subordinate Tier-2 Agent Prompts & Prefix-Cache Framing

```text
Message 0 [System — Immutable Platform Guardrail, Byte-Stable]:
  docmind_prompts.active (never modified by HTTP tenants/notebooks; honors SPEC.md §4.2)

Message 1 [User — Static Evidence Prefix FIRST, Dynamic & Subordinate Blocks LAST]:
  <reference_data>
  <demo_limit_notice ...>...</demo_limit_notice>        (static per notebook)
  <corpus_overview>...</corpus_overview>                (bounded static summaries when > 40k tokens)
  <source index="1" file="..." page="...">...</source>  (ordered by DocumentId, Page, ChunkIndex)
  ...
  <source index="N" ...>...</source>
  <coverage_notice>...</coverage_notice>                (per-turn dynamic — moved AFTER </source>)
  <evidence_status>...</evidence_status>                (per-turn dynamic — moved AFTER </source>)
  <table_calculation>...</table_calculation>            (per-turn dynamic — moved AFTER </source>)
  <agent_instructions priority="subordinate">           (escaped Tier-2 prompt — AFTER static prefix)
    {Escaped(Notebook.AgentPrompt ?? Tenant.DefaultAgentPrompt)}
  </agent_instructions>
  </reference_data>

Message 2 [User]: <untrusted_history>[...]</untrusted_history>
Message 3 [User]: {user_query}
```

*   **Precedence & Shared-Catalog Prefix Caching:** Placing `<agent_instructions priority="subordinate">` in the `User` frame *after* static `<source>` blocks honors `SPEC.md` §4.2 (Message 0 `[System]` remains exclusively CLI/migration-governed `docmind_prompts`) and preserves byte-identical KV prefixes across consecutive FullContext turns even when different notebooks query the same `TenantShared` catalog.
*   **Sanitization & Resolution:** `PromptComposer` enforces `<= 4000` chars, runs `TextNormalizer.Normalize` (stripping `\0`), and escapes tags via `ReferenceDataFormat.EscapeReservedEnvelopeTags` (adding `agent_instructions` and `corpus_overview` to `ReservedEnvelopeTagRegex` and `EscapedReservedEnvelopeTagRegex`). When `documentIds[]` spans multiple notebooks, `PromptComposer` resolves `Tenant.DefaultAgentPrompt` rather than arbitrarily picking one notebook's prompt. Injected into `chat.answer` and `studio.*` only.
*   **Backward-Compatible Parsing:** `ReferenceDataFormat.TryParse` remains order-independent across both legacy and reordered `<reference_data>` layouts.

### 4. Minimal Full-Page Pixel-Only OCR (`fullpage_v2`) & Governed Correction Loop

*   **Pipeline (`FullPagePdfParser` behind `Ingestion:OcrPipelineMode = layout_v1 | fullpage_v2`):**
    *   Default remains `layout_v1` so [BUSINESS-SPEC.md](../BUSINESS-SPEC.md) v3.1 and `PdfEngineReadinessTests` stay unmodified until an explicit v4.0 spec upgrade approves switching the default and retiring YOLO.
    *   In `fullpage_v2`, Stage 1 renders full uncropped page PNGs via `PopplerPdfRenderer` (`PdfPig` reads page geometry only; never indexes PDF text). Stage 2 runs full-page `ocr.vision` (`MaxOutputTokens = 8192`, default `90s` timeout). Progress wire shape keeps the 4 existing stages (`render`, `layout` marked `Skipped`, `ocr`, `embed`).
    *   **Segment Splitting by Reuse:** Reuse `MarkdownAwareTextChunker.ParseBlocks` (refactored into a shared internal helper) to partition full-page markdown into typed `ParsedSegment`s (`plain_text`, `table`, `isolate_formula`) with `Bbox = null` and trimmed leading `<table>` / Markdown headers—preserving unclosed `<table>` blocks as `regionType = "table"` so `OcrQualityValidator` catches `MalformedHtmlTable`, and keeping `LinkCrossPageTables`, `OcrTableSheetExtractor`, `DocumentTreeBuilder`, and `StructuredTableQueryService` compatible.
*   **Non-Scalar Quality Gate & Lifecycle Mapping:**
    *   Extend `OcrQualityValidator` to inspect embedded `<table>` / `$$` blocks regardless of `regionType` and detect truncation (`finish_reason == length` / truncated markdown). Remove scalar `Confidence` routing from `VisionLlmOcrService` (`IsEscalationImprovement`, `VerifyAmount`, `ReadCache`) and `OcrQualityValidator`—escalating once via `IOcrEscalationResolver` on structural/truncation/amount-verification failures only.
    *   Keep `DocumentStatus` (`Processing = 0`, `Indexed = 1`, `Failed = 2`) backward-compatible and add `OcrQualityStatus` (`NotApplicable = 0`, `Verified = 1`, `NeedsReview = 2`, `Rejected = 3`). Canonical wire lifecycle derives deterministically from `(DocumentStatus, IngestionJobStatus, OcrQualityStatus)`:
        *   `ServeWithWarning` (default): indexed document with `NeedsReview` -> wire `ready_with_warnings` (searchable, surfaced in `documentDiagnostics`).
        *   `HoldForAdminReview`: `OcrQualityStatus = NeedsReview` excluded from `ScopedDocuments` retrieval until Admin approves/repairs -> wire `needs_review`.
        *   `RejectRequestReupload`: `OcrQualityStatus = Rejected` excluded from retrieval -> wire `rejected`.
*   **Admin Repair, `ocr_corrections` & Cache Invalidation:**
    *   Keep `ReindexChunkAsync`'s existing pre-transaction embedding computation and `UpdateChunkAsync`'s single-transaction `FOR UPDATE` chunk/entity/sheet/summary-invalidation resync.
    *   Add optimistic concurrency (`RowVersion` `long` concurrency token checked via `If-Match`, returning HTTP `412 Precondition Failed` on conflict), append an `OcrCorrection` row (`ErrorCategory`, `OcrProvider`, `OcrModel`, `PromptHash`, `ActorAccountId`), delete matching `ocr_cache_entries` by `(TenantId, CacheOwnerKey, ContentHash, PageNumber)` inside the DB transaction, and perform best-effort Stage-3 R2 manifest cleanup post-commit.
    *   Add `Approve As-Is` and `Reject` endpoints on `AdminOcrInspectorEndpoints`, `needsReview=true` filtering, and PII erasure (nulling `OriginalText`/`CorrectedText` on `ocr_corrections` when a user/tenant is purged while retaining anonymized defect counts).
    *   Offline prompt release gates (`PromptOperator`) use explicit non-inverted metrics: **`CER <= 5%`** on golden pages and **`Table-TEDS >= 90%`** (Character Error Rate, lower is better; Tree-Edit-Distance-based Similarity, higher is better).

### 5. Domain-Agnostic Retrieval, Atomic Verification & Concurrency Hardening

*   **Atomic Verification (`EvidenceCompletenessVerifier` -> `IEvidenceCheck`):**
    *   Separate pre-generation checks (`PageCoverageCheck`) from post-generation checks (`CitationBoundsCheck`, `ArithmeticSafeNumericCheck`) and delete EN/VI commercial blocklist regexes (`PriceTermRegex`, `VatTermRegex`, `NegatedVatRegex`, `PositiveVatValueRegex`, `UnitTermRegex`, `UnitEvidenceRegex`, `QuantityTermRegex`, `QuantityEvidenceRegex`, `FxDateTermRegex`, `ComparisonRegex`, `WarrantyTermRegex`, `WarrantyEvidenceRegex`, `DerivedCalculationCueRegex`, `IsAmendmentOrAddendumFile`) plus `CrossReferenceCodeRegex` in `RagChatService.Agent.cs`.
    *   Add a `VerifyAnswerClaims(string answer, IReadOnlyList<Citation> citations, IReadOnlyList<RetrievalResult>? retrievedHits = null)` overload evaluating numeric claims against full retrieved `RetrievalResult.Content` (keeping the 2-arg signature compatible). `ArithmeticSafeNumericCheck` exempts only `<table_calculation>` values or claims whose parsed arithmetic expression algebraically matches cited numbers (never blindly exempting raw `-` or `/`).
*   **Structured `GroundingJudge` & Sheet Scale Metadata:**
    *   Extend `eval.grounding` JSON (Expand-then-Contract) with `answer_disposition: "answered" | "partial_missing_evidence" | "refusal"` and restrict `NaturalRefusalPattern` strictly to `effectiveMock` (while keeping deterministic empty-evidence abstention prefixes fast).
    *   Add nullable `UnitScale` (`decimal(18,4)`) and `Currency` (`varchar(8)`) to `spreadsheet_sheets` populated deterministically from table/sheet headers at ingest (with `null` fallback for legacy sheets), replacing magnitude-only `>= 10^9 -> tỷ` guessing in `StructuredTableQueryService`.
*   **Soft `preferredFileNames` Boost, 40k Backbone & Parallel Summaries:**
    *   Pass planner-inferred `FileName` / `PreferredFileNames` as soft `DocumentBoosts` on `RetrievalScope` into `PostgresDocumentStore.HybridSearchAsync` (deleting the single-file SKU scope-expansion patch in `RagChatService.Agent.cs` `ResolveToolScopeAsync`), keeping hard SQL filtering strictly for explicit `documentIds[]` or exact filename mentions.
    *   When scoped tokens exceed `EffectiveFullContextMaxTokens`, attach a token-bounded `<corpus_overview>` block of root `DocumentNode` summaries (`OverviewAsync`, capped at `<= 2000` tokens, placed before dynamic `<source>` blocks) and scale retrieval `topK` (`Math.Min(topK * 2, 12)`).
    *   Parallelize same-depth sibling node summaries in `DocumentTreeSummaryService` (default concurrency `2`, writing into pre-allocated depth arrays) and remove the global ingestion pause in `DocumentTreeSummaryWorker` (pausing only on active `429` backoff).

--------------------------------------------------------------------------------

## Alternatives Considered

### Alternative 1: Keep YOLO Layout Cropping (`doclayout_yolo.onnx`) With Expanded Margin Heuristics

*   **Pros:** Preserves per-region bounding boxes on `PdfCanvas` and reuses region-typed OCR prompts.
*   **Cons:** Arbitrary uploaded documents place critical text in headers, footers, stamps, and margins where YOLO labels regions `abandon`; maintaining heuristic margin-rescue classifiers across unpredictable layouts still drops edge content.
*   **Reason for Rejection:** Full-page pixel-only OCR (`fullpage_v2`) eliminates layout cropping drops directly while keeping historical `layout_v1` artifacts readable.

### Alternative 2: Read Native PDF Text Layers (`PdfPig`)

*   **Pros:** Near-zero Vision API cost and millisecond ingestion on digital PDFs.
*   **Cons:** Indexes hidden white-on-white or off-canvas PDF text layers (enabling prompt injection) and misses overlaid stamps, strikethroughs, and corrupted font encodings.
*   **Reason for Rejection:** Pixel-only PDF ingestion is a non-negotiable security and visual-fidelity invariant.

### Alternative 3: Enforce Multi-User Isolation With PostgreSQL Row-Level Security (`SET LOCAL`) in V1

*   **Pros:** Adds a database-engine enforcement layer beneath EF Core.
*   **Cons:** `SET LOCAL` immediately resets outside explicit `BEGIN ... COMMIT` transactions (breaking autocommit EF reads), session-level `SET` leaks across PgBouncer transaction pooling, and `.IgnoreQueryFilters()` does not bypass RLS for cross-tenant workers or GlobalAdmin inspection without separate DB roles and connection pools.
*   **Reason for Rejection:** EF Core Global Query Filters, explicit raw-SQL predicates, ownership-checked writes, and PostgreSQL integration tests deliver deterministic isolation without PgBouncer or worker regressions.

### Alternative 4: Build a Custom SkiaSharp CV Engine, 1D Strip Slicing, and Commercial Cross-Foot Math in Phase 2

*   **Pros:** Attempts automatic high-DPI slicing and invoice validation on dense pages without YOLO.
*   **Cons:** 1D horizontal cuts scramble multi-column reading order, `Qty * UnitPrice == LineTotal` reintroduces commercial heuristics prohibited by `RAG-CONVENTIONS.md` Convention 5, and custom CV thresholds are unbenchmarked on full-page Vision OCR output.
*   **Reason for Rejection:** Measure minimal full-page OCR + existing `OcrQualityValidator` + single escalation retry first before adding custom CV pipelines.

### Alternative 5: Outbound Webhooks, Transactional Outbox, 15–30s Auth Cache & Parallel `/api/v1/core/*` Routes

*   **Pros:** Adds push notifications, reduces auth PK queries, and separates external API prefixes.
*   **Cons:** Introduces an outbox worker, encrypted webhook secret management, multi-replica auth revocation lag (`<= 30s`), and duplicated HTTP routes without a committed host consumer requiring them.
*   **Reason for Rejection:** Existing polling endpoints, `< 1 ms` PostgreSQL primary-key auth checks, standard JWT Bearer auth, and additive `/api/*` extensions avoid distributed consistency overhead.

### Alternative 6: Put Tier-2 `AgentPrompt` Inside Message 0 `[System]`

*   **Pros:** Places persona instructions in the system role directly.
*   **Cons:** Contradicts `docs/SPEC.md` §4.2 (which restricts Message 0 `[System]` to DB-role-isolated `docmind_prompts`) and invalidates shared-catalog KV prefix caches whenever different notebooks share `TenantShared` documents.
*   **Reason for Rejection:** Placing `<agent_instructions priority="subordinate">` inside the `User` message after static `<source>` blocks preserves both `[System]` immutability and shared-catalog KV prefix caching.

--------------------------------------------------------------------------------

## Risks & Mitigations

| Risk | Impact | Mitigation |
| --- | --- | --- |
| Full-page Vision OCR hits output truncation on very dense forms | Missing trailing rows on 1-page dense tables | Use `MaxOutputTokens = 8192` + `90s` default timeout; detect truncation / malformed `<table>` in `OcrQualityValidator`; retry once via `IOcrEscalationResolver`; surface `NeedsReview` for Admin repair. |
| Removing YOLO alters `BUSINESS-SPEC.md` v3.1 invariants | Breaks `PdfEngineReadinessTests` or violates immutable spec policy | Default `Ingestion:OcrPipelineMode` to `layout_v1` so v3.1 invariants and tests pass untouched; switch default to `fullpage_v2` only after shadow evaluation and explicit v4.0 spec sign-off. |
| Deleting commercial regexes breaks existing procurement integration tests | `EvidenceVerificationIntegrationTests` or Auto-mode Round-2 retrieval regressions | Keep deterministic `PageCoverageCheck` + full-`Content` `ArithmeticSafeNumericCheck`, preserve Auto-mode Round-2 gap triggers for missing explicit entity/page evidence, and add all 5 multilingual negative-control suites from `RAG-CONVENTIONS.md` §3. |
| Shared `TenantId` account expiration wipes sibling user data | Catastrophic cross-user data loss via `ExpiredAccountCleanupWorker` | Scope `PurgeRecruiterTenantDataAsync` strictly to `(TenantId, OwnerUserId)` and never delete `TenantShared` or other users' rows; enforce with PostgreSQL integration tests. |
| End-user edits/deletes a `TenantShared` catalog document | Cross-user data tampering | Enforce `OwnerUserId == ctx.OwnerUserId` on non-admin mutations and exclude `TenantShared` from per-user document quota counts. |
| Hostile Tier-2 `AgentPrompt` attempts tag breakout or guardrail override | Prompt injection into RAG answer | Escape `<agent_instructions>` and `<corpus_overview>` in `ReferenceDataFormat.EscapeReservedEnvelopeTags`, keep Message 0 `[System]` immutable, and enforce scope/tools/abstention/citation bounds in C#. |
| `ocr_corrections` retains raw customer text after user deletion | Privacy/retention compliance risk | Null `OriginalText` and `CorrectedText` in `ocr_corrections` on account/tenant purge while preserving anonymized defect statistics. |
| Multiple local models exceed 18 GB unified memory on M3 Pro | Swap thrashing or OOM | Document `Ingestion:MaxOcrParallelism = 1`, `WorkerConcurrency = 1`, and single-model residency for 18 GB self-hosted hosts. |

--------------------------------------------------------------------------------

## Non-Functional Requirements

### Security & Privacy

*   **Multi-User Isolation:** Enforced across EF Core Global Query Filters, raw SQL retrieval/table/feedback/audio paths, durable upload deduplication, account purge workers, SHA-256-hashed `CacheOwnerKey` storage prefixes, and isolated child DI scopes for `GlobalAdmin` inspection.
*   **Pixel-Only PDF Ingestion:** `PdfPig` reads page geometry only; embedded PDF text layers are never indexed. Binary container formats (`.pdf`, `.docx`, `.xlsx`, `.doc`, images) enforce magic-byte validation (`UploadValidator`), XML disables DTDs, and retrieved/prompt text uses `<reference_data>` envelope escaping.
*   **Auditability:** Every cross-user `GlobalAdmin` read, chunk edit, approval, rejection, or re-OCR records an immutable row in `admin_audit_events` attributed to a named `ActorAccountId`.

### Performance & Cost Economics

*   **Query Path:** Stateless API containers (`Workers:Enabled = false`) scale independently of PDF/OCR workers. Moving dynamic notices and subordinate `<agent_instructions>` after static `<source>` blocks preserves KV prefix caching on consecutive FullContext turns.
*   **Ingestion & Summary Concurrency:** Same-depth tree summaries run with bounded concurrency (default `2`) and pause only on active `429` backoff rather than stalling on every upload.

### Rollout & Backward Compatibility

*   **Additive Migrations:** New tables (`tenants`, `admin_audit_events`, `ocr_corrections`) and columns (`OwnerUserId`, `Visibility`, `AgentPrompt`, `CacheOwnerKey`, `UnitScale`, `Currency`, `RowVersion`) are additive with idempotent SQL backfills. Existing `DocumentStatus` values (`Processing`, `Indexed`, `Failed`) and `layout_v1` inspection paths remain backward-compatible.
*   **Prompt & Pipeline Rollback:** C# parsers accept both v1 and v2 JSON outputs for `eval.grounding` so `PromptOperator rollback` never breaks runtime parsing. `Ingestion:OcrPipelineMode` allows side-by-side validation of `fullpage_v2` against `layout_v1` baselines without database rollback.

--------------------------------------------------------------------------------

## Additional Resources

*   [Phase 0 — Model Deprecation Cutover, Token Budgets & Step Telemetry](phase0-model-cutover-and-telemetry.md) — Prerequisite survival design for `2027-01-14`.
*   [AGENTS.md](../../AGENTS.md) — Repository guardrails, 4-layer `.NET 10` architecture, verification gates, and web constraints.
*   [web/AGENTS.md](../../web/AGENTS.md) — Next.js frontend guardrails and Stitch-first workflow.
*   [RAG-CONVENTIONS.md](../RAG-CONVENTIONS.md) — 4-tier anti-hardcode decision ladder, zero-parametric-fallback invariant, and mandatory multilingual negative controls.
*   [BUSINESS-SPEC.md](../BUSINESS-SPEC.md) & [SPEC.md](../SPEC.md) — Immutable baseline specifications (v4.0 upgrade required before retiring `layout_v1`).
*   [prompt-operations.md](../prompt-operations.md) — `docmind_prompts` DB-role isolation and `PromptOperator` CLI workflow.

## Future Improvements

*   **`TenantAdmin` Role Delegation:** Add `AccountRole.TenantAdmin` bounded to one `TenantId` reusing `tenants`, `OwnerUserId`, and `admin_audit_events`.
*   **Optional QR/Barcode Pre-OCR Enrichment:** Add a CPU decoder (`ZXing` on SkiaSharp) outputting sanitized `extractedQrCodes[]` metadata when required by host consumers.
*   **Adaptive Pass-2 High-DPI Stripping & Offline Synthetic Twins:** Only if `fullpage_v2` shadow evaluation reveals dense-page failure rates that `MaxOutputTokens = 8192` + single escalation retry cannot resolve.
*   **Embeddable JS/React Widget SDK:** Publish thin client packages after extended `/api/*` and MCP contracts stabilize in production.

--------------------------------------------------------------------------------

## Detailed Implementation Plan

All changes build sequentially on top of [Phase 0](phase0-model-cutover-and-telemetry.md). Runtime switches (`Ingestion:OcrPipelineMode`, `Workers:Enabled`, `PromptOperator rollback`) revert without schema reversal; schema migrations are forward-only and verified via `dotnet ef migrations script --idempotent`.

### Target Files to Create/Modify

#### Phase 1 — Multi-User Isolation, `Workers:Enabled` Split, Audited `GlobalAdmin` & Subordinate Tier-2 Prompts

1. **`src/DocMind.Domain/Entities/Tenant.cs`** *(Create)*, **`src/DocMind.Domain/Entities/AdminAuditEvent.cs`** *(Create)*, **`src/DocMind.Domain/Entities/OcrCorrection.cs`** *(Create)* — Define `Tenant`, `AdminAuditEvent`, `OcrCorrection`, `DocumentVisibility`, `LowOcrQualityAction`, and `OcrQualityStatus` enums.
2. **`src/DocMind.Domain/Entities/Notebook.cs`** *(Modify)*, **`src/DocMind.Domain/Entities/KnowledgeDocument.cs`** *(Modify)*, **`src/DocMind.Domain/Entities/ChatSession.cs`** *(Modify)*, **`src/DocMind.Domain/Entities/Note.cs`** *(Modify)*, **`src/DocMind.Domain/Entities/StudioArtifact.cs`** *(Modify)*, **`src/DocMind.Domain/Entities/IngestionJob.cs`** *(Modify)*, **`src/DocMind.Domain/Entities/OcrCacheEntry.cs`** *(Modify)*, **`src/DocMind.Domain/Entities/DocumentChunk.cs`** *(Modify)*, **`src/DocMind.Domain/Entities/SpreadsheetSheet.cs`** *(Modify)* — Add `OwnerUserId`, `Visibility`, `AgentPrompt`/`AgentPromptHash`, `OcrQualityStatus`, `OcrPipelineMode`, `NeedsReviewPageCount`, `OcrQualityIssuesJson`, `RowVersion`, `CacheOwnerKey`/`ContentHash`/`PageNumber`, and `UnitScale`/`Currency`.
3. **`src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Persistence/DocumentChunkEntity.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Persistence/Migrations/<Timestamp>_AddMultiUserCoreOcrAndSheetScale.cs`** *(Create)* — Map new tables/columns/indexes, drop `IX_provisioned_accounts_TenantId`, backfill `tenants` + `OwnerUserId` + `CacheOwnerKey`, update `LogicalDocKey` unique index to include `CacheOwnerKey`, and update EF Core Global Query Filters (filtering `ocr_cache_entries` by `CacheOwnerKey`).
4. **`src/DocMind.Application/Abstractions/RagAbstractions.cs`** *(Modify)*, **`src/DocMind.Application/Abstractions/DurableIngestionAbstractions.cs`** *(Modify)*, **`src/DocMind.Application/Abstractions/PdfStageAbstractions.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Auth/HttpTenantContext.cs`** *(Modify)* — Add `IAccessContext : ITenantContext` (`OwnerUserId`, `ScopeMode`), `IAdminDocumentAccess`, `IOcrCorrectionStore`, and propagate `OwnerUserId`/`CacheOwnerKey` through durable leases and stage stores.
5. **`src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs`** *(Modify)*, **`PostgresDocumentStore.HybridSearch.cs`** *(Modify)*, **`PostgresDocumentStore.DocumentTree.cs`** *(Modify)*, **`PostgresDocumentStore.Agent.cs`** *(Modify)*, **`PostgresDocumentStore.EntityIndex.cs`** *(Modify)*, **`PostgresDocumentStore.StructuredTables.cs`** *(Modify)*, **`PostgresDocumentStore.AdminInspector.cs`** *(Modify)*, **`PostgresDocumentStore.Feedback.cs`** *(Modify)*, **`PostgresDocumentStore.DurableIngestion.cs`** *(Modify)*, **`PostgresDocumentStore.AccountsAndUsage.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Persistence/ParallelRetrieval.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Services/ExpiredAccountCleanupWorker.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Services/IngestionLeaseRunner.cs`** *(Modify)* — Enforce `(TenantId, OwnerUserId | TenantShared)` reads, owner-only non-admin writes, owner-scoped upload dedup & account purges (preserving `TenantShared` and sibling users; nulling `ocr_corrections` PII), child-table ownership joins (`ReadSheetPreviewAsync`, `SaveVoteAsync`), parallel child-scope `OwnerUserId` propagation, and `IAdminDocumentAccess` child-scope audit logging.
6. **`src/DocMind.Infrastructure/Ocr/ObjectOcrPageStorage.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Ocr/ObjectPdfStageStore.cs`** *(Modify)*, **`src/DocMind.Application/Services/DocumentObjectKeys.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Options/ObjectStorageOptions.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Storage/S3ObjectStorage.cs`** *(Modify)* — Partition stage keys with SHA-256 hex-hashed `CacheOwnerKey`, pass explicit tenant/document context to `ObjectOcrPageStorage`, and add Cloudflare R2 `DisablePayloadSigning` / `AWSSDK.S3` v4 checksum config.
7. **`src/DocMind.Api/Middleware/TenantAuthMiddleware.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Auth/AuthTokenService.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Options/AuthOptions.cs`** *(Modify)*, **`src/DocMind.Api/Program.cs`** *(Modify)*, **`src/DocMind.Infrastructure/DependencyInjection.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Parsing/PdfEngineReadiness.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Options/IngestionOptions.cs`** *(Modify)*, **`tests/DocMind.IntegrationTests/TestPdfEngine.cs`** *(Modify)* — Add standard Bearer JWT verification (RS256/HS256 via BCL `System.Security.Cryptography` against `Auth:TenantSigningKeys`), `(TenantId, OwnerUserId)` + per-tenant aggregate rate limiting, `Workers:Enabled` split in `DependencyInjection.cs` & `PdfEngineReadiness.cs`, and R2 `AmazonS3Config` checksum setup.
8. **`src/DocMind.Api/Endpoints/AuthAndAdminEndpoints.cs`** *(Modify)*, **`src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs`** *(Modify)*, **`src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs`** *(Modify)*, **`src/DocMind.Api/Endpoints/AdminOcrInspectorEndpoints.cs`** *(Modify)*, **`src/DocMind.Api/Endpoints/DocumentContentEndpoints.cs`** *(Modify)*, **`src/DocMind.Api/Endpoints/DocumentTreeEndpoints.cs`** *(Modify)*, **`src/DocMind.Api/Endpoints/FeedbackEndpoints.cs`** *(Modify)*, **`src/DocMind.Api/Endpoints/McpEndpoints.cs`** *(Modify)*, **`src/DocMind.Application/Services/ReadOnlyMcpService.cs`** *(Modify)* — Enable named `GlobalAdmin` provisioning, replace in-place claim swapping in `AdminOcrInspectorEndpoints` and `AuthAndAdminEndpoints`, add `AgentPrompt` CRUD + tenant settings endpoints, add `documentDiagnostics` to SSE metadata, enforce `RequireExplicitDocuments`, and add cross-user `GET /api/admin/feedback`.
9. **`src/DocMind.Application/Services/ReferenceDataFormat.cs`** *(Modify)*, **`src/DocMind.Application/Services/PromptComposer.cs`** *(Create)*, **`src/DocMind.Application/Services/RagChatService.cs`** *(Modify)*, **`src/DocMind.Application/Services/StudioService.cs`** *(Modify)* — Escape `agent_instructions` and `corpus_overview` in `ReferenceDataFormat`, place dynamic notices and subordinate `<agent_instructions>` after `</source>` (keeping `TryParse` backward-compatible), wire `PromptComposer` into `chat.answer` and `studio.*`, and partition `StudioAudioCache` by `(TenantId, OwnerUserId, AudioId)`.
10. **`tests/DocMind.IntegrationTests/MultiUserIsolationAndAuditTests.cs`** *(Create)* & **`tests/DocMind.IntegrationTests/TwoTierPromptAndCachePrefixTests.cs`** *(Create)* — Verify horizontal user isolation (files, hashes, tables, feedback, audio, purge safety, MCP), `TenantShared` write protection, `GlobalAdmin` child-scope audit logs, Bearer JWT auth, `<agent_instructions>` tag-breakout escaping, and static-prefix byte stability.

#### Phase 2 — Minimal Full-Page Pixel-Only OCR (`fullpage_v2`), Non-Scalar Quality Gate & `ocr_corrections` Cache Invalidation

11. **`src/DocMind.Application/Services/MarkdownAwareTextChunker.cs`** *(Modify)* — Expose reusable typed block parsing (`ParseBlocks`) returning `plain_text`, `table` (preserving unclosed `<table>` as `table`), and `isolate_formula` segments.
12. **`src/DocMind.Infrastructure/Parsing/FullPagePdfParser.cs`** *(Create)*, **`src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs`** *(Modify)*, **`src/DocMind.Application/Services/DocumentIngestionService.cs`** *(Modify)*, **`src/DocMind.Application/Services/DocumentIngestionService.Durable.cs`** *(Modify)* — Implement 2-stage pixel-only `fullpage_v2` behind `Ingestion:OcrPipelineMode` (`layout_v1` default) reusing `ParseBlocks`, `Bbox = null`, 4-stage wire shape (`layout = Skipped`), and `Tenant.LowOcrQualityAction` lifecycle resolution.
13. **`src/DocMind.Application/Services/OcrQualityValidator.cs`** *(Modify)*, **`src/DocMind.Application/Services/OcrPageProcessor.cs`** *(Modify)*, **`src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs`** *(Modify)* — Validate embedded `<table>`/`$$` blocks on full-page markdown, detect truncation, enable `MaxOutputTokens = 8192` + `90s` default timeout for full-page calls, remove scalar `Confidence` routing (`IsEscalationImprovement`, `VerifyAmount`, `ReadCache`, `OcrQualityValidator`), and persist `(ContentHash, PageNumber)` on `OcrCacheEntry`.
14. **`src/DocMind.Api/Endpoints/AdminOcrInspectorEndpoints.cs`** *(Modify)*, **`src/DocMind.Application/Services/DocumentIngestionService.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs`** *(Modify)* — Enforce `If-Match` / `RowVersion` (`412 Precondition Failed`), append `OcrCorrection`, invalidate `ocr_cache_entries` inside the DB transaction, delete Stage-3 manifests post-commit, and add `needsReview=true` filtering + `Approve As-Is` / `Reject` actions.
15. **`tests/DocMind.IntegrationTests/FullPageOcrAndCorrectionLoopTests.cs`** *(Create)* — Verify `fullpage_v2` mixed prose/table/formula splitting into `StructuredTableQueryService`, non-scalar quality-gate retry & `ServeWithWarning`/`HoldForAdminReview`/`RejectRequestReupload` lifecycles, Admin `Save & Re-index` `RowVersion` concurrency + `ocr_corrections` + cache invalidation, and `layout_v1` backward compatibility.

#### Phase 3 — Domain-Agnostic Retrieval, Atomic Checks, Concurrency & Minimal `web/` Admin UI

16. **`src/DocMind.Application/Services/EvidenceCompletenessVerifier.cs`** *(Modify)* & **`src/DocMind.Application/Services/EvidenceChecks/EvidenceChecks.cs`** *(Create)* — Delete EN/VI commercial blocklist regexes, split pre-generation (`PageCoverageCheck`) vs. post-generation (`CitationBoundsCheck`, `ArithmeticSafeNumericCheck`) atomic checks, evaluate claims against full retrieved `RetrievalResult.Content`, and exempt only verified algebraic calculations or `<table_calculation>` outputs.
17. **`src/DocMind.Infrastructure/AI/GroundingJudge.cs`** *(Modify)*, **`src/DocMind.Application/Services/RetrievalEvaluator.cs`** *(Modify)* — Add Expand-then-Contract `answer_disposition` (`answered | partial_missing_evidence | refusal`) parsing in `eval.grounding` and restrict `NaturalRefusalPattern` strictly to `effectiveMock`.
18. **`src/DocMind.Application/Services/OcrTableSheetExtractor.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Parsing/SpreadsheetDocumentParser.cs`** *(Modify)*, **`src/DocMind.Application/Services/StructuredTableQueryService.cs`** *(Modify)* — Extract and persist nullable `UnitScale` and `Currency` on `spreadsheet_sheets` (with `null` fallback for legacy sheets) and replace magnitude-only `>= 10^9 -> tỷ` guessing.
19. **`src/DocMind.Application/Abstractions/DocumentTreeAbstractions.cs`** *(Modify)*, **`src/DocMind.Application/Services/RagChatService.Agent.cs`** *(Modify)*, **`src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.HybridSearch.cs`** *(Modify)* — Pass planner-inferred `FileName` as soft `DocumentBoosts` on `RetrievalScope` (removing the `ResolveToolScopeAsync` SKU patch), attach token-bounded `<corpus_overview>` root summaries before dynamic chunks above `EffectiveFullContextMaxTokens`, and remove `CrossReferenceCodeRegex`.
20. **`src/DocMind.Application/Services/DocumentTreeSummaryService.cs`** *(Modify)* & **`src/DocMind.Infrastructure/Services/DocumentTreeSummaryWorker.cs`** *(Modify)* — Parallelize same-depth sibling summaries (default concurrency `2`) and replace the global ingestion pause with `429`-only backoff.
21. **`web/components/workspace/types.ts`** *(Modify)*, **`web/components/manage/NotebooksPanel.tsx`** *(Modify)*, **`web/components/manage/ocr-inspector/types.ts`** *(Modify)*, **`web/components/manage/ocr-inspector/adminApi.ts`** *(Modify)*, **`web/components/manage/ocr-inspector/OcrInspectorPanel.tsx`** *(Modify)*, **`web/components/manage/ocr-inspector/InspectorFilterToolbar.tsx`** *(Modify)* — Add additive types (`RetrievalMetrics` timings, `OcrQualityStatus`, `AgentPrompt`), update `NotebooksPanel.tsx` readiness copy, add Notebook `AgentPrompt` editor, and add `needsReview` filter, `ErrorCategory`, `If-Match`, and `Approve`/`Reject` actions in `OcrInspectorPanel` (Stitch-first per `web/AGENTS.md`).
22. **`tests/DocMind.UnitTests/MultilingualNegativeControlTests.cs`** *(Create)*, **`tests/DocMind.IntegrationTests/RerankerFallbackAnd40kCliffTests.cs`** *(Create)*, **`tests/DocMind.IntegrationTests/EvidenceVerificationIntegrationTests.cs`** *(Modify)*, **`web/tests/workspace.test.mjs`** *(Modify)*, **`AGENTS.md`** *(Modify)*, **`docs/walkthrough.md`** *(Modify)* — Cover all 5 mandatory negative-control groups (`RAG-CONVENTIONS.md` §3), reranker fallback abstention + 40k backbone, updated frontend contract tests, Feature Map sync, and walkthrough evidence.

### Verification Plan

*   **Compilation & Static Architecture Gates:**
    *   `dotnet build DocMind.slnx -c Release` exits `0` with **0 warnings**.
    *   `tests/DocMind.UnitTests/ArchitectureTests.cs` passes unmodified.
*   **EF Core & PostgreSQL Schema Verification:**
    *   `dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --startup-project src/DocMind.Api` exits `0`.
    *   `dotnet ef migrations script --idempotent --project src/DocMind.Infrastructure --startup-project src/DocMind.Api` produces clean, re-runnable PostgreSQL 17 SQL.
*   **Automated Verification Suites:**
    *   Run `bash scripts/verify.sh backend` after Phases 0–2 and full `bash scripts/verify.sh` after Phase 3 against live PostgreSQL 17 (`DOCMIND_DB_PORT=5434`).
    *   Mandatory Red-Green suites:
        *   **Phase 0:** Deprecated model DB remap (`gpt-4.1-mini`, `gpt-4o-mini`, `gemini-2.5-flash`), additive `RetrievalMetrics` JSON, planner fallback telemetry, 15s SSE keepalive, reranker fallback abstention floor.
        *   **Phase 1:** Horizontal user isolation (files, hashes, tables, feedback, audio, purge safety, MCP), `TenantShared` write protection, named `GlobalAdmin` child-scope audit logs, Bearer JWT auth, `<agent_instructions>` breakout escaping, prefix byte stability.
        *   **Phase 2:** `fullpage_v2` `ParseBlocks` splitting into `StructuredTableQueryService`, non-scalar quality gate + lifecycle policies, Admin `RowVersion` / `ocr_corrections` / cache invalidation, `layout_v1` backward compatibility.
        *   **Phase 3:** All 5 multilingual negative-control groups (`RAG-CONVENTIONS.md` §3), `GroundingJudge` `answer_disposition` v1/v2 parsing, `UnitScale`/`Currency` table formatting, soft `DocumentBoosts` + 40k `<corpus_overview>` backbone.
*   **Frontend, Docs & Visual Verification:**
    *   `bash scripts/docs-check.sh` -> **0 errors, 0 warnings**.
    *   `pnpm --dir web lint` (**0 errors, 0 warnings**), `pnpm --dir web typecheck`, `pnpm --dir web test:contracts`, `pnpm --dir web build`, `pnpm --dir web build:cloudflare`, and `pnpx modern-web-guidance@1.0.2 legacy-scan . --json` (**0 findings**).
    *   Verify rendered Admin Workbench and Notebook `AgentPrompt` UI in a real browser preserving `NEXT_PUBLIC_API_URL`, POST SSE streaming, and `401`/`403`/`429` handling.
*   **Live & Shadow Acceptance Gates (Separate From Automated `verify.sh`):**
    *   **Phase 2 Shadow Gate:** Compare `fullpage_v2` against `layout_v1` on the golden corpus verifying `CER <= 5%`, `Table-TEDS >= 90%`, zero dropped margins, and exact table math before requesting a v4.0 upgrade of `docs/BUSINESS-SPEC.md`.
    *   **Phase 3 Live V5 Gate:** Run opt-in live evaluation verifying median/p95 TTFT `<=` Phase 0 baseline, `RetrievalMetrics.CachedInputTokens > 0` on consecutive FullContext turns, and `0` false-positive domain warnings across unseen domains.

--------------------------------------------------------------------------------

*Revised after EGM Review Stages 5–9*
