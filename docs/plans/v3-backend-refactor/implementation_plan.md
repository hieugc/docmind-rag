---
RequestFeedback: true
UserFacing: true
---

# Kế hoạch refactor backend DocMind sau Wave 1 và 2A

**Đã hoàn thành 7/7 đợt tại `acdfe46`** · Mốc đối chiếu `266ad543d19be03f41590c15c6a603703f28437b` · Cập nhật 31/12/2026

**Mục tiêu là giữ nguyên hành vi khi refactor.** Bảy đợt này chỉ giảm số nơi phải sửa khi thay đổi một quy tắc. Các tham chiếu dòng dưới đây mô tả mã gốc tại `266ad54`. Tiếp theo là [Wave 2B của V3](../v4-retrieval-upgrade/implementation_plan.md#wave-2b) và chuẩn bị bộ đo [V4 N1.1](../v4-retrieval-upgrade/implementation_plan.md#n1). Xem [thứ tự triển khai](../../ROADMAP.md).

Ba đợt đầu xử lý định tuyến, hợp nhất bằng chứng và tạo chunk. Bốn đợt sau tách trách nhiệm trong chat, xử lý dữ liệu và tổ chức lại test. Bước 0 chỉ ghi nhận hành vi gốc.

Tám phần bổ sung gồm chọn nhánh mở rộng (đợt 2), ánh xạ chunk (đợt 3), lưu lượt chat và chọn trích dẫn (đợt 4), xử lý stream (đợt 5), đọc giá trị ô và tóm tắt cây (đợt 6), tổ chức test V3 (đợt 7).

## 1. Phạm vi và căn cứ

| Đợt | Điểm cần xử lý | Rủi ro cần kiểm soát |
| --- | --- | --- |
| 1 | [`CollectAsync`](../../../src/DocMind.Application/Services/RagChatService.Agent.cs#L37) trải từ dòng 37 đến 265. Hàm vừa quyết định đường đi, vừa chạy công cụ, khôi phục độ phủ và kết xuất metrics. | Chèn bước tổng quan có thể làm mất một trong ba bước Planner. Đổi thứ tự có thể đánh sai số trích dẫn của phép tính. |
| 2 | [`FuseMultiBranchHits`](../../../src/DocMind.Application/Services/RagChatService.Agent.cs#L439) đã là hàm thuần. [`ExpandFusedTablesAsync`](../../../src/DocMind.Application/Services/RagChatService.Agent.cs#L267) vừa đọc cây, vừa tính chi phí và ghép hàng. | Mất chunk 5 của bảng SS-4, đổi điểm nguồn hoặc vượt ngân sách khi đã có kết quả từ công cụ trước. |
| 3 | [Lập chỉ mục](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L307) và [OCR lại một trang](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L598) lặp cả vòng tạo bản nháp và bước ánh xạ sang `DocumentChunk`. | Gộp nhầm cả phần tiền xử lý riêng của từng luồng có thể đổi `NodeId`, số trang hoặc liên kết hàng bảng. |
| 4 | [Lời chào](../../../src/DocMind.Application/Services/RagChatService.cs#L93) và [câu trả lời thường](../../../src/DocMind.Application/Services/RagChatService.cs#L245) lặp các bước lưu lượt chat. | Sai liên kết câu hỏi, mất trích dẫn khi tải lại hoặc phát `done` trước khi lưu xong. |
| 5 | [Vòng đọc stream](../../../src/DocMind.Application/Services/RagChatService.cs#L187) đo thời gian và phát token ở cả nhánh nhận dữ liệu lẫn nhánh xả bộ lọc. | Gửi trùng token, đo sai thời gian đến token đầu hoặc thử lại khi câu trả lời đã phát một phần. |
| 6 | [Tạo hồ sơ bảng](../../../src/DocMind.Application/Services/SpreadsheetProfiles.cs#L21) và [tóm tắt cây](../../../src/DocMind.Application/Services/DocumentTreeSummaryService.cs#L52) có nhiều bước xử lý độc lập. | Đọc sai giá tiền, mất metadata của node gốc hoặc gắn nhầm vector cho node. |
| 7 | [Test tích hợp V3](../../../tests/DocMind.IntegrationTests/V3Wave1And2ATests.cs#L15) đặt ba nhóm hành vi trong cùng một file. | Thất lạc test khi di chuyển, đổi bộ lọc chạy test hoặc dùng chung trạng thái PostgreSQL giữa các ca. |

### Phạm vi file khi triển khai

Các tên file ở hai cột cuối thuộc `src/DocMind.Application/Services/`, trừ đường dẫn ghi đầy đủ. File mới trong Application là nội bộ. Không thêm đăng ký DI. Các liên kết tới dòng code trong kế hoạch dùng mốc `266ad54`.

| Đợt | File hiện có được sửa | File mới |
| --- | --- | --- |
| 1 | `RagChatService.Agent.cs`, `RagChatService.cs` | `NotebookOverviewPolicy.cs` |
| 2 | `RagChatService.Agent.cs`, `DocumentTreeContext.cs`, `src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.DocumentTree.cs` | `MultiBranchFusion.cs` |
| 3 | `DocumentIngestionService.cs` | Không |
| 4 | `RagChatService.cs` | `CitationPolicy.cs` |
| 5 | `RagChatService.cs` | `ChatResponseStream.cs` |
| 6 | `SpreadsheetProfiles.cs`, `DocumentTreeSummaryService.cs` | `SpreadsheetValueParser.cs` |
| 7 | `tests/DocMind.IntegrationTests/V3Wave1And2ATests.cs` | Ba file test cùng thư mục nêu ở đợt 7 |

Đợt 1–6 chỉ thêm ca kiểm thử còn thiếu vào `tests/DocMind.UnitTests/V3Wave1And2AUnitTests.cs` và `tests/DocMind.IntegrationTests/V3Wave1And2ATests.cs` theo hành vi liên quan. Các bộ test khác trong mục 4 dùng để đối chiếu. Khi triển khai, ghi bằng chứng từng đợt trong `docs/walkthrough.md`.

Giữ nguyên API, DTO, POST SSE, prompt, schema, truy vấn PostgreSQL, phân tách tenant, quota, lease và cách chọn phiên bản. Chỉ sửa chỗ chọn nhánh trên các node đã đọc trong `PostgresDocumentStore.DocumentTree.cs`. Giữ nguyên `PostgresDocumentStore.Agent.cs`, `PostgresDocumentStore.DurableIngestion.cs`, `TextNormalizer.cs` và `DocumentTreeBuilder.cs`. Không làm migration, giao diện, layout OCR, benchmark TEI hay F5 trong bảy đợt refactor.

## 2. Trình tự thực hiện

### Bước 0 — Ghi nhận hành vi trước khi di chuyển code

- Kiểm tra nhánh và các thay đổi chưa commit, giữ nguyên script ngoài phạm vi. Ghi nhận mốc `266ad54` trước bản sửa TTL và bảy đợt refactor. Wave 2B dùng mốc sau refactor `acdfe46`. Khi bắt đầu từng đợt refactor, ghi lại commit đầu đợt và các thay đổi hành vi đã được duyệt kể từ mốc gốc. So sánh trước và sau trên cùng bộ dữ liệu của commit đầu đợt để tránh hoàn tác bản sửa OCR hoặc các thay đổi V4 đã nghiệm thu. Chạy lại bộ test V3 bằng PostgreSQL test và dịch vụ AI giả lập.
- Tránh sửa đồng thời cùng luồng. Đợt 1–2 dùng chung phần thu thập và hợp nhất với N1.1, N2 và N3. Đợt 3 dùng chung phần nhập liệu và OCR lại với Wave 2B và N4. Khi phạm vi giao nhau, hoàn tất và kiểm tra một thay đổi trước khi bắt đầu thay đổi tiếp theo. Giữ riêng commit refactor và commit thay đổi hành vi.
- Dùng [test tích hợp V3](../../../tests/DocMind.IntegrationTests/V3Wave1And2ATests.cs#L234) để so sánh theo từng yêu cầu. Ghi nhận thứ tự sự kiện SSE, danh sách và thứ tự nguồn, nội dung gửi vào `chat.answer`, số lần gọi công cụ, chiến lược trả lời, điểm và cờ fallback. Dùng ID cố định trong dữ liệu mẫu hoặc đối chiếu qua file, node và chỉ số chunk. Không so sánh thời gian chạy tuyệt đối hoặc GUID sinh ngẫu nhiên.
- Trước mỗi đợt, bổ sung ca còn thiếu trong ma trận ở mục 3 qua phương thức hiện có hoặc endpoint. Chạy trên code trước khi tách để xác nhận test mô tả đúng hành vi. `Red = N/A` vì đây là refactor thuần túy. Nếu phát hiện sai khác nghiệp vụ, ghi riêng bằng chứng và giữ hành vi cũ trong đợt này.

### Đợt 1 — Tách quyết định tổng quan khỏi việc chạy công cụ

1. Chuyển quy tắc nhận diện tổng quan, từ vựng, regex và so khớp tên file sang `NotebookOverviewPolicy.cs`. Dùng hàm thuần để phân biệt câu thường, tổng quan thuần, nêu tên file và đa ý. Giữ cách xử lý dấu và chữ hoa/thường, ngưỡng độ dài tên và các trường hợp loại trừ. Dùng chung `ExtractDistinctIdentifierQueries` với đường tìm kiếm nhiều mã. **Giữ forwarding wrapper mỏng `internal static` trên `RagChatService`** cho `IsNotebookOverviewQuery`, `QueryMentionsSpecificFile` và `ExtractDistinctIdentifierQueries` (nhất quán với đợt 4 và đợt 6) để không làm vỡ caller hoặc test hiện có.
2. Để `CollectAsync` giữ các lệnh bất đồng bộ. Chỉ lấy [toàn bộ nguồn trong phạm vi](../../../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.Agent.cs#L40) khi câu hỏi có dấu hiệu tổng quan. Kiểm tra tên file trước khi áp dụng giới hạn 20 nguồn của Planner. Giữ đường trả sớm cho tổng quan thuần.
3. Tách việc chuẩn hóa danh sách bước, xác định phạm vi cho từng công cụ và tổng hợp metrics thành các hàm riêng trong `RagChatService.Agent.cs`. Giữ cờ kế hoạch tự động, giới hạn ba bước, phép tính chạy trước, quy tắc bỏ qua bộ lọc bảng không khớp và một lần tìm lại từ phạm vi gốc khi thiếu nguồn.
4. Thay cặp cờ `bypassCutoff` và `skipRerank` bằng ba chế độ nội bộ, đối chiếu cả [đường khôi phục sau cutoff](../../../src/DocMind.Application/Services/RagChatService.cs#L318). Chỉ tổng quan thuần bỏ qua reranker. Bước tổng quan do Planner chọn vẫn có thể xếp hạng lại và giữ đủ nguồn. Đường khôi phục vẫn áp dụng cutoff.

**Nghiệm thu** — Giữ nguyên thứ tự gọi Planner, công cụ, lời chào và lưu tin nhắn. Trong chat, tạo trích dẫn từ chunk gốc trước khi rút gọn bằng chứng gửi vào prompt. Không thêm truy vấn danh mục trên đường hỏi thông thường.

### Đợt 2 — Tách hợp nhất kết quả và dùng chung quy tắc chọn nhánh cây

1. Chuyển phần tính toán thuần sang `MultiBranchFusion.cs`. Tách xếp hạng theo nhánh, tính phần ngân sách còn lại và ghép hàng bổ sung. Giữ `ExpandContextAsync` và truyền `CancellationToken` tại lớp điều phối. Cả đường tuần tự và song song cùng gọi một thuật toán sau khi có kết quả các nhánh.
2. Giữ điểm RRF `1 / (61 + i)` với `i` từ 0, ưu tiên hit trực tiếp, số suất mỗi nhánh, thứ tự khi bằng điểm và cách gộp các điểm vector, lexical, reranker. [`ReciprocalRankFusion.Fuse`](../../../src/DocMind.Application/Services/ReciprocalRankFusion.cs#L13) có quy tắc làm tròn và tăng điểm theo tài liệu riêng nên tiếp tục dùng thuật toán đa nhánh hiện tại.
3. **Truyền chung trạng thái ngân sách và tập `seen` (`RemainingTokens` + `SeenChunkIds` khởi tạo từ `prior.Concat(fused)`)** từ bước tính chi phí sang bước lọc `missing` để không thêm trùng chunk đã có từ công cụ trước và trừ chi phí đúng một lần theo `ChunkId` (kể cả `ContextExcerpt`). Chỉ bổ sung hàng cùng `DocumentId` và `NodeId`, ưu tiên hàng gần nhất, sắp lại theo `ChunkIndex` trong từng bảng và bảo toàn vị trí tương đối của nguồn khác.
4. Dùng chung hàm nội bộ `DocumentTreeContext.ResolveExpansionBranch` cho [mở rộng trong bộ nhớ](../../../src/DocMind.Application/Services/DocumentTreeContext.cs#L51) và [chọn cửa sổ truy vấn](../../../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.DocumentTree.cs#L155). Hàm chỉ nhận dữ liệu miền đã đọc. Node bảng chọn chính nó, node khác chọn cha. Khi `ParentId` rỗng thì dùng chính node, khi có ID cha nhưng thiếu node tương ứng thì bỏ qua. Tận dụng tập ID bảng có sẵn để tránh đọc lại metadata cho từng hàng.
5. Giữ ba quy tắc riêng cho [nhận diện node và hit](../../../src/DocMind.Application/Services/DocumentTreeContext.cs#L13) và [gom hàng theo bảng](../../../src/DocMind.Application/Services/DocumentTreeContext.cs#L85). `Figure` cũ có `regionType=table` vẫn là bảng, không phân biệt hoa thường. Giữ nguyên SQL nhận diện bảng của Planner, `ScopedChunks`, điều kiện `ltree` và thứ tự đọc.
6. Giữ riêng ngân sách sau hợp nhất và [giới hạn truy vấn cây](../../../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.DocumentTree.cs#L138). Khi tắt FullContext, ngân sách mặc định của cây vẫn là 4.096 token. Chỉ PostgreSQL giới hạn bán kính truy vấn theo nhánh đã chọn ở `min(evidenceLimit, 8)` cho văn bản và `min(evidenceLimit, 24)` cho bảng. Mỗi nhánh song song vẫn có scope và DbContext riêng.

**Nghiệm thu** — Cùng dữ liệu và giới hạn phải cho cùng nhánh đủ điều kiện ở hai nơi gọi. Điểm, thứ tự trích dẫn, tập chunk và cờ abstain/fallback khớp bản gốc. Không tăng số truy vấn hay số lần gọi AI.

### Đợt 3 — Dùng chung hai bước tạo chunk của ingestion và re-OCR

1. Trong `DocumentIngestionService.cs`, tách đúng vòng lặp `builder.Add → chunker.Chunk → gán NodeId và Index` ở dòng 319–325 và 608–613 thành một hàm riêng nhận danh sách segment đã xử lý, builder và thông số chunking.
2. Tách `CreateDocumentChunk` để ghép `drafts[i]` với `embeddings[i]` sau khi tạo vector. Truyền tường minh số trang và cờ OCR. [Lần nhập đầu](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L384) dùng `draft.PageNumber` và `draft.IsOcr`. [OCR lại](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L645) dùng `pageNumber` của yêu cầu và `IsOcr = true`. Tạo ID đúng một lần, giữ chỉ số, node, tiêu đề, nội dung, `SourceMetaJson`, ước tính token, độ tin cậy và `NeedsReview`.
3. Giữ việc trích bảng, loại nội dung trùng, chọn mô hình, kiểm tra chữ ký embedding và xử lý lỗi ở từng nơi gọi. Lần nhập đầu vẫn thu thống kê qua `GenerateInBatchesWithStatsAsync` khi có dữ liệu. OCR lại vẫn dùng `GenerateInBatchesAsync` trước `ReplacePageChunksAsync`. Không gộp transaction hoặc thay đổi thời điểm trừ quota.
4. Giữ ranh giới làm sạch NUL. `StripNul` chỉ bỏ ký tự NUL, còn `Normalize` xử lý thêm Unicode và khoảng trắng. Kiểm tra tên sheet trong metadata, tiêu đề trên node và chunk, dữ liệu ô, summary và lỗi job. Giữ [`FailAsync`](../../../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.DurableIngestion.cs#L222) xóa trạng thái EF trước khi mở giao dịch mới và khóa lại job.

**Nghiệm thu** — Dùng vector giả phân biệt theo vị trí để phát hiện đảo thứ tự. Đối chiếu cây, thứ tự chunk, trang, vùng, liên kết hàng bảng và phiên bản active sau khi đọc lại từ PostgreSQL.

### Đợt 4 — Lưu lượt chat và chọn trích dẫn

1. Tách `PersistChatTurnAsync` riêng trong `RagChatService`. Khi có phiên, giữ thứ tự lưu câu hỏi, lưu câu trả lời có `InReplyToId`, cập nhật `UpdatedAtUtc` rồi lưu phiên. Trả ID tin nhắn trợ lý để phát `done`. Khi không có phiên, bỏ qua ghi và giữ `MessageId = null`. Giữ tenant, ước tính token, JSON metrics, số lần ghi và ranh giới giao dịch hiện có.
2. Chuyển logic thuần của [`BuildCitations`](../../../src/DocMind.Application/Services/RagChatService.cs#L378) và [`SelectPersistedCitations`](../../../src/DocMind.Application/Services/RagChatService.cs#L557) vào `CitationPolicy.cs`. Giữ nguyên chữ ký và mức truy cập của hai hàm trên `RagChatService` để các nơi gọi hiện tại tiếp tục hoạt động.
3. SSE gửi đủ nguồn theo chỉ số từ 1. Nếu chunk gốc dài hơn 280 ký tự, trích 280 ký tự đầu rồi thêm `...`. Giữ trang, vùng, điểm RRF và reranker. Điểm vector hoặc lexical chưa đo vẫn là `null`, điểm đã đo bằng 0 vẫn là 0. `SummaryOnly` chỉ rút gọn bằng chứng trong prompt. Giữ `StreamingCitationFilter` riêng cho dữ liệu đến từng phần.
4. Khi lưu, giữ toàn bộ nếu có tối đa 24 nguồn. Nếu vượt 24, ưu tiên tối đa 128 nguồn được dẫn rõ ràng theo thứ tự nguồn, bổ sung nguồn đầu danh sách đến 24 nếu còn thiếu, sắp theo chỉ số gốc và không đánh số lại. Lời chào vẫn lưu `CitationsJson = "[]"`.

**Nghiệm thu** — Tải lại phiên phải tra đúng [nguồn số 30 và 32 trong test hiện có](../../../tests/DocMind.IntegrationTests/AdaptiveRetrievalTests.cs#L265). ID trong `done` trỏ tới đúng câu trả lời để gửi phản hồi. Khi stream hỏng hoặc bị hủy trước bước lưu, không ghi cặp tin nhắn dang dở.

### Đợt 5 — Tách vòng đọc stream, thử lại và đo thời gian

1. Chuyển [mở stream](../../../src/DocMind.Application/Services/RagChatService.cs#L509), quản lý enumerator và đọc cập nhật sang `ChatResponseStream.cs` với trạng thái riêng cho mỗi yêu cầu. `RagChatService` giữ các nhánh trả lời trực tiếp, phiên, lưu tin nhắn và tạo sự kiện chat. API tiếp tục kiểm tra quota và ghi SSE. Không đợi gom cả câu trả lời mới phát token.
2. Chỉ thử lại khi provider giới hạn tốc độ hoặc quá tải trong lần đọc mở đầu, tối đa 4 lần tính cả lần đầu. Giữ cách tính thời gian chờ 5–600 giây, **chỉ disarm `firstTokenCts` bằng `CancelAfter(Timeout.InfiniteTimeSpan)` khi lần đọc đầu hoàn tất dù chưa có văn bản và không dispose sớm trong hàm mở stream** (giữ sống đến khi toàn bộ stream giải phóng qua `PendingStreamState`). Sau đó lỗi phải truyền ra ngoài. Giữ `CancellationToken`, chính sách chờ và giải phóng enumerator cùng nguồn hủy ở từng lần thử thất bại.
3. Dùng chung bước ghi nhận văn bản sau `Process` và `Flush`. Khi kết thúc bình thường, xả bộ lọc đúng một lần. Chỉ đo thời gian đến token đầu (TTFT) khi có văn bản hợp lệ đầu tiên, kể cả khi chỉ có ở phần cuối. Cộng token đầu vào đã cache, giữ `GenerationMs` và các tên chỉ số, thẻ theo dõi của `DocMind.Rag`.

**Nghiệm thu** — Thành công giữ thứ tự `citations → token* → done` và nội dung đã phát khớp nội dung lưu. Khi provider lỗi giữa luồng, [endpoint hiện tại](../../../src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs#L94) phát `error` an toàn, không có `done` hoặc token lặp. Hủy từ client phải dừng đọc và giải phóng tài nguyên.

### Đợt 6 — Tách cách đọc ô và quy trình tóm tắt cây

Hai phần này độc lập. Chạy test liên quan ngay sau mỗi phần để phân biệt lỗi đọc bảng với lỗi tạo tóm tắt.

1. **Đọc ô.** Chuyển [phân tích số, boolean, dấu, tiền tệ và suy luận dấu chấm theo cột](../../../src/DocMind.Application/Services/SpreadsheetProfiles.cs#L98) vào `SpreadsheetValueParser.cs`. Giữ `SpreadsheetProfiles.ParseCell(string)` làm điểm gọi công khai, làm sạch NUL và đọc ô riêng lẻ. `Create` vẫn làm sạch cả sheet trước khi suy luận theo cột, dựng schema, gắn hàng với chunk và tạo JSON. Không suy luận tiền tệ của cả sheet từ một ô đơn lẻ.
2. **Tóm tắt cây.** Tách các hàm riêng trong `DocumentTreeSummaryService.cs` để thu thập bằng chứng, tạo tóm tắt kèm metadata và [gắn vector theo lô](../../../src/DocMind.Application/Services/DocumentTreeSummaryService.cs#L125). Duyệt từ dưới lên, đọc chunk theo `ChunkIndex` rồi node con theo `OrderIndex`. Giữ giới hạn 6.000 ký tự đầu vào, 1.000 ký tự đầu ra, chế độ `rootOnly` và điều kiện gốc `SummaryText is null || SummaryEmbedding is null` (không tự ý đổi thành chỉ embed lại khi đã có `SummaryText`).
3. Giữ cách chọn mock, cách đọc JSON và ghép category/tags chỉ ở node gốc, [prompt và chính sách timeout, thử lại](../../../src/DocMind.Application/Services/DocumentTreeSummaryService.cs#L220). Chỉ gọi bộ tạo embedding theo lô khi đã có danh sách văn bản cần xử lý. Gắn lại vector theo vị trí, trả node theo thứ tự đầu vào và truyền hủy như cũ.

**Nghiệm thu** — Với cùng dữ liệu, so sánh giá trị từng ô, kiểu cột, JSON hàng, liên kết nguồn, văn bản tóm tắt, metadata và cặp node–vector. Không tăng số lần gọi dịch vụ AI trên dữ liệu giả lập.

### Đợt 7 — Chia test tích hợp V3 theo hành vi

1. Giữ tên đầy đủ `DocMind.IntegrationTests.V3Wave1And2ATests` và chuyển thành `public sealed partial class`. File chính giữ `Fixture`, `ScriptedChat` và hàm tạo dữ liệu dùng chung. Mỗi ca PostgreSQL vẫn tạo và hủy `TestPostgresDatabase`, tenant và DbContext riêng.
2. Chuyển test và helper riêng vào ba file dưới `tests/DocMind.IntegrationTests/`. Các mốc dòng tương ứng với `266ad54`. Đưa ca mới của đợt 1–6 vào nhóm theo hành vi.

| File | Nhóm tại mốc gốc | Số ca gốc |
| --- | --- | --- |
| `V3Wave1And2ATests.Ingestion.cs` | [Nhập liệu, làm sạch và khôi phục job](../../../tests/DocMind.IntegrationTests/V3Wave1And2ATests.cs#L80) | 5 |
| `V3Wave1And2ATests.Overview.cs` | [Tổng quan, Planner và lời chào](../../../tests/DocMind.IntegrationTests/V3Wave1And2ATests.cs#L212) | 7 |
| `V3Wave1And2ATests.TableFusion.cs` | [Hợp nhất hàng bảng và mở rộng cây](../../../tests/DocMind.IntegrationTests/V3Wave1And2ATests.cs#L414) | 3 |

**Nghiệm thu** — Đối chiếu danh sách test ngay trước và sau khi chia file. Giữ tên, thuộc tính, dữ liệu từng ca, assertion, cách cô lập và bộ lọc `FullyQualifiedName~V3Wave1And2A`. Giữ nguyên cấu trúc file unit test. Không sửa code ứng dụng trong đợt này.

## 3. Ma trận nghiệm thu

Dùng các test đã có làm mốc. Với tình huống chưa có assertion tương ứng, thêm test trước khi tách code. Các dòng dưới đây là tiêu chí cần kiểm tra khi triển khai.

| Đợt | Tình huống | Kết quả cần giữ |
| --- | --- | --- |
| 1 | Tổng quan 5 file, 30 chunk, ngân sách 40.000 | 5 bản tóm tắt theo tên file rồi ID, trích dẫn 1–5, `CandidateCount = 5`, `ContextStrategy = Overview`, `RerankMs = 0`. Không gọi Planner, bảng hay reranker. |
| 1 | Nêu file thứ 21, tính tiền, FX, nhiều SKU hoặc hỏi chi tiết | Giữ đường qua Planner khi bật. Kế hoạch đủ ba bước giữ cả phép tính và hai tìm kiếm. Đối chiếu cả khi Planner tắt hoặc trả kế hoạch rỗng. |
| 1 | Chọn nhánh thiếu tóm tắt, bộ lọc không khớp hoặc thiếu nguồn | Chỉ dùng bằng chứng được phép. Giữ cách xử lý riêng của từng công cụ và phạm vi tìm lại. |
| 2 | Bảng mới và `Figure` cũ có `regionType=table` | Với ba nhánh và `topK=5`, hàng 7 và 6 được bổ sung thành 5, 6, 7 khi đủ ngân sách. Hết ngân sách giữ 6, 7. Kiểm tra hai bảng xen văn bản, chunk trùng và kết quả đã có từ công cụ trước. |
| 2 | Node gốc, thiếu cha, con của bảng, hình thường, văn bản, hàng ở khoảng cách 8/9 và 24/25 | Đối chiếu nhánh được chọn trong bộ nhớ và trên PostgreSQL. Giữ hàng liền kề, thứ tự đọc, giới hạn token và phạm vi tài liệu, node, tenant. |
| 3 | Nhập tài liệu nhiều chunk rồi OCR lại một trang | So từng cặp nội dung–vector, vùng trang, cờ OCR và liên kết bảng. Khi chữ ký embedding khác, không thay trang. |
| 3 | NUL thật, chuỗi ký tự biểu diễn NUL, rollback và lease cũ | Lưu thành công đạt `Ready`. Khi v2 lỗi, job đạt `Failed` ở lần đầu, v1 vẫn active và lease cũ không thể ghi. |
| 4 | [Lời chào độc lập](../../../tests/DocMind.IntegrationTests/Wave4HardeningTests.cs#L303), lời chào kèm câu hỏi, có hoặc không có phiên | Chỉ lời chào độc lập trả ngay. Giữ kiểm tra quyền, quota và thứ tự sự kiện. Khi có phiên, tra được cặp tin nhắn theo `MessageId` và `InReplyToId`. |
| 4 | 24, 25 và hơn 128 nguồn, chỉ số lặp hoặc ngoài phạm vi, nguồn `[39]` và `[43]` | SSE đủ nguồn. Sau tải lại, danh sách tuân theo giới hạn và giữ chỉ số gốc. Kiểm tra snippet, trang, vùng, điểm chưa đo và điểm 0. |
| 5 | Lần đọc đầu không có chữ, [trích dẫn chia giữa các token](../../../tests/DocMind.UnitTests/ReferenceDataAndCitationFilterTests.cs#L40), chỉ còn chữ ở `Flush`, stream rỗng | Đo TTFT đúng một lần khi có chữ hợp lệ và giữ `null` nếu không có. Kiểm tra tổng token cache, nội dung lưu và thứ tự SSE. |
| 5 | Giả lập provider quá tải rồi hồi phục, hết số lần thử, hết thời gian, [lỗi giữa luồng](../../../tests/DocMind.IntegrationTests/ChatStreamFailureTests.cs#L13) và client hủy | Đếm lần mở và giải phóng stream. Không thử lại sau sự kiện đầu. Phân biệt HTTP 429 do quota trước SSE với lỗi provider trong SSE. |
| 6 | [`1.250` sau khi bỏ NUL](../../../tests/DocMind.UnitTests/V3Wave1And2AUnitTests.cs#L36), [`1.250.000` trong cột tiền](../../../tests/DocMind.UnitTests/OcrTableSheetExtractorTests.cs#L294), VND/JPY/KRW, số thập phân kiểu Mỹ, số âm, ô trống, boolean, cột trộn | Hai mẫu VND cho `1250` và `1250000`. Đối chiếu cả `ParseCell` riêng lẻ và `Create` theo cột để giữ hai cách diễn giải theo ngữ cảnh. |
| 6 | Cây nhiều tầng, chỉ tóm tắt gốc, node đã đủ dữ liệu, nội dung dài, mock và phản hồi JSON giả lập | So thứ tự bằng chứng, giới hạn độ dài, category/tags, số lần gọi, vector từng node và kết quả khi hủy. |
| 7 | Danh sách test ngay trước và sau chia file | Tên test và từng bộ dữ liệu của `Theory` giữ nguyên. Không mất 15 ca tích hợp gốc hoặc ca bổ sung, không tăng số ca bỏ qua vì thay đổi cấu trúc. |

## 4. Kiểm tra và bàn giao

[Kết quả tại `266ad54`](../../walkthrough.md#L1535) gồm 10 unit test và 15 integration test V3 đạt. Toàn backend có 236 unit và 371 integration đạt. Bảy ca tùy chọn bị bỏ qua gồm MinIO (1), bộ chuyển đổi DOC/soffice (5) và TimeClocks (1). Đây là số liệu lịch sử. Chất lượng câu trả lời với mô hình thật vẫn chưa được xác nhận.

### Trước và sau từng đợt

Chạy từ thư mục gốc với `DOCMIND_TEST_POSTGRES` trỏ đến PostgreSQL dành cho test. Dùng AI giả lập và không tải ONNX. Nếu test PostgreSQL bị bỏ qua vì thiếu cấu hình, chưa đủ điều kiện nghiệm thu.

```bash
unit_filter='FullyQualifiedName~V3Wave1And2A|FullyQualifiedName~DocumentTreeTests'
unit_filter+='|FullyQualifiedName~ReciprocalRankFusionTests|FullyQualifiedName~Wave2ReliabilityTests'
unit_filter+='|FullyQualifiedName~LayoutVisionChunkerTests|FullyQualifiedName~DocumentTextPostProcessorTests'
unit_filter+='|FullyQualifiedName~Wave4FeaturesTests|FullyQualifiedName~ReferenceDataAndCitationFilterTests'
unit_filter+='|FullyQualifiedName~OcrTableSheetExtractorTests'
dotnet test tests/DocMind.UnitTests --configuration Release --filter "$unit_filter"

integration_filter='FullyQualifiedName~V3Wave1And2A|FullyQualifiedName~DocumentTreeTests'
integration_filter+='|FullyQualifiedName~AdaptiveRetrievalTests|FullyQualifiedName~LiveV2RemediationTests'
integration_filter+='|FullyQualifiedName~FeedbackFollowupTests|FullyQualifiedName~ChatSessionScopeTests'
integration_filter+='|FullyQualifiedName~DurableStorageTests|FullyQualifiedName~OcrCacheAndReOcrTests'
integration_filter+='|FullyQualifiedName~ChatStreamFailureTests|FullyQualifiedName~RetrievalQualityTests'
integration_filter+='|FullyQualifiedName~Wave4HardeningTests|FullyQualifiedName~RagPipelineApiTests'
integration_filter+='|FullyQualifiedName~ContextualRetrievalTests'
dotnet test tests/DocMind.IntegrationTests --configuration Release --filter "$integration_filter"
```

Riêng đợt 7, chạy thêm lệnh sau trước và sau khi di chuyển test. So sánh danh sách đã sắp xếp theo tên và số ca thực chạy, gồm cả các ca mới của sáu đợt trước.

```bash
dotnet test tests/DocMind.IntegrationTests --configuration Release --list-tests --filter 'FullyQualifiedName~V3Wave1And2A'
```

### Trước mỗi commit cục bộ

```bash
bash scripts/verify.sh backend
git status --short --untracked-files=all
git diff --stat
git diff --check
```

1. Yêu cầu lệnh kiểm tra backend trả mã 0, Release có 0 cảnh báo, 0 lỗi và đủ test. **Không chấp nhận ca PostgreSQL nào bị bỏ qua.** So tên và lý do từng ca bỏ qua trước và sau trên cùng môi trường. Bảy ca ở mốc gốc là [MinIO](../../../tests/DocMind.IntegrationTests/DurableStorageTests.cs#L566), [DOC/soffice](../../../tests/DocMind.IntegrationTests/IngestionSecurityTests.cs#L209) và [TimeClocks](../../../tests/DocMind.IntegrationTests/TimeClocksLayoutTests.cs#L18). Khi có thêm dữ liệu hoặc dịch vụ, các ca tương ứng phải chạy và đạt. Dừng nếu có ca mất hoặc bị bỏ qua ngoài danh sách đã giải trình. Ghi lệnh, số ca đạt, lỗi, bỏ qua và rủi ro vào `docs/walkthrough.md`.
2. Nếu đầu ra thay đổi, dừng đợt đang làm, đối chiếu từng phần vừa tách với bản gốc và hoàn tác riêng phần gây lệch. Chạy lại ca bị ảnh hưởng rồi kiểm tra toàn backend trước khi tiếp tục. Giữ nguyên thay đổi của người khác.
3. Sau khi đạt, chỉ stage file thuộc đợt, rà `git diff --cached --stat` và `git diff --cached --check`. Mỗi đợt có một commit riêng trên `main` để thuận tiện kiểm tra hoặc hoàn tác. Không push.

## 5. Hai khác biệt cần giữ nguyên và xem xét riêng

- [Chat](../../../src/DocMind.Application/Services/RagChatService.cs#L177) rút gọn bằng chứng khi `SummaryOnly` bật. [FullPipeline trong evaluator](../../../src/DocMind.Application/Services/RetrievalEvaluator.cs#L55) lấy `full.Hits` và truyền vào `BuildMessages` ở dòng 141. Đồng nhất hai prompt có thể đổi kết quả đánh giá.
- [Dựng lại cây](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L473) đối chiếu chunk đã lưu theo vị trí và nội dung. Dùng chung toàn bộ quy trình chuẩn hóa của lần nhập mới có thể đổi liên kết nguồn. Giữ đường này riêng cho đến khi có kiểm thử dữ liệu cũ.

## 6. Kết quả

Sau bản sửa TTL `64d9210`, bảy đợt lần lượt là `671adaf`, `1e42d62`, `9d7d684`, `fdc6f2e`, `e9d9c65`, `afe0a8f`, `acdfe46`. [Kiểm tra backend cuối đợt](../../walkthrough.md) đạt 242 unit test và 381 integration test, bỏ qua 7 ca phụ thuộc fixture, không có cảnh báo Release. Các thay đổi hành vi đi theo kế hoạch riêng.
