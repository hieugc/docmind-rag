# DocMind RAG — Live Feature Inventory & Verification Matrix

> **Document Role:** Living engineering inventory of implemented capabilities, runtime configuration surfaces, verification status, and known external/live gaps.
> **Immutable Baselines:** Canonical product rules remain untouched in [BUSINESS-SPEC.md](BUSINESS-SPEC.md) (v3.1 invariants) and [SPEC.md](SPEC.md) (v2.x/v3.0 technical specification). Execution logs live in [walkthrough.md](walkthrough.md).

---

## 1. AI, Embeddings & Cost Policy

| Capability | Current Implementation | Configuration | Verification Status |
| --- | --- | --- | --- |
| **Chat & Vision OCR Provider (`IChatClient`)** | Multi-provider OpenAI-compatible client (`OpenAI`, `Gemini`, `Ollama`, `Mock`) + bounded retry client | `Ai:Provider`, `Ai:ApiKey`, `Ai:BaseUrl`, `Ai:ChatModel` | **Tested (`Mock` / scripted); Live `$0` Ollama passed on `offline-routing-drill.pdf`; Paid OpenAI/Gemini OCR benchmarks pending** |
| **Decoupled Cheapest OpenAI Embedding (`IEmbeddingGenerator`)** | Resolved independently via `EmbeddingOptions` + `ResolvedEmbeddingSettings`: defaults live runs to **`OpenAI` `text-embedding-3-small`** (\$0.02/1M input tokens standard, \$0.01 Batch, 1,536 dims matching `vector(1536)`), even when Vision/Chat switches to Gemini or Ollama. Preserves `MockEmbeddingGenerator` when `Ai:Provider=Mock`. | `Embedding:Provider` (default `OpenAI`), `Embedding:Model` (`text-embedding-3-small`), `Embedding:ApiKey` (fallback `Ai:ApiKey` only when `Ai:Provider=OpenAI`), `Embedding:Dimensions` (`1536`), `Embedding:RequestDimensions`, `Embedding:ContextualPrefix` | **PostgreSQL integration tested (`SystemSettingsTests` verifies split Gemini OCR + OpenAI embedding routing and fail-fast missing key guard)** |
| **Per-Region Versioned Prompts** | 15 versioned tasks in PostgreSQL (`docmind_prompts.*`) incl. `ocr.vision.{text,table,formula,figure}` + `PromptOperator` CLI + strict draft-vs-active comparison before publish/rollback | `ConnectionStrings:PromptOperator`, `Prompts:RefreshSeconds` | **PostgreSQL integration tested (`PromptRegistryTests`, `PromptBaselineTests`)** |

---

## 2. Document Ingestion, Layout Pipeline & Storage

| Capability | Current Implementation | Entry Points & Config | Verification Status |
| --- | --- | --- | --- |
| **Single Fail-Fast PDF Pipeline** | `PopplerPdfRenderer` (`pdftoppm -scale-to`) -> `OnnxDocLayoutDetector` (`doclayout_yolo.onnx`, dynamic `[-1,-1,-1]` & `[1,N,6]` support, filters `abandon`/`header`/`footer`) -> `XyCutReadingOrder` -> granular SHA-256 `OcrCacheEntry` -> batched `VisionLlmOcrService` -> `MarkdownAwareTextChunker` | `LayoutDecoupledPdfParser`, `PdfEngineReadiness` (`503 OCR_ENGINE_UNAVAILABLE`), DB overrides in `system_settings` | **Tested (`LayoutDecoupledPdfParserTests`, `PdfEngineReadinessTests`, `TimeClocksLayoutTests`); Live Poppler + ONNX + Ollama passed on sample PDF; full 8-page `time-clocks.pdf` Vision OCR hardening open** |
| **Multi-Format Ingestion** | `.md`/`.txt` (`MarkdownAndTextParser`), `.docx` (`DocxDocumentParser`), `.doc` (`LegacyDocParser`), `.xml` with XPath (`XmlDocumentParser`), `.xlsx`/`.csv` (`SpreadsheetDocumentParser`), images (`ImageDocumentParser`), chunk sizes via `ChunkingPolicy` (`ChunkMaxChars=800`, `ChunkOverlapChars=150`) | `IngestionOptions:ChunkMaxChars`, `IngestionOptions:ChunkOverlapChars`, `DocumentIngestionService` | **Tested (`IngestionSecurityTests`, `SystemSettingsTests`); `LegacyDocUsesRealConverter` requires host LibreOffice (`soffice`)** |
| **Input & Cost Security** | Magic-byte checks (`UploadValidator`), XXE (`DtdProcessing.Prohibit`), Zip-Bomb budgets, per-file/daily `OcrIngestionScope` quotas, indirect prompt-injection framing | `IngestionOptions`, `ProvisionedAccount` | **Tested (`SecurityAndIdempotencyTests`, `PostgresIngestionSecurityTests`)** |
| **Durable Workers, Versioning & Assets** | PostgreSQL `FOR UPDATE SKIP LOCKED` job leases, per-page checkpoints (`PdfCheckpoints`), versioned `IsActive` activation, `POST /api/documents/{id}/reprocess`, tenant-scoped `IObjectStorage` (`Local` / `S3` MinIO) | `DurableIngestionWorker`, `DurableDocumentIngestion`, `ObjectOcrPageStorage` | **Tested (`DurableStorageTests`); MinIO test runs when `DOCMIND_TEST_MINIO` is provided** |

---

## 3. Retrieval, Chat, Studio, Evaluation & Inspector

| Capability | Current Implementation | Entry Points & Config | Verification Status |
| --- | --- | --- | --- |
| **Hierarchical Tree & Hybrid Retrieval** | `document_nodes` (`ltree` GiST + `ParentId`), bottom-up `DocumentTreeSummaryWorker`, scoped subtree chat (`selectedNodeIds`), `pgvector` cosine + Vietnamese `immutable_unaccent` GIN FTS (`RRF`), optional `pg_trgm` CJK index | `PostgresDocumentTreeStore`, `PostgresDocumentStore`, `RagChatService` | **Tested (`DocumentTreeTests`, `RetrievalQualityTests`, `ChatSessionScopeTests`)** |
| **Full-Context Fast Path & Cross-Encoder Reranking** | Skips Top-K truncation & reranker when active scoped chunks fit token budget (`FullContextMaxTokens = 40000`); `HttpCrossEncoderReranker` (`TEI`/`Jina`/`Cohere`) auto-selected when `Rerank:Endpoint` is configured with fallback to hybrid order | `Rag:FullContextMaxTokens`, `Rerank:Provider`, `Rerank:Endpoint`, `Rerank:Api`, `Rerank:Model`, `Rerank:TimeoutMs` | **Tested (`RagPipelineApiTests`, `ContextualRetrievalTests`); Live external TEI/Jina/Cohere endpoints unverified** |
| **Deterministic Spreadsheet Querying** | Profiled structured rows + exact SQL/filter evaluator (`SUM`, `COUNT`, `AVG`, `WHERE`, `GROUP BY`) returning exact row-range citations without model arithmetic | `StructuredTableQueryService`, `PostgresDocumentStore` | **Tested (`RetrievalQualityTests`)** |
| **Studio, Audio Overview & Notes Loop** | Grounded `Summary`, `FAQ`, `StudyGuide`, `Mindmap` (`Mermaid`), two-host Audio script + TTS (`OpenAiAudioSynthesizer`), bidirectional `Chat -> Note -> Pinned Source` | `StudioService`, `StudioAndNotesEndpoints` | **Tested; TTS audio synthesis runs live only when native `OpenAI` key is configured** |
| **RAG Evaluation & Admin OCR Inspector** | 6 KPIs (`Recall@K`, `MRR`, `AvgRetrievalMs`, `Faithfulness`, `CitationAccuracy`, Judge coverage), per-page `preview.png` & `layout-debug.json` capture, interactive `<canvas>` bounding boxes, XY-Cut vs ONNX order toggle, per-page Re-OCR & chunk edit | `/api/eval/run(s)`, `/api/admin/ocr-inspector/*`, `/manage?tab=ocr`, `/manage?tab=eval` | **Tested (`AdminOcrInspectorTests`, `ocrInspector.test.mjs`); Chromium visual check passed** |

---

## 4. Runtime Administration, Auth & Guided UX (`web/`)

| Capability | Current Implementation | Entry Points & Config | Verification Status |
| --- | --- | --- | --- |
| **Dynamic Runtime Settings & AI Diagnostics (`system_settings`)** | Global Admin-only `system_settings` PostgreSQL table (`Id=1`) + `ISystemSettingsProvider` overriding OCR, Layout, `InspectorListLimit`, and **`DefaultMaxDocumentsPerAccount` (`10`)** with automatic `.env` fallback and one-click Reset; Admin **"Test AI & Embedding"** connectivity probe + safe HTTP status code logging on Vision OCR failures | `/api/admin/settings` (`GET`, `PUT`, `/reset`, `POST /test-ai`), `/manage?tab=settings` (`SettingsPanel.tsx`) | **Tested (`SystemSettingsTests`, `AdminOcrInspectorTests`, `ocrInspector.test.mjs`)** |
| **Multi-Tenant Auth, Quotas & Unified `/login`** | `Enforced` (default in `.env.local`) or `DemoBypass` auth with **Unified `/login`** (User Email+Password via PBKDF2-SHA256 `POST /api/auth/login`, Invite Token `POST /api/auth/redeem`, Admin Key `POST /api/auth/admin/login` -> signed `HttpOnly` `docmind_token` cookie), Admin-only account provisioning (`/manage?tab=accounts`, default `10` docs), `10`-file cap enforced across provisioned users & `DemoBypass` (`documentsUsed` in `/api/auth/me`) | `TenantAuthMiddleware`, `PasswordHasher`, `DbQuotaService`, `/login`, `/invite`, `/manage?tab=accounts`, `useAdminAuth.ts` | **Tested (`AuthLoginTests`, `SystemSettingsTests`, `workspace.test.mjs`, `ocrInspector.test.mjs`)** |
| **Multi-File Async Upload Queue** | Shared non-blocking `enqueueFilesInQueue` (`/` & `/manage?tab=notebooks`, `multiple` enabled): sequentially enqueues `POST /api/documents` (`202 Accepted`) while polling `GET /api/jobs/{jobId}` concurrently across queued files; per-item `429`/validation error isolation without blocking remaining uploads | `uploadQueue.ts`, `notebookUpload.ts`, `useWorkspace.ts`, `TreeSourcesPanel.tsx`, `NotebooksPanel.tsx` | **Tested (`workspace.test.mjs`, Playwright Chromium live verification)** |
| **Interactive Onboarding (`driver.js`)** | Step-by-step guided tour across Workspace `/` (`Notebook -> Tree Sources/Upload -> Chat/Studio -> Manage`) and Management Console `/manage` (`Tabs -> OCR Inspector -> Settings`), auto-runs once (`localStorage`) + replay button `Guide` | `driver.js`, `AppTourButton.tsx`, `onboardingTours.ts` | **Lint/Build/`legacy-scan` clean (`0` findings); verified in headless Chromium** |

---

## 5. Known Open Decisions & Deferred Items

- **Embedding & Query Caching ([SPEC.md §3](SPEC.md#open-decisions-and-outstanding-work)):** `OcrCacheEntry` caches Vision OCR region outputs, whereas an `EmbeddingCache` table (caching text embeddings across re-ingests) and semantic query cache remain deferred pending retention/eviction policy decisions.
- **Live Paid Provider & External Tool Coverage:** Paid Vision OCR benchmarks (`gpt-6-luna`, `gemini-3.8-flash`), external reranker HTTP endpoints, full 8-page `time-clocks.pdf` OCR tuning (`{i}` LaTeX Markdown edge cases + column precedence), and host LibreOffice `.doc` conversion remain separate from mocked CI/verify gates.
