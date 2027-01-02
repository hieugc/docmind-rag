# DocMind RAG — Anti-Hardcode & AI/RAG Architecture Conventions

This document defines the mandatory engineering rules for the AI, retrieval, verification, and evaluation layers in `docmind-rag`. Its goal is to prevent **regex/heuristic drift** (patching individual test failures with language-specific keyword blocklists) as DocMind scales across **Vietnamese, English, and Japanese (CJK)** corpora and new document domains.

> **Core Enterprise RAG Invariant:** DocMind NEVER falls back to an LLM's parametric knowledge when retrieved evidence is missing or contradicted. Insufficient evidence MUST produce deterministic abstention or an explicit partial-evidence response.

---

## 1. The 4-Tier Decision Ladder

Before adding any parsing, routing, filtering, or verification rule to the RAG pipeline, choose the highest applicable tier in this order:

| Tier | Mechanism | Query Cost | Allowed Scope |
| --- | --- | --- | --- |
| **Tier 1** | **Shift-Left Metadata at Ingest** | `0 ms`, `0` extra LLM calls | Document roles, effective dates, table/sheet unit scales, and currencies extracted during ingestion. |
| **Tier 2** | **Poka-Yoke Tools + Constrained `enum` on Existing LLM Calls** | `0` extra LLM calls | Natural-language intent, entity/code extraction, file hints, and refusal/grounding disposition inside `agent.planner` and `eval.grounding`. |
| **Tier 3** | **Tiny Specialized Model / Semantic Router *(Opt-in Gate Only)*** | Local model / local embedding | Only permitted when all 4 Opt-in Gate criteria in §2.3 are satisfied. |
| **Tier 4** | **Pure Syntactic Regex + Atomic Deterministic Checks** | `< 1 ms`, audit-grade | Invariant formal syntax (URLs, XML, `YYYY-MM-DD`, numbers, currency symbols, `[1]` markers) and deterministic math/bounds checks. |

---

## 2. The 5 Architecture Conventions

### Convention 1 — Hard Boundary: Deterministic Code/DB vs. Natural-Language Semantics

- **Code and SQL own deterministic invariants:** tenant isolation (`TenantId`), quotas, SSRF validation, XML/PDF schema checks, bounding-box `IoU`, arithmetic and FX math (`StructuredTableQueryService`), and page-bound checks (`requestedPage > IndexedPageCount`).
- **Existing LLM calls own natural-language semantics via Strict JSON `enum`:**
  - Fold intent classification (`greeting` / `inventory` / `fact_lookup` / `comparison`), entity/SKU extraction (including hyphenless codes such as `70120`, `SKU12345`, `A200`), and required fact types into the existing `agent.planner` JSON response.
  - In `GroundingJudge` (`eval.grounding`), return a structured enum field (e.g., `answer_disposition: "answered" | "partial_missing_evidence" | "refusal"` or `is_refusal: true | false`) instead of regex-matching natural-language refusal phrases. Keep simple regex fallbacks strictly for `Mock` provider tests.
- **Never route on LLM self-reported scalar `confidence` (`0.0–1.0`):** LLM/VLM confidence scores are miscalibrated in practice. Route only on discrete, verifiable enum states or deterministic retrieval scores (such as cross-encoder rerank cutoffs).
- **Multi-provider resilience:** Because DocMind supports `OpenAI`, `Gemini`, and local `Ollama` (`1.5b–7b`), constrained decoding MUST still be paired with runtime JSON validation and bounded retry (e.g., 1 retry in `AgentPlanner.cs`).

### Convention 2 — Shift-Left: Normalize Metadata at Ingest (Scoped Granularity + Null Fallback)

Do not guess document roles from filenames or numeric scales from raw totals at query time. Normalize typed metadata once at ingest:

- **Document Root Level (piggybacked on `tree.summary` in `DocumentTreeSummaryService.cs` — `0` extra LLM calls):**
  - `documentRole`: `base_contract` | `addendum` | `price_list` | `invoice` | `policy` | `report` | `other`
  - `effectiveDate`: `DateOnly?`
- **Table / Sheet Level (at table extraction time for `StructuredTableQueryService.cs`):**
  - `unitScale`: numeric multiplier (`1`, `1_000`, `1_000_000`, `1_000_000_000`)
  - `currency`: ISO code (e.g., `VND`, `USD`, `JPY`, `CHF`)
  - *Why table-scoped:* A single financial report or workbook frequently mixes units across tables (e.g., Table A in `"triệu VND"`, Table B in `"USD"` or `%`). Root-level unit/currency values act only as a default fallback when a table header omits explicit units.
- **Backward Compatibility Mandate:** Existing documents in PostgreSQL will have `null` for newly added metadata fields. Every query path MUST handle `null` gracefully, and every new ingest metadata field MUST support a lightweight metadata/root-summary backfill without re-running OCR.

### Convention 3 — Poka-Yoke Tool Design: Planner-Inferred `fileName` Is Soft Boost, Never Hard Filter

- **Hard filter (`WHERE DocumentId = ...`)** is permitted ONLY when the user explicitly selects document(s) in the UI tree or explicitly names the file in the prompt.
- When `AgentPlanner` infers candidate files (`preferredFileNames`), treat them strictly as a **soft boost** in RRF/reranking while preserving full-notebook recall and `IEntityIndexStore` expansion. Do not hard-exclude sibling files based on a planner guess.

### Convention 4 — Strict Separation of Grounding Layers & Atomic Checks

- **Synchronous post-stream checks (`< 1 ms`):** Commit strictly to **Citation & Numeric Sanity** (valid `[1..N]` indices, requested page coverage, direct same-unit numeric contradictions). Do not label or treat this layer as semantic faithfulness.
- **Atomic Check Contract:** Avoid monolithic verifiers that mix entity parsing, VAT negation, price heuristics, and filename checks. Decompose verification into independent atomic checks (e.g., `PageCoverageCheck`, `CrossSourceConflictCheck`, `NumericContradictionCheck`) returning a structured diagnostic (`CheckName`, `Status`, `ReasonCode`, `EvidenceRefs`) so each check is unit-testable and directly reportable in `EvalReport`.
- **Semantic Faithfulness & Refusal:** Owned exclusively by `GroundingJudge` (`eval.grounding`).

### Convention 5 — Review Rule ("No New Language Blocklist Regex") & Tier 3 Opt-in Gate

- **No New Natural-Language Blocklist Regex:** Reject PRs that add language-specific keyword blocklists or compound-word exception regexes (EN/VI/JP) to disambiguate natural-language meaning in retrieval, routing, or verification. Regex is permitted ONLY for Tier 4 invariant formal syntax.
- **Tier 3 Opt-in Gate (Tiny Specialized Model / Semantic Router):** A local NLI verifier, distilled grounding probe, or embedding-based Semantic Router may be introduced ONLY when **all four** conditions are verified:
  1. **Multilingual parity:** Verified accuracy on **VI, EN, and JP (CJK)** — do not deploy English-only checkpoints (e.g., `cross-encoder/nli-deberta-v3-large`, English-only `MiniCheck`, or English-only `LettuceDetect`) on multilingual notebooks.
  2. **Hardware memory fit:** Fits cleanly within the target unified-memory budget (e.g., **M3 Pro 18 GB** alongside PostgreSQL 17, `.NET 10 API`, `Next.js 16`, `doclayout_yolo.onnx`, TEI `bge-reranker-v2-m3`, and local OCR/MLX workloads) without thrashing.
  3. **Local embedding for Semantic Routing:** Semantic Routing is allowed ONLY with a local in-RAM bi-encoder (`~5–10 ms`). Never call remote HTTP OpenAI Embeddings (`~150–400 ms` + API cost) to replace `0 ms / $0` fast paths like `IsStandaloneGreeting`; let unrecognized languages fall through to `AgentPlanner` instead.
  4. **Eval-proven net gain & math boundary:** Demonstrates net improvement in both latency and quality on the multi-document `Eval` suite, and never replaces deterministic arithmetic/FX verification (`StructuredTableQueryService`) where NLI encoders are unreliable.

---

## 3. Mandatory Multilingual Negative Controls

Any change touching `AgentPlanner`, `EvidenceCompletenessVerifier`, `GroundingJudge`, `NotebookOverviewPolicy`, or `StructuredTableQueryService` MUST include negative-control tests covering:

1. **Homonyms & false-positive substrings:** e.g., Vietnamese *"tác giả"*, *"gia công"*, *"giá trị cốt lõi"* must not falsely trigger price-requirement checks.
2. **Compound greeting/overview queries:** e.g., *"Xin chào bạn, báo giá mã AVN-102 là bao nhiêu?"* or *"Tóm tắt các file và tính tổng cột Profit"* must NOT be short-circuited as pure greetings/overviews.
3. **Hyphenless codes/identifiers:** e.g., `70120`, `SKU12345`, `A200` alongside hyphenated codes (`PUMP-X500`).
4. **Natural refusals outside fixed templates:** Unscripted refusal phrasings in Vietnamese, English, and Japanese.
5. **Unit-scaled tables:** Tables declared in `"triệu đồng"` or `"thousand USD"` must not be mislabeled as `"tỷ"` or raw `"VND"` solely from raw numeric magnitude.

---

## 4. Tracked Legacy Heuristic Debt (Refactor Targets)

| File | Current Heuristic / Debt | Target Tier & Direction |
| --- | --- | --- |
| `src/DocMind.Application/Services/EvidenceCompletenessVerifier.cs` | EN/VI blocklist regexes (`PriceTermRegex`, `NegatedVatRegex`, `PositiveVatValueRegex`, `DerivedCalculationCueRegex`), hyphen-only `ExplicitCodeRegex`, filename-based `IsAmendmentOrAddendumFile`. | **Tier 1 + Tier 2 + Tier 4:** Read `documentRole`/`effectiveDate` from ingest metadata; get entities/requested facts from `agent.planner`; split into atomic deterministic checks. |
| `src/DocMind.Infrastructure/AI/GroundingJudge.cs` | `NaturalRefusalPattern` EN/VI keyword regex for `IsRefusal`. | **Tier 2:** Structured `answer_disposition` / `is_refusal` enum in `eval.grounding` JSON (regex fallback only for `Mock`). |
| `src/DocMind.Application/Services/RagChatService.cs` & `NotebookOverviewPolicy.cs` | Fixed EN/VI phrase lists (`StandaloneGreetings`, overview tokens). | **Tier 2 + Tier 4:** Keep `0 ms / $0` strict whole-utterance shortcut with compound-query guard; fall through other languages directly to `AgentPlanner` (no remote-embedding Semantic Router). |
| `src/DocMind.Application/Services/StructuredTableQueryService.cs` | Magnitude-only `>= 10^9` -> `tỷ` labeling without reading table/column unit scale. | **Tier 1:** Persist and read table/sheet-scoped `unitScale` and `currency` at ingest (with `null` fallback for legacy docs). |
| `src/DocMind.Application/Services/RagChatService.Agent.cs` & `AgentPlanner.cs` | Planner-inferred `fileName` applied as hard filter with scope-expansion patches. | **Tier 2 (Poka-Yoke):** Convert planner-inferred `fileName` to `preferredFileNames` soft boost; reserve hard filters for explicit user selection. |
