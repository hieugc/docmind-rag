# DocMind RAG

[![CI](https://github.com/hieugc/docmind-rag/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/hieugc/docmind-rag/actions/workflows/ci.yml)

DocMind is a document research workspace with scoped retrieval, verifiable citations, and tenant-isolated storage. It uses ASP.NET Core 10, PostgreSQL 17 with pgvector, and Next.js 16.

## Product showcase

![DocMind RAG v3.1 Feature Showcase](docs/images/docmind-showcase.gif)

- **[Full 1080p Silent Walkthrough (MP4, 86s · 7.2 MB)](docs/images/docmind-showcase.mp4)** — reproducible headless Chrome CDP + FFmpeg recording via [`scripts/record_showcase.mjs`](scripts/record_showcase.mjs)
  - `0:00` **4-Layer Architecture & Stack** ([`docmind-architecture.html`](docs/diagrams/docmind-architecture.html))
  - `0:04` **Cross-Route Upload Queue & Header Badge** (`Live Upload Queue` 4-file upload + `<GlobalUploadBadge />` persistence across `/manage`)
  - `0:14` **`LayoutDecoupledVision` & OCR Inspector** ([`docmind-pdf-ingestion.html`](docs/diagrams/docmind-pdf-ingestion.html), `180°` scan recovery, Form 1040 `XY-Cut` vs ONNX & HTML `<table>` trace)
  - `0:29` **Adaptive 3-Tier RAG & Citations** ([`docmind-rag-workflow.html`](docs/diagrams/docmind-rag-workflow.html), Form 1040 bbox auto-scroll, Tier-1 natural-language SQL totals, scoped Tier-2 XML XPath, Layer-1 TEI `MinScore` Hard Abstention)
  - `1:03` **Studio Mindmap, Audio Overview & Notes** (`Pin to Note`, Mermaid mindmap, two-host Audio script with Web Speech fallback)
  - `1:14` **Calibrated Eval, Settings & Account Quotas** (`76.0%` Recall@5 · `84.6%` Citation Accuracy · `90.0%` Faithfulness · `100%` Judge Coverage, decoupled providers, `demo.showcase@docmind.local`)
- **[Live Test V4 Zero-Overlap 5-Case E2E Walkthrough (MP4, 720p · 231s · 3.13 MB)](docs/images/live-test-v4-walkthrough.mp4)** — 173-frame browser verification across 5 fresh domains (`35` files, `0` SHA-256 overlap with V1/V2/V3; `8` isolated accounts): Wave 1/2A/2B/2C/3 fixes (`0.0%` TEI fallback across 36 live queries, `44 ms` 6/6 Pure Overview, `F5` session restore), `N1.1` Custom Eval JSON UI, `N1.2` `30/20/30` OCR page caps, `N2` Evidence badges, `N3` `Fast`/`Auto` toggle, `N4` Adaptive Chunking, `N5` 6-tool read-only MCP (`0` DB writes), `N6` Entities UI & PageIndex, and `N7` Web Sync SSRF guard + idempotent re-sync.
- **[Live Test V3 Zero-Overlap E2E Walkthrough (MP4, 720p · 112s · 1.58 MB)](docs/images/live-test-v3-walkthrough.mp4)** — 84-frame browser verification across 4 brand-new domains (`23` fresh files, `0` SHA-256 overlap with V1/V2: multi-currency `EUR`/`JPY` FX, `VNI-Times`, skewed/180°/blurred scans & `.png` inline preview, `IRS Form SS-4`, `arXiv ReAct`, `NIST CSF 2.0`, 6 Solar EPC OCR edge cases, and Admin `/manage`)
- **Verified Demo API Cost (`Dec 2026` OpenAI Ledger):** **`$0.85`** total spend across **`1,574,930` tokens** and **`1,091` requests** (`gpt-4.1-mini` Chat/Vision OCR + `text-embedding-3-small`, `6.8%` prompt cache hit rate; stage/text SHA-256 caching + Tier-1 SQL + Layer-1 TEI abstention + pre-Stage-1 `1..20` PDF page capping).

## Run the demo

For the PostgreSQL prompt registry, see the [operator runbook](docs/prompt-operations.md).
It covers initial grants, runtime secret injection, comparison and rollback with the deployed binary.

```bash
docker compose --profile full up --build
```

Open [the workspace](http://localhost:3000). Use **Load sample documents** or drop in your own files. The demo uses Mock AI and local object storage. The browser API is on port 5080. Compose waits for the database and the API’s `/health/ready` check before starting the web app.

<details>
<summary>Optional services and settings</summary>

- **PostgreSQL only** — `docker compose up -d db`.
- **MinIO** — `docker compose -f docker-compose.yml -f docker-compose.minio.yml --profile full up --build`. The override builds the pinned upstream MinIO release and initializes the demo bucket.
- **Legacy Word** — Set `DOCMIND_INSTALL_LIBREOFFICE=true` for `.doc` conversion.
- **PDF ingestion** — Single fail-fast `LayoutDecoupledVision` pipeline (Poppler rasterization -> DocLayout-YOLO ONNX -> XY-Cut ordering -> batched Vision OCR -> `MarkdownAwareTextChunker`). Set `DOCMIND_INSTALL_POPPLER=true`, mount `doclayout_yolo.onnx` (`Ingestion__LayoutModelPath`), and configure a real Vision provider for PDF ingestion. Existing indexed versions are not automatically reprocessed.
- **Ports and API origin** — Set `DOCMIND_DB_PORT`, `DOCMIND_API_PORT`, or `DOCMIND_WEB_PORT` as needed. `DOCMIND_PUBLIC_API_URL` is the browser-visible address and is baked into the web image at build time.
- **Deployment** — Use [`docker-compose.prod.yml`](docker-compose.prod.yml) (`ASPNETCORE_ENVIRONMENT=Production`, `Auth__Mode=Enforced`, `Persistence__AutoMigrateOnStartup=false`, `Api__TrustCloudflareHeaders=true`, and optional `cloudflared` under `--profile tunnel`). Supply `DOCMIND_DB_PASSWORD`, `DOCMIND_SIGNING_KEY`, `DOCMIND_ADMIN_API_KEY`, `DOCMIND_PUBLIC_API_URL`, `DOCMIND_PUBLIC_WEB_URL`, and `CLOUDFLARE_TUNNEL_TOKEN` via environment, apply [PostgreSQL migrations](#postgresql-migrations) first, then start:
  ```bash
  docker compose -f docker-compose.yml -f docker-compose.prod.yml --profile full --profile tunnel up -d --build
  ```
- **API reference** — OpenAPI and Scalar are available in Development. Outside Development, set `OpenApi__Enabled=true` on the API or `DOCMIND_OPENAPI_ENABLED=true` in Compose to expose `/openapi/v1.json` and `/scalar/v1`.

</details>

For local source development, use .NET 10, Node.js 22.13 or later, Docker PostgreSQL (`pgvector/pgvector:pg17`), and the [pinned pnpm version](web/package.json). Start the database and set local overrides using [`.env.example`](.env.example), then run the API and web in separate terminals.

```bash
DOCMIND_DB_PORT=5434 docker compose up -d db
dotnet run --project src/DocMind.Api -- --Ai:Provider=Mock
```

```bash
cd web
pnpm install --frozen-lockfile
pnpm dev
```

## Public demo on Cloudflare

The Worker serves the static Next.js export, handles `/api/library/*` on Cloudflare
and proxies other same-origin `/api/*` and `/health*` requests to DocMind.Api.
The browser sends its session cookie to the
Worker. With no configured origin or an unreachable tunnel, the UI offers email
contact and API requests return `503 DEMO_OFFLINE`. A live API can still report
`503 OCR_ENGINE_UNAVAILABLE` independently.

### Hỏi đáp tài liệu

[Open the Vietnamese library](https://docmind-rag.hieu-phamgc.workers.dev/hoi-dap-tai-lieu)
to ask questions without running the local API. The public landing page links to
an email request. A library code grants read-only access to six demo sources
and their excerpts. It cannot open a workspace. Workspace credentials do not
unlock this library.

Run these commands from the repository root with the authorized Wrangler account.
The first issues a seven-day code (1–30 days allowed). Save the returned `id`
for revocation and share only the `code` privately with the recipient.

```bash
node cloudflare/scripts/library-invite.mjs issue 7 --remote
node cloudflare/scripts/library-invite.mjs revoke <id> --remote
```

Each code allows 20 questions per UTC day, subject to 50 questions per day
across all codes. Each accepted request counts, including unsuccessful searches.
Sessions last at most 24 hours and end when a code expires or is revoked.
D1 stores code and session hashes and daily usage records. It keeps no message
history. The page keeps completed turns in memory until a reload, source change,
new conversation or logout. It sends up to four recent questions and answers
(500 and 800 characters each) to Workers AI to resolve follow-ups. Stopping a
reply restores the question and leaves that turn out of subsequent context.
An accepted request still counts against quota.

`POST /api/library/ask` accepts `question`, optional `document` and optional
`history` (an array of question/answer pairs). JSON remains the default.
`Accept: text/event-stream` requests sources, text deltas and a final `done`.
An error or missing `done` means the reply was interrupted.
Recognized catalog and financial aggregates use D1 directly. Other searches
combine D1 FTS5 and multilingual BGE-M3 vectors using reciprocal rank fusion.
The Worker checks vector hits against current D1 content and scope, reranks
candidates and returns up to five excerpts. Some fields are extracted directly.
Workers AI generates other answers from the excerpts. Check cited text before
using an answer, especially when retrieval is degraded. Avoid private information.
Review [Workers AI usage](https://developers.cloudflare.com/workers-ai/platform/pricing/)
and [Vectorize usage](https://developers.cloudflare.com/vectorize/platform/pricing/).

To refresh the sample snapshot, review the allowlist and run the following
commands from the repository root. The export reads the local Admin demo
notebook with PostgreSQL read-only access, omits flagged OCR chunks and exports
selected spreadsheet columns and XML fields. Inspect the generated SQL for
private information before import. It replaces the library passages and sales
rows while retaining invite and session tables. Keep the file outside Git and
the public web build. Use `--local` instead of `--remote` for an isolated rehearsal.

```bash
snapshot="$(mktemp -d)/library.sql"
python3 cloudflare/scripts/export-library.py > "$snapshot"
less "$snapshot"
pnpm --dir cloudflare exec wrangler d1 execute docmind-demo-library --remote --file library.sql
pnpm --dir cloudflare exec wrangler d1 execute docmind-demo-library --remote --file "$snapshot"
```

After a remote import, run `node cloudflare/scripts/index-library.mjs --remote`
and check `pnpm --dir cloudflare exec wrangler vectorize info docmind-library-v1`
after asynchronous indexing completes. This step uses Workers AI and Vectorize
quota. For initial provisioning only, create a 1024-dimensional cosine index and
its string metadata index on `document` before inserting vectors. Reindexing the
same snapshot upserts the same IDs. Changed or removed passages leave stale
vectors that are rejected at read time but still use storage and candidate slots.
For a replacement dataset, build a fresh index and switch the binding after validation.

### Build and check locally

Use Node 22.13+ and pnpm 12.4.2 from the repository root.

```bash
pnpm --dir web install --frozen-lockfile
pnpm --dir cloudflare install --frozen-lockfile
pnpm --dir web build:cloudflare
pnpm --dir cloudflare typegen
pnpm --dir cloudflare typecheck
pnpm --dir cloudflare test
pnpm --dir cloudflare build:check
pnpm --dir cloudflare exec wrangler dev --local --port 3000
```

Open `http://localhost:3000/login`. To use a local API, copy
[`.dev.vars.example`](cloudflare/.dev.vars.example) to `cloudflare/.dev.vars` and
restart Wrangler. Keep that local file untracked. The export clears
`NEXT_PUBLIC_API_URL` and `NEXT_PUBLIC_DEV_ADMIN_KEY` for this build only.
The default Next.js build keeps its existing API configuration.

### Publish and operate a demo

1. Use a dedicated demo database and storage root. Apply the
   [migrations](#postgresql-migrations) and configure [PDF processing](#pdf-processing-and-recovery).
   Set `ASPNETCORE_ENVIRONMENT=Production`, `Auth__Mode=Enforced`,
   `Api__TrustCloudflareHeaders=true` and `Api__MaxUploadBytes=52428800`.
   Inject unique `Auth__SigningKey` and `Auth__AdminApiKey` values at runtime.
   Bind the API to `http://127.0.0.1:5080`. Keep account file limits below the
   request limit to allow multipart overhead. The ingestion limit also applies.
2. Use a [named Cloudflare Tunnel](https://developers.cloudflare.com/tunnel/)
   pointing to that API. Export `DOCMIND_PUBLIC_TUNNEL_URL=https://your-tunnel.example.com`
   with the actual HTTPS hostname and no trailing slash. Without this variable
   the launcher starts a temporary `cloudflared` child, suitable for non-streaming
   checks only. [Quick Tunnels do not support SSE chat](https://developers.cloudflare.com/tunnel/get-started/quick-tunnels/).
3. Run `bash scripts/start_public_demo.sh --check` before publishing. It checks
   Compose PostgreSQL (or `pg_isready` with `PGHOST` and `PGPORT`), local
   production settings, anonymous rejection and readiness without opening a tunnel.
4. **Remote changes require explicit approval.** Authenticate Wrangler against the
   intended account and deploy with `pnpm --dir cloudflare exec wrangler deploy`.
   Run `bash scripts/start_public_demo.sh` to verify the tunnel and set
   `TUNNEL_ORIGIN_URL`. Both start and stop use [Wrangler secret updates](https://developers.cloudflare.com/workers/configuration/secrets/),
   which publish a Worker version. Check the deployed URL with an upload and a
   streamed answer. Keep the API and tunnel running throughout the session.
5. Run `bash scripts/stop_public_demo.sh` to replace the origin with the disabled
   value `offline`. The Quick Tunnel launcher terminates its own child.
   Stop a separately managed named connector separately if its hostname should
   also go offline. Confirm the Worker returns `503 DEMO_OFFLINE`.

### Temporary accounts and retention

Use `/login?tab=admin&next=/manage?tab=accounts` to provision a Recruiter.
Users sign in at `/login` or redeem a token at `/invite`. They can upload,
chat, use Studio and notes, and read citations. Management, evaluation, chunk
editing and page OCR controls require Admin privileges in Enforced mode.

**Purge Data permanently deletes workspace contents and files.** The Admin
endpoint `DELETE /api/admin/accounts/{id}/data` retains the account, its current
access state and numeric usage totals. Append `?revoke=true` to revoke access too.
Quiesce uploads and writes before a manual reset. Admin and demo tenants are protected.

In Enforced mode, expired accounts lose access immediately. Cleanup runs at
startup and every `Auth__ExpiredAccountCleanupIntervalMinutes` (default 60).
The default `Auth__ExpiredAccountPurgeGraceHours=24` allows renewal before
purge. Set it to 0 for deletion on the first eligible pass. This applies to
existing expired Recruiters as soon as the updated API starts. Review their
expiration dates before rollout. Storage failures after the database commit
can leave pending files. Check cleanup logs and retry failed manual resets
before reopening an account.

## PDF processing and recovery

PDF ingestion uses a single fail-fast `LayoutDecoupledVision` pipeline:
`PdfPig` (page geometry & rotation only) -> Poppler (`pdftoppm -scale-to 2000`) ->
`OnnxDocLayoutDetector` (`doclayout_yolo.onnx`, with `180°/90°/270°` layout recovery on
empty upright detections and `abandon`/`header`/`footer` removal) -> `XyCutReadingOrder`
-> optional `HighDpiRegionScalePx` (`<= 3200px`) crop for `table`/`isolate_formula`
-> granular SHA-256 cache (`task:version:hash:mimeType:regionType:bytes`) ->
`PromptTask`-grouped `VisionLlmOcrService` (up to `MaxRegionsPerBatch=6`) ->
deterministic `OcrQualityValidator` (+ opt-in `VisionOcrEscalation`) ->
`MarkdownAwareTextChunker`. Non-admin accounts truncate PDFs at pages `1..MaxOcrPagesPerFile` (`20`)
before Stage 1, tracking `OriginalPageCount` vs `IndexedPageCount` and cumulative
account OCR quotas.

If the real Vision AI provider (`OpenAI`, `Gemini`, or `Ollama`), `doclayout_yolo.onnx`,
or `pdftoppm` is missing or misconfigured outside automated tests, `/health/ready` and
PDF uploads fail fast with HTTP `503` (`OCR_ENGINE_UNAVAILABLE`) instead of falling back
to embedded text or Mock OCR. Version per-region Vision prompts (`ocr.vision`,
`ocr.vision.text`, `ocr.vision.table`, `ocr.vision.formula`, `ocr.vision.figure`)
through [the operator CLI](docs/prompt-operations.md).

Workspace and Manage display an `OCR_ENGINE_UNAVAILABLE` banner when readiness reports
`503`, and show live page progress plus `layoutStats` (`ocrRegionsProcessed`,
`discardedNoiseRegions`, `ocrCacheHits`, `duplicateSegments`) while polling.
For a durable upload retain the returned `jobId`. Check `GET /api/jobs/{jobId}` with
the same session. `reviewPages` contains one-based page numbers. Even at 8/8 the worker
may still be embedding. Wait for `Ready`. After a worker interruption, PostgreSQL
and shared durable object storage let a new lease reuse validated pages.
A page interrupted before its checkpoint can incur repeat work and cost.
Failed jobs are terminal. Back up PostgreSQL and object storage together.
Checkpoints are temporary and cannot restore a lost original or database.

To apply changed settings to an existing **active** source, send an authenticated
`POST /api/documents/{id}/reprocess` with no body. It queues a new version
using the verified original. Follow the returned job as above. The prior
version stays searchable until publication. Resolve an existing replacement
or missing original before retrying a 409. A normal duplicate upload still
deduplicates. Reprocessing can incur new provider charges and creates new
chunks from the original, without carrying over manual chunk edits.

### Retrieval options

- `Rag__FullContextMaxTokens=40000` enables the Full-Context Fast Path when all
  active scoped chunks fit within the token budget, bypassing vector/FTS Top-K truncation
  and reranking while preserving reading order and `bbox` citations.
- `Embedding__ContextualPrefix=true` adds file, page and section to embedding
  inputs, including edits and re-OCR. Reprocess existing versions for consistency.
- `Rerank__Provider=None|Llm|CrossEncoder` overrides the legacy enabled switch.
  CrossEncoder requires the full `Rerank__Endpoint` and `Rerank__Api` of
  [tei](https://huggingface.co/docs/text-embeddings-inference/en/quick_tour#re-rankers),
  [jina](https://jina.ai/reranker/) or
  [cohere](https://docs.cohere.com/reference/rerank). For Apple Silicon / ARM64 hosts,
  start the bundled TEI service (`csylabs/bge-reranker-v2-m3-int8-onnx`) via
  `docker compose --profile rerank up -d tei`. Set `Rerank__MinScore` (e.g. `0.008`
  for TEI) to enable **Layer-1 Hard Deterministic Abstention** when zero passages clear
  the score cutoff (while still checking `IsBroadQuery` document summaries). Set
  `Rerank__Model` for Jina or Cohere; TEI uses its served model. Only enable a service
  authorized to receive queries and candidate text, inject `Rerank__ApiKey` at runtime
  if required, and adjust `Rerank__TimeoutMs` (default `2000` ms). On failure the
  original hybrid ranking is retained. See [Compose settings](docker-compose.yml)
  and [source examples](.env.example).
- `RagChatService.BuildMessages` places `<reference_data>` (`<source index="N">` flat XML
  with surgical closed-tag escaping) directly after the system prompt for cross-provider
  prefix caching, paired with `StreamingCitationFilter` (stripping `[0]` and `[k > N]`
  in live chat while preserving raw eval outputs for `GroundingJudge`) and
  Two-Stage Vector Topic Routing (`RouteDocumentScoresAsync` over root `Category`/`Tags`
  plus summaries when scoped documents > 3).
- CJK lexical search works without extensions. If `pg_trgm` is already
  available when applying `OptionalCjkTrigrams`, the migration builds a GIN
  index. Plan for disk space and write locks on large installations.
  Installing the extension later requires a separately planned index build.
  A short substring or small table can still use a sequential scan.

## Workspace

The source tree selects whole documents or individual branches. Chat cites the exact page, figure, spreadsheet rows, or XML XPath. The PDF viewer shows the cited bounding box and supports per-page re-OCR and chunk editing.

![Knowledge tree, scoped chat, and PDF source viewer with a highlighted figure and re-OCR controls](docs/images/tree-pdf-source.png)

Studio generates briefing docs, FAQs, study guides, Mermaid mindmaps, and two-host Audio Overviews. You can jump through the transcript, save an answer as a note, and pin the note back into the notebook as an indexed source.

![Studio mindmap, two-host Audio Overview transcript, and saved notes](docs/images/studio-audio.png)

Evaluation at `/manage?tab=eval` displays six KPIs, comparable pipeline runs, and case-level evidence.

![Evaluation dashboard with six KPIs and the three Ollama benchmark pipelines](docs/images/evaluation-dashboard.png)

## Architecture

Interactive standalone diagrams (validated offline/browser views backed by source references):

- [DocMind RAG System Architecture](docs/diagrams/docmind-architecture.html)
- [3-Tier Adaptive RAG & Grounding Workflow](docs/diagrams/docmind-rag-workflow.html)
- [LayoutDecoupledVision PDF Ingestion Workflow](docs/diagrams/docmind-pdf-ingestion.html)

```mermaid
flowchart LR
    UI["Next.js 16 Workspace & Manage UI"] -->|REST, SSE, session cookie| API["ASP.NET Core 10 API + TenantAuth"]
    API --> RAG["3-Tier RAG, Studio & GroundingJudge"]
    API --> WORKER["DurableIngestionWorker (SKIP LOCKED)"]
    RAG --> TEI["Opt-in Cross-Encoder (TEI / Jina / Cohere)"]
    RAG --> AI["OpenAI / Gemini / Ollama (3-Role Router)"]
    WORKER --> AI
    RAG --> DB[("PostgreSQL 17: pgvector, ltree, unaccent FTS, docmind_prompts")]
    WORKER --> DB
    WORKER --> STORAGE[("Tenant-scoped Local or S3 object storage")]
```

- **Ingestion** enforces `LayoutDecoupledVision` for PDFs (geometry-only `PdfPig`, Poppler `2000px` rendering, DocLayout-YOLO ONNX with `180°/90°/270°` orientation recovery, `HighDpiRegionScalePx` up to `3200px` for tables/formulas, `OcrQualityValidator`, and opt-in `VisionOcrEscalation`), plus namespace-aware XML XPath, DOCX, optional LibreOffice `.doc`, spreadsheets, Markdown, text, and images. Magic-byte validation, XXE/Zip-Bomb guards, pre-Stage-1 page truncation (`1..MaxOcrPagesPerFile`), and cumulative OCR quotas apply before dispatch.
- **Retrieval** routes queries across Tier-1 SQL (`StructuredTableQueryService` with natural-prose fallback), Tier-2 Full-Context (`<= 40k` tokens), and Tier-3 Two-Stage Vector Topic Routing (`Category`/`Tags` + root summaries) merged with `pgvector` HNSW cosine and Cascading 2-Tier `immutable_unaccent` GIN FTS (`ts_rank_cd`) via boosted RRF, optional ARM64 TEI Cross-Encoder (`MinScore` Hard Abstention + `IsBroadQuery` summary rescue), prefix-cached `<reference_data>` streaming, and `StreamingCitationFilter`.
- **Persistence** keeps originals, Stage 1–4 artifacts, and page crops under tenant-scoped keys. Version replacements publish atomically (`IsActive`), `FOR UPDATE SKIP LOCKED` renewable leases drive concurrent ingestion, and `DocumentTreeSummaryWorker` yields whenever active ingestion leases run.
- **Isolation & Cost Control** enforce `TenantAuthMiddleware` (`Enforced` / `DemoBypass`), two-way account disable/re-enable/TTL extension (`PATCH /api/admin/accounts/{id}`), non-admin soft-delete enforcement, `account_daily_usage` token telemetry, and `/health/live` + fail-fast `/health/ready`.

## Reproducible benchmark

The v3.0 release baseline uses eight frozen questions over the two bundled Markdown files, with top K = 3, one warm-up case per pipeline, and real Ollama models `qwen2.5:1.5b` and `qwen3-embedding:4b` on PostgreSQL. Retrieval time covers search, reranking, and expansion when applicable.

| Pipeline | Recall@3 | MRR | Avg retrieval | Faithfulness | Citation accuracy | Judge coverage | Reranked / fallback |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Vector-Only | 100% | 1.0000 | 13.75 ms | 100% | 60% | 5/8 | disabled |
| Hybrid RRF | 100% | 1.0000 | 17.62 ms | 87.5% | 50% | 4/8 | disabled |
| Tree + Hybrid RRF + LlmReranker | 75% | 0.4583 | 732.12 ms | 100% | 33.3% | 3/8 | 8/8 · 0/8 |

On these short documents, Vector-Only and Hybrid RRF ranked the labelled passage first for every question. The tree pipeline was slower and ranked the labelled passage less reliably. Grounding averages include only the cases the judge could score. [Raw runs and corpus hashes](docs/benchmarks/v3.0-ollama.json)

The audit follow-up recovered both missed broad questions. Overall TreeRerank Recall@3 stayed at 62.5% in the fresh before-and-after comparison, and MRR fell from 0.3958 to 0.3333. [Follow-up evidence and scored-case coverage](docs/walkthrough.md#v30-audit-fixes)

To reproduce, pull both models into Ollama and run the API against a disposable PostgreSQL database with the Ollama settings in [`.env.example`](.env.example). Set `Rerank__Enabled=true` and `Rerank__TimeoutMs=20000`. Start the API in Development with `Auth__Mode=DemoBypass`, then run:

```bash
python3 scripts/benchmark.py --api http://localhost:5080 --out /tmp/docmind-benchmark.json
```

The script creates a fresh notebook, seeds the same files, waits for tree summaries, runs each pipeline, and checks all three reports against persisted `EvalRun` records. [Benchmark script](scripts/benchmark.py)

### Multi-format suite

`--suite smoke` is the default and runs the eight original Markdown questions. `--suite multiformat` uploads five synthetic files through normal ingestion. It compares the same three pipelines at top K = 3 on a five-chapter manual, a hybrid PDF with an image, a 36-row workbook, namespaced XML, and accented Vietnamese text. It also checks the exact spreadsheet results and row citations, PDF figure provenance, XML XPath, and Vietnamese citations through the chat API. [Fixtures](docs/sample-docs/benchmark-v3)

To reproduce the live run, start Ollama on port 11434. Run these commands from the repository root using a disposable PostgreSQL instance:

```bash
ollama pull qwen2.5vl:3b
ollama pull qwen3-embedding:4b
cat > /tmp/docmind-benchmark.Modelfile <<'EOF'
FROM qwen2.5vl:3b
PARAMETER num_ctx 3072
PARAMETER num_batch 64
PARAMETER num_gpu 0
PARAMETER temperature 0
EOF
ollama create docmind-benchmark-vision:cpu -f /tmp/docmind-benchmark.Modelfile
DOCMIND_DB_PORT=55435 docker compose -p docmind-multiformat up -d db
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:15086 \
  ConnectionStrings__DefaultConnection='Host=127.0.0.1;Port=55435;Database=docmind;Username=docmind;Password=docmind_dev_password' \
  Auth__Mode=DemoBypass Persistence__UseInMemoryStore=false Persistence__AutoMigrateOnStartup=true \
  Storage__Provider=Local Storage__LocalRoot="$(mktemp -d)" \
  Ai__Provider=Ollama Ai__ApiKey=ollama Ai__BaseUrl=http://127.0.0.1:11434/v1 \
  Ai__ChatModel=docmind-benchmark-vision:cpu Ai__EmbeddingModel=qwen3-embedding:4b \
  Ai__EmbeddingDimensions=1536 Ai__RequestEmbeddingDimensions=true \
  Rerank__Enabled=true Rerank__TimeoutMs=20000 \
  dotnet run --project src/DocMind.Api --configuration Release --no-launch-profile
```

Once `/health/ready` returns `200`, run the suite in a second terminal:

```bash
python3 scripts/benchmark.py --suite multiformat --api http://127.0.0.1:15086 \
  --out /tmp/docmind-multiformat.json
```

The report includes provider/model names, fixture hashes, and judge coverage. Unscored judgments appear as `null`.

The 13-question live Ollama run used `docmind-benchmark-vision:cpu` (Qwen2.5-VL 3B) and `qwen3-embedding:4b`. All six functional checks passed.

| Pipeline | Recall@3 | MRR | Avg retrieval | Judge coverage | Reranker fallback |
| --- | ---: | ---: | ---: | ---: | ---: |
| Vector-Only | 76.9% | 0.6795 | 18.38 ms | 1/13 | Disabled |
| Hybrid RRF | 92.3% | 0.8462 | 18.77 ms | 2/13 | Disabled |
| Tree + Hybrid RRF + LlmReranker | 92.3% | 0.8846 | 19,451.15 ms | 1/13 | 11/13 |

Retrieval latency includes reranking when enabled. Most reranker calls fell back in the CPU run, and judge coverage was low across all three pipelines. [Raw multi-format results](docs/benchmarks/v3.0.1-multiformat-ollama.json)

### 10-document OpenAI & TEI ARM64 benchmark (`corpus-10-golden`)

`--suite corpus-10-golden` ingests the 12-file public multi-format corpus (Vietnamese decrees & financial reports, Attention Is All You Need math/tables, trimmed ESP32-S3 datasheet, IRS Form 1040, Japanese IPA security whitepaper, skewed & 180°-rotated scans, Financial Sample `.xlsx`, GRDC `.docx`, UBL 2.1 `.xml`), runs 25 golden queries at `topK = 5`, executes 5 SQL/XPath/FTS functional checks, and tests 5 unanswerable trap queries (`docs/benchmarks/corpus-10-golden.json`).

To reproduce on Apple Silicon (`OpenAI gpt-4.1-mini` + `text-embedding-3-small` + bundled ARM64 TEI `BAAI/bge-reranker-v2-m3` INT8 ONNX with `Rerank__MinScore=0.008`):

```bash
python3 scripts/download_test_corpus.py
docker compose --profile rerank up -d --wait tei
python3 scripts/benchmark.py --suite corpus-10-golden --api http://127.0.0.1:5080 \
  --out /tmp/corpus-10-calibrated.json
```

Calibrated A/B results (`corpus-10-result.json` before routing/prompt/TEI tuning vs `corpus-10-calibrated-result.json` with Two-Stage Topic Routing, `<reference_data>` prefix-cache ordering, `v2` prompts for `chat.answer`/`eval.grounding`/`tree.summary`, and `Rerank__MinScore=0.008`):

| Pipeline | Recall@5 (Before -> After) | MRR (Before -> After) | Faithfulness | Citation Accuracy | Citation Recall | Judge Coverage | Avg retrieval |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `VectorOnly` | `0.76 -> 0.76` | `0.5313 -> 0.4893` | `0.8581` | `0.6600 -> 0.7600` | `0.5007 -> 0.6200` | `25/25` (`100%`) | `14.56 ms` |
| `HybridRrf` | `0.68 -> 0.72` | `0.5180 -> 0.4880` | `0.8581` | `0.5900 -> 0.7400` | `0.4567 -> 0.6000` | `25/25` (`100%`) | `147.72 ms` |
| `Default` (`Tree + TEI`) | `0.68 -> 0.76` | `0.5180 -> 0.5827` | `0.9000` | `0.6667 -> 0.8456` | `0.5083 -> 0.6851` | `24/25 -> 25/25` | `4,779.24 ms` (`25/25` reranked) |

All `5/5` functional checks and `5/5` unanswerable trap queries passed (`2/5 -> 5/5`), with `0/25` false refusals (`Trap #1` `0.003475` and `Trap #3` `0.002606` triggered Layer-1 Hard Abstention; domain-adjacent traps passed via Layer-2 `chat.answer v2` refusal). [Calibrated 10-corpus results](docs/benchmarks/corpus-10-calibrated-result.json)

### Live E2E Multi-Domain Acceptance Benchmarks (V2, V3 & V4)

Beyond fixed evaluation suites, end-to-end browser stress runs validate ingestion, OCR edge cases, deterministic FX/SQL tables, streaming UX, V4 retrieval/sync/MCP capabilities, and server-side token revocation against live `OpenAI gpt-4.1-mini` + `text-embedding-3-small` + ARM64 TEI (`bge-reranker-v2-m3`) + `doclayout_yolo.onnx` + PostgreSQL 17 `pgvector`.

| Run | Commit | Corpus & Overlap | Indexing | Live Query & Edge-Case Score | Key UX / Security Gates |
| --- | --- | --- | --- | --- | --- |
| **Live V2** | `2e30098` | `21` files across 4 domains (HR/TCVN3/USD quotes, scans/password/0-byte, IRS W-9 + Lewis RAG + NIST AI RMF, 6 edge traps) | `20/20` valid `v1 Active` + `2/2` upload guards | `20/24` PASS · `3` PARTIAL · `1` FAIL (`6/6` OCR edge cases) | Surfaced `L1`–`L8` defects (all remediated in `33ff9ca` and re-verified `8/8` PASS) |
| **Live V3** ([MP4](docs/images/live-test-v3-walkthrough.mp4)) | `33ff9ca` | `23` brand-new files across 4 fresh domains (`0` filename & `0` SHA-256 collisions vs V1/V2) | `21/21` valid `v1 Active` + `2/2` upload guards *(1 batch job stalled on `0x00`, succeeded on retry)* | `21/24` PASS · `3` PARTIAL · `0` FAIL (`TTFT 539–1,747 ms`) | `7/8` V2 remediation gates PASS (`L1`, `L2`, `L4` `5/5` DB revocations, `L5` `282 ms` Stop abort, `L6` `0` literal `<br>`/`---`, `L7` auto-redirect, `L8` collapsed pills) |
| **Live V4** ([MP4](docs/images/live-test-v4-walkthrough.mp4)) | `561280c` | `35` brand-new files across 5 fresh domains (`0` filename & `0` SHA-256 collisions vs V1/V2/V3; `8` isolated accounts) | `33/33` valid `v1 Active` (`0` stalls/fails) + `2/2` upload guards + `v1 -> v2` replacement | `29/30` browser QA PASS (`6/6` Wind OCR edge cases, `7/7` Case 4, `9/9` Case 1, `8/8` Case 3) + `N1.2` `3/3` (`30/20/30`) + `N5` MCP `6/6` (`0` DB writes) | **Wave 2C `0.0%` TEI fallback (`0/36` queries)**, `Q3.1` `44 ms` `6/6` Pure Overview (`RerankMs=0`), `Q3.3` IRS 2848 `748 ms` TTFT, **Wave 3 `F5` session restore**, `Stop` `154 ms`, `N6` Entities click-to-PDF, `N7` SSRF IP+DNS block + idempotent HTTPS re-sync, `L4` `6/6` DB revocations |

**Live V4 Per-Domain Breakdown (`561280c`, `Rerank__MaxConcurrency=2`, Wave 2C compact table rerank):**

| Case | Fresh V4 Domain & Sources | Result | Verified Highlights & Honest Findings |
| --- | --- | --- | --- |
| **Case 1** | Aviation MRO & Multi-FX (`arXiv:2309.13310`, `.xlsx` with `CHF`/`AUD`/`CAD` + blank cell, mixed `VNI-Times` + `TCVN3` `.docx`, 5p catalog PDF, JP-VN PDF, SGN adjustment PDF) | **9/9 PASS** | `Q1.1a` Greeting `0 ms` + negative control `AVN-102` (`1,450 CHF`); `L1` regional totals; `L2` `CHF 28,900` + `AUD 16,700` = `129,315,000 VND` (`CAD-880` excluded); PDF↔XLSX `36.5M`; mixed `VNI+TCVN3`; Multi-SKU + Page 1 bbox; CJK JP; arXiv GRU `97.8%` / `LIME`. |
| **Case 2** | Air Cargo scans & `v1 -> v2` (3.5° skewed 2p AWB, `180°` cert, noisy `.png` weigh slip, blurred ULD PDF, password PDF, 0-byte CSV, `v1 -> v2` safety policy `.md`) | **5/6 PASS · 1 PARTIAL** | `0-byte` & password PDF guards PASS; `AWB 6,410.80 CHF`, `180°` `99.85% / 2029-03-31`, `AIR-SEAL-7702 / 11,650 kg`; `.png` inline preview (`16,120 / 1,840 / 14,280 kg`) verified when isolated *(whole-notebook planner narrowed to AWB PDF first)*; `v2 Active` (`15 km/h`, `4 lần/ngày`) cleanly replaced `v1 Archived` (`25 km/h`). |
| **Case 3** | Public standards (`IRS Form 2848`, `arXiv:2106.09685 LoRA`, `NIST SP 800-207 ZTA`, ZTA budget `.xlsx`, `.md`, namespaced `.xml`) & UX waves | **8/8 PASS** | **Wave 1** `Q3.1` Pure Overview **`6/6` files in `44 ms` (`RerankMs=0`)**; `Q3.2` Multi-Intent `3,820,000,000 VND`; **Wave 2A/2B/2C** `Q3.3` IRS 2848 `748 ms` TTFT (`0` TEI timeout, `OMB 1545-0150`, Circular 230); LoRA `10,000x/3x` + Abstract bbox; NIST+XML XPath; `L6` clean `<table>`/`<hr>`/`<ol>` + 👍 + **Wave 3 `F5` session restore**; `L5` Stop `154 ms`. |
| **Case 4 & `/manage`** | 6 Wind EPC OCR edge cases (Wave 2B VAT 10% footnote, unit shift, strikethrough `2.45B` vs `2.18B`, hidden text `940k`, blank p.2 + rotated `90°` p.3 + physical p.4 `Phụ lục W-4`, red stamp + signature + barcode + QR), 3-vendor `TURB-900X` & Admin `/manage` | **7/7 Edge PASS + Admin PASS** | **All 6 OCR traps PASS** (`WND-GEN-85` `84M/92.4M` VAT 10% rescued; `BLT-M36-HDG` triggered `Conflicting sources (1)`; `edge_v4_03` read both `2.45B` & `2.18B`; `Page 4 of 4` bbox; stamp/sign/barcode/QR exact); `TURB-900X` `Verified 9/9` + **N6 Entities tab** (`26 -> 4`) click-to-PDF; Admin `L7` redirect, `N1.2` `30/20/30` accounts, **N1.1 Custom Eval JSON** (`Recall@3: —`, `Final sources 100%`, `Facts 100%`, `Reranker Fallback 0.0%`; *finding:* `FullContext` query #4 scored `Refusals 0.0%`). |
| **Case 5 (`N1.2–N7`)** | 35p scanned handbook, `PUMP-X500` price list + addendum, `EPC-2027-V4` contract + `PL-2027-B9`, Q4/2026 financial report, MCP & Web Sync | **PASS (2 minor findings)** | `N1.2` `30/20/30` indexed caps + `1–30 / 35p` banner; `N2` Page 33 honest refusal *(finding: planner narrowed `Q5.1` to 1 of 2 `PUMP-X500` docs)*; `N3` `Fast`/`Auto` toggle returned full `PL-2027-B9` penalties; `N4` `1,480,000 triệu` / `82,500,000 nghìn` (`Quotation`/`Contract`/`FinancialReport` in DB); `N5` MCP `6/6` tools + `-32602` anti-spoof + `0` DB writes; `N6` Entities `EPC-2027-V4` + PageIndex `page..endPage`; `N7` SSRF blocked `127.0.0.1` & DNS-resolved `192.168.1.1` *(finding: failed initial source left a `0`-item connector row)*, `iana.org` synced `Active` + re-sync skipped unchanged. |

**Live V3 Per-Domain Breakdown (`33ff9ca`):**

| Case | Fresh V3 Domain & Sources | Result | Verified Highlights & Observed Gaps |
| --- | --- | --- | --- |
| **Case 1** | MedSupply cold-chain (`arXiv:2104.14357 BlockColdChain`, multi-sheet `.xlsx` with `EUR`/`JPY`/`GBP` + blank cell, `VNI-Times` `.docx`, 5-page 45-SKU PDF, JP-VN PDF, adjustment PDF) | **8/8 PASS** | Exact `L1` regional totals (`82M` / `48.5M` with blank cell / `99M` / `40M`); live `L2` DB FX (`EUR 27,800` + `JPY 172` = `82,612,000 VND`, `UK-901` GBP excluded); `VNI-Times` decoded; Multi-SKU 3-page bbox verified; CJK (`温度管理手順`/`校正証明書`) exact. *Gap:* `"Xin chào bạn!"` missed the `0 ms` greeting fast-path (`1,158 ms`). |
| **Case 2** | Port & customs scans (3.2° skewed 2-page bill, 180° inverted cert, noisy `.png` weighbridge, blurred grayscale manifest, AES-256 password PDF, 0-byte `.csv`) | **4/4 PASS** + **2/2 Guards** | Client blocked `0-byte` CSV with zero API call; password PDF returned friendly error without blocking peers; all 4 scan queries exact (`4,825.60 EUR`, `CERT-2027-K9`/`99.4%`, `24,530 kg` + inline `.png` preview, `SEAL-HP-99105`). *Gap (P1):* one batch job hit `PostgresException 22021` (`0x00` NUL byte in OCR output) and double-failed in its `catch` block before `ChangeTracker.Clear()`. |
| **Case 3** | Fresh public standards (`IRS Form SS-4 Rev. Dec 2026`, `arXiv:2210.03629 ReAct`, `NIST CSF 2.0`, CSF 2.0 budget `.xlsx`, governance `.md`) | **5/6 PASS**, **1 PARTIAL** | `0` `RepetitionLoop` on dense SS-4 checkboxes; ReAct `+34%`/`+10%` + Abstract PDF bbox; NIST CSF 2.0 6 Functions + Excel↔MD over-budget owners exact; `L6` clean table/`<hr>`/`<ol>` + 👍 persisted across `F5`; `L5` Stop aborted stream in `282 ms`. *Gap (P1):* `Q3.1` retrieved all `5/5` files (`L3`), but an extra planner `search_documents` step flooded `132` chunks so `gpt-4.1-mini` summarized only `2/5` files. |
| **Case 4 & `/manage`** | 6 Solar EPC OCR edge cases (scale `nghìn VND` + VAT 8% footnote, page 1 `cuộn 100m` vs page 2 `1m`, strikethrough/`SUPERSEDED`, hidden PDF text trap, blank p.2 + rotated 90° p.3 + physical p.4 `Phụ lục C-2`, red stamp + signature + barcode + QR) & Admin Console | **4/6 PASS**, **2 PARTIAL** + **Admin PASS** | Unit shift, hidden-layer trap (`785.000` beat `210.000`), rotated p.3 + physical `Page 4 of 4` citation click, and `4/4` visual elements (red stamp `ĐÃ THẨM ĐỊNH / VERIFIED EPC · 2027`, signature `Lê Minh Tuấn`, barcode `8938509912345`, QR `EPC-2027-VN-088`, `12/12` Inspector regions, `0` noise) all passed; Admin `L7` auto-redirect & `5/5` DB token revocations passed. *Gaps:* bottom-margin VAT 8% footnote (`Q4.1`) dropped as YOLO `abandon`; double-struck `8` in superseded bid read as `9` (`Q4.3`, valid `1.62B` bid exact). |

### Automated Verification Gate (`scripts/verify.sh`)

| Suite | Result | Details |
| --- | --- | --- |
| .NET 10 Release Build | **PASS** | `0 Warning(s), 0 Error(s)` |
| `DocMind.UnitTests` | **300 / 300 PASS** | `0 failed, 0 skipped` (architecture guardrails, XY-Cut, Wave 2C compact table rerank, adaptive chunking, evidence/contradiction checks, FX/KRW/table logic, VNI/TCVN3, SSRF guard) |
| `DocMind.IntegrationTests` (PostgreSQL 17 `pgvector`) | **439 PASS · 7 SKIP** | `0 failed`; 7 skips are optional external host fixtures (`MinIO`, `LibreOffice`, `AdaptivePdf` x2, `PdfRegion` x2, `TimeClocks`) |
| Next.js `web/` (`pnpm lint`, `typecheck`, `test:contracts`, `build`, `build:cloudflare`, `legacy-scan`) | **60 / 60 PASS** | `0` ESLint errors/warnings, `0` `modern-web-guidance legacy-scan` findings (includes V4 N1.1/N2/N3/N6/N7 UI & Wave 3 F5 restore contracts) |
| Cloudflare Worker (`cloudflare/`) | **31 / 31 PASS** | `tsc --noEmit` + D1/FTS5/Vectorize/proxy contract suite |
| **Total Automated Tests** | **830 PASS** | `0 failed` across backend, frontend, and edge worker |

## PostgreSQL migrations

Only Development migrates on startup by default. A missing or empty override
uses that environment default. Set `Persistence__AutoMigrateOnStartup` directly
or `DOCMIND_AUTO_MIGRATE` in Compose to `true` for an intentional single-instance
startup migration or `false` to disable it. The API cannot infer replica count.
Review any existing explicit `true` before scaling out.

For Production, back up the target and generate the SQL from the release build.

```sh
dotnet ef migrations script --idempotent --output "$migration_sql" \
  --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure \
  --context DocMindDbContext --configuration Release --no-build
```

Set `migration_sql` to a protected file path. Review the script and apply it once
in a separate job with the migration identity and a protected PostgreSQL service
configuration, for example `psql -X -v ON_ERROR_STOP=1 -f "$migration_sql"`.
Check the target database and migration history, apply the [registry grants](docs/prompt-operations.md#minimum-prompt-privileges),
then roll out replicas with startup migration disabled. Readiness checks
connectivity and vector availability only. It cannot confirm schema currency.

## Documentation and verification

- [System Architecture Diagram (HTML)](docs/diagrams/docmind-architecture.html) · [3-Tier RAG Workflow (HTML)](docs/diagrams/docmind-rag-workflow.html) · [PDF Ingestion Workflow (HTML)](docs/diagrams/docmind-pdf-ingestion.html)
- [Product Showcase Video (1080p MP4)](docs/images/docmind-showcase.mp4) · [Live Test V4 Walkthrough (720p MP4)](docs/images/live-test-v4-walkthrough.mp4) · [Live Test V3 Walkthrough (720p MP4)](docs/images/live-test-v3-walkthrough.mp4) · [Highlight Preview (GIF)](docs/images/docmind-showcase.gif) · [Demo Script](docs/DEMO-SCRIPT.md)
- [Live Feature Inventory (`docs/FEATURES.md`)](docs/FEATURES.md)
- [Specification](docs/SPEC.md)
- [Business Specification (v3.1 Invariants)](docs/BUSINESS-SPEC.md)
- [Release walkthrough](docs/walkthrough.md)
- [v3.0.0 release notes](docs/RELEASE-NOTES-v3.0.0.md)
- [Technical summary and CV highlights](docs/CV-HIGHLIGHTS.md)
- [Repository workflow](AGENTS.md) and [Stitch and agent setup](docs/AGENT-SETUP.md)
- [MIT License](LICENSE)

```bash
git config core.hooksPath .githooks
bash scripts/verify.sh
```

## Retry diagnostics

OCR, query rewriting, reranking and grounding retry selected transient or invalid model responses at most once within their existing cancellation/deadline limits. OCR retries reserve quota again. The API writes sanitized retry events to `logs/retry.jsonl` under its content root; configure `RetryLog:Path` to change this (Compose uses a named volume at `/var/lib/docmind/logs`). Events contain operation/trace IDs, attempt, outcome and failure type, not prompts, images or exception messages. File write failures are reported to stderr. This is an operational diagnostic log, not a durable replay queue: it does not contain the inputs needed to retry after a restart. The file sink is best-effort: its queue holds 256 events, lines are capped at 4 KiB, and the file is capped at 10 MiB. Full queues, full files, unavailable paths or shutdown timeouts drop events and emit at most one warning to stderr per process. Rotate or move the file externally before it fills; writing resumes when space is available. Configure a distinct `RetryLog:Path` per replica and collect the files externally rather than sharing one path. This sink is not a reliable audit log.
