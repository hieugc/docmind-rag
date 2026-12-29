# Feedback & Reviewed Eval Flow

Tài liệu tham chiếu nhanh đi kèm sơ đồ tương tác [docmind-langflow-pipelines.html](../diagrams/docmind-langflow-pipelines.html) (tab `3`).

```mermaid
flowchart LR
    M["Persisted Q&A Pair\n(InReplyToId)"] -->|"assistantId"| V["PUT /api/chat/messages/{id}/feedback\n(Atomic Upsert)"]
    V -->|"chat_feedback"| L["GET /api/chat/feedback\n(notebookId, vote, limit)"]
    L -->|"Admin review"| E["POST /api/eval/feedback/run\n(1..25 cases, IsActive)"]
```

| Node | Input | Output / Constraint | File chính | Guard / Fallback |
| --- | --- | --- | --- | --- |
| **Persisted Q&A** | SSE `done` (`messageId`) | `StoredChatMessage` với `InReplyToId = user.Id` | `StoredChatMessage.cs`, `ChatAndEvalEndpoints.cs` | `GET /api/sessions/{sessionId}/messages` batch-load `feedback` trong 1 query theo `TenantId` |
| **Save Vote** | `{ vote: "up"\|"down", comment? }` (`<= 2000` chars) | `feedbackId` ổn định trên `(TenantId, MessageId)` | `FeedbackEndpoints.cs`, `PostgresDocumentStore.Feedback.cs`, `ChatFeedback.cs` | Composite FK `(TenantId, MessageId) -> chat_messages` (`ON DELETE CASCADE`); concurrent upsert giữ 1 ID |
| **List / Filter** | `notebookId?`, `vote?`, `limit` (`1..100`) | `FeedbackSample[]` (lọc SQL trước `Take`) | `FeedbackEndpoints.cs`, `IChatFeedbackStore.cs` | Gắn `.RequireRateLimiting("rag-api")`; `vote` sai giá trị trả `400 Bad Request` |
| **Reviewed Eval** | `ReviewedCase[]` (`feedbackId`, `expectedSourceFile`, `expectedKeywords[]`) | `EvalRun` + `EvalReport` gắn `FeedbackId` | `FeedbackEndpoints.cs`, `PostgresDocumentStore.Feedback.cs`, `FeedbackFollowupTests.cs` | Admin-only (`/api/eval/*`); trim `ExpectedSourceFile`, từ chối `400` nếu nguồn chỉ có `IsActive == false` hoặc khác notebook |
