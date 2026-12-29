# RAG Agentic & Hybrid Retrieval Flow

Tài liệu tham chiếu nhanh đi kèm sơ đồ tương tác [docmind-langflow-pipelines.html](../diagrams/docmind-langflow-pipelines.html) (tab `2`).

```mermaid
flowchart LR
    Q["POST /api/chat/stream\nInput Guard"] --> P["AgentPlanner\n(agent.planner, <=20 src)"]
    P -->|"query_tables"| T["StructuredTableQueryService\n(table.plan)"]
    P -->|"search_documents\n(<=3 sub-queries)"| H["Parallel Hybrid + RRF\n(DiverseTop)"]
    H --> R["RSE Expansion\n(8 prose / 24 table)"]
    T -->|"<table_calculation>"| C["CRAG Coverage Gate\n(crag_rewrite <=1x)"]
    R -->|"expanded chunks"| C
    C -.->|"repair <=1x\n(caller scope)"| H
    C -->|"<reference_data>"| O["Answer LLM\n& SSE done (msgId + scores)"]
```

| Node | Input | Output / Key | File chính | Guard / Fallback |
| --- | --- | --- | --- | --- |
| **Input Guard** | `request.Query`, `RetrievalScope` | `validatedQuery` (chạy trước khi trừ quota) | `ChatAndEvalEndpoints.cs`, `TenantAuthMiddleware.cs` | Vượt `MaxQueryChars` hoặc dính mẫu prompt-injection / `</reference_data>` / `<|system|>` → `400 invalid_query` |
| **AgentPlanner** | `validatedQuery`, tối đa `20` `ScopedSource` | Tối đa `3` tool call (`query_tables`, `search_documents`, `get_document_overview`) | `AgentPlanner.cs`, `PostgresDocumentStore.Agent.cs` | Hỏi riêng 1 nguồn (`expected == 1`) không bật `RequireCoverage` |
| **Multi-Source Table** | `query_tables`, `table.plan`, `3 sampleRows/sheet` | `tableCalculation` (decimal chính xác + citation dòng/sheet) | `StructuredTableQueryService.cs`, `TableQueryTranslator.cs` | Không chỉ định sheet → bỏ qua sheet phụ không khớp (`Notes`); thiếu `PromptSession` → trả `null` |
| **Parallel Hybrid + RRF** | `1–3` sub-query song song | `RetrievalResult[]` (`VectorRanked`/`LexicalRanked` bằng `Any`, điểm `Max`) | `PostgresDocumentStore.HybridSearch.cs`, `ParallelRetrieval.cs`, `ReciprocalRankFusion.cs` | `VectorOnly` gán `VectorRanked = true` để điểm `0.0` không thành `null`; `DiverseTop` cắt `50%` RRF / `40%` rerank số |
| **RSE Expansion** | `rankedHits` | `expandedHits` trong ngân sách `2,048–8,192` tokens | `PostgresDocumentStore.DocumentTree.cs`, `DocumentTreeContext.cs` | Giới hạn `8` chunk/chiều (prose), `24` (bảng); giữ nguyên `TenantId`, `DocumentId`, `Page`, `NodeIds` |
| **CRAG Coverage Gate** | `expandedHits`, `tableCalculation?` | `<reference_data>` kèm `<table_calculation>` & `<coverage_notice>` | `RagChatService.Agent.cs`, `ReferenceDataFormat.cs` | Chỉ tìm bù 1 lần (`retrieval.crag_rewrite`) khi thiếu nguồn đa nguồn hoặc `0` hit; dựng lại từ scope gốc |
| **Answer & SSE Done** | `<reference_data>` đã escape | SSE `done` chứa `messageId` + `Citation[]` (`vectorScore`, `lexicalScore`, `rerankScore`) | `RagChatService.cs`, `StreamingCitationFilter.cs`, `RagModels.cs` | Lọc citation `[0]` / `[k > N]`; lỗi provider `401`/`403`/`404`/`429` map sang thông báo an toàn |
