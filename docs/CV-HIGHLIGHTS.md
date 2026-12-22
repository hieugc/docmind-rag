# DocMind RAG v3.0 · Technical Summary & CV Highlights

ASP.NET Core 10 · PostgreSQL 17 and pgvector · EF Core · Microsoft.Extensions.AI · Next.js 16 and TypeScript

## English

- Built a four-layer document research workspace with streaming chat, hierarchical source selection, Studio and notes, plus format-aware citations for PDF bounding boxes, spreadsheet rows, and XML XPath.
- Implemented hybrid PDF ingestion that preserves native text and extracted figures, bounded XML and OpenXML parsing, optional LibreOffice conversion, and per-page OCR regeneration with ancestor summary invalidation.
- Built tree-aware retrieval with PostgreSQL `ltree`, pgvector HNSW, Vietnamese accent-insensitive GIN full-text search, Reciprocal Rank Fusion, multi-turn query rewriting, and timeout-bounded LLM reranking.
- Implemented deterministic spreadsheet aggregates with cited source rows. Added persisted answer-faithfulness and citation-accuracy judgments alongside retrieval and reranking metrics.
- Added tenant-scoped Local and S3-compatible object storage, atomic document-version activation, and horizontally scalable PostgreSQL workers with `SKIP LOCKED` and renewable leases. Packaged the full stack with Docker Compose and readiness probes.
- Measured Vector-Only, Hybrid RRF, and Tree + Hybrid RRF + LlmReranker with live Ollama over eight frozen questions. Vector-Only and Hybrid RRF scored 100% Recall@3 and 1.0000 MRR at 13.75 ms and 17.62 ms average retrieval. The tree pipeline scored 75% Recall@3 and 0.4583 MRR at 732.12 ms, with 8/8 reranked and no fallback. [Persisted benchmark results](benchmarks/v3.0-ollama.json)

## Tiếng Việt

- Xây dựng workspace tra cứu tài liệu bốn tầng trên .NET 10 và Next.js, có chat streaming, chọn nhánh nguồn, Studio và ghi chú. Citation trỏ tới vùng PDF, dòng bảng tính hoặc XPath trong XML.
- Triển khai ingest PDF kết hợp văn bản gốc và OCR hình nhúng, giới hạn xử lý XML và OpenXML, đọc Word cũ qua LibreOffice tùy chọn và cập nhật tóm tắt tổ tiên sau khi OCR lại từng trang.
- Xây dựng truy xuất theo cây với PostgreSQL `ltree`, pgvector HNSW, tìm kiếm tiếng Việt không dấu với GIN, hợp nhất kết quả bằng RRF, viết lại câu hỏi nhiều lượt và reranker có giới hạn thời gian.
- Tính tổng hợp bảng tính bằng logic xác định và trích dẫn đúng dòng dữ liệu. Lưu kết quả đánh giá độ trung thực, độ chính xác của citation, độ trễ và hoạt động của reranker.
- Lưu tệp theo tenant trên Local hoặc S3, kích hoạt phiên bản mới trong cùng giao dịch ghi chỉ mục, và mở rộng worker bằng lease cùng `SKIP LOCKED`. Đóng gói toàn bộ hệ thống trong Docker Compose có readiness probe.
- Đo trên tám câu hỏi cố định bằng Ollama thật. Vector-Only và Hybrid RRF đạt Recall@3 100%, MRR 1,0000 và độ trễ truy xuất trung bình lần lượt 13,75 ms và 17,62 ms. Pipeline cây kết hợp reranker đạt Recall@3 75%, MRR 0,4583 và 732,12 ms, rerank 8/8 câu và không fallback. [Kết quả benchmark](benchmarks/v3.0-ollama.json)
