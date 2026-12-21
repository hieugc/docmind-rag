# Phase v3.0a walkthrough

Phase v3.0a adds hybrid PDF OCR, XML and legacy Word ingestion, bounded OpenXML processing, OCR quotas, and operational health probes.

- Hybrid PDFs keep native text and separate figure chunks. Figure chunks store the source page, bounding box and figure index. Per-page Re-OCR replaces OCR chunks and preserves native chunk IDs. Set `Ingestion:PdfLayoutMode` to `LayoutSidecar` with a Docling conversion URL in `Ingestion:PdfLayoutSidecarUrl`, or to `FullPageVision` with Poppler installed. `HybridPdfPig` is the default.
- XML segments carry exact position-aware XPath and preserve attributes and text. The reader prohibits DTDs and external resolution. Legacy `.doc` conversion requires `soffice` and uses an isolated profile, a 15-second process deadline, and two concurrent conversion slots. DOCX and XLSX have entry, expanded-byte, and compression ratio limits.
- OCR limits default to 30 distinct pages per file and 100 paid page requests per tenant per UTC day. Paid Vision calls batch eligible images on a page. Cached pages do not consume daily allowance. Provisioned accounts may have lower limits.
- `/health/live` and `/health/ready` are public. PostgreSQL readiness requires connectivity and the installed `vector` extension. `Persistence:AutoMigrateOnStartup` defaults to `true`. Set it to `false` when applying migrations in a deployment step.

## Verification

- `bash scripts/verify.sh` exited 0 with 32 tests passing, including disposable PostgreSQL and real LibreOffice and Poppler conversion, and zero frontend legacy findings. The existing NuGet `NU1510` warning remains.
- EF generated `AddIngestionSecurity`. PostgreSQL tests applied it, rolled back to `AddVectorHnswIndex`, and reapplied it through application startup. The EF model has no pending changes.
- The Docling contract and Vision OCR request handling were tested with deterministic HTTP and AI test clients. A deployed Docling server and billable Vision provider were outside this verification run.
