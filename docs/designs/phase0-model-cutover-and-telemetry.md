# Phase 0 — Model Deprecation Cutover, Token Budgets & Step Telemetry

*   **Author:** hieugc
*   **Status:** Accepted
*   **Date:** 2027-01-02

--------------------------------------------------------------------------------

## Overview

OpenAI deprecates and shuts down `gpt-4.1-mini` and `gpt-4o-mini` on `2027-01-14`, and Google routes legacy `gemini-2.5-flash` traffic onto `gemini-3.5-flash-lite`. This standalone survival design decouples the urgent `2027-01-14` cutover and critical query-path reliability fixes from the multi-user tenancy and full-page OCR work in [Reusable RAG Core & Full-Page OCR Architecture](reusable-rag-core-and-fullpage-ocr.md).

## The Problem

1. **Persisted Deprecated Models Override Static Config:** `"gpt-4.1-mini"` remains in `src/DocMind.Api/appsettings.json` (`Ai:ChatModel` and `Providers:OpenAI:PresetModels`) and `src/DocMind.Infrastructure/AI/AiProviderCatalog.cs`; `"gpt-4o-mini"` remains in `docker-compose.yml`; and existing PostgreSQL `system_settings` rows can hold `"gpt-4.1-mini"`, `"gpt-4o-mini"`, or `"gemini-2.5-flash"`, which override static configuration and will fail with model-not-found HTTP errors after `2027-01-14`.
2. **Tight Output Token Ceilings for Reasoning-Capable Models:** Internal JSON tasks still cap output tightly (`RagOptions.QueryRewriteMaxOutputTokens = 250`, `TreeSummaryMaxOutputTokens = 300`, `AgentPlanner` rewrite branch `200` / plan branch `800`, `GroundingJudge.JudgeAnswerRelevancyAsync = 128`), risking truncated empty responses when newer replacement models emit reasoning tokens.
3. **Silent Planner Degradation & Incomplete Telemetry:** `AgentPlanner.RequestAsync` swallows non-cancellation exceptions without structured logs or metrics; `UsageTrackingChatClient` does not emit per-step OTel duration/token counters (including cached input and reasoning tokens); and `IngestionJob` lacks a `TraceParent` column to correlate background worker spans with originating upload traces.
4. **Cloudflare SSE Timeouts & Reranker Fallback Safety Gap:** `POST /api/chat/stream` does not emit periodic SSE `: keepalive\n\n` comments during pre-token retrieval/planning (unlike `/api/eval/run/stream`), risking Cloudflare 100-second `524` idle disconnects. In `HttpCrossEncoderReranker`, queue wait and HTTP inference share a single timeout, and fallback leaves `CutoffApplied = false`, allowing irrelevant passages to bypass abstention when a `MinScore` cutoff is configured.

## Goals

*   Remove `"gpt-4.1-mini"` and `"gpt-4o-mini"` defaults across static config, provider presets, Docker templates, and persisted PostgreSQL `system_settings` rows, keeping provider and model pairs aligned (`OpenAI -> gpt-6-luna`, `Gemini -> gemini-3.5-flash-lite`).
*   Raise output token ceilings on internal JSON tasks (`AgentPlanner`, `QueryRewriter`, `DocumentTreeSummaryService`, `GroundingJudge`) without breaking existing `Mock` or `Ollama` behavior.
*   Emit structured step latency, AI token (including cached input and reasoning tokens), planner fallback, OCR validation/escalation, and queue depth (`ObservableGauge`) metrics via OpenTelemetry, plus additive nullable step timings on `RetrievalMetrics` and `TraceParent` on `IngestionJob`.
*   Reuse the 15-second SSE `: keepalive\n\n` loop on `POST /api/chat/stream`.
*   Split reranker bulkhead queue timeout (`Rerank:QueueTimeoutMs`) from HTTP timeout (`Rerank:HttpTimeoutMs`), cap local multi-subquery TEI pools (`<= 10`), and enforce a calibrated minimum `VectorScore` abstention floor (`Rerank:FallbackMinVectorScore`) when reranker fallback triggers while a `MinScore` cutoff is active.

## Non-Goals

*   No multi-user tenancy schema changes (`OwnerUserId`, `Visibility`, `tenants`).
*   No YOLO removal or full-page OCR pipeline changes (`docs/BUSINESS-SPEC.md` remains untouched).
*   No new third-party NuGet packages unless required for compilation (`OpenTelemetry.Extensions.Hosting` and `OpenTelemetry.Exporter.OpenTelemetryProtocol` are already referenced).

## Architecture Decisions

1. **Provider-Safe Static Model Remap:**
   *   `appsettings.json` (`Ai:ChatModel`) and `docker-compose.yml` default to `"gpt-6-luna"` for `OpenAI` presets; `"gpt-4.1-mini"` is removed from `Providers:OpenAI:PresetModels` and `AiProviderCatalog.cs`. Deployments using Gemini configure `Ai:Provider = Gemini` with `"gemini-3.5-flash-lite"`.
   *   The idempotent EF Core migration remaps persisted `system_settings` rows strictly within each model's provider family so provider/model pairs never mismatch:
       *   `ChatModel` / `OcrModel` in `('gpt-4.1-mini', 'gpt-4o-mini')` -> `'gpt-6-luna'` (preserving `OpenAI` provider or setting `ChatProvider`/`OcrProvider = 'OpenAI'` only if empty).
       *   `ChatModel` / `OcrModel` = `'gemini-2.5-flash'` -> `'gemini-3.5-flash-lite'`.
   *   `PostgresSystemSettingsProvider` applies the same deterministic remap and emits a structured warning if deprecated model IDs are loaded from environment overrides or legacy snapshots.
2. **Telemetry Instrumentation Without Invalid Counter Types:**
   *   `DocMindTelemetry` adds:
       *   Histogram: `docmind.step.duration_ms` (tag: `step`).
       *   Counters: `docmind.ai.tokens` (`step`, `provider`, `model`, `token_type`), `docmind.planner.fallback` (`reason`, `model`), `docmind.ocr.validation_failure` (`reason`), `docmind.ocr.escalation` (`reason`, `outcome`, `model`).
       *   UpDownCounter / ObservableGauge: `docmind.ingestion.queue_depth` (non-monotonic; decreases on dequeue/completion).
   *   `AiStepTelemetryScope` (`AsyncLocal`) passes active `step`, `provider`, and `model` labels into `UsageTrackingChatClient` so token and cached-token metrics are recorded uniformly without changing `IChatClient` signatures.
3. **Reranker Timeout Split & Calibrated Vector-Similarity Floor:**
   *   `RerankOptions` adds `QueueTimeoutMs` (default `5000`), `HttpTimeoutMs` (default `15000` when `Api == tei`, `4000` when `Api` is cloud, falling back to `TimeoutMs` when explicitly overridden in tests), and `FallbackMinVectorScore` (default `0.25`, configurable).
   *   When reranker fallback triggers *and* `minScore.HasValue`, `HttpCrossEncoderReranker` filters candidates using `VectorScore >= FallbackMinVectorScore` (a higher-is-better cosine similarity floor, not rank-based RRF) and sets `CutoffApplied = true` when all candidates fall below the floor. When `minScore` is null, fallback preserves `docs/SPEC.md` pass-through semantics (`candidates.Take(count)`).

## Risks & Mitigations

| Risk | Impact | Mitigation |
| --- | --- | --- |
| OpenAI key lacks `gpt-6-luna` access on `2027-01-14` | Chat/OCR fails with model-not-found error | Runtime settings and `.env.local` support immediate provider switch to live-verified `Gemini` + `gemini-3.5-flash-lite` with zero code rebuild. |
| Static EF migration runs on DB already using custom local `Ollama` models | Unintended overwrite of local model config | SQL `WHERE` clause matches only exact deprecated strings (`'gpt-4.1-mini'`, `'gpt-4o-mini'`, `'gemini-2.5-flash'`). |
| `FallbackMinVectorScore` filters valid keyword-only hits during TEI outage | Reduced recall on exact SKU lookups when reranker times out | Keep candidates whose `TextScore > 0` (exact lexical match) OR `VectorScore >= FallbackMinVectorScore`, and apply fallback filtering only when `minScore.HasValue`. |
| Forward-only data migration cannot auto-revert overwritten model strings | Manual intervention required if rollback needed | Log remapped rows; restoring old config is a one-row `UPDATE` on `system_settings` (not applicable after `2027-01-14` shutdown). |

--------------------------------------------------------------------------------

## Detailed Implementation Plan

### Target Files to Create/Modify

1. **`src/DocMind.Api/appsettings.json`** *(Modify)* — Remove `"gpt-4.1-mini"` from `Providers:OpenAI:PresetModels`, set `Ai:ChatModel` to `"gpt-6-luna"`, raise `Rag:QueryRewriteMaxOutputTokens` (`250 -> 512`) and `Rag:TreeSummaryMaxOutputTokens` (`300 -> 800`), and document `Workers:Enabled` (`true`) plus `Rerank:QueueTimeoutMs`, `Rerank:HttpTimeoutMs`, and `Rerank:FallbackMinVectorScore`.
2. **`docker-compose.yml`** *(Modify)* — Replace `"gpt-4o-mini"` default (`DOCMIND_AI_CHAT_MODEL`) with `"gpt-6-luna"`.
3. **`src/DocMind.Infrastructure/AI/AiProviderCatalog.cs`** *(Modify)* — Remove `"gpt-4.1-mini"` from default OpenAI chat presets (`MergeModels`).
4. **`src/DocMind.Infrastructure/Options/RagOptions.cs`**, **`src/DocMind.Infrastructure/Options/RerankOptions.cs`**, **`src/DocMind.Infrastructure/Options/AiOptions.cs`** *(Modify)* — Match raised output token defaults (`512` / `800`), add `QueueTimeoutMs`, `HttpTimeoutMs`, `FallbackMinVectorScore` to `RerankOptions`, and add deprecated-model remap helpers.
5. **`src/DocMind.Domain/Entities/IngestionJob.cs`**, **`src/DocMind.Domain/Models/RagModels.cs`** *(Modify)* — Add nullable `TraceParent` (`string?`) to `IngestionJob` and additive nullable metrics (`PlannerMs`, `RewriteMs`, `TableQueryMs`, `RerankQueueMs`, `InputTokens`, `OutputTokens`, `AgentPromptHash`) to `RetrievalMetrics`.
6. **`src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs`** *(Modify)* & **`src/DocMind.Infrastructure/Persistence/Migrations/<Timestamp>_RemapDeprecatedModelsAndJobTrace.cs`** *(Create)* — Map `IngestionJob.TraceParent` (`varchar(128)`) and execute idempotent SQL remapping `'gpt-4.1-mini'` / `'gpt-4o-mini'` -> `'gpt-6-luna'` and `'gemini-2.5-flash'` -> `'gemini-3.5-flash-lite'` in `system_settings`.
7. **`src/DocMind.Infrastructure/Persistence/PostgresSystemSettingsProvider.cs`** *(Modify)* — Add startup/load deprecation guard remapping deprecated model strings and emitting a structured warning.
8. **`src/DocMind.Application/Services/DocMindTelemetry.cs`**, **`src/DocMind.Application/Services/AiStepTelemetryScope.cs`** *(Create)*, **`src/DocMind.Infrastructure/AI/UsageTrackingAiClients.cs`** *(Modify)* — Add step duration histogram, AI token/planner/OCR counters, non-monotonic queue depth gauge, and `AsyncLocal` step/provider/model tagging in `UsageTrackingChatClient`.
9. **`src/DocMind.Application/Services/AgentPlanner.cs`**, **`src/DocMind.Infrastructure/AI/GroundingJudge.cs`**, **`src/DocMind.Infrastructure/AI/QueryRewriter.cs`**, **`src/DocMind.Infrastructure/DependencyInjection.cs`** *(Modify)* — Wire `ILogger<AgentPlanner>`, stop silently swallowing planner exceptions (log warning + increment `docmind.planner.fallback`), raise `AgentPlanner` (`1024` / `512`) and `JudgeAnswerRelevancyAsync` (`512`) output budgets, and wrap internal calls in `AiStepTelemetryScope`.
10. **`src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs`** *(Modify)* — Emit 15-second SSE `: keepalive\n\n` comments on `POST /api/chat/stream` during pre-token planning/retrieval using the same heartbeat pattern as `/api/eval/run/stream`.
11. **`src/DocMind.Infrastructure/AI/HttpCrossEncoderReranker.cs`** *(Modify)* — Separate bulkhead queue timeout from HTTP timeout (`bulkhead_queue_timeout` vs `http_timeout`), cap local multi-subquery candidate pools, and enforce calibrated `VectorScore` / lexical-match abstention floor on fallback when `minScore.HasValue`.
12. **`tests/DocMind.IntegrationTests/Phase0ModelCutoverTelemetryTests.cs`** *(Create)* — Verify deprecated model remap (`gpt-4.1-mini`, `gpt-4o-mini`, `gemini-2.5-flash`), `RetrievalMetrics` JSON backward compatibility, planner fallback telemetry, SSE keepalive wiring, and reranker fallback abstention floor.

### Verification Plan

*   `dotnet build DocMind.slnx -c Release` exits `0` with **0 warnings**.
*   `dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --startup-project src/DocMind.Api` exits `0`.
*   `dotnet ef migrations script --idempotent --project src/DocMind.Infrastructure --startup-project src/DocMind.Api` generates clean PostgreSQL 17 SQL.
*   `bash scripts/verify.sh backend` passes all unit, architecture, and PostgreSQL integration tests.

--------------------------------------------------------------------------------

*Revised after EGM Review Stages 5–9*
