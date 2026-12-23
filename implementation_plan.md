---
RequestFeedback: true
UserFacing: true
---

# DocMind RAG review and implementation plan

Review base `9bd1fc2` on `main`. Line references below point to this baseline.
The existing seven-line addition in `AGENTS.md` belongs to the user.
Work stays local. Use installed dependencies and existing images only.

## Issues to address first

### P1 · Session scope can mix notebooks

The API accepted the session ID of notebook A with notebook B in the same tenant.
It returned B's total of 80 and persisted that answer and the B citation in A.
The request determines the retrieval scope before the service resolves the session.
The stores check tenant ownership, while the service accepts any resolved session.
See `src/DocMind.Application/Services/RagChatService.cs:39-51,102-129,186-205`,
`src/DocMind.Infrastructure/Persistence/InMemoryDocumentStore.cs:421-435` and
`PostgresDocumentStore.cs:472-487` in the same directory.
The follow-up test at `tests/DocMind.IntegrationTests/RetrievalQualityTests.cs:42-55`
supplies matching IDs. The user deferred this policy and the session code change.

### P1 · Exact table filters can change the answer

Through `POST /api/chat/stream`, a CSV with rows (Travel from North, 7),
(North, 10), (North, 4) rejected the valid filter `Region = 'Travel from North'`.
Two WHERE clauses, first `Region = 'North'` then `Amount >= 5`, silently dropped
the first and returned 17. See `docs/SPEC.md:110-114`, `docs/walkthrough.md:27`,
`src/DocMind.Application/Services/StructuredTableQueryService.cs:207-249,262-274`
and `tests/DocMind.IntegrationTests/RetrievalQualityTests.cs:59-108`.

### P1 · Retrieved data in model instructions and Mock Studio output

Studio and Audio place raw section headings and text in system messages.
The reranker interpolates raw filenames and passages into its delimiters.
The Mock client reads a JSON array in a separate reference message.
With indexed CSV data the Mock Summary API returned the generic missing-evidence
answer. The existing workflow test checks the artifact type and audio turn count.
See `docs/SPEC.md:175-178`, `src/DocMind.Application/Services/StudioService.cs:110-146,179-205,246-257`,
`Reranker.cs:68-102`, `RagChatService.cs:232-270` in the same directory,
`src/DocMind.Infrastructure/AI/MockAiProvider.cs:90-126`,
`tests/DocMind.IntegrationTests/RagPipelineApiTests.cs:122-142` and
`RetrievalQualityTests.cs:29-39,180-215`. Prompt construction is confirmed by inspection.
Live model compliance remains unverified.

## Delivered features and outstanding evidence

| Area | Status and priority | Evidence |
| --- | --- | --- |
| Ingestion, hybrid PDF, XML, Office limits, OCR and quotas | Implemented. Local integration checks passed, including real DOC conversion and PDF rasterization in a separate run. Remote Docling and paid Vision remain unverified. | `src/DocMind.Infrastructure/Parsing/PdfDocumentParser.cs:52-81`, `XmlDocumentParser.cs:25-26`, `OpenXmlPackageGuard.cs:36-46`, `tests/DocMind.IntegrationTests/IngestionSecurityTests.cs:26-156`, `OcrCacheAndReOcrTests.cs:22-92,172-198` |
| Tree scope, summaries, accent folding and evaluations | Implemented. Local tests passed on InMemory and disposable pgvector. P2 live quality needs fresh measurements. Historical TreeRerank fallback was 11/13 and judge coverage 1/13. No new target is assumed. | `src/DocMind.Application/Services/RagChatService.cs:142-183`, `RetrievalEvaluator.cs:34-41,78-104`, `tests/DocMind.IntegrationTests/DocumentTreeTests.cs:110-223`, `RetrievalQualityTests.cs:297-365`, `README.md:131-139` |
| Durable storage, leases and document versions | Implemented. Local, MinIO, claim, expiry, version ordering and rollback tests passed. | `src/DocMind.Infrastructure/Persistence/PostgresDurableIngestionStore.cs:81-140`, `tests/DocMind.IntegrationTests/DurableStorageTests.cs:30-195` |
| Chat failure and retries | Implemented. Local tests cover sanitized stream errors, retry limits and diagnostics. P2 browser behavior on abrupt EOF remains unverified. | `README.md:157`, `src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs:38-57`, `tests/DocMind.IntegrationTests/ChatStreamFailureTests.cs:13`, `RetryFileLoggerTests.cs:9-39`, `web/components/workspace/useWorkspace.ts:187-228` |
| Workspace, citations, notes and dashboard | Implemented. Lint and build passed. P2 rendered interactions and live speech have historical or partial evidence only. | `web/components/workspace/SourceViewerPanel.tsx:119-143,177-204,236-260`, `useWorkspace.ts:239-244`, `web/components/manage/EvalPanel.tsx:107-110`, `docs/walkthrough.md:42-45` |
| Docker demo, license, CI and benchmark | Implemented. P2 fresh full stack startup, remote CI and live benchmark remain unverified in this review. CI does not set the optional test fixture variables. | `README.md:3-23,141-148`, `.github/workflows/ci.yml:9-41`, `scripts/benchmark.py:192-235`, `docs/walkthrough.md:49-52` |
| Embedding cache | P2 missing. Ingestion, reindex and query call the generator directly. Storage lifetime, capacity and invalidation are unspecified. Query caching and BM25 are optional. | `docs/SPEC.md:156,182`, `src/DocMind.Infrastructure/DependencyInjection.cs:161-203`, `src/DocMind.Application/Services/DocumentIngestionService.cs:258,378,422`, `RagChatService.cs:139` |
| Probes and migration switch | Implemented for database connectivity and vector. P2 optional object storage check absent. Production migration default deferred by user. | `docs/SPEC.md:201-202`, `src/DocMind.Api/Endpoints/OperationalProbes.cs:15-45`, `src/DocMind.Api/Program.cs:82`, `docker-compose.yml:32`, `README.md:22`, `docs/walkthrough.md:8` |

## Execution after approval

1. Update `docs/SPEC.md` first. Label the v2 baseline and historical gaps, reconcile
   the seven pillars and four phases with release evidence, and append observable
   criteria for scope, source provenance, retries, exact queries, model messages,
   version activation, probes, evaluation and the demo. Record open decisions.
2. Exercise quoted clause words, valid AND filters and repeated clauses through
   the chat API. Parse clause boundaries outside quoted values and identifiers,
   reject ambiguous repetitions through the existing table error response and
   verify the exact source rows. Preserve aggregate and group behavior.
3. Separate Studio and Audio instructions from serialized reference data using the
   chat format. Keep selected chunks and numbering. Serialize reranking candidates
   with their original zero-based indices. Test control-like text, titles, file
   names, scope, Mock Summary content, audio fallback and retry behavior with
   deterministic clients. Preserve public payloads and storage schema.
4. Run new regression cases before and after fixes. Run `bash scripts/verify.sh`
   on the changed checkout with disposable pgvector and MinIO, existing converter
   image and cached legacy scanner. Check Compose configuration, diff and status.
   Append actual results and remaining decisions to `docs/walkthrough.md`.

The baseline gate passed 49 unit and 68 integration tests, with one converter
test skipped. The skipped test then passed separately with LibreOffice and
Poppler in the local parser image. Release build and lint had zero warnings
and the legacy scan had zero findings. The final gate will cover the edited code.

# Versioned system prompts — approved plan

Status: approved for implementation using Mock, scripted clients and local PostgreSQL only.
See [SPEC Part 4](docs/SPEC.md#part-4--versioned-system-prompts) and the [operator runbook](docs/prompt-operations.md).
The earlier review above documents a separate change. The baseline here is the
current working tree, including the edits to Studio and reranking.

## Inventory and baseline fingerprints

Seven system-message construction sites produce ten independently managed tasks.
The judge correction is a variant of its parent version. Paths in the table are
relative to `src/DocMind.Application/Services` unless prefixed with `AI/`
(`src/DocMind.Infrastructure/AI`). Locations refer to the pre-extraction worktree.
The fingerprints below are SHA-256 of rendered UTF-8 text with LF line breaks,
without a final newline, reconstructed from source. Confirm them against captured
messages before replacing any literals. They are distinct from version hashes,
which cover the complete template including any retry component.

| Task | Definition and callers | Rendered SHA-256 |
| --- | --- | --- |
| chat.answer | `RagChatService.cs:227-270`, stream at 84–99 and `RetrievalEvaluator.cs:68-70` | `a2ff522e287f50cee4fac6d211a8065fa4d9773b39fd4ae0a61080992b08997a` |
| query.rewrite | `AI/QueryRewriter.cs:39-65`, `RagChatService.cs:54-59` | `23040a0d6d6416e96439b6d65450c19a79eb248e8400584612670f4d8a415951` |
| retrieval.rerank | `Reranker.cs:67-95`, `RagChatService.cs:142-157`, `RetrievalEvaluator.cs:34-51`. K = 5 | `c0f9b30804bb9045045b9763773032b4e6fa606014965581c4b83c69f5116b53` |
| tree.summary | `DocumentTreeSummaryService.cs:32-69`, `DocumentIngestionService.cs:282-295`, Infrastructure `Services/DocumentTreeSummaryWorker.cs:33-45` | `789a11be148817f04b2d93931707fddaea06e8ad17bce03ff616f62a8f020183` |
| studio.summary | `StudioService.cs:118-119,129-141` | `4df586c44cb47e79c23c2b043d298c8082083a2eb97c13bad86fd76fab5a1596` |
| studio.faq | `StudioService.cs:120-121,129-141` | `54ab8c0daf80607692c7936e358dddc545b8dde8fc0a6a21284fa70cdc37c8b0` |
| studio.studyGuide | `StudioService.cs:122-123,129-141` | `3af00e100a35bfb8c44dc8985aac23d982def1e0e1b22ea6d25dcef5aa5bb862` |
| studio.mindmap | `StudioService.cs:124-150` | `4cfd1c8309ab041b68e0684a902cbbeeb99fb2b779cce6ca1b8889d1585fa51d` |
| studio.audio | `StudioService.cs:174-205,236-245` | `b3435ebe88775e8fd9f6969ee6c0044472747ecce2fe11614849882feae168a0` |
| eval.grounding | `AI/GroundingJudge.cs:55-87`, `RetrievalEvaluator.cs:61-75` | `aeb948afe219ee0c0a73cda3556ed33d8b13455a9de7443a470172d78cff0e96` |
| eval.grounding, invalid-output retry | `AI/GroundingJudge.cs:73-77,92-96`. Two claims and three passages | `058d8e70dde6a32b6437454e357437ecdb269e30440d030af3851b0c17f2d4ba` |

HTTP entry points are in `src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs:15-58,151-215`
and `StudioAndNotesEndpoints.cs:31-87`. Upload processing reaches the summary
service through `DurableDocumentIngestion.cs:50-88`. The worker creates a new
tenant scope per claimed job or pending document. Preserve that boundary.

Vision OCR uses single-image or batch instructions inside a user message
(`AI/VisionLlmOcrService.cs:109-140`). TTS receives turn text
(`AI/OpenAiAudioSynthesizer.cs:19-32`). Embedding generation and the exact table
answer path have no system message. Mock chat reads user reference frames
(`AI/MockAiProvider.cs:90-119`). Mock rewrite, judge and tree summaries use
deterministic branches. Test the actual provider-facing code with recording clients.

## Current constraints

- `src/DocMind.Infrastructure/DependencyInjection.cs:46-72,120-155,161-205` selects
  persistence and AI adapters. Reranking is a singleton, while chat, evaluation,
  rewrite and judge are scoped. Changing the reranker to scoped avoids capturing
  a request snapshot in a singleton. Keep keyed bounded-retry clients and existing
  provider settings. `docker-compose.yml:31-44` defaults to DemoBypass and Mock.
- `src/DocMind.Api/Middleware/TenantAuthMiddleware.cs:30-36,75-93` grants a shared
  admin identity and gates admin routes only in Enforced mode. Provisioning creates
  recruiters (`Endpoints/AuthAndAdminEndpoints.cs:130`). Neither provides personal
  operator attribution. Use an internal CLI and independent database privileges.
- `src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs:13-31,262-272`
  has the design-time factory and no prompt registry. Generate an additive EF
  migration after `20261222000600_AddDurableDocumentVersions`. The installed
  EF CLI is 10.0.16. Leave the production migration default and session policy open.
- `src/DocMind.Application/Services/RetrievalEvaluator.cs:34-104` evaluates
  retrieval and generated answers. Existing reports include queries and source
  names. Use a separate protected comparison record with allowlisted fields.
  The retry file sink accepts only selected event fields
  (`src/DocMind.Api/RetryFileLoggerProvider.cs:40-51,86-93`).

## Implementation sequence

1. **Capture and validate the baseline.** Add characterization tests at the
   message boundary first, including judge correction versus transport retry,
   K variation and data containing role markers. Keep a closed task catalog and
   a data-only template contract. Permit only `{{topK}}` for reranking and
   `{{claimCount}}`, `{{passageCount}}` in the judge correction. Require each
   declared slot once. Reject empty, oversized, malformed and unsupported inputs.
   Use typed integer substitution and no expression engine. Keep roles, evidence
   serialization, output parsers and retry decisions in code.
2. **Persist versions and activation history.** Add immutable versions keyed by
   task and version, a per-task active pointer with an activation revision,
   immutable comparison reports and an append-only operation journal. Use
   composite foreign keys, unique operation IDs and database write restrictions.
   Hash a deterministic, length-delimited representation of task, template
   contract revision, body and correction using SHA-256. Verify on read.
   Freeze original seeds in the migration. Bootstrap only new tasks. Test fresh
   install, upgrade with tenants and existing EvalRuns, repeated initialization,
   rollback and reapply on a disposable database. Protect non-seed history from
   destructive downgrade. Prompt rollback changes a pointer, independently of EF.
3. **Separate privileges.** Package a one-shot operator command with the initial
   build. Use an explicit, protected operator connection and individual database
   principals. Reject missing credentials and runtime credentials. Never read a
   connection string or prompt body from command-line arguments. Grant the API
   read access to an active-only view. Restrict operator writes to validated
   operations. Use a separate migration owner and revoke public write and
   function execution privileges. Verify role separation in deployment tests,
   including the risk that a schema owner retains write access. Do not register
   an HTTP management route or accept a draft selection from a public request.
   Per the user's configuration update, load the CLI through .NET configuration
   with a single ConnectionStrings:PromptOperator key. Use an empty appsettings
   entry and a runtime environment override. Ignore the unreleased prototype
   variable and DefaultConnection. Verify override order and missing credentials
   with the built DLL, document secret injection and keep CI and deployment unchanged.
4. **Pin and refresh.** Implement a process-local immutable active set read in
   one PostgreSQL statement through its own short-lived context. Coalesce loads,
   track elapsed time from read start with `TimeProvider`, cap freshness at 30 s
   and allow shorter intervals. Refresh on demand before serving an expired set.
   Pin once per operation, including SSE, retries, evaluation and worker scopes.
   Reject late refreshes and invalid task records. On expiry and read failure
   stop affected calls, report safe status and retry loading on recovery. Use
   only the safe task fallbacks in SPEC §4.3. The explicit InMemory store gets
   isolated seed versions at initialization. It is never a PostgreSQL fallback.
5. **Connect all callers.** Resolve the exact pinned task before provider dispatch.
   Make chat and evaluation share their answer builder. Preserve bypasses,
   per-node summary invalidation, index conventions, existing request limits,
   cancellation, retry budgets and safe SSE errors. Avoid introducing a database
   dependency on a deterministic path that uses no prompt. Emit allowlisted
   task, version, hash, model, outcome and trace data without high-cardinality
   metric labels. Test old evaluation report deserialization.
6. **Compare draft and active in isolation.** Use versioned synthetic fixtures
   with frozen evidence and expected outcomes. Give each arm its own immutable
   snapshot, differing only in the target task. Exercise real message builders
   and validators with recording clients, then optionally run a deliberately
   selected live model. Prevent automatic remote calls or silent Mock substitution.
   Record mode, fixture digest, model and parameters, version hashes, timing,
   attempts, token usage and cost where known. Keep uncertain scores null and
   quality judgments visible to the operator. A provider outage cannot produce
   a fabricated successful comparison.
7. **Deliver the operator loop.** Inspect active metadata, export to a protected
   file, refine via file or stdin, create a new immutable draft, compare, review
   the report and publish by explicit report ID and expected revision. Record
   authenticated reviewer identity and review in the activation transaction.
   Lock the task row and recheck eligibility, contract results, hashes, report
   binding and expected revision. Conflicting writers must re-read. Support
   idempotent retries and atomic rollback to a prior activation. Document safe
   recovery for missing pointers and backups. Repeat the loop using the same
   deployed binaries on two running replicas.

## Verification matrix

| Area | Required evidence |
| --- | --- |
| Baseline and template | Capture all eleven rendered forms, preserve role order, options and retry behavior. Reject invalid placeholders and attempts to interpolate evidence. |
| Version and authority | Two operators race on the same revision. One wins. Inject failure between pointer and audit writes, replay operation IDs, attempt cross-task rollback and direct writes with the runtime role. Check anonymous, DemoBypass, recruiter and admin HTTP requests cannot manage prompts. |
| Publication gate | Reject missing, failed, stale or mismatched reports and missing review. Exercise draft refinement and publish, rollback and republish with a new revision. Quality scores alone cannot block or trigger activation. |
| Pinning and cache | Use two independent service providers over one PostgreSQL instance and a controlled clock. Publish between rewrite and answer, during stream, retry, tree processing and evaluation. Test rollback, idle replica, expiry, slow refresh, cancellation, corruption, outage and recovery with provider call counts. |
| Fixtures | Known citation and unsupported claim, insufficient evidence, malicious text in history or a source, invalid JSON, wrong counts and indices, malformed mindmap and audio, rewrite bounds and summary fallback. Verify each task and inspect logs, reports and errors for sentinel values. |
| Existing suites | Extend `tests/DocMind.IntegrationTests/RetrievalQualityTests.cs:156-221,256-371`, `DocumentTreeTests.cs:110-223`, `RagPipelineApiTests.cs:96-189,283` and `ChatStreamFailureTests.cs:13`. Use PostgreSQL migration tests and real replicas in addition to deterministic tests. |
| Delivery | Run EF pending-model and migration SQL checks, targeted tests, then `bash scripts/verify.sh` with existing tooling. Append observed results and any unverified live behavior to `docs/walkthrough.md`. Preserve the initial worktree and keep delivery local. |

## Decisions and rollout details

The user selected deployment-wide tasks, internal operators, a configurable
maximum of 30 seconds, fail-closed dispatch after expiry and a mandatory reviewed
comparison with passing contracts. A real LLM remains optional. No quality score
threshold is assumed. The operator identity provisioning method and optional
pricing source depend on the deployment. The proposed CLI uses PostgreSQL login
identity and reports cost as unavailable until reliable pricing is provided.

# Agent guidance and executable checks

RequestFeedback: true
UserFacing: true

Status: approved for local implementation. The prompt work is complete.
Keep the current local changes, including the seven-line tracing section in
`AGENTS.md:16-21` and both generated blocks in `web/AGENTS.md:1-17`.

## Evidence and scope

- `docs/SPEC.md:12-21,55-60,309` and `AGENTS.md:52-58` establish the four
  layers and HTTP/SSE behavior. `DocMind.slnx:2-11` separates four production
  projects and two test projects. The project files in `src` currently give
  Domain the .NET base framework, Application a reference to Domain,
  Infrastructure references to both, and API references to Application and
  Infrastructure. API endpoints also use Domain types. Allow inward references
  without requiring a particular direct reference or moving existing code.
- `web/components/workspace/api.ts:3-30` handles API origin, cookies and errors.
  `useWorkspace.ts:187-235` reads POST SSE frames and applies them to the active
  notebook. `web/components/manage/NotesPanel.tsx:35-48` and
  `web/app/invite/page.tsx:22` also call fetch directly. Preserve those patterns.
  Existing backend tests check a partial failure in `ChatStreamFailureTests.cs:13-30`
  and success substrings in `RagPipelineApiTests.cs:84-92`.
- `scripts/verify.sh:7-37` and `.github/workflows/ci.yml:9-48` duplicate checks.
  Only local verification checks tracked dotenv files. `web/package.json:5-10`
  accepts ESLint warnings. `web/tsconfig.json:7-21` enables strict checking.
  Next already checks types at build time and its installed CLI docs recommend
  generating route types before a standalone no-emit check.

## Implementation and acceptance

1. Append concise instructions to the two AGENTS files. Trace implementation,
   callers, types, DI and tests before editing. Name relevant commands, preserve
   the API/SSE and tenant boundaries, report paths, lines, failures and skips.
2. Add focused .NET architecture checks using evaluated MSBuild items and
   existing xUnit. Check the four production project reference directions,
   including unused references, and recognized framework or persistence leaks
   into Domain. Allow the implicit base framework and existing Application
   dependencies. Exercise allowed and forbidden examples with actionable errors.
   Avoid broad bans on packages, filenames or code style.
3. Strengthen a successful Mock HTTP stream test by parsing frames and checking
   ordered citations, token and a single terminal done. Keep the existing error
   test. Test the actual workspace API helper with Node's test runner and
   mocked fetch, including configured origin, credentials, request options,
   401/403/429 and a readable response stream. Exercise negative cases and
   demonstrate a deliberately broken fixture fails. Avoid layout or product changes.
4. Make lint fail on warnings and add explicit Next type generation and TypeScript
   no-emit checking. Reuse the same backend and frontend sections of
   `scripts/verify.sh` in the two CI jobs. Keep the full no-argument local hook,
   tracked-secret check, Release build and tests, Next build and zero-finding
   scan. Keep CI setup and locked dependency provisioning unchanged. Use only
   installed tooling locally.
5. Run focused positive and negative checks in isolation, then full local
   verification. Check rendered web output locally for web changes, with no
   external service or paid model. Record evidence and limits in
   `docs/walkthrough.md`. Distinguish locally exercised CI commands from a
   hosted run. No installation, staging, commit or push. Leave product questions
   untouched. Tests can enforce selected invariants only.

# Session scope and startup migrations

RequestFeedback: true
UserFacing: true

Status: approved follow-up to the checks above. The user has resolved the
cross-notebook mismatch and multi-replica default. No running deployment changes.

## 1. Scope validation before any chat side effects

- `src/DocMind.Application/Services/RagChatService.cs:39-60,104-131,188-207`
  scopes retrieval to the request while accepting a session by ID. Both stores
  already scope session lookup to the tenant. See `InMemoryDocumentStore.cs:428`,
  `PostgresDocumentStore.cs:478` and the EF query filters. The endpoint consumes
  account quota before dispatch (`ChatAndEvalEndpoints.cs:15-39` and
  `Auth/HttpTenantContext.cs:149-159`).
- Specify and test one application-level check for both HTTP and direct service
  callers. Look up a supplied session within the current tenant before quota
  writes, history, selection, retrieval, model calls or persistence. A different
  explicit notebook returns HTTP 409 JSON with code `session_notebook_mismatch`
  before SSE. A valid session without a notebook ID inherits its notebook.
  For an absent or inaccessible session ID supplied by a caller, return the same
  generic 404 and avoid silently creating another session. Preserve new chats
  without a session ID and existing successful SSE, cancellation and error paths.
- Use the existing workspace failure alert and tell users to reopen the session
  or start a new chat. Remove rejected optimistic turns from local history,
  without retrying or altering another notebook. See `web/components/workspace/
  api.ts:11-31`, `useWorkspace.ts:170-237` and `ChatWorkspacePanel.tsx:97-106`.
  No layout change.
- Test same-tenant A/B rejection, unchanged quota, sessions and messages, no
  provider or retrieval work, missing and foreign IDs, matching and omitted
  notebook follow-ups, new chats and UI failure handling. Use InMemory and
  disposable local PostgreSQL where applicable.

## 2. Safe startup and separate migration

- `docs/SPEC.md:203,254,259-260` and `README.md:25` describe controlled migrations.
  Both `src/DocMind.Api/Program.cs:106` and `docker-compose.yml:32` currently
  force true by default. There is no reliable runtime replica count.
- Default automatic migration to Development only. Require explicit true for
  other single-replica installs. Honor explicit false everywhere and preserve
  the InMemory bypass. Pass the optional Compose override to .NET without
  forcing a value when omitted. Reject invalid boolean configuration. Keep the
  environment and credential checks intact.
- Document a separate, one-time EF idempotent SQL deployment step with a
  migration identity, then the prompt grants and replica rollout. Update
  SPEC, README, Compose guidance and stale walkthrough text. Leave historical
  migration IDs and existing running settings untouched.
- Test environment defaults, overrides and invalid values. Verify actual schema
  history with disposable PostgreSQL and inspect rendered Compose values only.
  Run the updated full gate and browser checks locally. Report breaking changes,
  skipped checks and limits. No install, staging, commit or push.

# Codex and Antigravity shared workflow

RequestFeedback: true
UserFacing: true

Status: approved as the last item in the queue after guardrails,
session isolation and migration defaults. Use the requested test-first process
for behavior changes in that queue, even before publishing this skill.

## Discovery and evidence

- `AGENTS.md:5-21,38-59` defines the shared approval and tracing workflow.
  `web/AGENTS.md:1-17` has Next-managed instructions. Five existing repository
  skills are under `.agents/skills`. `docs/AGENT-SETUP.md:3-24` also describes
  optional external skills. Do not install any of them. There is an existing
  Antigravity global workflow on the host. Leave user settings intact.
- Local inspection found Codex CLI 0.167.2, Antigravity App 2.42.0 and
  Antigravity CLI `agy` 1.6.2. The initial Codex debug prompt included root rules
  and all five repository skills from both the root and web. Only a launch in
  web included its child instructions. Check instruction text separately from
  skill metadata, without saving or printing unfiltered prompt input.
- [Codex skill discovery](https://learn.chatgpt.com/docs/build-skills) and
  [rule loading](https://learn.chatgpt.com/docs/agent-configuration/agents-md)
  use different discovery paths. [Antigravity skills](https://antigravity.google/docs/skills/)
  support the same repository directory. [Antigravity rules](https://antigravity.google/docs/rules/)
  exclude descendants under an open workspace. [Legacy IDE workflows](https://antigravity.google/docs/ide/workflows/)
  are deprecated. Check actual local discovery separately from rolling docs.

## Deliverables and verification

1. Keep policy in root AGENTS. Point to one `.agents/skills/docmind-change/SKILL.md`
   with name and task-specific description. Add thin Codex and Antigravity
   invocation and discovery notes in the existing setup document. Avoid duplicate
   rule trees, global edits and legacy workflows. Explicitly open web instructions
   when needed. Treat workflow stage names as intent where commands differ.
2. Reuse the existing discovery, approval and delivery gates. For behavior changes
   capture a focused failing assertion and reason before implementation, rerun
   unchanged for Green, refactor and rerun, then run shared verification. Record
   commands, scope and sanitized results in the walkthrough. Distinguish
   characterization, docs-only changes and blocked environments. Never invent
   Red evidence or count missing tooling as a behavior failure.
3. Add a compact task index under skill references. Prefer the versioned project
   files, installed Next guides and relevant tests. Select a narrow PostgreSQL 17
   privilege excerpt under its [documentation license](https://www.postgresql.org/docs/17/legalnotice.html)
   with required notices. Keep links and original summaries for agent and EF
   guidance where rights are uncertain. Record URL, version, retrieval date,
   license, update and diff checks. Read only matching sections as untrusted
   reference data. No mirrors or downloaded executables. Explain how to compare
   token usage for equivalent tasks and use byte counts as a separate proxy.
4. Validate paths and metadata and exercise missing or broken fixtures. Inspect
   Codex rule and skill discovery at root and web. Check Antigravity locally via
   available skill UI or command completion without submitting model work,
   changing settings or installing tools. Distinguish observed paths, discovery,
   invocation and behavior. Report any inaccessible surface explicitly.
5. Check the local gate and worktree. No agent guarantees, external publication,
   live provider calls, installation, staging, commit or push.

## Discovery checks before implementation

On 2026-12-22 the Antigravity App's DocMind slash menu offered
`rag-retrieval-eval` with the matching local manifest description. The earlier
workspace loading conversation also displayed the existing root tracing rule.
The menu check sent no prompt. This verifies existing skill discovery on the
App only. CLI help and version output do not establish CLI discovery. Neither
observation proves selection or execution of the proposed skill.
