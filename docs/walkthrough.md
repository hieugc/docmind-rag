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

The [review inventory](../implementation_plan.md) records baseline evidence at `9bd1fc2`.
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

The [inventory](../implementation_plan.md#inventory-and-baseline-fingerprints)
covers seven system-message construction sites, ten tasks and eleven rendered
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
