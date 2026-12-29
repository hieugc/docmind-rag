# Prompt Registry & Migration Flow

Tài liệu tham chiếu nhanh đi kèm sơ đồ tương tác [docmind-langflow-pipelines.html](../diagrams/docmind-langflow-pipelines.html) (tab `4`).

```mermaid
flowchart LR
    S["EF Migrations & Seed\n(18 prompt heads)"] -->|"export / draft"| C["PromptOperator CLI\nCompare & Report"]
    C -->|"reportId"| P["Atomic Publish / Rollback\n(heads + activations)"]
    P -->|"<=30s sync"| R["Replica Cache\n& PromptSession Pinning"]
    R -.->|"rollback"| P
```

| Node | Input | Output / Storage | File chính | Guard / Fallback |
| --- | --- | --- | --- | --- |
| **Seed & Migrations** | EF migration SQL | `docmind_prompts.{versions, heads, activations}` (`18` heads gồm `table.plan`, `agent.planner`, `retrieval.crag_rewrite`) | `PromptSources.cs`, `20261229090000_AddTablePlanPrompt.cs`, `20261229092228_AddAgentPrompts.cs` | Lỗi PostgreSQL tuyệt đối không fallback sang prompt cứng trong code |
| **Draft & Compare** | Bản nháp JSON `vN+1` | `comparisonReportId` (scripted hoặc `--live`) | `PromptOperator.cs`, `PromptComparison.cs`, `docs/prompt-operations.md` | Chỉ chạy qua CLI với `ConnectionStrings__PromptOperator`; runtime login bị chặn `SQLSTATE 42501` |
| **Atomic Publish / Rollback** | `comparisonReportId` (hoặc rollback target) | Cập nhật đồng thời `heads` + nhật ký `activations` (revision tăng đơn điệu) | `PromptOperator.cs`, `PromptRegistryTests.cs` | Report stale/failed hoặc lỗi ghi audit → rollback transaction, giữ head cũ |
| **Replica Cache & Pinning** | `activeHead` | `PromptSession` pin cố định 1 bộ prompt hợp lệ cho từng scope | `SystemPrompts.cs`, `PromptBaselineTests.cs` | Refresh tối đa `30s`; thiếu head/hash hỏng → fail-closed (SSE error / `503` / `TableTranslateFallback` trả `null`) |
