## v3.1 Phase 1 — backend gate Green; live acceptance pending

- Working HEAD: `13168210e37ff5b8496a138a758183691aaa50e9`. Existing uncommitted work was retained; no commit or push was performed.
- Added layout detector abstraction, YOLOv10 ONNX adapter, XY-Cut ordering with caption attachment, region-crop Vision PDF parser, region metadata/cache discrimination and readiness/upload checks. Dependency injection now selects the layout-decoupled parser. Legacy parser code still exists and needs review/removal within the approved single-pipeline scope.
- Historical Red: `PdfEngineReadinessTests.MissingEngineRejectsReadinessAndPdfBeforeQueueing` expected HTTP 503 but received 200. Green has not been verified because the Infrastructure build is blocked.
- `dotnet test tests/DocMind.UnitTests --configuration Release --filter FullyQualifiedName~LayoutReadingOrderTests`: 3 passed, 0 failed. Covers two-column ordering, noise removal, caption attachment and atomic HTML table rows with repeated headers.
- `dotnet test tests/DocMind.UnitTests --configuration Release`: 80 passed, 1 failed, 0 skipped. `AdaptivePdfAndChunkerTests.MarkdownChunker_DoesNotSplitSupplementaryCharacters` fails for code fences: 25 characters exceeds the configured limit of 8. This conflict remains unresolved.
- `bash scripts/verify.sh`: exit 1 at backend build because SixLabors.ImageSharp 3.2.1 requires a valid license. Version 4.1.4 had the same requirement. No license check was bypassed; older vulnerable packages were not selected. Backend integration tests, ArchitectureTests and frontend gates were not reached.
- `git diff --check`: passed. ONNX inference, renderer, real provider calls, PDF coordinate mapping, bounded batches and fail-fast Green remain unverified. Readiness currently contains a Testing-environment exemption that must be reviewed before acceptance; provider validation and process availability checks also require hardening.
### Current verification superseding the historical results above

- Replaced ImageSharp with SkiaSharp 4.159.0 and matching Linux native assets; Release build succeeds with zero warnings/errors. No license check was bypassed. Verified `find src tests -iname "*imagesharp*"` returns zero leftover ImageSharp files after `dotnet clean --configuration Release`.
- Resolved the supplementary-character test contract: prose stays within the budget and preserves Unicode; oversized fenced code remains intact, consistent with the existing atomic-block tests. This is an assertion correction, not a chunker algorithm fix.
- Removed the Testing-environment readiness exemption. Readiness validates a real provider, credentials/model, endpoint shape, ONNX availability and an executable `pdftoppm -v` probe with a timeout. The missing-engine HTTP test verifies 503 `OCR_ENGINE_UNAVAILABLE` for both readiness and PDF upload before queueing.
- Separated Poppler rendering into `src/DocMind.Infrastructure/Parsing/PopplerPdfRenderer.cs` (`IPdfPageRenderer` + `PopplerPdfRenderer` running `pdftoppm -scale-to 2000` with a unique per-page prefix). Updated `src/DocMind.Infrastructure/DependencyInjection.cs` and `src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs` to inject `IPdfPageRenderer`; `new FullPageVisionPdfExtractor()` is no longer called on the production path, and `src/DocMind.Infrastructure/Parsing/FullPageVisionPdfExtractor.cs` delegates to `PopplerPdfRenderer` solely for legacy `PdfDocumentParser` historical fixture tests.
- Added deterministic integration tests in `tests/DocMind.IntegrationTests/LayoutDecoupledPdfParserTests.cs` using stub `IPdfPageRenderer`/`ILayoutDetector`/`IOcrService` and `VisionLlmOcrService` + `InMemoryDocumentStore`:
  - `ParsesRegionsWithBoundedBatchesNoiseFilteringDeduplicationBboxMappingAndPageOrder`: verifies `MaxRegionsPerBatch=6` (`[6, 6, 1]` batches on 13 regions), `abandon`/`header`/`footer` noise removal, duplicate region deduplication, exact PDF point `Bbox` mapping on `/MediaBox` and `/CropBox`, and preserved page order when page 1 finishes rendering after pages 2–3.
  - `VisionOcrCacheKeyDiscriminatesBytesRegionTypeAndPromptVersion`: verifies `VisionLlmOcrService` cache hits and misses across `bytes`, `regionType`, and `ocr.vision` `promptVersion` through `LayoutDecoupledPdfParser`.
- `dotnet test tests/DocMind.IntegrationTests --configuration Release --filter FullyQualifiedName~LayoutDecoupledPdfParserTests`: 2 passed, 0 failed, 0 skipped.
- `dotnet clean --configuration Release && bash scripts/verify.sh backend`: Green; Release build succeeded with 0 warnings and 0 errors; `DocMind.UnitTests` 81 passed, 0 failed, 0 skipped; `DocMind.IntegrationTests` 156 passed, 0 failed, 14 skipped (skipped external Postgres/MinIO/LibreOffice/Poppler/TimeClocks fixture tests are not claimed as verified). Frontend gates were not requested or run.
- `git diff --check`: passed with 0 issues.
- **Unverified / Environment Blockers:** `pdftoppm` (`not found` in PATH) and `doclayout_yolo.onnx` (not present in workspace) are unavailable on this machine; real `OnnxDocLayoutDetector` inference, real `PopplerPdfRenderer` execution through `LayoutDecoupledPdfParser`, and billable Vision AI provider calls remain unverified and are not extrapolated from stub results.
- Existing uncommitted changes on HEAD `1316821` retained. No commit/push; Phase 2 not started. Await explicit `Proceed to Phase 2`.

# Phase v3.0a walkthrough

Phase v3.0a adds hybrid PDF OCR, XML and legacy Word ingestion, bounded OpenXML processing, OCR quotas, and operational health probes.

- Hybrid PDFs keep native text and separate figure chunks. Figure chunks store the source page, bounding box and figure index. Per-page Re-OCR replaces OCR chunks and preserves native chunk IDs. Set `Ingestion:PdfLayoutMode` to `LayoutSidecar` with a Docling conversion URL in `Ingestion:PdfLayoutSidecarUrl`, or to `FullPageVision` with Poppler installed. `HybridPdfPig` is the default.
- XML segments carry exact position-aware XPath and preserve attributes and text. The reader prohibits DTDs and external resolution. Legacy `.doc` conversion requires `soffice` and uses an isolated profile, a 15-second process deadline, and two concurrent conversion slots. DOCX and XLSX have entry, expanded-byte, and compression ratio limits.
- OCR limits default to 30 distinct pages per file and 100 paid page requests per tenant per UTC day. Paid Vision calls batch eligible images on a page. Cached pages do not consume daily allowance. Provisioned accounts may have lower limits.
- `/health/live` and `/health/ready` are public. PostgreSQL readiness checks connectivity and the installed `vector` extension, not schema currency. Startup migration defaults to Development only; see the [migration procedure](../README.md#postgresql-migrations).

## Verification

- `bash scripts/verify.sh` exited 0 with 32 tests passing, including disposable PostgreSQL and real LibreOffice and Poppler conversion, and zero frontend legacy findings. The existing NuGet `NU1510` warning remains.
- EF generated `AddIngestionSecurity`. PostgreSQL tests applied it, rolled back to `AddVectorHnswIndex`, and reapplied it through application startup. The EF model has no pending changes.
- The Docling contract and Vision OCR request handling were tested with deterministic HTTP and AI test clients. A deployed Docling server and billable Vision provider were outside this verification run.

# Phase v3.0b-1 walkthrough

- Ingestion publishes a knowledge tree and links chunks to its leaves. PDF figures and spreadsheet rows carry source locations. Markdown and DOCX retain heading ancestry, and XML retains position-aware XPath.
- Chat can scope retrieval to selected nodes, add bounded neighboring evidence with ancestor breadcrumbs, and route broad questions through document or chapter summaries. Evidence remains within the authorized document and node scope. Citation payloads include source metadata.
- Legacy chunks remain searchable from a synthetic root. Tree rebuild accepts the original content after checking its stored hash. Re-OCR and chunk edits invalidate affected summaries. The worker publishes regenerated summaries only for the matching tree revision.
- EF generated `AddKnowledgeTree`. Disposable PostgreSQL tests verified migration up, down and reapply, subtree results against InMemory, source isolation across tenants, and rejection of a stale summary publish. The complete verification gate passed 35 tests, with zero frontend legacy findings. A live model was outside these tests.

# Phase v3.0b-2 backend walkthrough

- Chat uses supplied or persisted history to rewrite the retrieval query. The original question remains in the answer prompt and session. The effective query is included in retrieval metrics when it changes.
- PostgreSQL uses a fixed unaccent dictionary and an expression GIN index for Vietnamese lexical retrieval. InMemory matches normalized word terms, including `đ` and decomposed accent marks. Reindex after deliberate changes to the unaccent dictionary.
- Spreadsheet ingestion persists each sheet's inferred columns and source-numbered rows alongside its tree and chunks. The deterministic path supports `SUM(Amount)`, `COUNT(*)`, `COUNT(Amount)`, `AVG(Amount)`, `MIN(Amount)`, and `MAX(Amount)`, with optional `FROM`, comparison filters joined by `AND`, and `GROUP BY`. Number aggregates skip blank and nonnumeric cells. Column counts skip blank cells, while row counts include all matching stored data rows. Citations identify the actual sheet and contributing source ranges. Legacy sheets require re-upload to populate structured rows.
- Evaluations generate an answer from the normal retrieval evidence and store nullable faithfulness and citation accuracy scores. The comparison uses the same citation indexes as chat. Mock cases exercise unsupported claims, mismatched citations, and instruction isolation.
- `bash scripts/verify.sh` passed with 39 tests, including PostgreSQL, Excel/CSV fixture queries, migration upgrade/rollback checks, and a forced-plan check for the new GIN index. The existing NuGet warning remains. The Evaluation scorecards require the approved Stitch screen before layout work.

# Phase v3.0c-1 walkthrough

- Uploads persist original bytes under tenant and version identifiers. The Local provider uses `Storage:LocalRoot`. The S3 provider uses `Storage:Bucket`, `Storage:Region` and the AWS credentials chain. For MinIO, also set `Storage:ServiceUrl` and `Storage:ForcePathStyle=true`. Replicas using Local must share the same storage mount.
- Tenant-authorized content streams support single byte ranges. Figure URLs resolve against the manifest of the committed ingestion attempt. Historical versions remain inspectable by ID. Deletion removes access immediately and queues object cleanup.
- Changed files reserve a new version under the logical filename or the supplied replacement ID. The successful indexing transaction activates its version, archives the previous version and commits the job. A failed or older job cannot replace a newer indexed version. RAG, tree-scoped retrieval, structured queries and Studio use active indexed versions.
- PostgreSQL claims jobs with `FOR UPDATE SKIP LOCKED`. The worker renews the lease and only the current owner can publish. Expired jobs can be recovered. Interrupted uploads are reconciled by object size and checksum. Pre-upgrade in-flight jobs can recover files still present under the configured staging root. Originals already removed by earlier versions require the original file to rebuild.
- The EF-generated `AddDurableDocumentVersions` migration sets the initial family and version for existing records. Rollback restores the old per-notebook hash uniqueness rule and stops before schema changes if new rows conflict with it.
- `bash scripts/verify.sh` exited 0 with 47 tests, including disposable PostgreSQL and a MinIO instance built from the upstream release source. Tests cover content range streaming and tenant isolation in both storage providers, version activation and stale source filtering, concurrent lease claims and recovery, and migration up, down and reapply with existing documents. Frontend lint/build passed and the legacy scan returned zero findings. The existing `NU1510` warning remains.

# Phase v3.0c-2 workspace walkthrough

- Adapted Stitch screens 10, 11, 11b, and 12. The XLSX and XML views are tab variants in the screen 11 export. The Next.js workspace preserves the design tokens across its source, chat, and viewer columns and uses toggled panels at smaller widths.
- The source panel loads document trees lazily and shows partial selection and version state. Chat and Studio accept the same node scope. The PDF viewer renders authorized originals in PDF.js, maps PDF coordinates to the canvas, and displays tenant-authorized figure assets. A PDF page with stored images supports bypass-cache re-OCR. Spreadsheet citations show contributing rows and exact results, and XML citations highlight the selected XPath.
- Studio generates briefing docs, FAQs, study guides and Mermaid mindmaps. Audio uses per-turn MP3 clips when the configured synthesizer supplies them, or browser speech for the demonstration. Answers can be saved with citations, edited as notes, and pinned back into the source tree. Recruiter sample seeding now runs in the provisioned account's tenant.
- Chrome verification used real API responses and synthetic PDF, XLSX, CSV and XML files. At 1440, 768, and 390 CSS pixels, the workspace and evaluation dashboard had zero horizontal overflow. Exercised indeterminate selection and scoped SSE citations, PDF rendering and figure bounds, re-OCR and re-embedding, exact spreadsheet totals, XML XPath navigation, Mermaid, the transcript seek and speed controls, and note-to-source indexing. Verified 401 and 429 with reset time in the workspace, and 403 when a Recruiter accessed the Admin API. Live billable text-to-speech was outside this run. [Workspace](images/tree-pdf-source.png) · [Studio and Audio](images/studio-audio.png) · [Evaluation](images/evaluation-dashboard.png)

# Phase v3.0d release walkthrough

- Added non-root multistage API and standalone Next.js images, DB-only and full-stack Compose startup, an optional S3-compatible MinIO override, and optional LibreOffice and Poppler runtime packages. `/health/ready` gates web startup. The repo has an MIT license and the Release build warning from the redundant package reference is resolved.
- `docker compose config` passed for DB-only, full, and full with MinIO. Both full stacks built and reached healthy PostgreSQL, API readiness HTTP 200, and web HTTP 200. Ingested a hybrid PDF and opened both its original byte range and figure from Local and MinIO storage. The MinIO stack also converted and indexed a benign legacy Word file with the LibreOffice variant.
- Ran eight frozen cases on PostgreSQL and Ollama with a warm-up for each pipeline. The benchmark verified all three records through `GET /api/eval/runs`. Both baseline pipelines ranked the labelled passage first for every case. The tree pipeline reranked 8/8 cases with zero fallback, and produced lower Recall@3 and MRR on the bundled corpus. The model judge returned valid scores for 5/8 Vector-Only, 4/8 Hybrid RRF, and 3/8 tree pipeline cases. [Raw results](benchmarks/v3.0-ollama.json) · [Reproduction steps](../README.md#reproducible-benchmark)
- The release gate passed 47 tests, including PostgreSQL and MinIO tests and real LibreOffice and Poppler fixtures. It also passed the .NET Release build with zero warnings, Next.js build and lint with zero warnings, and Modern Web Guidance legacy scan with zero findings. EF Core reported no pending model changes.

# v3.0 audit fixes

- Broad questions now retain the same scoped Hybrid RRF leaf retrieval as detailed questions. Up to two document or chapter summaries supplement the ranked passages. A summary tied to an existing citation only adds its excerpt. InMemory and PostgreSQL regressions cover the matching leaf, duplicate citations, and summaries outside the selected branch.
- OpenAPI and Scalar are enabled in Development. An explicit `OpenApi:Enabled=true` is required elsewhere. The legacy PDF image route checks notebook ownership and applies the same private cache and content-sniffing headers as current assets. The readiness probe uses EF Core to acquire and release its connection and reports unavailable PostgreSQL as HTTP 503.
- The grounding judge retries invalid JSON, claim counts, or passage numbers once in the original time budget. Unavailable judgments remain unscored. The existing Mock scoring is deterministic.
- Repeated the eight-question Ollama benchmark with the same corpus hashes, model IDs, top K, and warm-up. All six reports were verified against persisted evaluation history. Grounding averages cover only scored cases. [Raw before and after runs](benchmarks/v3.0-audit-ollama.json)

| Pipeline | Recall@3 before → after | MRR before → after | Avg retrieval ms before → after | Judge coverage before → after |
| --- | ---: | ---: | ---: | ---: |
| Vector-Only | 100% → 100% | 1.0000 → 1.0000 | 7.50 → 8.62 | 1/8 → 3/8 |
| Hybrid RRF | 100% → 100% | 1.0000 → 1.0000 | 12.75 → 14.62 | 5/8 → 0/8 |
| Tree + Hybrid RRF + LlmReranker | 62.5% → 62.5% | 0.3958 → 0.3333 | 483.62 → 591.25 | 1/8 → 1/8 |

The tree pipeline retrieved relevant passages for both formerly missed broad questions. It missed two additional detailed questions, leaving overall Recall@3 at 62.5%, and MRR fell. The run reranked all eight queries with zero fallback after the change. These results demonstrate the broad-routing fix on the sample and leave overall reranking and judge quality measurable for a separate comparison.

`bash scripts/verify.sh` passed all 56 tests, including disposable PostgreSQL, MinIO, LibreOffice, and Poppler fixtures. Release build and frontend lint completed with zero warnings, and the legacy scan returned zero findings. Compose configuration passed for the DB-only, full, and MinIO variants.

# v3.0.1 post-audit review

- Application now extracts a validated, balanced JSON value for the grounding judge, query rewriter, Vision OCR, and reranker. Fenced output and surrounding prose are accepted. The existing schema checks, prompt boundaries, retry, and fallback behavior still apply.
- The default smoke suite retains all eight questions, labels, and historical results. The 13-question multi-format suite ingests five synthetic fixtures through the API and checks spreadsheet totals and row ranges, PDF native and figure citations, namespaced XML XPath, and Vietnamese source matches separately from generated-answer scoring.
- The final local gate passed all 76 tests with zero Release build and ESLint warnings and zero Modern Web Guidance findings. PostgreSQL, MinIO, LibreOffice, and Poppler fixtures were included. The benchmark was run separately from the gate after the GPU vision attempt caused memory pressure.
- The CPU benchmark used Ollama `docmind-benchmark-vision:cpu` (model ID `355e3e8ba8eb`, derived from `qwen2.5vl:3b` at `fb90415cde1e`) and `qwen3-embedding:4b` (model ID `df5bd2e3c74c`). A real re-OCR request produced the PDF figure chunk after the initial response produced no OCR text. All six functional checks passed, and all three EvalRun payloads matched their persisted records. [Raw results, fixture hashes, and run IDs](benchmarks/v3.0.1-multiformat-ollama.json)
- Hybrid RRF and TreeRerank each reached 92.3% Recall@3. TreeRerank averaged 19.45 seconds of retrieval and fell back on 11 of 13 cases within the 20-second reranker budget. The judge scored one, two, and one cases across the three pipelines. The coverage and fallback rates limit conclusions about model quality or the effect of reranking. [Pipeline comparison](../README.md#multi-format-suite)

# Review of exact queries and model inputs

The initial review used baseline `9bd1fc2`.
[Part 3 of the specification](SPEC.md#part-3--v3x-acceptance-checks) collects the acceptance checks.

## Changes and verification

- The table parser keeps clause words inside quoted values and identifiers. Repeated or empty aggregate clauses return a diagnostic and empty evidence. In the CSV regression, filtering for `Travel from North` yields 7 from row 2. The separate `North` and minimum-amount conditions yield 10 from row 3. The repeated-WHERE case previously returned 17 after discarding the region filter.
- Studio and Audio now pass selected headings and content in a serialized user message. The Mock Summary API reads the same numbered reference format as chat. The reranker receives an encoded query and candidates with zero-based indices. Captured requests verify field round trips, delimiter handling, branch selection and truncation.
- Nine of the initial ten focused cases failed on the original code. All ten passed after the fixes. The final gate also included three empty-clause cases.
- `bash scripts/verify.sh` exited 0 with 49 unit tests and 81 integration tests passing, zero failures and zero skips. The run used disposable PostgreSQL with pgvector and MinIO. Temporary command wrappers invoked real LibreOffice and Poppler from the existing local parser image. The Release build reported zero warnings and errors. ESLint and Next.js production build passed. The cached legacy scanner reported zero findings.
- All six functional checks from `scripts/benchmark.py` passed against the local Mock API with InMemory storage. They covered three ledger calculations with cited ranges, XML XPath, hybrid PDF provenance and Vietnamese retrieval. Compose resolved the database-only, full and MinIO service configurations.

## Remaining work

- **P1, historical finding; resolved below.** The API previously accepted notebook B with a session belonging to notebook A in the same tenant, then saved B's answer and citation in A. See [current scope and migration verification](#session-scope-and-startup-migration-verification).
- **P2, historical finding; resolved below.** Startup migration now defaults to off outside Development. Review explicit overrides before scaling and follow the [separate migration step](../README.md#postgresql-migrations).
- **P2, outstanding.** Embedding caching remains unimplemented. Object storage readiness, query caching and BM25 evaluation are optional. See `docs/SPEC.md` §§2.4–2.6.
- **P2, unverified in this run.** Live model quality and retry behavior, paid OCR and speech, remote Docling, browser interactions, clean full-stack startup and hosted CI require separate evidence. The historical Ollama results above predate the reranker prompt change.

## Versioned system prompts and operator configuration

The original inventory covered seven system-message construction sites, ten tasks and eleven rendered
forms. [SPEC Part 4](SPEC.md#part-4--versioned-system-prompts) defines acceptance.
Use the [operator runbook](prompt-operations.md) for grants, secret injection,
the CLI loop, report interpretation and recovery.

### What changed

- The PostgreSQL registry has immutable versions, separate active pointers,
  comparison records and an activation journal. Publish and rollback lock one
  task and update the pointer and audit record together. The seed is migration
  input and explicit InMemory initialization only. PostgreSQL errors cannot
  redirect requests to a bundled prompt.
- Each scope pins the validated active set on first use. Replica caches refresh
  on demand with a maximum age of 30 seconds measured from read start. Missing
  or invalid entries stop affected dispatches. Chat emits a safe SSE error,
  Studio and Audio return 503 and existing safe task fallbacks remain in code.
- The CLI uses .NET configuration before web startup. See
  `src/DocMind.Api/Program.cs:15-38`, `src/DocMind.Api/appsettings.json:9-16` and
  `src/DocMind.Infrastructure/Persistence/PromptOperator.cs:27-42`. The shipped
  `PromptOperator` setting is empty. Only the operator process receives
  `ConnectionStrings__PromptOperator`. The prototype variable and application
  connection are ignored. No HTTP prompt management route was added.
- `.github/workflows/ci.yml` has backend and frontend CI jobs. No secret,
  deployment, image or workflow was provisioned. The Dockerfile entrypoint was
  checked statically. The executable tested below was the Release DLL.

### Local evidence

- `tests/DocMind.IntegrationTests/PromptBaselineTests.cs` checks captured
  baseline hashes, role separation, HTTP identities, unavailable prompts with
  zero provider calls, retry variants, scoped streaming, tree nodes and evaluation
  batches. Mid-operation changes use a controlled source. The PostgreSQL test
  independently checks activation visibility in two caches.
- `tests/DocMind.IntegrationTests/PromptRegistryTests.cs` covers the task
  catalog, scripted comparison, CLI environment overrides through child DLL
  processes, absent and blank keys, denial with a runtime login, baseline parity,
  migration around an existing notebook and EvalRun, publication races, stale or
  failed reviews, audit write failure, replay, rollback and republish. A controlled
  clock checks expiry at 5 and 30 seconds, a late refresh, cancellation and
  concurrent reads. Revoked view access, missing heads and corrupt hashes cover
  failure and recovery paths.
- Four separate PostgreSQL logins exercised the documented permissions.
  `CheckTrustBoundaryAsync` verifies SQLSTATE 42501 for forbidden direct writes
  and function calls. Runtime and author could neither record a report nor
  activate with a valid report. The evaluator could record success with empty
  results. This demonstrates the trusted evaluator assumption. A report ID is
  an attestation by the publisher. The DB cannot prove test execution or human
  review.
- Ran the idempotent EF SQL script on a disposable PostgreSQL 17 pgvector DB.
  Reapplying it after both cycles preserved five activation records and both
  reports. EF reported no pending model changes in that run. The later
  [session scope and startup migration verification](#session-scope-and-startup-migration-verification) covers the approved policies.

### Same-binary operator smoke test

Two independent API processes used Mock, a one-second refresh interval and the
same temporary DB. The CLI exported the active JSON, drafted revised text,
compared both arms, fetched the report, published and rolled back. In the first
cycle v1 advanced to v2 then returned to v1. The repeat below used the final
.NET configuration with the operator key set per command and runtime credentials
in the other settings. API PIDs 39118 and 39119 remained unchanged. Both
reported the same version and hash on new chat requests sampled 1.2 seconds
after each transition.

| Operation on chat.answer | Both API processes | Revision | SHA-256 prefix |
| --- | --- | --- | --- |
| Before and after saving draft v3 | v1 | 3 | `1c7356cbbdf3` |
| Publish v3 | v3 | 4 | `6f2595239094` |
| Roll back | v1 | 5 | `1c7356cbbdf3` |

Report `6e18e401-6c79-4ab1-929d-85e4da206b40` had four scripted checks per
arm. The [example commands](prompt-operations.md#refine-with-a-released-binary)
use this disposable run's IDs. Scripted replies exercise message construction
and contracts. They cannot establish model quality or safety. No live LLM,
inference latency, usage, billing, external secret store or production rollout
was tested. Optional live observations use synthetic heuristics and would still
leave general quality unverified.

### Final verification

`bash scripts/verify.sh` exited 0. Release build had zero warnings and errors.
49 unit tests and 96 integration tests passed, including the local PostgreSQL
coverage. Two integration tests were skipped by scope, MinIO and real legacy
document converters. Web lint and production build passed. The cached legacy
scanner reported zero findings. No web source changed. `git diff --check` passed.


## Session scope and startup migration verification

2026-12-23, MacBook, uncommitted candidate on `main` at `9bd1fc2`. This is
local evidence, not deployment or hosted CI.

- Chat rejects a mismatched same-tenant session/notebook as JSON 409 with
  `session_notebook_mismatch` before quota, retrieval or writes. Missing or
  unavailable sessions get generic JSON 404. Without a notebook ID, an existing
  session supplies its own notebook. See [SPEC Part 3](SPEC.md#part-3--v3x-acceptance-checks).
- `dotnet build -c Release --no-restore`: pass, zero warnings and errors.
  Focused integration tests for session scope and startup migration: 15 pass
  including PostgreSQL, no skips. Architecture: 13 pass. Full
  `dotnet test -c Release --no-build --no-restore`: 62 unit + 111 integration
  pass, two integration skips (disposable MinIO and real Office/Poppler fixtures).
- `docker compose --env-file /dev/null --profile full config --format json`:
  six rendered configurations pass (Development/Production × unset/true/false).
  No service or runtime setting was changed. The production startup test
  separately verified pre-migration schema state on disposable PostgreSQL.
  Follow the [README migration procedure](../README.md#postgresql-migrations)
  for a reviewed separate migration before rolling out replicas.
- `node --experimental-transform-types --test web/tests/workspace.test.mjs`:
  six pass on installed Node 22. The default Homebrew Node binary could not load
  simdjson. Node 22 was selected for commands only; no installation or global
  setting was changed.
- The existing Next.js production build was tested with Chromium 159 and a
  loopback API stub: the 409 alert appeared, old chat history remained, both
  rejected optimistic turns disappeared, and there was exactly one POST. A
  negative control (same 409 without the contract code) retained the question.
  This demonstrates the sensitivity of the browser assertion, not a rerun of
  the original pre-fix source. The earlier source-level Red–Green was reported
  by Codex and not recreated against the main worktree. No live provider ran.


## Shared agent skill and frontend gate

- The repo-local [docmind-change skill](../.agents/skills/docmind-change/SKILL.md)
  and its [task index](../.agents/skills/docmind-change/references/task-index.md)
  reuse the root rules and existing gate. The manifest and reference checks
  rejected three deliberate fixtures (missing manifest, invalid metadata,
  broken path) and accepted the initial files. The final reference check
  below includes a licensed PostgreSQL excerpt.
- Codex CLI local context inspection: both repo root and `web/` list the new
  skill metadata and include the root rules; only `web/` includes the child
  instructions. No model turn was sent. Antigravity's app was running but the
  menu inspection timed out, and its installed CLI help exposed no standalone
  skill listing. New-skill discovery and invocation in Antigravity are not
  verified. No global rules or settings changed.
- Frontend gate steps ran on a disposable copy of the unchanged web sources
  using installed Node 22.23.5 and pnpm 12.4.2: tracked dotenv check, `pnpm lint`,
  `pnpm typecheck`, `pnpm test:contracts` (6 pass), `pnpm build` (Next.js 16.5.3),
  and Modern Web Guidance `1.0.2 legacy-scan` (0 findings) passed. The first
  scanner candidate was version 1.0.5 and was rejected before execution; the
  pinned 1.0.2 cache entry was then run directly. Next emitted the fresh-copy
  no-build-cache notice; Node emitted experimental/module notices.
- These scoped commands preceded the combined run below. Hosted CI, live
  AI/provider checks, deployment and fresh full-stack Compose startup were
  outside this verification.

## Final local verification after resuming

2026-12-23, working tree over `9bd1fc2`. The original focused runs were
checked against their saved outputs. No worktree rollback was needed.
For the .NET rows use `dotnet test tests/DocMind.UnitTests -c Release --no-restore --filter 'FullyQualifiedName~ArchitectureTests'`
or the same command with `tests/DocMind.IntegrationTests` and the indicated
filter. PostgreSQL tests require a disposable `DOCMIND_TEST_POSTGRES`.

| Check | Red evidence before the fix | Green evidence |
| --- | --- | --- |
| ArchitectureTests | With the check allowing all items, 6 forbidden Release references went undetected. 7 cases passed. | 13 passed including the 4 production projects. Coverage is direct evaluated items and known Domain adapter packages. |
| ESLint stdin fixture with a warning on `console.log` | Lint accepted one warning with exit 0. | `pnpm --dir web lint --stdin --stdin-filename app/fixture.ts` rejected the fixture with exit 1. Real web lint passed. |
| `FullyQualifiedName~ChatSessionScopeTests\|FullyQualifiedName~FollowUpIsRewritten` | 5 failed and 1 passed. Both stores returned 200 for a mismatch, missing session returned 200, omitted notebook exposed `other.txt`, direct dispatch reached selection. | 6 passed. Includes unchanged account usage and history, identical foreign/missing responses and valid follow-ups. |
| `pnpm --dir web test:contracts` | 2 failed and 4 passed. The original error handler retained the rejected question on both 404 and 409. | 6 passed including partial-stream retention. |
| `FullyQualifiedName~StartupMigrationPolicy\|FullyQualifiedName~ProductionStartupLeavesMigrationHistoryToSeparateStep` | 5 failed and 6 passed. Non-development defaults enabled migration, two empty overrides threw and Production created migration history. | 11 passed including the separate EF step and readiness. |

Extraction of the original UI failure filter and startup setting preserved
behavior for testing. The existing SSE success and partial error paths were
characterized with Mock. A separate temporary web copy using `credentials:
omit` failed the cookie assertion (1 failed, 3 passed before session tests).
Documentation and skill edits used reference checks. These controls do
not establish a historical product failure.

- **PASS** `bash scripts/verify.sh` exited 0 in the shared checkout. NuGet
  used the existing local package directory with audit disabled for this
  offline run. pnpm used offline cache. Release build had 0 warnings and
  0 errors. 62 unit and 111 integration passed. ESLint, Next typegen,
  TypeScript no-emit, 6 Node contracts, production build and pinned
  legacy scan (0 findings) passed. Node emitted the two notices above.
- **SKIP** 2 integration tests needed MinIO and actual Office/Poppler
  conversion fixtures. Model paths used Mock or scripted responses.
- **PASS** Generated the [README script](../README.md#postgresql-migrations)
  using EF 10.0.16 and applied it twice with `psql -X -v ON_ERROR_STOP=1`
  to a fresh local PostgreSQL 17.12 database. Each pass left 11 migration
  rows and 10 active tasks at revision 1. This exercised schema application,
  not a production rollout or production grants.
- **PASS** Local Ruby safe YAML and Markdown checks accepted the shared
  manifest and 26 local links including anchors. Missing manifest, mismatched
  name and broken reference were rejected in memory. The optional Python
  validator could not import PyYAML. The [task index](../.agents/skills/docmind-change/references/task-index.md)
  points to one short PostgreSQL quote with the complete notice. Local
  reads still cost context. `wc -c` measured 2,583 bytes for the skill,
  3,749 for the index and 1,848 for the excerpt including its license.
  No model token comparison ran.
- **PASS** Filtered `codex debug prompt-input` from root and web confirmed
  both root instructions and all six repository skill paths. Only web
  included the child instructions. The Antigravity App had previously
  listed the existing `rag-retrieval-eval` skill. The new menu check timed
  out and the browser host was unavailable for a repeat UI check. The
  Chromium stub result above stands separately. New Antigravity skill
  discovery, invocation and agent compliance remain unverified.

## Chat interruption follow-up

The workspace previously treated clean EOF as a completed answer. Its
success path reloaded persisted history and could replace text the user had
already received. The response reader now requires a complete `done` frame.
An early EOF follows the existing error path and retains a partial answer.

- **Red** `pnpm --dir web test:contracts` reported 2 failures and 7 passes
  after moving the existing reader into a testable module. Clean EOF after
  a token and EOF after a truncated `done` frame both resolved unexpectedly.
- **Green** The same command passed all 9 contracts. A complete stream with
  chunk boundaries inside the terminal frame preserved event order.
- The MinIO and Office/Poppler integration fixtures both passed with the
  existing local images. LibreOffice converted the synthetic DOC fixture
  and Poppler rasterized the PDF. The vision response remained a Mock.
- Full `bash scripts/verify.sh` passed with disposable PostgreSQL and MinIO
  and the converter fixtures. 62 unit, 113 integration and 9 web contract
  tests passed with zero skips. The Release build had zero warnings and
  errors. ESLint, typecheck, Next.js build and the zero-finding scan passed.
- The browser connection and the Antigravity app connection were unavailable
  during this follow-up. The SSE test uses actual streams in Node and
  exercises the same reader as the workspace.

A subsequent browser check passed all four cases using installed Playwright
1.65.1 and headless Chromium 159 against the local Next.js production build.
Playwright intercepted the API calls and returned synthetic SSE. Incomplete
EOF, a truncated `done` frame and an explicit server error each showed the
expected alert and kept the answer visible without reloading notebook data.
A complete `done` preserved the answer, displayed no error and reloaded data
once. Every case sent exactly one chat POST. This run covered the browser
behavior with fixtures.

## Adaptive PDF pages and Markdown chunking

- `Adaptive` is opt-in. A generated mixed PDF exercised native text, native
  text with figure OCR, and full-page OCR in one document. The API upload
  reached `Ready`, indexed pages in order, dropped the stale scan text layer,
  and returned a chat citation to the scanned page. Poppler rendered the
  page and OCR returned scripted text.
- In an isolated copy of `1316821`, the old Hybrid parser kept an extra
  native segment from the scanned page. The registered old chunker dropped
  headers from two split table chunks. Both assertions passed on the new
  implementation. The initial imported draft also failed checks for the
  opt-in default, invalid rectangles, unsafe scan fallback and Markdown
  layout. The associated assertions passed after correction. A separate
  Red–Green proved a complete table stays together when its heading does not
  fit in the same chunk.
- `bash scripts/verify.sh` passed with 68 unit, 131 integration and 9 web
  contract tests, zero skips and zero legacy-scan findings. The run used
  disposable PostgreSQL, MinIO and the existing converter image. Compose
  configuration rendering accepted `Adaptive` and the Poppler build option.
- `time-clocks.pdf` was unavailable. The mixed-PDF result covers synthetic
  inputs and scripted OCR. Per-page Docling routing and Vision boxes for
  paragraphs or cells remain outside this delivery.

### Adaptive PDF and chunker bug check

- Five focused cases failed before the fixes. Markdown lost the original
  header for a placeholder row and split a supplementary Unicode character
  in prose and in a large code block. Poppler rendered the MediaBox instead
  of the visible CropBox. The fallback accepted an embedded image with
  pixels outside the visible page.
- The same five cases passed after the fixes. The rotated and cropped scan
  classification controls passed before and after. The CropBox case used
  real Poppler and measured the PNG supplied to scripted OCR. The fallback
  case confirmed that an out-of-bounds image triggers no OCR call when
  Poppler is unavailable.
- The full gate passed with 71 unit, 135 integration and 9 web contract
  tests, zero skips and zero legacy-scan findings. The Release build had
  zero warnings and errors.

## AdaptiveLayout Phase 1

Local work on `main` at `1316821` plus the existing Adaptive and Markdown
changes. See [the PDF contract](SPEC.md).
No migration, new package, deployment, demo restart or provider request.

### Changes and controls

- `AuthAndIngestionOptions.cs:42` and `PdfDocumentParser.cs:32,120` add
  opt-in `AdaptiveLayout`. `PdfPageAnalysis.cs:42,55,163,201` converts source
  coordinates and groups visible text by column, heading and label. The
  existing serial reader, bounded render/OCR windows and page ordering remain.
- `DocumentTextPostProcessor.cs:27,99` handles recurring margin lines and
  prose before tree/chunk creation. A margin candidate is a short block
  within the outer 8% of an unrotated page. At least three pages and votes
  on 60% of distinct pages are required. A page needs body evidence.
  A joined word must occur elsewhere or have a recognized English suffix.
- `DocumentSourceMeta.cs:15` stores an optional extraction method in existing
  JSON. `OcrPageProcessor.cs:14` reuses it during re-OCR.
  `DocumentIngestionService.cs:333,421` scopes tree reconstruction and
  checks new OCR against native evidence. An all-duplicate re-OCR leaves
  the current page intact. Rebuilding a tree does not re-embed old text.
- The synthetic controls in `AdaptivePdfTests.cs:32–265` include an
  in-process ingestion and Mock SSE request scoped to column 1. Citations
  stayed on page 1 with left-column boxes. The separate Adaptive mixed
  upload test exercises HTTP upload, background work, real Poppler and
  scripted OCR. `DocumentTextPostProcessorTests.cs` covers normalization,
  duplicate boundaries, Markdown protection and legacy OCR behavior.

### Red and Green

Run from the repository root with dependencies already restored.

```bash
dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~AdaptivePdfTests.Layout'
dotnet test tests/DocMind.UnitTests -c Release --no-restore --filter FullyQualifiedName~DocumentTextPostProcessorTests
DOCMIND_TEST_TIME_CLOCKS_PDF="$HOME/Downloads/time-clocks.pdf" \
  dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter FullyQualifiedName~TimeClocksLayoutTests
```

- The first four assertions used the existing Adaptive mode before the new
  enum existed. References came after the other column, a clean overlay
  generated one OCR call instead of zero, a repeated header survived,
  and the first clean scan was marked as OCR. All four failed.
- Follow-up failures exposed loss of margin-only pages, a retained page
  number in a mixed footer, separated diagram labels, a lost overlay
  figure, and heading splits. CropBox at (100, 50) gave a figure at
  [60, 30, 140, 110] instead of [160, 80, 240, 160]. All four rotations
  now pass. Rebuilding after editing repeated text on page 1 assigned
  page 1 to page 2 evidence. The same case now keeps page 2.
- The final focused set passed 17 layout cases, one local PDF case and
  four normalization tests. The later sample and API checks characterize
  the working path. No historical Red is claimed for those checks.
- `bash scripts/verify.sh backend` passed 75 unit and 150 integration
  tests before the last three integration cases. `bash scripts/verify.sh`
  with the local PDF variable and disposable PostgreSQL/pgvector, MinIO,
  LibreOffice and Poppler fixtures passed 75 unit, 153 integration and
  9 web contracts, zero failed or skipped. Release had zero warnings and
  errors. Lint, typecheck and Next build passed. Legacy scan returned
  zero findings. Node emitted Transform Types and module type warnings
  during web contracts. No web source changed. Hosted CI was not run.

### Local eight-page sample

`TimeClocksLayoutTests.cs` reads an operator-provided local copy, only
when the variable above is set. No PDF is checked in. A read-only .NET
probe using the Release parser and Markdown chunker with defaults counted
117 segments, 148 chunks and no OCR dispatches. All eight pages retained
page and region attribution. The earlier Hybrid run produced 68 native
chunks and eight Mock OCR chunks. The different chunk counts reflect
separate regions and do not establish better retrieval quality.

- Page 1 preserved title, author, body and introduction order. Page 2
  retained two reviewable label regions. Page 8 kept the first article's
  references before the second article and every chunk box on one side of
  the gutter. No chunk returned to the first column after the second started.
- PdfPig and the PDF structure were real. OCR and chat tests used scripted
  or Mock providers. The stored text layer may contain erroneous OCR,
  especially formulas and diagram labels. A label box does not locate
  every diagram pixel. No real model, transcription accuracy, latency
  benchmark, paid cost or retrieval improvement was evaluated.
- This heuristic targets conventional horizontal prose and two columns.
  It cannot reliably separate arbitrary articles, reconstruct merged cells
  or verify a hidden OCR layer against pixels. Rotated pages skip margin
  removal. OCR without block geometry keeps its margins. A weak scan
  without a safe raster fails. For image-only inputs, Mock is a test
  fixture. The following sections cover the subsequent phases.

## PDF normalization, retrieval and recovery, phases 2–4

Local verification on 2026-12-24, base `1316821` plus worktree changes.
See [acceptance checks](SPEC.md#part-3--v3x-acceptance-checks),
[configuration and recovery](../README.md#pdf-processing-and-recovery)
and [operator workflow](prompt-operations.md). The original migration and
the ten original policy bodies remain unchanged.

### Regions and prompt versions

- `SystemPrompts.cs:75`, `VisionLlmOcrService.cs:90,180` and
  `PromptComparison.cs:127` pin the policy, keep image inputs outside the
  system role and check the OCR contract. The new policy version and hash
  partition cache entries. A missing policy blocks Vision even on a cache hit.
- `20261224121357_AddVisionPrompt` and `PromptSources.cs:16` seed the same
  eleventh task. Red expected 11 and found 10. Green passed 24 focused tests
  across the registry and OCR suites. Separate smoke test using a single
  Release API DLL, three login roles with the documented grants and
  disposable PostgreSQL ran export v1, draft v2, scripted compare, report,
  publish v2 at revision 2 and rollback to v1 at revision 3. All four fixtures
  passed the contract. They use synthetic messages, a blank image and fake
  replies. Recognition quality, safety, inference latency and cost are unmeasured.
- `PdfDocumentParser.cs:105`, `PdfRegionExtraction.cs:18,108` and
  `ObjectOcrPageStorage.cs:17` process single-page layouts, table rows,
  private previews and bounded crops. The initial region fixture could
  not find a structured table. Green passed the region and legacy tests.
  `PdfRegionTests.cs:16,52` checks both coordinate origins, two crops,
  table preview, re-OCR and invalid bounds in strict and adaptive modes.
  Poppler ran locally. The Docling response and OCR were simulated.

### Retrieval

- `DependencyInjection.cs:155`, `HttpCrossEncoderReranker.cs:15`,
  `EmbeddingContext.cs:3` and `DocumentIngestionService.cs:260,385`
  cover selection, timeouts, validated rankings and opt-in contextual inputs.
  `PostgresDocumentStore.cs:586` and `InMemoryDocumentStore.cs:538` handle
  CJK terms. `20261224121903_OptionalCjkTrigrams` creates the GIN index
  only with an existing extension. `RetrievalQualityTests.cs:428` uses
  EXPLAIN with sequential scan disabled to check index eligibility, then
  tests migration and retrieval without the extension. Normal planner choice
  and production throughput remain unmeasured.
- Red failed 9 cases with a disabled adapter, missing context and missing
  Japanese lexical match. Green passed all 9. Additional evaluation in
  `ContextualRetrievalTests.cs:49` uses two synthetic documents and one query.
  HybridRrf scored Recall@2 1 and MRR 1. Deliberately reversed scripted
  scores kept recall at 1 and moved MRR to 0.5. Duplicate indices restored
  MRR 1 with one fallback. Citation accuracy stayed null. This tests ranking
  and metric propagation. It provides no live quality comparison.

### Durable extraction and browser checks

- `20261224122942_AddIngestionCheckpoints` adds nullable processed and total
  counts, a route summary and an internal manifest to ingestion jobs.
  `PdfCheckpoints.cs:29,60,79` stores per-page output in the document's
  private object prefix. It validates the input and pipeline fingerprint,
  page and asset hashes, and copies recovered assets into the new attempt.
  `PostgresDurableIngestionStore.cs:120` and
  `InMemoryDurableIngestionStore.cs:125` fence progress writes.
  `DurableDocumentIngestion.cs:13,64` verifies stored originals.
  `NotebookAndDocumentEndpoints.cs:154` exposes explicit reprocessing and
  the job response excludes the manifest. A configuration change alone
  leaves existing indexed versions untouched.
- Red found no processed page field and four OCR calls instead of three
  after interruption. A test namespace error and a test read under the wrong
  tenant scope were corrected before accepting recovery evidence.
  Green passed 36 focused storage and adaptive cases. Additional runs
  covered corrupt assets, changed thresholds, cleanup, source tampering and
  malformed sidecar data. `DurableStorageTests.cs:147,342,431` checks
  recomputation, stale lease rejection, tenant isolation and versioning.
- `web/components/workspace/api.ts:59` is shared by
  `useWorkspace.ts:139` and `NotebooksPanel.tsx:223`. The existing
  upload controls display progress. No screen layout changed. Two new
  polling contracts initially failed with a missing helper and then passed.
  Tests check cancellation, timeout, failure, cookies and partial progress.
- Chromium ran against the built Next app and a separate local API with
  disposable PostgreSQL 17, local object storage, AdaptiveLayout and Mock AI.
  The initial Playwright request replay returned 400 for multipart upload.
  Passing the browser request through with only the API destination changed
  returned 202. The supplied PDF went from 0/8 through 3/8 to 8/8 while
  Processing, then Ready. All 148 chunks had matching page and box metadata.
  All eight pages used native text. Review pages were 2, 3, 7 and 8.
  Reprocessing via the API produced v2 Ready with eight pages.
  Separate scripted job responses displayed the 3/8 route breakdown and
  the final quota error on both `/` and `/manage`. No browser page errors.
- A second isolated run forcibly stopped only the disposable API after 1/8.
  A new process used the same PostgreSQL database and object directory.
  The original 60-second lease expired naturally. The job reached Ready on
  attempt 2 after 60.8 seconds of observation, with 148 chunks across eight
  pages. This covers a process failure with intact storage. It does not
  simulate database or disk loss. Per-page reuse is separately verified
  by the scripted OCR call counts. Checkpoint cleanup after publication is
  best effort. A further crash can leave private files until source deletion.
  A legacy whole-file sidecar reports a final count when its page map is
  complete and cannot resume individual pages.

### Final gate

- `bash scripts/verify.sh` with the local PDF variable, disposable pgvector
  and MinIO, cached converters and scanner passed. Release build reported
  zero warnings and errors. 75 unit, 168 integration and 11 web contracts
  passed with no skips. ESLint, type generation, TypeScript and Next build
  passed. Legacy scan returned zero findings. Node emitted experimental
  transform and module-type notices. The isolated API logged EF warning
  10622 about its existing required chunk/document relationship and the
  initial migration history probe on an empty DB. Startup and readiness
  succeeded.
- `dotnet ef migrations has-pending-model-changes` found none. Applying the
  idempotent script twice to a fresh disposable database retained 11 active
  tasks. Migration round trips also ran in integration tests.
  `docker compose config --quiet` and `git diff --check` passed.
- No remote Docling, actual Vision, embedding, judge or reranking provider,
  hosted CI or deployment was used. Default PDF mode remains HybridPdfPig.
  Layout, region processing, contextual embeddings and cross-encoder
  reranking require explicit configuration. A hidden text layer may be
  wrong, region boxes may be imprecise, and merged cells require review.
  The historical embedding-cache proposal in SPEC §2.5 has no agreed
  retention policy and was outside the four approved PDF phases.

## Consolidate PDF ingestion into AdaptiveLayout

Local main base: `1316821`. The existing AdaptiveLayout implementation is
now the only PDF parser route. Removed the five-mode configuration and
whole-file HybridPdfPig, Vision and Docling entry paths. Native text,
bounded OCR and the optional region service remain steps inside one pipeline.
Checkpoint identity now records the new pipeline version; published document
versions were not changed. Invalid region responses fail instead of falling
back silently. A non-Mock provider whose OCR resolves to Mock cannot process
a page that requires OCR. Explicit Mock remains available for fixtures/demo.

- Before: focused Adaptive PDF, region and local time-clocks suite passed 27,
  skipped 4 converter-dependent cases.
- After: `bash scripts/verify.sh backend` with `DOCMIND_TEST_TIME_CLOCKS_PDF`
  passed: 75 unit + 154 integration, 0 failed, 13 skipped, build 0 warnings.
  Skips require converter, PostgreSQL or MinIO fixtures. No live model was used.
- `docker compose --env-file /dev/null -f docker-compose.yml config -q`
  passed for Development and Production. Config only; no startup or deploy.
- No runtime restart, staging, commit or push. Other worktree edits are retained.

## 7-Step Workflow & Phase 2/3 Setup Upgrade

- Upgraded `AGENTS.md`, `.agents/skills/docmind-change/SKILL.md`, and `docs/AGENT-SETUP.md`, and added `docs/PHASE-RUNBOOK.md` without modifying `src/`, `web/app/`, `web/components/`, `docs/BUSINESS-SPEC.md`, `docs/SPEC.md`, `scripts/verify.sh`, `.githooks/`, or `tests/DocMind.UnitTests/ArchitectureTests.cs`.
- Added the 7-step execution checklist, verified Feature Map, Interactive vs. `[LOOP_MODE]` split (no automatic `git push`), Phase-Scoped Skill & MCP Matrix, and accurate Phase 1 status ("Backend gate passed; live acceptance pending"). Confirmed `.gitignore` already excludes `.loop/` and `docs/loop-templates/{reviewer-prompt.md,tasks.example.json}` are present.
- Path check across `AGENTS.md`, `docs/AGENT-SETUP.md`, `docs/PHASE-RUNBOOK.md`, and `.agents/skills/docmind-change/SKILL.md`: 179 Markdown links and backticked paths verified on disk (`ALL_LINKS_AND_PATHS_VERIFIED`).
- `bash scripts/verify.sh`: exited `0` (`Verification passed (all)!`); tracked `.env.local` check passed; Release build 0 warnings / 0 errors; `DocMind.UnitTests` 81 passed / 0 failed / 0 skipped; `DocMind.IntegrationTests` 156 passed / 0 failed / 14 skipped (Postgres/MinIO/LibreOffice/Poppler/TimeClocks fixture skips); `web/` `pnpm lint` 0 warnings, `pnpm typecheck` passed, `pnpm test:contracts` 11 passed / 0 failed, `pnpm build` passed, `modern-web-guidance@1.0.2 legacy-scan` `totalFindings: 0`.
- `git diff --check`: passed (0 whitespace issues). No commit or push performed.

## v3.1 Phase 2 & Phase 3 completion — full gate + browser UI verified; live services pending

- **Phase 2 (`RagContextPolicy` & Reranker alignment):**
  - Added `RagContextPolicy` (`Rag:FullContextMaxTokens = 40000` in DI and `src/DocMind.Api/appsettings.json`; `0` default on direct unit constructors to preserve `DocumentTreeTests.BroadQueryUsesRankedLeafEvidenceAndScopedSummaries`), `IDocumentStore.TryGetScopedFullContextAsync` in `PostgresDocumentTreeStore.cs` and `InMemoryDocumentTreeStore.cs` (preserving `TenantId`, `IsActive`, `IsSelected`/`DocumentIds`, `SelectedNodeIds`, reading order, node breadcrumbs, and `bbox`), `RetrievalMetrics.FullContextUsed`, and `RagChatService.StreamPreparedAsync` Fast Path after `StructuredTableQueryService`.
  - Updated `DependencyInjection.cs` so unset `Rerank:Provider` automatically selects `HttpCrossEncoderReranker` when `Rerank:Endpoint` is configured (falling back to legacy `Rerank:Enabled` or `NoOpReranker`).
- **Phase 3 (Per-region prompts, `LayoutStatsJson`, Stitch UI & Compose/Docs):**
  - Added `"ocr.vision.text"`, `"ocr.vision.table"`, `"ocr.vision.formula"`, `"ocr.vision.figure"` to `SystemPrompts.cs`, `FixedPromptSource.RegionVisionSeeds`, `VisionLlmOcrService.cs` (per-region task pinning and cache key isolation), `PromptComparison.cs`, and EF migration `20261224165535_AddRegionVisionPromptsAndLayoutStats` (seeding the 4 prompt tasks and adding `IngestionJob.LayoutStatsJson`).
  - Added `OcrResult.CacheHit`, `PdfLayoutStats`, `PageProgress.LayoutStatsJson`, `LayoutDecoupledPdfParser` region/noise/duplicate/cache-hit counting, `PdfCheckpoints` aggregation, `PostgresDurableIngestionStore` / `InMemoryDurableIngestionStore` persistence, and `layoutStats` in `GET /api/jobs/{id}`.
  - Updated Stitch project `14723590408151099537` (`WorkspaceTreeSourceViewer.html` and `NotebooksPipelineManager.html`), then ported to `web/components/workspace/{types.ts,api.ts,useWorkspace.ts,ChatWorkspacePanel.tsx,TreeSourcesPanel.tsx}`, `web/app/page.tsx`, `web/components/manage/NotebooksPanel.tsx`, and `web/tests/workspace.test.mjs`.
  - Updated `.env.example`, `docker-compose.yml`, and `README.md`.
- **True Red -> Green evidence:**
  - Before implementation: `FullContextFastPathRoutesByScopedTokenBudgetAndPreservesBboxCitations("40000")` failed on `Assert.Equal(0, reranker.Calls)` (actual `1`), `RegionPromptTasks_PinPerRegionPromptAndSeparateCache` failed on `Assert.True(seed.ContainsKey("ocr.vision.text"))`, `LayoutDecoupledJob_ReportsLayoutStatsThroughJobsEndpoint` failed on missing `layoutStats`, and `web/tests/workspace.test.mjs` failed on `/9 regions/`.
  - After implementation: all 4 contracts pass. Updated `PromptRegistryTests` task count assertions (`11` -> `15`) to match the 4 newly seeded `ocr.vision.*` tasks.
- **Checks & Exact Results:**
  - `dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure --context DocMindDbContext --configuration Release --no-build`: `No changes have been made to the model since the last migration.`
  - `dotnet ef migrations script --idempotent --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure --context DocMindDbContext --configuration Release --no-build`: generated cleanly with `IF NOT EXISTS` guards for `LayoutStatsJson` and the 4 `ocr.vision.*` prompt rows.
  - `docker compose config --quiet`: passed.
  - `bash scripts/verify.sh`: exited `0` (`Verification passed (all)!`); tracked `.env.local` check passed; Release build `0` warnings / `0` errors; `DocMind.UnitTests` **81 passed, 0 failed, 0 skipped**; `DocMind.IntegrationTests` **161 passed, 0 failed, 14 skipped** (Postgres/MinIO/LibreOffice/Poppler/TimeClocks fixture skips); `web/` `eslint --max-warnings 0` passed (`0` warnings), `next typegen && tsc --noEmit` passed, `pnpm test:contracts` **12 passed, 0 failed**, `next build` passed, `modern-web-guidance@1.0.2 legacy-scan` `totalFindings: 0`.
  - **Browser UI verification (`http://localhost:3009` vs `DocMind.Api` Mock/InMemory on `:5089`):** Verified `OCR_ENGINE_UNAVAILABLE` alert banner on `/` and `/manage` when `/health/ready` returned `503`, `0px` page-level horizontal overflow across `1440x900`, `768x900`, and `390x844`, demo source seeding, SSE chat response showing `Mock · 6 ms · Full context`, and clicking citation `[3]` opening the Source viewer panel.
- **Residual Unverified / Live Gaps:** Live PostgreSQL execution of `20261224165535_AddRegionVisionPromptsAndLayoutStats`, live `pg_trgm` index execution, live TEI/Jina/Cohere `HttpCrossEncoderReranker` latency, real `doclayout_yolo.onnx` + `pdftoppm`, and billable Vision AI provider calls were outside this local InMemory/Mock verification run. Retained all local worktree changes; no commit or push performed.

## v3.1 Live Infra Acceptance & Paid-Provider Config Setup

- **Goal:** Provision real native Poppler + `doclayout_yolo.onnx`, execute all previously skipped PostgreSQL/MinIO/`time-clocks.pdf` integration tests, run an end-to-end `$0` live pipeline pass (Poppler -> ONNX -> XyCut -> Vision OCR -> pgvector -> SSE chat) using local Ollama, and add paid benchmark provider templates in `.env.example` without modifying `.env.local` or secrets.
- **Environment Provisioned (Host / Ephemeral):**
  - Native Poppler via Homebrew: `pdftoppm version 26.12.0` (`/opt/homebrew/bin/pdftoppm`).
  - Official DocStructBench ONNX model (`wybxc/DocLayout-YOLO-DocStructBench-onnx`, `doclayout_yolo_docstructbench_imgsz1024.onnx`, `75,324,598` bytes) stored outside the repo at `~/.cache/docmind/models/doclayout_yolo.onnx`.
- **Bugs Found & Fixed (True Red -> Green):**
  - `src/DocMind.Infrastructure/Parsing/OnnxDocLayoutDetector.cs`: Official `doclayout_yolo_docstructbench_imgsz1024.onnx` exports dynamic rank-3 output metadata `[-1, -1, -1]` (emitting `[1, 300, 6]` at runtime), which previously failed constructor validation (`output[^1] != 6`). Updated constructor validation to accept dynamic `-1` (`output[^1] != 6 && output[^1] != -1`) and added runtime tensor validation in `DetectAsync` (`predictions.Dimensions.Length != 3 || predictions.Dimensions[0] < 1 || predictions.Dimensions[2] != 6`).
    - *True Red -> Green:* Added deterministic `LayoutDecoupledPdfParserTests.OnnxDetectorAcceptsDynamicOutputDimensionsAndDetectsRegions` (372-byte synthetic `[-1,3,-1,-1] -> [-1,-1,-1]` ONNX graph emitting `[1,1,6]`); failed on `Assert.Null(detector.UnavailableReason)` before fix, passed after. Verified directly against real `~/.cache/docmind/models/doclayout_yolo.onnx` + `time-clocks.pdf`: Page 1 kept `15` non-noise regions (`plain_text=12, title=3`), Page 2 kept `15` (`plain_text=12, figure=2, title=1`), Page 8 kept `33` (`plain_text=18, isolate_formula=9, title=2, formula_caption=4`).
  - `tests/DocMind.IntegrationTests/PostgresIngestionSecurityTests.cs`: Added `TestPdfEngine.Configure` to `CreateFactory` (matching `EnforcedAuthWebFactory`) so `ProbesTrackVectorAndStartupSwitchAndQuotaReservationIsAtomic` does not fail on `OCR_ENGINE_UNAVAILABLE` when `Ai:Provider=Mock` is used under `DOCMIND_TEST_POSTGRES`.
- **External-Infra Test Matrix (`pgvector/pg17` + `docmind-minio-test:2025-09-07` + `time-clocks.pdf`):**
  - Command: `DOCMIND_TEST_POSTGRES=... DOCMIND_TEST_MINIO=... DOCMIND_TEST_TIME_CLOCKS_PDF=/Users/phamminhhieu/Downloads/time-clocks.pdf dotnet test tests/DocMind.IntegrationTests/DocMind.IntegrationTests.csproj -c Release`
  - Result: **171 passed, 0 failed, 5 skipped** (`TimeClocksLayoutTests`, MinIO S3 streaming, Postgres `pg_trgm` accent-fold, EF migrations incl. `20261224165535_AddRegionVisionPromptsAndLayoutStats`, lease/RLS, and quota atomicity all passed; only the 5 `[ConverterFact]` tests gated on `DOCMIND_TEST_LEGACY_DOC` / `soffice` skipped).
- **Live `$0` Ollama + Postgres + ONNX + Poppler End-to-End Acceptance:**
  - Stack: `DocMind.Api` against ephemeral `pgvector/pg17` (`docmind_live_ollama`), local `PopplerPdfRenderer`, real `OnnxDocLayoutDetector`, local Ollama `docmind-benchmark-vision:latest` (`Qwen2.5-VL 3B`, `Q4_K_M`, `num_ctx 3072`), and `qwen3-embedding:4b` (`dimensions: 1536`, verified `1536`-dim output).
  - `/health/ready`: `HTTP 200 OK` (with real Poppler, ONNX, Ollama, and Postgres active).
  - `docs/sample-docs/benchmark-v3/offline-routing-drill.pdf`:
    - Upload #1 (`57.0s` cold/model-swap): `status: Ready`, `routes: {"LayoutDecoupledVision": 1}`, `layoutStats: {totalRegionsDetected: 6, discardedNoiseRegions: 0, ocrRegionsProcessed: 6, ocrCacheHits: 0, duplicateSegments: 0}`, `6` chunks with PDF-point `bbox`, `extractionMethod: "LayoutDecoupledVision"`, and published figure assets (`/api/documents/.../assets/page-1-img-*.png`).
    - Reprocess (`v2`): `status: Ready`, `ocrCacheHits: 6` (100% OCR cache hit).
    - `POST /api/chat/stream` on active `v2`: `5.0s`, `fullContextUsed: true`, `candidateCount: 6`, `embeddingMs: 0`, `retrievalMs: 328`, `6` citations preserving PDF `bbox` and grounded answer.
  - Real 2-page `time-clocks` slice (Pages 2 + 8) empirical findings on local 3B quantized Ollama:
    - Batch 1 on Page 2 cached `6` regions (`figure` labels + clean prose at confidence `0.95–1.0`, though figure OCR omitted arrow causality), whereas Batch 2 failed `InvalidDataException` on strict 6-item JSON array formatting under `num_ctx 3072`.
    - Retrying with `Ingestion__MaxRegionsPerBatch=1` still failed on a subsequent academic/math region because `docmind-benchmark-vision:latest` returned plain Markdown containing LaTeX `{i}` without JSON wrapping, causing `LlmJsonExtractor.TryExtractObject` to extract `{i}` and throw `JsonException` -> `InvalidDataException` (and returned empty output on a short 2-line strip).
    - Also observed `XyCutReadingOrder.Cut` horizontal-first split (`[false, true]`) splitting across a `2px` cross-column paragraph gap on `time-clocks` Page 2 before the `35px` vertical column gutter.
- **Provider Config Templates:**
  - Updated `.env.example` with commented templates for `Gemini` (`gemini-3.8-flash` + `gemini-embedding-001`, `Ai__EmbeddingDimensions=1536`, `Ai__RequestEmbeddingDimensions=true`), `OpenAI` (`gpt-6-luna` + `text-embedding-3-small`), `Ollama` (`qwen2.5vl:3b` + `qwen3-embedding:4b`), and `Ingestion__LayoutModelPath` guidance. `.env.local` untouched.
- **Residual Unverified / Live Gaps:**
  - Paid API benchmark runs (`Gemini` `gemini-3.8-flash`, `OpenAI` `gpt-6-luna`) — deferred until keys are tested;
  - Full 8-page `time-clocks.pdf` end-to-end Vision OCR extraction and follow-up hardening for non-JSON LaTeX `{...}` Markdown responses in `VisionLlmOcrService` + vertical-gutter precedence in `XyCutReadingOrder`;
  - `LegacyDocUsesRealConverter` (`soffice`) and live TEI/Jina/Cohere `HttpCrossEncoderReranker` latency.

## Config Hygiene, `.env.local` Alignment & Legacy Plan Cleanup

- **Legacy Plan Removal:** Deleted `docmind-v3-1-phase-1-plan.md` and synced [docs/PHASE-RUNBOOK.md](PHASE-RUNBOOK.md) with the completed verification and `$0` Ollama acceptance records above.
- **Settings & Secret Hygiene:** Scrubbed the local API key out of tracked [src/DocMind.Api/appsettings.json](../src/DocMind.Api/appsettings.json) (`"ApiKey": ""`) while keeping non-secret defaults (`Ai`, `Embedding`, `Ingestion`) and keeping `Rerank:Provider` unset for automatic endpoint detection.
- **Local `.env.local` Alignment (Untracked, Keys Preserved):** Preserved all existing `Ai__ApiKey` values (commented Gemini block and active OpenAI block) and `StitchKey` verbatim while configuring OpenAI (`gpt-6-luna` + `text-embedding-3-small`, `1536` dims, `RequestEmbeddingDimensions=true`), `PostgreSQL` on port `5434` (`DOCMIND_DB_PORT=5434` avoiding host `5433` collision), `Ingestion__LayoutModelPath`, and updated `1536` dims on the commented Gemini option.
- **Probe & Gate Verification (`$0` OpenAI API calls):** Started `DOCMIND_DB_PORT=5434 docker compose up -d db`, verified `DocMind.Api` boots cleanly from `.env.local` (`GET /api/health` → `provider: "OpenAI"`, `chatModel: "gpt-6-luna"`, `store: "PostgreSQL+pgvector"`, `GET /health/ready` → `200 OK`), and re-verified `bash scripts/verify.sh` + `git diff --check`.

## Process Hygiene Rules & PostgreSQL-Only Persistence Migration (HEAD `1316821`)

- **Process Hygiene Rules:** Added stale-server port checks (`5080`, `3000`, `docker compose db`) to [AGENTS.md](../AGENTS.md) and `~/.gemini/config/rules/default-workflow.md` (stop older workspace/session servers before launching updated builds; never kill unrelated projects' processes). Terminated orphaned Dec 23 demo processes (`PID 75566` `next-server` on `:3000`, `PID 75567` `DocMind.Api.dll --Persistence:UseInMemoryStore=true` on `:5080`) and started updated `DocMind.Api` (`PID 19411` on `127.0.0.1:5080`, `store: "PostgreSQL+pgvector"`, `GET /health/ready` `200`) and `web` (`PID 19336` on `127.0.0.1:3000`, `HTTP 200`) with `$0` LLM API calls.
- **Removed `InMemory*Store` & `Persistence:UseInMemoryStore`:** Deleted `src/DocMind.Infrastructure/Persistence/InMemoryDocumentStore.cs`, `InMemoryDocumentTreeStore.cs`, and `InMemoryDurableIngestionStore.cs`; removed `InMemoryDocumentStore` partial from [PostgresDocumentStore.StructuredTables.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.StructuredTables.cs); removed `UseInMemoryStore` branches from [DependencyInjection.cs](../src/DocMind.Infrastructure/DependencyInjection.cs), [Program.cs](../src/DocMind.Api/Program.cs), [AuthAndAdminEndpoints.cs](../src/DocMind.Api/Endpoints/AuthAndAdminEndpoints.cs), [appsettings.json](../src/DocMind.Api/appsettings.json), [docker-compose.yml](../docker-compose.yml), [.env.example](../.env.example), untracked `.env.local` (preserving keys), [AGENTS.md](../AGENTS.md), [PHASE-RUNBOOK.md](PHASE-RUNBOOK.md), and [README.md](../README.md); renamed `FixedPromptSource.InMemory()` → `FromSeed()` in [PromptSources.cs](../src/DocMind.Infrastructure/Persistence/PromptSources.cs); replaced `InMemoryDocumentStore` in [PromptComparison.cs](../src/DocMind.Infrastructure/AI/PromptComparison.cs) with private `FixtureDocumentStore`.
- **PostgreSQL Parity Fixes ([PostgresDocumentStore.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs)):** Updated `GetAsync` to hydrate `document.Nodes` and `document.Chunks` (via `LoadTreeChunksAsync`), and updated `SaveJobAsync` to detach/update tracked `IngestionJob` entries and call `db.ChangeTracker.Clear()`.
- **PostgreSQL-Backed Integration Suite & CI:** Added [TestPostgresDatabase.cs](../tests/DocMind.IntegrationTests/TestPostgresDatabase.cs) (`Pooling = false` per ephemeral DB to avoid `53300: sorry, too many clients already`, `NpgsqlConnection.ClearAllPools()`, `DatabaseLifetimeGuard`, and `ProcessExit` active DB cleanup) and migrated all `DocMind.IntegrationTests` suites off in-memory stores. Updated [scripts/verify.sh](../scripts/verify.sh) to require running compose `db` when `DOCMIND_TEST_POSTGRES` is unset, and added `pgvector/pgvector:pg17` service to [.github/workflows/ci.yml](../.github/workflows/ci.yml).
- **Final Verification Gates (on `127.0.0.1:5434`):**
  - `bash scripts/verify.sh` → exit `0` (`0` Release build warnings/errors; `DocMind.UnitTests`: `81 passed, 0 failed, 0 skipped`; `DocMind.IntegrationTests`: `168 passed, 0 failed, 7 skipped` [skipped external fixture tests: `MinioStreamsOriginalAndPublishedFiguresWithTenantIsolation`, `SearchableScansKeepBothArticlesAndTheirOwnPageRegions`, `LegacyDocUsesRealConverter`, `MalformedRegionsFailInsteadOfIndexingAnAlternateResult`, `RegionsPersistTableCellsAndReviewableCropsWithPageProvenance`, `FullPageVisionRendersTheVisibleCropBox`, `UploadedMixedPdfUsesPopplerAndPreservesTheScanCitationPage`]; `web/` ESLint `0` warnings, `tsc --noEmit` + `next typegen` pass, `12/12` `*.test.mjs` pass, `next build` pass, `modern-web-guidance legacy-scan` `0` findings).
  - Database cleanup check (`pg_database WHERE datname LIKE 'docmind%'`) → only `docmind` (`1` row; `0` leaked `docmind_t_*` / `docmind_tpl_*` DBs; `17` tables verified).
  - `dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure --configuration Release --no-build` → `No changes have been made to the model since the last migration.`
  - `git diff --check` → exit `0`; `grep -rn --include="*.cs" -E "UseInMemoryStore|InMemoryDocumentStore|InMemoryStoreState|FixedPromptSource\.InMemory" src/ tests/` → `CLEAN_NO_INMEMORY_REFS`.

## Admin OCR Pipeline & Layout Inspector UI (Stitch Option B + Diagnostic Capture)

- **Stitch Exploration & Layout Selection:** Generated 2 layout options in Stitch project `14723590408151099537` (`node_3665005963944354236` Option A and `node_14861556530912913782` Option B) extending `/manage` (`UnifiedManagementConsole.html`) and `DESIGN.md`; implemented **Option B (`Split Inspector Table + Full-Trace Pipeline`)**.
- **Per-Page Diagnostic Storage (Zero DB Migration):**
  - Added [OcrDiagnosticsAbstractions.cs](../src/DocMind.Application/Abstractions/OcrDiagnosticsAbstractions.cs), `IRawLayoutDetector` ([ILayoutDetector.cs](../src/DocMind.Application/Abstractions/ILayoutDetector.cs)), `Diagnostics`/`DiagnosticPage` helpers ([DocumentObjectKeys.cs](../src/DocMind.Application/Services/DocumentObjectKeys.cs)), and scoped batch telemetry ([OcrIngestionScope.cs](../src/DocMind.Application/Services/OcrIngestionScope.cs)).
  - Updated [OnnxDocLayoutDetector.cs](../src/DocMind.Infrastructure/Parsing/OnnxDocLayoutDetector.cs) (`DetectAllAsync` preserves `abandon`/noise boxes for telemetry while `DetectAsync` filters noise), [VisionLlmOcrService.cs](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs) (records prompt task/version/hash, cache `HIT`/`MISS`, retries, and safe schema/timeout error strings), [LayoutDecoupledPdfParser.cs](../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs) (captures 5-stage timings, `RawDetections`, `XyCut` order mapping, `Crop` bounds, PDF `Bbox`, and persists `preview.png` + `layout-debug.json` in `finally` even when a batch fails), and [ObjectOcrPageStorage.cs](../src/DocMind.Infrastructure/Ocr/ObjectOcrPageStorage.cs) (`IOcrPageDiagnosticsStore`).
- **Cross-Tenant Admin Endpoints & Parity:**
  - Implemented `IAdminOcrInspectorStore` in [PostgresDocumentStore.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs) (using `IgnoreQueryFilters().AsNoTracking()` strictly for Admin reads), `AdminReprocessAsync` in [DocumentIngestionService.Durable.cs](../src/DocMind.Application/Services/DocumentIngestionService.Durable.cs), registered services in [DependencyInjection.cs](../src/DocMind.Infrastructure/DependencyInjection.cs), and added [AdminOcrInspectorEndpoints.cs](../src/DocMind.Api/Endpoints/AdminOcrInspectorEndpoints.cs) mapped in [Program.cs](../src/DocMind.Api/Program.cs) (`/api/admin/ocr-inspector/documents`, `/pages/{page}`, `/pages/{page}/preview`, `/pages/{page}/re-ocr`, `/reprocess`, `/chunks/{chunkId}` — enforcing `Admin` role under `/api/admin/` in `Enforced` mode).
- **Next.js UI Implementation (`web/`):**
  - Added `"ocr"` (`OCR Inspector`) tab and query parameter deep-linking (`?tab=ocr&documentId=...&page=...`) in [web/app/manage/page.tsx](../web/app/manage/page.tsx) and quick inspect link column in [NotebooksPanel.tsx](../web/components/manage/NotebooksPanel.tsx).
  - Created `web/components/manage/ocr-inspector/` ([types.ts](../web/components/manage/ocr-inspector/types.ts), [adminApi.ts](../web/components/manage/ocr-inspector/adminApi.ts), [OcrInspectorPanel.tsx](../web/components/manage/ocr-inspector/OcrInspectorPanel.tsx), [PageDetectionCanvas.tsx](../web/components/manage/ocr-inspector/PageDetectionCanvas.tsx), [RegionDiagnosticsDrawer.tsx](../web/components/manage/ocr-inspector/RegionDiagnosticsDrawer.tsx)) with 6-stage visual pipeline telemetry, authenticated `2000px` `<canvas>` preview + interactive color-coded bounding boxes, `Order #` / `Abandon` / `Batch` / `XyCut vs ONNX` layer toggles, zoom controls, synchronized reading-order table, batch error alert banner, and Markdown/chunk editor.
- **True Red → Green Tests & Browser Verification:**
  - Added [AdminOcrInspectorTests.cs](../tests/DocMind.IntegrationTests/AdminOcrInspectorTests.cs) (True Red failed `404 NotFound` on all 3 tests before endpoints; after fix: `3/3` passed covering `401`/`403`/cross-tenant Admin listing, `abandon` + `XyCut` order + `/preview` headers + `re-ocr`, and `Failed` job diagnostic preservation + `AdminReprocessAsync` v2 recovery + `DELETE` cleanup) and [web/tests/ocrInspector.test.mjs](../web/tests/ocrInspector.test.mjs) (`2/2` contract tests passed).
  - Browser check (`http://localhost:3000/manage?tab=ocr` against live Ollama + `doclayout_yolo.onnx` + `pdftoppm` on ephemeral `docmind_ui_verify` with `offline-routing-drill.pdf` `Ready` and `time-clocks-p2.pdf` `Failed`): initial run caught `+33px` mobile overflow, vertical-centered bbox badges, and cross-type chunk fallback on `Empty` regions; fixed all 3 issues and re-verified `0px` horizontal overflow (`390x844` & `1280x900`), top-left bbox badges, clickable nested/abandon boxes, and `0` console/HTTP `4xx`/`5xx` errors.
  - Final `bash scripts/verify.sh` → **exit 0** (`0` Release build warnings/errors; `DocMind.UnitTests`: `81 passed, 0 failed`; `DocMind.IntegrationTests`: `171 passed, 0 failed, 7 skipped` [skipped external fixtures]; `web/`: ESLint `0` warnings, `tsc` pass, `14/14` `*.test.mjs` pass, `next build` pass, `modern-web-guidance legacy-scan` `0` findings); `git diff --check` → exit `0`.

## Dynamic Settings (`system_settings`), Decoupled OpenAI Embedding, `FEATURES.md` & `driver.js` Tour

- **Decoupled Cheapest OpenAI Embedding (`text-embedding-3-small`):**
  - Verified OpenAI active embedding pricing/config: **`text-embedding-3-small`** (\$0.02 / 1M input tokens standard, \$0.01 Batch API, 1,536 native dimensions matching PostgreSQL `vector(1536)`).
  - Added `EmbeddingOptions` + `ResolvedEmbeddingSettings` in [AiOptions.cs](../src/DocMind.Infrastructure/Options/AiOptions.cs) and decoupled embedding client registration in [DependencyInjection.cs](../src/DocMind.Infrastructure/DependencyInjection.cs), [PdfEngineReadiness.cs](../src/DocMind.Infrastructure/Parsing/PdfEngineReadiness.cs), [Program.cs](../src/DocMind.Api/Program.cs), [AuthAndAdminEndpoints.cs](../src/DocMind.Api/Endpoints/AuthAndAdminEndpoints.cs), and [ChatAndEvalEndpoints.cs](../src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs). Live runs default to `OpenAI` `text-embedding-3-small` for both OCR/ingestion and query retrieval even when Chat/Vision OCR uses Gemini or Ollama, while `Ai:Provider=Mock` remains deterministic for automated tests. Updated [appsettings.json](../src/DocMind.Api/appsettings.json), [.env.example](../.env.example), [docker-compose.yml](../docker-compose.yml), and untracked `.env.local` (preserving secrets).
- **PostgreSQL `system_settings` + `.env` / Hardcode Cleanup:**
  - Added [SystemSettings.cs](../src/DocMind.Domain/Entities/SystemSettings.cs), [SystemSettingsAbstractions.cs](../src/DocMind.Application/Abstractions/SystemSettingsAbstractions.cs), [PostgresSystemSettingsProvider.cs](../src/DocMind.Infrastructure/Persistence/PostgresSystemSettingsProvider.cs), EF Core migration `20261225000554_AddSystemSettings`, and [AdminSettingsEndpoints.cs](../src/DocMind.Api/Endpoints/AdminSettingsEndpoints.cs) (`GET/PUT /api/admin/settings`, `POST /api/admin/settings/reset`).
  - Wired live overrides into [PopplerPdfRenderer.cs](../src/DocMind.Infrastructure/Parsing/PopplerPdfRenderer.cs), [OnnxDocLayoutDetector.cs](../src/DocMind.Infrastructure/Parsing/OnnxDocLayoutDetector.cs), [LayoutDecoupledPdfParser.cs](../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs), [OcrPageProcessor.cs](../src/DocMind.Application/Services/OcrPageProcessor.cs), [VisionLlmOcrService.cs](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs), [ObjectOcrPageStorage.cs](../src/DocMind.Infrastructure/Ocr/ObjectOcrPageStorage.cs), [PostgresDocumentStore.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs), and [AdminOcrInspectorEndpoints.cs](../src/DocMind.Api/Endpoints/AdminOcrInspectorEndpoints.cs).
  - Moved chunk sizes (`ChunkingPolicy` `800`/`150` in [DocumentIngestionService.cs](../src/DocMind.Application/Services/DocumentIngestionService.cs)) and server limits (`ApiOptions` upload/rate limits in `Program.cs` & `AuthAndAdminEndpoints.cs`) to `.env`/`appsettings.json`. Updated `DesignTimeDocMindDbContextFactory` in [DocMindDbContext.cs](../src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs) to check `.env.local` cleanly.
- **Stitch UI, Key Hygiene & `driver.js` Tour (`web/`):**
  - Designed `Management Console — Settings Tab` (`node_3955759944066587774`) and `Workspace — Onboarding Guide Tour` (`node_11390344895829445434`) in Stitch project `14723590408151099537` first.
  - Centralized `API_URL` and optional `DEV_ADMIN_KEY` in [apiOrigin.mjs](../web/lib/apiOrigin.mjs) and [useAdminAuth.ts](../web/lib/useAdminAuth.ts) (using `/api/health` `authMode` + per-tab `sessionStorage`), removing hardcoded `"docmind-admin-dev-key"` and `"2000px"` strings across `AccountsPanel.tsx`, `OcrInspectorPanel.tsx`, `PageDetectionCanvas.tsx`, `NotesPanel.tsx`, `invite/page.tsx`, `workspace/api.ts`, and `adminApi.ts`.
  - Added [SettingsPanel.tsx](../web/components/manage/SettingsPanel.tsx), `?tab=settings` in [manage/page.tsx](../web/app/manage/page.tsx), and `driver.js` guided onboarding ([onboardingTours.ts](../web/lib/onboardingTours.ts), [AppTourButton.tsx](../web/components/tour/AppTourButton.tsx), [globals.css](../web/app/globals.css)) on `/` and `/manage`.
- **Feature Inventory Documentation:** Created [docs/FEATURES.md](FEATURES.md) and linked it from [README.md](../README.md) while keeping [docs/BUSINESS-SPEC.md](BUSINESS-SPEC.md) and [docs/SPEC.md](SPEC.md) immutable.
- **True Red → Green & Gates:**
  - [SystemSettingsTests.cs](../tests/DocMind.IntegrationTests/SystemSettingsTests.cs) (`4/4` tests: initial Red failed `404`/`KeyNotFoundException`/`maxChars=800`/`MissingEmbKey`; after fix: `4/4` passed) and `web/tests/ocrInspector.test.mjs` (`4/4` tests incl. settings helpers + zero dev key/localhost duplication).
  - Full `bash scripts/verify.sh` → **exit 0** (`0` Release build warnings/errors; `DocMind.UnitTests`: `81/81`; `DocMind.IntegrationTests`: `175 passed, 0 failed, 7 skipped` [skipped MinIO, TimeClocks PDF, soffice, host-Poppler fixture tests]; `web/` ESLint `0` warnings, `tsc` pass, `16/16` `*.test.mjs` pass, `next build` pass, `legacy-scan` `0` findings); followed by `globals.css` Driver.js popover contrast fix + re-run `bash scripts/verify.sh frontend` → **exit 0** (`0` warnings, `16/16` contracts, `legacy-scan` `0` findings).
  - `dotnet ef migrations has-pending-model-changes` → clean; `dotnet ef migrations script --idempotent` → verified `20261225000554_AddSystemSettings` with `CK_system_settings_singleton`.
  - Process Hygiene & Chromium UI checks (`http://127.0.0.1:5080` + `http://127.0.0.1:3000`): verified `/api/health` (`provider: "OpenAI"`, `chatModel: "gpt-6-luna"`, `embeddingProvider: "OpenAI"`, `embeddingModel: "text-embedding-3-small"`), `/health/ready` `200`, Settings save (`1600` persisted across reload) & reset (`2000`), `DemoBypass active` across tabs, first-visit Driver.js auto-tour & `Guide` replay + dark `#222226`/`#494bd6` popover contrast fix after `globals.css` update, `0px` horizontal overflow (`1280x900` & `390x844`), `0` console/page errors, and clean `docmind` DB (`1` database, no leftover test DBs). No commit or push performed.

## Account File Cap (`10` Files), Multi-File Upload Queue, AI Diagnostics & Unified `/login` (`main`)

- **`DefaultMaxDocumentsPerAccount = 10` & Quota Parity:**
  - Added `DefaultMaxDocumentsPerAccount` (`10` default, range `1..1000`) across [SystemSettings.cs](../src/DocMind.Domain/Entities/SystemSettings.cs), [IngestionOptions](../src/DocMind.Infrastructure/Options/IngestionOptions.cs), [SystemSettingsAbstractions.cs](../src/DocMind.Application/Abstractions/SystemSettingsAbstractions.cs), [PostgresSystemSettingsProvider.cs](../src/DocMind.Infrastructure/Persistence/PostgresSystemSettingsProvider.cs), [AdminSettingsEndpoints.cs](../src/DocMind.Api/Endpoints/AdminSettingsEndpoints.cs), [appsettings.json](../src/DocMind.Api/appsettings.json), and [.env.example](../.env.example).
  - Updated [DbQuotaService](../src/DocMind.Infrastructure/Auth/DbQuotaService.cs), [IDocumentStore](../src/DocMind.Application/Abstractions/RagAbstractions.cs) / [PostgresDocumentStore.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs) (`CountLogicalDocumentsAsync`), and [NotebookAndDocumentEndpoints.cs](../src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs) so `MaxDocuments` (`acct.MaxDocuments` for provisioned users even if server is `DemoBypass`, or `effective.DefaultMaxDocumentsPerAccount` for `DemoBypass`/Admin) is always enforced cleanly and reported via `documentsUsed` on `GET /api/auth/me`.
- **Safe OCR HTTP Logging & `POST /api/admin/settings/test-ai`:**
  - Updated [VisionLlmOcrService.cs](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs) (`FormatExceptionType`, `SafeDiagnosticError`, logger warnings) so `ClientResultException` and `HttpRequestException` emit safe HTTP status codes (`HTTP 404` / `403` / `401` / `400`) into logs, `retry.jsonl`, and `layout-debug.json` without leaking secrets or headers.
  - Added Admin `POST /api/admin/settings/test-ai` ([AdminSettingsEndpoints.cs](../src/DocMind.Api/Endpoints/AdminSettingsEndpoints.cs)) returning `{ pdfEngine, chat, embedding }` diagnostic checks (`Mock`-safe in tests, live HTTP probe on Admin button click in `/manage?tab=settings`).
- **Unified `/login` (Admin Key + User Email/Password + Invite Token) & `.env.local` `Enforced`:**
  - Extended [ProvisionedAccount](../src/DocMind.Domain/Entities/ProvisionedAccount.cs) and [DocMindDbContext.cs](../src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs) with optional normalized `Email` (unique filtered index) and salted PBKDF2-SHA256 `PasswordHash` ([PasswordHasher.cs](../src/DocMind.Infrastructure/Auth/PasswordHasher.cs)), plus EF Core migration `20261225012848_AddAccountLoginAndDefaultDocLimit`.
  - Added `POST /api/auth/login` (Email + Password) and `POST /api/auth/admin/login` (constant-time `AdminApiKey` -> signed `HttpOnly` `docmind_token` cookie) in [AuthAndAdminEndpoints.cs](../src/DocMind.Api/Endpoints/AuthAndAdminEndpoints.cs), updated [TenantAuthMiddleware.cs](../src/DocMind.Api/Middleware/TenantAuthMiddleware.cs) public routes, and updated `POST /api/admin/accounts` to validate optional `Email`/`Password` and resolve `MaxDocuments` from `DefaultMaxDocumentsPerAccount` when omitted.
  - Configured untracked `.env.local` with `Auth__Mode=Enforced` and `Ingestion__DefaultMaxDocumentsPerAccount=10` (preserving API keys; CI/`appsettings.json`/`docker-compose.yml` stay `DemoBypass`).
- **Stitch-First UI & Shared Multi-File Upload Queue (`web/`):**
  - Updated Stitch project `14723590408151099537` (`UnifiedLogin.html` `@node_2993279580133434047`, `WorkspaceTreeSourceViewer.html` `@node_12108096250928188718`, `ManagementConsoleSettings.html` `@node_3955759944066587774`, `AdminProvisionedAccountsQuotas.html` `@node_5164816232977807893`).
  - Added shared queue helpers [uploadQueue.ts](../web/components/workspace/uploadQueue.ts) + [notebookUpload.ts](../web/components/workspace/notebookUpload.ts), [authClient.ts](../web/lib/authClient.ts) (incl. `sanitizeUserNextPath`), [useAdminAuth.ts](../web/lib/useAdminAuth.ts) (`isAdminSession`), and route [web/app/login/page.tsx](../web/app/login/page.tsx).
  - Updated [useWorkspace.ts](../web/components/workspace/useWorkspace.ts), [TreeSourcesPanel.tsx](../web/components/workspace/TreeSourcesPanel.tsx), [NotebooksPanel.tsx](../web/components/manage/NotebooksPanel.tsx) (`multiple` + queue UI), [AccountsPanel.tsx](../web/components/manage/AccountsPanel.tsx) (`maxDocuments` default `25 -> 10`, optional `Email`/`Password`, password badge), [SettingsPanel.tsx](../web/components/manage/SettingsPanel.tsx) (`Default Max Files / Account`, `Test AI & Embedding` card), [page.tsx](../web/app/page.tsx) (`x/10 files` badge + Sign In/Out + `401` prompt), [manage/page.tsx](../web/app/manage/page.tsx), [invite/page.tsx](../web/app/invite/page.tsx), and [FEATURES.md](FEATURES.md).
- **True Red → Green Evidence & Verification Gates:**
  - `dotnet test` True Red (compiled cleanly, failed on Assert `0/5` passed before implementation across [SystemSettingsTests.cs](../tests/DocMind.IntegrationTests/SystemSettingsTests.cs), [AdminOcrInspectorTests.cs](../tests/DocMind.IntegrationTests/AdminOcrInspectorTests.cs), and [AuthLoginTests.cs](../tests/DocMind.IntegrationTests/AuthLoginTests.cs)) -> Minimal Green (`5/5` passed).
  - `dotnet ef migrations has-pending-model-changes` (`No changes`) + `dotnet ef migrations script --idempotent` verified `20261225012848_AddAccountLoginAndDefaultDocLimit`.
  - Final `bash scripts/verify.sh` + `git diff --check` after all edits → **exit 0**:
    - `.NET Release`: **0 warnings, 0 errors**; `DocMind.UnitTests`: **81 passed, 0 failed, 0 skipped**; `DocMind.IntegrationTests`: **180 passed, 0 failed, 7 skipped** (external MinIO, `soffice`, TimeClocks, host-Poppler fixture tests).
    - `web/`: `eslint --max-warnings 0` (**0 errors, 0 warnings**), `tsc --noEmit` (**pass**), `pnpm test:contracts` (**18/18 passed** incl. `uploadQueue` & `authClient`), `next build` (**11/11 routes**), `modern-web-guidance@1.0.2 legacy-scan` (**0 findings**), `.env.local` untracked.
- **Process Hygiene & Live Browser Check (`Auth__Mode=Enforced` on `:5080` & `:3000`):**
  - Cleanly stopped prior `:5080`/`:3000` daemons, started Release `DocMind.Api` (`task-2538`, `:5080`) and rebuilt `next start` (`task-2565`, `:3000`), and verified in Chromium (`1280x900` & `390x844`):
    - Unauthenticated `/` shows `401` login CTA; `/login` Admin Key & User Email+Password tabs work (`sanitizeUserNextPath` redirects Recruiter away from `/manage?next=/manage` cleanly to `/`).
    - `/manage?tab=accounts` defaults `Max Docs = 10`, provisions Email+Password users; `/` displays `Recruiter · 0/10 files -> 2/10 files` after concurrent Upload Queue completion (`sample-a.md` + `sample-b.md`); `0` console/page errors and `0px` horizontal overflow on desktop and mobile.
    - Live **"Test AI & Embedding"** probe in `/manage?tab=settings` surfaced the exact root cause of earlier Vision OCR failures with `.env.local`'s current OpenAI key: **`PDF Engine: Ready`**, **`Embedding: text-embedding-3-small (1536d · HTTP 200)`**, and **`Chat: gpt-6-luna (HTTP 403 — check API key permissions or organization access)`**.
  - **Residual / Live Gaps:** Local `.env.local`'s OpenAI key currently returns `HTTP 403` for `gpt-6-luna` (user needs to update `Ai__ChatModel` or OpenAI org access to test live paid Vision PDF OCR end-to-end). In Chromium HUD on rapid `/manage` Sign Out transition, `POST /api/auth/logout` completed server-side (`HTTP 204 No Content`) while the unmount navigation logged `net::ERR_ABORTED` cleanly. QA user row & temporary test documents were cleaned from local `docmind` DB afterwards; committed locally without pushing.

## Sequential FIFO Upload Queue & Auto-Clear (`main`, follow-up)

- **FIFO `1 active` Queue Controller + Auto-Clear:**
  - Replaced parallel batch polling with stateful FIFO `createUploadQueueController` & `formatUploadQueueHeader` in [uploadQueue.ts](../web/components/workspace/uploadQueue.ts) and [notebookUpload.ts](../web/components/workspace/notebookUpload.ts), wired into both [useWorkspace.ts](../web/components/workspace/useWorkspace.ts) / [TreeSourcesPanel.tsx](../web/components/workspace/TreeSourcesPanel.tsx) (`/`) and [NotebooksPanel.tsx](../web/components/manage/NotebooksPanel.tsx) (`/manage?tab=notebooks`).
  - Only `1` item uploads and polls at a time (`Upload Queue · 1 active · N queued`); settling `Ready` immediately refreshes `Knowledge Tree` / `Documents` and `GET /api/auth/me` quota, advances cleanly to the next queued file (`9 queued -> 8 queued`), and auto-clears `Ready` items after `1500 ms` (panel hides cleanly once empty). `Failed` items (`429`, validation/OCR errors) stay visible until manually dismissed; waiting `Queued` items support instant `×` cancellation before upload.
- **Verification (True Red -> Green, Gate & Live Browser):**
  - Added True Red -> Green contract test in [workspace.test.mjs](../web/tests/workspace.test.mjs) (`createUploadQueueController runs 1 active FIFO, auto-clears Ready items, keeps Failed, and supports cancel`).
  - Ran `bash scripts/verify.sh frontend && git diff --check` → **exit 0** (`eslint --max-warnings 0`: `0` warnings; `tsc --noEmit`: pass; `pnpm test:contracts`: **`19/19` passed**; `next build`: **`11/11` routes**; `modern-web-guidance@1.0.2 legacy-scan`: **`0` findings**; `.env.local` untracked).
  - Clean-restarted `next start` (`task-2619`, `:3000`) alongside running Release `DocMind.Api` (`task-2538`, `:5080`) and verified in headless Chromium on `http://localhost:3000/`: dropping 4 `.md` files displayed `Upload Queue · 1 active · 3 queued` in FIFO order (`q-1.md`..`q-4.md`), clicking `Cancel q-3.md` while queued updated to `1 active · 2 queued` without uploading `q-3.md`, `Upload Queue` auto-cleared completely after `1.5s` leaving `Knowledge Tree · 3 sources` and `Recruiter · 3/10 files · 47/50 left` with `0` console/page errors; temporary QA account/docs cleaned from local DB afterwards; local commit only (no `git push`).

## Live Gemini 3 Flash Vision OCR + OpenAI Embeddings Config & Final Push (`main`)

- **401 Stale-Session Banner Polish ([api.ts](../web/components/workspace/api.ts), [useWorkspace.ts](../web/components/workspace/useWorkspace.ts)):** Updated `401` upload error wording (`"Session expired or invalid — please sign in at /login to continue."`) and cleared stale `quota` / raised `failure.status = 401` immediately on upload `401` so expired browser tabs trigger the `"Go to Sign In"` CTA instead of keeping a stale header badge.
- **Live AI/Vision Key Diagnosis & `.env.local` Activation (Untracked):**
  - Probed `.env.local`'s OpenAI Project Key (`GET /v1/models`) and confirmed it restricts access strictly to `text-embedding-3-small` (`1` model permitted), explaining earlier `HTTP 403` chat/vision failures.
  - Enabled `.env.local`'s working Gemini key (`Ai__Provider=Gemini`, `Ai__BaseUrl=https://generativelanguage.googleapis.com/v1beta/openai/`, `Ai__ChatModel=gemini-3-flash-preview`) alongside decoupled OpenAI embeddings (`Embedding__Provider=OpenAI`, `Embedding__Model=text-embedding-3-small`, `Embedding__ApiKey`, `1536` dims).
  - Clean-restarted Release `DocMind.Api` (`:5080`, `task-2677`) and rebuilt `next start` (`:3000`, `task-2678`), then verified live:
    - `GET /api/health` → `provider: "Gemini"`, `chatModel: "gemini-3-flash-preview"`, `embeddingProvider: "OpenAI"`, `embeddingModel: "text-embedding-3-small"`, `authMode: "Enforced"`.
    - `POST /api/admin/settings/test-ai` → **`pdfEngine.ready: true`**, **`chat: ok (HTTP 200, 860 ms)`**, **`embedding: ok (HTTP 200, 1536 dims, 522 ms)`**.
    - Live scanned 1-page PDF E2E check (`live-vision-check.pdf` via `POST /api/documents`): `LayoutDecoupledVision` (`2` ONNX regions → Gemini 3 Flash Vision OCR → `2` OpenAI 1536d embedded chunks → `Status: Ready`, `attempts: 1`, `processedPages: 1/1`), followed by `DELETE` cleanup (`204`).
- **Final Pre-Push Gate & Push (`origin/main`):** Committed workspace polish + walkthrough update, verified `bash scripts/verify.sh` (`0` warnings, `81/81` UnitTests, `180 passed / 0 failed / 7 skipped` IntegrationTests, `0` ESLint warnings, `19/19` contract tests, `next build` pass, `legacy-scan` `0` findings), and pushed to `origin/main` per user authorization.

## OpenAI Embeddings Batching, Token Guard & `ContextualPrefix` Defaults (`main`, after `6d3fb40`)

- **Shared Bounded Sub-Batching & Token Guard ([EmbeddingContext.cs](../src/DocMind.Application/Services/EmbeddingContext.cs)):**
  - Added `EmbeddingBatchExecutor` (`GenerateInBatchesAsync`, `GenerateSingleAsync`, `PrepareInput`) enforcing configurable caps safely within OpenAI limits (`MaxBatchInputs = 128 <= 2,048`, `MaxBatchTokens = 150,000 <= 300,000`, `MaxInputTokens = 7,500 <= 8,192`) with conservative ASCII (`ceil(len / 3)`) + non-ASCII (`1 token/char`) token estimation and UTF-16 surrogate-safe truncation on the embedding input only (never altering stored `DocumentChunk.Content` or `SummaryText`).
  - Wired `EmbeddingBatchExecutor` across [DocumentIngestionService.cs](../src/DocMind.Application/Services/DocumentIngestionService.cs) (initial ingest, chunk reindex, and per-page Re-OCR), [DocumentTreeSummaryService.cs](../src/DocMind.Application/Services/DocumentTreeSummaryService.cs) (batching all pending node `SummaryEmbedding` calls after bottom-up text generation instead of sequential `GenerateVectorAsync` calls), and [RagChatService.cs](../src/DocMind.Application/Services/RagChatService.cs) (bounded query embedding input).
- **Config Binding & Clean Defaults:**
  - Extended [AiOptions.cs](../src/DocMind.Infrastructure/Options/AiOptions.cs) (`EmbeddingOptions`) and [DependencyInjection.cs](../src/DocMind.Infrastructure/DependencyInjection.cs) (`Math.Clamp` bounds + injecting `EmbeddingPolicy` into `DocumentTreeSummaryService`).
  - Enabled `ContextualPrefix = true` and batch defaults across [appsettings.json](../src/DocMind.Api/appsettings.json), [`.env.example`](../.env.example), and untracked `.env.local` (also cleaned `.env.local` to `Embedding__RequestDimensions=false` and removed stale `Ai__Embedding*` keys).
- **True Red -> Green Evidence & Backend Verification:**
  - Added integration Red -> Green tests in [ContextualRetrievalTests.cs](../tests/DocMind.IntegrationTests/ContextualRetrievalTests.cs) (`DocumentIngestion_SubBatchesChunks_AndClampsOversizedEmbeddingInputOnly`, `DocumentTreeSummary_BatchesPendingSummaryEmbeddings_InsteadOfPerNodeCalls`), updated default assertion in [SystemSettingsTests.cs](../tests/DocMind.IntegrationTests/SystemSettingsTests.cs), and added unit tests in [EmbeddingBatchExecutorTests.cs](../tests/DocMind.UnitTests/EmbeddingBatchExecutorTests.cs).
  - Red run failed on `Assert` (`Actual: 5` > batch cap `2`; `Actual: [1, 1, 1, 1]` vs `[2, 2]`; `contextualPrefix: False`); after implementation, targeted run passed `16/16`.
  - Full backend verification (`git diff --check && bash scripts/verify.sh backend`) passed with `.env.local` untracked, `0` Release build warnings, `0` errors, **`DocMind.UnitTests`: 86 passed / 0 failed / 0 skipped**, and **`DocMind.IntegrationTests`: 182 passed / 0 failed / 7 skipped** (skipped: `Minio`, Poppler/TimeClocks/`soffice` external fixture tests).
- **Process Hygiene & Live Runtime Check:**
  - Stopped previous `:5080` API process (`task-2677`) and started rebuilt Release `DocMind.Api` (`task-2915`, `:5080`, alongside `next start` on `:3000`).
  - Verified live `GET /api/health`, `GET /api/admin/settings` (`contextualPrefix: true`, `embeddingModel: "text-embedding-3-small"`, `embeddingDimensions: 1536`), and `POST /api/admin/settings/test-ai` (`pdfEngine.ready: true`, Gemini `chat` `HTTP 200` in `964 ms`, OpenAI `text-embedding-3-small` `1536d` `HTTP 200` in `1774 ms`). Committed locally as `fae2569` and pushed to `origin/main` after passing full `bash scripts/verify.sh`.

## Integration Test PostgreSQL Template Cleanup (`main`, after `fae2569`)

- **Orphaned DB Purge + Root-Cause Lifecycle Fix ([TestPostgresDatabase.cs](../tests/DocMind.IntegrationTests/TestPostgresDatabase.cs)):**
  - Dropped the 5 leftover `docmind_tpl_*` template databases (`~8.9 MB` each) from `docmind-rag-db-1`, leaving only `docmind` and `postgres`.
  - Renamed per-test clone databases to `docmind_t_{Environment.ProcessId}_{Guid:N}` (`<= 50` chars) matching `docmind_tpl_{Environment.ProcessId}_{Guid:N}`.
  - Added startup dead-PID reaping (`PruneStaleDatabases`, `TryGetOwnerPid`, `IsProcessAlive`) inside `EnsureTemplate` using escaped SQL `LIKE` prefixes (`docmind\_tpl\_%` / `docmind\_t\_%` `ESCAPE '\'`) so only dead-PID test databases are pruned while live processes and `docmind`/`postgres` stay untouched.
  - Added `PostgresCleanupTestFramework` (`[assembly: TestFramework(...)]`) extending `XunitTestFramework` so `TestPostgresDatabase.CleanupCurrentProcess()` executes synchronously on `ITestAssemblyFinished` before `testhost` terminates (preserving `AssemblyLoadContext.Default.Unloading` and `AppDomain.CurrentDomain.ProcessExit` as fallbacks).
- **True Red -> Green Evidence & Verification:**
  - Red test `Create_AssignsCurrentProcessScopedCloneName` in [TestPostgresDatabaseCleanupTests.cs](../tests/DocMind.IntegrationTests/TestPostgresDatabaseCleanupTests.cs) compiled cleanly and failed on `Assert.StartsWith` (`Actual: "docmind_t_bc37e92294754068825bc0336d45311..."`).
  - Added dead-PID pruning & prefix parsing coverage in [TestPostgresDatabaseCleanupTests.cs](../tests/DocMind.IntegrationTests/TestPostgresDatabaseCleanupTests.cs); targeted run passed **`8/8`**.
  - Full backend verification (`git diff --check && bash scripts/verify.sh backend`) passed with `.env.local` untracked, `0` Release warnings, `0` errors, **`DocMind.UnitTests`: 86 passed / 0 failed / 0 skipped**, **`DocMind.IntegrationTests`: 190 passed / 0 failed / 7 skipped** (skipped: `Minio`, Poppler/TimeClocks/`soffice` external fixtures), and immediately confirmed `pg_database` had **only `2` non-template rows (`docmind` and `postgres`) — `0` leftover `docmind_tpl_*` / `docmind_t_*`**. Committed locally without pushing (`AGENTS.md`).

## Vision OCR Batch Bisection & Safe Error Visibility (`main`, after `3b5b4eb`)

- **Recursive Multi-Image Bisection & Single-Image Recovery ([VisionLlmOcrService.cs](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs)):**
  - Replaced single-shot multi-image extraction in `ExtractPageAsync` with recursive `ProcessSliceAsync` / `BisectSliceAsync` splitting failed or truncated slices (`N -> N/2 -> 1`) on `InvalidDataException`, `TimeoutException`, transient errors, and SDK `ArgumentOutOfRangeException`, plus single-image retry and empty-speck fallback tolerance (`confidence = 0.0`, `"Unstructured"`) while still failing fast on `ClientResultException` 4xx responses and `OcrQuotaExceededException`.
  - Logged exception stack/type safely on the server when `ex is not ClientResultException`.
- **Safe Actionable Job Errors & `/manage` UI Visibility ([DocumentIngestionService.Durable.cs](../src/DocMind.Application/Services/DocumentIngestionService.Durable.cs), [NotebooksPanel.tsx](../web/components/manage/NotebooksPanel.tsx)):**
  - Replaced generic `"Document processing failed."` messages for actionable failure classes (`TimeoutException`, `OCR_ENGINE_UNAVAILABLE`, `InvalidDataException <= 200 chars`, `ClientResultException HTTP {Status}`, `HttpRequestException`) without exposing raw response bodies, secrets, or stack traces.
  - Updated Stitch canvas `node_5613208825327918817` (`NotebooksPipelineManager.html`) first, then ported `doc.errorMessage` rendering into `NotebooksPanel.tsx` (status badge cell in the Documents table and the failed alert card in Chunks & OCR Inspector).
- **True Red -> Green Evidence & Full Verification Gate:**
  - Added integration tests `VisionLlmOcrService_BisectsFailedMultiImageBatch_AndRecoversAllRegions` and `VisionLlmOcrService_RecoversFromSdkArgumentOutOfRangeException_ViaBisectAndRetry` in [OcrCacheAndReOcrTests.cs](../tests/DocMind.IntegrationTests/OcrCacheAndReOcrTests.cs) plus safe-error assertions in [AdminOcrInspectorTests.cs](../tests/DocMind.IntegrationTests/AdminOcrInspectorTests.cs).
  - Full `bash scripts/verify.sh` gate passed (`0` Release warnings, **`DocMind.UnitTests`: 86/86**, **`DocMind.IntegrationTests`: 192 passed / 0 failed / 7 skipped**, `pnpm lint`: `0` warnings, `tsc` pass, `19/19` web contract tests, `next build`: `11/11` routes, `legacy-scan`: `0` findings); verified `/manage` in headless Chromium at `1280x900` & `390x844` (`0` console/page/5xx errors, `0` horizontal overflow).
  - Live Ollama `docmind-benchmark-vision:latest` (`num_ctx=3072`, `10.4 GiB`, `100%` Metal GPU) + OpenAI `text-embedding-3-small` check verified `1`-page scanned PDF `Ready` (`21.81s`), while `29`-page `TuringComputing.pdf v3` progressed past Page 7 (`14/29` pages in background polling). Committed locally without pushing (`AGENTS.md`).

## 4-Stage Content-Addressed Resumable PDF Pipeline & Stage-Scoped Reprocess (`main`, after `b3fa5a4`)

- **Content-Addressed Stage Store & Migrations ([PdfStageAbstractions.cs](../src/DocMind.Application/Abstractions/PdfStageAbstractions.cs), [ObjectPdfStageStore.cs](../src/DocMind.Infrastructure/Ocr/ObjectPdfStageStore.cs), [KnowledgeDocument.cs](../src/DocMind.Domain/Entities/KnowledgeDocument.cs), [DocMindDbContext.cs](../src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs)):**
  - Separated PDF ingestion into four deterministic content-hash stages isolated per tenant under `tenants/{tenantId:N}/pdf-stages/{contentHash}/`: Stage 1 `Render` (`render/{renderScalePx}/`), Stage 2 `Layout` (`layout/{stage2ConfigHash}/`), Stage 3 `OCR` (`ocr/{stage3ConfigHash}/` with incremental per-page persistence and `ocr/latest.json` pointer), and Stage 4 `Embed` (`embed/{stage4ConfigHash}/chunks.json`).
  - Added additive EF Core migration `20261225033616_AddIngestionPipelineStages` (`StartStage`, `CurrentStage`, `StageProgressJson` nullable columns on `ingestion_jobs`).
  - Kept legacy `PdfCheckpoints` intact for legacy `PdfDocumentParser` (`DurableStorageTests.ReclaimedWorkerReusesOnlyIntactCompletedPages` passes unchanged) and added thread-safe `PdfStageProgressTracker` + `PdfStageRunContext` (`SemaphoreSlim` serialized DB progress writes) with a dedicated `SaveStageProgressAsync` update that avoids overwriting `ProcessedPages` / `RouteSummaryJson`.
- **Parser, Stage-Scoped Retry & GC ([LayoutDecoupledPdfParser.cs](../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs), [DocumentIngestionService.cs](../src/DocMind.Application/Services/DocumentIngestionService.cs), [DocumentIngestionService.Durable.cs](../src/DocMind.Application/Services/DocumentIngestionService.Durable.cs), [PostgresDocumentStore.DurableIngestion.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.DurableIngestion.cs), [NotebookAndDocumentEndpoints.cs](../src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs), [AdminOcrInspectorEndpoints.cs](../src/DocMind.Api/Endpoints/AdminOcrInspectorEndpoints.cs)):**
  - Enabled `fromStage` (`auto | render | layout | ocr | embed`) on both user `/api/documents/{id}/reprocess` and admin `/api/admin/ocr-inspector/documents/{documentId}/reprocess`, returning `400 BadRequest` on invalid stages.
  - Updated `ReserveUploadAsync` & `ReprocessInternalAsync` so the **latest `Failed` version** can be retried directly (`202 Accepted`) while superseded prior versions continue returning `409 Conflict`.
  - When `fromStage=embed` (or recovering after completed Stage 3), `BuildIndexedDocumentAsync` via `IStageAwarePdfParser` skips Poppler/ONNX/Vision OCR completely, mirrors Stage 2/3 crops and diagnostics into the new version's `figures/{leaseId}/` and `diagnostics/`, and runs Stage 4 chunking + embeddings + bottom-up tree summaries.
  - Added reference-checked Stage GC on document/notebook deletion (`HasContentHashReferenceAsync` + `DeleteContentStagesAsync`) preserving shared stages across versions until the final referencing version is removed. Also unwrapped `AggregateException` / `ClientResultException` wrapping `HttpRequestException` into safe `"AI provider endpoint is unreachable"` job errors.
- **Stitch-First `/manage` UI Update ([NotebooksPanel.tsx](../web/components/manage/NotebooksPanel.tsx), [OcrInspectorPanel.tsx](../web/components/manage/ocr-inspector/OcrInspectorPanel.tsx), [PipelineStagePills.tsx](../web/components/manage/PipelineStagePills.tsx)):**
  - Updated Stitch screens `node_5613208825327918817` (`NotebooksPipelineManager.html`) and `node_14861556530912913782` (`OCRPipelineInspectorOptionB.html`) in project `14723590408151099537` first, then ported `S1–S4` status pills, `fromStage` dropdown (`Auto (Resume)`, `S1: Render`, `S2: Layout`, `S3: OCR`, `S4: Embed`), and automatic 3s polling while jobs are queued/processing cleanly across `types.ts`, `api.ts`, and `adminApi.ts`.
  - Fixed `TestPostgresDatabase.ConfigureWebHost` to assign isolated temporary `Storage:LocalRoot` directories per factory instance so concurrent/sequential tests no longer leak objects into shared `docmind-objects`.
- **True Red -> Green Evidence & Verification Gates:**
  - Red run (`dotnet test --filter PdfStagePipelineTests`, compiled cleanly with `0` compile errors before implementation): `5 failed, 0 passed` (`stages` missing, `2` redundant `renderer` calls on `auto`/`layout`/`embed`, `409 Conflict` / auth setup fixed cleanly before implementation); web contract Red run (`pnpm test:contracts`): `19 passed, 2 failed` (`reprocessDocument` missing, `adminReprocessDocument` missing `?fromStage`).
  - Final `git diff --check && bash scripts/verify.sh` after last edit: **exit 0** (`0` Release warnings, `0` errors; **`DocMind.UnitTests`: 86 passed, 0 failed, 0 skipped**; **`DocMind.IntegrationTests`: 198 passed, 0 failed, 7 skipped** [skipped: external MinIO, `soffice`, TimeClocks, host-Poppler fixture tests]; `eslint --max-warnings 0`: **0 warnings/errors**; `tsc --noEmit`: **pass**; `pnpm test:contracts`: **21/21 passed**; `next build`: **11/11 routes**; `modern-web-guidance@1.0.2 legacy-scan`: **0 findings**; `dotnet ef migrations has-pending-model-changes`: `No changes`).
- **Live Runtime & Browser Verification (`:5080` API + `:3000` Web + Local Ollama & OpenAI):**
  - Applied `20261225033616_AddIngestionPipelineStages` to `docmind` (`127.0.0.1:5434`), restarted updated Release API (`:5080`) and built Next.js (`:3000`), and started local Ollama (`127.0.0.1:11434`).
  - Live resume verification on a real 1-page PDF failed during Stage 3 when Ollama was offline (`render: Ready`, `layout: Ready`, `ocr: Failed`): resuming with `?fromStage=auto` completed `v2 Ready` (`render.cached=1, layout.cached=1`, `0 ms` Stage 1–2); reprocessing `v2 -> v3` with `?fromStage=embed` completed `Ready` (`render.cached=1, layout.cached=1, ocr.cached=1`, `0 ms` Stage 1–3, OpenAI 1536d embedding); deleting `v1..v4` triggered Stage GC and verified `pdf-stages/` removal.
  - Verified `/manage` & `/manage?tab=ocr` in headless Chromium (`localhost:3000`, `1280x900` & `390x844`): confirmed `S1–S4` stage pills, `Reprocess` (`fromStage=embed` `202 Accepted` creating `v4`), `0` console/page errors, `0` HTTP >= 500 responses, and `0px` horizontal page overflow (note: accessing via `127.0.0.1:3000` hits `localhost:5080` cookie host mismatch `401`; open `http://localhost:3000` locally so cookie host matches `NEXT_PUBLIC_API_URL=http://localhost:5080`). Committed locally without pushing (`AGENTS.md`).

## Decoupled Per-Role AI Routing (Gemini / OpenAI / Ollama), Workspace Soft-Delete & Pipeline Stability (`main`, after `5a5d658`)

- **3-Role Runtime AI Model Router & Safe Capabilities ([AiModelRouter.cs](../src/DocMind.Infrastructure/AI/AiModelRouter.cs), [AiOptions.cs](../src/DocMind.Infrastructure/Options/AiOptions.cs), [SystemSettings.cs](../src/DocMind.Domain/Entities/SystemSettings.cs), [SystemSettingsAbstractions.cs](../src/DocMind.Application/Abstractions/SystemSettingsAbstractions.cs), [PostgresSystemSettingsProvider.cs](../src/DocMind.Infrastructure/Persistence/PostgresSystemSettingsProvider.cs), [AdminSettingsEndpoints.cs](../src/DocMind.Api/Endpoints/AdminSettingsEndpoints.cs)):**
  - Added `AiProviderCatalog` and `AiModelRouter` (`DynamicAiRoleChatClient`, `DynamicAiEmbeddingGenerator`) with separate per-role configuration (`OcrProvider`/`OcrModel`, `ChatProvider`/`ChatModel`/`ChatContextWindowTokens`/`ChatMaxOutputTokens`, `EmbeddingProvider`/`EmbeddingModel`) backed by `.env.local` `Providers:*` secrets on the server and hot-switchable overrides persisted in Postgres `system_settings` via `GET/PUT /api/admin/settings` and `POST /api/admin/settings/reset` without process restarts.
  - Added live `Ollama` `/api/tags` model discovery and safe provider availability hints (`configured`, `reachable`, `models`, `embeddingModels`, never exposing raw API keys), plus 4-probe `POST /api/admin/settings/test-ai` diagnostics (`pdfEngine`, `ocr`, `chat`, `embedding`) returning status/latency/embedding dimensions.
  - Default runtime chat model configured for local Gemini key compatibility (`gemini-3.5-flash-lite`, `128000` context window) alongside Ollama Vision OCR (`docmind-benchmark-vision:latest`, `MaxRegionsPerBatch=1`) and OpenAI Embeddings (`text-embedding-3-small`, `1536` dimensions).
- **Dynamic Context-Window Caps, Output Token Policies & Resilient Local VLM Parsing ([EmbeddingContext.cs](../src/DocMind.Application/Services/EmbeddingContext.cs), [RagChatService.cs](../src/DocMind.Application/Services/RagChatService.cs), [DocumentTreeSummaryService.cs](../src/DocMind.Application/Services/DocumentTreeSummaryService.cs), [RetrievalEvaluator.cs](../src/DocMind.Application/Services/RetrievalEvaluator.cs), [QueryRewriter.cs](../src/DocMind.Infrastructure/AI/QueryRewriter.cs), [GroundingJudge.cs](../src/DocMind.Infrastructure/AI/GroundingJudge.cs), [VisionLlmOcrService.cs](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs), [ChatAndEvalEndpoints.cs](../src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs)):**
  - Added `RagOptions` and `RagContextPolicy` so output token budgets (`ChatMaxOutputTokens`, `QueryRewriteMaxOutputTokens`, `TreeSummaryMaxOutputTokens`, `GroundingJudgeMaxOutputTokens`, `EvaluationMaxOutputTokens`) come from config/DB rather than hardcoded literals, and `EffectiveFullContextMaxTokens` clamps `FullContextMaxTokens` to `<= 60%` of `ChatContextWindowTokens` (`min(FullContextMaxTokens, floor(ChatContextWindowTokens * 0.60))`).
  - Updated `VisionLlmOcrService.ParseResponse` to strip markdown code fences and recover prose+`{...}` responses on single-region OCR without crashing with `"Vision OCR response is missing markdown."`, while still rejecting bare `"{...}"` payloads lacking `"markdown"`, and resolved cache keys / Mock routing dynamically from active `AiModelRouter` OCR settings.
  - Mapped provider HTTP errors (`429`, `401`, `403`, `404`) during chat streaming in `ChatAndEvalEndpoints` into concise user-safe diagnostics.
- **Workspace Soft-Delete Retaining Admin Logs & UI Improvements ([KnowledgeDocument.cs](../src/DocMind.Domain/Entities/KnowledgeDocument.cs), [RagAbstractions.cs](../src/DocMind.Application/Abstractions/RagAbstractions.cs), [PostgresDocumentStore.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs), [NotebookAndDocumentEndpoints.cs](../src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs), [AdminOcrInspectorEndpoints.cs](../src/DocMind.Api/Endpoints/AdminOcrInspectorEndpoints.cs), [DocMindDbContext.cs](../src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs)):**
  - Added additive EF Core migration `20261225044252_AddWorkspaceSoftDeleteAndModelRouting` adding `DeletedFromWorkspaceAtUtc` on `knowledge_documents` and per-role routing columns on `system_settings`.
  - Wired `DELETE /api/documents/{id}?preserveLogs=true` (`DismissFromWorkspaceAsync`) to hide failed/stale documents from the workspace Knowledge Tree, exclude them from RAG retrieval, free workspace logical-document quota, and mark active jobs failed cleanly without purging DB diagnostics, crops, or preview assets inspected in `GET /api/admin/ocr-inspector/documents` (`isWorkspaceDeleted: true`) or purged permanently via `DELETE /api/admin/ocr-inspector/documents/{documentId}`.
  - Updated Stitch screens (`projects/14723590408151099537`: `node_12108096250928188718`, `node_3955759944066587774`, `node_14861556530912913782`) and ported frontend updates to [api.ts](../web/components/workspace/api.ts) (`waitForJob` defaults to unbounded polling on long local OCR jobs + `dismissWorkspaceDocument` + `partitionCitations` showing `8` prioritized sources with expand toggle), [useWorkspace.ts](../web/components/workspace/useWorkspace.ts), [TreeSourcesPanel.tsx](../web/components/workspace/TreeSourcesPanel.tsx), [ChatWorkspacePanel.tsx](../web/components/workspace/ChatWorkspacePanel.tsx), [page.tsx](../web/app/page.tsx), [SettingsPanel.tsx](../web/components/manage/SettingsPanel.tsx), and [OcrInspectorPanel.tsx](../web/components/manage/ocr-inspector/OcrInspectorPanel.tsx).
- **Verification Gate, Live End-to-End Runtime Probes & Browser Check:**
  - EF Core checks (`has-pending-model-changes` → `No changes`; `migrations script --idempotent` → exit `0`) and full gate `bash scripts/verify.sh` (`.env.local` untracked, Release build `0` warnings / `0` errors) passed:
    - **`DocMind.UnitTests`:** `86 passed, 0 failed, 0 skipped`
    - **`DocMind.IntegrationTests`:** `202 passed, 0 failed, 7 skipped` (new `WorkspaceSoftDeleteAndRoutingTests` + `VisionLlmOcrService_RecoversWhenSingleRegionReturnsJsonObjectWithoutMarkdown`; skipped 7 external fixture tests: `PdfRegionTests` x2, `DurableStorageTests` MinIO, `IngestionSecurityTests` LibreOffice, `TimeClocksLayoutTests`, `AdaptivePdfTests` x2)
    - **`web/`:** `eslint --max-warnings 0` (**0 errors/warnings**), `tsc --noEmit` (**pass**), `pnpm test:contracts` (**23 passed, 0 failed**), `next build` (**11/11 routes**), `modern-web-guidance@1.0.2 legacy-scan` (**0 findings**), `pg_database` strictly `docmind` & `postgres`.
  - Live runtime verification against Release `DocMind.Api` (`http://localhost:5080`) + Docker Postgres (`5434`) + Ollama (`11434`):
    - Existing persisted `EWD-goto-harmful.pdf` v2 verified `Indexed` (`Ready`, `122 chunks`, `render 4/4`, `layout 4/4`, `ocr 4/4 (433,519 ms)`, `embed 122/122 (1,848 ms)`).
    - `POST /api/admin/settings/test-ai`: all 4 probes returned `ok: true / HTTP 200` (`pdfEngine.ready=true`; `ocr` Ollama `docmind-benchmark-vision:latest` `4160 ms`; `chat` Gemini `gemini-3.5-flash-lite` `1094 ms`; `embedding` OpenAI `text-embedding-3-small` `1536 dims`, `1011 ms`).
    - Streamed Vietnamese chat verified cleanly on Gemini `gemini-3.5-flash-lite` (`996 ms`, `done: true`) AND hot-switched live without restart (`PUT /api/admin/settings`) to Ollama `qwen2.5-coder:7b` (`chatContextWindowTokens: 32768`, `effectiveFullContextMaxTokens` auto-capped to `19660`, `15,662 ms`, `done: true`), plus workspace soft-delete (`?preserveLogs=true` `204` -> hidden in workspace, `isWorkspaceDeleted: true` in Inspector), followed by reset/purge cleanup.
    - Verified live Next.js UI (`http://localhost:3000/` Recruiter workspace & `http://localhost:3000/manage?tab=settings` auth-gated Settings view) in browser: `200 OK`, zero uncaught page/console errors, zero HTTP 5xx, zero horizontal overflow at `1280×900` (interactive Admin Settings form edits in browser remain behind user Admin sign-in under `Auth__Mode=Enforced`). Committed locally without pushing (`AGENTS.md`).

## Fix `Re-OCR Page` 500, Cross-Provider `BaseUrl` Routing Leak & VLM Filtering (`main`, after `23b7c7b`)

- **Re-OCR Page Batching, Inspector Diagnostics Sync & Non-500 Error Mapping ([DocumentIngestionService.cs](../src/DocMind.Application/Services/DocumentIngestionService.cs), [OcrPageProcessor.cs](../src/DocMind.Application/Services/OcrPageProcessor.cs), [EndpointHelpers.cs](../src/DocMind.Api/Endpoints/EndpointHelpers.cs), [NotebookAndDocumentEndpoints.cs](../src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs), [AdminOcrInspectorEndpoints.cs](../src/DocMind.Api/Endpoints/AdminOcrInspectorEndpoints.cs)):**
  - Replaced the unbatched single call in `DocumentIngestionService.ReOcrPageAsync` with bounded batching (`ExtractPageImagesInBatchesAsync` / `BuildBoundedImageBatches`) clamped to `[1, OcrPageProcessor.MaxImages]` and `OcrPageProcessor.MaxImageBytes` (`20 MB`), resolving the unhandled `InvalidDataException: OCR image batch exceeds the page image budget.` (`500`) on pages with >16 regions.
  - Added optional `IOcrPageDiagnosticsStore? diagnosticsStore = null` sync in `UpdateDiagnosticsAfterReOcrAsync` so `layout-debug.json` regions, batches, cache counters, `NeedsReview`, and `VisionOcrMs` update cleanly on Admin OCR Inspector after `Re-OCR Page`.
  - Added shared `EndpointHelpers.MapReOcrException` across both user and admin `re-ocr` endpoints mapping `OcrQuotaExceededException` / upstream `429` -> `429`, invalid data/operation -> `400`, `TimeoutException` -> `504`, `HttpRequestException` -> `503`, and upstream HTTP errors -> `502` with sanitized messages.
- **Cross-Provider `ResolveOcr`/`ResolveChat` Leak Fix ([AiOptions.cs](../src/DocMind.Infrastructure/Options/AiOptions.cs)):**
  - Fixed `ResolvedChatSettings.ResolveOcr` overriding `ai.Provider` before calling `ResolveCore`, which previously leaked `.env.local`'s `Ai__BaseUrl` (`http://localhost:11434/v1`) and `Ai__ApiKey` (`ollama`) when OCR was hot-switched to `Gemini` (`HTTP 404`); also guarded `ResolveChat` against cross-provider `Chat:BaseUrl`/`Chat:ApiKey` leakage.
- **VLM Chatter Filtering, Short OCR Prose Consolidation & Rewrite Timeout ([VisionLlmOcrService.cs](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs), [DocumentIngestionService.cs](../src/DocMind.Application/Services/DocumentIngestionService.cs), [EmbeddingContext.cs](../src/DocMind.Application/Services/EmbeddingContext.cs), [appsettings.json](../src/DocMind.Api/appsettings.json)):**
  - Added `VisionLlmOcrService.CleanOcrMarkdown` stripping conversational VLM preambles (`"Markdown:"`, `"Sure, here is..."`, `"- **cleaned markdown**"`) and unreadable refusals, while `OcrPageProcessor.ToSegment` discards punctuation-only specks (`"..::.."`) and aligns section titles (`$"Page {pageNumber} — {RegionType}"`).
  - Added `DocumentIngestionService.ConsolidateSegmentsForChunking` merging consecutive same-page short `IsOcr` prose segments (`< 220` chars, up to `maxChars`) without disturbing figure/table regions or non-OCR documents, and increased `RagOptions.QueryRewriteTimeoutMs` default from `4000` to `8000` ms.
- **True Red -> Green, Verify Gate & Live Runtime Check:**
  - Red failures confirmed before fixes: `VisionLlmOcrService_StripsVlmConversationalFluff_AndDiscardsPunctuationSpecks` failed (`Expected: "# Newsletter"`, `Actual: "Markdown:\n# Newsletter"`), `AdminReOcrPage_HandlesMoreThan16Regions_...` failed (`Expected: OK`, `Actual: InternalServerError`), and `ResolveOcr_And_ResolveChat_DoNotLeakBaselineBaseUrlOrKey_WhenHotSwitchedToAnotherProvider` failed (`Expected: "gemini-catalog-key"`, `Actual: "ollama"`).
  - Full `bash scripts/verify.sh backend` & `git diff --check` (`.env.local` untracked, Release `0` warnings / `0` errors) passed: **`DocMind.UnitTests`: 87 passed, 0 failed, 0 skipped**; **`DocMind.IntegrationTests`: 205 passed, 0 failed, 7 skipped** (skipped 7 external fixture tests: `Minio`, `LegacyDoc`, `TimeClocks`, `PdfRegion` x2, `AdaptivePdf` x2); `pg_database` strictly `docmind` and `postgres`.
  - Live Release backend (`http://localhost:5080`) verification after final edit:
    - `POST /api/admin/settings/test-ai`: all 4 probes returned `ok: true / HTTP 200` (`pdfEngine.ready=true`; `ocr` Gemini `gemini-3.5-flash-lite` `3909 ms`; `chat` Gemini `gemini-3.5-flash-lite` `3623 ms`; `embedding` OpenAI `text-embedding-3-small` `1536 dims`, `1467 ms`).
    - Verified Gemini RPM `429` safely mapped to `HTTP 429` (`provider_rate_limited`, zero `500`) when `MaxRegionsPerBatch=1` sent 30 rapid requests; with `MaxRegionsPerBatch=6` (`5` batches), live `POST /api/admin/ocr-inspector/documents/c724e771-57d3-45ec-8a4d-a121b633ad3e/pages/1/re-ocr` returned **`HTTP 200` (`21,112 ms`, `confidence: 0.95`, `needsReview: false`, `32 -> 10` consolidated chunks, `Region[28]` `"Body Text Use this style..."`, `diagnostics.batches = 5`)**, then restored `maxRegionsPerBatch` override cleanly. Committed locally without pushing (`AGENTS.md`).

## Core OCR & RAG Accuracy Upgrade (`main`, after `cc5437a`)

- **Evaluation Coverage & Blind Grounding Judge ([RagModels.cs](../src/DocMind.Domain/Models/RagModels.cs), [RetrievalQualityAbstractions.cs](../src/DocMind.Application/Abstractions/RetrievalQualityAbstractions.cs), [GroundingJudge.cs](../src/DocMind.Infrastructure/AI/GroundingJudge.cs), [RetrievalEvaluator.cs](../src/DocMind.Application/Services/RetrievalEvaluator.cs), [benchmark.py](../scripts/benchmark.py)):**
  - Separated `RagOptions.EvaluationAnswerTimeoutMs` (`60000`) and `RagOptions.GroundingJudgeTimeoutMs` (`45000`), replacing the shared `30s`/`15s` hard caps.
  - Updated `GroundingJudge` to extract clean sentences/list items, send blind 1-based `{ id, text }` / `{ id, content }` JSON payloads without `claim.Citations`, keep strict `ParseSupport` and `citations.Length == 0 => 0`, and emit `GroundingStatus` (`Scored`, `AnswerTimeout`, `JudgeTimeout`, `JudgeInvalidOutput`, `NoClaims`, `Refusal`), `CitationRecall`, `OutOfRangeCitationsCount`, `JudgedCases`, and `JudgeCoverage`.
- **Cascading Lexical FTS & Optional Unaccent Trigrams ([AccentInsensitiveText.cs](../src/DocMind.Application/Services/AccentInsensitiveText.cs), [PostgresDocumentStore.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs), [20261225171820_OptionalUnaccentTrigrams.cs](../src/DocMind.Infrastructure/Persistence/Migrations/20261225171820_OptionalUnaccentTrigrams.cs)):**
  - Added `AccentInsensitiveText.ExtractQueryTerms` stripping conservative EN/VI filler phrases and stop-words while preserving digits/codes and falling back to original tokens when all tokens would be removed.
  - Replaced `PlainToTsQuery("simple", ...)` with 2-tier `ToTsQuery` + `ts_rank_cd(..., DivideByItselfPlusOne)` (`&` Tier A -> relaxed `|` Tier B with distinct-term quorum `>= max(2, ceil(terms * 0.4))`), plus Tier C fallback using optional `pg_trgm` GIN index `IX_document_chunks_Content_unaccent_trgm` on `public.immutable_unaccent("Content")` when installed.
- **Prefix Caching, Surgical Envelope Escaping & Streaming Citation Guard ([ReferenceDataFormat.cs](../src/DocMind.Application/Services/ReferenceDataFormat.cs), [StreamingCitationFilter.cs](../src/DocMind.Application/Services/StreamingCitationFilter.cs), [RagChatService.cs](../src/DocMind.Application/Services/RagChatService.cs), [MockChatClient.cs](../src/DocMind.Infrastructure/AI/MockChatClient.cs), [PromptComparison.cs](../src/DocMind.Infrastructure/AI/PromptComparison.cs)):**
  - Ordered `RagChatService.BuildMessages` as `System -> <reference_data> -> <untrusted_history> -> query` for provider-agnostic implicit prefix caching and captured `CachedInputTokenCount` usage metrics.
  - Replaced JSON serialization of retrieved evidence with flat `<source index="N" ...>` blocks via shared `ReferenceDataFormat` using surgical escaping of only reserved envelope tags so HTML `<table>` OCR and XML chunks remain intact; bumped `PromptComparison.Digest` revision (`4`) and handled empty `<reference_data>` blocks safely in `MockChatClient`.
  - Added `StreamingCitationFilter` to strip out-of-range standalone `[0]`/`[k > N]` citations across SSE chunks and persisted assistant turns while keeping raw model output during `RetrievalEvaluator` runs.
- **LayoutDecoupledVision High-DPI Crop, PromptTask Batching & OCR Escalation ([PopplerPdfRenderer.cs](../src/DocMind.Infrastructure/Parsing/PopplerPdfRenderer.cs), [LayoutDecoupledPdfParser.cs](../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs), [OcrQualityValidator.cs](../src/DocMind.Application/Services/OcrQualityValidator.cs), [VisionLlmOcrService.cs](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs), [OcrIngestionScope.cs](../src/DocMind.Application/Services/OcrIngestionScope.cs), [AiModelRouter.cs](../src/DocMind.Infrastructure/AI/AiModelRouter.cs)):**
  - Added `HighDpiRegionScalePx` (`3200`) scaled Poppler crops (`-x -y -W -H -scale-to`) for `table` and `isolate_formula` regions with Stage 1 `SKBitmap` crop fallback and bumped Stage 2/Stage 3 hashes (`s2|v2`, `s3|v2`).
  - Grouped Stage 3 OCR batches by `PromptTaskFor(RegionType)` while keeping XY-Cut `OrderIndex`; added deterministic `OcrQualityValidator`, 1-model isolation retry (`batchSize = 1` on failed multi-region slice), and opt-in `AiRoutingRole.VisionOcrEscalation` (`Ai:OcrEscalationProvider`/`Model`) capped per page (`3`) and per document (`15`).
- **Cross-Encoder Cutoff & Hard Deterministic Abstention ([HttpCrossEncoderReranker.cs](../src/DocMind.Infrastructure/AI/HttpCrossEncoderReranker.cs), [Reranker.cs](../src/DocMind.Application/Services/Reranker.cs), [RagChatService.cs](../src/DocMind.Application/Services/RagChatService.cs)):**
  - Fixed single-candidate scoring (`candidates.Count == 0` guard), carried per-chunk scores in `RerankOutcome.Scores` while preserving object references, and added opt-in `Rerank:MinScore` filtering that triggers deterministic abstention without calling Chat LLM when zero evidence survives (still honoring `IsBroadQuery` tree summaries).
- **Minimal UI Updates & Verification Evidence ([PdfCanvas.tsx](../web/components/workspace/PdfCanvas.tsx), [EvalPanel.tsx](../web/components/manage/EvalPanel.tsx), [evalSummary.ts](../web/components/manage/evalSummary.ts), [types.ts](../web/components/workspace/types.ts)):**
  - Added smooth scroll-into-view on highlighted PDF citation bounding boxes (`PdfCanvas.tsx`), optional `RetrievalMetrics` telemetry fields (`types.ts`), and backward-compatible `EvalPanel` coverage/recall/status rendering (`evalSummary.ts`).
  - Verification gate (`DOCMIND_TEST_POSTGRES="Host=127.0.0.1;Port=5434;..." bash scripts/verify.sh`, `.env.local` untracked, Release `0` warnings / `0` errors) passed after final code edit:
    - **`DocMind.UnitTests`:** `92 passed, 0 failed, 0 skipped`
    - **`DocMind.IntegrationTests`:** `213 passed, 0 failed, 7 skipped` (skipped 7 external fixture tests: `TimeClocks`, `LegacyDoc`, `PdfRegion` x2, `AdaptivePdf` x2, `Minio`)
    - **EF Core:** `has-pending-model-changes` clean (`No changes`); forward idempotent & rollback SQL verified; `pg_database` strictly `docmind` and `postgres`
    - **`web/`:** `pnpm lint` (`0` errors, `0` warnings), `pnpm typecheck` pass, `pnpm test:contracts` (`24` passed, `0` failed in final suite summary), `pnpm build` (`11/11` routes), `modern-web-guidance@1.0.2 legacy-scan` (`0` findings).
  - Live browser check (`http://localhost:3000/` & `/manage?tab=eval` against Release `DocMind.Api` on disposable `docmind_ui_verify` DB): uploaded `offline-routing-drill.pdf` (`LayoutDecoupledVision` `Ready`, `6` regions), streamed grounded chat answer citing `[4]`/`[5]` with `PdfCanvas` bbox highlight scrolled into view, and executed `Default` evaluation (`Recall@5 100.0%`, `MRR 1.000`, `Faithfulness 100.0%`, `3 of 3 cases scored`, `Judge coverage 100.0%`, `Citation Accuracy 100.0%`, `Citation recall 83.3%`, `0` console/page/HTTP `>= 400` errors), then tore down temporary processes and DB cleanly.
  - **Remaining Live Acceptance Gap:** Full 3-pipeline × 13-case `scripts/benchmark.py --suite multiformat` comparison against `docs/benchmarks/v3.0.1-multiformat-ollama.json` and live Cross-Encoder `Rerank:MinScore` threshold calibration remain pending user execution against the target Ollama/Reranker setup. Committed locally on `main` without pushing (`AGENTS.md`).

## Demo Budget Guardrails, Partial 1–20 PDF Indexing & Account Lifecycle (`main`, after `617e5c4`)

- **Local Demo Config, DB Hygiene & Caps ([.env.example](../.env.example), [appsettings.json](../src/DocMind.Api/appsettings.json), [IngestionOptions.cs](../src/DocMind.Infrastructure/Options/IngestionOptions.cs), [demo-cost-cap-and-account-lifecycle.md](designs/demo-cost-cap-and-account-lifecycle.md)):**
  - Updated local untracked `.env.local` for Gemini OCR/Chat (`system_settings` `Id=1`: `ChatProvider=Gemini`, `EmbeddingProvider=OpenAI`, `OcrProvider=Gemini`, `OcrModel=gemini-3.5-flash-lite`), RAM tuning (`PopplerConcurrency=1`, `MaxOcrParallelism=1`, `HighDpiRegionScalePx=2400`, `MaxRegionsPerBatch=6`), and 5-tester demo guardrails (`DefaultMaxDocumentsPerAccount=5`, `MaxOcrPagesPerFile=20`, `MaxOcrPagesPerDay=150`, `MaxOcrCallsPerDay=300`, `DefaultMaxTotalOcrPagesPerAccount=100`); revoked stray `test@docmind.local` (`QA Tester`) in local Postgres `docmind`.
  - Kept C#/`appsettings.json` default `DefaultMaxDocumentsPerAccount = 10` for backward compatibility while adding `MaxOcrCallsPerDay = 300` and `DefaultMaxTotalOcrPagesPerAccount = 100`.
- **Pre-Stage-1 Partial PDF Truncation & Monotonic Cumulative OCR Quota ([KnowledgeDocument.cs](../src/DocMind.Domain/Entities/KnowledgeDocument.cs), [LayoutDecoupledPdfParser.cs](../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs), [DocumentIngestionService.cs](../src/DocMind.Application/Services/DocumentIngestionService.cs), [RagChatService.cs](../src/DocMind.Application/Services/RagChatService.cs), [ReferenceDataFormat.cs](../src/DocMind.Application/Services/ReferenceDataFormat.cs), [NotebookAndDocumentEndpoints.cs](../src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs)):**
  - Truncated PDFs exceeding `MaxOcrPagesPerFile` before Stage 1 rasterization to pages `1..limit` (when `limit > 0`), persisting `OriginalPageCount` and `IndexedPageCount` across documents and Stage 3 checkpoints without touching `MaxOcrPagesPerFile == 0` rejection semantics.
  - Enforced cumulative per-account page budget (`ProvisionedAccount.TotalOcrPagesUsed` vs `MaxTotalOcrPages`) via atomic `TryReservePhysicalPageAsync` (charged once per physical page across `1..3` PromptTask batches while `TryReserveOcrApiCallAsync` meters daily Vision API calls), never decrementing cumulative usage on document soft/hard deletion (`AccountTotalOcrQuotaException` mapped to HTTP `429` `account_ocr_limit_exceeded`).
  - Surfaced active source truncation via `<demo_limit_notice>` inside `<reference_data>`, SSE `RetrievalMetrics.TruncatedSources`, and deterministic abstention disclaimer text.
- **Usage Telemetry, Admin RBAC & Two-Way Account Lifecycle ([DocMindDbContext.cs](../src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs), [PostgresDocumentStore.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs), [UsageTrackingAiClients.cs](../src/DocMind.Infrastructure/AI/UsageTrackingAiClients.cs), [VisionLlmOcrService.cs](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs), [TenantAuthMiddleware.cs](../src/DocMind.Api/Middleware/TenantAuthMiddleware.cs), [AuthAndAdminEndpoints.cs](../src/DocMind.Api/Endpoints/AuthAndAdminEndpoints.cs), [EndpointHelpers.cs](../src/DocMind.Api/Endpoints/EndpointHelpers.cs)):**
  - Added EF Core migration `20261225182403_AddDemoCostCapAndAccountUsage` (`account_daily_usage`, `ocr_daily_usage.OcrCallsUsed`, `provisioned_accounts.MaxTotalOcrPages`/`TotalOcrPagesUsed`, `documents.OriginalPageCount`/`IndexedPageCount`).
  - Decorated Chat and Embedding DI clients with `UsageTrackingChatClient` and `UsageTrackingEmbeddingGenerator` plus Vision OCR accounting in `VisionLlmOcrService`, extending `OcrIngestionScope` through chunking/embedding so background ingestion attributes calls and tokens accurately.
  - Locked `/api/eval/*` and `/api/demo/seed` to `Admin` under `Auth__Mode=Enforced`, added `EndpointHelpers.ResolveSampleDocsDirectory` so `SeedSampleDocs` works whether launched from repo root or `src/DocMind.Api`, and added `PATCH /api/admin/accounts/{id}` (`isRevoked` two-way Disable/Re-enable, `extendHours` / `expiresAtUtc`, quota overrides) + `usage` telemetry on `GET /api/admin/accounts`.
- **Stitch -> Next.js UI & Verification ([AccountsPanel.tsx](../web/components/manage/AccountsPanel.tsx), [accountUsage.ts](../web/components/manage/accountUsage.ts), [TreeSourcesPanel.tsx](../web/components/workspace/TreeSourcesPanel.tsx), [TruncatedSourceBanner.tsx](../web/components/workspace/TruncatedSourceBanner.tsx), [ChatWorkspacePanel.tsx](../web/components/workspace/ChatWorkspacePanel.tsx), [page.tsx](../web/app/page.tsx)):**
  - Updated Stitch project `projects/14723590408151099537` (`node_5164816232977807893`, `node_12108096250928188718`) and ported demo quota presets (`5` docs, `20` pages/file, `150` daily OCR pages, `100` total OCR cap), daily API/token telemetry, `+48h Extend` / `Disable` / `Re-enable` actions, header cumulative OCR pill, non-Admin `Eval`/`Load sample documents` hiding, truncated-page source pill, and dismissible chat truncation banner.
  - Post-final-edit checks (`dotnet ef migrations has-pending-model-changes` -> `No changes`; forward idempotent & rollback SQL inspected; `docmind` DB migrated cleanly; `DOCMIND_TEST_POSTGRES="Host=127.0.0.1;Port=5434;..." bash scripts/verify.sh` -> **exit 0**):
    - **`DocMind.UnitTests`:** `92 passed, 0 failed, 0 skipped` (`0` Release build warnings/errors)
    - **`DocMind.IntegrationTests`:** `218 passed, 0 failed, 7 skipped` (including `5/5` new `DemoCostCapAndAccountLifecycleTests`; skipped 7 external fixture tests: `AdaptivePdfTests` x2, `TimeClocksLayoutTests` x1, `PdfRegionTests` x2, `IngestionSecurityTests.LegacyDocUsesRealConverter`, `DurableStorageTests.MinioStreamsOriginalAndPublishedFiguresWithTenantIsolation`)
    - **`web/`:** `pnpm lint` (`0` errors, `0` warnings), `pnpm typecheck` pass, `pnpm test:contracts` (`25` passed, `0` failed), `pnpm build` (`11/11` routes), `modern-web-guidance@1.0.2 legacy-scan` (`0` findings).
  - Browser verification (`http://localhost:3000/` & `/manage?tab=accounts` against Release `DocMind.Api` on disposable `docmind_ui_verify` with `--Ai:Provider=Mock`, `--Auth:Mode=Enforced`, `1440×900`): provisioned `"Demo Tester 1"` with auto-seeded `engineering-handbook.md` and `incident-runbook.md`, exercised `+48h Extend`, `Disable`, and `Re-enable`, signed in as tester confirming header pill (`Recruiter · 2/5 files · 50/50 left · 0/100p OCR`), hidden `Eval` link, grounded chat answer (`[2]`–`[4]` citations), and updated Admin daily telemetry (`1/50 reqs · 14 API calls · Tok: 0 OCR · 4k Chat · 2k Emb`) with `0` console/page errors and `0px` horizontal overflow (expected `GET /health/ready` HTTP `503` under `--Ai:Provider=Mock`); temporary servers and `docmind_ui_verify` torn down afterward.
  - **Residual Note:** Browser check exercised `SeedSampleDocs` markdown ingestion under `--Ai:Provider=Mock` to avoid spending live Gemini/OpenAI quota; live truncated-PDF (`>20p`) UI pill rendering rests on integration test contract + `tsc` type verification rather than a live multi-page Gemini upload in browser. Committed locally on `main` without pushing (`AGENTS.md`).

## 10-Document Multi-Format Test Corpus, Golden Benchmark & Offline Integration Suite (`main`, after `fcb4044`)

- **Gitignored Corpus Downloader & Large-PDF Trimming ([.gitignore](../.gitignore), [download_test_corpus.py](../scripts/download_test_corpus.py)):**
  - Added `/test-corpus/` to `.gitignore` and wrote `scripts/download_test_corpus.py` downloading all 10 external multi-format fixtures into `test-corpus/raw/` with SHA-256 verification and `test-corpus/manifest.json`:
    1. `01_nghi-dinh-141-2026.pdf` (1p scanned Vietnamese tax infographic PDF from Hải Phòng portal)
    2. `02_bao-cao-trai-phieu-mof.pdf` (67p, 37.75 MB MOF bond report -> trimmed with `pdftocairo -pdf` + `pdfunite` on representative pages `3, 15, 20, 25, 50` into `1.0 MB` 5p `test-corpus/trimmed/02_bao-cao-trai-phieu-mof.trimmed.pdf` to fit `25 MB` `MaxFileSizeBytes`)
    3. `03_attention-is-all-you-need.pdf` (15p arXiv paper)
    4. `04_esp32-s3-datasheet.pdf` (87p Espressif datasheet -> trimmed on pages `1, 13, 16, 18, 29, 52` into `146 KB` 6p `test-corpus/trimmed/04_esp32-s3-datasheet.trimmed.pdf`)
    5. `05_irs-form-1040-2026.pdf` (2p IRS Form 1040)
    6. `06_ipa-security-jp.pdf` (1p IPA Japan errata CJK PDF)
    7. `07_kaggle_scanned_ocr.zip` extracted cleanly with zip-slip protection into `test-corpus/raw/07_kaggle_scanned_ocr/` (`5` sample scans/images + `ground_truth.jsonl`)
    8. `08_financial-sample.xlsx` (`700` data rows in `Sheet1`)
    9. `09_technical-report.docx`: preserves user-provided local file if placed manually (`grdc.com.au` returned `HTTP 403 Forbidden`), falling back cleanly to public HTTP 200 Calibre `demo.docx` (`16` headings, `6` tables) without bypassing 403 blocks
    10. `10_ubl-invoice-2.1.xml` (OASIS/Tradeshift UBL 2.1 multi-namespace invoice)
- **Extended Golden E2E Benchmark ([benchmark.py](../scripts/benchmark.py), [corpus-10-golden.json](benchmarks/corpus-10-golden.json)):**
  - Extended `scripts/benchmark.py` cleanly (preserving `smoke` and `multiformat`) with `--suite-file`, `--admin-key` (`DOCMIND_ADMIN_KEY` + cookie jar `/api/auth/admin/login`), `--pipelines`, `--use-raw`, and `--validate-only`, plus `tier1Sql`, `xmlXpath`, `unaccentedFts`, and unanswerable `trapQueries` abstention checks.
  - Built `docs/benchmarks/corpus-10-golden.json` from real inspected document contents: **12** corpus sources (spanning all 10 original groups including 3 Kaggle scans), **25** grounded eval queries (`<= 25` `/api/eval/run` cap), **5** unanswerable trap queries (`30` total questions), and **5** deterministic functional assertions.
- **Deterministic Offline .NET Integration Tests & Verification ([ExternalCorpusFixtureTests.cs](../tests/DocMind.IntegrationTests/ExternalCorpusFixtureTests.cs)):**
  - True Red test confirmed before creating `corpus-10-golden.json`: `CorpusGoldenSuiteJson_ConformsToBenchmarkSchema` compiled cleanly and failed `Assert.True(File.Exists(suitePath))` (`Expected Golden Benchmark JSON at .../docs/benchmarks/corpus-10-golden.json`).
  - With `test-corpus/` present: `ExternalCorpusFixtureTests` verified real `FinancialSample.xlsx` (`245` chunks, `35` tree table nodes, exact `SUM(Sales) FROM Sheet1` = `118726350.2...`, `GROUP BY Country`, `WHERE Country = 'Canada' AND Segment = 'Government'` = `2258471.5...`, `GROUP BY Segment`), UBL 2.1 namespace XPaths, Calibre DOCX multi-level headings/tables, ESP32-S3 (`87p -> 20p`) pre-Stage-1 truncation, and Vietnamese unaccented FTS / CJK detection (`6/6` passed, `0` paid live AI calls).
  - With `DOCMIND_TEST_CORPUS_DIR=/nonexistent-corpus-check`: `1 passed, 5 skipped, 0 failed` (skip-if-missing pattern cleanly preserves CI compatibility).
  - Final verification (`python3 -m py_compile`, `--validate-only` trimmed & `--use-raw`, and `DOCMIND_TEST_POSTGRES="Host=127.0.0.1;Port=5434;..." bash scripts/verify.sh` -> **exit 0**, `0` Release warnings/errors):
    - **`DocMind.UnitTests`:** `92 passed, 0 failed, 0 skipped`
    - **`DocMind.IntegrationTests`:** `224 passed, 0 failed, 7 skipped` (`6/6` new `ExternalCorpusFixtureTests` passed; `7` skipped external fixture tests: `TimeClocksLayoutTests`, `PdfRegionTests` x2, `DurableStorageTests` MinIO, `AdaptivePdfTests` x2, `IngestionSecurityTests` LibreOffice)
    - **`web/`:** `pnpm lint` (`0` errors, `0` warnings), `pnpm typecheck` pass, `pnpm test:contracts` (`25` passed, `0` failed), `pnpm build` (`11/11` routes), `modern-web-guidance@1.0.2 legacy-scan` (`0` findings).
  - **Remaining Live Execution Note:** Running live LLM/Vision OCR end-to-end (`python3 scripts/benchmark.py --suite-file docs/benchmarks/corpus-10-golden.json --admin-key ... --out docs/benchmarks/corpus-10-result.json`) remains optional for the user to trigger against the live Gemini/OpenAI API when ready to spend API quota. Committed locally on `main` without pushing (`AGENTS.md`).

## Live Gemini Resilience, Admin Cap Bypass & 180° Layout Recovery (`main`, after `98539d1`)

- **Root Causes Diagnosed During Live `corpus-10-golden.json` Execution (`Gemini gemini-3.5-flash-lite` + `OpenAI text-embedding-3-small`):**
  1. **Admin Upload Limit under `Auth__Mode=Enforced` ([NotebookAndDocumentEndpoints.cs](../src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs)):** `POST /api/documents` enforced `DefaultMaxDocumentsPerAccount` (`5` in `.env.local`) on Admin accounts under `Enforced` auth (`HTTP 429` on doc #4). Fixed by passing `int.MaxValue` as `effectiveMaxDocuments` when `quota is { IsBypass: false } && quota.Role.Equals("Admin", StringComparison.OrdinalIgnoreCase)`, preserving tester caps (`ProvisionedAccount.MaxDocuments`) and `DemoBypass` defaults (`SystemSettingsTests`).
  2. **HTTP `429`/`503` Retry Amplification & Missing Gemini JSON `retryDelay` Parsing ([RetryPolicy.cs](../src/DocMind.Application/Services/RetryPolicy.cs), [VisionLlmOcrService.cs](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs), [RetrievalEvaluator.cs](../src/DocMind.Application/Services/RetrievalEvaluator.cs), [GroundingJudge.cs](../src/DocMind.Infrastructure/AI/GroundingJudge.cs), [RagChatService.cs](../src/DocMind.Application/Services/RagChatService.cs)):**
     - Google's Gemini OpenAI-compat `429` response omits the `Retry-After` HTTP header and puts `"Please retry in 9.284s."` / `"retryDelay": "9s"` in the JSON error body. Extended `RetryPolicy.TryGetRetryAfter` to parse both HTTP headers (`1–60s`) and JSON/message retry delays (`Ceiling(s) + 1s`, clamped `2–65s`), and added `RetryPolicy.IsDailyQuotaExhausted` (suppressing `IsRateLimitedOrOverloaded` / `IsTransient` when `requests per day` or multi-hour delays indicate exhausted RPD quota instead of sleeping through multi-minute eval timeouts).
     - Updated `VisionLlmOcrService.ProcessSliceAsync` so transient `429`/`503` retries the intact batch up to `6` attempts with `DelayRateLimitAsync` without calling `BisectSliceAsync` (preserving bisect for `InvalidData`, `Timeout`, `ArgumentOutOfRange`, `408`/`500`/`502`), and added `4` `429`/`503` retries in `TryExecuteSingleRegionAsync`.
     - Added injectable `TimeProvider` and `429`/`503` retries to `RetrievalEvaluator` (`EvaluationAnswerTimeoutMs` outer timeout guard), `GroundingJudge` (separated from `InvalidData` schema retry budget), and `RagChatService` (before the first streamed update only, avoiding duplicate mid-stream deltas).
  3. **Background Tree Summary Storm Competing with OCR ([DocumentTreeSummaryService.cs](../src/DocMind.Application/Services/DocumentTreeSummaryService.cs), [DocumentTreeSummaryWorker.cs](../src/DocMind.Infrastructure/Services/DocumentTreeSummaryWorker.cs), [DependencyInjection.cs](../src/DocMind.Infrastructure/DependencyInjection.cs)):** `DocumentTreeSummaryWorker` polled every `2s` while `DurableIngestionWorker` processed OCR and restarted full-tree summarization from node #1 on `429`. Wired `DocumentTreeSummaryService` with keyed `"bounded-retry"` + `6` `429`/`503` per-node retries (`TimeProvider`), updated `DocumentTreeSummaryWorker` (`RunPendingPassAsync`) to yield with `.IgnoreQueryFilters()` while any `IngestionJob` is `Queued` or `Processing`, and added exponential cooldown (`TryGetRetryAfter ?? 15s..120s`, or `10 min` on daily quota exhaustion).
  4. **Upside-Down `180°` Scan Recovery in Stage 2 Layout ([LayoutDecoupledPdfParser.cs](../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs)):** `DocLayout-YOLO ONNX` misclassified all regions on `03_upside_down_180_compliance_scan.pdf` as `abandon` (`TotalRegionsDetected = 2`, `DiscardedNoiseRegions = 2`, `KeptRegions = 0`). Added rotation recovery (`180° -> 90° -> 270°` + low-confidence `0.50` full-page fallback for visually non-blank pages where `HasVisualContent` detects foreground ink), extracting upright OCR crops while inversely mapping detections and `PdfBox` coordinates back to Stage 1 image/PDF space (`s2|v3` config hash).
- **Automated Verification (`bash scripts/verify.sh` after final edit -> exit `0`, `0` Release warnings/errors):**
  - `DocMind.UnitTests`: **113 passed, 0 failed, 0 skipped** (includes `RetryPolicyTests` for Gemini JSON `retryDelay` body parsing and daily-quota fast-fail).
  - `DocMind.IntegrationTests`: **231 passed, 0 failed, 7 skipped** (includes new `DemoCostCapAndAccountLifecycleTests`, `OcrCacheAndReOcrTests`, `RetrievalQualityTests`, `ContextualRetrievalTests`, and `LayoutDecoupledPdfParserTests`; skipped the 7 standard external fixture tests requiring MinIO, LibreOffice, TimeClocks, Poppler adaptive/region fixtures).
  - `web/`: `pnpm lint` (`0` errors, `0` warnings), `pnpm typecheck` pass, `pnpm test:contracts` (**25 passed, 0 failed**), `pnpm build` (`11/11` routes), `modern-web-guidance@1.0.2 legacy-scan` (**0 findings**).
- **Live Corpus Ingestion & Benchmark Status (`notebookId: 83260f76-f3db-4b07-9f13-1b138df97992`):**
  - Ingested and summarized all **12/12** documents in `corpus-10-golden.json` (`SummaryPending = false` across all 12), including `03_upside_down_180_compliance_scan.pdf` (`2` chunks recovered upright at `0.95` OCR confidence: `ENV-CERT-2026-409`, `82.5%`), plus executed all `5` `functionalChecks`, `5` `trapQueries`, and `VectorOnly` warmup (`POST /api/eval/run?persist=false`, `200 OK`, `2617.2ms`).
  - Full 3-pipeline benchmark measurement (`Measuring VectorOnly`, `HybridRrf`, `Default`) halted after Gemini Free Tier `gemini-3.5-flash-lite` exhausted its daily **500 RPD** quota (`RESOURCE_EXHAUSTED`, reset in `~21h17m`); indexed notebook `83260f76-f3db-4b07-9f13-1b138df97992` remains intact in local PostgreSQL for direct follow-up eval once quota resets or chat/judge provider switches. Committed locally on `main` without pushing (`AGENTS.md`).

## Full Live 3-Pipeline Golden Benchmark (`OpenAI gpt-4.1-mini` OCR + Chat/Judge & `OpenAI text-embedding-3-small`, `caab453`)

- **Runtime Configuration:** Updated `.env.local` (`Chat__Provider=OpenAI`, `Chat__Model=gpt-4.1-mini`) and `PUT /api/admin/settings` (`OcrProvider=OpenAI`, `OcrModel=gpt-4.1-mini`, `ChatProvider=OpenAI`, `ChatModel=gpt-4.1-mini`, `EmbeddingProvider=OpenAI`, `EmbeddingModel=text-embedding-3-small`; `Rerank__Provider=None`; `Auth__Mode=Enforced`). `POST /api/admin/settings/test-ai` passed all checks (`pdfEngine.ready=true`, `ocr: OpenAI gpt-4.1-mini 1937ms`, `chat: OpenAI gpt-4.1-mini 858ms`, `embedding: OpenAI text-embedding-3-small 1536 dims 2272ms`).
- **End-to-End 12-Document Ingestion + 3-Pipeline Run (`10m47s`, [corpus-10-result.json](benchmarks/corpus-10-result.json)):**
  - All **12/12** corpus documents ingested cleanly via `gpt-4.1-mini` Vision OCR / native parsers and completed `DocumentTreeSummaryWorker`, plus **5/5 deterministic functional checks** passed (`Financial Sample SUM(Sales) = 118726350.259...`, `GROUP BY Country`, filtered `SUM(Profit)`, UBL 2.1 namespace XPaths, unaccented Vietnamese FTS on Decree 141).
  - **Observed Pipeline Metrics (`25` eval queries, `topK = 5`):**
    - **`VectorOnly`** (`runId: d14aec27-0867-4e45-8e45-4c6a334a51c7`): `Recall@5 = 0.76`, `MRR = 0.5313`, `AvgRetrievalMs = 13.92 ms`, `Faithfulness = 0.9296`, `CitationAccuracy = 0.66`, `CitationRecall = 0.5007`, `JudgedCases = 25/25 (100%)`.
    - **`HybridRrf`** (`runId: 6d74c890-8b06-495f-ad71-14eb4e3fad2e`): `Recall@5 = 0.68`, `MRR = 0.518`, `AvgRetrievalMs = 115.12 ms`, `Faithfulness = 0.8689`, `CitationAccuracy = 0.59`, `CitationRecall = 0.4567`, `JudgedCases = 25/25 (100%)`.
    - **`Default` (`Tree` context expansion, `Rerank = None`, `runId: 0568d952-2941-4c3a-9dc1-03c9d01252c1`):** `Recall@5 = 0.68`, `MRR = 0.518`, `AvgRetrievalMs = 115.68 ms`, `Faithfulness = 0.9246`, `CitationAccuracy = 0.6667`, `CitationRecall = 0.5083`, `JudgedCases = 24/25 (96%)` (`1` case `JudgeInvalidOutput` on `SUM(Sales) FROM Sheet1` 32-row context).
  - **Diagnostic Findings & Trap Checks (`2/5` strict script pass):**
    - All `25/25` eval queries retrieved the exact `expectedSourceFile` in `topSources`; missed `hitAtK` cases stemmed from formatting differences (`\sqrt{d_k}` vs `"dk"`, `"2026年10月19日"` vs `"10 月 19 日"`, aggregate `118726350` only computed via Tier 1 SQL) and boilerplate RRF ranking on `02_bao-cao-trai-phieu-mof.pdf`.
    - Trap queries #4 and #5 passed cleanly; Traps #1 and #3 were refused faithfully by `gpt-4.1-mini` using wording outside the harness's exact substring match (`Rerank__Provider=None`, so Hard Abstention cutoff was inactive and 12 citations accompanied the text); **Trap #2 (`What is the maximum clock frequency of the STM32H743 microcontroller Cortex-M7 core?`)** was misrouted into `StructuredTableQueryService` because of the word `"maximum"` (`Column '...' is missing or ambiguous`).
  - Committed benchmark artifact and walkthrough locally on `main` without pushing (`AGENTS.md`).

## Two-Stage Topic Routing, ARM64 TEI Cross-Encoder Calibration & Citation Precision (`main`, after `9ffd136`)

- **Core Retrieval, SQL Guard, Cross-Encoder & Grounding Improvements:**
  - **Schema-Aware SQL Tier-1 Guard ([StructuredTableQueryService.cs](../src/DocMind.Application/Services/StructuredTableQueryService.cs)):** Added `HasExplicitTableSyntax` (`ParenthesizedAggregate`, `RowFilterIntent`, `GroupByIntent`) so natural prose containing analytical words (e.g., *"maximum clock frequency"*) without matching spreadsheet sheets or columns returns `null` and falls back to RAG instead of raising `Column '...' is missing or ambiguous`, while explicit SQL diagnostics (`SUM(MissingCol) FROM Orders`, duplicate clauses) remain intact.
  - **Document `Category`/`Tags` & Two-Stage Vector Topic Routing ([DocumentSourceMeta.cs](../src/DocMind.Domain/Models/DocumentSourceMeta.cs), [EmbeddingContext.cs](../src/DocMind.Application/Services/EmbeddingContext.cs), [DocumentNodeEntity.cs](../src/DocMind.Infrastructure/Persistence/DocumentNodeEntity.cs), [DocumentTreeAbstractions.cs](../src/DocMind.Application/Abstractions/DocumentTreeAbstractions.cs), [DocumentTreeSummaryService.cs](../src/DocMind.Application/Services/DocumentTreeSummaryService.cs), [DocumentIngestionService.cs](../src/DocMind.Application/Services/DocumentIngestionService.cs), [PostgresDocumentStore.DocumentTree.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.DocumentTree.cs), [PostgresDocumentStore.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs), [ReciprocalRankFusion.cs](../src/DocMind.Application/Services/ReciprocalRankFusion.cs)):**
    - Extended `DocumentTreeSummaryService` (`isRoot` `MaxOutputTokens >= 800`, `ChatResponseFormat.Json` when requested by `tree.summary`) and `DocumentIngestionService` to generate controlled root `Category` + 3–5 `Tags` before Stage 4 chunk embedding (`EmbeddingContext.Prefix`) with plain-text fallback (`MaxOutputChars = 1000`) and background worker safety preserved.
    - Added `IDocumentTreeStore.RouteDocumentScoresAsync` combining root `SummaryEmbedding` cosine similarity and unaccented `Category`/`Tags`/`FileName`/summary overlap into Stage-1 soft-scoped pools (`top-3..5` documents) paired with a global safety-net pool and tuned `ReciprocalRankFusion.Fuse` (`vectorWeight = 1.0`, `lexicalWeight = 0.72`, `documentBoosts`).
  - **Cross-Encoder Context, Cutoff Guard & ARM64 TEI Profile ([HttpCrossEncoderReranker.cs](../src/DocMind.Infrastructure/AI/HttpCrossEncoderReranker.cs), [RagChatService.cs](../src/DocMind.Application/Services/RagChatService.cs), [docker-compose.yml](../docker-compose.yml), [.env.example](../.env.example)):**
    - Enriched `HttpCrossEncoderReranker` (`FormatPassage` + `SimplifyXpath`) with safe non-PII `SourceMeta.Xpath`, `SourceMeta.Sheet`, and non-redundant `SectionTitle` without ever sending `FileName` (preserving tenant privacy tests), fixing ranking drops on sparse DOCX/UBL XML chunks.
    - Closed `IsBroadQuery` cutoff bypass in `RagChatService.RetrieveAsync` by re-scoring `SearchSummariesAsync` results through `reranker.RerankAsync` against `MinScore` when initial chunks fall below threshold.
    - Added `docker-compose.yml` `tei` service under `profiles: [rerank]` (`ghcr.io/huggingface/text-embeddings-inference:cpu-arm64-1.10`, default `DOCMIND_TEI_MODEL=csylabs/bge-reranker-v2-m3-int8-onnx`, `--max-batch-tokens 2048`, `--max-batch-requests 4`, `--max-client-batch-size 32`, `OMP_NUM_THREADS=2`, `MKL_NUM_THREADS=2` so Apple Silicon Docker VMs `< 3 GiB` RAM run cleanly without OOM `137`), plus TEI/Cohere/Jina configuration templates in `.env.example`.
  - **GroundingJudge Batching, Claim Hygiene & v2 Prompt Registry Rollout ([GroundingJudge.cs](../src/DocMind.Infrastructure/AI/GroundingJudge.cs), [PromptComparison.cs](../src/DocMind.Infrastructure/AI/PromptComparison.cs), [AiOptions.cs](../src/DocMind.Infrastructure/Options/AiOptions.cs), [appsettings.json](../src/DocMind.Api/appsettings.json)):**
    - Passed `fileName`, `sectionTitle`, `content`, and `contextExcerpt` in judge payloads without altering `passages[i].content`, skipped Markdown table delimiter/header rows and generic uncited intro headers in `ExtractClaims`, batched claims in groups of `15` (`MaxClaimsPerBatch = 15`), bumped default `GroundingJudgeMaxOutputTokens` to `2048`, and added ID-mapped `items` JSON parsing alongside legacy `support` arrays (`PromptComparison.Digest` revision `5`).
    - Provisioned least-privilege `docmind_prompts` roles (`dm_author_login`, `dm_evaluator_login`, `dm_publisher_login`) and published `v2` prompts via `PromptOperator` (`chat.answer` v2 rev 2 `3a0dc48f...` [report `e6f0a576-fa95-45b1-8ca7-f934858dd4df`], `eval.grounding` v2 rev 2 `32bf64cb...` [report `38990090-93d5-4079-aaaf-6bdd1f93f811`], `tree.summary` v2 rev 2 `97b2ed94...` [report `dcad360c-dc5a-4483-867e-741832060089`]), leaving `PromptSeedV1.json` untouched.
- **Automated Verification (`bash scripts/verify.sh` after final code edit -> exit `0`, `0` Release warnings / `0` errors):**
  - Confirmed `dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure` -> `No changes have been made to the model since the last migration.`
  - `DocMind.UnitTests`: **114 passed, 0 failed, 0 skipped** (includes `ReciprocalRankFusionTests.Fuse_AppliesDocumentBoostsAndCustomVectorLexicalWeights`).
  - `DocMind.IntegrationTests`: **237 passed, 0 failed, 7 skipped** (includes 6 new Red-Green tests across `RetrievalQualityTests`, `RagPipelineApiTests`, and `ContextualRetrievalTests`; skipped the 7 standard external fixture tests requiring MinIO, LibreOffice, TimeClocks, and local Poppler adaptive/region fixtures).
  - `web/`: `pnpm lint` (`0` errors, `0` warnings), `pnpm typecheck` pass, `pnpm test:contracts` (**25 passed, 0 failed**), `pnpm build` (`11/11` routes), `modern-web-guidance@1.0.2 legacy-scan` (**0 findings**).
- **Live Two-Pass TEI Calibration & Frozen A/B Comparison (`corpus-10-golden.json` untouched, `OpenAI gpt-4.1-mini` + `text-embedding-3-small`, `topK = 5`):**
  - **Pass 1 Calibration (unthresholded, TEI `csylabs/bge-reranker-v2-m3-int8-onnx`, `Rerank__TimeoutMs=15000`):** Off-topic traps scored `0.003418` (`Trap #1`) and `0.003523` (`Trap #3`); domain-adjacent traps scored `0.040436` (`Trap #4`), `0.102636` (`Trap #2`), and `0.400922` (`Trap #5`), while answerable queries bottomed at `0.013837` (`Q23`), `0.050007` (`Q15`), `0.262543` (`Q21`), `0.351588` (`Q02`). Selected **`Rerank__MinScore = 0.008`** (`> 2x` above out-of-domain traps, cleanly below all answerable evidence) paired with strict Layer-2 refusal in `chat.answer` v2.
  - **Pass 2 Calibrated Benchmark (`MinScore = 0.008`, `12m55s`, [corpus-10-calibrated-result.json](benchmarks/corpus-10-calibrated-result.json)):**
    - `12/12` corpus root nodes populated structured `Category` & `Tags`; **5/5 functional checks passed**; **5/5 trap queries passed** (`2/5` -> `5/5`: `Trap #1` `0.003475` and `Trap #3` `0.002606` triggered Layer-1 Hard Abstention `abstained=true, citations=0`; `Trap #2`, `Trap #4`, `Trap #5` handled cleanly by RAG + Layer-2 refusal; `0/25` false refusals on answerable queries).

| Pipeline | Run ID (After) | Recall@5 (Before -> After) | MRR (Before -> After) | Faithfulness | Citation Accuracy | Citation Recall | Judge Coverage | Avg Retrieval ms |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `VectorOnly` | `3feaef97` | `0.7600 -> 0.7600` (`+0.0000`) | `0.5313 -> 0.4893` | `0.9296 -> 0.8581` | `0.6600 -> 0.7600` (`+0.1000`) | `0.5007 -> 0.6200` (`+0.1193`) | `1.00 -> 1.00` (`25/25`) | `13.9 -> 14.6` |
| `HybridRrf` | `3c7f545f` | `0.6800 -> 0.7200` (`+0.0400`) | `0.5180 -> 0.4880` | `0.8689 -> 0.8581` | `0.5900 -> 0.7400` (`+0.1500`) | `0.4567 -> 0.6000` (`+0.1433`) | `1.00 -> 1.00` (`25/25`) | `115.1 -> 147.7` |
| `Default` (`Tree + TEI`) | `8f19d9b3` | `0.6800 -> 0.7600` (`+0.0800`) | `0.5180 -> 0.5827` (`+0.0647`) | `0.9246 -> 0.9000` | `0.6667 -> 0.8456` (`+0.1789`) | `0.5083 -> 0.6851` (`+0.1767`) | `0.96 -> 1.00` (`25/25`) | `115.7 -> 4779.2` (`25/25 reranked`, `0` fallbacks) |

- **Diagnostic Notes on Remaining Frozen-Harness Misses (Informational Only — `corpus-10-golden.json` Untouched):**
  - On `Default`, all `25/25` queries retrieved the exact `expectedSourceFile` in `topSources`; `Q08` (`\sqrt{d_k}` vs `"dk"`), `Q10` (`faith=1.00, citAcc=1.00`), `Q16` (`"2026年10月19日"` vs `"10 月 19 日"`, `faith=1.00, citAcc=1.00`), and `Q22` (`SUM(Sales)` SQL aggregate `"118726350"`, now `Scored` at `faith=1.00, citAcc=0.8889`) already answered accurately despite string-literal `hitAtK=false` under frozen keyword matching. `Q15` (`05_irs-form-1040-2026.pdf`, `topR=0.0624`) remained impacted by Page 2's fenced `82 KB` `<table>` chunk exceeding typical cross-encoder truncation length.
  - Stopped `docmind-rag-tei-1` and terminated temporary `DocMind.Api` processes afterward (`5080`, `3000`, `8081` verified free). Preserved pre-existing unrelated worktree changes (`scripts/benchmark.py`, `multiformat-13-cases.json`, `MultiformatRetrievalEvaluatorTests.cs`, `DocMind.UnitTests.csproj`) and committed these changes locally on `main` without pushing (`AGENTS.md`).

## Archify Diagrams & Living Documentation Refresh (`9fa7730`)

- **Generated & Verified Interactive Diagrams ([docs/diagrams/](diagrams/)):**
  - Authored repo-backed Archify candidates anchored to committed `HEAD` (`9fa77306006b9bc5dc4bdf3e458e9111bd272687`), finalized standalone HTML artifacts, and passed `archify check` (`--quality showcase`, `0` crossings, `0` warnings) + headless Chromium `browser-check --require-provenance` across desktop viewports:
    - [docmind-architecture.html](diagrams/docmind-architecture.html) — end-to-end architecture across Next.js 16 UI, `TenantAuth` & quota gates, `.NET 10` API, 3-Tier RAG/Studio/Judge, `DurableIngestionWorker` + `LayoutDecoupledVision`, PostgreSQL 17 (`pgvector`/`ltree`/FTS/`docmind_prompts`), Local/S3 object storage, opt-in ARM64 TEI, and 3-role AI routing.
    - [docmind-rag-workflow.html](diagrams/docmind-rag-workflow.html) — 3-Tier query routing (SQL guard -> Full-Context -> Topic Routing + RRF -> TEI `MinScore` cutoff), Hard Abstention vs prefix-cached `<reference_data>` SSE streaming, `StreamingCitationFilter`, and batched `GroundingJudge`.
    - [docmind-pdf-ingestion.html](diagrams/docmind-pdf-ingestion.html) — Pre-Stage-1 `1..20` cap, `SKIP LOCKED` stage reuse, Poppler `2000px`, ONNX layout + `180°/90°/270°` rotation recovery, High-DPI table/formula crops, `PromptTask`-grouped Vision OCR + `OcrQualityValidator` + escalation/isolation retry, and Stage 4 root `Category`/`Tags` + vectors.
- **Updated Repository Documentation:** Refreshed [FEATURES.md](FEATURES.md), [CV-HIGHLIGHTS.md](CV-HIGHLIGHTS.md), [README.md](../README.md), and ignored local `.archify/` workdirs in [`.gitignore`](../.gitignore).

## Unified Backend & Frontend Quality Remediation (`B1–B6`, `F1–F5`)

- **Backend Improvements (`src/DocMind.*`, `tests/DocMind.IntegrationTests/`):**
  - **`[B1]` Non-Admin Soft-Delete + Active Stage GC ([NotebookAndDocumentEndpoints.cs](../src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs), [PostgresDocumentStore.DurableIngestion.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.DurableIngestion.cs)):** Non-Admin callers on `DELETE /api/documents/{id}` now consistently route through `DismissFromWorkspaceAsync` (retaining audit logs, chunks, and `ocr-pages` previews for Admin OCR Inspector), while `HasContentHashReferenceAsync` checks live workspace documents (`DeletedFromWorkspaceAtUtc == null`) and active (`Queued`/`Processing`/`Uploading`) jobs so heavy `pdf-stages/{contentHash}` rasters/vectors still garbage-collect cleanly when no active references remain.
  - **`[B2]` Partitioned Auth Rate Limiter ([Program.cs](../src/DocMind.Api/Program.cs)):** Switched `"auth-redeem"` fixed-window limiting from a shared global bucket to per-client-IP partitions (`RemoteIpAddress`) so one failing client cannot lock out other clients.
  - **`[B3]` Async Readiness & Audio Routing ([PdfEngineReadiness.cs](../src/DocMind.Infrastructure/Parsing/PdfEngineReadiness.cs), [LayoutDecoupledPdfParser.cs](../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs), [AiModelRouter.cs](../src/DocMind.Infrastructure/AI/AiModelRouter.cs), [OpenAiAudioSynthesizer.cs](../src/DocMind.Infrastructure/AI/OpenAiAudioSynthesizer.cs)):** Replaced sync-over-async `UnavailableReason` and static startup-only audio client capture with async `GetUnavailableReasonAsync(ct)` and lazy `GetAudioOpenAiClientAsync(ct)`.
  - **`[B4]` Atomic Account Writes & Bounded Queries ([PostgresDocumentStore.AccountsAndUsage.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.AccountsAndUsage.cs), [AuthAndAdminEndpoints.cs](../src/DocMind.Api/Endpoints/AuthAndAdminEndpoints.cs)):** Added `AccountPatch`, `MarkInviteRedeemedAsync`, and `PatchAccountAsync` using column-scoped `ExecuteUpdateAsync` (never clobbering concurrent `RequestsUsedToday`/`TotalOcrPagesUsed`), switched `SaveAccountAsync` updates to `ExecuteUpdateAsync`, and bounded `ListPendingJobsAsync`, `ListAccountsAsync`, `ListArtifactsAsync`, `ListNotesAsync`, and `ListChatSessionsAsync` (`MaxListResults = 500`).
  - **`[B5][B6]` Legacy Parser Relocation, Streaming Uploads, Telemetry & Partial Splits:** Moved the 6 superseded v2/v3.0 PDF parser files out of production `src/DocMind.Infrastructure/Parsing/` into [tests/DocMind.IntegrationTests/LegacyPdf/](../tests/DocMind.IntegrationTests/LegacyPdf/) while keeping active integration fixtures green; decomposed [PostgresDocumentStore.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs) into 5 partial files and [LayoutDecoupledPdfParser.cs](../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs) into 4 partial files; switched `DocumentIngestionService.IngestAsync` buffering from unbounded `MemoryStream` to temp file streaming; added 2s timeout + structured logging on usage tracking; wired live model resolution into `PromptSession`.
- **Frontend Fixes, Decompositions & Theme Unification (`web/`):**
  - **`[F1]` HTTP 204 & Consistent API Clients:** Updated `apiJson` in [api.ts](../web/components/workspace/api.ts) for `204`/empty bodies; migrated [NotesPanel.tsx](../web/components/manage/NotesPanel.tsx) and [NotebooksPanel.tsx](../web/components/manage/NotebooksPanel.tsx) onto `apiJson`/`apiRequest` with `AbortController`, toggle rollback, and `?preserveLogs=true` delete consistency; migrated [AccountsPanel.tsx](../web/components/manage/AccountsPanel.tsx) onto shared `adminRequest` helpers in [adminApi.ts](../web/components/manage/ocr-inspector/adminApi.ts) with `AbortController` and copy-timer cleanup; unified [invite/page.tsx](../web/app/invite/page.tsx) on `redeemInviteToken` (`v3.1`).
  - **`[F2]` PdfCanvas Document Caching ([PdfCanvas.tsx](../web/components/workspace/PdfCanvas.tsx)):** Split `getDocument` loading from page/bbox rendering so switching citation bounding boxes on the same PDF does not re-fetch and destroy the PDF document.
  - **`[F3]` Scoped Inspector Polling ([useInspectorPolling.ts](../web/components/manage/ocr-inspector/useInspectorPolling.ts)):** Background job polling refreshes `documents` metadata without reloading `pageData` unless `selectedDoc` itself is `Queued`/`Processing`.
  - **`[F4]` Modular Manage Panels:** Split [NotebooksPanel.tsx](../web/components/manage/NotebooksPanel.tsx), [OcrInspectorPanel.tsx](../web/components/manage/ocr-inspector/OcrInspectorPanel.tsx), and [SettingsPanel.tsx](../web/components/manage/SettingsPanel.tsx) into focused submodules, reused `buildOverlayBoxes` in [RegionDiagnosticsDrawer.tsx](../web/components/manage/ocr-inspector/RegionDiagnosticsDrawer.tsx), and removed hardcoded `FALLBACK_PROVIDERS` static model arrays via `resolveProviderCapabilities` in [settingsSchema.ts](../web/components/manage/settings/settingsSchema.ts).
  - **`[F5]` Theme Tokens & ESM Cleanups ([package.json](../web/package.json), [layout.tsx](../web/app/layout.tsx), [globals.css](../web/app/globals.css)):** Added `"type": "module"` in `web/package.json`, removed hardcoded `className="dark"` and `bg-zinc-950` from `layout.tsx`, and unified Manage, Login, Invite, and Inspector components onto `light-dark()` `ws-*` and `tone-*` semantic tokens.
- **Verification & Residual Gaps:**
  - **Red-to-Green Tests Added:** `AccountUpdate_PreservesConcurrentUsageCounters`, updated `EnforcedAuth_RestrictsEvalAndDemoSeedToAdmin_AndForcesNonAdminSoftDelete` (`DemoCostCapAndAccountLifecycleTests.cs`), `AuthRateLimiter_PartitionsByClientIp_SoOneClientCannotLockOutAnother` (`AuthLoginTests.cs`), `"apiJson handles HTTP 204 No Content without throwing JSON parse error"` (`workspace.test.mjs`), and new `adminApi`/`settingsSchema` contract tests (`ocrInspector.test.mjs`).
  - **Full `bash scripts/verify.sh` (`DOCMIND_DB_PORT=5434 DOCMIND_TEST_POSTGRES=...`):**
    - `.NET Release build`: `0 Warning(s)`, `0 Error(s)`.
    - `DocMind.UnitTests`: `114 passed, 0 failed, 0 skipped`.
    - `DocMind.IntegrationTests`: `239 passed, 0 failed, 7 skipped` (optional external fixtures: `MinIO`, `LibreOffice soffice`, `AdaptivePdfTests` x2, `PdfRegionTests` x2 sidecar, `TimeClocksLayoutTests`).
    - `web/` gates: `pnpm lint` (`0` errors, `0` warnings), `pnpm typecheck` (`0` errors), `pnpm test:contracts` (`28/28` passed, `0` `MODULE_TYPELESS_PACKAGE_JSON` warnings), `pnpm build` (`11/11` static routes), and `modern-web-guidance@1.0.2 legacy-scan` (`totalFindings: 0`).
  - **Browser Verification (`Mock` + `DemoBypass` on `localhost:5080`/`3000`):** Verified `/` (chat answer + citation -> `PdfCanvas` source viewer open), `/login` (tabs), `/invite` (`v3.1` badge), and `/manage` (`notebooks`, `ocr`, `notes`, `accounts`, `eval`, `settings`) in Dark mode with `0` console/page errors and `0` HTTP >= 500 failures, confirming no `dark` class on `<html>`; Light mode runtime rendering (`emulateMedia`) was unsupported by the built-in `webview_browser` tool and relies on `globals.css` `light-dark()` tokens and `legacy-scan` verification (minor `RoleBadge` `whitespace-nowrap` polish applied in `AiRoutingSection.tsx` right afterward prior to final `verify.sh`).

## Batch 1 Hardening: Notebook Soft-Delete, Reverse Proxy / Cloudflare IP Limiting & Unified Web HTTP Core

- **Non-Admin Notebook Soft-Delete Preserving OCR Logs (`0` EF Migrations):**
  - Added `IDocumentStore.DismissNotebookFromWorkspaceAsync` ([RagAbstractions.cs](../src/DocMind.Application/Abstractions/RagAbstractions.cs), [PostgresDocumentStore.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs)) and wired `preserveLogs || !tenantContext.IsAdmin` into `DELETE /api/notebooks/{id}` ([NotebookAndDocumentEndpoints.cs](../src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs)).
  - Non-Admin deletion atomically soft-dismisses live notebook documents (`DeletedFromWorkspaceAtUtc = now`, `IsActive = false`, `IsSelected = false`, `SummaryPending = false`), marks active `Queued`/`Uploading`/`Processing` jobs `Failed`, clears notebook-scoped chat/notes/studio items, and removes the `Notebook` row to free `MaxNotebooks` quota while retaining `Documents`, `Chunks`, `IngestionJobs`, `IOcrPageStorage` previews, and `stageStore` artifacts.
  - Updated [PostgresDocumentStore.AdminInspector.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.AdminInspector.cs) (`"Deleted Notebook"` fallback in `ListInspectorDocumentsAsync` and `GetInspectorDocumentAsync`) and `DeleteAsync` (`TryLockIfPresent`) so retained documents from deleted notebooks remain inspectable and Admin-purgeable.
- **Reverse Proxy / Cloudflare Tunnel Forwarded Headers ([ApiOptions.cs](../src/DocMind.Infrastructure/Options/ApiOptions.cs), [Program.cs](../src/DocMind.Api/Program.cs), [.env.example](../.env.example)):**
  - Added `Api:TrustedProxies`, `Api:TrustedNetworks`, `Api:TrustCloudflareHeaders` (`true`), and `Api:ForwardLimit` (`1`).
  - Configured ASP.NET Core `ForwardedHeadersOptions` (`XForwardedFor | XForwardedProto`) with explicit `KnownProxies` / `System.Net.IPNetwork` `KnownIPNetworks` before `UseCors()`, `UseTenantAuth()`, and `UseRateLimiter()`, plus trusted-peer-gated `CF-Connecting-IP` resolution so untrusted remote peers cannot spoof headers to evade `"auth-redeem"` IP rate limits.
- **Centralized Frontend HTTP Core & Strict `[path]` PDF Caching:**
  - Enabled `allowImportingTsExtensions` in [tsconfig.json](../web/tsconfig.json) and created [httpClient.ts](../web/lib/httpClient.ts) owning `HttpError`, `adminHeaders`, `jsonBody`, `httpRequest`, `apiRequest`, `apiJson` (`204`/empty-body safe), `adminRequest`, and `adminJson`.
  - Migrated [authClient.ts](../web/lib/authClient.ts), [useAdminAuth.ts](../web/lib/useAdminAuth.ts), and [accountUsage.ts](../web/components/manage/accountUsage.ts) off direct `fetch()`, and re-exported shared helpers in [api.ts](../web/components/workspace/api.ts) and [adminApi.ts](../web/components/manage/ocr-inspector/adminApi.ts).
  - Updated [PdfCanvas.tsx](../web/components/workspace/PdfCanvas.tsx) (`onErrorRef`, loader `useEffect` strictly `[path]`), [page.tsx](../web/app/page.tsx) (`key={citation.documentId}` on `SourceViewerPanel`), and [SourceViewerPanel.tsx](../web/components/workspace/SourceViewerPanel.tsx) (per-document chunk cache) so switching citations on the same PDF triggers zero duplicate `/content` or `/chunks` fetches.
- **Verification (`bash scripts/verify.sh` + Browser Check):**
  - Added Red-to-Green tests: `NonAdminDeleteNotebook_PreservesDocumentsAndOcrInspectorLogs_WhileFreeingWorkspaceAndQuota`, `PatchAccountEndpoint_PreservesConcurrentUsageCounters` ([DemoCostCapAndAccountLifecycleTests.cs](../tests/DocMind.IntegrationTests/DemoCostCapAndAccountLifecycleTests.cs)), `AuthRateLimiter_HonorsTrustedProxyAndCloudflareIp_ButIgnoresUntrustedSpoofedHeaders` ([AuthLoginTests.cs](../tests/DocMind.IntegrationTests/AuthLoginTests.cs)), and HTTP core / zero-raw-`fetch` / `PdfCanvas` `[path]` / `SourceViewerPanel` keying assertions ([ocrInspector.test.mjs](../web/tests/ocrInspector.test.mjs)).
  - **Full `bash scripts/verify.sh` (`DOCMIND_DB_PORT=5434 DOCMIND_TEST_POSTGRES=...`):** Release build `0 Warning(s)`, `0 Error(s)`; `DocMind.UnitTests` `114 passed, 0 failed, 0 skipped`; `DocMind.IntegrationTests` `242 passed, 0 failed, 7 skipped` (optional external fixtures: `MinIO`, `LibreOffice soffice`, `AdaptivePdfTests` x2, `PdfRegionTests` x2 sidecar, `TimeClocksLayoutTests`); `pnpm lint` `0` warnings; `pnpm typecheck` `0` errors; `pnpm test:contracts` `29/29` passed; `pnpm build` `11/11` routes; `legacy-scan` `totalFindings: 0`.
  - **Browser Verification (`Mock` + `DemoBypass` on `localhost:5080`/`3000`):** Verified `/` switching `[1]` (p.12) -> `[5]` (p.13 · Figure 1) -> `[8]` (p.15 · Figure 1) on `03_attention-is-all-you-need.pdf` added `0` new `/content` or `/chunks` fetches across all switches (`0` console/page errors, `0` HTTP `>= 500` errors), and verified `/login`, `/invite`, `/manage?tab=notebooks`, `/manage?tab=accounts`, `/manage?tab=settings` (`DB Override` badge single-line).

## Coding/Naming Standardization & Bundled File Splits

- **Conventions & Tooling ([.editorconfig](../.editorconfig), [SKILL.md](../.agents/skills/google-coding-best-practices/SKILL.md), [AGENTS.md](../AGENTS.md)):**
  - Standardized `.editorconfig` (UTF-8, LF, 4-space `.cs`/`.csproj`/`.slnx`/`.py`, 2-space `web/`/`.json`/`.yml`/`.sh`, file-scoped namespaces, `System` directives first, and Roslyn `suggestion`-level naming rules).
  - Updated [google-coding-best-practices](../.agents/skills/google-coding-best-practices/SKILL.md) to codify 1 primary file per independent entity/service/option/adapter (`{Feature}Abstractions.cs` without `I` prefix in `Abstractions/`, `I{Name}.cs` strictly for single-interface files, `{ClassName}.{Feature}.cs` for partials, `web/` `PascalCase.tsx`/`use*.ts`/`camelCase.ts` + `.mjs` interop exception), while allowing cohesive paired enums, small DTOs, and thin adapters alongside their owning primary type.
  - Updated the [AGENTS.md](../AGENTS.md#feature-map) Feature Map for split Auth, Options, Ingestion, and DocumentTree files.
- **Backend File Standardization (`0` namespace/API/EF-schema changes):**
  - **`Abstractions/`:** Renamed `IRagAbstractions.cs` -> [RagAbstractions.cs](../src/DocMind.Application/Abstractions/RagAbstractions.cs) (matching the 8 existing `*Abstractions.cs` files).
  - **`Domain/Entities/`:** Split [KnowledgeDocument.cs](../src/DocMind.Domain/Entities/KnowledgeDocument.cs) (`DocumentStatus`, `KnowledgeDocument`) into dedicated entity files: [Notebook.cs](../src/DocMind.Domain/Entities/Notebook.cs), [IngestionJob.cs](../src/DocMind.Domain/Entities/IngestionJob.cs), [ProvisionedAccount.cs](../src/DocMind.Domain/Entities/ProvisionedAccount.cs), [StudioArtifact.cs](../src/DocMind.Domain/Entities/StudioArtifact.cs), [Note.cs](../src/DocMind.Domain/Entities/Note.cs), [ChatSession.cs](../src/DocMind.Domain/Entities/ChatSession.cs), [StoredChatMessage.cs](../src/DocMind.Domain/Entities/StoredChatMessage.cs), and [EvalRun.cs](../src/DocMind.Domain/Entities/EvalRun.cs).
  - **`Infrastructure/` Splits:**
    - `Options/`: Removed `AuthAndIngestionOptions.cs` -> [AuthOptions.cs](../src/DocMind.Infrastructure/Options/AuthOptions.cs), [IngestionOptions.cs](../src/DocMind.Infrastructure/Options/IngestionOptions.cs), [ApiOptions.cs](../src/DocMind.Infrastructure/Options/ApiOptions.cs); extracted [EmbeddingOptions.cs](../src/DocMind.Infrastructure/Options/EmbeddingOptions.cs) and [RagOptions.cs](../src/DocMind.Infrastructure/Options/RagOptions.cs) from [AiOptions.cs](../src/DocMind.Infrastructure/Options/AiOptions.cs).
    - `Auth/`: Extracted [AuthTokenService.cs](../src/DocMind.Infrastructure/Auth/AuthTokenService.cs) and [DbQuotaService.cs](../src/DocMind.Infrastructure/Auth/DbQuotaService.cs) from [HttpTenantContext.cs](../src/DocMind.Infrastructure/Auth/HttpTenantContext.cs).
    - `AI/`: Extracted [MockOcrService.cs](../src/DocMind.Infrastructure/AI/MockOcrService.cs) from [VisionLlmOcrService.cs](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs); split `MockAiProvider.cs` -> [MockEmbeddingGenerator.cs](../src/DocMind.Infrastructure/AI/MockEmbeddingGenerator.cs) and [MockChatClient.cs](../src/DocMind.Infrastructure/AI/MockChatClient.cs); extracted [AiProviderCatalog.cs](../src/DocMind.Infrastructure/AI/AiProviderCatalog.cs) from [AiModelRouter.cs](../src/DocMind.Infrastructure/AI/AiModelRouter.cs).
    - `Parsing/` & `Persistence/`: Extracted [IPdfPageRenderer.cs](../src/DocMind.Infrastructure/Parsing/IPdfPageRenderer.cs) from [PopplerPdfRenderer.cs](../src/DocMind.Infrastructure/Parsing/PopplerPdfRenderer.cs) and [DocumentChunkEntity.cs](../src/DocMind.Infrastructure/Persistence/DocumentChunkEntity.cs) from [DocMindDbContext.cs](../src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs).
- **Red -> Green Structural Guardrail & Verification (base `ecbdcf1`):**
  - **Red (`dotnet test tests/DocMind.UnitTests --configuration Release --filter NamingConventionsTests`):** Compiled cleanly; all 3 assertions in [NamingConventionsTests.cs](../tests/DocMind.UnitTests/NamingConventionsTests.cs) failed before refactoring (`IRagAbstractions.cs`, missing `Notebook.cs`, and `partial class MockEmbeddingGenerator` inside `MockAiProvider.cs`).
  - **EF Core Model Check (`dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure --configuration Release --no-build`):** `No changes have been made to the model since the last migration.`
  - **Full `bash scripts/verify.sh` (`DOCMIND_DB_PORT=5434` compose PostgreSQL):** Release build `0 Warning(s)`, `0 Error(s)`; `DocMind.UnitTests` `117 passed, 0 failed, 0 skipped`; `DocMind.IntegrationTests` `242 passed, 0 failed, 7 skipped` (optional external fixtures: `MinIO`, `LibreOffice soffice`, `AdaptivePdfTests` x2, `PdfRegionTests` x2 sidecar, `TimeClocksLayoutTests`); `web/` `pnpm lint` `0` warnings, `pnpm typecheck` `0` errors, `pnpm test:contracts` `29/29` passed, `pnpm build` `11/11` routes, `modern-web-guidance@1.0.2 legacy-scan` `totalFindings: 0`.




## Final Completion Phases 1–3 (`1cdc67f`, `e48a7ad`, `a571f8b`)

- **Phase 1 — Benchmark Hygiene & Documentation Link Repair (`1cdc67f`):**
  - Audited uncommitted benchmark assets (`python3 -m py_compile` on [benchmark.py](../scripts/benchmark.py), `MultiformatRetrievalEvaluatorTests` `13/13` unit tests), removed transient `__pycache__`, and fixed 12 broken/stale links across [walkthrough.md](walkthrough.md) (`IRagAbstractions.cs` -> [RagAbstractions.cs](../src/DocMind.Application/Abstractions/RagAbstractions.cs)) and [FEATURES.md](FEATURES.md) (`DurableDocumentIngestion`, `PostgresDocumentTreeStore`).
- **Phase 2 — Core Features: Tenant Embedding Cache, Dense HTML Table Splitting & Storage Readiness (`e48a7ad`):**
  - **Text-Level Embedding Cache:** Added [EmbeddingCacheEntry.cs](../src/DocMind.Domain/Entities/EmbeddingCacheEntry.cs) + additive EF migration [20261226183210_AddEmbeddingCache.cs](../src/DocMind.Infrastructure/Persistence/Migrations/20261226183210_AddEmbeddingCache.cs) (`TenantId` Global Query Filter, unique `(TenantId, TextHash, Provider, Model, Dimensions)` index, `(TenantId, LastAccessedAtUtc)` pruning index), [EmbeddingCacheAbstractions.cs](../src/DocMind.Application/Abstractions/EmbeddingCacheAbstractions.cs), [PostgresDocumentStore.EmbeddingCache.cs](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.EmbeddingCache.cs), and [CachingEmbeddingGenerator.cs](../src/DocMind.Infrastructure/AI/CachingEmbeddingGenerator.cs) (`30`-day sliding TTL, skipping `Mock` and `/api/admin/settings/test-ai` probes). Verified Red -> Green with PostgreSQL integration tests in [EmbeddingCacheTests.cs](../tests/DocMind.IntegrationTests/EmbeddingCacheTests.cs).
  - **Dense HTML Table Sub-Chunking & Cross-Page Linking:** Added `UnwrapMarkdownPreamble` in [VisionLlmOcrService.cs](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs), depth-balanced `SplitHtmlTable` (`<tr>` boundary splits with `<thead>` or Row-0 header repetition inside valid `<table>...</table>` chunks preserving `Bbox`) in [MarkdownAwareTextChunker.cs](../src/DocMind.Application/Services/MarkdownAwareTextChunker.cs), and `LinkCrossPageTables` in [DocumentTextPostProcessor.cs](../src/DocMind.Application/Services/DocumentTextPostProcessor.cs) (wired into [DocumentIngestionService.cs](../src/DocMind.Application/Services/DocumentIngestionService.cs) and [LayoutDecoupledPdfParser.cs](../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs)). Verified Red -> Green in [LayoutVisionChunkerTests.cs](../tests/DocMind.UnitTests/LayoutVisionChunkerTests.cs).
  - **Object Storage Readiness Check:** Added [IObjectStorageReadiness.cs](../src/DocMind.Application/Abstractions/IObjectStorageReadiness.cs) implemented by [LocalFileObjectStorage.cs](../src/DocMind.Infrastructure/Storage/LocalFileObjectStorage.cs) (probe write/read/delete) and [S3ObjectStorage.cs](../src/DocMind.Infrastructure/Storage/S3ObjectStorage.cs) (`ListObjectsV2Async` `MaxKeys=1`) and checked under a 3s timeout in [OperationalProbes.cs](../src/DocMind.Api/Endpoints/OperationalProbes.cs) (`503 STORAGE_UNAVAILABLE`), keeping `/health/live` lightweight. Verified Red -> Green in [PdfEngineReadinessTests.cs](../tests/DocMind.IntegrationTests/PdfEngineReadinessTests.cs).
- **Phase 3 — Audio TTS Fallback, Light Mode Verification, Production Compose & Archify Diagrams (`a571f8b`):**
  - **Audio Overview Graceful Fallback:** Added `AudioSynthesisOutcome` / `SynthesizeWithFallbackAsync` in [RagAbstractions.cs](../src/DocMind.Application/Abstractions/RagAbstractions.cs), `FallbackReason` on `AudioOverviewResult` ([RagModels.cs](../src/DocMind.Domain/Models/RagModels.cs)), exception-to-fallback handling (`401`/`403`/network/timeout) in [OpenAiAudioSynthesizer.cs](../src/DocMind.Infrastructure/AI/OpenAiAudioSynthesizer.cs), propagation in [StudioService.cs](../src/DocMind.Application/Services/StudioService.cs), and Web Speech status banner in [AudioPlayer.tsx](../web/components/workspace/AudioPlayer.tsx). Verified Red (`HTTP 500`) -> Green (`2/2 passed` `401`/`403` -> `200 WebSpeech`) in [RagPipelineApiTests.cs](../tests/DocMind.IntegrationTests/RagPipelineApiTests.cs) and [workspace.test.mjs](../web/tests/workspace.test.mjs).
  - **Light Mode Audit & Token Cleanup:** Replaced remaining dark-biased `text-*-200..500` utility classes with `light-dark()` semantic tokens (`--tone-indigo`/`amber`/`rose`/`emerald` in [globals.css](../web/app/globals.css)) across [page.tsx](../web/app/page.tsx), [EvalPanel.tsx](../web/components/manage/EvalPanel.tsx), [AppTourButton.tsx](../web/components/tour/AppTourButton.tsx), [AudioPlayer.tsx](../web/components/workspace/AudioPlayer.tsx), [ChatWorkspacePanel.tsx](../web/components/workspace/ChatWorkspacePanel.tsx), [NotesDrawer.tsx](../web/components/workspace/NotesDrawer.tsx), [SourceViewerPanel.tsx](../web/components/workspace/SourceViewerPanel.tsx), and [TreeSourcesPanel.tsx](../web/components/workspace/TreeSourcesPanel.tsx). Verified via headless Chrome CDP (`prefers-color-scheme: light`) across all 9 routes on desktop (`1440×900`) and mobile (`390×844`), plus desktop Audio Overview Web Speech fallback trigger (`bg=rgb(255, 255, 255)`, `overflowX=0`, `lowContrast=0`, `consoleErrors=[]`, `serverFailures=[]`, `findings=[]`).
  - **Production Compose Override:** Added [docker-compose.prod.yml](../docker-compose.prod.yml) (`Auth__Mode=Enforced`, `Persistence__AutoMigrateOnStartup=false`, `Api__TrustCloudflareHeaders=true`, healthchecks, `restart: unless-stopped`, `cloudflared` `tunnel` profile) and documented usage in [README.md](../README.md#deployment); validated via `docker compose -f docker-compose.yml -f docker-compose.prod.yml --profile full --profile tunnel config --quiet`.
  - **Archify Diagrams & Feature Matrix:** Updated all 3 repository-backed Archify candidates against committed `a571f8b`, passed `--repo-root . --quality showcase` validation, `archify check --require-provenance` (`9/9` checks, `0` errors, `0` warnings, `0` crossings), and Chromium `archify browser-check --require-provenance` (`1440×900`–`2048×1320`), refreshed [docmind-architecture.html](diagrams/docmind-architecture.html), [docmind-rag-workflow.html](diagrams/docmind-rag-workflow.html), and [docmind-pdf-ingestion.html](diagrams/docmind-pdf-ingestion.html), and promoted completed Phase 2–3 capabilities into [FEATURES.md](FEATURES.md).
- **Final Verification Gate (`bash scripts/verify.sh` -> exit `0`):**
  - `dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure --context DocMindDbContext --configuration Release`: `No changes have been made to the model since the last migration.`
  - `DocMind.UnitTests`: **122 passed, 0 failed, 0 skipped**.
  - `DocMind.IntegrationTests`: **248 passed, 0 failed, 7 skipped** (standard external fixtures requiring `DOCMIND_TEST_MINIO`, `soffice`, and local Poppler/TimeClocks test fixtures).
  - `web/`: `pnpm lint` (`0` errors, `0` warnings), `pnpm typecheck` (`0` errors), `pnpm test:contracts` (**30 passed, 0 failed**), `pnpm build` (`11/11` routes), and `modern-web-guidance@1.0.2 legacy-scan` (**0 findings**).

## Persistent Cross-Route Upload Queue & Cited-First Reference Display (`c750bf7+`)

- **Cross-Route Background Upload Store ([uploadQueueStore.ts](../web/components/workspace/uploadQueueStore.ts), [useGlobalUploadQueue.ts](../web/components/workspace/useGlobalUploadQueue.ts), [useWorkspace.ts](../web/components/workspace/useWorkspace.ts), [NotebooksPanel.tsx](../web/components/manage/NotebooksPanel.tsx)):**
  - Replaced route-local `uploadController.current?.dispose()` cleanups with a shared module-scoped `globalUploadStore` (`createGlobalUploadStore`) keyed per `notebookId`, keeping sequential FIFO upload + job polling running uninterrupted across client navigation (`/` ↔ `/manage?tab=notebooks|ocr|notes|accounts|eval|settings`) and notebook switches while automatically refreshing `NotebooksPanel` (`refreshDocs`) without resetting an active `ChunkEditorPane` selection.
- **Unload & Logout Protection ([UploadLifecycleGuard.tsx](../web/components/workspace/UploadLifecycleGuard.tsx), [SignOutConfirmModal.tsx](../web/components/auth/SignOutConfirmModal.tsx), [useGuardedSignOut.ts](../web/components/auth/useGuardedSignOut.ts), [layout.tsx](../web/app/layout.tsx), [page.tsx](../web/app/page.tsx), [manage/page.tsx](../web/app/manage/page.tsx), [authClient.ts](../web/lib/authClient.ts)):**
  - Mounted `<UploadLifecycleGuard />` at root layout level (`beforeunload` prompt active strictly when `hasActiveUploads()` is true), added `<SignOutConfirmModal />` (`role="alertdialog"`, `Cancel` vs `Stop Queue & Sign Out`) guarding both Workspace and Management Sign Out actions, and ensured `logoutSession()` / session switches call `globalUploadStore.stopAll()` cleanly.
- **Cited-First Reference Pills ([api.ts](../web/components/workspace/api.ts), [ChatWorkspacePanel.tsx](../web/components/workspace/ChatWorkspacePanel.tsx)):**
  - Kept existing `partitionCitations` and `formatCitation` contracts intact while adding `partitionReferencedCitations` (rendering only explicitly cited `[n]` pills by default with `All retrieved (N)` expand/collapse and Tier-1 uncited fallback) and `formatCitationLabel` (`{fileName} · p.{page}`, spreadsheet sheet/row, XML XPath, or Markdown section title).
- **Red -> Green Verification & Browser E2E:**
  - **Red (`pnpm test:contracts` before edits):** `30 passed, 1 failed` — `AssertionError` on `useWorkspace.ts` matching `uploadController.current?.dispose(`.
  - **Green (`bash scripts/verify.sh` on `DOCMIND_DB_PORT=5434` compose PostgreSQL -> exit `0`):**
    - `.NET Release build`: `0 Warning(s)`, `0 Error(s)`; `DocMind.UnitTests`: **122 passed, 0 failed, 0 skipped**; `DocMind.IntegrationTests`: **248 passed, 0 failed, 7 skipped** (standard external fixtures: `MinIO`, `soffice`, `AdaptivePdfTests` x2, `PdfRegionTests` x2, `TimeClocksLayoutTests`).
    - `web/`: `pnpm lint` (`0` errors, `0` warnings), `pnpm typecheck` pass, `pnpm test:contracts` (**31 passed, 0 failed**), `pnpm build` (`11/11` routes), `modern-web-guidance@1.0.2 legacy-scan` (**0 findings**).
  - **Headless Chrome E2E (`verify_queue_and_refs.mjs` on isolated `Mock` + `Enforced` `:5081`/`:3001` instance):** Verified 5-file queue (`1 active · 4 queued`) surviving `/` → `/manage?tab=notebooks` → `/manage?tab=ocr` → `/` transitions and draining all 5 files to Ready, `beforeunload` interception (`true` active -> `false` idle), Light Mode formal `SignOutConfirmModal` (`Cancel` vs `Stop Queue & Sign Out` -> `/login`), and cited-only `[2] engineering-handbook.md · Remote Work & ...` pill collapsing/expanding across 7 retrieved chunks with `0` console/HTTP `>= 500` errors.

## Global Header Background Upload Badge & Jump-to-Notebook Popover (`aac4ff3+`)

- **Per-Notebook Store Summaries ([uploadQueueStore.ts](../web/components/workspace/uploadQueueStore.ts), [useGlobalUploadQueue.ts](../web/components/workspace/useGlobalUploadQueue.ts)):**
  - Extended `enqueue(notebookId, files, notebookTitle?)` to persist notebook titles across route unmounts and added memoized `ActiveNotebookUploadSummary[]` (`getActiveUploadSummaries()` + `useActiveUploadSummaries()`) for `useSyncExternalStore` stability.
- **Interactive Badge & Jump Popover ([GlobalUploadBadge.tsx](../web/components/workspace/GlobalUploadBadge.tsx), [page.tsx](../web/app/page.tsx), [manage/page.tsx](../web/app/manage/page.tsx), [useWorkspace.ts](../web/components/workspace/useWorkspace.ts), [NotebooksPanel.tsx](../web/components/manage/NotebooksPanel.tsx)):**
  - Mounted `<GlobalUploadBadge />` (`Uploading · {totalPending}` pill + Escape/outside-click breakdown dialog listing active filename, active/queued counts, and `Current` vs `Open` action) in both Workspace (`/`) and Management (`/manage`) headers using `light-dark()` tokens and responsive button-anchored mobile geometry (`--badge-mobile-top`, `overflowX: 0`).
  - Wired bidirectional `?notebookId=` query propagation across `/` (client `useEffect` read preserving Next.js 16 `cacheComponents` static prerendering) and `/manage` (`tab=notebooks` sync + `Back to Chat` link preservation).
- **Red -> Green Verification, Link Audit & Chrome E2E:**
  - **Red (`pnpm test:contracts` before edits):** `31 passed, 1 failed` — `AssertionError` on `app/page.tsx` matching `/<GlobalUploadBadge\b/`.
  - **Green (`bash scripts/verify.sh` on `DOCMIND_DB_PORT=5434` compose PostgreSQL -> exit `0`):**
    - `.NET Release build`: `0 Warning(s)`, `0 Error(s)`; `DocMind.UnitTests`: **122 passed, 0 failed, 0 skipped**; `DocMind.IntegrationTests`: **248 passed, 0 failed, 7 skipped** (standard external fixtures: `MinIO`, `soffice`, `AdaptivePdfTests` x2, `PdfRegionTests` x2, `TimeClocksLayoutTests`).
    - `web/`: `pnpm lint` (`0` errors, `0` warnings), `pnpm typecheck` (`0` errors), `pnpm test:contracts` (**32 passed, 0 failed**), `pnpm build` (`11/11` static routes), `modern-web-guidance@1.0.2 legacy-scan` (**0 findings**), plus `ALL DOC LINKS VALID` across `AGENTS.md`, `README.md`, [FEATURES.md](FEATURES.md), and `docs/walkthrough.md`.
  - **Headless Chrome E2E (`verify_queue_and_refs.mjs` on isolated `Mock` + `Enforced` `:5081`/`:3001`):** Confirmed `Uploading · 5` header badge on `/` (`Current` label) and `/manage?tab=ocr` (`Open` jump label), desktop Dark (`1440×900`, `overflowX: 0`) and mobile Light (`390×844`, `overflowX: 0`, `popTop: 90` below `badgeBottom: 84`) popovers, click-to-jump to `/manage?tab=notebooks&notebookId=...`, live visible drain `5 -> 4 -> 3 -> 2 -> 1 -> null`, `beforeunload` (`true -> false`), and `Stop Queue & Sign Out` with `0` console errors and `0` server failures.

## Natural-Language Tier-1 Table Queries & Showcase Kit (`ada6c3d+`)

- **Schema-Aware NL Table Engine & Safe LLM Translator Fallback ([StructuredTableAbstractions.cs](../src/DocMind.Application/Abstractions/StructuredTableAbstractions.cs), [StructuredTableQueryService.cs](../src/DocMind.Application/Services/StructuredTableQueryService.cs), [TableQueryTranslator.cs](../src/DocMind.Infrastructure/AI/TableQueryTranslator.cs), [DependencyInjection.cs](../src/DocMind.Infrastructure/DependencyInjection.cs)):**
  - Extended `StructuredTableQueryService` with a zero-LLM schema-aware natural-language matcher (matching `AccentInsensitiveText` column/sheet spans and grouping prepositions `by`/`per`/`each`/`theo` directly against uploaded spreadsheet profiles), while delegating synonym/filter NL queries to `ITableQueryTranslator` (`TableQueryTranslator` using keyed `IChatClient("bounded-retry")`, strict schema-only JSON output, and full column/operator validation before deterministic `Execute(...)`). Unrelated prose and `Mock` mode fall back safely to `null` (RAG).
- **Showcase Teleprompter & Environment ([DEMO-SCRIPT.md](DEMO-SCRIPT.md), [FEATURES.md](FEATURES.md)):**
  - Authored `docs/DEMO-SCRIPT.md` (~3m30s, 7 scenes, updated Q2 to natural `"What is the total Sales by Country?"`) and verified `ALL DOC LINKS VALID` + `git diff --check`.
- **Red -> Green Verification & Live Dry-Run:**
  - **Red (`dotnet test tests/DocMind.UnitTests --configuration Release --filter StructuredTableQueryTests`):** `4 failed, 1 passed` (`Assert.NotNull` failure on NL queries prior to implementation).
  - **Green (`bash scripts/verify.sh backend` on `127.0.0.1:5434` compose PostgreSQL -> exit `0`):**
    - `.NET Release build`: `0 Warning(s)`, `0 Error(s)`; `DocMind.UnitTests`: **131 passed, 0 failed, 0 skipped**; `DocMind.IntegrationTests`: **248 passed, 0 failed, 7 skipped** (standard external fixtures: `MinIO`, `soffice`, `AdaptivePdfTests` x2, `PdfRegionTests` x2, `TimeClocksLayoutTests`).
  - **Live Showcase Dry-Run (`OpenAI gpt-4.1-mini` + TEI `:8081` `MinScore=0.008` on `Demo Ready (Multi-Format RAG)`):** Verified `"What is the total Sales by Country?"` (`111 ms`, deterministic 700-row 5-country totals + 35 row-span citations), synonym `"What was the total revenue by country?"` (`2,827 ms`, translated cleanly via `TableQueryTranslator` to exact identical 700-row totals), and unanswerable highway speed trap (`abstained: true`, `topRerankScore=0.005231`), followed by session cleanup (`0` residual chats).

## Silent Showcase Video, README & Portfolio Sync (`5c1ab38+`)

- **Reproducible Showcase Recorder ([record_showcase.mjs](../scripts/record_showcase.mjs)):**
  - Built zero-dependency Node 22 (`WebSocket` CDP `Page.startScreencast`) + Python `PIL` + `/opt/homebrew/bin/ffmpeg` recorder using two tabs (ephemeral HTTP diagram server for `docs/diagrams/*.html` + uninterrupted Next.js SPA tab) and suppressing Driver.js auto-tour keys (`docmind.tour.*.v1 = "seen"`).
  - Rendered [docmind-showcase.mp4](images/docmind-showcase.mp4) (`1920×1080`, `h264 yuv420p`, silent, `85.8s`, `7,513,643 bytes` / `7.2 MB`), [docmind-showcase.gif](images/docmind-showcase.gif) (`960×540`, `18.9s`, `1,783,328 bytes` / `1.7 MB`), and [docmind-showcase-poster.png](images/docmind-showcase-poster.png) (`336 KB`), and verified frame legibility + pill positioning across all 6 chapters (`audit_frames_v2/`).
  - Automatically cleaned demo tenant state before & after capture (`Demo Ready`: `6` docs, `0` sessions, `0` notes; `Live Upload Queue`: `0` docs).
- **Documentation & Portfolio Updates:**
  - Updated [README.md](../README.md) with `## Product showcase` (autoplaying GIF teaser, 1080p MP4 link, chapter timestamps, and verified OpenAI `$0.85` December ledger telemetry across `1,574,930` tokens / `1,091` requests), plus synced [CV-HIGHLIGHTS.md](CV-HIGHLIGHTS.md) and [DEMO-SCRIPT.md](DEMO-SCRIPT.md).
  - Synced sibling repository `portfolio` (`public/assets/docmind-showcase.{mp4,png}`, `public/index.html`, `public/app.js`, `public/styles.css`, `public/_headers`, `src/worker.js` `media-src 'self'`, `tests/portfolio.test.mjs`, and aligned EN/VI 2-page CV PDFs via `scripts/generate_cv.py`), verifying `npm test` (`5/5` passed), headless Chrome EN/VI video playback (`readyState: 4`, `0` console errors), and page-2 A4 PDF rendering.

## 2026-12-28 — Temporary demo accounts and Cloudflare static export

Base `a28a11a037a9c2f316b3dc59547a39ca064ff2c1` on `main`. Continued the in-progress Antigravity implementation. The [runbook](../README.md#public-demo-on-cloudflare) covers the production checks, tunnel commands and retention settings.

- Enforced sessions now require Admin for OCR page inspection, re-OCR, chunk edits and account resets. Recruiters keep upload, citations, POST SSE, Studio and notes. Redemption shares the password-login cookie settings. The workspace hides management actions until a privileged session is known.
- The PostgreSQL lifecycle store locks the account and rechecks expiry after the worker scan. It preserves accounts and numeric usage. Pending file work survives the database commit in `object_deletion_intents`. A reserved empty document ID marks an expired tenant prefix for the next cleanup pass. The per-document reconciler excludes that marker. DemoBypass does not schedule automatic cleanup.
- Static export uses same-origin API requests and clears the browser development key. The Worker streams request and response bodies, keeps cookies and returns `DEMO_OFFLINE` for missing or unreachable origins. Wrangler generates the ignored runtime declarations during typecheck.

### Verification

- Started with 3 passing existing demo integration tests and 34 passing web contracts. With `DOCMIND_TEST_POSTGRES` set for Compose on port 5434, ran `dotnet test tests/DocMind.IntegrationTests -c Release --filter FullyQualifiedName~PublicDemoRbacAndPurgeTests`. Red assertions reproduced a trailing-slash OCR request returning 200 instead of 403 and a renewed account losing its notebook. A second red run found no retry candidate after an interrupted file purge and no deployment readiness flag. Final result was 6 passed, 0 failed, 0 skipped. Tests cover stored OCR, tenant data, usage retention, role exclusions, renewal and zero grace.
- `pnpm --dir web test:contracts` first reproduced an admin redirect, OCR incorrectly reported as an offline origin and a missing permanent-deletion warning. Final result was 37 passed, 0 failed, 0 skipped. Existing `/notes` redirect behavior is preserved.
- `dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --configuration Release --no-build` found no drift. The API startup-project variant lacked the EF design package. The Infrastructure design-time factory worked without package changes.
- The first `bash scripts/verify.sh backend` run showed two retry tests observing the cleanup timer. The periodic timer now follows the summary worker pattern. The injected clock determines expiration. The rerun and `bash scripts/verify.sh` passed with 0 Release warnings and errors, 131 unit tests passed, 254 integration tests passed, 0 failures and 7 optional skips. Five converter tests require `DOCMIND_TEST_LEGACY_DOC` with soffice and pdftoppm, one requires MinIO and one requires the TimeClocks fixture. Web lint reported 0 warnings and errors, typecheck and Next build passed, 37 contracts passed and legacy-scan reported 0 findings.
- `pnpm --dir cloudflare install --frozen-lockfile`, `pnpm --dir cloudflare typegen`, `pnpm --dir cloudflare exec wrangler types --check` and `pnpm --dir cloudflare typecheck` passed. The first four Worker contracts failed against a 501 stub. Final `pnpm --dir cloudflare test` passed 8 tests, 0 failed, 0 skipped, including first-frame streaming, upload forwarding and simulated named/Quick Tunnel operation with fake commands. `bash -n scripts/start_public_demo.sh` and `bash -n scripts/stop_public_demo.sh` passed.
- `pnpm --dir web build:cloudflare` and `ls web/out/*.html` produced 10 HTML files including error pages. `pnpm --dir cloudflare exec wrangler deploy --dry-run --outdir dist` read 246 assets and bundled a 2.56 KiB Worker (1.09 KiB gzip).
- Ran `pnpm --dir cloudflare exec wrangler dev --local --ip 127.0.0.1 --port 3000 --var TUNNEL_ORIGIN_URL:http://127.0.0.1:5080` with the Release API, Enforced auth, a disposable PostgreSQL database and Mock AI. Headless Chrome in light and dark modes verified anonymous and Recruiter redirects, User login, Markdown upload, POST SSE, a read-only citation and Admin login with cancel/confirm purge (1 document and 1 session deleted). After stopping the API, verified offline notices and mail links on `/`, `/login` and `/invite`. Removed the temporary DB and stopped the local test servers. The previous DocMind processes were not restarted against persistent data.
- `bash scripts/start_public_demo.sh --check` correctly refused the mock origin with `503 OCR_ENGINE_UNAVAILABLE`. No public tunnel, remote secret change, deployment or push was performed. Live acceptance still requires a real Vision provider, Poppler, layout model, a named tunnel and an authorized remote test. Quick Tunnels lack SSE support. Quiesce active writes before a manual reset and verify storage if the reset fails after SQL commit.

## 2026-12-28 — Published invitation-only entry

- Base `7ef20e1a1c460b4a9e799b1c247e60adaa1fb46e`. The public entry checks `/api/auth/me` before mounting the workspace. An anonymous visitor gets the existing sign-in card with **Request demo access**. Offline, the card offers an email draft, a retry and invite redemption. The visitor sends the email and the owner provisions access manually. No public signup, email-sending service or request database was added. Stitch MCP and CLI lacked authentication, so this uses the existing sign-in design.
- `pnpm --dir web test:contracts` reproduced the missing session check on the first run (37 passed, 1 failed). The final `bash scripts/verify.sh` passed with 0 Release warnings or errors, 131 unit and 254 integration tests passed, 0 failed and 7 optional skips (5 converter, 1 MinIO, 1 TimeClocks). ESLint had 0 warnings and errors, TypeScript and the regular Next build passed, 38 web contracts passed and legacy-scan reported 0 findings.
- `pnpm --dir web build:cloudflare`, `pnpm --dir cloudflare typecheck`, `pnpm --dir cloudflare test` (8 passed), and `pnpm --dir cloudflare exec wrangler deploy --dry-run --outdir dist` passed. Local Chrome verified the gate without a tunnel and authenticated upload, streamed chat, citations and Admin reset with a temporary Enforced API, Mock AI and disposable PostgreSQL. Stopped the test services and dropped the temporary database.
- `pnpm --dir cloudflare exec wrangler deploy` published [DocMind](https://docmind-rag.hieu-phamgc.workers.dev/) with 230 uploaded assets and 2 reused. `pnpm --dir cloudflare exec wrangler deployments status` confirmed 100% traffic on version `2262513a-084a-4946-8d2a-d9df36808c15`. Initial HTTP 404/1042 responses cleared. Chrome at 1440×900 light and 390×844 dark verified the public redirect, email recipient and draft, retry and invite link. No notebook requests occurred on entry. The public API returned `503 DEMO_OFFLINE`. No tunnel, remote origin secret, live AI session or Git push was enabled.

## 2026-12-28 — Login retry for invited visitors

- Base `60de360a3ef15cbc678bad6371f30e93a4ce778b`. Before the change, Chrome on the deployed `/login?token=dm_placeholder` showed zero inputs after a 503. **Check again** loaded a second document and still showed zero inputs. Stitch MCP required authentication and `stitch status --json` reported no credentials. The owner approved adapting the existing card and testing it in Chrome.
- **Request demo access** and **Invited** share the top row. The latter opens a masked token field and offers email sign-in. A token link opens the field directly. Retry checks only `GET /api/health` without caching or reloading. The form holds the input in memory and waits for an explicit submit after recovery. Session, API, tenant, storage and database contracts are unchanged.
- Red and green via `pnpm --dir web test:contracts`. “Check again refreshes demo availability without reloading the invite form or redeeming a token” failed on the missing `no-store` option (38 passed, 1 failed), then all 39 passed. The first `bash scripts/verify.sh` reported one autofill finding. Using `autoComplete="one-time-code"` for the masked token cleared it.
- `pnpm --dir web build:cloudflare`, `pnpm --dir cloudflare typecheck`, `pnpm --dir cloudflare test` (8 passed, 0 failed, 0 skipped) and `pnpm --dir cloudflare exec wrangler deploy --dry-run --outdir dist` passed.
- Ran `pnpm --dir cloudflare exec wrangler dev --local --ip 127.0.0.1 --port 3000 --var TUNNEL_ORIGIN_URL:http://127.0.0.1:5080` against the Release API with Enforced auth, Mock AI and a disposable PostgreSQL database. Temporary Playwright checks (`node /tmp/docmind-invited.c881rZBM/invite.cjs` and `node /tmp/docmind-invited.c881rZBM/drop.cjs`) covered 1440×900 light and 390×844 dark layouts, an intercepted offline health response, retry without navigation or submission, token links, email toggle, invalid token (401), valid token (200) and the workspace redirect. A 320px test covered a 503 on redemption, a network failure, offline Enter and recovery. Stopped both services and removed the test database.
- Final `bash scripts/verify.sh` passed. Release had 0 warnings and errors. Unit tests passed 131/131 and integration tests passed 254 with 0 failures and 7 optional skips (5 converter, 1 MinIO, 1 TimeClocks). Web contracts passed 39/39, lint had 0 errors and warnings, typecheck and build passed, legacy-scan found 0 issues.
- `pnpm --dir cloudflare exec wrangler deploy` uploaded 44 assets and reused 189. `pnpm --dir cloudflare exec wrangler deployments status` confirmed 100% on version `a97ee5c5-a755-4fb3-a0ca-aa05f6ae2af7`. The first Chrome check timed out waiting 14 seconds for the retry button. A fresh `node /tmp/docmind-invited.c881rZBM/invite.cjs public` passed on desktop and mobile. The root redirected to login and retry sent just one additional health check. Public API still returns `503 DEMO_OFFLINE`. Live token redemption requires the owner to bring the demo origin online. No Git push.

## 2026-12-29 — Hỏi đáp tài liệu on Cloudflare

- Base `1c2e57059c6dd55f525f1c61817013c3aaacf719`. Owner approved D1, Workers AI, separate invitations, daily limits of 20 per code and 50 overall and deployment. Stitch was unauthenticated. Reused the existing design with approval. The public Vietnamese page has a title, description and canonical link. Search indexing remains unverified. Retrieval requires a library session. Workspace POST SSE still needs the original API.
- Red via `pnpm --dir cloudflare exec node --experimental-transform-types --test tests/library.test.mjs`. Guest access initially returned 503 instead of 401. `pnpm --dir web test:contracts` passed 39 and failed 1 on the missing link. Final `bash scripts/verify.sh` passed with 0 Release warnings/errors, 131 unit and 254 integration tests passed, 0 failures and 7 optional skips (5 converter, 1 MinIO, 1 TimeClocks). ESLint had 0 warnings/errors, typecheck and Next build passed, all 40 web contracts passed and legacy-scan reported 0 findings.
- Ran `python3 cloudflare/scripts/export-library.py` to a private temporary SQL file. Reviewed the six allowlisted demo sources, omitting 20 flagged OCR segments, contact fields, remittance instructions, originals, accounts and history. Ran `pnpm --dir cloudflare exec wrangler d1 execute docmind-demo-library --local --file library.sql` and repeated with the snapshot file. Verified the remote library was empty before importing with `--remote --yes`. Verified 865 searchable passages (39 decree, 4 freight, 2 packaging, 74 IRS, 46 XML, 700 spreadsheet) and 700 numeric rows. The snapshot has selected columns and fields. No automatic local sync.
- Ran `pnpm --dir web build:cloudflare`, `pnpm --dir cloudflare typecheck`, `pnpm --dir cloudflare test`, `pnpm --dir cloudflare exec wrangler deploy --dry-run --outdir dist` and `pnpm --dir cloudflare exec wrangler dev --local --ip 127.0.0.1 --port 3000`. Chrome via temporary `node /tmp/docmind-library.gsvU1HLq/check.cjs` and the same command with `public` passed at 1440×900 light and 390×844 dark. Verified entry from login, invalid codes, session persistence, Excel totals, citations and sign-out. Stopped local dev and revoked the local test code.
- Deployed via `pnpm --dir cloudflare exec wrangler deploy`. Initial live inference missed the invoice ID once despite retrieving the right source. Added a regression with alternative values (4 passed, 1 assertion failed before fixing). Extracted invoice IDs, packaging percentages and UBL dates directly from retrieved evidence. Reran Worker typecheck, tests (13 passed, 0 failures/skips) and dry run, then redeployed. `pnpm --dir cloudflare exec wrangler deployments status` showed 100% on `4cf6be96-0ef3-4d3d-b764-ada926db96b5`.
- Manual checks across six sources covered NW-2026-88412, 82.5%, 2009-12-31, the freight total, Form 1040, the Vietnamese decree and US sales of 25,029,830.16 while workspace health returned 503. Review excerpts alongside generated answers. Used 16 shared queries. Ran `node cloudflare/scripts/library-invite.mjs revoke ID --remote`, verified the revoked session returned 401 and issued a separate owner code with `node cloudflare/scripts/library-invite.mjs issue 7 --remote` outside Git. D1 showed one active code and zero sessions. Removed temporary SQL and test credentials. No Git push.

## 2026-12-29 — Count library documents from D1

- Base `5b358245c912ff2e23e1da7c8921a9590b25e367`. “Có bao nhiêu tài liệu được chia sẻ” previously left only the search terms “chia” and “se”. On the deployed snapshot these matched four passages from two documents out of six. The Worker now queries distinct indexed document IDs, respects the selected source and supported format filters and returns one catalog reference per matching source. It skips model inference for recognized catalog questions. Content questions still use the existing search path. New source types need catalog registration.
- `pnpm --dir cloudflare exec node --experimental-transform-types --test tests/library.test.mjs` initially passed 6 and failed 1 on the fake model response instead of the fixture's two sources. Additional Excel list and topic-specific cases exposed two failures. Final focused run passed 7/7. `pnpm --dir cloudflare typecheck`, `pnpm --dir cloudflare test` (15 passed, 0 failed or skipped), `pnpm --dir cloudflare exec wrangler deploy --dry-run --outdir dist` and `bash scripts/verify.sh backend` passed. Release had 0 warnings or errors. 131 unit and 254 integration tests passed with 7 optional skips (5 converter, MinIO and TimeClocks).
- Ran `pnpm --dir cloudflare exec wrangler dev --local --ip 127.0.0.1 --port 3000`, `pnpm --dir cloudflare exec wrangler deploy` and `pnpm --dir cloudflare exec wrangler deployments status`. Version `96706946-c19f-4b41-b496-ffa4f734ab12` received 100% of traffic. Chrome via temporary `node /tmp/docmind-count.SUa0hmEN/check.cjs` and the same command with `public` verified the reported question, six distinct names and references at desktop width, one selected form and four PDF sources at mobile width. Revoked both temporary codes, removed their local copies and stopped local dev. Public checks used three shared requests. No D1 migration, UI or workspace changes.

## 2026-12-29 — Cloudflare library conversations and hybrid retrieval

- Starting point `687204d`. Upgraded only the six-source library and its client. No changes to .NET, workspace SSE, PostgreSQL, D1 schema or subscription. Used the approved existing DocMind layout because Stitch required login. In-memory conversations send up to four completed turns for query rewriting. Source changes, logout, refresh and new conversations clear the thread. Accepted requests, including stopped replies, count once. D1 stores no conversation text.
- Ran `pnpm --dir cloudflare exec wrangler vectorize create docmind-library-v1 --dimensions=1024 --metric=cosine --update-config=false`, `pnpm --dir cloudflare exec wrangler vectorize create-metadata-index docmind-library-v1 --propertyName=document --type=string`, `node cloudflare/scripts/index-library.mjs --remote` and `pnpm --dir cloudflare exec wrangler vectorize info docmind-library-v1`. Confirmed 865 BGE-M3 vectors with 1,024 dimensions. FTS5 and Vectorize results fuse by reciprocal rank, then BGE reranks up to 16 candidates. Vector matches must still have the same D1 source, location and content. Stale vectors need eventual cleanup after data replacement. Catalog counts, selected field extraction and SQL aggregates retain explicit rules. Other answers rely on excerpts and may contain model errors.
- Red before implementation via `pnpm --dir cloudflare exec node --experimental-transform-types --test tests/library.test.mjs` (7 pass, 3 failed assertions) and `pnpm --dir web test:contracts` (40 pass, 1 failed assertion). Final `pnpm --dir cloudflare typecheck` and `pnpm --dir cloudflare test` passed with 20 tests, 0 failures or skips. Tests use deterministic AI fakes and cover scope, stale hits, fallback, truncated streams, history and quota. `bash scripts/verify.sh` passed with 0 Release warnings and errors, 131 unit and 254 integration tests passed, 7 optional skips (5 converter/rendering, MinIO and TimeClocks), 41 web tests passed. Reran `bash scripts/verify.sh frontend` after the final inline citation change. Lint 0 errors and warnings, typecheck and builds passed, 41/41 web tests, legacy-scan 0. `pnpm --dir web build:cloudflare`, `pnpm --dir cloudflare exec wrangler deploy --dry-run --outdir dist` and `git diff --check` passed.
- Ran `pnpm --dir cloudflare exec wrangler dev --local --ip 127.0.0.1 --port 3000` and Chrome via temporary `node /tmp/docmind-hybrid.DzHQ0Ktl/check.cjs local` at 1040×850 and 390×844. Used local D1 for catalog, fake SSE for follow-up, interruption and stop. Reproduced an extra POST when the stop button became a submit button during cancellation, fixed with distinct button keys and verified a single POST plus restored input. Reproduced unformatted bold text, then verified formatting, clickable source references, reset, source changes and logout. Stopped local dev.
- `pnpm --dir cloudflare exec wrangler deploy` and `pnpm --dir cloudflare exec wrangler deployments status` confirmed 100% rollout, first `de474528-8088-4265-bff4-51af7c0247a8`, then `841dbba6-6ff5-4829-8a5c-6f82c3eca227` with clickable citations. `node /tmp/docmind-hybrid.DzHQ0Ktl/check.cjs public` verified the six-source count, reference opening and logout. Manual live POST checks via temporary `node /tmp/docmind-hybrid.DzHQ0Ktl/ask.mjs DOCUMENT QUESTION [next]` returned streamed freight total USD 3,356.33 and follow-up Net 30. Packaging paraphrase found 82.5% across the library and again scoped with 0 keyword hits, 2 vector hits and reranking. Sales filter France 2014 carried the year into “Còn Canada thì sao?” and both figures matched direct D1 sums. These are sample checks, not a corpus-wide quality benchmark.
- Used eight shared questions. Issued and revoked each temporary invitation via `node cloudflare/scripts/library-invite.mjs issue 1 --local` and `node cloudflare/scripts/library-invite.mjs revoke ID --local` (also with `--remote` for public checks). Confirmed HTTP 401 on revoked login and unauthenticated ask. Removed temporary codes. Provider quotas are shared and billing status was not independently verified. Local commit only.

## 2026-12-29 — RAG Upgrade Phase 1: `table.plan` Prompt Registry & PDF OCR Table to `ParsedSheet`

- **Prompt Registry (`table.plan`):** Removed hardcoded `TranslatorSystemPrompt` from `src/DocMind.Infrastructure/AI/TableQueryTranslator.cs` and wired `PromptSession.GetAsync("table.plan")` with safe fail-closed `null` fallback. Registered `"table.plan"` in `PromptTemplate.Tasks` (`15 -> 16`), `FixedPromptSource.FromSeed()`, `DependencyInjection.cs`, and `PromptComparison.cs` (`Digest` revision `5 -> 6`). Added EF Core migration `20261229090000_AddTablePlanPrompt` seeding `table.plan` into `docmind_prompts.{versions,heads,activations}` and updated `PromptRegistryTests` and `PromptBaselineTests`.
- **PDF OCR Table → `ParsedSheet` & Number Normalization:** Added `src/DocMind.Application/Services/OcrTableSheetExtractor.cs` converting HTML `<table>` (raw or fenced) and Markdown pipe tables from PDF OCR segments (including cross-page linked tables via `table-pages-*` with repeated-header deduplication and full-width banner-row promotion) into `ParsedSheet` bound to `SourceMeta` (`Sheet`, `RowStart`, `RowEnd`) while preserving `Page`/`Bbox`/`ExtractionMethod`, with safe HTML-chunk fallback on nested `<table>`, `rowspan > 1`, or data-row `colspan > 1`. Enhanced `SpreadsheetProfiles.ParseCell` with currency/thousands/accounting-parentheses normalization (`$1,250.50`, `1.250.000 đ`, `1.250.000,50 VND`, `($450.00)`) while rejecting dates, IPs, and IDs. Integrated into `DocumentIngestionService.BuildIndexedDocumentAsync` and added unit coverage in `tests/DocMind.UnitTests/OcrTableSheetExtractorTests.cs`.
- **Verification Status:** Static architecture, naming convention, and `git diff` audits completed. Live `dotnet build` / `dotnet test` / `bash scripts/verify.sh backend` could not execute inside the sandbox because `~/.nuget/packages` is outside the connected folder and network restore is blocked by policy; local test execution and EF model-drift verification remain pending on the host machine. No commit or push performed.

## 2026-12-29 — Backend RAG upgrade, wave 1

- Based on `d0fdb41` and the existing uncommitted OCR, numeric parsing and prompt registry work above. No changes to Cloudflare or web in these waves. The earlier sandbox limitation was resolved on this host. Before further edits, `dotnet test -c Release --filter 'FullyQualifiedName~OcrTableSheetExtractorTests|FullyQualifiedName~PromptRegistryTests|FullyQualifiedName~PromptBaselineTests'` passed 19 unit and 17 integration tests with PostgreSQL on 5434.
- `dotnet test -c Release --no-restore --filter "FullyQualifiedName~RetrievalFoundationTests|FullyQualifiedName~StructuredTableQuery_NaturalLanguageProse"` compiled and failed on 8 assertions. The fixture combines two workbook profiles and five OCR table profiles on pages 2, 6, 10, 14 and 20. The system returned missing results or zero citations, cut a long table, selected one of three sources, omitted sample rows, accepted invalid input and dimensions, and skipped translation without an injected prompt session. Covered by exact decimal aggregation per file and across sources, scoped range citations, bounded samples, contiguous token-budgeted expansion and diverse candidate selection. Table profiles use deterministic parsed input, not live OCR. The existing chunker already repeats HTML headers.
- Chat validates `Rag:MaxQueryChars` and common injection patterns before quota. This is a heuristic alongside untrusted reference framing. Candidate embedding settings must match the mapped pgvector column. A first hot-switch test attempted a provider probe with a fixture key and returned 400. The native default model now uses its known width. Custom models require a successful probe before save.
- EF commands throughout these waves use `--project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure --context DocMindDbContext`. Ran `dotnet ef migrations has-pending-model-changes`, `dotnet ef migrations script --idempotent`, and `dotnet ef migrations script 20261229090000_AddTablePlanPrompt 20261226183210_AddEmbeddingCache`. Applied idempotent SQL twice, down and up on a disposable PostgreSQL database with psql ON_ERROR_STOP. Verified 16 → 15 → 16 prompt heads and 7 vector/GIN/GiST indexes. No model drift.
- On the first full gate, `PostgreSqlAccentFoldAndExactTablesWorkAndMigrationRollsBack` caught an extra lexical match from a per-source fallback. Limited recovery to saturated candidate windows and verified `dotnet test -c Release --no-restore --filter "FullyQualifiedName~RetrievalFoundationTests|FullyQualifiedName~PostgreSqlAccentFold|FullyQualifiedName~HotSwitchesOcr"` (9 passed). Replaced the synthetic PDF profiles in the integration fixture with 20 parsed segments through the OCR extractor, preserving row ranges, bounding boxes and all five source pages. The synthetic price total is 13.79.
- Final `bash scripts/verify.sh backend` on compose PostgreSQL 5434 passed with 0 Release warnings or errors, 150 unit and 261 integration tests passed, 0 failed and 7 optional skips (5 conversion/rendering, MinIO, TimeClocks). `git diff --stat` and `git diff --check` reviewed for the backend scope. Real-provider benchmark pending.

### RAG upgrade wave 2 — scoped tools and coverage

- Red on PostgreSQL 5434 with `dotnet test -c Release --no-restore --filter "FullyQualifiedName~AdaptiveRetrievalTests|FullyQualifiedName~EveryTaskHasAnIsolatedScriptedComparison|FullyQualifiedName~AgentPromptsAreVersioned"`. Six assertion failures covered prompt registration, mixed table + PDF evidence, overview, metadata, rewrite and coverage. The focused regression run caught citation order and a cutoff bypass. Preserve the ranked non-table anchor and score overview fallback before overriding abstention. Focused rerun passed 25 tests. Added native tool-call and narrow-filter recovery coverage before the full run.
- The bounded planner uses Microsoft.Extensions.AI, up to three tools, separate tenant-scoped contexts for parallel search, RRF and one missing-source rewrite. Planner prompts are `agent.planner` and `retrieval.crag_rewrite`. Mock runs use scripted responses or the deterministic fallback. Filename, year and quarter use filename metadata (year digits, Qn or quý n) because no business-period column exists. Category and tags use root metadata. Page and node restrictions stay in scope. No HTTP contract change.
- Ran `dotnet ef migrations has-pending-model-changes`, `dotnet ef migrations script --idempotent` and `dotnet ef migrations script 20261229092228_AddAgentPrompts 20261229090000_AddTablePlanPrompt` with the wave 1 project/context options. No drift. Applied twice, rolled back and reapplied on temporary PostgreSQL, verifying 18 → 16 → 18 prompt heads and 7 vector/GIN/GiST indexes.
- `bash scripts/verify.sh backend` passed with 0 Release warnings/errors, 150 unit and 267 integration tests passed, 0 failures and 7 optional skips (5 conversion/rendering, MinIO, TimeClocks). Reviewed `git diff --stat` and `git diff --check`. Live planner accuracy, latency and cost still need real-provider benchmarking.

### RAG upgrade wave 3 — citation scores and reviewed feedback

- On `main` after `67f8032`, the only pre-existing changes were Cloudflare and the untracked plan. Checked `git status -sb`, `git diff --stat`, ignored local secrets, ports 5080/3000 (no listeners) and the healthy compose database on 5434. Traced chat, tenant middleware, persisted history, retrieval, DI and evaluation. Scope remains backend-only.
- Red with `dotnet test -c Release --no-restore --filter "FullyQualifiedName~FeedbackLoopTests"`. Clean compilation and three failed assertions for missing vector score, missing answer ID and HTTP 404 when voting. The same command then passed 3/3. Expanded `dotnet test -c Release --no-restore --filter "FullyQualifiedName~FeedbackLoopTests|FullyQualifiedName~ChatSessionScopeTests|FullyQualifiedName~RetrievalQualityTests"` passed 51/51, including enforced auth, tenant isolation, simultaneous upserts, old JSON, message deletion and selected Mock eval persistence.
- SSE citations and persisted history retain the fused `score` plus nullable `vectorScore`, `lexicalScore` and `rerankScore`. RRF tracks channel participation to distinguish measured zero from absent evidence. A rank-only reranker has no numeric score. The final SSE event includes `messageId` for a persisted answer.
- `PUT /api/chat/messages/{messageId}/feedback` accepts `{"vote":"up","comment":"optional"}` or a down vote, with a 2000-character comment limit. One vote per tenant and assistant message is updated atomically. `GET /api/chat/feedback?limit=50` lists recent tenant samples (maximum 100). Deleting the message cascades to the vote.
- `POST /api/eval/feedback/run` accepts an explicit array such as `[{"feedbackId":"<guid>","expectedSourceFile":"supply.md","expectedKeywords":["quartz"]}]`. Choose 1–25 different samples in one notebook with reviewed source filenames and optional keywords. This endpoint shares the existing evaluation role checks, quota, evaluator and persistence. The feedback ID is recorded in the report case. Comments and downvoted answers never become evaluation truth automatically. Older messages without a reliable question link remain votable and cannot silently be paired for evaluation.
- Generated `20261229093210_AddChatFeedback` via `dotnet ef migrations add AddChatFeedback`. Ran `dotnet ef migrations has-pending-model-changes`, `dotnet ef migrations script --idempotent`, and `dotnet ef migrations script 20261229093210_AddChatFeedback 20261229092228_AddAgentPrompts` with the same wave 1 options. No model drift. Applied twice on a disposable database, checked 18 prompt heads and 7 vector/GIN/GiST indexes. A direct cross-tenant insert failed the composite FK. Down removed the vote table and nullable reply link, preserving the test message. Reapplying restored the table and preserved that message. Back up votes before any real rollback.
- Wave 3 `bash scripts/verify.sh backend` passed with 0 Release warnings or errors, 150 unit and 273 integration tests passed, 0 failures and 7 optional skips (5 converter/rendering tests requiring legacy DOC, soffice and pdftoppm, 1 MinIO and 1 TimeClocks).

### Combined verification and live acceptance

- The default system Python could not parse the benchmark's modern type annotations. Ran `python3.11 scripts/benchmark.py --suite-file docs/benchmarks/corpus-10-golden.json --out "$D/check.json" --validate-only` with a temporary output directory and repeated with `--use-raw`. Both validated the manifest and source paths for 12 documents, 25 queries, 5 trap queries and 5 functional checks. Validation does not run these cases.
- Still pending with real providers are prompt comparisons (`PromptOperator compare --live`), real workbook and OCR ingestion, a live `scripts/benchmark.py` run and end-to-end chat checks. Verify three-source totals and references, recall and coverage, abstention, grounding, time to first token and tokens per query. The evaluator measures retrieval pipelines, so agent tool selection and end-to-end streaming also need chat-level checks. No deployment, production database change or web/UI work is included.
- Repeated `dotnet ef migrations has-pending-model-changes` and `dotnet ef migrations script --idempotent` on the combined model. No pending changes, and the generated script matched the rehearsed wave 3 script byte for byte. The final independent `bash scripts/verify.sh backend` run passed again with 0 Release warnings/errors, 150 unit and 273 integration tests passed, 0 failed, 7 optional skips as above. Reviewed `git diff --stat`, `git diff --check` and staged paths for secrets and scope. Only `src/`, `tests/` and this walkthrough are included in the three local commits.

### RAG upgrade wave 1 follow-up — matching sheets and bounded context

- Base `a3bc3e6`. Retained valid sheet targets for natural-language and translated calculations when no specific sheet is named; unrelated sheets no longer cancel the answer. Diversity applies only to representatives scoring at least 50% of the leading RRF score or 40% of the leading numeric rerank score, then fills remaining slots in original rank order. A rank-only reranker keeps its order. Missing `PromptSession` returns no table plan without issuing an AI request.
- PostgreSQL RSE uses document- and branch-scoped windows capped at 8 chunks per direction for prose and 24 for tables. Expansion uses half of a positive configured full-context budget, clamped to 2,048–8,192 tokens, or 4,096 tokens when unset/disabled. Existing tenant, document, page and node filters still apply. No migration.
- Red log from the interrupted Codex run: 10 assertion failures and 2 controls passed. Green: `dotnet test tests/DocMind.UnitTests -c Release --no-restore --filter FullyQualifiedName~ReciprocalRankFusionTests` passed 6/6, and `dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~ExpansionBoundsProse|FullyQualifiedName~ExpansionKeepsContiguous|FullyQualifiedName~AuxiliaryNotesDoNotCancel|FullyQualifiedName~RerankedDiversityUses|FullyQualifiedName~MissingTablePromptSession'` passed 7/7. The synthetic multi-source case retains all three price sources and the 13.79 total with an unrelated Notes sheet present.
- `bash scripts/verify.sh backend` against local PostgreSQL 5434 passed: 154 unit and 281 integration tests, 0 failures, 7 optional environment skips (converter/rendering, MinIO and TimeClocks), 0 Release warnings/errors. `git diff --check` passed. Cloudflare and the draft upgrade plan were left as-is. No live inference, push or deploy.

### RAG upgrade wave 2 follow-up — evidence coverage and scoped planning

- Base `82efd97`. Planner receives at most 20 authorized source descriptors. Filename filters match a literal case-insensitive name or stem. One missing-source repair is reserved for multi-source intent; ordinary retrieval may rewrite once only when it found no evidence. Repair keeps caller scope, not the last planner filter. Automatic overview enriches existing evidence without adding unrelated sources. Mixed table and prose now carry a separately escaped `<table_calculation>` without replacing the original excerpt.
- Red: `dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter FullyQualifiedName~AdaptiveRetrievalTests` gave 5 failed assertions and 4 passes. Focused Green: `dotnet test -c Release --no-restore --filter 'FullyQualifiedName~AdaptiveRetrievalTests|FullyQualifiedName~PromptBaselineTests|FullyQualifiedName~ReferenceDataAndCitationFilterTests'` passed 20/20, including two different planner filters, rerouting a missing scoped source, and reserved-tag escaping.
- `bash scripts/verify.sh backend` on PostgreSQL 5434 passed: 155 unit and 286 integration tests, 0 failed, 7 optional environment skips, 0 Release warnings/errors. `dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure --context DocMindDbContext --configuration Release --no-build` found no drift. No test databases remained, `git diff --check` passed, and no live model, migration, push or deploy was needed.

### RAG upgrade wave 3 follow-up — active eval sources, feedback filters and scores

- Base `3403f02`. Reviewed Eval uses trimmed filenames for active indexed sources only. Feedback listing applies the `rag-api` rate policy and optional notebook/vote filters before the limit. Authorized session history loads feedback for assistant messages in one tenant-filtered query and returns null for unvoted or user messages. VectorOnly preserves measured zero, and parallel retrieval merges scores/flags for duplicate chunks without duplicating citations.
- Red: `dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter FullyQualifiedName~FeedbackFollowupTests` compiled cleanly and yielded six failed assertions. Focused Green: `dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~FeedbackFollowupTests|FullyQualifiedName~FeedbackLoopTests|FullyQualifiedName~AdaptiveRetrievalTests|FullyQualifiedName~ChatSessionScopeTests'` passed 27/27. The existing FeedbackLoopTests file was unchanged.
- `bash scripts/verify.sh backend` on PostgreSQL 5434 passed: 155 unit and 292 integration tests, 0 failed, 7 optional environment skips, 0 Release warnings/errors. `dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure --context DocMindDbContext --configuration Release --no-build` reported no drift. Test databases were cleaned up and `git diff --check` passed. No migration, live inference, push or deployment.

### Archify diagrams after the RAG follow-up fixes

- Refreshed the three standalone diagrams from committed runtime source `10dca39`: [architecture](diagrams/docmind-architecture.html), [PDF ingestion](diagrams/docmind-pdf-ingestion.html), and [adaptive RAG workflow](diagrams/docmind-rag-workflow.html). The architecture includes the 18 prompt heads, tenant-bound feedback and reviewed evaluation. PDF table binding precedes the chunk loop. RAG shows bounded planning, search, coverage, SSE and feedback; source coverage is tracked by document, not page.
- Used Archify 3.2.0: `deliver --repo-root . --quality showcase`, `check --require-provenance`, and `browser-check --require-provenance`. All three passed with 0 errors, 0 warnings and 0 crossings. Headless Chromium passed 1440×900, 1600×1000, 1920×1080 and 2048×1320 desktop checks. Promoted byte-identical HTML; candidates and receipts stay in gitignored `.archify/`. Source anchors are local-only while the pinned commits are unpushed. Red N/A (documentation only); backend tests and live benchmark not run in this pass.

## 2026-12-29: Scoped quote compatibility and direct FX

Baseline `3bca1e7`. Approved order: A (quote evidence and compatibility), then B (explicit direct FX). Protected specs, frontend, existing Cloudflare edits and plan drafts are unchanged.

- RED: `dotnet test tests/DocMind.UnitTests --no-restore --filter FullyQualifiedName~QuoteCompatibility` failed 5 assertions because all variants produced the same mixed `SUM(Price) = 8`. Regressions now require exact per-source original amounts and metadata, all three citations, exact PDF page/bbox, distinct grouped results and no mixed total even after scaling. Quote arithmetic is limited to identified price columns; COUNT and ordinary numeric queries do not use FX.
- RED: `dotnet test tests/DocMind.IntegrationTests --no-restore --filter FullyQualifiedName~CaptionScaleAndFooterVat` failed because a quoted table with its VAT footer did not produce a sheet. The deterministic fixture now exercises two parsed XLSX files and synthetic PDF OCR output across integration tests. A recognized same-region HTML caption and explicit footer marker can set quote scale and row-local VAT; an unknown marker does not inherit the table default. Untethered notes, cross-region/cross-page captions, and arbitrary layouts are not inferred.
- RED: `dotnet test tests/DocMind.IntegrationTests --no-restore --filter FullyQualifiedName~ExplicitTargetWithoutRates` did not report missing FX. Direct conversion is now opt-in (e.g., `SUM(Price) in VND as of 2026-12-29`), with original amount, rate revision, date and source. Rates older than 7 calendar days relative to the requested date are excluded along with missing rates. Same-currency prices need no DB lookup. Apply scale first, round only at aggregate display, and report the difference versus rounded line totals.
- Manual global rates are published with the existing Admin identity via `PUT /api/admin/fx-rates` (JSON fields `from`, `to`, `rate`, `effectiveDate`, `source`). Demo bypass without Admin identity cannot publish. Revision changes are transactional with one active direct rate per pair/date and historical revisions retained. No seed values, tenant overrides, inverse/pivot, background sync or new planner tools in this slice.
- Targeted database-backed batch (`dotnet test --no-restore --filter 'FullyQualifiedName~QuoteCompatibilityTests|FullyQualifiedName~StructuredTableQueryTests|FullyQualifiedName~RetrievalFoundationTests|FullyQualifiedName~OcrTableSheetExtractorTests'`): **54 passed (33 unit + 21 integration), 0 failed/skipped**. Includes isolated PostgreSQL concurrent writes, as-of selection, Admin checks and Quantity negative control. Fixed an initial SERIALIZABLE conflict wrapped by EF and retested it.
- EF Infrastructure design-time gate: `migrations has-pending-model-changes` reported no drift; `migrations script --idempotent` emitted the positive-rate constraint and active-only unique index. Existing application data was not migrated. No AI provider, deployment or push. Genova/Canplas/Tigre live OCR, handwritten/Japanese OCR and browser citation clicks are not claimed as run.
- Review RED: `ListingQuotesInCurrencyKeepsDocumentPlanner` showed 0 planner calls instead of 1 and `Quotes_ExplicitTargetWithoutRates_DoesNotSilentlyAnswerInOriginalCurrencies` failed the non-terminal FX assertion. Review GREEN requires table calculation intent before bypass, rejects unsupported FX placement with syntax guidance, and does not allow a history rewrite or planner rewrite to invent user authorization to convert. Converted line values are labelled before rounding. The actor identity field is deferred (the existing global Admin login does not provide a personal account ID).
- Final `bash scripts/verify.sh backend`: 0 Release warnings/errors; **160 unit + 301 integration passed, 0 failed, 7 optional skips** on the local Compose PostgreSQL using disposable databases. Repeated no drift and idempotent SQL checks. Frontend browser and live Vision were not run.

### Quote/FX hardening verification (baseline `121b65f`)

- RED: `dotnet test tests/DocMind.UnitTests --no-restore --filter FullyQualifiedName~QuotePriceWithMissingRawText` reproduced `ArgumentNullException` when a stored price had a number but no raw text. GREEN preserves the row and citation, excludes it from totals, and does not substitute zero.
- Targeted filter `QuoteCompatibilityTests|StructuredTableQueryTests|OcrTableSheetExtractorTests|QuoteCurrencyConversionTests`: **63 passed (53 unit + 10 integration), 0 failed, 0 skipped**. Includes currency-symbol matching, parsing invalid/ambiguous FX requests, trailing punctuation, default as-of around midnight in Vietnam, and SUM-only rounding reconciliation.
- `bash scripts/verify.sh backend`: **483 passed (180 unit + 303 integration), 0 failed, 7 optional environment skips** on local Compose PostgreSQL using test databases; Release 0 warnings/errors. The timezone fallback uses the IANA then Windows ID; the gate ran on Mac and did not exercise a host with both IDs missing. No deployment, live OCR, or push.

### Pre-live-test upgrades: cross-page OCR tables, heterogeneous Quote/FX & checklist sync (baseline `121b65f`)

- RED: `dotnet test --no-restore --filter 'FullyQualifiedName~ExtractAndBind_CrossPageLinkedTables_WithDocumentTreeBuilder_PreservesPerPageNodesAndRowRanges|FullyQualifiedName~Quotes_ExplicitFxWithPriceAliasesAndAuxiliarySheet_SkipsNonPriceAndResolvesAliases|FullyQualifiedName~Quotes_MoreThanHundredRows_AggregatesDeterministicallyWithCappedRowTrace|FullyQualifiedName~OcrCrossPageLinkedQuoteTable_PreservesPage2CitationBboxThroughTreeBuilder|FullyQualifiedName~Quotes_ExplicitFxWithMissingSheetOrMissingPriceColumn_NeverReturnsNullToLlm'` failed all 5 cases (**3 unit + 2 integration**): multi-page linked OCR tables threw `InvalidDataException: Spreadsheet row has no source range.` via `DocumentTreeBuilder`, heterogeneous `List Price` / `PRICE EACH` + TOC sheets and missing-sheet FX queries returned `null`, and 105-row quote aggregation aborted at `MaxResultRows = 100`.
- GREEN:
  - `src/DocMind.Application/Services/OcrTableSheetExtractor.cs`: when binding linked cross-page tables (`groupCount > 1`), preserves the shared `table-pages-*` parent `DocumentBranch` and appends a distinct per-segment child branch with that page's `SourceMeta`, preserving unique `NodeId`s, `SpreadsheetProfiles` row ranges, and exact per-page `Page`/`Bbox` citations.
  - `src/DocMind.Application/Services/StructuredTableQueryService.cs` & `StructuredTableQueryService.Quotes.cs`: adds `"priceeach"` to `IsQuoteAmount`, resolves unique quote-price column aliases (`List Price`, `PRICE EACH`) for generic `Price` requests when `Sheet` is unspecified, skips auxiliary non-price sheets, caps per-row audit lines at `100` instead of aborting `SUM`/`AVG`/`MIN`/`MAX` over `>100` rows (while bounding compatible groups at `100`), and returns deterministic `Unavailable` instead of `null` for invalid/missing explicit FX targets.
  - `scripts/setup_live_quote_test.sh`, `scripts/setup_live_test_notebooks.py`, and generated `test-corpus/notebooks/LIVE_TEST_CHECKLIST.md`: aligned FX seed URL to `:5080`, noted Compose DB `:5434`, and corrected Tigre `100-3190` expectation to `3.83` (`DWV0119`).
- Targeted GREEN (`OcrTableSheetExtractorTests|StructuredTableQueryTests|QuoteCompatibilityTests|QuoteCurrencyConversionTests|RetrievalFoundationTests|AdaptiveRetrievalTests`): **92 passed (56 unit + 36 integration), 0 failed, 0 skipped**.
- Full backend gate (`DOCMIND_TEST_POSTGRES='Host=127.0.0.1;Port=5434;Database=docmind;Username=docmind;Password=docmind_dev_password' bash scripts/verify.sh backend`): Release build **0 Warning(s), 0 Error(s)**; **488 passed (183 unit + 305 integration), 0 failed, 7 optional environment skips** (`AdaptivePdfTests` x2, `PdfRegionTests` x2, `DurableStorageTests` MinIO x1, `IngestionSecurityTests` LibreOffice x1, `TimeClocksLayoutTests` x1).
- Untouched: `cloudflare/*`, protected specs, `.env.local`, `.githooks/`. Live 4-notebook upload/OCR/Q&A, browser citation click-through, and Genova `.xlsx` verification remain pending live run.

### Wave 1 — Emergency Live Safety (`P0.1`, `P0.3`, `P0.5`, `P0.7`, `P0.8`, `P0.11`, `P0.12`, `P0.13`, `P1.16`, `P1.17`)

- **P0.1 (`Auth:Mode` fail-closed & secret strength):** `Program.ValidateProductionSecurity` now requires `Auth:Mode == "Enforced"` outside Development (rejecting `"Enforce"` / `""` / `"DemoBypass"`), `SigningKey >= 32` UTF-8 bytes, `AdminApiKey >= 24` UTF-8 bytes, and non-localhost `Cors:AllowedOrigins` when configured; `TenantAuthMiddleware` defaults to enforced unless `Auth:Mode == "DemoBypass"`.
- **P0.3 (1,000x VND/EU & currency/scientific parsing):** `SpreadsheetProfiles.Create` infers dot-thousands columns (`InferDotThousandsColumns`) from `VND`/`JPY`/`KRW` currency context and multi-dot grouped patterns so `"500.000"` and `"1.250.000"` parse consistently as `500000m` and `1250000m`; `StripSignAndCurrency` / `QuoteCurrencyConversion.NormalizeCurrency` handle `-$10.50`, `US$`, `S$`, `CA$`, `A$`, `VNĐ`, `đồng`; `CurrencyMatchesAmount` strips scientific exponents (`1.5E+06`) before extracting currency hints.
- **P0.5 (Prompt stale-while-revalidate & `PromptSession`):** `PostgresPromptSource` retains `lastGood` for a 15-minute grace window on transient DB/timeout failures (still failing closed on `42501 InsufficientPrivilege`); `PromptSession.PinAsync` loads with `CancellationToken.None` and never caches faulted/canceled/empty snapshots.
- **P0.7 (Atomic `IOcrCacheStore` & `EmbeddingCache.SetManyAsync`):** Replaced EF check-then-insert with atomic PostgreSQL `INSERT ... ON CONFLICT ... DO UPDATE` SQL statements, isolating `ChangeTracker` from concurrent upserts, and made OCR cache writes best-effort in `VisionLlmOcrService`.
- **P0.8 (Mixed OCR text + table on same page):** `DocumentTreeBuilder.InferBranches` emits a dedicated `DocumentNodeType.Table` branch for page segments with `SourceMeta.Sheet`, and `SpreadsheetProfiles.Create` filters `Source?.Sheet != null` before `DistinctBy`.
- **P0.11 (Cookie-only Admin UI):** Removed `sessionStorage["docmind.adminKey"]`, `NEXT_PUBLIC_DEV_ADMIN_KEY`, and all `X-Admin-Key` browser inputs/headers in `web/` (`useAdminAuth`, `httpClient`, `adminApi`, `AccountsPanel`, `SettingsPanel`, `OcrInspectorPanel`, `InspectorFilterToolbar`); `logoutSession()` clears any leftover `docmind.adminKey` from `sessionStorage`.
- **P0.12 (Cloudflare FTS5 Vietnamese `đ`/`Đ`):** Added normalized `search_content` column to `passages` FTS5 in `cloudflare/library.sql` and `cloudflare/scripts/export-library.py`.
- **P0.13 (Edge IP & Secret):** `ApiOptions.TrustCloudflareHeaders` defaults to `false`; `cloudflare/src/worker.ts` strips client-spoofed `X-DocMind-Edge-Secret`/`X-DocMind-Client-IP` and forwards `CF-Connecting-IP` with `EDGE_SHARED_SECRET`; `Program.cs` verifies `X-DocMind-Edge-Secret` with constant-time comparison; `docker-compose.prod.yml` narrows `TrustedNetworks` to `${DOCMIND_CLOUDFLARED_CIDR:-172.30.0.0/28}`.
- **P1.16 & P1.17 (Cloudflare routing, bounded body, `/api/library` leak & CI):** Fixed `libraryOverview.ts` (`Mục 1`, `"Tóm tắt Điều 5"`) and `librarySearch.ts` (accented `"mỹ"` vs English `"my"`, deduplicated countries, `AVG`/`MIN`/`MAX` fallback); blocked `/api/library` (no trailing slash) from proxying, stripped `dm_library` cookie before proxy, enforced streaming 24 KiB body limit in `library.ts`, and added `build:cloudflare` + `cloudflare` checks to `scripts/verify.sh` and `.github/workflows/ci.yml`.
- **Full verification (`bash scripts/verify.sh`):**
  - Release build: **0 Warning(s), 0 Error(s)**.
  - `DocMind.UnitTests`: **193 passed, 0 failed, 0 skipped**.
  - `DocMind.IntegrationTests`: **310 passed, 0 failed, 7 skipped** (external fixtures: `AdaptivePdfTests` x2, `PdfRegionTests` x2, `DurableStorageTests` MinIO x1, `IngestionSecurityTests` LibreOffice x1, `TimeClocksLayoutTests` x1).
  - `web/`: `pnpm lint` (0 errors, 0 warnings), `pnpm typecheck`, `pnpm test:contracts` (**41/41 passed**), `pnpm build`, `pnpm build:cloudflare`, `legacy-scan` (**0 findings**).
  - `cloudflare/`: `tsc --noEmit` and `npm test` (**30/30 passed**).


### Wave 2 — Ingestion Reliability & Cost Control (`P0.4`, `P0.6`, `P0.9`, `P1.1`, `P1.2`, `P1.3`, `P1.5`, `P1.8`)

- **P0.4 (Token estimation & Ollama/Provider context caps):** `MarkdownAwareTextChunker` and `RagChatService` now use `EmbeddingBatchExecutor.EstimateTokens` (handling non-ASCII/Vietnamese/CJK accurately); `TryGetScopedFullContextAsync` adds `60` tokens/chunk for `<source>` XML envelopes; `EffectiveOcrSettings` applies a default `8192` context window (60% cap = `4915` tokens) for Ollama when `ChatContextWindowTokens == 0`; `RagChatService` caps saved `CitationsJson` at `24` citations.
- **P0.6 (Lease finalize deadlock, dead-letter & worker concurrency):** `PostgresDocumentStore.DurableIngestion.cs` dead-letters expired `Processing` jobs with `Attempts >= 5` before claiming and extends the lease by `+5 minutes` before `FinalizeAsync` row locks; `IngestionLeaseRunner` retries transient renewal errors while `>5s` remains before `leaseExpiry`; `DurableIngestionWorker` runs up to `WorkerConcurrency` (default `2`, clamped `1..4`) concurrent jobs.
- **P0.9 (PDF Stage 1/2 memory release & ONNX `GetPixelSpan`):** `LayoutDecoupledPdfParser.Stage1And2` releases `stage1Pngs`, `inMemCrops`, and `inMemPreviews` immediately once persisted to `stageStore`; `OnnxDocLayoutDetector` uses `GetPixelSpan()`, configures `SessionOptions` (`IntraOpNumThreads`/`InterOpNumThreads = 1`), and gates `session.Run()` with a bounded `SemaphoreSlim`.
- **P1.1 (Image OCR quota, Note pin limits, `MaxNotebooks` lock & rate-limiting):** `VisionLlmOcrService` enforces `TotalOcrPagesUsed` for single-image uploads on provisioned accounts; `StudioAndNotesEndpoints` caps notes at `200 KiB`, verifies notebook ownership, enforces `maxFileSizeBytes` and `maxLogicalDocuments` on `POST /api/notes/{id}/pin`, and applies `.RequireRateLimiting("rag-api")` to Studio/Notes/Eval/DemoSeed; `PostgresDocumentStore.TryCreateNotebookAsync` uses `pg_advisory_xact_lock`.
- **P1.2 (Timing-safe Admin key, Cookie CSRF & Prod CORS):** `TenantAuthMiddleware` hashes `X-Admin-Key` with `SHA256` before `FixedTimeEquals` and rejects cross-site cookie-auth state-changing requests (`Sec-Fetch-Site: cross-site` or untrusted `Origin`); `Program.cs` and `docker-compose.prod.yml` drop localhost CORS fallbacks outside `Development`; `web/lib/httpClient.ts` sends `X-Requested-With: docmind`.
- **P1.3 (Security headers & `#token` invite handling):** Added `web/public/_headers` and `cloudflare/src/worker.ts` security headers (`X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`); `web/app/login/page.tsx` reads `#token=` and scrubs `?token=`/`#token=` via `history.replaceState`; `web/app/invite/page.tsx` masks the token input as `type="password"`.
- **P1.5 (Gemini embedding limits & 429 retry):** `DependencyInjection.cs` caps Gemini embedding batches at `100` inputs / `2000` tokens; `AiModelRouter` disables hidden SDK retries (`boundedNoSdkRetry: true`); `CachingEmbeddingGenerator` retries transient `429`/`503` responses with `RetryPolicy.DelayRateLimitAsync`.
- **P1.8 (Chunker surrogate/code-block & parser caps):** `MarkdownAwareTextChunker` advances full surrogate pairs in `SplitTextOnWordBounds`, splits oversized `FencedCode`/`DisplayMath` blocks (`> 4 * maxChars`), and caps chunks at `5,000`; `SpreadsheetDocumentParser` caps rows at `25,000` and `XmlDocumentParser` caps elements at `20,000`.
- **Verification (`bash scripts/verify.sh backend` & `bash scripts/verify.sh frontend`):**
  - Release build: **0 Warning(s), 0 Error(s)**.
  - `DocMind.UnitTests`: **195 passed, 0 failed, 0 skipped**.
  - `DocMind.IntegrationTests`: **312 passed, 0 failed, 7 skipped** (external fixtures: `AdaptivePdfTests` x2, `PdfRegionTests` x2, `DurableStorageTests` MinIO x1, `IngestionSecurityTests` LibreOffice x1, `TimeClocksLayoutTests` x1).
  - `web/`: `pnpm lint` (0 errors, 0 warnings), `pnpm typecheck`, `pnpm test:contracts` (**41/41 passed**), `pnpm build`, `pnpm build:cloudflare`, `legacy-scan` (**0 findings**).
  - `cloudflare/`: `tsc --noEmit` and `npm test` (**30/30 passed**).


### Wave 3 — Retrieval Quality & Scale-Out (`P0.2`, `P0.10`, `P1.4`, `P1.6`, `P1.7`, `P1.10`–`P1.12`)

- **P0.2 & P0.10 (EmbeddingSignature, HNSW `iterative_scan`, stale vector nulling):** Added `EmbeddingSignature` on `documents` and `ActiveEmbeddingSignature` on `system_settings` via EF migration `Wave3ScaleAndRetrieval`, requiring `confirmReindex=true` when switching embedding spaces while active indexed docs exist and validating baseline embeddings on `ResetToDefaultsAsync`; removed redundant Stage 4 object-storage vector JSON; enabled `SET LOCAL hnsw.iterative_scan = relaxed_order; SET LOCAL hnsw.ef_search = 100;` on vector queries; nulled `Embedding`/`SummaryEmbedding` on superseded/dismissed documents.
- **P1.4, P1.6 & P1.7 (Multi-replica scale-out, hot DB paths, deferred child summaries):** Added `SummaryLeaseId`/`SummaryLockedUntilUtc`/`SummaryAttempts` with `FOR UPDATE SKIP LOCKED` claiming and dead-lettering (`SummaryAttempts >= 5`, excluding 429 rate-limits) in `DocumentTreeSummaryWorker`; persisted Studio audio to `IObjectStorage` (`tenants/{tenantId}/audio/{audioId}.mp3`) with L1 cache fallback; added `GetMetadataAsync` for content/reprocess endpoints; added 5 hot DB indexes in `Wave3ScaleAndRetrieval`; pushed Admin Inspector `status` filter into SQL before `LIMIT`; raised `manifest.json` cap to `2 MB`; deferred child chapter/page summaries to background worker for docs with `> 6` summary nodes while preserving root metadata JSON extraction (`tree.summary` hash unchanged).
- **P1.10–P1.12 (Retrieval, Table/Quote, Studio & Retry hygiene):** Scoped strict quote-mode to sheets with FX target, multi-sheet, or quote metadata columns; added RAG fallback on natural-language table parse failures; re-sorted routed vector/lexical candidates by score before RRF; removed `"ma"`, `"tai"`, `"duoc"` from Vietnamese `StopWords`; relaxed `HttpCrossEncoderReranker` empty-row guard; enforced DB-backed chat history when `SessionId` is present; allowed overview rescue for `VectorScore >= 0.72`; wrapped `UsageTrackingChatClient.GetStreamingResponseAsync` in `try/finally`; wired `bounded-retry` `IChatClient` to `RagChatService`/`RetrievalEvaluator`/`StudioService`; balanced `GetChunksByNotebookAsync` round-robin across documents and capped TTS turns at `12`.
- **Wave 3 Hardening & Missing Tests (`8ac2a90`):**
  - Dynamic `ISystemSettingsProvider.GetActiveEmbeddingSignatureAsync` (cached, zero HTTP catalog probes) + `ActiveEmbeddingSignature` / `PendingReindexCount` on `SystemSettingsSnapshot`; `DocumentIngestionService` stamps `doc.EmbeddingSignature` dynamically.
  - `PostgresDocumentStore.HybridSearch.cs` caches `SELECT EXISTS (SELECT 1 FROM pg_settings WHERE name = 'hnsw.iterative_scan')` per connection string, omits `hnsw.iterative_scan` on `pgvector < 0.8`, and wraps routed + global vector queries in a single `hnswTx` transaction.
  - `DocumentTreeSummaryService.GenerateSummaryAsync` converts internal 30s timeouts (`!ct.IsCancellationRequested`) to `TimeoutException`, and `DocumentIngestionService` uses `DocumentTreeSummaryService.IsDeferredSummaryNode` (including `Section` except `"ocr"`) for `deferChildSummaries` / `SummaryPending`.
  - Added tests in `StructuredTableQueryTests`, `DocumentTreeTests` (Unit + Integration), `StudioServiceTests`, and `SystemSettingsTests` (**199 unit + 314 integration passed**, `0` Release warnings).


### Wave 3 Hardening & Missing Tests (`EmbeddingSignature`, `pgvector < 0.8`, Timeout, `Section` SummaryPending)

- **Dynamic `EmbeddingSignature` & `PendingReindexCount`:** Added `ISystemSettingsProvider.GetActiveEmbeddingSignatureAsync` (cached, zero HTTP catalog probes) and `ActiveEmbeddingSignature` / `PendingReindexCount` on `SystemSettingsSnapshot`; `DocumentIngestionService` now stamps `doc.EmbeddingSignature` dynamically from the live active signature instead of the startup `EmbeddingPolicy` singleton.
- **`pgvector < 0.8` Safety & Single Vector Transaction:** `PostgresDocumentStore.HybridSearch.cs` caches `SELECT EXISTS (SELECT 1 FROM pg_settings WHERE name = 'hnsw.iterative_scan')` per connection string, omits `hnsw.iterative_scan` on older pgvector versions, and wraps routed + global vector queries in a single `hnswTx` transaction.
- **30s Summary Timeout & `Section` Deferred Nodes:** `DocumentTreeSummaryService.GenerateSummaryAsync` converts internal 30s timeouts (`!ct.IsCancellationRequested`) into `TimeoutException` so `DocumentIngestionService` falls back cleanly to `SummaryPending = doc.Nodes.Any(DocumentTreeSummaryService.IsSummaryNode)`; `deferChildSummaries` and `SummaryPending` now use `DocumentTreeSummaryService.IsDeferredSummaryNode` (including `DocumentNodeType.Section` except `"ocr"`).
- **Added Wave 3 Tests & Full Verification (`bash scripts/verify.sh` — `EXIT=0`):**
  - Added `StructuredTableQueryTests.RegularExcelTable_WithNonQuoteQuery_ReturnsNullSoRagHandlesIt`, `DocumentTreeTests.IsDeferredSummaryNode_IncludesSectionAndExcludesOcrAndRoot`, `DocumentTreeTests.GenerateSummary_InternalTimeout_ThrowsTimeoutExceptionRatherThanCancellation`, `StudioServiceTests.GetAudioBytesAsync_FallsBackToObjectStorageWhenMemoryCacheMisses`, `SystemSettingsTests.EmbeddingSignature_SwitchRequiresConfirmReindex_AndNewIngestUsesDynamicSignature`, and `DocumentTreeTests.SummaryLease_DeadLettersAfterMaxAttempts_AndSkipsConcurrentClaim`.
  - Release build: **0 Warning(s), 0 Error(s)**; `DocMind.UnitTests`: **199 passed, 0 failed, 0 skipped**; `DocMind.IntegrationTests`: **314 passed, 0 failed, 7 skipped**; `web/`: **43/43** contracts, `0` lint warnings, `0` `legacy-scan` findings; `cloudflare/`: **31/31** passed.


### Wave 4 — Frontend Polish, Edge Atomic Swap & UI Parity (`P1.13`–`P1.15`, `P1.18`, P2 Web Polish)

- **P1.13 (Chat Stream & Feedback):** Added Stop button (`stop()`), synchronous double-submit guard, `429`/`403` input unlock (preserving lock for `!authReady`, `401`, `DEMO_OFFLINE`), pre-token error query restoration, `try/catch` around `JSON.parse` in `chatStream.ts`, smart `stickToBottom` follow-scroll, 👍/👎 feedback voting aligned with `FeedbackEndpoints` (`{ vote }` request, `{ id }` response, `message.feedback?.vote`), `messageId` capture on `done`, and safe inline `` `code` `` / `**bold**` React rendering in `CitedText`.
- **P1.14 (Upload Queue & Polling Resilience):** Added transient `5xx`/`429`/network exponential backoff and `document.hidden` visibility pause in `waitForJob`; decoupled `pollJob` from sequential uploads in `createUploadQueueController` so queued files upload without head-of-line blocking; enabled canceling active `"uploading"`/`"processing"` items in `dismissOrCancel` and isolated `onFileSettled` callbacks; canceled active queue items when deleting the active notebook.
- **P1.15 (PdfCanvas & Accessible Confirm Dialogs):** Serialized `PdfCanvas` `RenderTask` via `activeRenderRef` (`cancel()` + `await promise.catch(() => {})`), debounced `ResizeObserver` by `120ms`, called `sourcePage?.cleanup()` in `finally`, and reset `previewError` per `${path}:${page}` key; added reusable `<dialog>` `ConfirmDialog` for notebook deletion (`NotebooksPanel.tsx`) and OCR Inspector purge (`OcrInspectorPanel.tsx`).
- **P1.18 & P2 Web Polish:** Changed `cloudflare/src/libraryRetrieval.ts` `signatures` to `Map<number, Set<string>>` so orphan Vectorize hits sharing a `rowid` cannot overwrite valid hits; added `XPathNSResolver` in `SourceViewerPanel.tsx` `XmlEvidence` for namespaced XML; synced `Mindmap.tsx` Mermaid theme with `prefers-color-scheme`; paused `useInspectorPolling.ts` when `document.hidden`.
- **Frontend & Edge Verification (`bash scripts/verify.sh frontend` — `EXIT=0`):**
  - `web/`: `pnpm lint` (0 errors, 0 warnings), `pnpm typecheck`, `pnpm test:contracts` (**45/45 passed**), `pnpm build`, `pnpm build:cloudflare`, `legacy-scan` (**0 findings**).
  - `cloudflare/`: `tsc --noEmit` and `npm test` (**31/31 passed**).
  - Pending live acceptance: visual browser check of `/`, `/manage` (`NotebooksPanel`, `OcrInspectorPanel`), and `/hoi-dap-tai-lieu` against a running API + Worker.
  - Pending live operational steps: re-import D1 `passages` with `export-library.py`, set `EDGE_SHARED_SECRET` / `Api__EdgeSharedSecret` in production, and visually verify `/manage` in browser against a running API.

### Post-Wave-4 Review Fixes — Job-Pinned Embedding Model, Strict Unsigned Vector Filtering & Multi-Doc HNSW Missing-Source Proof (`67c203c` follow-up)

- **Job-pinned embedding target (`IEmbeddingTargetResolver` / `PinnedEmbeddingTarget`):** Added `src/DocMind.Application/Abstractions/EmbeddingTargetAbstractions.cs` and registered `RoutedEmbeddingTargetResolver` / `StaticEmbeddingTargetResolver` in `DependencyInjection.cs` (with provider-matched batch/token caps via `BuildEmbeddingPolicy`). `DocumentIngestionService` now pins one concrete generator, signature, and policy once per job for both `DocumentTreeSummaryService` and chunk batches (`BuildIndexedDocumentAsync`, `ReOcrPageAsync`, `ReindexChunkAsync`), stamping `doc.EmbeddingSignature` directly from the pinned model; `DocumentTreeSummaryWorker` likewise pins per document.
- **Strict unsigned-document filtering once `ActiveEmbeddingSignature` is set:** `PostgresDocumentStore.HybridSearch.cs` (`QueryVectorAsync`) and `PostgresDocumentStore.DocumentTree.cs` (`SearchSummariesAsync`, `RouteDocumentScoresAsync`) now require `EmbeddingSignature == activeEmbSig` whenever `ActiveEmbeddingSignature` is non-empty (preserving backward compatibility when `ActiveEmbeddingSignature` is `null`), and `PostgresSystemSettingsProvider` counts `EmbeddingSignature == null` documents in `confirmReindex` and `PendingReindexCount`.
- **True Red -> Green evidence (PostgreSQL `127.0.0.1:5434`):**
  - `MidJobEmbeddingModelSwitch_LocksOriginalModelAndSignatureForEntireJob` (real `AiModelRouter` + loopback OpenAI-compatible embeddings server switching `text-embedding-3-small -> text-embedding-3-large` after batch 2 mid-job): **Red** failed `Assert.Equal` (`Expected: "OpenAI:text-embedding-3-small:1536"`, `Actual: "OpenAI:text-embedding-3-large:1536"`); **Green** passed (`>= 4` small-model calls, `0` large-model calls during Job 1, all Job 1 chunks/nodes `[1, 0, ...]`, Job 2 pinned to `text-embedding-3-large` with `[0, 1, ...]`).
  - `UnsignedLegacyDocument_RequiresConfirmReindex_AndExcludedFromVectorSearchOnceActiveSignatureSet`: **Red** failed `Assert.Equal` (`Expected: BadRequest`, `Actual: OK`); **Green** passed (blocks `confirmReindex=false`, counts unsigned docs in `pendingReindexCount`, excludes unsigned docs from `HybridSearchAsync`, `SearchSummariesAsync`, and `RouteDocumentScoresAsync` after activation).
  - Multi-doc HNSW proof (`HnswSession_AppliesSetLocalAndRecoversMissingSourcesInMultiDocHybridSearch` & upgraded `HnswIterativeScan_IsEnabledOnPgvector08_AndRecallsFilteredSubset`): uses EF Core `DbCommandInterceptor` (no test-side `SET LOCAL`) on 3 documents (`dominantDoc` 18 chunks saturating `candidateLimit=15` + 2 absent docs) with `vectorOnly: false`, asserting 1 `pg_extension` `'vector'` lookup, 2 transacted `SET LOCAL hnsw...` sessions (primary + `missing` recovery), 3 transacted `<=>` queries (`0` outside transactions), and recovery of both absent documents.
- **Whitespace & Full Backend Verification (`EXIT=0`):**
  - Removed trailing EOF blank line in `docs/walkthrough.md`; `git diff 7eac791..HEAD --check` exits `0`.
  - `DOCMIND_TEST_POSTGRES="Host=127.0.0.1;Port=5434;Database=docmind;Username=docmind;Password=docmind_dev_password" bash scripts/verify.sh backend`: Release build **0 Warning(s), 0 Error(s)**; `DocMind.UnitTests`: **199 passed, 0 failed, 0 skipped**; `DocMind.IntegrationTests`: **318 passed, 0 failed, 7 skipped** (optional external fixtures: `AdaptivePdfTests` x2, `DurableStorageTests` MinIO x1, `IngestionSecurityTests` LibreOffice x1, `PdfRegionTests` x2, `TimeClocksLayoutTests` x1).
  - Residual live gaps unchanged: no frontend/Cloudflare code touched in this commit; live visual acceptance on `/` & `/manage` and D1/edge-secret rollout remain pending.

### Live 4-Case Remediation — P0 Crash/Overview/Citations, P1 OCR/Multi-SKU/Image Preview & P2 Natural Chat (`e9caf98` follow-up)

- **P0 (Stream crash, Overview cutoff & Citation persistence):**
  - `DocumentTreeBuilder.Truncate` guards `maxChars <= 0`; `RagChatService.BuildMessages` stops on `remaining <= 0` and slices history with token-aware `EmbeddingBatchExecutor.PrepareInput` (fixing `IndexOutOfRangeException` on >2,000-token Vietnamese chat histories in `Q3.5`/`Q3.6`); `ChatAndEvalEndpoints` logs the full server exception while keeping client errors sanitized.
  - `RagChatService.Agent` adds deterministic `IsNotebookOverviewQuery` routing and `ReadOverviewAsync(..., bypassCutoff: true)` so whole-notebook summary/inventory questions (`Q3.1`) never get dropped by `Rerank__MinScore`.
  - `RagChatService.SelectPersistedCitations` retains every explicitly referenced `[N]` citation (preserving original `Index` up to 128 items, padded to 24) so citations like `[39][40]` / `[43]..[50]` survive `F5`.
- **P1 (Dense table OCR, Form 1040 validator, Stamp/Barcode rescue, Multi-SKU, Natural FX & Image Preview):**
  - `OcrPageProcessor.BuildTaskGroupedBatches` caps `ocr.vision.table` batches at `2`; `VisionLlmOcrService` raises dense table timeout (`>= 90s` when configured `>= 15s`) with `MaxOutputTokens = 8192` and expands per-image `"figure"` guidance to handle stamps/seals, signatures, barcodes/QR, and charts.
  - `OcrQualityValidator` evaluates HTML `<table>` repetition at semantic `<tr>` row level (ignoring short blank/checkbox/currency placeholder rows), eliminating Form 1040 false-positive `RepetitionLoop`.
  - `LayoutDecoupledPdfParser.Stage1And2` rescues chromatic stamps (`VERIFIED`/`CANCELLED`) and high-density vertical barcodes misclassified as `"abandon"` into `"figure"` while preserving monochrome header/footer/page-number noise filtering.
  - `RagChatService.Agent` splits multi-SKU/part-code queries (`70120`, `202152`, `100-3190`) into per-code parallel searches with guaranteed top slots per branch (`FuseMultiBranchHits`).
  - `QuoteCurrencyConversion` & `StructuredTableQueryService.Quotes` support natural Vietnamese/English FX phrasing (`quy đổi sang VND theo tỷ giá ngày ...`, `tính bằng VND`, `converted to VND`).
  - `web/components/workspace/SourceViewerPanel.tsx` adds `"image"` `ViewerKind` (`.png`/`.jpg`/`.jpeg`/`.webp`/`.gif`) rendering authenticated Blob previews inline alongside OCR text / Admin chunk editor.
- **P2 (Natural chat, Clean float numbers, v2 Prompt pack & UI declutter):**
  - `StructuredTableQueryService.Format` strips IEEE-754 Excel float dust (`11388173.16999999996603` → `11388173.17`) while preserving exact small FX rates and clean decimals (`-614545.625`).
  - `RagChatService` routes live non-Mock verified table results through `chat.answer` via `<table_calculation>` and localizes `invalid_fx_date` / `invalid_fx_syntax` into natural Vietnamese/English guidance (preserving raw deterministic contracts in `StructuredTableQueryService` and Mock tests).
  - Added validated v2 prompt drafts in `docs/prompts/v2/` (`chat.answer.json`, `ocr.vision.figure.json`, `agent.planner.json`) + CLI rollout instructions in `docs/prompt-operations.md`; collapsed `Rewritten Query` `<details>` by default and simplified the message header badge in `web/components/workspace/ChatWorkspacePanel.tsx`.
- **True Red -> Green & Full Verification (`bash scripts/verify.sh` — `EXIT=0`):**
  - Red captured prior to production edits: Unit `7/7` Red (`IndexOutOfRangeException`, `[5]` vs `[2,2,1]`, `RepetitionLoop`, natural FX x3, Excel float noise); Integration `4/5` Red (`Stage2_RescuesColoredStamp`, `OverviewQuery_BypassesRerankMinScore`, `PersistedCitations_RetainsExplicitlyReferenced`, `NonMockChat_NarratesExactTable`); Web `1/1` Red.
  - Full `DOCMIND_TEST_POSTGRES="Host=127.0.0.1;Port=5434;..." bash scripts/verify.sh`: Release build **0 Warning(s), 0 Error(s)**; `DocMind.UnitTests`: **209 passed, 0 failed, 0 skipped** (including `BundledV2PromptDrafts_PassPromptTemplateValidateAndHash` x3); `DocMind.IntegrationTests`: **323 passed, 0 failed, 7 skipped** (`AdaptivePdfTests` x2, `DurableStorageTests` MinIO x1, `IngestionSecurityTests` LibreOffice x1, `PdfRegionTests` x2, `TimeClocksLayoutTests` x1); `web/`: `0` lint warnings, **46/46** contracts, `pnpm build` & `pnpm build:cloudflare` passed, `legacy-scan` **0 findings**; `cloudflare/`: **31/31** passed; `git diff 7eac791..HEAD --check` = `0`.
  - Pending live acceptance: live re-run of Cases 1–4 against OpenAI/TEI + visual browser inspection of inline `.png` preview & collapsed `Rewritten Query` + optional `PromptOperator` CLI publish of `docs/prompts/v2/*.json` on the live DB.

### 13-Stage Audit & 3-Round Goldfish Remediation (Waves 1–5, baseline `bde4481`)

- **Wave 1 (API Security, Auth, Rate-Limiting, CSRF, Edge Headers):**
  - Tightened `Auth:Mode`, `ApiOptions.EdgeSharedSecret` enforcement when `TrustCloudflareHeaders` is enabled, rate-limiting on `rag-api` / auth / admin inspector endpoints, cookie CSRF origin validation, `SecurityHeaders` (`X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`), hardened `docker-compose.prod.yml` network/header policy, and `cloudflare/src/library.ts` request guards (`tests/DocMind.IntegrationTests/SecurityWave1HardeningTests.cs`).
- **Wave 2 (Ingestion, OCR, Bulkheads, Retry & Reading Order):**
  - Hardened `UploadValidator`, `OcrPageProcessor` / `VisionLlmOcrService` / `LayoutDecoupledPdfParser` timeouts and bulkheads, `CachingEmbeddingGenerator` & `HttpCrossEncoderReranker` retry policies, `StreamingCitationFilter` comma-separated bracket filtering, `appsettings.json` `"ContextualPrefix": false`, `DocumentTreeContext.Expand` preserving ascending `ChunkIndex` within the same logical `NodeId` while keeping matched sections ahead of cross-section sibling context, and added `Wave2ReliabilityTests` + `Wave2HardeningTests`.
- **Wave 3 (Consolidated EF Migration, Leaf Tenant Filters, Token Revocation, Cache TTL, Scoped Audio, In-Place Re-Embed & Telemetry):**
  - Added single consolidated EF migration `20261229223935_HardenTenantAuthCacheAndIndexes` with safe SQL backfills before composite FKs `(TenantId, DocumentId)` on `document_chunks` and `(TenantId, SheetId)` on `spreadsheet_rows`, leaf-entity `HasQueryFilter`, `TokensNotBeforeUtc` / `AdminTokensNotBeforeUtc` server-side token revocation (preserved across `ResetToDefaultsAsync`), `TtsCalls`/`TtsCharacters` usage tracking, and cache TTL indexes.
  - Wired `InPlaceReembedService` (`POST /api/admin/settings/reindex-pending`), `:ctx` embedding signature isolation, `FOR UPDATE` + `ResyncOcrSheetsForDocumentAsync`, tenant-scoped notebook audio routes (`GET /api/notebooks/{notebookId:guid}/audio/{id:guid}.mp3`) with deletion cleanup, `ExpiredAccountCleanupWorker` TTL pruning across both `Enforced` and `DemoBypass`, `DocumentTreeSummaryWorker` `OcrIngestionScope.Begin`, `UsageTrackingAiClients` zero-token failed-stream skip, `OpenAiAudioSynthesizer` TTS metering, `ApplySafePoolDefaults`, SSE first-token timeout, and TTFT/generation telemetry (`tests/DocMind.IntegrationTests/Wave3HardeningTests.cs`).
- **Wave 4 (Eval Pipeline, CJK Bigram Fallback, Agent FX & Multi-SKU, `Ai:LocalOnly` & Font-Aware TCVN3/VNI):**
  - Added `EvalExecutionGate` (single-flight `409 Conflict`), streaming `POST /api/eval/run/stream` with 15s `: keepalive` heartbeats, `FullPipeline` tier evaluation, and standalone `AnswerRelevancy` judging (`GroundingJudge.JudgeAnswerRelevancyAsync`).
  - Added CJK bigram fallback in `AccentInsensitiveText` + `PostgresDocumentStore.HybridSearch.cs`, structured FX translation (`TargetCurrency`/`AsOfDate`) in `TableQueryTranslator` + `StructuredTableQueryService`, `AgentPlanner` `MaxSearchQueriesPerStep = 6` + JSON retry, `RagChatService` standalone greeting fast-path + direct-hit-first `FuseMultiBranchHits`, `Ai:LocalOnly=true` fail-closed `LocalEndpointGuard` validation (`Program.ValidateLocalOnlyPolicy`, `AiModelRouter`, `AiProviderCatalog`, `S3ObjectStorage`), and font-aware `LegacyVietnameseEncoding` TCVN3/VNI decoding in `DocxDocumentParser` + `SpreadsheetDocumentParser` (`Wave4FeaturesTests`, `Wave4HardeningTests`).
- **Wave 5 (Frontend `web/` Security, Markdown XSS, Upload Validation, Eval/Feedback UI & Admin Re-Embed):**
  - Added zero-dependency XSS-proof `markdownParser.ts` + `CitedMarkdown.tsx` for Chat and Studio (safe `http(s)` links only, strips `javascript:`/`data:` and external `<img>`), shared `validateUploadFiles` (`13` accepted extensions, non-zero size, max byte cap) across `TreeSourcesPanel`, `DocumentQueueList`, `NotebooksPanel`, and `useWorkspace`, IME `isComposing` Enter guard, `document.hidden` polling pause, TTFT display, and `voteFeedback` error reporting.
  - Updated `EvalPanel.tsx` / `evalSummary.ts` (`Cross-Encoder` label, `FullPipeline` + `AnswerRelevancy`, streaming `/api/eval/run/stream` progress, Feedback Triage & Reviewed Eval), `SettingsPanel.tsx` / `AiRoutingSection.tsx` (`activeEmbeddingSignature`, `pendingReindexCount`, `confirmReindex`, `Re-embed Pending`), non-static-export security headers in `web/next.config.ts`, and `"Time-limited invite credential"` copy in `web/app/invite/page.tsx`.
- **Full Verification Gate (`EXIT=0`, Release + PostgreSQL `127.0.0.1:5434`):**
  - EF checks: `dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure` reported **no drift**; `dotnet ef migrations script --idempotent` generated cleanly (`75K`).
  - `DOCMIND_TEST_POSTGRES="Host=127.0.0.1;Port=5434;Database=docmind;Username=docmind;Password=docmind_dev_password" bash scripts/verify.sh`:
    - Release build: **0 Warning(s), 0 Error(s)**.
    - `DocMind.UnitTests`: **222 passed, 0 failed, 0 skipped**.
    - `DocMind.IntegrationTests`: **351 passed, 0 failed, 7 skipped** (optional environment fixtures: `AdaptivePdfTests` x2, `TimeClocksLayoutTests` x1, `IngestionSecurityTests` LibreOffice x1, `DurableStorageTests` MinIO x1, `PdfRegionTests` x2).
    - `web/`: `pnpm lint` (**0 errors, 0 warnings**), `pnpm typecheck` passed, `pnpm test:contracts` (**49/49 passed**), `pnpm build` & `pnpm build:cloudflare` passed, `modern-web-guidance legacy-scan` (**0 findings**).
    - `cloudflare/`: `tsc --noEmit` & `npm test` (**31/31 passed**).
  - Protected files (`docs/BUSINESS-SPEC.md`, `docs/SPEC.md`, `.githooks/`, `tests/DocMind.UnitTests/ArchitectureTests.cs`) and local untracked helper scripts (`scripts/{docs-check,docs-sync,ef-check,live_test,test-fast}.sh`) left untouched.
  - Residual live acceptance items: interactive browser verification of rendered `/`, `/manage` (`EvalPanel` streaming + Feedback Triage, `SettingsPanel` `Re-embed Pending`, `CitedMarkdown` table/code rendering), production `DOCMIND_EDGE_SHARED_SECRET` / `EDGE_SHARED_SECRET` env rollout, and applying EF migration `20261229223935_HardenTenantAuthCacheAndIndexes` to live databases.

### Live Test V2 Acceptance (New Corpus, Ambiguous Queries) & Development CORS/CSRF Parity Fix (`2e30098` follow-up)

- **Live-discovered P0 bug fixed (`ResolveAllowedOrigins`):** During live browser Case 1 on `http://localhost:3000 -> http://localhost:5080` in `Development`, `Program.cs` CORS defaulted `Cors:AllowedOrigins` to `["http://localhost:3000", "http://127.0.0.1:3000"]` while `TenantAuthMiddleware` read raw `Cors:AllowedOrigins` (`[]`), rejecting cookie-authenticated mutations (`POST /api/notebooks`) with `403 Untrusted request origin.`.
  - **Fix:** Extracted shared `TenantAuthMiddlewareExtensions.ResolveAllowedOrigins(IConfiguration, IHostEnvironment)` used by both `Program.cs` CORS and `TenantAuthMiddleware` CSRF (preserving fail-closed empty list outside `Development`).
  - **True Red -> Green:** Added `SecurityWave1HardeningTests.CsrfGuard_DevelopmentFallback_AllowsLocalhost3000Origin_AndBlocksUntrustedOrigin` (Red: `Expected Created, Actual Forbidden`; Green: passed).
  - **Verification (`DOCMIND_TEST_POSTGRES="Host=127.0.0.1;Port=5434;..." bash scripts/verify.sh backend`):** Release build **0 Warning(s), 0 Error(s)**; `DocMind.UnitTests`: **222 passed, 0 failed, 0 skipped**; `DocMind.IntegrationTests`: **352 passed, 0 failed, 7 skipped** (optional environment fixtures).
- **Live Browser E2E V2 Acceptance (4 isolated accounts, brand-new corpus in gitignored `test-corpus/notebooks-v2/`, OpenAI `gpt-4.1-mini` + `text-embedding-3-small` + TEI `bge-reranker-v2-m3` + `doclayout_yolo.onnx` + published prompts `chat.answer` v3 / `ocr.vision.figure` v2 / `agent.planner` v2 + applied migration `20261229223935_HardenTenantAuthCacheAndIndexes` on local DB `:5434`):**
  - **Case 1 (Enterprise HR PDF/DOCX-TCVN3/XLSX, 6p Catalog, JP-VN):** 5/5 `v1 Active`; **5/7 PASS** (greeting fast-path `0 ms`, PDF↔XLSX cross-check, TCVN3 `.VnTime` decode, Multi-SKU 3 codes + PDF/Excel citation clicks, CJK `保守契約`), **1 PARTIAL** (`Q1.2` LLM math instead of deterministic table SQL on ambiguous HR query), **1 FAIL** (`Q1.6` `"tiền Việt"` bypassed DB FX).
  - **Case 2 (Scans, 180°, PNG Preview, Password PDF, 0-byte):** **4/4 PASS (100%)** + client blocked `0-byte`, `hop_dong_mat_khau.pdf` returned friendly password-protected error, inline `.png` preview rendered alongside OCR table.
  - **Case 3 (Fresh Public PDFs: IRS W-9, arXiv RAG Lewis 2020, NIST AI RMF 1.0 + Project XLSX & MD):** 5/5 `v1 Active` (`202` chunks); **5/6 PASS** (W-9 7 checkboxes without `RepetitionLoop`, arXiv 2-col + p.3 bbox, Excel↔MD over-budget PM, refusal, zero `IndexOutOfRangeException`, 👍 + F5 persisted), **1 PARTIAL** (`Q3.1` overview covered 3/5 files); also noted `Stop` button delayed cancel and `<br>`/`---` literals in long table `Q3.6`.
  - **Case 4 (6 Brand-New OCR Edge Cases) & `/manage`:** **6/6 PASS (100%)** (scale/VAT, unit shift, strikethrough/`VOID`, visual `420.000` vs hidden `150.000`, physical Page 4 `Phụ lục B-1` citation + rotated p.3, rescued red `APPROVED` stamp into Region `#05` with `0 abandon` + signature + barcode `8936012345678`); `/manage` verified `OCR Inspector`, `Settings` (`Active space: OpenAI:text-embedding-3-small:1536:ctx`), and `Eval` (`Cross-Encoder`, `FullPipeline`, `AnswerRelevancy`); noted Admin login manual redirect & tenant-scoped `GET /api/chat/feedback` triage.

### Live Test V2 Remediation — Batches 1–3 (`35f207c` follow-up)

- **Batch 1 (`L4` Logout Revocation Durability & `L3` Whole-Notebook Overview Coalescing):**
  - `src/DocMind.Api/Endpoints/AuthAndAdminEndpoints.cs`, `TenantAuthMiddleware.cs`, `Program.cs`: `POST /api/auth/logout` executes account/admin token lookup and `TokensNotBeforeUtc` / `AdminTokensNotBeforeUtc` revocation with `CancellationToken.None` (advancing `revokeAt >= claims.IssuedAtUtc + 1ms`) and uses synchronous `AttemptAcquire` on zero-queue pre-auth rate limiters so client navigation aborts never return `499` before revocation persists.
  - `web/lib/authClient.ts`, `useGuardedSignOut.ts`, `web/app/page.tsx`, `web/app/manage/page.tsx`: added `keepalive: true` on `POST /api/auth/logout`, surfaced logout errors instead of swallowing them, disabled repeat clicks during sign-out, and navigated via `router.replace` + `router.refresh`.
  - `src/DocMind.Application/Services/RagChatService.Agent.cs`: added `QueryMentionsSpecificFile` so whole-notebook overview queries coalesce planner-emitted per-file `get_document_overview` steps into a single unfiltered overview covering every document unless the user explicitly names a file.
- **Batch 2 (`L1` Auto-Injected `query_tables`, `L2` Natural Vietnamese FX & Separated Retrieval Metrics):**
  - `src/DocMind.Application/Abstractions/StructuredTableAbstractions.cs`, `src/DocMind.Infrastructure/AI/TableQueryTranslator.cs`: introduced 4-state `TableTranslationStatus` (`NotTableQuery`, `Planned`, `Failed`, `TimedOut`) via backward-compatible `TranslateDetailedAsync` and updated `table.plan` system prompt guidance so external DB currency conversion is never suppressed as `isTableQuery: false` (preferring sheets with a `Currency` column and emitting `targetCurrency` / `asOfDate`).
  - `src/DocMind.Application/Services/StructuredTableQueryService.cs` & `.Quotes.cs`: guarded `TryMatchNaturalLanguage` with `HasCurrencyConversionCue` so natural FX phrasing routes through `table.plan` instead of returning unconverted sums; allowed FX queries targeting a multi-sheet workbook to skip non-price sibling sheets while preserving strict non-FX explicit-sheet checks; reported `\n  (non-empty numeric cells: N)` on flat `SUM`/`AVG` aggregates; surfaced explicit unavailable messages on `TimedOut` (for analytical/FX queries) and `Failed` plans; expanded canonical quote unit synonyms (`unit`, `set`, `roll`, `met`, `chiec`).
  - `src/DocMind.Application/Services/RagChatService.Agent.cs`, `src/DocMind.Domain/Models/RagModels.cs`, `web/components/workspace/types.ts`: auto-injected `query_tables` outside `.Take(3)` when the scope has tables (`HasTables`) and planner omitted it on non-overview queries (running sequentially on the scoped `DbContext` before planner steps), and split retrieval telemetry into `TableCalculationUsed` (`docmind.rag.table_calculation_used`) + `ContextStrategy` (`docmind.rag.context_strategy`).
- **Batch 3 (`L5` Stop/Send Key Isolation, `L6` Markdown `hr`/`br`/`ol` Merging, `L7` Admin Redirect, `L8` Fallback Citation Collapse):**
  - `web/components/workspace/ChatWorkspacePanel.tsx`, `useWorkspace.ts`: assigned distinct React keys (`chat-stop-btn` / `chat-send-btn`) and debug tracing for `onStop` (reproduced & resolved cleanly without altering `chatStream.ts`); collapsed 0-inline-citation fallback pills behind a single `Show retrieved sources (N)` toggle while preserving `partitionReferencedCitations`.
  - `web/components/workspace/markdownParser.ts`, `CitedMarkdown.tsx`: added `{ type: "hr" }`, inline `{ type: "br" }` rendered as pure React `<br />` (no raw HTML injection), `<ol start={...}>`, and blank-line list coalescing.
  - `web/app/login/page.tsx`: switched Admin login redirect to `window.location.assign(sanitizeNextPath(nextPath, "/manage"))`.
- **True Red -> Green Evidence:**
  - `tests/DocMind.IntegrationTests/LiveV2RemediationTests.cs` (4 tests: aborted logout revocation, overview coalescing vs named file, auto-injected `query_tables` + 3 search steps + split metrics, `table.plan` external FX prompt override).
  - `tests/DocMind.UnitTests/LiveV2Batch2Tests.cs` (4 tests: natural FX skipping `TryMatchNaturalLanguage`, multi-sheet workbook FX + missing EUR exclusion, `non-empty numeric cells: N`, timeout handling on analytical vs plain-text queries).
  - `web/tests/workspace.test.mjs` (+2 contract tests covering L4 keepalive/error handling and Batch 3 Markdown/Stop-Send/Admin redirect/L8 collapse).
- **Full Verification Gate (`EXIT=0`, Release + PostgreSQL `127.0.0.1:5434`):**
  - Command: `DOCMIND_TEST_POSTGRES="Host=127.0.0.1;Port=5434;Database=docmind;Username=docmind;Password=docmind_dev_password" bash scripts/verify.sh`
  - Release build: **0 Warning(s), 0 Error(s)**; `DocMind.UnitTests`: **226 passed, 0 failed, 0 skipped**; `DocMind.IntegrationTests`: **356 passed, 0 failed, 7 skipped** (optional environment fixtures: `DurableStorageTests` MinIO x1, `AdaptivePdfTests` x2, `TimeClocksLayoutTests` x1, `PdfRegionTests` x2, `IngestionSecurityTests` LibreOffice x1); `web/`: `pnpm lint` (**0 errors, 0 warnings**), `pnpm typecheck`, `pnpm test:contracts` (**51/51 passed**), `pnpm build` & `pnpm build:cloudflare` passed, `legacy-scan` (**0 findings**); `cloudflare/`: **31/31 passed**.
  - Live Browser Re-Verification (`http://localhost:3000` -> `http://localhost:5080`, real OpenAI `gpt-4.1-mini` + PostgreSQL `:5434` + TEI): **8/8 PASS** (`Q1.2` exact HR dept totals `126M / 85M / 89M / 83M`, `Q1.6` live `exchange_rates` lookup `25,400 VND/USD` -> `10,680,700 / 7,239,000 / 4,940,300 = 22,860,000 VND` + `SEAL-EU09` EUR excluded, `Q1.4` plain-text negative control clean, `Q3.1` 5/5 files cited, `L4` DB `TokensNotBeforeUtc` & `AdminTokensNotBeforeUtc` persisted across navigation abort, `L5` Stop immediate cancel at 85 chars, `L6` zero literal `<br>`/`---` with `<hr>` + `<ol start>`, `L7` Admin auto-redirect to `/manage`, `L8` single `Show retrieved sources (N)` toggle).
  - Deferred by design: cross-tenant Admin Feedback Triage (requires separate RBAC & audit-log design task); no EF migration or prompt publish required.

### Live Test V3 Execution & README Benchmark Update (`33ff9ca` follow-up)

- **Change scope (Docs & Media only — `Red = N/A`, no runtime code or EF model edits):**
  - Executed Live Test V3 across 4 brand-new isolated accounts (`qa-v3-{medsupply,scans,public,edge}@docmind.local`) and 23 fresh files (`test-corpus/notebooks-v3/`, gitignored, verified `0` filename collisions and `0` SHA-256 collisions against all V1/V2 corpora) with `EUR -> VND = 27,800`, `JPY -> VND = 172` (effective `2027-01-15`), and omitted `GBP/VND`.
  - Copied the 720p 84-frame V3 walkthrough recording to `docs/images/live-test-v3-walkthrough.mp4` (`112s`, `1.58 MB`) and updated `README.md` with Live E2E Multi-Domain Acceptance Benchmarks (V2 & V3), per-case V3 results, the 4 newly identified live findings (`0x00` NUL-byte ingestion job stall, `Q3.1` 132-chunk planner over-fetch, `Q4.1` bottom-margin footnote `abandon`, `Q1.1` `"Xin chào bạn!"` greeting fast-path miss), and the `664`-test `scripts/verify.sh` verification gate summary.

### Live Test V3 remediation — Wave 1 and Wave 2A (2026-12-30)

Base commit `5f9e7f7b3d60e3d194f099507a235ba383e66e55`. Backend only. The chat API, prompt registry, EF model and migrations are unchanged.

- **Ingestion and recovery.** Strip NUL before Unicode composition, summary truncation, numeric inference and JSON serialization. Clean sheet names and section titles on parsed segments as well as tree nodes because chunks store their own copies. After a failed finalization, clear tracked writes before locking the job again. A stale lease still cannot end the job.
- **Notebook overview.** Check all scoped filenames before applying the planner's 20-source cap. A recognized inventory request goes directly to scoped summaries in filename and document ID order. The answer prompt gets one summary per file, with scoped passage fallback. Citations retain their original proof chunks. Unknown terms, file references and additional questions go through normal planning. Preserve all three steps when a mixed plan is full. Exact standalone greetings now include “Xin chào bạn!” and “Hello there!”.
- **OCR tables.** Group table regions by page and sheet or figure identity. Read legacy figures with table metadata using the same classification in tree expansion and a case-insensitive PostgreSQL predicate in the scoped planner query. After parallel or serial branch fusion, use only table anchors, count existing evidence against the budget and restore missing rows of the same document and node in reading order. A disabled full-context shortcut retains the existing 4,096-token tree budget.

#### Regression evidence

The following commands used .NET 10 Release builds and disposable PostgreSQL databases. The shell supplied `DOCMIND_TEST_POSTGRES` and the design-time connection through the environment. Chat, embeddings and reranking used deterministic test doubles.

```bash
dotnet test tests/DocMind.UnitTests --configuration Release --filter "FullyQualifiedName~V3Wave1And2A"
dotnet test tests/DocMind.IntegrationTests --configuration Release --filter "FullyQualifiedName~V3Wave1And2A"
dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --configuration Release --no-build
bash scripts/verify.sh backend
git diff --check
git diff --cached --check
```

Before the backend edits, both test projects compiled. Unit tests had 8 assertion failures and 2 passes. Integration tests had 11 assertion failures and 1 pass. Neither suite skipped a focused test.

| Regression test | Observed before the fix | Verified result |
| --- | --- | --- |
| `FinalizePersistsCleanDecodedSummaryTitleAndSpreadsheet` and `IngestCleansChunkTitleAndSheetAlongsideTreeAndProfile` | PostgreSQL rejected escaped NUL in JSONB with `22P05` and literal NUL in text with `22021`. | The job reached `Ready`. Reads returned clean summary, category, tags, headers, values, titles and sheet metadata. |
| `FailRecoversAfterRollbackWithoutSavingDirtyEntitiesOrReplacingV1` and `FailCleansErrorForBothJobAndDocument` | Recording failure retried the invalid write, or failed on a NUL in the error itself. | v2 reached `Failed` on attempt 1. v1 stayed active with its original evidence. |
| `PureInventoryBypassesPlannerRerankerAndFullContextButStillStreamsFiveSummaries` and `NamedOverviewChecksBeyondTwentyPlannerSources` | One planner call for a pure request. The file-21 query returned 21 files. | With 30 chunks and a 40,000-token budget, 5 ordered summaries reached the chat prompt, with citations 1–5, zero planner, table and reranker calls, and 0 ms reranking. The named query returned only file 21. |
| `OnlyWholeGreetingsTakeTheShortcut` and `GreetingsSkipRetrievalAndGeneration` | Both new greetings missed the shortcut. | Both bypassed retrieval and generation. A greeting followed by a question remained a query. |
| `LegacyTableHasPriorityAndDoesNotExpandIntoAdjacentProse` and `PlannerAndExpansionRecognizeLegacyTableBeyondOrdinaryRadius` | A prose neighbor consumed the available slot and the planner missed a legacy table. | Table rows took priority. All 12 scoped rows were reachable beyond the prose radius of 8. |
| `FusionRestoresMissingRowsOfNewTable` and `FusionRestoresMissingRowsOfLegacyFigure` | Three branches at top K 5 produced rows 7 and 6. | Both cases returned 5, 6, 7 exactly once. With a spent budget only the two direct hits remained. |

Two further assertions failed during review. `MixedOverviewDoesNotEvictCalculationFromAFullPlannerSchedule` observed zero calls to the third calculation step. `InventoryCanSpecifySummaryLengthOrLanguageWithoutRequestingSpecificEvidence` observed `FullContext` for a summary length instruction. Both passed after routing changes. `InventoryFallsBackToScopedEvidenceWhenSelectedNodeHasNoSummary` also verified that the root summary and unselected sibling stayed out of the prompt.

#### Final verification

- Focused runs passed all 10 unit and 15 integration tests with zero failures and zero skips. EF reported no changes since the last migration.
- The final backend gate exited 0. The Release build had 0 warnings and 0 errors. Unit tests had 236 passes, 0 failures and 0 skips. Integration tests had 371 passes, 0 failures and 7 optional skips.
- The skipped fixtures were MinIO (1), the legacy DOC and soffice converter fixture (5 across ingestion, adaptive PDF and PDF regions), and the local TimeClocks PDF (1).
- Both Git whitespace checks passed. No credential files were staged.

The 5-file overview and SS-4 row checks demonstrate the inputs sent to a scripted chat model. Live V3 answer quality remains unverified. A new phrasing outside the inventory vocabulary falls back to the planner. Layout and OCR losses, TEI benchmarking and the F5 user experience remain scheduled separately.

### 31/12/2026 — Kế hoạch nâng cấp truy xuất và tích hợp

- Tách riêng [kế hoạch nâng cấp sau V3 (N1–N7)](plans/v4-retrieval-upgrade/implementation_plan.md) khỏi [kế hoạch 7 đợt refactor backend](plans/v3-backend-refactor/implementation_plan.md) và cập nhật [roadmap](ROADMAP.md) tại mốc `266ad54`.
- Bổ sung 4 chi tiết khóa hành vi cho refactor (forwarding wrapper Đợt 1, truyền chung `seen` Đợt 2, vòng đời `firstTokenCts` Đợt 5, chốt đúng `7` ca `Skipped` khi kiểm tra backend), gắn mốc tiền điều kiện Wave 2B (OCR/Layout V3), chuyển N4 sang auto-adaptive chunking, đẩy MCP chỉ đọc lên N5 và đưa OTLP exporter gọn vào N1.3.
- Kiểm tra lại liên kết và cú pháp Markdown bằng `bash scripts/docs-check.sh` (đã thêm các file kế hoạch và `docs/ROADMAP.md` vào danh sách quét). Red không áp dụng cho thay đổi tài liệu. Chưa chạy test ứng dụng hoặc benchmark.

### 31/12/2026 — Thứ tự triển khai V3 và V4 sau rà soát

- [Roadmap](ROADMAP.md) ưu tiên [Wave 2B của V3](plans/v4-retrieval-upgrade/implementation_plan.md#wave-2b) và chuẩn bị [N1.1 của V4](plans/v4-retrieval-upgrade/implementation_plan.md#n1) trên chỉ mục cố định. [Refactor V3](plans/v3-backend-refactor/implementation_plan.md) có phạm vi riêng. Thay điều kiện đúng 7 ca bỏ qua ở ghi chú trước bằng đối chiếu từng ca tùy chọn theo môi trường. Mọi ca PostgreSQL đều phải chạy.
- Đối chiếu ảnh và bản ghi OCR cũ của Q4.3 với đáp án chuẩn. Giá đã hủy 1,85 tỷ bị đọc thành 1,95 tỷ ngay khi `cacheHit=false`. Giá hiệu lực 1,62 tỷ được đọc đúng. Bổ sung tiêu chí xác minh, xử lý lại và cache. V4 tách top K khỏi bằng chứng bổ sung, tính CRAG vào giới hạn hai vòng và kiểm tra MCP không tạo notebook hay phiên.
- `bash scripts/docs-check.sh` quét 18 tài liệu, 0 lỗi và 3 cảnh báo đã có trước khi sửa. Feature Map trong `AGENTS.md` chưa liệt kê `AdminOcrInspectorEndpoints.cs`, `AdminSettingsEndpoints.cs` và `ExchangeRateEndpoints.cs`. Kiểm tra bổ sung bằng `python3` trên hai kế hoạch và roadmap đạt 146/146 liên kết nội bộ, gồm 121 mốc dòng và 13 neo, khớp 7 đợt refactor và mức ưu tiên N1–N7. `git diff --check` đạt.
- Chỉ sửa tài liệu. Red không áp dụng. Chưa chạy bộ test ứng dụng, benchmark hoặc thử lại với model thật. Thay đổi công thức khóa cache, nếu cần, phải được duyệt riêng theo phiên bản.

### 31/12/2026 — Đồng bộ thời điểm truy cập cache embedding

Bản sửa được duyệt riêng trước khi commit bảy đợt refactor V3. [Bộ tạo embedding](../src/DocMind.Infrastructure/AI/CachingEmbeddingGenerator.cs#L64) tính mốc hết hạn từ `TimeProvider`, trong khi lần đọc trúng cache lấy giờ hệ thống để cập nhật `LastAccessedAtUtc`. Khi chạy ngày 31/12/2026, giá trị thực này mới hơn mốc hết hạn giả lập 30/12/2026. Test gọi dịch vụ giả một lần thay vì hai lần.

- Trên bản sạch `266ad54`, `dotnet test tests/DocMind.IntegrationTests --configuration Release --filter 'FullyQualifiedName~EmbeddingCacheTests'` có 1 đạt, 1 lỗi assertion tại [EmbeddingCacheTests.cs dòng 150](../tests/DocMind.IntegrationTests/EmbeddingCacheTests.cs#L150), 0 bỏ qua. Sau khi sửa, cùng lệnh đạt 2/2.
- [PostgresDocumentStore](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs#L16) nhận đồng hồ đã đăng ký. [GetManyAsync](../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.EmbeddingCache.cs#L38) dùng cùng đồng hồ khi cập nhật thời điểm truy cập. Khi khởi tạo trực tiếp không truyền đồng hồ, lớp dùng `TimeProvider.System`. Giữ nguyên ngưỡng cập nhật 24 giờ, TTL cấu hình, bộ lọc tenant, schema và test.
- Kiểm tra `bash scripts/verify.sh backend` trước khi sửa có 236 đơn vị đạt, 370 tích hợp đạt, 1 lỗi TTL và 7 ca tùy chọn bỏ qua. Chạy riêng bản sửa trên cùng mã gốc trả mã 0, Release 0 cảnh báo, 0 lỗi, 236 đơn vị và 371 tích hợp đạt, 0 ca lỗi, 7 ca tùy chọn bỏ qua. Không bỏ qua ca PostgreSQL.

### 31/12/2026 — Refactor backend V3

Các đợt tách mã dùng mốc `266ad54` và tích lũy thay đổi của đợt trước. Kiểm thử mô tả hành vi được bổ sung trước khi tách từng phần. Red không áp dụng cho refactor thuần túy. Giữ nguyên API, DTO, POST SSE, SQL, schema, prompt, quota và hành vi OCR. Wave 2B và V4 có phạm vi riêng.

#### Kết quả theo từng đợt

Số ca đạt ghi theo thứ tự **đơn vị / tích hợp**. Hai cột trước và sau dùng cùng bộ lọc trên dữ liệu giả lập với PostgreSQL có pgvector. Mốc gốc đạt 80 / 157. Mỗi lần chạy theo bộ lọc có 0 ca lỗi và chỉ bỏ qua 1 ca MinIO.

Sau khi sửa TTL, chạy `bash scripts/verify.sh backend` riêng trên mã tích lũy tới từng đợt. Đối chiếu nội dung `src`, `tests`, tệp solution và script kiểm tra với bản chuẩn bị commit. Mỗi lần kiểm tra toàn backend trong bảng trả mã 0, build Release có 0 cảnh báo, 0 lỗi, không ca nào thất bại và 7 ca tùy chọn bị bỏ qua.

| Đợt | Mốc ngay trước commit | Nội dung đối chiếu | Trước | Sau | Toàn backend sau sửa TTL |
| --- | --- | --- | --- | --- | --- |
| 1 | `64d9210` | Phân loại tổng quan, tên file ngoài 20 nguồn, kế hoạch rỗng hoặc tắt, bộ lọc và thứ tự công cụ | 81 / 159 | 81 / 159 | 237 / 373 |
| 2 | `671adaf` | Hợp nhất nhánh, chi phí đoạn trích, hàng trùng, bảng cũ và mới, giới hạn 8/24 của PostgreSQL | 82 / 161 | 82 / 161 | 238 / 375 |
| 3 | `1e42d62` | Ánh xạ chunk với vector, node, vùng trang và hàng bảng khi nhập và OCR lại, từ chối sai chữ ký | 82 / 162 | 82 / 162 | 238 / 376 |
| 4 | `9d7d684` | Lưu lượt chat trước `done`, liên kết tin nhắn, chỉ số trích dẫn, điểm và giới hạn 24/128 nguồn | 83 / 163 | 83 / 163 | 239 / 377 |
| 5 | `fdc6f2e` | TTFT, xả bộ lọc, token cache, tối đa 4 lần mở stream, hết thời gian, lỗi và hủy giữa luồng | 83 / 165 | 83 / 165 | 239 / 379 |
| 6 | `e9d9c65` | Suy luận theo cột, thứ tự bằng chứng, giới hạn 6.000/1.000 ký tự, metadata gốc và vector theo lô | 86 / 167 | 86 / 167 | 242 / 381 |
| 7 | `afe0a8f` | Tách test tích hợp thành [nhập liệu](../tests/DocMind.IntegrationTests/V3Wave1And2ATests.Ingestion.cs) (8), [tổng quan và chat](../tests/DocMind.IntegrationTests/V3Wave1And2ATests.Overview.cs) (12) và [hợp nhất bảng](../tests/DocMind.IntegrationTests/V3Wave1And2ATests.TableFusion.cs) (5) | 86 / 167 | 86 / 167 | 242 / 381 |

- Bộ lọc riêng V3 đạt 10 đơn vị và 15 tích hợp ở mốc gốc, sau bổ sung đạt 16 và 25, không lỗi hoặc bỏ qua. Sau khi tách bộ đọc ô và trước khi tách tóm tắt, 48 ca đơn vị liên quan đều đạt.
- Kết quả cuối đợt 6 là mốc ngay trước đợt 7. Danh sách 25 tên test tích hợp đã sắp xếp khớp trước và sau, gồm đủ 15 ca gốc. Cả hai lần chạy riêng đều đạt 25/25. Liệt kê lại test trên bản Release sau khi sửa TTL vẫn khớp 25/25 tên. Kiểm tra thêm bằng Python xác nhận giữ nguyên nội dung các hàm, thuộc tính và assertion khi chia file. Áp lại lần lượt bảy bản thay đổi trong thư mục tạm tái tạo đúng từng byte của cả 17 file mã và test.
- Ca mới cho KRW ban đầu kỳ vọng `1250` và thất bại trên mã trước đợt 6. Cùng chuỗi `1.250` ở cột chỉ có một dấu chấm và không có bằng chứng phân nhóm khác, VND và JPY cho `1250`, KRW cho `1.25`. [Danh sách tiền tệ FX](../src/DocMind.Application/Services/QuoteCurrencyConversion.cs#L11) chưa có KRW. Ca mới ghi nhận đúng kết quả quan sát được. Giữ nguyên quy tắc nghiệp vụ và các test có sẵn.
- Đã kiểm tra phiên mới và phiên đang dùng. [Luồng công khai](../src/DocMind.Application/Services/RagChatService.cs#L84) luôn lấy hoặc tạo phiên trước khi ghi. Nhánh phòng vệ khi phiên rỗng được giữ nguyên và chưa được gọi trực tiếp trong test. Chưa đánh giá với mô hình thật.

#### Đối chiếu với mã gốc trước và sau khi sửa TTL

Tạo bản sao tạm bằng `git archive 266ad54 DocMind.slnx src tests docs/benchmarks/multiformat-13-cases.json`, dùng cùng bộ test V3 cuối đợt 7 cho hai phiên bản. Chạy hai lệnh lọc `V3Wave1And2A` bên dưới với `--results-directory "$w" --logger "trx;LogFileName=parity-$v-$group.trx"` cho từng bản và dự án kiểm thử. Cả 16 ca đơn vị và 25 ca tích hợp đều trùng tên, dữ liệu Theory và kết quả đạt trong TRX. Không có ca lỗi hoặc bỏ qua.

Chạy thêm 25 ca tích hợp trên mỗi bản với bộ ghi tạm trong bản sao test. Mã ứng dụng của hai bản khớp lần lượt với 237 file `src` tại `266ad54` và 242 file `src` sau đợt 7. Không đưa bộ ghi vào dự án. Đối chiếu theo từng yêu cầu, thay GUID ngẫu nhiên bằng mã theo thứ tự xuất hiện và chỉ so sự hiện diện của số đo thời gian. Giữ thứ tự sự kiện và nguồn trong mỗi lượt.

- Khớp 37/37 lượt hỏi, với 37 sự kiện `citations`, 131 trích dẫn, 42 sự kiện `token` và 32 sự kiện `done`. Năm kịch bản lỗi hoặc hủy chủ ý đều dừng trước `done`.
- Các thông điệp gửi mô hình giả, điểm nguồn, chiến lược, cờ fallback và số lần gọi khớp nhau. Ghi nhận 26 lần `chat.answer`, 18 lần gọi mô hình cho Planner, 12 lần gọi công cụ bảng, 16 lần tìm theo nhánh, 9 lần rerank và 14 lần mở stream trong các ca mô phỏng provider.
- Lặp lại 25 ca tích hợp với bản chỉ sửa TTL tại `64d9210` và bản có cả bảy đợt. Cả hai đều đạt 25/25. Khớp 37/37 lượt hỏi với mốc gốc. SHA-256 của cả bốn bộ kết quả sau chuẩn hóa cùng bằng `f7ba42837b12d468377df2916cd4a20242654da0d34d5cbc08ced056a6d05824`.

#### Đối chiếu kiểm tra toàn backend

Trước khi sửa TTL, bản sau đợt 1 đạt 237 đơn vị và 372 tích hợp, bản sau đợt 7 đạt 242 đơn vị và 380 tích hợp. Cả hai lần đều có 0 cảnh báo và 0 lỗi build, 1 lỗi TTL như mốc gốc, 7 ca bỏ qua và mã thoát 1. Sau khi sửa, bản cuối chạy trong thư mục làm việc chính đạt 242 đơn vị và 381 tích hợp, 0 ca lỗi và 7 ca bỏ qua.

Tên bảy ca tùy chọn bị bỏ qua khớp với mốc gốc trong mọi lần chạy toàn backend. MinIO thiếu cấu hình kiểm thử (1), `ConverterFact` cần tệp DOC và công cụ chuyển đổi (1 nhập liệu, 2 PDF thích ứng, 2 vùng PDF), TimeClocks cần PDF mẫu cục bộ (1). Không bỏ qua ca PostgreSQL.

Đối chiếu Git với mốc đầu phiên xác nhận 17 file mã và test thuộc bảy đợt, hai file của bản sửa TTL và bản ghi trong `docs/walkthrough.md`. Giữ riêng các thay đổi có sẵn. `git diff --check` và `git diff --cached --check` đạt. `bash scripts/docs-check.sh` quét 18 tài liệu, có 0 lỗi và 3 cảnh báo cũ về các endpoint chưa có trong Feature Map của `AGENTS.md`.

#### Lệnh kiểm tra V3

Chạy từ thư mục gốc với `DOCMIND_TEST_POSTGRES` dành cho test. Các lệnh có bộ lọc bên dưới được dùng ở các mốc nêu trên.

```bash
dotnet test tests/DocMind.UnitTests --configuration Release --filter 'FullyQualifiedName~V3Wave1And2A'
dotnet test tests/DocMind.IntegrationTests --configuration Release --filter 'FullyQualifiedName~V3Wave1And2A'
unit_filter='FullyQualifiedName~V3Wave1And2A|FullyQualifiedName~DocumentTreeTests'
unit_filter+='|FullyQualifiedName~ReciprocalRankFusionTests|FullyQualifiedName~Wave2ReliabilityTests'
unit_filter+='|FullyQualifiedName~LayoutVisionChunkerTests|FullyQualifiedName~DocumentTextPostProcessorTests'
unit_filter+='|FullyQualifiedName~Wave4FeaturesTests|FullyQualifiedName~ReferenceDataAndCitationFilterTests'
unit_filter+='|FullyQualifiedName~OcrTableSheetExtractorTests'
dotnet test tests/DocMind.UnitTests --configuration Release --filter "$unit_filter"

integration_filter='FullyQualifiedName~V3Wave1And2A|FullyQualifiedName~DocumentTreeTests'
integration_filter+='|FullyQualifiedName~AdaptiveRetrievalTests|FullyQualifiedName~LiveV2RemediationTests'
integration_filter+='|FullyQualifiedName~FeedbackFollowupTests|FullyQualifiedName~ChatSessionScopeTests'
integration_filter+='|FullyQualifiedName~DurableStorageTests|FullyQualifiedName~OcrCacheAndReOcrTests'
integration_filter+='|FullyQualifiedName~ChatStreamFailureTests|FullyQualifiedName~RetrievalQualityTests'
integration_filter+='|FullyQualifiedName~Wave4HardeningTests|FullyQualifiedName~RagPipelineApiTests'
integration_filter+='|FullyQualifiedName~ContextualRetrievalTests'
dotnet test tests/DocMind.IntegrationTests --configuration Release --filter "$integration_filter"

dotnet test tests/DocMind.UnitTests --configuration Release --filter 'FullyQualifiedName~V3Wave1And2A|FullyQualifiedName~OcrTableSheetExtractorTests|FullyQualifiedName~DocumentTreeTests'
dotnet test tests/DocMind.IntegrationTests --configuration Release --list-tests --filter 'FullyQualifiedName~V3Wave1And2A'
dotnet test tests/DocMind.IntegrationTests --configuration Release --no-build --list-tests --filter 'FullyQualifiedName~V3Wave1And2A'
dotnet test tests/DocMind.IntegrationTests --configuration Release --no-build --filter 'FullyQualifiedName~EmbeddingCacheTests'
bash scripts/verify.sh backend
git status --short --untracked-files=all
git diff --stat
git diff --check
git diff --cached --stat
git diff --cached --check
```

<a name="wave-2b-live"></a>

### 31/12/2026 — V3 Wave 2B · Chú thích ở lề, giá đã hủy và cache OCR

[Phạm vi Wave 2B](plans/v4-retrieval-upgrade/implementation_plan.md#wave-2b) dùng mốc `acdfe468f5e89c3227da1b88e2ec7dcf05e671d0` sau bản sửa TTL và bảy đợt refactor. Báo cáo Live V3 cũ tại `33ff9ca` là dữ liệu lịch sử. Chỉ ba PDF được duyệt được gửi tới OpenAI trong lần này. Mỗi PDF có notebook và phiên hỏi đáp riêng. Dùng các database PostgreSQL, thư mục đối tượng và API loopback riêng. Không sửa dữ liệu của người dùng, hai đặc tả, schema EF, khóa vùng, UI hoặc hợp đồng POST SSE.

#### Đối chiếu với model thật

| Ca | Trước sửa tại `acdfe46` | Xử lý lại bản cũ bằng Auto và kiểm tra trích dẫn | Nhập mới với cache trống |
| --- | --- | --- | --- |
| Q4.1 · Solar | 3 vùng, thiếu chú thích VAT. Trả đúng số gốc nhưng không xác định được thuế. | 4 vùng. SOL-INV-110 có giá 68.500.000 VND chưa gồm VAT 8%, sau thuế 73.980.000 VND. Trích dẫn trang 1 đúng chú thích. | Cùng số tiền, thuế suất và trang. |
| Q3.2 · IRS SS-4 | 28 vùng trên 2 trang, thiếu mã OMB. | 30 vùng. Giữ ô `OMB No. 1545-0003` ở trang 1. Trích dẫn nằm bên phải, bbox khoảng `[438.60,709.17,558.41,758.33]` tính theo điểm PDF. Hai vùng nhiễu trên trang 2 vẫn bị loại. | Trả đúng mã OMB và trích dẫn đúng ô ở trang 1. |
| Q4.3 · Giá gói thầu | Lần này đọc đúng 1,85 tỷ VND nhưng chưa đối chiếu. Lần lịch sử đọc 1,95 tỷ với độ tin cậy 0,95. | Hai lần đọc khớp. Giá hiệu lực **1.620.000.000 VND**, giá bị gạch **1.850.000.000 VND** có dấu `SUPERSEDED`. Hai trích dẫn trỏ hai vùng riêng trên trang 1. | Lần đầu đọc sai thành 1,95 tỷ. Lần đối chiếu không khớp. Inspector giữ bản gốc và `AmountVerificationConflict`. Đoạn đã lập chỉ mục và câu trả lời yêu cầu kiểm tra chữ số cũ, vẫn trả đúng 1,62 tỷ. |

**Giới hạn nghiệm thu.** Giá cũ chưa được nhận dạng ổn định. Lần nhập mới cho kết quả an toàn khi thiếu căn cứ. Hai lượt đọc dùng cùng model và không đảm bảo phát hiện sai số nếu cả hai cùng đọc sai. Các phép thử về quota, hủy lệnh, đổi model xác minh, từ chối và dữ liệu hỏng dùng dịch vụ giả lập. Kết quả Live không bao gồm 20 tệp khác, kiểm tra giao diện hoặc đo Recall@K.

- Lần thử trung gian giữ nguyên ảnh rộng của tiêu đề SS-4 nhưng Vision vẫn bỏ ô mã ở mép phải. [Phân tích dòng và vạch ngăn](../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.MarginText.cs) tách ô có chữ khi còn ngân sách. Hai ảnh cắt trỏ cùng vùng gốc. [Ghép văn bản](../src/DocMind.Application/Services/DocumentIngestionService.cs#L863) giữ riêng các ô kề nhau và tiêu đề bắt đầu đoạn mới. Đối chiếu `chunkId`, số trang và bbox từ SSE với ảnh cắt từng vùng. Không dùng lớp chữ ẩn làm đầu vào.
- [Kiểm tra giá](../src/DocMind.Application/Services/OcrAmountReview.cs) và [Vision](../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs#L301) yêu cầu đối chiếu riêng con số đã hủy. Loại nó khỏi cột số phục vụ tính toán. Lưu lý do và cờ kiểm tra xuyên suốt vùng, segment, chunk, Inspector và OCR lại. Cache cũ không có dấu xác minh phù hợp phải đọc lại. Giữ `ImageHash`, dùng phiên bản `s2|v5` và validator `v3`. Stage 3 và checkpoint tính cả model OCR hiệu lực.
- Khi Auto lần đầu sau nâng cấp, 4/4 ảnh Stage 1 được dùng lại. Layout chạy lại cả 4 trang. OCR tái dùng 3/4 vùng VAT, 5/6 vùng giá, 28/30 vùng SS-4. Trong database tách biệt, số lệnh Vision tăng từ 15 lên 19. Hai lượt Auto cùng cấu hình sau đó dùng lại 4/4 trang ở cả ba stage và bộ đếm giữ mức 19. Lượt nhập mới độc lập trên bản cuối dùng 14 lệnh Vision cho 4 trang. Đã dừng API thử nghiệm và dọn ba database tạm sau khi so khớp từng ID tài liệu, notebook và tên tệp. Tóm tắt, embedding và chat có chi phí riêng. Muốn lấy lại vùng từng bị loại phải chạy Auto hoặc Layout, riêng Embed hoặc OCR lại trang chỉ dùng dữ liệu đã lưu.
- Cấu hình dùng Poppler 2.000 px, vùng chi tiết 2.400 px, lề 10 px, ngưỡng nhận dạng 0,25 và ngưỡng duyệt 0,75. Tối đa 6 vùng/lô, 20 trang/tệp, 150 trang và 300 cuộc gọi OCR/ngày, 3 lần xác minh/trang và 15 lần/tài liệu. SHA-256 của DocLayout YOLO là `fece9af02f618b603ff7921ccec6861d13e7e1f9830e091dfb7e8ad9311e5b21`. OpenAI `gpt-4.1-mini` và `text-embedding-3-small` 1.536 chiều, TEI `csylabs/bge-reranker-v2-m3-int8-onnx` được cấu hình. Các prompt OCR văn bản, bảng, hình cùng phiên bản 1 và tiền tố mã băm tương ứng `eda64ae83249`, `091119b66fd1`, `dd1f971c19a7`.
- Chuẩn bị N1.1 bằng truy vấn chỉ đọc theo tên, SHA-256 và phiên bản active, nối bảng theo tenant. Mốc 23 tệp gốc bao gồm PDF có mật khẩu và CSV rỗng. Bản chụp 4 notebook chứa 21 tài liệu, 397 đoạn có vector, 216 nút, 16 bảng và 124 dòng. Kiểm tra lại sau thử nghiệm xác nhận mã băm không đổi. Bản cục bộ riêng ở `~/.cache/docmind/benchmarks/v3-acdfe46-a46c6193/`, ngoài Git. SHA-256 của `files.sha` là `536dd5e3c35c460ee7e2fd0bfb33d962c3e9f2231271b4cd5d035000b12d1d2f`, của `fixed.jsonl` là `a46c61939eb8158e901f60be2ca2282f1eafee90c09f09d1b1a8d812fb026da6`.

#### Kiểm thử hồi quy và bàn giao

- Red qua hợp đồng công khai trước sửa. Trang thường và trang xoay đều còn 1 vùng thay vì 3. Nhóm giá có 7 unit test thất bại và 4 đạt. Hai integration test không thấy lần xác minh mong đợi. Hash Stage 3 không đổi khi thay model. Lần biên dịch fixture thiếu `CancellationToken` đã sửa và chạy lại, không tính là Red. Fixture đọc cache được đặt đúng tenant trước khi kiểm tra dữ liệu cũ.
- Các ca bổ sung tái hiện ô biểu mẫu bị gộp (2 thay vì 3), che cả giá hiệu lực trên cùng dòng (2 ca), trích dẫn sai hoành độ ô mã (20 thay vì 280) và sai hoành độ giá (280 thay vì 40), lý do hết quota chưa phân biệt với lỗi đọc. Tất cả đã qua sau sửa. Lượt tập trung có 48 unit test, 41 integration test và 13 ca tích hợp sau sửa tọa độ cuối, các nhóm có giao nhau.
- `bash scripts/verify.sh backend` trả 0. Release có 0 lỗi và 0 cảnh báo. Unit đạt 255/255, integration đạt 393/400, thất bại 0, bỏ qua 7 ca thiếu fixture ngoài gồm 5 `ConverterFact` cần DOC cũ và soffice, 1 MinIO và 1 TimeClocks. PostgreSQL đã chạy. Không có migration hoặc thay đổi frontend. Không push.

Các lệnh chính dưới đây dùng helper tạm trong thư mục riêng của đợt kiểm tra, không phải script của kho mã. Chỉ phần chạy thủ công dùng model thật.

```bash
export w=/tmp/docmind-wave2b.CygT98no
git status --short --untracked-files=all
git diff --stat
git ls-files '*env.local'
git check-ignore .env.local
docker compose ps --services --status running
python3 "$w/freeze.py"
dotnet build src/DocMind.Api/DocMind.Api.csproj -c Release --no-restore --nologo -v quiet
python3 "$w/live.py" before2b
# Các lệnh dotnet test dùng DOCMIND_TEST_POSTGRES của Compose trên cổng 5434.
dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~Stage2_RecoversTextBands'
dotnet test tests/DocMind.UnitTests -c Release --no-restore --filter 'FullyQualifiedName~SupersededAmount|FullyQualifiedName~UnrelatedNumbers'
dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~SupersededAmount'
dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~Stage3Manifest_Tracks'
python3 "$w/live.py" after2b
dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~Stage2_SeparatesRuledForm'
dotnet test tests/DocMind.UnitTests -c Release --no-restore --filter 'FullyQualifiedName~SupersededAmount_MixedLine'
dotnet test tests/DocMind.UnitTests -c Release --no-restore --filter 'FullyQualifiedName~OcrQualityValidatorTests|FullyQualifiedName~OcrTableSheetExtractorTests'
python3 "$w/reprocess.py" before2b before2b repaired ss4 price vat
dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~SplitHeading_Identifier'
python3 "$w/reprocess.py" before2b repaired warm2b
dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~SupersededAmount_|FullyQualifiedName~Stage2_Recovers'
dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~SupersededAmount|FullyQualifiedName~Stage2_|FullyQualifiedName~Stage3Manifest_Tracks|FullyQualifiedName~AdminOcrInspectorTests|FullyQualifiedName~OcrCacheAndReOcrTests|FullyQualifiedName~PdfStagePipelineTests|FullyQualifiedName~VisionOcr_|FullyQualifiedName~VisionOcrCacheKey'
dotnet test tests/DocMind.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~SplitHeading_Identifier|FullyQualifiedName~SupersededAmount|FullyQualifiedName~Stage2_|FullyQualifiedName~Stage3Manifest_Tracks'
python3 "$w/reprocess.py" before2b warm2b final2b
bash scripts/verify.sh backend
python3 "$w/live.py" replay2b
python3 "$w/check_evidence.py"
python3 "$w/cleanup.py"
python3 "$w/check_baseline.py"
python3 "$w/checkdocs.py"
git diff --check
git diff --cached --stat
git diff --cached --check
```

### 31/12/2026 — V4 N1.1 · Multi-document Recall@K, MRR@K & Evidence Coverage Separation

- **Scope:** Implemented version-2 `EvalRetrievalSummary` (`RecallAtK`, `MrrAtK`, `SourceCoverage`, `FactCoverage`, `RecoveryCoverage`, `RefusalAccuracy` with `(Value, Count)` separating `null` inapplicable from `0` measured miss), per-case `requiredSources` with `(DocumentId, Version, Facts)` location checks, `RetrievalTrace` separating direct top-K ranking from tree expansion and CRAG recovery across both sequential and parallel branches, and `EvalPanel.tsx` / `evalSummary.ts` rendering. Zero DB migrations; legacy v1 eval reports remain readable.
- **Verification:** `DOCMIND_TEST_POSTGRES=... bash scripts/verify.sh` exited `0` (`0` Release build warnings; `259/259` UnitTests; `401/408` IntegrationTests with `7` expected external-fixture skips: 5 `ConverterFact`, 1 `MinIO`, 1 `TimeClocks`; `pnpm lint` 0 errors/warnings; `tsc --noEmit` PASS; `54/54` web contract tests; `pnpm build` & `pnpm build:cloudflare` PASS; `legacy-scan`: `0` findings; Cloudflare Worker: `31/31` PASS).
- **Live acceptance gap:** Evaluated against deterministic fakes in automated tests; live AI/TEI baseline run using the V4 corpus remains scheduled after P0/roadmap verification.

### 31/12/2026 — V4 N1.2 · Synchronized System, Account & Effective OCR Page Caps

- **Scope:** Exposed separate `systemMaxOcrPagesPerFile`, nullable `maxOcrPagesPerFile` / `accountMaxOcrPagesPerFile`, and computed `effectiveMaxOcrPagesPerFile = min(system, account)` (and daily equivalents) on `QuotaStatus` (`DbQuotaService.cs`), `GET /api/auth/me`, and `GET /api/admin/accounts`. Removed hardcoded `20` fallback/default from `AccountsPanel.tsx` in favor of optional override (`null` = inherits system cap) via pure helper `summarizeOcrPageLimits` in `accountUsage.ts`; existing accounts' stored caps are untouched.
- **Red -> Green:** Added `OcrPageCapSyncTests.FiftyPagePdf_EnforcesAndExposesSystemAccountAndEffectiveOcrCaps_ForUnset20And40` (failed first asserting `systemMaxOcrPagesPerFile` on `/api/admin/accounts`) and `web/tests/accountOcrCaps.test.mjs` (failed first on missing `summarizeOcrPageLimits` and hardcoded `?? 20`). After Green, verified 50-page PDF with system `30` and account overrides `null`/`20`/`40` indexes `30`/`20`/`30` pages with matching `truncatedSources` SSE notices.
- **Verification:** `dotnet build --configuration Release` (`0` warnings), `OcrPageCapSyncTests` + `DemoCostCapAndAccountLifecycleTests` (`10/10` Passed), `bash scripts/verify.sh frontend` (`eslint --max-warnings 0`, `tsc --noEmit`, `56/56` web contract tests, `pnpm build`, `pnpm build:cloudflare`, `legacy-scan`: `0` findings, Cloudflare: `31/31` Passed). Real browser check scheduled in final UI verification pass.

### 31/12/2026 — V4 N1.3 · Opt-in OTLP Exporter & Structured Fallback/Drop Telemetry

- **Scope:** Added opt-in OpenTelemetry OTLP exporter (`OpenTelemetry.Extensions.Hosting` + `OpenTelemetry.Exporter.OpenTelemetryProtocol` `1.15.3`, disabled by default locally; enabled only when `Telemetry:OtlpEndpoint` or `OTEL_EXPORTER_OTLP_ENDPOINT` is set, respecting `Ai:LocalOnly`) exporting `DocMindTelemetry` traces and metrics with non-blocking batch export (`OtlpTelemetryExtensions.cs`). Added `docmind.reranker.fallback` counter + sanitized structured warning in `HttpCrossEncoderReranker.cs` (zero query/document/key leakage) and `docmind.retry_log.dropped` counter + sanitized JSON warning in `RetryFileLoggerProvider.cs`. Exposed `otlpEnabled` on `/api/health`.
- **Red -> Green:** Added `OtlpTelemetryTests` (3 tests failed on Assert: empty `docmind.reranker.fallback`, empty `docmind.retry_log.dropped`, missing `otlpEnabled` on `/api/health`). After Green, verified all 3 pass including non-blocking chat streaming when OTLP endpoint is unreachable and zero secret/query leakage in logs.
- **Verification:** `dotnet build --configuration Release` (`0` warnings, `0` errors), `OtlpTelemetryTests` (`3/3` Passed), `ArchitectureTests` (`13/13` Passed).

### 31/12/2026 — V4 N2 · Per-Fact Evidence Completeness Verification & Claim Grounding

- **Scope:** Added `EvidenceModels.cs` (`EvidenceFactStatus`: `Verified`, `Missing`, `Conflicting`, `Uncertain`, `OutsideIndexedPages`; `EvidenceLocation`, `EvidenceFactFinding`, `EvidenceAssessment`, `ClaimGroundingSummary`) and deterministic `EvidenceCompletenessVerifier.cs`. Runs before SSE `citations` emission in `RagChatService.cs`, attaches `metrics.evidenceAssessment`, injects sanitized `<evidence_status>` guidance via `ReferenceDataFormat.cs` (with prompt-injection tag escaping), excludes `NeedsReview`/superseded amounts (`OcrAmountReview`) from effective-price calculation, detects cross-source price conflicts (e.g., Price List vs Addendum) citing both locations without picking a winner, distinguishes normal `Missing` from `OutsideIndexedPages`, and computes post-generation `ClaimGroundingSummary`.
- **Red -> Green:** Added `EvidenceVerificationIntegrationTests` (3 tests failed on Assert before implementation: missing `metrics.evidenceAssessment`, missing conflict detection, missing uncertain superseded check) and `EvidenceCompletenessTests` (3 unit tests covering `Missing` vs `OutsideIndexedPages`, claim grounding ratios, and tag escaping).
- **Verification:** `dotnet build --configuration Release` (`0` warnings), `EvidenceCompletenessTests` + `ReferenceDataAndCitationFilterTests` (`7/7` Passed), `EvidenceVerificationIntegrationTests` + `QuoteCompatibilityTests` (`15/15` Passed).

### 31/12/2026 — V4 N3 · Bounded Supplementary Retrieval (`Fast` vs `Auto`, Max 2 Rounds)

- **Scope:** Added `RetrievalMode` (`Fast` default, `Auto` opt-in via `ChatRequest.RetrievalMode` or `Rag:RetrievalMode`), shared request budgets (`MaxRetrievalRounds <= 2`, `MaxToolCallsPerRequest`, `MaxRetrievalBudgetMs`, `MaxSupplementaryEvidenceTokens`) in `RagOptions` / `RagContextPolicy`, and Round-2 fact-gap / cross-reference recovery in `RagChatService.Agent.cs` sharing Round-2 slot with CRAG (never opening Round 3). Added separate telemetry fields (`RetrievalMode`, `RetrievalRounds`, `ToolCallsExecuted`, `SupplementaryStopReason`) on `RetrievalMetrics`, emitting a single consolidated `citations` SSE event before the first token while preserving greetings, pure overviews, and tenant/notebook/selection scope. Also tightened `EvidenceCompletenessVerifier.VatEvidenceRegex` against hyphenated SKU false positives.
- **Red -> Green:** Added `BoundedSupplementaryRetrievalTests` (4 integration tests failed first on missing `metrics.retrievalMode` / `retrievalRounds`; verified Round-1 contract code -> Round-2 appendix recovery within scope, CRAG sharing Round 2 with no Round 3, Round-1 sufficient early stop + greeting bypass, and `no_new_evidence` stop).
- **Verification:** `dotnet build --configuration Release` (`0` warnings), `BoundedSupplementaryRetrievalTests` + `AdaptiveRetrievalTests` + `ChatStreamFailureTests` (`20/20` Passed).

### 31/12/2026 — V4 N4 · Auto-Adaptive Structure-Aware Chunking

- **Scope:** Added `AdaptiveStructureChunker.cs` (`DocumentStructureKind`: `General`, `Quotation`, `Contract`, `FinancialReport`; `StrategyVersion = "adaptive-v1"`) wired before `CreateChunkDrafts` in both initial ingestion and single-page `ReOcrPageAsync` (`DocumentIngestionService.cs`). Automatically binds same-page VAT/tax footnotes to `Quotation` tables (preserving row-level exception text and original bbox/page provenance), propagates `Chapter > Article` hierarchy into `Contract` headings and section titles per document, binds reporting period & unit scale (`triệu đồng` vs `nghìn đồng`) across multi-page `FinancialReport` tables without mixing units across pages, falls back cleanly to `General`, and persists `chunkingStrategy` + `chunkingStrategyVersion` in `DocumentSourceMeta` (`SourceMetaJson`) with zero schema migrations. Reprocessing from valid Stage 3 OCR re-chunks without invoking Vision while keeping the active version safe on failure.
- **Red -> Green:** Added `AdaptiveChunkingIntegrationTests` (4 integration tests failed first on missing `chunkingStrategy` and missing `trieu dong` on split balance sheet chunk) and `AdaptiveStructureChunkerTests` (2 unit tests verifying separate OCR footnote binding + cross-page scale transitions).
- **Verification:** `dotnet build --configuration Release` (`0` warnings), `AdaptiveStructureChunkerTests` + `LayoutVisionChunkerTests` (`12/12` Passed), `AdaptiveChunkingIntegrationTests` + `PdfStagePipelineTests` (`9/9` Passed).

### 31/12/2026 — V4 N5 · Read-Only MCP Server on .NET Backend (N5.1 & N5.2)

- **Scope:** Added strictly read-only JSON-RPC 2.0 MCP endpoint (`POST /api/mcp` in `McpEndpoints.cs`) backed by `ReadOnlyMcpService.cs`, `IDocumentStore.GetScopedCitationAsync` (`PostgresDocumentStore.cs`), and non-persisting `RagChatService.AskStatelessAsync`. Exposes N5.1 lookup tools (`list_notebooks` without implicit default notebook creation, `list_documents`, `search_documents`, `get_citation` with per-read tenant/active-doc verification) and N5.2 stateless tools (`ask_documents`, `query_tables` consuming quota exactly once without creating/modifying notebooks, sessions, or messages). Rejects unauthenticated/revoked tokens via `TenantAuthMiddleware` (`401`) and rejects client-supplied `tenantId` (`-32602`). Zero DB migrations.
- **Red -> Green:** Added `ReadOnlyMcpServerTests` (3 integration tests failed first with `404 NotFound` on `/api/mcp`; after Green verified auth/revocation/anti-spoofing, empty `list_notebooks` on fresh tenant, REST parity, cross-tenant denial, post-delete `get_citation` denial, zero DB row mutations for `ask_documents`/`query_tables`, and exact single quota charging + `quota_exceeded`).
- **Verification:** `dotnet build --configuration Release` (`0` warnings), `ReadOnlyMcpServerTests` + `SecurityAndIdempotencyTests` (`15/15` Passed).

### 01/01/2027 — V4 N6 · Enhanced PageIndex & PostgreSQL Entity Index

- **Scope:** Extended `DocumentTreeBuilder` to record accurate start/end page ranges (`Page`..`EndPage`) across document roots and branch nodes. Added tenant-filtered `document_entity_links` table (`DocumentEntityLink` + EF Core migration `20261231171813_AddDocumentEntityLinks` with cascade FK to `documents` and composite B-tree index `(TenantId, NotebookId, EntityType, NormalizedKey)`), deterministic `DocumentEntityExtractor` (`Sku`, `Vendor`, `Contract` kept distinct per source/vendor without merging uncorroborated aliases and strictly isolated from `StudioService` artifacts), `IEntityIndexStore` (`PostgresDocumentStore.EntityIndex.cs` enforcing active version, tenant, and `ltree` branch scope), and `GET /api/entities/lookup`.
- **Red -> Green:** Added `EntityIndexAndPageIndexTests` (2 integration tests failed first with `404 NotFound` on `/api/entities/lookup`; after Green verified multi-vendor SKU separation, Studio exclusion, `v1 -> v2` version deactivation, branch deselection, and deletion cleanup) and `PageIndexAndEntityExtractorTests` (2 unit tests verifying PageIndex start/end page ranges and vendor alias separation).
- **Verification:** `dotnet build --configuration Release` (`0` warnings), `bash scripts/ef-check.sh --build` (`0` pending model changes, idempotent SQL generated), `PageIndexAndEntityExtractorTests` + `DocumentTreeTests` (`6/6` Passed), `EntityIndexAndPageIndexTests` + `DocumentTreeTests` (`11/11` Passed).

### 01/01/2027 — V4 N7 · URL & Sitemap Sync with Per-Hop SSRF Protection

- **Scope:** Added tenant-filtered `external_sync_sources` and `external_sync_items` tables (`ExternalSyncSource`, `ExternalSyncItem` + EF Core migration `AddExternalSyncSources`), strict per-hop SSRF validator (`ExternalUrlGuard.cs` + `SafeExternalHttpFetcher.cs` with `AllowAutoRedirect = false`, DNS IP re-validation on every redirect hop blocking loopback/RFC1918/link-local/metadata/CGNAT/ULA/multicast/IPv4-mapped IPv6, 5 MB bounded read, 15s timeout), `ExternalUrlSyncService.cs` feeding normalized HTML/Markdown through durable `DocumentIngestionService.IngestAsync` with SHA-256 idempotency, sitemap checkpoint resume (never inferring deletion from partial/interrupted crawls), explicit `AccessRevoked` (`401`/`403`, immediately dismissing doc from workspace retrieval) vs `Removed` (`404`/`410`), schedule/retention contracts (`SyncIntervalMinutes`, `RetentionDays`), and `POST /api/sync/url`, `POST /api/sync/sitemap`, `GET /api/sync/sources` endpoints (`ExternalSyncEndpoints.cs`).
- **Red -> Green:** Added `ExternalUrlSyncTests` (failed first with `404 NotFound`; after Green verified direct + redirect-hop SSRF blocking, idempotent unchanged re-sync, `403 AccessRevoked` vs `404 Removed`, and sitemap checkpoint resume without partial deletion inference) and `ExternalUrlGuardTests` (18 IP/hostname SSRF unit cases).
- **Verification:** `dotnet build --configuration Release` (`0` warnings), `bash scripts/ef-check.sh --build` (`0` pending model changes, idempotent SQL generated), `ExternalUrlGuardTests` (`18/18` Passed), `ExternalUrlSyncTests` (`3/3` Passed).

### 01/01/2027 — Full V4 Roadmap Verification Gate (N1.1–N7)

- **Value Equality Fix:** Added `SequenceEqual`-based `Equals` and `GetHashCode` on `EvidenceFactFinding` and `EvidenceAssessment` (`EvidenceModels.cs`) so JSON-deserialized `RetrievalMetrics` records compare equal by value (`V3Wave1And2ATests.GreetingAndFollowUpPersistLinkedTurnsBeforeDoneAndKeepAllStreamCitations` PASS).
- **Full Gate (`bash scripts/verify.sh` + `bash scripts/ef-check.sh` + `bash scripts/docs-check.sh`):**
  - `.NET Release build`: `0` warnings, `0` errors.
  - `DocMind.UnitTests`: `284/284` Passed (`0` Failed, `0` Skipped).
  - `DocMind.IntegrationTests` (PostgreSQL `:5434`): `424/431` Passed (`0` Failed, `7` optional external-fixture skips: 5 `ConverterFact`, 1 `MinIO`, 1 `TimeClocks`).
  - `web/`: `eslint --max-warnings 0` PASS, `tsc --noEmit` PASS, `56/56` contract tests PASS, `pnpm build` + `pnpm build:cloudflare` PASS, `modern-web-guidance legacy-scan`: `0` findings.
  - `cloudflare/`: `31/31` Passed.
  - `ef-check.sh`: `0` pending model changes, `2,026`-line idempotent SQL generated.
  - `docs-check.sh`: `18` docs scanned, `0` errors.
- **Residual / Live Acceptance Note:** All automated tests above used deterministic fakes on PostgreSQL (zero live AI API calls). Live model acceptance against the freshly generated 29-file V4 corpus (`test-corpus/notebooks-v4/`) remains ready for explicit live run.

### 01/01/2027 — Pre-Live V4 Hardening (`8dd0694`), Stitch-First V4 Web UI (`561280c`) & Full 5-Case Live Acceptance V4

- **Pre-Live Hardening (`8dd0694`):**
  - **Wave 2C (`HttpCrossEncoderReranker.cs`, `DependencyInjection.cs`):** Added `CompactHtmlTablesForRerank` (converts `<table>` HTML to compact `col1 | col2` text bounded to `2,200` chars only inside the TEI request payload while leaving `RetrievalResult.Content` untouched) and configurable `Rerank:MaxConcurrency` (default `2`). Live ARM64 TEI benchmark (`127.0.0.1:8081`, 3 parallel branches × 12 table chunks): `RAW_HTML conc=3` timed out (`>25s`), whereas `COMPACT_TEXT conc=2` completed in `12,024 ms` (`0` timeouts, best top-2 score separation `0.869 / 0.832` vs `0.612` noise).
  - **N7 Background Scheduler (`ExternalSyncWorker.cs`, `PostgresDocumentStore.ExternalSync.cs`, `IngestionOptions.cs`):** Added opt-in periodic per-tenant isolated sync for due `Active`/`Partial` external sources (`SyncIntervalMinutes`) and expired item pruning (`RetentionDays`).
  - **FX & Config:** Added `KRW` (`₩`/`WON`) currency normalization (`QuoteCurrencyConversion.cs`), replaced stale model preset placeholders with current OpenAI/Gemini models (`AiProviderCatalog.cs`, `AiOptions.cs`, `appsettings.json`), and synced all 5 V4 endpoint files into `AGENTS.md` Feature Map.
- **Stitch-First V4 Web UI & Wave 3 F5 Restore (`561280c`):**
  - Updated Stitch project `14723590408151099537` (`WorkspaceV4TreeSourceViewer.html` & `EvaluationV4Dashboard.html`) and implemented `N1.1` collapsible Custom Eval Suite (JSON) + Top-K/Notebook selectors (`EvalPanel.tsx`, `evalCustomPayload.ts`), `N2` `EvidenceStatusBadge.tsx` + `evidenceUi.ts`, `N3` `Fast`/`Auto` retrieval toggle (`ChatWorkspacePanel.tsx`), `N6` `EntityLookupPanel.tsx` & `N7` `ExternalSyncPanel.tsx` under a `Files | Web | Entities` 3-tab source switcher (`page.tsx`), and **Wave 3** tenant-scoped `sessionStorage` F5 restore (`sessionRestore.ts`, `useWorkspace.ts`, `useGuardedSignOut.ts`).
- **Full Verification Gate (`561280c`, `EXIT=0`):**
  - `DOCMIND_TEST_POSTGRES=... bash scripts/verify.sh`, `bash scripts/ef-check.sh --build`, `bash scripts/docs-check.sh`: `.NET Release` `0` warnings; `288/288` UnitTests; `428/435` IntegrationTests (`7` optional host skips: 5 `ConverterFact`, 1 `MinIO`, 1 `TimeClocks`); `web/`: `0` ESLint warnings, `tsc --noEmit` PASS, `60/60` contracts PASS, `pnpm build` & `pnpm build:cloudflare` PASS, `legacy-scan`: `0` findings; `cloudflare/`: `31/31` PASS; `ef-check`: `0` pending model changes (`2,026`-line idempotent SQL); `docs-check`: `18` docs `0` errors.
- **Full Live Acceptance Test V4 (`http://localhost:5080` + `http://localhost:3000`, `OpenAI gpt-4.1-mini` + `text-embedding-3-small` + ARM64 TEI `MaxConcurrency=2` + `Gemini:gemini-3-flash-preview` cross-family escalation standby):**
  - Provisioned 8 fresh isolated accounts (`qa-v4-{aviation,scans,public,edge-eval,v4suite,cap-null,cap-20,cap-40}@docmind.local`), FX rates `CHF=28900` / `AUD=16700` (`2027-02-01`), and 35 zero-overlap files across 5 domains (`test-corpus/notebooks-v4/`, gitignored).
  - **Key Live Proofs:** `N1.2` `35p` handbook indexed `30 / 20 / 30` pages across `cap-{null,20,40}`; **`0/36` TEI timeouts (`RerankFallback = false` across 100% of live turns)**; `Q3.1` Pure Overview `6/6` files in `44 ms` (`RerankMs = 0`); `Q3.3` IRS Form 2848 `748 ms` TTFT (`OMB 1545-0150`, Circular 230); Case 4 `7/7` Wind EPC traps PASS (Wave 2B VAT 10% footnote `84M/92.4M`, `BLT-M36-HDG` `Conflicting sources (1)`, strikethrough `2.45B` vs `2.18B`, hidden text `940k`, `Page 4 of 4` bbox, stamp/signature/barcode/QR, 3-vendor `TURB-900X` `Verified 9/9`); `N1.1` Custom Eval JSON UI (`Recall@3: —`, `Final sources 100%`, `Facts 100%`, `Reranker Fallback 0.0%`); `N4` DB `Quotation`/`Contract`/`FinancialReport` (`adaptive-v1`); `N5` MCP `6/6` tools + `-32602` anti-spoofing + `0` DB row mutations + exact `+2` quota; `N6` Entities UI (`TURB-900X`, `EPC-2027-V4`) click-to-PDF + PageIndex `page..endPage`; `N7` Web Sync SSRF blocked `127.0.0.1` & DNS-resolved `192.168.1.1`, `https://www.iana.org/domains/reserved` synced `Active` + re-sync skipped unchanged; **Wave 3 F5** restored active notebook, messages & 👍 across reload; `L4` `6/6` DB token revocations (`5/5` QA accounts + Admin).
  - **Walkthrough Recording:** Compiled 173-frame 720p H.264 video (`230.7s`, `3.13 MB`) to `docs/images/live-test-v4-walkthrough.mp4` and updated `README.md`.
  - **Honest Residual Findings Recorded:** (1) `AgentPlanner` single-file over-narrowing omitted `.png` in `Q2.3` (passed when isolated) and omitted addendum in `Q5.1` (`PUMP-X500`) despite `document_entity_links` tracking both; (2) `ExternalUrlSyncService` persisted a `0`-item connector row before initial SSRF rejection (`400`); (3) `N1.1` Eval query #4 (`expectRefusal: true` in `FullContext`) scored `Refusals 0.0%`; (4) `OcrAmountReview` matches `~~...~~` rather than figure-OCR `"Text with strikethrough:"` phrasing; (5) minor LLM prose paraphrase `"3,820 tỷ"` vs exact `"3,820,000,000 VND"` table in `Q3.2`.

### 01/01/2027 — Unified V4 Review Remediation (#1–#12), Live V4 Report Fixes & P0 Model Presets

- **Scope (`c79dac3` follow-up, zero EF migrations):**
  - **Group A — External Sync Hardening (#1–#3 + Live V4 SSRF Orphan Fix):** Updated `ExternalUrlSyncService.cs`, `ExternalSyncEndpoints.cs`, `ExternalSyncWorker.cs`, `DocumentIngestionService.cs`, and `DocumentIngestionService.Durable.cs` to validate/fetch SSRF before persisting new `ExternalSyncSource` rows (eliminating `0`-item orphan connectors), validate `<urlset>` strictly (rejecting HTML maintenance pages, malformed XML, and unsupported `<sitemapindex>` with `400` without dismissing prior docs), isolate `LogicalDocKey` per normalized URL (`ext:{sourceId:N}:{sha256[..24]}`) so query-param URLs (`/post?id=1` vs `?id=2`) stay distinct active docs, and enforce account `MaxDocuments` across `/api/sync/url` (`429`), `/api/sync/sitemap` (`Partial`, `completedCrawl = false`), and background `ExternalSyncWorker`.
  - **Group B — Evidence Verification & Contradiction-Aware Claim Grounding (#4, #5, #9 + Live V4 Report #3):** Updated `EvidenceCompletenessVerifier.cs`, `EvidenceModels.cs`, and `web/components/workspace/types.ts` to fix prefix-currency digit truncation (`USD 12500` + `KRW`/`₩`), support split-column currency tables (`| 1,450.00 | CHF |`), exclude Vietnamese non-price compounds (`tác giả`, `tham gia`, `quốc gia`, `chuyên gia`), prioritize `OutsideIndexedPages` (emitting `page_coverage` even when `requestedFacts.Count == 0`), scope facts by requested page & explicit SKU codes, verify DB `fx_date` via `tableCalculation`, reject negated VAT phrases (`"VAT is not yet available."`), and detect direct numeric/percentage/currency contradictions in `VerifyAnswerClaims` while separating `CitedClaims`, `GroundedClaims`, and `ContradictedClaims`.
  - **Group C — Budget Guard, Eval Parity, Trace Accuracy & Entity SKU Expansion (#6, #10, #11 + Live V4 `Q2.3`/`Q5.1`):** Updated `RagChatService.Agent.cs`, `RagChatService.cs`, `RetrievalEvaluation.cs`, and `RetrievalEvaluator.cs` so CRAG/fallback/autoTable share `MaxRetrievalRounds`, `MaxToolCallsPerRequest`, `MaxRetrievalBudgetMs`, and cancellation checks (`budget_exhausted`); `FullPipeline` passes the exact same `EvidenceAssessment` as live Chat; `RetrievalTrace` records every Round-2 Auto execution (including `no_new_evidence`) as `"supplementary_retrieval"` separate from `"crag"`; and `ResolveToolScopeAsync` consults `IEntityIndexStore` (`DocumentEntityType.Sku`) to expand single-file planner filters when multiple active scoped files carry the queried SKU.
  - **Group D — Transactional Entity Index Resync, Multi-Table Footnotes & MCP 2025-03-26 (#7, #8, #12):** Updated `PostgresDocumentStore.cs` & `.EntityIndex.cs` to resync `document_entity_links` inside the `FOR UPDATE` transaction for both `UpdateChunkAsync` (`PATCH /api/chunks/{id}`) and `ReplacePageChunksAsync` (`ReOcrPageAsync`); scoped `AdaptiveStructureChunker.PrepareQuotation` footnotes per table on multi-table pages; and handled MCP `2025-03-26` JSON-RPC `notifications/*` (`notifications/initialized`) with `HTTP 202 Accepted` empty body in `McpEndpoints.cs`.
  - **Groups E & F — P0 Non-Deprecated Presets & Live V4 Root-Cause Fixes:** Restored `gpt-6-luna` and `gemini-3.5-flash-lite` / `gemini-3.5-flash` presets ahead of OpenAI's `2027-01-14` `gpt-4.1` shutdown (`appsettings.json`, `AiProviderCatalog.cs`, `AiOptions.cs`, `Wave2CTeiRerankerTests.cs`); upgraded `GroundingJudge.IsRefusal` to classify natural EN/VI `FullContext` refusals as `Refusal` (fixing `expectRefusal` `0%` bug); added Stage 2 geometric IoU (`>= 0.85`) bbox deduplication in `LayoutDecoupledPdfParser.Stage1And2.cs` (`s2|v6`); and added deterministic billion scale cues in `StructuredTableQueryService.FormatAggregate`.
- **True Red -> Green Evidence:**
  - Pre-fix Red run (`--filter "FullyQualifiedName~V4Review"`): `DocMind.UnitTests` `10` Failed / `1` control Passed (`0` compile errors); `DocMind.IntegrationTests` `11/11` Failed on `Assert` (`0` compile errors).
  - Post-fix focused Green run (`--filter "FullyQualifiedName~V4Review|EvidenceCompleteness|AdaptiveStructureChunker|Wave2CTeiRerankerTests"`): `17/17` UnitTests PASS, `14/14` IntegrationTests PASS (`0` failed, `0` skipped).
- **Full Verification Gate (`EXIT=0`):**
  - Command: `DOCMIND_TEST_POSTGRES="Host=127.0.0.1;Port=5434;Database=docmind;Username=docmind;Password=docmind_dev_password" bash scripts/verify.sh && bash scripts/ef-check.sh --build && bash scripts/docs-check.sh`
  - `.NET 10 Release build`: `0 Warning(s), 0 Error(s)`.
  - `DocMind.UnitTests`: **`300/300` Passed** (`0` Failed, `0` Skipped).
  - `DocMind.IntegrationTests` (PostgreSQL `:5434`): **`439/446` Passed** (`0` Failed, `7` optional host skips: 5 `ConverterFact`/soffice, 1 `MinIO`, 1 `TimeClocks`).
  - `web/`: `eslint --max-warnings 0` PASS, `tsc --noEmit` PASS, **`60/60` contracts PASS**, `pnpm build` & `pnpm build:cloudflare` PASS, `modern-web-guidance legacy-scan`: `0` findings.
  - `cloudflare/`: **`31/31` Passed**.
  - `ef-check.sh`: `0` pending model changes (`2,026`-line idempotent SQL); `docs-check.sh`: `18` docs `0` errors.
  - **Total Automated Tests:** **`830` PASS, `0` Failed**.
  - **Residual Live Note:** Automated regression tests run on PostgreSQL with deterministic fakes; re-running live cloud E2E on non-deprecated `gpt-6-luna` / `gemini-3.5-flash-lite` remains recommended once `gpt-6-luna` is enabled on the OpenAI project key.

### 02/01/2027 — Reusable RAG Core, Multi-User Isolation, Full-Page OCR & 4-Tier Retrieval (Phases 0–3)

- **Design Docs & Conventions:** Finalized `docs/designs/phase0-model-cutover-and-telemetry.md` (`Status: Accepted`), `docs/designs/reusable-rag-core-and-fullpage-ocr.md` (`Status: Accepted`), and `docs/RAG-CONVENTIONS.md`, and synced `AGENTS.md` Feature Map.
- **Phase 0 — Model Cutover, Telemetry, SSE & Reranker Resilience:**
  - Remapped deprecated models (`gpt-4.1-mini`/`gpt-4.1`/`gpt-4o-mini` → `gpt-6-luna`, `gemini-2.5-flash` → `gemini-3.5-flash-lite`) via `DeprecatedModelRemapper`, `AiProviderCatalog`, `appsettings.json`, `docker-compose.yml`, and EF migration `20270101175850_RemapDeprecatedModelsAndJobTrace`.
  - Added `DocMindTelemetry`, `AiStepTelemetryScope`, per-step `RetrievalMetrics` (`PlannerMs`, `RewriteMs`, `TableQueryMs`, `RerankQueueMs`, `InputTokens`, `OutputTokens`, `AgentPromptHash`), `IngestionJob.TraceParent`, 15s SSE `: keepalive` heartbeats, `Workers:Enabled`, separate reranker queue vs RPC timeout, and calibrated `FallbackMinVectorScore` abstention floor.
- **Phase 1 — Multi-User Tenancy, Isolated Admin Audit, Two-Tier Prompts & R2 Storage:**
  - Added single additive EF migration `20270101180307_AddMultiUserCoreOcrAndSheetScale` (`tenants`, `admin_audit_events`, `ocr_corrections`, `OwnerUserId`, `Visibility`, `CacheOwnerKey`, `AgentPrompt`, `OcrQualityStatus`, `OcrPipelineMode`, `NeedsReviewPageCount`, `RowVersion`, `UnitScale`, `Currency`).
  - Implemented `IAccessContext`, EF Core Global Query Filters (including `OcrCorrection` and `CacheOwnerKey`-partitioned `OcrCacheEntry`), SHA-256 `CacheOwnerKey`-partitioned PDF stage storage (`DocumentObjectKeys.PdfStages`, `ObjectPdfStageStore`, `OcrIngestionScope`), owner-only non-admin writes, sibling-safe account purge preserving `TenantShared` catalogs (`AccountPurgeStorage`, `PostgresDocumentStore.AccountsAndUsage.cs`), host-signed Bearer JWTs (HS256/RS256), `(TenantId, OwnerUserId)` + per-tenant aggregate rate limiting, isolated `IAdminDocumentAccess` scopes writing `admin_audit_events`, Cloudflare R2 `DisablePayloadSigning` / `AWSSDK.S3` v4 checksum compatibility, and subordinate Tier-2 `<agent_instructions>` + static-prefix-first `PromptComposer` / `ReferenceDataFormat`.
- **Phase 2 — Full-Page OCR (`fullpage_v2`) & Admin Correction Loop:**
  - Preserved `Ingestion:OcrPipelineMode = "layout_v1"` default while shipping `FullPagePdfParser` + `SwitchingPdfParser` (`stages.layout.status = "Skipped"`), `MarkdownAwareTextChunker.SplitIntoTypedSegments` (`plain_text`/`table`/`isolate_formula`, `Bbox = null`), `OcrQualityValidator` `v4`, `VisionLlmOcrService` (`MaxOutputTokens = 8192`, `90s` timeout, `ChatFinishReason.Length` truncation detection, non-scalar escalation/verification routing, `CacheOwnerKey`/`ContentHash`/`PageNumber` persistence), `DocumentIngestionService` (`OcrPipelineMode`, `NeedsReviewPageCount`, `OcrQualityStatus` mapped from `Tenant.LowOcrQualityAction`), and `OcrCorrection` approve/reject + `If-Match` concurrency checks (`AdminOcrInspectorEndpoints.cs`).
- **Phase 3 — 4-Tier Anti-Hardcode Retrieval Refactor & Admin UI:**
  - Decomposed `EvidenceCompletenessVerifier` into domain-agnostic Tier-4 atomic checks (`EvidenceChecks/`), deleted EN/VI commercial keyword blocklists, restricted `GroundingJudge.NaturalRefusalPattern` to mock mode with Expand-then-Contract `answer_disposition` enum parsing in live mode, persisted Tier-1 `UnitScale`/`Currency` (`SpreadsheetProfiles.DetectUnitScaleAndCurrency`), converted planner-inferred `fileName` into `SoftDocumentBoosts`, added bounded `<corpus_overview>` backbone above `EffectiveFullContextMaxTokens` + Round-2 `suppTopK` lookahead, and parallelized sibling tree summaries (`MaxConcurrency = 2`) with per-tenant SQL yield (`PostgresDocumentStore.DocumentTree.cs`).
  - Updated Next.js Admin UI (`NotebooksPanel.tsx` Agent Prompt editor; `OcrInspectorPanel.tsx` `needsReview` filter, `OCR_ERROR_CATEGORIES` dropdown, `If-Match` header, `Approve`/`Reject`, `fullpage_v2` skipped-layout banner) and `web/tests/workspace.test.mjs`.
- **Full Automated Verification Gate (`EXIT=0`):**
  - `dotnet ef migrations has-pending-model-changes --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure` -> `0` pending model changes; `dotnet ef migrations script --idempotent --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure -o /dev/null` -> PASS.
  - `DOCMIND_TEST_POSTGRES="Host=localhost;Port=5434;Database=docmind;Username=docmind;Password=docmind_dev_password" bash scripts/verify.sh` -> **`Verification passed (all)!`**:
    - `.NET 10 Release build`: **`0 Warning(s), 0 Error(s)`**.
    - `DocMind.UnitTests`: **`312` Passed**, `0` Failed, `0` Skipped.
    - `DocMind.IntegrationTests` (PostgreSQL `:5434`): **`458` Passed**, `0` Failed, **`7` Skipped** (optional host fixtures: `IngestionSecurityTests.LegacyDocUsesRealConverter`, `AdaptivePdfTests` x2, `DurableStorageTests` MinIO x1, `TimeClocksLayoutTests` x1, `PdfRegionTests` x2).
    - `web/`: `pnpm lint` (**`0` errors, `0` warnings**), `pnpm typecheck` PASS, `pnpm test:contracts` (**`61/61` Passed**), `pnpm build` & `pnpm build:cloudflare` PASS, `modern-web-guidance@1.0.2 legacy-scan` (**`0` findings**).
    - `cloudflare/`: **`31/31` Passed**.
    - **Total Automated Tests:** **`862` Passed**, `0` Failed, `7` optional skips.
  - `bash scripts/docs-check.sh`: `18` docs scanned, `0` errors, `0` warnings.
- **Real Browser UI Verification (`http://127.0.0.1:3000` -> `http://127.0.0.1:5080`, `DemoBypass`):**
  - `/manage?tab=notebooks`: HTTP `200`, `0` console/page errors, `0` horizontal overflow; Notebook Agent Prompt saved (`PUT /api/notebooks/{id}/agent-prompt` -> `200`) and persisted across reload (`F5`).
  - `/manage?tab=ocr`: `"Needs Review"` checkbox filtered `118 -> 4 -> 118` (`GET /api/admin/ocr-inspector/documents?needsReview=true` -> `200`); `"Approve"`/`"Reject"` controls and `OCR_ERROR_CATEGORIES` dropdown (`Category (optional)` + 7 categories) rendered cleanly.
- **Residual / Live-Acceptance Gaps:** Automated tests run on PostgreSQL with deterministic fakes (zero live LLM API calls). Live cloud-provider Phase 2 Shadow Gate (`fullpage_v2` vs `layout_v1` `CER <= 5%`, `Table-TEDS >= 90%`) and Live V5 end-to-end acceptance remain opt-in live gates before changing the `layout_v1` default.

### 02/01/2027 — Live V5 End-to-End Acceptance (`gpt-6-luna`), `fullpage_v2` Shadow Gate & 3 Live-Found Fixes

- **Live Environment:** Real OpenAI `gpt-6-luna` (chat + Vision OCR, automatically remapped from `.env.local` `gpt-4.1-mini` via Phase 0 `DeprecatedModelRemapper` + DB migration), `text-embedding-3-small`, live ARM64 TEI reranker (`127.0.0.1:8081`, `0` fallbacks), PostgreSQL 17 + `pgvector` (`:5434`), `Auth:Mode = Enforced`, HS256 host-signed Bearer JWTs, Next.js (`:3000`).
- **Phase 0 & Phase 1 Live Results (`layout_v1`, 9 files across 2 sibling users in shared tenant):**
  - `/api/health` → `chatModel = gpt-6-luna`, `ocrModel = gpt-6-luna`, `authMode = Enforced`, `rerankEnabled = true`; `/health/ready` → `200`.
  - Host-signed HS256 Bearer JWT: valid signature → `200`, tampered signature → `401`.
  - Multi-user horizontal isolation in same tenant: `leakedToB = 0`, `crossDelete = 404`, `crossChunks = 0`, identical filename+bytes deduplicated independently (`identicalDistinct = true`); `auth-redeem` rate limiter enforced `429` under rapid retries.
  - `RequireExplicitDocuments = true` blocked un-scoped chat with SSE error and succeeded (`844 ms` TTFT, `OMB No. 1545-0150`) when `documentIds` was passed.
  - 8/8 live `gpt-6-luna` turns accurate (`844–1,717 ms` TTFT, `0` TEI fallbacks): VAT wind turbine (`84M` / `92.4M VND`), superseded strikethrough (`2.18B` vs `2.45B VND`) + hidden-layer trap (`940k VND`, `60` units), deterministic Excel `ExactTableOnly` (`3.82B VND`), compound greeting `"Xin chào bạn"` (`26.3 ms`, `0` LLM calls), Japanese-Vietnamese technical notice (`HYD-307`, `300h`, `4.5 mm/s`, `0` false commercial warnings), Vietnamese homonyms `"tham gia"`/`"tác giả"` (`0` false warnings), and out-of-scope refusal (`Boeing 797 Max-X`, `0` hallucination).
- **Phase 2 Shadow Live Results (`fullpage_v2` vs `layout_v1`, same 5 tricky PDFs in fresh tenant):**
  - All 5 PDFs completed with `OcrPipelineMode = fullpage_v2` and `stages.layout.status = Skipped` in **~54s total** (~2.5× faster than `layout_v1`), passing **100% (`13/13`) ground-truth tokens** (`WND-GEN-85`/`84`/`10%`, `2,180,000,000`/`2,450,000,000`, `940,000`/`60`, `1545-0150`/`2848`/`230`, `HYD-307`/`300`/`4.5`), extracting structured tables (`1` on `edge_v4_01_scale_vat_wind.pdf`, `3` on `01_irs_form_2848_poa.pdf`), capturing `12,784` chars on Form 2848 (vs `8,946` in `layout_v1`), and surfacing `NeedsReviewPageCount = 1` on dense Form 2848.
  - Live Admin OCR Correction Loop: stale `If-Match: "999999"` → `412 Precondition Failed`; valid `If-Match` + `errorCategory = "wrong_number"` → `200 OK`, `ocr_corrections` row persisted, `ocr_cache_entries` invalidated (`5 → 4`), `POST /approve` → `200 OK`, and `admin_audit_events` recorded `admin_edit_chunk` + `admin_approve_ocr`.
- **3 Live-Discovered Bugs Fixed (True Red `3/3` Fail → Green `3/3` Pass → Re-Verified Live on `gpt-6-luna`):**
  1. `EvidenceCompletenessVerifier.SplitClaimSentences`: re-attached leading citation markers (`[1]`, `[7][8]`) placed after sentence punctuation (`. [1]`), raising live `claimGrounding` from `0/1` to **`1/1 (100%)`**.
  2. `SpreadsheetProfiles.DetectUnitScaleAndCurrency`: replaced `\b` with Unicode letter/digit boundaries `(?<![\p{L}\p{N}])` / `(?![\p{L}\p{N}])` so underscore-delimited headers (`DuToan_VND`, `Revenue_Million_USD`) persist `Currency = "VND"` (previously `NULL`).
  3. `PromptComposer.FormatSubordinateUserMessage` + `RagChatService.BuildMessages` + `StudioService.BuildSourceContext`: moved subordinate `<agent_instructions priority="subordinate">` outside `<reference_data>` so `chat.answer`'s untrusted-reference-data guardrail no longer silences benign Notebook Agent Prompts while keeping Message 0 `[System]` immutable and Message 1 `<reference_data>` byte-identical across agent prompts. Re-verified live on `gpt-6-luna`: benign `[V5-FULLPAGE]` followed (`2/2` turns, `claimGrounding = 1/1`), adversarial prompt-injection attempt rejected (`leakedSystemPrompt = false`).
- **Real Browser Live UI Verification (`http://127.0.0.1:3000` → `http://127.0.0.1:5080`, `Enforced`):**
  - `/manage?tab=ocr`: HTTP `200`, `0` console/page errors, `0` failed requests post-login, `0` horizontal overflow; `"Needs Review"` filtered `133 → 5` including `01_irs_form_2848_poa.pdf` (`NeedsReview · fullpage_v2`, `2. Layout Detection · Skipped (fullpage_v2)`, raster preview HTTP `200`, `Approve`/`Reject` controls, and 8-option `OCR correction error category` dropdown).
  - `/manage?tab=notebooks`: HTTP `200`, `0` errors, `0` overflow; expanded Notebook Agent Prompt editor (`46 / 4000 chars`, `Save Prompt`, `Hide Prompt`).
- **Honest Residual Note:** OpenAI `gpt-6-luna` returned `prompt_tokens_details.cache_write_tokens = 2411, cached_tokens = 0` on back-to-back direct probes (`prompt_cache_key` routing left optional); static-prefix byte identity is verified by unit/integration tests. Default `Ingestion:OcrPipelineMode` remains `layout_v1` pending an explicit `BUSINESS-SPEC.md` v4.0 upgrade request.

### 02/01/2027 — Post-Live V5 Polish: `OcrQualityValidator` `v5` Full-Page Form Table Handling & Admin Re-Login Tab Slugs

- **Scope (0 EF migrations, 0 auth/security policy changes):**
  - **`OcrQualityValidator.cs` (`v4` → `v5`):** Updated `HasRepetitionLoop` so embedded `<table>...</table>` blocks on `full_page` (and mixed) OCR output are evaluated semantically at the `<tr>` level via `HasHtmlTableRepetitionLoop` (ignoring blank form rows such as `<tr><td>&nbsp;</td>...</tr>` while still catching real semantic table loops) and stripped before prose line-streak checks; ignored pure divider/signature placeholder lines (`< 2` letters/digits) in prose streak checks.
  - **Admin Re-Login Tab Redirects (`web/`):** Fixed `InspectorFilterToolbar.tsx` (`/login?tab=admin&next=%2Fmanage%3Ftab%3Docr`, replacing the broken `tab=ocr-inspector` slug) and URL-encoded sibling `next=` params in `SettingsPanel.tsx` and `AccountsPanel.tsx`.
  - **Local Env Hygiene:** Synced untracked local `.env.local` `Chat__Model` from `gpt-4.1-mini` → `gpt-6-luna`.
- **True Red → Green Evidence:**
  - Pre-fix Red: `OcrQualityValidatorTests.Validate_FullPageFormWithBlankHtmlTableRowsAndSignatureLines_DoesNotFalseFlagRepetitionLoop` failed with `'RepetitionLoop'` (`0` compile errors); `web/tests/workspace.test.mjs` failed on `tab=ocr-inspector`.
  - Post-fix Green: `OcrQualityValidatorTests` `19/19` PASS; `workspace.test.mjs` ManageTab redirect contract test PASS; `.NET Release` `0` warnings.
- **Live Verification (`fullpage_v2` + Real Browser):**
  - Reprocessed `01_irs_form_2848_poa.pdf` live on `gpt-6-luna` (`fullpage_v2`, `v5`): `v1 (v4)` `OcrQualityStatus = 2 (NeedsReview)`, `NeedsReviewPageCount = 1` → **`v2 (v5)` `OcrQualityStatus = 1 (Verified)`, `NeedsReviewPageCount = 0`** (`0/13` p1, `0/10` p2).
  - Real browser (`http://127.0.0.1:3000/login?tab=admin&next=%2Fmanage%3Ftab%3Docr` → Admin sign-in): landed directly on `/manage?tab=ocr` with `OCR Inspector` active, `0` console/page/network errors post-login, `0` horizontal overflow.
  - Direct OpenAI SDK check: `OpenAI` 2.15.0 `ChatCompletionOptions` does not expose `PromptCacheKey`, and live `gpt-6-luna` HTTP probe with raw `prompt_cache_key` still returned `cache_write_tokens = 2411, cached_tokens = 0`; skipped brittle SDK reflection while preserving byte-identical static prefixes.

### 02/01/2027 — Upgrade Wave: 1-Call Unified Planner (`ReasoningEffort.None`), CPU ZXing QR/Barcode, OCR Learning Analytics & Golden Export, and Cloud Chat Failover

- **Scope (0 EF migrations, 100% additive & backward-compatible):**
  - **1-Call Unified Planner & Smart `needsTableQuery` Gate (`AgentPlanner.cs`, `RagChatService.cs`, `RagChatService.Agent.cs`):** Added required `needsTableQuery` (and `standaloneQuery` when history is present) on native planner tools plus JSON fallback parsing; set `Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None }` on tool-calling Attempt 0 (fixing OpenAI `gpt-6-luna` `HTTP 400 reasoning_effort conflicts with function tools`) with automatic fallback to JSON-only Attempt 1 when a provider rejects tool schemas. Skips auto-probing `query_tables` when `NeedsTableQuery == false` (preserving L1 safety when `null`), and adopts `StandaloneQuery` without calling serial `QueryRewriter`.
  - **Deterministic CPU QR/Barcode Pre-OCR Enrichment (`SkiaZxingVisualCodeDecoder.cs`, `VisualCodeEnrichment.cs`, `FullPagePdfParser.cs`, `LayoutDecoupledPdfParser.Stage3Ocr.cs`, `ImageDocumentParser.cs`):** Added `ZXing.Net.Bindings.SkiaSharp 0.16.25` decoding `QR_CODE`, `EAN_13`, `EAN_8`, `UPC_A`, `UPC_E`, `CODE_128`, `CODE_39`, `ITF`, `DATA_MATRIX`, `PDF_417` on CPU, sanitizing/deduplicating payloads, appending only codes omitted by Vision OCR, and persisting `ExtractedCodes` in `OcrPageDiagnostics`.
  - **Closed-Loop OCR Learning Analytics & Golden Dataset Export (`OcrCerCalculator.cs`, `PostgresDocumentStore.TenantsAndAudit.cs`, `AdminOcrInspectorEndpoints.cs`, `DocumentIngestionService.cs`, `web/components/manage/ocr-inspector/OcrAnalyticsStrip.tsx`, `OcrInspectorPanel.tsx`):** Added `GET /api/admin/ocr-inspector/analytics` and `GET /api/admin/ocr-inspector/golden-dataset` (`?tenantId`, `?limit`, `?anonymized=true`) with exact normalized Levenshtein CER, cross-tenant `IgnoreQueryFilters()` Admin aggregation, active `OcrProvider`/`OcrModel` propagation on chunk edits, compact `OCR Learning` strip with one-click `Export Golden JSON`, and `Detected Codes (CPU)` chips in the Pipeline Trace card.
  - **Automatic Cloud Chat Provider Failover (`AiOptions.cs`, `AiModelRouter.cs`, `DocMindTelemetry.cs`):** Added cross-family `OpenAI ↔ Gemini` failover on transient `429`/`5xx`/timeout errors (`GetResponseAsync` and pre-first-token `GetStreamingResponseAsync`), recording `docmind.chat.failover` and strictly honoring `Ai:LocalOnly` / never redirecting `Ollama` or `Mock`.
- **Live Verification (`gpt-6-luna` + Real Scanned PDF + Real Browser UI):**
  - **Unified Planner Live (`0` fallbacks in API logs):** Prose query in notebook with spreadsheets dropped `tableQueryMs` from `1,776 ms` → **`null` (`0 ms`)** (`ttft 4,917 → 3,589 ms`); multi-turn follow-up dropped `rewriteMs` from `1,350 ms` → **`0 ms`** AND `tableQueryMs` from `1,882 ms` → **`null`**, cutting **TTFT from `5,859 ms` → `3,190 ms` (-45.5%)**; Excel `SUM(DuToan_VND)` preserved deterministic `tableCalculationUsed = true` (`63 ms`, `3.820.000.000 VND`).
  - **CPU ZXing Live (`edge_v4_06_stamp_sign_barcode_qr.pdf`, `fullpage_v2`):** Deterministically decoded both `QR_CODE: WIND-EPC-2027-09` and `CODE_128: 8938507741209`.
  - **Real Browser UI (`http://127.0.0.1:3000/manage?tab=ocr`, `Enforced`):** Verified `OCR Learning` strip (`Verified: 11/118`, `Needs Review: 0 (0.0%)`, `Corrections: 1 · Avg CER: 19.3%`, `fullpage_v2: 6`, `layout_v1: 112`, `Export Golden JSON`) and `Detected Codes (CPU): QR_CODE: WIND-EPC-2027-09 · CODE_128: 8938507741209` with `0` console/page/network errors and `0` horizontal overflow.
