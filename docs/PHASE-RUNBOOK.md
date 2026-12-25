# DocMind RAG — Phase 2 & Phase 3 Runbook (7-Step Workflow)

> **Canonical Reference Order:** Read [docs/BUSINESS-SPEC.md](BUSINESS-SPEC.md) (Business & v3.1 invariants — immutable) and [docs/SPEC.md](SPEC.md) (Architecture & v3.0 baseline — immutable) first, followed by [AGENTS.md](../AGENTS.md) (Technical & 7-step rules) and this runbook. Never modify `docs/BUSINESS-SPEC.md` or `docs/SPEC.md` during phase implementation.

## Current Phase Status

- **v3.1 Phase 1:** **Backend gate + Poppler/`doclayout_yolo.onnx`/Postgres/`time-clocks` layout integration tests passed per [docs/walkthrough.md](walkthrough.md).**
  - Implemented: single fail-fast `LayoutDecoupledPdfParser`, `PopplerPdfRenderer`, `OnnxDocLayoutDetector` (incl. dynamic `-1` ONNX output metadata support), `XyCutReadingOrder`, `MarkdownAwareTextChunker`, HTTP `503 OCR_ENGINE_UNAVAILABLE` readiness/upload guards, and deterministic + real-infra integration tests.
- **v3.1 Phase 2:** **PostgreSQL+pgvector Full-Context & reranker verified; live CrossEncoder & paid provider benchmarks pending per [docs/walkthrough.md](walkthrough.md).**
  - Implemented: `RagContextPolicy` (`Rag:FullContextMaxTokens = 40000`), `IDocumentStore.TryGetScopedFullContextAsync` in `PostgresDocumentTreeStore`, `RagChatService` Full-Context Fast Path, `HttpCrossEncoderReranker` endpoint auto-selection, and `Embedding:ContextualPrefix`.
- **v3.1 Phase 3:** **Full gate, browser UI, live Postgres `20261224165535_AddRegionVisionPromptsAndLayoutStats`, and `$0` Ollama E2E (`offline-routing-drill.pdf`) passed; paid API benchmarks (`gemini-3.8-flash` / `gpt-6-luna`) pending per [docs/walkthrough.md](walkthrough.md).**
  - Implemented: `AddRegionVisionPromptsAndLayoutStats` migration (`ocr.vision.{text,table,formula,figure}` + `IngestionJob.LayoutStatsJson`), `PdfLayoutStats` in `LayoutDecoupledPdfParser`/`PdfCheckpoints`/`GET /api/jobs/{id}`, Stitch-aligned `OCR_ENGINE_UNAVAILABLE` banner + `LayoutStats`/`Full context` UI, and PostgreSQL-only persistence (no `InMemory*` stores).

---

## Phase 2 Checklist (Backend — Retrieval, Reranker & Embeddings)

- **Profile:** `0 MCP` | Skills: `docmind-change`, `rag-retrieval-eval`, `ef-pgvector-migration` (see [Agent Setup](AGENT-SETUP.md#phase-scoped-skill--mcp-matrix)).
- **7-Step Execution:**
  1. **Bootstrap:** Verify `git status --short`, `.env.local` untracked, and read [docs/BUSINESS-SPEC.md](BUSINESS-SPEC.md) §§1–3 + [docs/SPEC.md](SPEC.md) Part 3 (`Model inputs and evaluation`).
  2. **Trace Real Code:** Trace `src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs` -> `src/DocMind.Application/Services/RagChatService.cs` -> `src/DocMind.Infrastructure/AI/HttpCrossEncoderReranker.cs` / `src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs` -> `src/DocMind.Infrastructure/DependencyInjection.cs`. Preserve `TenantId`, `IsActive`, and `selectedNodeIds` scoping.
  3. **Plan:** Lock options (`FullContextMaxTokens = 40000`, `Rerank:Provider`, `Embedding:ContextualPrefix`), DTOs, and any EF migration impact in `implementation_plan.md` (wait for approval in Interactive Mode).
  4. **True Red Test:** Write public-contract tests in `tests/DocMind.IntegrationTests/` (`RagPipelineApiTests.cs`, `ContextualRetrievalTests.cs`, `RetrievalQualityTests.cs`) that compile cleanly and fail on `Assert` for:
     - Full-Context Fast Path triggering when `totalTokens <= FullContextMaxTokens` with exact `bbox` citations;
     - `HybridRrf` + `HttpCrossEncoderReranker` routing above threshold;
     - Cross-Encoder timeout fallback returning `HybridRrf` order without throwing.
  5. **Minimal Green:** Implement scoped changes using fake `HttpMessageHandler` / `MockChatClient` fixtures only (no live provider calls). Never skip or weaken existing tests.
  6. **Verify Gate & Protected Files:** Ensure `scripts/verify.sh`, `.githooks/`, and `tests/DocMind.UnitTests/ArchitectureTests.cs` are untouched. Run `bash scripts/verify.sh backend` (`0` Release build warnings). If EF schema changes occur, run `dotnet ef migrations has-pending-model-changes` and `dotnet ef migrations script --idempotent`.
  7. **Audit & Handoff:** Check `git diff --stat`, append commands, pass/fail/skip counts, and live-acceptance caveats to [docs/walkthrough.md](walkthrough.md), and stop for Phase 3 approval.

---

## Phase 3 Checklist (Prompt Migration, CJK FTS & `web/` UI)

- **Profile:** `Stitch MCP only` | Skills: `docmind-change`, `web/AGENTS.md`, `stitch-nextjs-ui` (+ `ef-pgvector-migration` for DB changes).
- **7-Step Execution:**
  1. **Bootstrap:** Verify `git status --short`, read [web/AGENTS.md](../web/AGENTS.md) and [.agents/skills/stitch-nextjs-ui/SKILL.md](../.agents/skills/stitch-nextjs-ui/SKILL.md) explicitly before any `web/` work, plus [docs/BUSINESS-SPEC.md](BUSINESS-SPEC.md) §3.
  2. **Trace Real Code:** Trace `src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs` + `src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs` + `src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs` -> `web/components/workspace/types.ts`, `api.ts`, `useWorkspace.ts`, `TreeSourcesPanel.tsx`, `PdfCanvas.tsx`, and `web/components/manage/NotebooksPanel.tsx`.
  3. **Plan:** Design/update UI changes in Stitch first; lock EF migration changes (`IngestionJob` live page progress fields, `ocr.vision.*` prompts, optional `pg_trgm`), `types.ts`, and `web/` contracts in `implementation_plan.md`.
  4. **True Red Test:** Write failing `Assert` tests for per-region prompt resolution, CJK FTS filtering in `PostgresDocumentStore`, job page progress updates, and `web/tests/` contract assertions (`Red = N/A` only for pure visual styling, stated explicitly).
  5. **Minimal Green:** Port Stitch output using Tailwind v4 + `light-dark()` tokens (`web/app/globals.css`, `web/app/layout.tsx`), preserving `NEXT_PUBLIC_API_URL`, POST SSE, and `401`/`403`/`429` handling. Keep `Mock` / fake fixtures only in automated tests.
  6. **Verify Gate & Protected Files:** Run:
     - `dotnet ef migrations has-pending-model-changes` and `dotnet ef migrations script --idempotent` (for migrations, against `src/DocMind.Infrastructure`);
     - `bash scripts/verify.sh` (full backend + `pnpm lint` 0 warnings + `pnpm typecheck` + `pnpm test:contracts` + `pnpm build` + `modern-web-guidance legacy-scan` 0 findings);
     - Real browser check of the rendered Next.js UI against the Stitch design (`OCR_ENGINE_UNAVAILABLE` banner, live `Page X / Y` progress, `PdfCanvas.tsx` bbox highlight).
  7. **Audit & Handoff:** Check `git diff --stat`, append commands, pass/fail/skip counts, and residual live-acceptance items to [docs/walkthrough.md](walkthrough.md). Never commit or push without explicit user instruction.
