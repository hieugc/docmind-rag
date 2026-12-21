# DocMind RAG

Enterprise Knowledge Base & Document Q&A platform built with **.NET 10 (ASP.NET Core + Clean Architecture)**, **PostgreSQL (`pgvector` + Full-Text Search)**, **`Microsoft.Extensions.AI`**, and **Next.js (TypeScript + Tailwind CSS)**.

---

## Architecture

```mermaid
flowchart LR
    UI["Next.js Web UI"] -->|Upload PDF/MD/TXT| API["ASP.NET Core 10 API"]
    UI -->|POST /api/chat/stream SSE| API
    API --> ING["Ingestion Pipeline (PdfPig + Recursive Chunker)"]
    API --> RAG["RAG Chat Service"]
    ING -->|Batch Embeddings| AI["Microsoft.Extensions.AI (OpenAI / Ollama / Gemini)"]
    ING -->|Store Chunks + Vectors| PG[("PostgreSQL 17 + pgvector")]
    RAG -->|Dense Cosine + GIN FTS + RRF k=60| PG
    RAG -->|Grounded Streaming + Citations| AI
```

### Key Engineering Highlights
- **Hybrid Retrieval + Reciprocal Rank Fusion (RRF):** Combines `pgvector` cosine similarity with PostgreSQL `tsvector` / `ts_rank` full-text search using RRF (`k = 60`).
- **Provider-Agnostic AI Layer:** Powered by `Microsoft.Extensions.AI` (`IChatClient` & `IEmbeddingGenerator`), supporting **OpenAI** (`gpt-4o-mini`, `text-embedding-3-small`), **Ollama** (local models), **Gemini**, and a deterministic **Mock** provider for zero-key CI testing.
- **Multi-Format Ingestion:** Extracts text per page from `.pdf` (`PdfPig`) and section-aware headings from `.md`/`.txt`, with SHA-256 content-hash deduplication and sentence-aware overlapping chunking.
- **Grounded SSE Streaming & Citations:** Streams tokens over Server-Sent Events (`POST /api/chat/stream`) alongside structured `[1]`, `[2]` citations, retrieval latency metrics, and an interactive **Source Chunk Inspector** in the UI.
- **Retrieval Evaluation Harness:** Built-in `POST /api/eval/run` endpoint measuring **Recall@K**, **MRR**, and average retrieval latency.

---

## Quick Start

### 1. Start PostgreSQL (`pgvector`)
```bash
docker compose up -d db
```

### 2. Configure Environment (Optional for Mock Mode)
Copy `.env.example` to `.env` or set `Ai__Provider=OpenAI` & `Ai__ApiKey=sk-...` in `src/DocMind.Api/appsettings.json`.  
Out of the box, `Ai:Provider` defaults to `Mock` so you can test the full pipeline immediately without an API key.

### 3. Run the .NET 10 Backend
```bash
dotnet run --project src/DocMind.Api
```
- API: `http://localhost:5080`
- Scalar OpenAPI Docs: `http://localhost:5080/scalar/v1`

### 4. Run the Next.js Frontend
```bash
cd web
pnpm install
pnpm dev
```
Open `http://localhost:3000`, click **Seed Sample Enterprise Docs**, and ask a question!

---

## Running Tests

```bash
dotnet test --configuration Release
cd web && pnpm lint && pnpm build
```
