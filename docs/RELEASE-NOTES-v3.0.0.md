# DocMind RAG v3.0.0 release notes · Draft

DocMind RAG v3.0 is a document research workspace built with ASP.NET Core 10, Next.js 16, and PostgreSQL 17. The workspace streams answers, supports scoped source selection, and links citations to PDF figures, spreadsheet ranges, and XML elements.

## What v3.0 ships

- Hierarchical sources and bottom-up summaries using PostgreSQL `ltree`, pgvector HNSW, and Vietnamese accent-insensitive GIN search. Broad queries keep their ranked passages and add scoped summaries. Multi-turn query rewriting and optional LLM reranking support normal RAG. Spreadsheet aggregates are computed directly from stored rows.
- Hybrid PDF ingestion preserves native text and OCR figures. XML parsing disables DTDs and external resolution. Office package limits, isolated legacy Word conversion, OCR budgets, and tenant authorization apply through ingestion and serving.
- Local and S3-compatible storage keep originals and OCR assets by tenant. Document replacements activate after indexing. PostgreSQL work leases support parallel ingestion replicas and recover expired jobs.
- The responsive workspace includes PDF bounds, OCR reprocessing, notes, Studio outputs, two-host audio, and a six-metric Evaluation dashboard. OpenAPI and Scalar are opt-in outside Development.

## Try the demo

```bash
docker compose --profile full up --build
```

Open the workspace at [localhost:3000](http://localhost:3000). PostgreSQL-only startup uses `docker compose up -d db`. For MinIO storage, use `docker compose -f docker-compose.yml -f docker-compose.minio.yml --profile full up --build`. [Setup and deployment configuration](../README.md#run-the-demo)

## Verification and benchmark evidence

- The audited v3.0 gate passed 56 tests, with zero Release build or frontend lint warnings and zero legacy-scan findings. The gate is `bash scripts/verify.sh`. [Verification history](walkthrough.md)
- The eight-question Markdown smoke run and audit rerun retain their original model IDs, measurements, and judge coverage. [Release smoke run](benchmarks/v3.0-ollama.json) · [Audit before and after](benchmarks/v3.0-audit-ollama.json)
- The review branch adds shared structured-response parsing and a 13-question multi-format benchmark. All six source and aggregate checks passed. TreeRerank reached 92.3% Recall@3, with 11 of 13 reranker calls falling back. Its full gate passed 76 tests, with zero Release build or frontend lint warnings and zero legacy-scan findings. [Multi-format results](benchmarks/v3.0.1-multiformat-ollama.json) · [Reproduction instructions](../README.md#multi-format-suite)
