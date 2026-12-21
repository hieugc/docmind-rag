# DocMind RAG — Software Specification (v2.0)

## 1. Overview
DocMind RAG is a NotebookLM-inspired Enterprise Knowledge Base & Document Q&A platform built with **.NET 10 (Clean Architecture)**, **PostgreSQL 17 (`pgvector` + GIN Full-Text Search)**, **`Microsoft.Extensions.AI`**, and **Next.js (TypeScript)**.

## 2. Supported Document Formats
| Format | Parser | Chunking & Metadata Strategy |
|---|---|---|
| `.pdf` | `PdfDocumentParser` (`PdfPig`) | Page-by-page extraction preserving `PageNumber` |
| `.docx` | `DocxDocumentParser` (`DocumentFormat.OpenXml`) | Heading-aware sections + Word tables converted to Markdown |
| `.xlsx`, `.csv` | `SpreadsheetDocumentParser` (`DocumentFormat.OpenXml` + CSV) | Batched Markdown tables (20 rows/segment) with repeated headers & `Sheet` metadata |
| `.md`, `.txt` | `MarkdownAndTextParser` | Heading-aware sections (`SectionTitle`) |

## 3. Core Capabilities (v1.0 + v2.0 Shipped)
1. **Notebooks & Source Toggles:** Isolated workspaces with per-source selection checkboxes (`PATCH /api/documents/{id}/toggle`) scoping Q&A, Studio, and Audio Overviews.
2. **Hybrid Retrieval + RRF:** Combines `pgvector` cosine distance and PostgreSQL `tsvector` FTS via Reciprocal Rank Fusion (`k = 60`).
3. **Grounded SSE Streaming & Citations:** `POST /api/chat/stream` emits `citations` + latency `metrics`, then streams `token` deltas with `[1]`, `[2]` inline references.
4. **Studio Panel:** One-click generation (`POST /api/notebooks/{id}/studio`) for `Summary` (Briefing Doc), `Faq`, `StudyGuide`, and `Mindmap` (Mermaid).
5. **Audio Overview (2-Host Podcast):** Generates an `Alex` & `Maya` dialogue (`POST /api/notebooks/{id}/audio-overview`). Uses OpenAI `tts-1` MP3 synthesis when an OpenAI key is configured, and falls back to browser Web Speech API playback in Mock/local mode.
6. **Notes & Pin-to-Source:** Save AI responses as Notes (`POST /api/notebooks/{id}/notes`) and pin any Note back into the Notebook as an indexed Markdown source (`POST /api/notes/{id}/pin`).
7. **Retrieval Evaluation:** `POST /api/eval/run` reports `Recall@K`, `MeanReciprocalRank`, and average retrieval latency.

## 4. Future Roadmap (v2.1+)
- Cross-Encoder / LLM reranking stage after RRF.
- Persistent multi-turn chat sessions in PostgreSQL.
- Background ingestion queue (`Channel<T>` + `BackgroundService`) for large PDFs.
- Evaluation Dashboard UI (`/eval`) and OpenTelemetry tracing.
