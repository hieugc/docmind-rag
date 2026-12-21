# DocMind RAG — NotebookLM Edition

Enterprise Knowledge Base & NotebookLM-style Document Workspace built with **.NET 10 (ASP.NET Core + Clean Architecture)**, **PostgreSQL (`pgvector` + Full-Text Search)**, **`Microsoft.Extensions.AI`**, and **Next.js (TypeScript + Tailwind CSS)**.

---

## Architecture

```mermaid
flowchart LR
    UI["Next.js Studio UI (Sources | Chat | Studio & Notes)"] -->|REST + SSE| API["ASP.NET Core 10 API"]
    API --> ING["Ingestion (PDF, DOCX, XLSX, CSV, MD)"]
    API --> RAG["Hybrid RAG Chat + Studio + Audio Overview"]
    ING -->|Batch Embeddings| AI["Microsoft.Extensions.AI (OpenAI / Gemini / Ollama)"]
    ING -->|Chunks + Vectors| PG[("PostgreSQL 17 + pgvector")]
    RAG -->|Dense Cosine + GIN FTS + RRF k=60| PG
    RAG -->|Streaming + Citations + TTS| AI
```

### Key Engineering Highlights
- **Multi-Format Ingestion:** Supports **`.pdf`** (`PdfPig`), **`.docx`** (`DocumentFormat.OpenXml`), **`.xlsx` / `.csv`** (Markdown tables with repeated headers), **`.md`**, and **`.txt`**, with SHA-256 deduplication.
- **Notebooks & Source Toggles:** Organize documents into Notebooks and toggle individual sources on/off for scoped retrieval.
- **Hybrid Retrieval + RRF (`k = 60`):** Fuses `pgvector` cosine similarity and PostgreSQL `tsvector` full-text search.
- **Studio Panel & Audio Overview:** 1-click **Briefing Doc**, **FAQ**, **Study Guide**, **Mindmap**, and **2-Host Audio Overview** (OpenAI TTS MP3 + browser Web Speech fallback).
- **Notes & Pin-to-Source:** Save chat answers as Notes and pin them back into the Notebook as indexed sources.
- **Retrieval Evaluation:** Built-in `POST /api/eval/run` measuring **Recall@K** and **MRR**.

---

## Quick Start

1. **Start PostgreSQL (`pgvector`)**
   ```bash
   docker compose up -d db
   ```
2. **Run the .NET 10 Backend** (defaults to `Mock` AI mode out of the box; set `Ai__Provider=OpenAI` or `Gemini` in `.env` / `appsettings.json` for live LLM & TTS)
   ```bash
   dotnet run --project src/DocMind.Api
   ```
   - API: `http://localhost:5080` · Scalar OpenAPI: `http://localhost:5080/scalar/v1`
3. **Run the Next.js Frontend**
   ```bash
   cd web && pnpm install && pnpm dev
   ```
   Open `http://localhost:3000`, click **Seed Sample Docs**, and explore Chat, Studio, Audio Overview, and Notes!

---

## Documentation & Tests
- Specification & Roadmap: [docs/SPEC.md](docs/SPEC.md)
- Tests:
  ```bash
  dotnet test --configuration Release
  cd web && pnpm lint && pnpm build
  ```
