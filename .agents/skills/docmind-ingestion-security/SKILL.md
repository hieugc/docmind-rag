---
name: docmind-ingestion-security
description: Use when changing DocMind RAG uploads, parsers, OCR, file staging, or background ingestion jobs.
---

# Ingestion security

1. Match the endpoint allowlist, file signatures, and parser registration. Enforce supported types and limits before queueing work and retain tenant scope through processing and OCR caching.
2. For XML and archive-based formats, test safe parser settings and resource budgets. Disable DTD processing and external resolution for XML. Apply OpenXML entry, expansion, and size budgets before processing package contents.
3. For a legacy DOC converter, bound concurrency and runtime, isolate temporary files, and clean up on success, cancellation, and failure. Apply this guidance when that capability is implemented.
4. Verify job transitions, idempotent retry or recovery, staged-file cleanup, and consistency between document state and chunks. Preserve `OcrIngestionScope` through document and page processing.

`docs/SPEC.md` distinguishes the shipped parser and job behavior from the v3.0 design.
