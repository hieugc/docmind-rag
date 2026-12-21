# DocMind RAG

Enterprise Knowledge Base & Document Q&A platform built with **.NET 10 (ASP.NET Core + Clean Architecture)**, **PostgreSQL 17 (`pgvector` + GIN Full-Text Search)**, **EF Core Migrations**, **`Microsoft.Extensions.AI`**, and **Next.js 16 (TypeScript + Tailwind CSS)**.

---

## Architecture

```mermaid
flowchart LR
    UI["Next.js 16 UI<br/>Chat (/) | Manage (/manage) | Invite (/invite)"] -->|REST + SSE + HttpOnly Cookie| API["DocMind.Api (.NET 10 Minimal APIs)"]

    subgraph BE["Backend Clean Architecture"]
        API --> AUTH["Auth & Quota Middleware<br/>(DemoBypass | Enforced)"]
        AUTH --> APP["DocMind.Application<br/>Ingestion | RagChat | Reranker | Eval"]
        APP --> BG["IngestionBackgroundService<br/>(Channel&lt;Guid&gt; + File Staging)"]
        APP --> AI["Microsoft.Extensions.AI<br/>(OpenAI / Gemini / Ollama / Mock)"]
    end

    BG --> INFRA["DocMind.Infrastructure"]
    APP --> INFRA
    INFRA --> DB[("PostgreSQL 17 + pgvector + GIN FTS<br/>(or InMemoryDocumentStore)")]
```

### Key Engineering Highlights
- **Multi-Format Ingestion & Hybrid OCR Pipeline:**
  - Supports **`.pdf`** (`PdfPig`), **`.png` / `.jpg` / `.jpeg` / `.webp`** (`ImageDocumentParser`), **`.docx`** (`DocumentFormat.OpenXml`), **`.xlsx` / `.csv`** (Markdown tables with repeated headers), **`.md`**, and **`.txt`**, with SHA-256 per-notebook deduplication.
  - **Hybrid Per-Page PDF Routing:** Pages with a text layer (`>= 40` chars) are extracted directly; scanned/image pages route embedded images to `VisionLlmOcrService` (or `MockOcrService`).
  - **Data Standardization & Chunk Review:** Applies `TextNormalizer` (Unicode NFC + whitespace cleanup), `RecursiveTextChunker` (`800` chars / `150` overlap), flags low-confidence OCR chunks (`NeedsReview`), and supports single-chunk editing + re-embedding (`PATCH /api/chunks/{id}`).
- **Crash-Safe Async Ingestion:** Stages uploads to `Ingestion:StagingPath`, tracks `IngestionJob` (`Queued` → `Processing` → `Ready` / `Failed`) in PostgreSQL, dispatches via bounded `Channel<Guid>` + `BackgroundService`, and recovers pending jobs on startup.
- **Hybrid Retrieval + RRF (`k = 60`) + Post-RRF Reranker:** Fuses `pgvector` cosine similarity and PostgreSQL `tsvector` GIN full-text search, followed by a timeout-bounded `IReranker` (`LlmReranker` with graceful fallback telemetry).
- **Multi-Tenant Isolation & Recruiter Quotas:** Enforces `TenantId` via EF Core Global Query Filters, supports `Auth:Mode` (`DemoBypass` for zero-config local dev, `Enforced` for hosted demos), and lets Admins provision time-boxed, quota-capped Recruiter invite tokens (`POST /api/admin/accounts`, `POST /api/auth/redeem`, atomic `429` daily limits, and `Revoke`).
- **Persistent Multi-Turn Chat & Citations:** Stores `ChatSession` and `StoredChatMessage` with token-budget history truncation (`2000` tokens) and immutable `CitationsJson` snapshots.
- **Unified Management Console (`/manage`) & Observability:** Single `/manage` hub with 4 tabs (`Notebooks & OCR`, `Notes`, `Recruiter Accounts`, `Evaluation`), OpenTelemetry `ActivitySource`/`Meter` (`DocMind.Rag`), and persisted `EvalRun` benchmarks (`Recall@K`, `MRR`, latency).

---

## Quick Start

### Option A: Zero-Config Local Mode (`InMemory` + `Mock` AI)
```bash
# Terminal 1 — Backend (port 5080)
dotnet run --project src/DocMind.Api -- --Persistence:UseInMemoryStore=true

# Terminal 2 — Frontend (port 3000)
cd web && pnpm install && pnpm dev
```

### Option B: PostgreSQL (`pgvector`) + Live OpenAI / Gemini
1. **Start PostgreSQL (`pgvector`)**
   ```bash
   docker compose up -d db
   ```
2. **Configure Local AI Key** (gitignored): Create `.env.local` at the repository root with your `Ai__Provider`, `Ai__ApiKey`, and `Persistence__UseInMemoryStore=false` (never commit `.env.local` or put real keys in `appsettings.Development.json`).
3. **Enable Pre-Push Verification Hook (recommended):**
   ```bash
   git config core.hooksPath .githooks
   ```
4. **Run Backend & Frontend:**
   ```bash
   dotnet run --project src/DocMind.Api
   cd web && pnpm dev
   ```
   - Chat Workspace: `http://localhost:3000`
   - Management Console: `http://localhost:3000/manage`
   - Recruiter Invite Gate: `http://localhost:3000/invite`
   - Scalar OpenAPI: `http://localhost:5080/scalar/v1`

---

## Documentation & Verification
- Software Specification (v2.x Baseline + v3.0 Target Design): [docs/SPEC.md](docs/SPEC.md)
- Technical Summary & CV Bullets: [docs/CV-HIGHLIGHTS.md](docs/CV-HIGHLIGHTS.md)
- Agent workflow, Google Stitch, skills, and local MCP setup: [AGENTS.md](AGENTS.md) · [docs/AGENT-SETUP.md](docs/AGENT-SETUP.md)
- Automated Tests & Build:
  ```bash
  dotnet test --configuration Release
  cd web && pnpm lint && pnpm build
  ```
