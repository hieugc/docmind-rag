---
name: rag-retrieval-eval
description: Use when changing DocMind RAG retrieval, reranking, chat, Studio, citations, and evaluation.
---

# RAG retrieval and evaluation

1. Check observable filtering, tenant scope, citation behavior, and document selection in both `PostgresDocumentStore` and `InMemoryDocumentStore`.
2. Keep retrieved or OCR content separate from system instructions. Identify it as untrusted data and frame it explicitly, for example as serialized passages. Check that source text cannot alter auth or tool permissions.
3. Wrap awaited retrieval and reranking operations in the relevant `DocMind.Rag` spans. Use current `EvalRun` measures for retrieval changes, including Recall@K, MRR, and latency. Treat faithfulness and citation-accuracy metrics as v3.0 targets until implemented.
4. Verify relevant fallback and failure paths, including retrieval with missing or stale sources and reranker failure.
