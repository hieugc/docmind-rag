# RAG Agentic & Hybrid Retrieval Flow

Tài liệu đi kèm [Archify RAG](../diagrams/docmind-rag-workflow.html) và [sơ đồ tương tác](../diagrams/docmind-langflow-pipelines.html) (tab 2). Chi tiết: [Quote & FX](quote-fx.md).

```mermaid
flowchart LR
    Q["POST /api/chat/stream<br/>Input Guard + scope"] --> I{"Yêu cầu tính có FX<br/>rõ ràng?"}
    I -->|"Có"| T["Bảng chính xác<br/>Quote rules + direct FX"]
    I -->|"Không"| P["AgentPlanner nếu bật<br/>Tối đa 3 tool; 20 nguồn"]
    P -->|"query_tables"| T
    P -->|"search_documents"| H["Scoped Full Context<br/>hoặc Hybrid + RRF / RSE"]
    P -->|"get_document_overview"| C["Gom bằng chứng / CRAG<br/>tối đa 1 lần tìm bù"]
    T -->|"Chỉ kết quả bảng"| S["SSE + citation"]
    T -->|"Có thêm search"| C
    H --> C
    C -.->|"Tìm bù trong scope"| H
    C --> L["LLM nhận evidence đã escape"]
    L --> S
```

| Node | Input | Output / Key | File chính | Guard / Fallback |
| --- | --- | --- | --- | --- |
| **Input Guard** | `request.Query`, `RetrievalScope` | `validatedQuery` (chạy trước khi trừ quota) | `ChatAndEvalEndpoints.cs`, `TenantAuthMiddleware.cs` | Vượt `MaxQueryChars` hoặc dính mẫu prompt-injection / `</reference_data>` / `<|system|>` → `400 invalid_query` |
| **FX Intent Gate** | Câu hỏi gốc có intent tính bảng cùng chỉ định đích FX | Bỏ qua query rewrite/planner; gọi phép tính xác định trong scope | `QuoteCurrencyConversion.cs`, `RagChatService.cs`, `RagChatService.Agent.cs` | Câu chỉ liệt kê báo giá theo tiền tệ vẫn đi luồng thường; không để rewrite tự bật FX |
| **AgentPlanner** | `validatedQuery`, tối đa `20` `ScopedSource` | Tối đa `3` tool call (`query_tables`, `search_documents`, `get_document_overview`) | `AgentPlanner.cs`, `PostgresDocumentStore.Agent.cs` | Hỏi riêng 1 nguồn (`expected == 1`) không bật `RequireCoverage` |
| **Multi-Source Table** | `query_tables`, `table.plan`, `3 sampleRows/sheet` | `tableCalculation` (decimal chính xác + citation dòng/sheet) | `StructuredTableQueryService.cs`, `TableQueryTranslator.cs` | Nhánh ngôn ngữ tự nhiên / translator không chỉ định sheet bỏ qua sheet phụ không khớp; thiếu `PromptSession` thì riêng translator trả `null` |
| **Parallel Hybrid + RRF** | `1–3` sub-query song song | `RetrievalResult[]` (`VectorRanked`/`LexicalRanked` bằng `Any`, điểm `Max`) | `PostgresDocumentStore.HybridSearch.cs`, `ParallelRetrieval.cs`, `ReciprocalRankFusion.cs` | `VectorOnly` gán `VectorRanked = true` để điểm `0.0` không thành `null`; `DiverseTop` cắt `50%` RRF / `40%` rerank số |
| **RSE Expansion** | `rankedHits` | `expandedHits` trong ngân sách `2,048–8,192` tokens | `PostgresDocumentStore.DocumentTree.cs`, `DocumentTreeContext.cs` | Giới hạn `8` chunk/chiều (prose), `24` (bảng); giữ nguyên `TenantId`, `DocumentId`, `Page`, `NodeIds` |
| **CRAG Coverage Gate** | `expandedHits`, `tableCalculation?` | `<reference_data>` kèm `<table_calculation>` & `<coverage_notice>` | `RagChatService.Agent.cs`, `ReferenceDataFormat.cs` | Chỉ tìm bù 1 lần (`retrieval.crag_rewrite`) khi thiếu nguồn đa nguồn hoặc `0` hit; dựng lại từ scope gốc; coverage hiện theo **tài liệu**, không xác nhận đủ từng trang bảng |
| **Answer & SSE Done** | `<reference_data>` đã escape | SSE `done` chứa `messageId` + `Citation[]` (`vectorScore`, `lexicalScore`, `rerankScore`) | `RagChatService.cs`, `StreamingCitationFilter.cs`, `RagModels.cs` | Lọc citation `[0]` / `[k > N]`; lỗi provider `401`/`403`/`404`/`429` map sang thông báo an toàn |


- Không có chỉ định FX thì giữ nhóm theo tiền tệ gốc, cùng SKU/quy cách, đơn vị và cơ sở VAT. Không lấy dòng thiếu giá/thông tin làm số 0.
- Kết quả bảng đơn thuần đi thẳng ra SSE, không để LLM tính lại. Khi cần kết hợp tìm kiếm, giữ đoạn nguồn và `<table_calculation>` riêng.
