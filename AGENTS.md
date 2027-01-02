# DocMind RAG — Agent & Development Rules

These rules govern all design, backend, frontend, and documentation work in `docmind-rag`.

> **Web guardrail:** ANY task touching `web/` MUST explicitly read [web/AGENTS.md](web/AGENTS.md) and [.agents/skills/stitch-nextjs-ui/SKILL.md](.agents/skills/stitch-nextjs-ui/SKILL.md) first, even when started from the repository root. Non-negotiable web invariants:
> 1. Package manager is `pnpm@12.4.2` (see `web/package.json`).
> 2. `pnpm lint` reports 0 errors and 0 warnings.
> 3. `modern-web-guidance legacy-scan` reports 0 findings.
> 4. Preserve `NEXT_PUBLIC_API_URL`, the POST SSE stream, and `401`/`403`/`429` handling.

## 1. Execution Modes

There are two modes. Interactive Mode is the default. Autonomous Loop Mode applies only when the prompt contains `[LOOP_MODE]`.

### Interactive Mode (default — Antigravity App / Chat)

For non-trivial features, refactors, UI changes, or architecture tasks (unless the user explicitly asks for a quick lookup, status check, or pure Q&A), follow `Clarify -> Plan -> Execute -> Verify -> Local commit only`:

1. **Clarify (`/grill-me`):** Explore the codebase (`README.md`, `docs/BUSINESS-SPEC.md`, `docs/SPEC.md`, and relevant source files) first, then ask **one question at a time** via `ask_question` (recommended option first) until design decisions are aligned.
2. **Plan (`/plan`):** Write `implementation_plan.md` (`RequestFeedback: true`, `UserFacing: true`) and wait for explicit user approval before editing code.
3. **Execute & Verify (`/goal`):** Implement the approved plan, run `bash scripts/verify.sh` (`backend` for Phases 1–2, full for Phase 3), check rendered UI when `web/` changes, update [docs/walkthrough.md](docs/walkthrough.md), and stage/commit locally once gates pass.
   - **Never push automatically.** Every `git push` to `origin` needs explicit user approval.
   - Keep approved work on `main` locally and on `origin`; pushing migrations, security/auth changes, or multi-file refactors requires explicit approval.

### Autonomous Loop Mode (prompt contains `[LOOP_MODE]`)

- Skip interactive `/grill-me` and `/plan` pauses. The `acceptance` criteria in the task JSON are the pre-approved spec.
- Execute ONLY the single assigned task within `allowed_paths`.
- Run the task's `verify_cmd`, then stop. Do not commit and do not push; the outer harness commits (see [Agent Setup](docs/AGENT-SETUP.md#outer-harness-loop)).
- If the task is ambiguous or needs edits outside `allowed_paths`, stop and report instead of guessing.

### Guardrails & 7-Step Execution Checklist (both modes)

- **Immutable Business Specs:** [docs/BUSINESS-SPEC.md](docs/BUSINESS-SPEC.md) and [docs/SPEC.md](docs/SPEC.md) are read-only reference invariants. Never modify them during routine bugfixes, refactors, or phase updates; only update them when the user explicitly instructs a new versioned upgrade. Record change and test evidence in [docs/walkthrough.md](docs/walkthrough.md).
- **7-Step Checklist:**
  1. **Bootstrap:** Check `git status` and `git diff`, verify `.env.local` and secrets are untracked, and load ONLY `2–3` phase-matched skills (never dump all 6 skills into one session; see [Agent Setup](docs/AGENT-SETUP.md#phase-scoped-skill--mcp-matrix)).
  2. **Trace Real Code:** Use the Feature Map below; trace `DocMind.Api/Endpoints -> Application -> Infrastructure/DependencyInjection.cs -> web/`. Keep `TenantId` filters, quota checks (`OcrIngestionScope`, `IQuotaService`), and inward layer dependencies (`Domain <- Application <- Infrastructure <- Api`).
  3. **Plan:** Lock exact file scope, API/DTO contracts (`web/components/workspace/types.ts`), and EF migration impact before editing.
  4. **True Red Test:** Test the public contract (interface method or HTTP endpoint) with deterministic fakes; it must compile cleanly and fail on `Assert` before implementing. Compile errors do NOT count as Red. Mark `Red = N/A` only for pure docs, config, visual, or refactor tasks, and state why.
  5. **Minimal Green:** Write the smallest scoped change using deterministic AI/PDF fakes where needed (no live AI API calls or `.onnx` downloads in automated tests). NEVER delete, skip, or weaken existing tests to force a pass. Add comments only for non-obvious *Why* (concurrency, retry/quota ordering, security invariants, external quirks) or public contract XML docs.
  6. **Verify Gate, Process Hygiene & Protected Files:** Never modify or weaken `.githooks/` or `tests/DocMind.UnitTests/ArchitectureTests.cs`. Always check target service ports (`5080`, `3000`, `docker compose db`) before starting or after updating `DocMind.Api` / `web/`: stop any stale process belonging to `docmind-rag` (or launched in this session) and start the updated build cleanly; never kill unrelated projects' processes or containers on foreign ports (report or switch ports instead). Run `bash scripts/verify.sh backend` (Phases 1–2) or `bash scripts/verify.sh` (Phase 3) with `0` Release build warnings (requiring either `DOCMIND_TEST_POSTGRES` or the running `docker compose` `db` container). For EF migrations: run `dotnet ef migrations has-pending-model-changes` and `dotnet ef migrations script --idempotent`. For `web/`: Stitch first, `pnpm lint` = 0 warnings, `legacy-scan` = 0 findings, and real browser verification.
  7. **Audit & Handoff:** Check `git diff --stat` (no scope creep or secrets), append exact commands, pass/fail/skip counts, and residual risks or live-acceptance gaps to [docs/walkthrough.md](docs/walkthrough.md). Never claim full completion when live acceptance is still pending.

### Feature Map

| Feature | Backend Entry | Application / Infra | Frontend Entry | Tests |
| --- | --- | --- | --- | --- |
| Readiness & Health | `src/DocMind.Api/Endpoints/OperationalProbes.cs` | `src/DocMind.Infrastructure/Parsing/PdfEngineReadiness.cs`, `src/DocMind.Infrastructure/DependencyInjection.cs` | `web/components/manage/NotebooksPanel.tsx` | `tests/DocMind.IntegrationTests/PdfEngineReadinessTests.cs`, `tests/DocMind.IntegrationTests/PostgresIngestionSecurityTests.cs` |
| Auth & Quotas | `src/DocMind.Api/Endpoints/AuthAndAdminEndpoints.cs`, `src/DocMind.Api/Endpoints/AdminSettingsEndpoints.cs`, `src/DocMind.Api/Endpoints/ExchangeRateEndpoints.cs`, `src/DocMind.Api/Middleware/TenantAuthMiddleware.cs` | `src/DocMind.Infrastructure/Auth/HttpTenantContext.cs`, `src/DocMind.Infrastructure/Auth/AdminDocumentAccess.cs`, `src/DocMind.Infrastructure/Auth/AuthTokenService.cs`, `src/DocMind.Infrastructure/Auth/DbQuotaService.cs`, `src/DocMind.Infrastructure/Options/AuthOptions.cs`, `src/DocMind.Application/Services/OcrIngestionScope.cs`, `src/DocMind.Infrastructure/Persistence/PostgresSystemSettingsProvider.cs`, `src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.TenantsAndAudit.cs`, `src/DocMind.Infrastructure/Persistence/PostgresExchangeRateStore.cs` | `web/app/invite/page.tsx`, `web/components/manage/AccountsPanel.tsx`, `web/components/manage/SettingsPanel.tsx` | `tests/DocMind.IntegrationTests/SecurityAndIdempotencyTests.cs`, `tests/DocMind.IntegrationTests/MultiUserIsolationAndAuditTests.cs`, `tests/DocMind.IntegrationTests/Phase0ModelCutoverTelemetryTests.cs`, `tests/DocMind.IntegrationTests/SystemSettingsTests.cs`, `tests/DocMind.IntegrationTests/OcrPageCapSyncTests.cs` |
| PDF & Multi-Format Ingestion | `src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs`, `src/DocMind.Api/Endpoints/AdminOcrInspectorEndpoints.cs`, `src/DocMind.Api/Endpoints/ExternalSyncEndpoints.cs`, `src/DocMind.Api/Security/UploadValidator.cs` | `src/DocMind.Application/Services/DocumentIngestionService.cs`, `src/DocMind.Application/Services/DocumentIngestionService.Durable.cs`, `src/DocMind.Application/Services/AdaptiveStructureChunker.cs`, `src/DocMind.Application/Services/ExternalUrlSyncService.cs`, `src/DocMind.Application/Services/XyCutReadingOrder.cs`, `src/DocMind.Application/Services/MarkdownAwareTextChunker.cs`, `src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs`, `src/DocMind.Infrastructure/Parsing/FullPagePdfParser.cs`, `src/DocMind.Infrastructure/Parsing/OnnxDocLayoutDetector.cs`, `src/DocMind.Infrastructure/Parsing/PopplerPdfRenderer.cs`, `src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs`, `src/DocMind.Infrastructure/Services/DurableIngestionWorker.cs`, `src/DocMind.Infrastructure/Services/ExternalSyncWorker.cs`, `src/DocMind.Application/Services/OcrTableSheetExtractor.cs` | `web/components/manage/NotebooksPanel.tsx`, `web/components/manage/OcrInspectorPanel.tsx`, `web/components/workspace/TreeSourcesPanel.tsx`, `web/components/workspace/ExternalSyncPanel.tsx` | `tests/DocMind.IntegrationTests/LayoutDecoupledPdfParserTests.cs`, `tests/DocMind.IntegrationTests/FullPageOcrAndCorrectionLoopTests.cs`, `tests/DocMind.IntegrationTests/IngestionSecurityTests.cs`, `tests/DocMind.IntegrationTests/OcrCacheAndReOcrTests.cs`, `tests/DocMind.IntegrationTests/DurableStorageTests.cs`, `tests/DocMind.IntegrationTests/AdaptiveChunkingIntegrationTests.cs`, `tests/DocMind.IntegrationTests/ExternalUrlSyncTests.cs`, `tests/DocMind.UnitTests/LayoutReadingOrderTests.cs`, `tests/DocMind.UnitTests/LayoutVisionChunkerTests.cs`, `tests/DocMind.UnitTests/OcrTableSheetExtractorTests.cs` |
| Knowledge Tree & Source Viewer | `src/DocMind.Api/Endpoints/DocumentTreeEndpoints.cs`, `src/DocMind.Api/Endpoints/DocumentContentEndpoints.cs` | `src/DocMind.Application/Services/DocumentTreeBuilder.cs`, `src/DocMind.Application/Services/DocumentTreeSummaryService.cs`, `src/DocMind.Application/Services/DocumentEntityExtractor.cs`, `src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.DocumentTree.cs`, `src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.EntityIndex.cs`, `src/DocMind.Infrastructure/Storage/LocalFileObjectStorage.cs`, `src/DocMind.Infrastructure/Storage/S3ObjectStorage.cs` | `web/components/workspace/TreeSourcesPanel.tsx`, `web/components/workspace/EntityLookupPanel.tsx`, `web/components/workspace/SourceViewerPanel.tsx`, `web/components/workspace/PdfCanvas.tsx` | `tests/DocMind.IntegrationTests/DocumentTreeTests.cs`, `tests/DocMind.IntegrationTests/EntityIndexAndPageIndexTests.cs`, `tests/DocMind.UnitTests/DocumentTreeTests.cs` |
| RAG Retrieval, Reranking & Chat SSE | `src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs`, `src/DocMind.Api/Endpoints/McpEndpoints.cs` | `src/DocMind.Application/Services/RagChatService.cs`, `src/DocMind.Application/Services/ReadOnlyMcpService.cs`, `src/DocMind.Application/Services/EvidenceCompletenessVerifier.cs`, `src/DocMind.Application/Services/EvidenceChecks/EvidenceChecks.cs`, `src/DocMind.Application/Services/PromptComposer.cs`, `src/DocMind.Application/Services/AiStepTelemetryScope.cs`, `src/DocMind.Application/Services/ReciprocalRankFusion.cs`, `src/DocMind.Application/Services/StructuredTableQueryService.cs`, `src/DocMind.Infrastructure/AI/QueryRewriter.cs`, `src/DocMind.Infrastructure/AI/HttpCrossEncoderReranker.cs`, `src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs`, `src/DocMind.Application/Services/AgentPlanner.cs`, `src/DocMind.Application/Services/RagChatService.Agent.cs`, `src/DocMind.Application/Services/DocumentTreeContext.cs`, `src/DocMind.Application/Services/ReferenceDataFormat.cs`, `src/DocMind.Infrastructure/AI/TableQueryTranslator.cs`, `src/DocMind.Infrastructure/Persistence/ParallelRetrieval.cs`, `src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.Agent.cs`, `src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.HybridSearch.cs` | `web/app/page.tsx`, `web/components/workspace/useWorkspace.ts`, `web/components/workspace/api.ts`, `web/components/workspace/chatStream.ts`, `web/components/workspace/types.ts`, `web/components/workspace/ChatWorkspacePanel.tsx`, `web/components/workspace/EvidenceStatusBadge.tsx` | `tests/DocMind.IntegrationTests/RagPipelineApiTests.cs`, `tests/DocMind.IntegrationTests/TwoTierPromptAndCachePrefixTests.cs`, `tests/DocMind.IntegrationTests/RerankerFallbackAnd40kCliffTests.cs`, `tests/DocMind.UnitTests/MultilingualNegativeControlTests.cs`, `tests/DocMind.IntegrationTests/ChatSessionScopeTests.cs`, `tests/DocMind.IntegrationTests/ChatStreamFailureTests.cs`, `tests/DocMind.IntegrationTests/ContextualRetrievalTests.cs`, `tests/DocMind.IntegrationTests/RetrievalQualityTests.cs`, `tests/DocMind.IntegrationTests/EvidenceVerificationIntegrationTests.cs`, `tests/DocMind.IntegrationTests/BoundedSupplementaryRetrievalTests.cs`, `tests/DocMind.IntegrationTests/ReadOnlyMcpServerTests.cs`, `web/tests/workspace.test.mjs`, `web/tests/chatStream.test.mjs`, `tests/DocMind.IntegrationTests/RetrievalFoundationTests.cs`, `tests/DocMind.IntegrationTests/AdaptiveRetrievalTests.cs`, `tests/DocMind.UnitTests/ReciprocalRankFusionTests.cs` |
| Studio, Notes & Evaluation | `src/DocMind.Api/Endpoints/StudioAndNotesEndpoints.cs`, `src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs` | `src/DocMind.Application/Services/StudioService.cs`, `src/DocMind.Application/Services/RetrievalEvaluator.cs`, `src/DocMind.Infrastructure/AI/GroundingJudge.cs` | `web/components/workspace/NotesDrawer.tsx`, `web/components/workspace/AudioPlayer.tsx`, `web/components/workspace/Mindmap.tsx`, `web/components/manage/NotesPanel.tsx`, `web/components/manage/EvalPanel.tsx` | `tests/DocMind.IntegrationTests/RetrievalQualityTests.cs`, `tests/DocMind.IntegrationTests/PromptRegistryTests.cs` |
| Feedback & Reviewed Eval | `src/DocMind.Api/Endpoints/FeedbackEndpoints.cs`, `src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs` | `src/DocMind.Application/Abstractions/IChatFeedbackStore.cs`, `src/DocMind.Domain/Entities/ChatFeedback.cs`, `src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.Feedback.cs` | No dedicated UI; API only | `tests/DocMind.IntegrationTests/FeedbackLoopTests.cs`, `tests/DocMind.IntegrationTests/FeedbackFollowupTests.cs` |
| Prompt Registry & Migrations | `src/DocMind.Api/Program.cs` | `src/DocMind.Application/Services/SystemPrompts.cs`, `src/DocMind.Infrastructure/Persistence/PromptSources.cs`, `src/DocMind.Infrastructure/Persistence/PromptOperator.cs`, `src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs` | `docs/prompt-operations.md` | `tests/DocMind.IntegrationTests/PromptRegistryTests.cs`, `tests/DocMind.IntegrationTests/PromptBaselineTests.cs` |

## 2. Frontend UI Workflow (`/stitch` + Modern Web Guidance)

Whenever creating a new UI screen or modifying an existing UI layout in `web/`:

1. **Design / Update in Stitch (`/stitch`):** Generate or edit the target screen via Stitch MCP / CLI before writing layout code in `web/`.
2. **Fetch & Adapt Stitch Source:** Port the Stitch layout, spacing, typography, and Tailwind v4 structure into `web/app/` and `web/components/`, preserving `types.ts`, `NEXT_PUBLIC_API_URL`, POST SSE handling, and `401`/`403`/`429` handling.
3. **Follow Modern Web Guidance:** Maintain `color-scheme: light dark`, `light-dark()` tokens, `<meta name="color-scheme" content="dark light" />`, and `scrollbar-color` in `web/app/globals.css` and `web/app/layout.tsx`; keep `pnpm lint` at **0 errors, 0 warnings** and `modern-web-guidance legacy-scan` at **0 findings**.
4. **Visual Verification:** Verify the rendered Next.js UI in browser against the Stitch design before concluding.

## 3. Project Skills

Load only the `2–3` phase-matched skills for the current task (see [Agent Setup](docs/AGENT-SETUP.md#phase-scoped-skill--mcp-matrix) and [Phase Runbook](docs/PHASE-RUNBOOK.md)):

| Work | Skill |
| --- | --- |
| Approved behavior changes and guardrails | [DocMind change](.agents/skills/docmind-change/SKILL.md) |
| Code, refactors, and reviews | [Google coding practices](.agents/skills/google-coding-best-practices/SKILL.md) |
| Next.js screens and layout | [Stitch and Next.js](.agents/skills/stitch-nextjs-ui/SKILL.md) |
| Entities, EF Core, and pgvector migrations | [EF Core and pgvector](.agents/skills/ef-pgvector-migration/SKILL.md) |
| File uploads, parsers, OCR, and worker jobs | [Ingestion security](.agents/skills/docmind-ingestion-security/SKILL.md) |
| Retrieval, chat, Studio, and evaluations | [RAG retrieval and evaluation](.agents/skills/rag-retrieval-eval/SKILL.md) |

## 4. Backend Architecture & Local Secrets Discipline

- **4-Layer .NET 10 Architecture:**
  - `src/DocMind.Domain`: Core entities, invariants, domain constants (no infrastructure/framework dependencies).
  - `src/DocMind.Application`: Use-case interfaces, DTOs, orchestration ports.
  - `src/DocMind.Infrastructure`: Persistence (EF Core PostgreSQL 17 + `pgvector`), OCR/LLM/Embedding adapters, Auth/Quota services.
  - `src/DocMind.Api`: Thin composition root (`Program.cs`), `Middleware/` (`TenantAuthMiddleware`), `Security/` (`DotEnvLoader`, `UploadValidator`), and `Endpoints/` (`*Endpoints.cs`).
- **Secrets & Local Config:** Never commit `.env.local` or real OpenAI, Gemini, or Stitch API keys; keep `src/DocMind.Api/appsettings.json` and `src/DocMind.Api/appsettings.Development.json` free of real secrets and load local keys via `.env.local` (gitignored).
- **AI/RAG Anti-Hardcode Conventions ([docs/RAG-CONVENTIONS.md](docs/RAG-CONVENTIONS.md)):**
  - Follow the **4-Tier Decision Ladder** when changing retrieval, routing, verification, or evaluation: **(1) Shift-Left Ingest Metadata** (`documentRole`/`effectiveDate` on `tree.summary`; `unitScale`/`currency` per table/sheet, with `null` fallback for legacy docs) → **(2) Poka-Yoke Tools + Constrained `enum` on Existing LLM Calls** (planner-inferred `fileName` is soft boost, never hard filter; `eval.grounding` returns structured refusal/disposition enum; never route on scalar LLM `confidence`; keep validation + 1 retry for Ollama) → **(3) Tiny Specialized Model / Semantic Router *(Opt-in Gate Only)*** (requires VI/EN/JP parity, M3 Pro 18 GB RAM fit, local in-RAM embedding for Semantic Routing — never remote OpenAI HTTP for greetings — and Eval-proven net gain) → **(4) Pure Syntactic Regex + Atomic Deterministic Checks** (`< 1 ms`, formal syntax & math only).
  - **No New Language Blocklist Regex:** Reject new EN/VI/JP natural-language keyword blocklists in retrieval/verification; preserve the enterprise zero-parametric-fallback invariant (abstain when evidence is missing) and include multilingual negative controls (homonyms, compound greetings, hyphenless codes, natural refusals, scaled table units).

## 5. Pre-Push Verification Gate

Pushes happen only with explicit user approval (§1). Every approved push to `origin` is gated by `.githooks/pre-push`, which runs `bash scripts/verify.sh`.

- **First-time clone setup:** `git config core.hooksPath .githooks`
- **Verification run:** Start PostgreSQL (`DOCMIND_DB_PORT=5434 docker compose up -d db`) or provide `DOCMIND_TEST_POSTGRES`, then run `bash scripts/verify.sh` (or `bash scripts/verify.sh backend` / `bash scripts/verify.sh frontend`) — must exit `0` with no tracked `.env.local`, `0` Release build warnings, passing PostgreSQL integration & unit tests, passing `pnpm lint` / `pnpm build`, and `0` `modern-web-guidance legacy-scan` findings. Report optional skipped external fixtures (`MinIO`, `soffice`, `TimeClocks`) and counts explicitly.
