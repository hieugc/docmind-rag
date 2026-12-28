# DocMind RAG — English Product Showcase Demo Script (~3m30s)

Ready-to-record teleprompter script, setup checklist, copy-paste queries, and README/Portfolio snippets for showcasing **DocMind RAG v3.1** across GitHub, CV, LinkedIn, and `portfolio.hieu-phamgc.workers.dev`.

---

## 1. Pre-Recording Checklist

- **Screen & Browser Framing:** Set display or browser window to **16:9** (`1920×1080` or `1280×720`, 100% browser zoom, bookmarks bar hidden, Do Not Disturb enabled, Dark Mode preferred for contrast — optionally quick-toggle Light Mode if demonstrating `light-dark()` parity).
- **Pre-Verify Services:** Confirm PostgreSQL (`127.0.0.1:5434`), API (`http://localhost:5080/health/ready` → `200`), TEI Cross-Encoder (`http://127.0.0.1:8081/health` → `200`), and Web (`http://localhost:3000`) are running (`rerankEnabled: true`).
- **Pre-Opened Browser Tabs (Left to Right):**
  1. **Tab 1 — DocMind Workspace:** `http://localhost:3000/` (signed in via **Admin Sign-In** on `/login?tab=admin` with local `AdminApiKey` so all Workspace + Manage/OCR Inspector/Eval/Settings/Accounts screens run in one seamless take without switching sessions; Notebook 1 `Demo Ready (Multi-Format RAG)` selected, Chat history empty).
  2. **Tab 2 — Architecture Diagram:** Local file preview of [docmind-architecture.html](diagrams/docmind-architecture.html) (click Overview / fit-to-screen).
  3. **Tab 3 — OCR Ingestion Diagram:** Local file preview of [docmind-pdf-ingestion.html](diagrams/docmind-pdf-ingestion.html) (Scene 3 `LayoutDecoupledVision` pipeline).
  4. **Tab 4 — RAG Workflow Diagram:** Local file preview of [docmind-rag-workflow.html](diagrams/docmind-rag-workflow.html).
- **Automated Silent Recording Alternative:** Run `node scripts/record_showcase.mjs` (captures all 3 HTML diagrams + 6 UI scenes into [docmind-showcase.mp4](images/docmind-showcase.mp4) and [docmind-showcase.gif](images/docmind-showcase.gif) cleanly and resets demo state afterwards).
- **Desktop Finder Window Ready (`~/Desktop/docmind-demo-files/`):**
  - `03_upside_down_180_compliance_scan.pdf` (1-page 180° inverted scan)
  - `05_noisy_warehouse_manifest.png` (noisy raster manifest)
  - `04_esp32-s3-datasheet.trimmed.pdf` (6-page hardware datasheet)
  - `10_ubl-invoice-2.1.xml` (multi-namespace UBL 2.1 invoice)
- **Notebooks State Before Action:**
  - `Demo Ready (Multi-Format RAG)`: `6` sources (`Ready`), `Knowledge Mindmap` already generated in Studio, **0 chat sessions**.
  - `Live Upload Queue`: **0 documents** (clean dropzone for Scene 2).

---

## 2. Copy-Paste Demo Queries (Scene 4 — Tested on `Demo Ready`)

| Step | Scope | Copy-Paste Query | Expected Verified Result & Visual Action |
| --- | --- | --- | --- |
| **Q1 (PDF Bbox)** | All 6 sources | `What is the standard deduction for Single and Married filing jointly on Form 1040?` | Answers **`$16,100`** (Single / Married filing separately) & **`$32,200`** (Married filing jointly). Click **`[1]`** citation pill → Source Viewer opens & auto-scrolls PDF canvas to highlighted bounding box; click **`All retrieved`** to show top retrieved chunks vs cited-first pills. |
| **Q2 (Tier-1 SQL)** | All 6 sources | `What is the total Sales by Country?` | Hits Tier-1 `StructuredTableQueryService` deterministically in **~85 ms** (schema-aware NL parser + `ITableQueryTranslator` for synonyms like *"total revenue per country"*), computing exact sums across all 700 rows for **Canada, Germany, France, Mexico, and USA** with row-span citations (`Rows 2–21`, etc.). *(Explicit SQL like `SUM(Sales) FROM Sheet1 GROUP BY Country` works identically; unrelated prose still falls back safely to RAG.)* |
| **Q3 (Tier-2 XML)** | Check **only** `10_ubl-invoice-2.1.xml` in left Knowledge Tree | `In invoice TOSL108, who are the supplier and customer, and what is the payable amount?` | Triggers **Tier-2 Full-Context Fast Path (~83 ms)** on XML XPath leaves: **`Salescompany ltd.`** (`The Sellercompany Incorporated`, DK), **`Buyercompany ltd`** (`The buyercompany inc.`, BE), and **`729 EUR`** (`PayableAmount`) with namespace-aware XPath citations. *(Re-select all 6 sources right after!)* |
| **Q4 (Trap / Abstain)** | Re-select **all 6 sources** | `What is the penalty for driving over the highway speed limit in Canada in 2026?` | Triggers **Layer-1 Hard Deterministic Abstention** (`abstained: true`, `topRerankScore = 0.006 < MinScore 0.008`, `0` citations, Chat LLM skipped cleanly). *(Optional domain-adjacent Layer-2 XML trap: `Which AWS region hosts the backup PostgreSQL replica mentioned in UBL invoice TOSL108?`)* |

---

## 3. Full English Teleprompter Script (~3m30s · ~135 wpm)

### Scene 1 (0:00–0:25) — Hook & 4-Layer Architecture
> **Action:** Start on Tab 2 ([docmind-architecture.html](diagrams/docmind-architecture.html)), smoothly pan/highlight the 4 .NET layers, `DurableIngestionWorker`, and `PostgreSQL + pgvector`, then switch to Tab 1 (`http://localhost:3000/`).
>
> *"Most RAG demos fail on real enterprise files: upside-down scans, dense multi-page tables, Excel spreadsheets, and confident hallucinations. I built **DocMind RAG** to solve that end-to-end. Under the hood, it's a four-layer ASP.NET Core 10 and Next.js 16 workspace backed by PostgreSQL 17 with `pgvector`, `ltree`, and full-text search — separating chat, Vision OCR, and embeddings across providers, with full tenant isolation and verifiable citations."*

### Scene 2 (0:25–0:55) — Live Upload Queue & Cross-Route Persistence
> **Action:** Switch notebook dropdown to **`Live Upload Queue`**, drag all 4 files from `~/Desktop/docmind-demo-files/` onto `+ Upload` / dropzone. Wait 1–2s until queue shows `1 active · 3 queued`, click **Manage** (`?notebookId=...`), switch to **OCR Inspector** tab, click the header **`Uploading · N`** badge to open the breakdown popover, then click the notebook row to jump back to the queue; briefly hover/click **Sign Out** (and click **Cancel**) to show the formal unload/logout guard.
>
> *"Let's drop four mixed files — an inverted scan, a noisy receipt image, an ESP32 datasheet, and a UBL XML invoice — into an empty notebook. Uploads queue FIFO in a module-scoped store, so when I navigate across to the Management Console or switch tabs to inspect OCR diagnostics, nothing drops. That live header badge tracks every active notebook queue in the background, lets me jump straight back to any queue in one click, and formally guards sign-out or page close until transfers finish."*

### Scene 3 (0:55–1:35) — `LayoutDecoupledVision` & OCR Inspector
> **Action:** On `/manage?tab=ocr`, select **`03_upside_down_180_compliance_scan.pdf`** to show upright recovered text & bounding box (`ENV-CERT-2026-409`), then select **`05_irs-form-1040-2026.pdf`** (Page 1/2). Toggle **XY-Cut vs ONNX order** and highlight a table region on the canvas to show `layout-debug` metadata and inline chunk editor / `Re-OCR Page`.
>
> *"DocMind never blindly trusts embedded PDF text. Every PDF enters our fail-fast `LayoutDecoupledVision` pipeline: Poppler rasterizes at 2000 pixels, `DocLayout-YOLO` ONNX strips headers and footers while recovering 90-to-180-degree rotated scans, and XY-Cut ordering crops dense tables at higher DPI for `PromptTask`-grouped Vision OCR. Every stage is SHA-256 cached and inspectable right here — we can verify ONNX vs XY-Cut order, catch malformed tables deterministically, and re-OCR or re-embed a single chunk without reprocessing the whole file."*

### Scene 4 (1:35–2:30) — Adaptive 3-Tier RAG & Grounded Citations
> **Action:** Click **Back to Chat** and switch to **`Demo Ready (Multi-Format RAG)`**.
> 1. Paste **Q1** (`Form 1040`). When answered, click **`[1]`** pill → point at auto-scrolled PDF highlight, toggle **`All retrieved`**.
> 2. Paste **Q2** (`What is the total Sales by Country?`) → point at instant **~85 ms** exact 700-row aggregates & row-span citations.
> 3. Uncheck others so only **`10_ubl-invoice-2.1.xml`** is selected, paste **Q3** → point at supplier/customer/`729 EUR` + XML XPath citation.
> 4. Check **Select all** (all 6 docs), paste **Q4** (`Canada highway speed limit`). Point at clean abstention with 0 citations.
>
> *"Now let's query our pre-indexed six-format notebook. Asking about Form 1040 retrieves the exact `$16,100` and `$32,200` standard deductions — clicking `[1]` opens the rendered PDF and scrolls right to the source bounding box, while citation-first pills keep uncited noise collapsed.*
>
> *Next, when I ask a plain-English analytical question over our Excel workbook — 'What is the total Sales by Country?' — our Tier-1 table engine maps the question against real spreadsheet column schemas and computes exact sums across all 700 rows deterministically with row-span provenance, never letting an LLM guess spreadsheet math.*
>
> *If I scope the knowledge tree strictly to the UBL XML invoice, it drops under 40,000 tokens and takes the Tier-2 Full-Context fast path — returning exact supplier, customer, and payable amounts backed by namespace-aware XPath.*
>
> *Finally, on an unanswerable trap query, our TEI Cross-Encoder cutoff (`0.008`) rejects irrelevant passages and triggers Layer-1 Hard Abstention — zero LLM hallucination, zero wasted tokens."*

### Scene 5 (2:30–2:55) — Studio Mindmap, Audio Overview & Notes
> **Action:** Click the **Mindmap** Studio tab on `Demo Ready` (`Knowledge Mindmap` loads immediately), click **Audio Overview** (show two-host script + clean Web Speech fallback banner when OpenAI key lacks `tts-1`), then click **Pin to Note** on an answer so it appears in the right **Saved Notes** drawer.
>
> *"Beyond Q&A, Studio turns any selected document scope into executive briefings, study guides, interactive Mermaid mindmaps, and two-host podcast scripts — gracefully falling back to browser Web Speech whenever a cloud TTS model isn't enabled, while bidirectional Notes let researchers pin cited answers right back into their notebook."*

### Scene 6 (2:55–3:25) — Calibration Evaluation, Dynamic Settings & Governance
> **Action:** Open **Eval** (`/manage?tab=eval`) showing Run `8f19d9b3` (`76% Recall@5`, `84.56% Citation Accuracy`, `90% Faithfulness`, `100% Judge Coverage`), briefly visit **`Settings`** (`/manage?tab=settings`, decoupled OpenAI Chat/OCR/Embedding + live model overrides) and **`Recruiter Accounts`** (`/manage?tab=accounts`, pointing at `demo.showcase@docmind.local` with `15` docs / `100` OCR pages / `100` daily requests + token telemetry).
>
> *"Quality isn't guesswork. On our calibrated 10-format, 25-query golden suite with batched `GroundingJudge` verification and ARM64 TEI reranking, DocMind reached 76% Recall@5, 84.56% Citation Accuracy, 90% Faithfulness, 100% judge coverage, and 5 out of 5 trap accuracy with zero false refusals. From the admin console, we hot-swap AI providers, tune OCR caps, and enforce per-account quotas and daily token telemetry."*

### Scene 7 (3:25–3:35) — Closing & Deployment
> **Action:** Switch to Tab 3 ([docmind-rag-workflow.html](diagrams/docmind-rag-workflow.html)) for 3 seconds, return to clean Workspace.
>
> *"It ships as a single Docker Compose stack — supporting OpenAI, Gemini, or `$0` local Ollama behind Cloudflare Tunnel. Check the repository for the full architecture and calibrated benchmarks. Thanks for watching."*

---

## 4. Ready-to-Paste GitHub README, CV, Portfolio & LinkedIn Snippets

### GitHub `README.md` Embed + Chapters

```markdown
## Product showcase

![DocMind RAG v3.1 Feature Showcase](docs/images/docmind-showcase.gif)

- [Full 1080p Silent Walkthrough (MP4, 86s · 7.2 MB)](docs/images/docmind-showcase.mp4)
- `0:00` 4-Layer Architecture (.NET 10, PostgreSQL 17 + `pgvector`/`ltree`, Next.js 16)
- `0:04` Cross-Route Upload Queue & Background Header Badge (`<GlobalUploadBadge />`)
- `0:14` `LayoutDecoupledVision` Pipeline, 180° Rotation Recovery & OCR Inspector
- `0:29` Adaptive 3-Tier RAG: Form 1040 Bbox Scroll, Natural-Language Tier-1 Table Math, Tier-2 XML XPath & Hard Abstention
- `1:03` Studio Mermaid Mindmap, Audio Overview Fallback & Bidirectional Notes
- `1:14` Calibrated Benchmark (`76%` Recall@5 · `84.6%` Citation Accuracy · `100%` Judge Coverage) & `\$0.85` OpenAI Demo Budget
```

### CV / `portfolio.hieu-phamgc.workers.dev` Concise Summary (2–3 Lines)

> Built **DocMind RAG**, a multi-tenant AI document research platform (.NET 10, PostgreSQL 17 `pgvector`/`ltree`, Next.js 16) featuring `LayoutDecoupledVision` OCR (Poppler + `DocLayout-YOLO` ONNX + XY-Cut + SHA-256 stage caching), adaptive 3-tier retrieval (deterministic spreadsheet SQL, 40k-token Fast Path, hybrid RRF + ARM64 TEI Cross-Encoder with `MinScore` Hard Abstention), and interactive PDF bounding-box / XPath / row-span citations. Calibrated across a 10-format, 25-query golden suite to **76% Recall@5**, **84.56% Citation Accuracy**, **90% Faithfulness**, and **100% Judge Coverage** (`5/5` trap resistance, `0/25` false refusals).

### LinkedIn / 60-Second Showcase Caption

> Most RAG prototypes break the moment you feed them inverted scans, 100-row tax tables, multi-namespace XML invoices, or Excel spreadsheets.
>
> Here's a 3-minute walkthrough of **DocMind RAG** — built with ASP.NET Core 10, PostgreSQL 17 (`pgvector`, `ltree`, `unaccent` FTS), Next.js 16, and ONNX `DocLayout-YOLO`:
> - **Fail-fast visual PDF parsing** (`LayoutDecoupledVision`) with automatic 90°/180°/270° scan recovery, High-DPI table sub-chunking, and an interactive OCR Inspector
> - **Adaptive 3-Tier Retrieval**: deterministic SQL over `.xlsx`/`.csv`, scoped 40k Full-Context Fast Path, and Hybrid RRF + ARM64 TEI Cross-Encoder reranking with Layer-1 Hard Abstention
> - **Calibrated Quality (`76%` Recall@5 · `84.56%` Citation Accuracy · `100%` Judge Coverage)** + tenant quotas and `$0` local Ollama support
>
> Code, architecture diagrams, and calibrated benchmarks: https://github.com/hieugc/docmind-rag
