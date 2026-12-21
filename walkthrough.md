# DocMind RAG v2.x baseline walkthrough

## Changes

- `/manage` uses the `tab` query parameter to select its panel. Tab switches add a history entry and retain other query parameters and the URL fragment.
- The ingestion worker relies on the store's existing indexed-document write. PostgreSQL startup warns when the configured embedding dimension differs from the schema's 1536 dimensions.
- EF generated complete target models for the OCR cache and HNSW migrations. The migration IDs, operations, and upgrade and downgrade SQL are unchanged.
- The repository has five project skills and an agent setup guide. Local Codex has eight upstream skills plus Stitch and the read-only Google Standards server. The previous user configuration was backed up before adding the servers.

## Verification

| Check | Result |
| --- | --- |
| Repository gate | `bash scripts/verify.sh` passed with 19 tests, a successful Next.js lint and production build, and 0 legacy-scan findings. The existing `NU1510` build warning remains. |
| EF and PostgreSQL 17 + pgvector | No pending model changes. Upgrade and downgrade SQL matched the baseline byte for byte. Tested a fresh database, upgrade with a legacy document vector, idempotent replay with an OCR cache row, rollback, and re-apply on disposable databases. |
| Ingestion through the PostgreSQL API | Successful ingest produced a `Ready` job, an `Indexed` document, and matching persisted chunks. A text-free upload produced a `Failed` job and document with no chunks. |
| Embedding warning | PostgreSQL with configured 768 dimensions warned at startup. PostgreSQL with 1536 and InMemory with 768 did not emit that warning. Live AI was outside the smoke test. |
| Chrome | Verified a direct Evaluation link, reload, moving between tabs, Back and Forward, preservation of query and fragment, repeated tab selection, and fallback for missing or invalid `tab`. |
| Codex and Google Standards | A fresh Codex app-server recognized all five project skills and eight upstream skills. Both Google reference documents were read over MCP. All 10 advertised tools were read-only. |
| Stitch | Codex configuration is installed. The authenticated project-list check awaits `STITCH_API_KEY`. |
