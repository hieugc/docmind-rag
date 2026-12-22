# Phase v3.0a walkthrough

Phase v3.0a adds hybrid PDF OCR, XML and legacy Word ingestion, bounded OpenXML processing, OCR quotas, and operational health probes.

- Hybrid PDFs keep native text and separate figure chunks. Figure chunks store the source page, bounding box and figure index. Per-page Re-OCR replaces OCR chunks and preserves native chunk IDs. Set `Ingestion:PdfLayoutMode` to `LayoutSidecar` with a Docling conversion URL in `Ingestion:PdfLayoutSidecarUrl`, or to `FullPageVision` with Poppler installed. `HybridPdfPig` is the default.
- XML segments carry exact position-aware XPath and preserve attributes and text. The reader prohibits DTDs and external resolution. Legacy `.doc` conversion requires `soffice` and uses an isolated profile, a 15-second process deadline, and two concurrent conversion slots. DOCX and XLSX have entry, expanded-byte, and compression ratio limits.
- OCR limits default to 30 distinct pages per file and 100 paid page requests per tenant per UTC day. Paid Vision calls batch eligible images on a page. Cached pages do not consume daily allowance. Provisioned accounts may have lower limits.
- `/health/live` and `/health/ready` are public. PostgreSQL readiness requires connectivity and the installed `vector` extension. `Persistence:AutoMigrateOnStartup` defaults to `true`. Set it to `false` when applying migrations in a deployment step.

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
