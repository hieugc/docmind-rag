# OCR 4-Stage Pipeline Flow

Tài liệu đi kèm [OCR 4 stage](../diagrams/docmind-pdf-ingestion.html) và [sơ đồ tương tác](../diagrams/docmind-langflow-pipelines.html) (tab 1). Xem thêm [Quote & FX](quote-fx.md).

```mermaid
flowchart LR
    In["PDF Upload Stream\n(<=25MB, 1..20p cap)"] --> S1["S1: Render\nPopplerPdfRenderer\n(2000px)"]
    S1 -->|"pagePng[]"| S2["S2: Layout & XY-Cut\nOnnxDocLayoutDetector"]
    S2 -->|"regionCrops (High-DPI)\n+ orderedRegions"| S3["S3: Vision OCR\nVisionLlmOcrService"]
    S3 -->|"OCR segments"| Ext["Nhận diện và gắn bảng\nOcrTableSheetExtractor"]
    Ext -->|"Segments; row ranges nếu hợp lệ"| S4["S4: Chunk, Tree & Embed\nMarkdownAwareTextChunker"]
    S4 -->|"vector(1536) + ltree"| DB[("PostgreSQL 17")]
```

| Stage | Input | Output / Cache Key | File chính | Guard / Fallback |
| --- | --- | --- | --- | --- |
| **IN** | Multipart PDF stream, `AuthCtx`, quota | `cappedPdf` (`1..MaxOcrPagesPerFile`), `IngestionJob` | `NotebookAndDocumentEndpoints.cs`, `UploadValidator.cs`, `DurableIngestionWorker.cs` | Thiếu Vision/OCR, `pdftoppm` hoặc ONNX → `503 OCR_ENGINE_UNAVAILABLE` trước khi queue |
| **S1: Render** | `cappedPdf`, `renderScalePx` (`2000`) | `render/{renderScalePx}/page-*.png` | `PopplerPdfRenderer.cs`, `ObjectPdfStageStore.cs` | Tái xử lý từ `layout`/`ocr`/`embed` và còn cache → bỏ qua S1 (`0 ms`) |
| **S2: Layout** | `pagePng[]`, `doclayout_yolo.onnx` | `orderedRegions`, `regionCrops` (`2400–3200px` cho bảng/công thức) tại `layout/{stage2ConfigHash}/` | `OnnxDocLayoutDetector.cs`, `XyCutReadingOrder.cs`, `LayoutDecoupledPdfParser.cs` | Trang scan xoay bị gắn `abandon` toàn bộ → thử xoay `180° → 90° → 270°` và ánh xạ ngược `PdfBox` |
| **S3: Vision OCR** | `regionCrops` gom batch theo `PromptTask` (`ocr.vision.*`) | `ocrSegments` + `OcrConfidence` + `CacheHit` tại `ocr/{stage3ConfigHash}/` (+ `latest.json`) | `VisionLlmOcrService.cs`, `OcrQualityValidator.cs`, `OcrIngestionScope.cs` | `429`/`503` → retry nguyên batch theo `retryDelay`; lỗi schema/timeout → bisect `N → N/2 → 1`; escalate tối đa `3`/trang |
| **EXT: Tables** | HTML `<table>` (thô/fenced) hoặc Markdown pipe table (gồm `table-pages-*`) | `ParsedSheet[]` (chuẩn hóa tiền tệ/ngoặc kế toán) lưu vào `SpreadsheetSheets` | `OcrTableSheetExtractor.cs`, `SpreadsheetProfiles.cs` | Bảng lồng, `rowspan > 1` hoặc data-row `colspan > 1` → giữ HTML chunk gốc |
| **S4: Chunk & Embed** | `ocrSegments`, `ParsedSheet[]` | `DocumentChunk[]`, `vector(1536)`, `Category`/`Tags` nút gốc tại `embed/{stage4ConfigHash}/chunks.json` | `MarkdownAwareTextChunker.cs`, `DocumentIngestionService.cs`, `EmbeddingContext.cs`, `CachingEmbeddingGenerator.cs` | Input `> 7,500` tokens chỉ cắt bản gửi embed; `Content` lưu DB giữ nguyên |


### Báo giá trong vùng OCR

- HTML có caption nhận diện được trong **cùng một vùng bảng** có thể cấp `Currency`, `Unit`, `VAT Basis`, `Scale` (ví dụ “Đơn vị: nghìn đồng”). Chân bảng có dấu tham chiếu như `*` chỉ ghi đè VAT cho dòng giá mang dấu đó; dấu không giải được để trống cơ sở VAT.
- Việc nhận diện bảng xuyên trang không đồng nghĩa có thể kế thừa chú thích báo giá xuyên trang. Không đoán chú thích từ vùng lân cận hoặc tài liệu khác. Vẫn lưu nội dung OCR gốc và `Sheet/RowStart/RowEnd/Page/Bbox` khi có để đối chiếu.
- Đã kiểm bằng fixture OCR xác định. Chưa nghiệm thu chất lượng OCR bộ Genova/Canplas/Tigre, bản scan tương ứng hay thao tác nhảy citation trên trình duyệt.
