# DocMind RAG — Technical Summary & CV Highlights

**Repository:** https://github.com/hieugc/docmind-rag  
**Stack:** .NET 10 (ASP.NET Core Minimal APIs, Clean Architecture), PostgreSQL 17 (`pgvector` + GIN Full-Text Search), EF Core Migrations, `Microsoft.Extensions.AI` (OpenAI / Gemini / Ollama / Mock), Next.js 16 (TypeScript, Tailwind CSS)

---

## Architecture Summary

```mermaid
flowchart LR
    UI["Next.js Studio UI (/, /admin, /eval, /invite)"] -->|REST + SSE| API["ASP.NET Core 10 Minimal API"]
    API -->|ITenantContext + IQuotaService| APP["DocMind.Application"]
    APP -->|Channel&lt;Guid&gt; + Staging| ING["Hybrid Ingestion + PdfPig/Vision OCR"]
    APP -->|RRF k=60 + IReranker| RET["Hybrid Retrieval &amp; Grounded Chat"]
    APP -->|ActivitySource + Meter| OTEL["OpenTelemetry"]
    ING -->|Embeddings + Chunks| DB[("PostgreSQL 17 + pgvector / InMemory")]
    RET -->|Cosine + GIN FTS + ChatSession| DB
```

---

## Ready-to-Use CV Bullet Points (English)

**DocMind RAG — Enterprise Knowledge Base & Agentic Document Workspace** | *(.NET 10, PostgreSQL `pgvector`, `Microsoft.Extensions.AI`, Next.js, TypeScript)*
- Architected a 4-layer Clean Architecture RAG platform in **.NET 10** and **Next.js** supporting `.pdf`, `.docx`, `.xlsx`, `.csv`, `.md`, `.txt`, and image uploads (`.png`, `.jpg`, `.webp`) with SHA-256 per-notebook deduplication.
- Built a **Hybrid Retrieval + RRF (`k = 60`)** pipeline combining `pgvector` cosine similarity and PostgreSQL `tsvector` GIN full-text search, followed by a timeout-bounded **Post-RRF LLM Reranker** (`IReranker`) with graceful fallback telemetry.
- Implemented **Hybrid Per-Page OCR & Data Standardization**: `PdfPig` text-layer extraction with automatic fallback to multimodal **Vision LLM OCR** for scanned pages, Unicode NFC normalization, `NeedsReview` confidence flagging, and `PATCH /api/chunks/{id}` single-chunk re-embedding.
- Engineered **crash-safe async ingestion** using file staging, PostgreSQL `IngestionJob` tracking, and a bounded `Channel<Guid>` `BackgroundService` with startup recovery (`202 Accepted` + job polling).
- Designed **multi-tenant isolation & Admin-provisioned Recruiter access** via EF Core Global Query Filters (`TenantId`), HMAC-signed invite tokens, atomic SQL daily request quotas (`429`), and TTL expiration (`401`).
- Added **persistent multi-turn `ChatSession`s** with token-budget history truncation (`2000` tokens), immutable citation snapshots, **OpenTelemetry** (`ActivitySource`/`Meter`), and a `/eval` benchmark dashboard tracking `Recall@K` and `MRR` (verified with 15 xUnit unit/integration tests and Next.js production builds).

---

## Tóm tắt đưa vào CV (Tiếng Việt)

**DocMind RAG — Nền tảng Knowledge Base & Document Q&A Doanh nghiệp** | *(.NET 10, PostgreSQL `pgvector`, `Microsoft.Extensions.AI`, Next.js, TypeScript)*
- Thiết kế kiến trúc **Clean Architecture 4 tầng (.NET 10)** kết hợp **Next.js (TypeScript)** hỗ trợ ingest đa định dạng (`.pdf`, `.docx`, `.xlsx`, `.csv`, `.md`, `.txt`, ảnh `.png/.jpg/.webp`) kèm khử trùng lặp SHA-256 theo từng Notebook.
- Xây dựng **Hybrid Retrieval + Reciprocal Rank Fusion (`k = 60`)** kết hợp `pgvector` cosine similarity và PostgreSQL `tsvector` GIN full-text search, tích hợp **Post-RRF LLM Reranker** có timeout và fallback tự động.
- Phát triển pipeline **Hybrid OCR & Chuẩn hoá dữ liệu**: ưu tiên text layer qua `PdfPig`, tự động chuyển trang scan/ảnh qua **Vision LLM OCR**, chuẩn hoá Unicode NFC, gắn cờ `NeedsReview` theo confidence và hỗ trợ sửa + re-embed từng chunk (`PATCH /api/chunks/{id}`).
- Triển khai **hàng đợi ingest bất đồng bộ an toàn khi restart** (`Channel<Guid>` + `BackgroundService` + bảng `IngestionJob` + file staging), trả `202 Accepted` và polling trạng thái real-time.
- Thiết kế **cô lập đa tenant & phân quyền tài khoản Recruiter** (EF Core Global Query Filters theo `TenantId`, invite token ký HMAC, kiểm soát quota request/ngày atomic và TTL hết hạn).
- Hoàn thiện **lịch sử hội thoại bền vững (`ChatSession`)** với cắt ngữ cảnh theo token budget, **OpenTelemetry** tracing/metrics, và dashboard `/eval` đo `Recall@K` / `MRR` (kiểm thử tự động với 4 unit tests + 11 integration tests).
