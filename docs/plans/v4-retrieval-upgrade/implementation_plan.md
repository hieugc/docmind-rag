---
RequestFeedback: true
UserFacing: true
---

# V4 · Kế hoạch nâng cấp truy xuất, xử lý tài liệu và tích hợp

**V3 Wave 2B đã kiểm tra trên 3 PDF · V4 duyệt riêng từng đợt** · Mốc so sánh `acdfe468f5e89c3227da1b88e2ec7dcf05e671d0` · 31/12/2026

**Tiếp theo là [V4 N1.1](#n1).** [Bảy đợt refactor V3](../v3-backend-refactor/implementation_plan.md) và Wave 2B đã thực hiện riêng. [Walkthrough](../../walkthrough.md#wave-2b-live) ghi kết quả, giới hạn của ba ca có model thật và trạng thái cache. Xem [roadmap](../../ROADMAP.md) để chọn đợt tiếp theo.

## Mốc và quy tắc đối chiếu

1. Ghi commit, cấu hình, phiên bản bộ nhận dạng, prompt, model, hạn mức, tập tài liệu và chỉ mục gốc. [Live Test V3](../../../README.md#L418) chạy ở `33ff9ca`. Mốc `266ad54` đã xử lý Wave 1 và 2A. Tái hiện riêng VAT, OMB và giá bị gạch trên `acdfe46` sau refactor.
2. Cố định hai bộ dữ liệu cho [N1.1](#n1). Dùng PDF gốc để đo từ ảnh tới câu trả lời trước và sau Wave 2B. Dùng cùng đoạn văn, bảng và chỉ mục đã lưu để đo riêng truy xuất. Giữ nguyên câu hỏi, đáp án chuẩn và cấu hình khi so sánh. Không quy phần cải thiện do OCR cho thuật toán xếp hạng.
3. Đối chiếu [quy tắc lọc nhiễu và khóa cache](../../BUSINESS-SPEC.md#L24). Giữ một pipeline PDF, chỉ cứu vùng bị gắn nhãn nhiễu khi có căn cứ phân loại lại. Nếu cần đổi quy tắc loại nhiễu hoặc công thức khóa, trình riêng thay đổi có phiên bản trước khi triển khai phần đó. Giữ nguyên hai đặc tả trong đợt lập kế hoạch.
4. Chốt phạm vi file, ảnh hưởng tới dữ liệu đã lưu và cách quay lui cho từng bản sửa. Sau khi duyệt, viết test tái hiện qua parser hoặc dịch vụ công khai với ảnh, detector và Vision giả lập. Kiểm tra test biên dịch được và thất bại đúng ở assertion.

<a name="wave-2b"></a>

## V3 · Wave 2B · P0 · Sửa lỗi đầu vào

**Kết quả trên phạm vi duyệt.** Truy vấn VAT và OMB trả đúng số liệu, trang và vùng trong cả hai trường hợp nhập mới và xử lý lại. Giá hiệu lực luôn đúng 1,62 tỷ VND. Giá cũ 1,85 tỷ được xác nhận khi hai lần đọc khớp. Khi nhập mới, hai lần đọc mâu thuẫn nên trả yêu cầu xác minh, không đưa con số nghi vấn vào câu trả lời. Giữ giới hạn này khi đánh giá V4.

### Phạm vi Wave 2B

- Tách dữ liệu nghiệm thu khỏi các notebook gốc. Chỉ gửi ba PDF Q4.1, Q3.2 và Q4.3 tới OpenAI với `gpt-4.1-mini` và `text-embedding-3-small`. Đo riêng ba ca này, giữ nguyên tập 23 tệp và bản chụp chỉ mục gốc cho N1.1.
- Sửa `LayoutDecoupledPdfParser.Stage1And2.cs` và `OcrDiagnosticsAbstractions.cs` để Inspector giữ nhãn gốc và lý do phân loại lại. Khi tiêu đề có vạch ngăn ô mã biểu mẫu, tách ô có chữ trong giới hạn vùng và giữ tọa độ riêng. Phần đọc điểm ảnh đặt trong `LayoutDecoupledPdfParser.MarginText.cs`. Bổ sung tín hiệu kiểm tra nội bộ trong `RagAbstractions.cs`, `OcrQualityValidator.cs`, `VisionLlmOcrService.cs`, `LayoutDecoupledPdfParser.Stage3Ocr.cs`, `OcrPageProcessor.cs` và `DocumentIngestionService.cs`. Đồng bộ model hiệu lực và dấu cấu hình của lần chạy gián đoạn trong `LayoutDecoupledPdfParser.cs`. Tách quy tắc giá trong `OcrAmountReview.cs` và áp dụng khi dựng bảng ở `OcrTableSheetExtractor.cs`.
- Kiểm thử parser, Inspector, cache, OCR lại và các stage trong `LayoutDecoupledPdfParserTests`, `AdminOcrInspectorTests`, `OcrCacheAndReOcrTests`, `PdfStagePipelineTests`, kiểm thử quy tắc giá và bảng trong unit test. Không sửa UI, endpoint, công thức khóa vùng hoặc schema EF. Chẩn đoán mới dùng trường tùy chọn để đọc được bản cũ.
- Đọc lại kết quả OCR theo validator hiện hành. Giá đã hủy cần hai lần đọc khớp, có căn cứ về trạng thái. Khi thiếu model thứ hai, có thể kiểm tra riêng vùng với model chính trong hạn mức, nếu thiếu bằng chứng vẫn giữ cờ. Chỉ dùng lại kết quả xác minh có dấu phiên bản và cấu hình phù hợp. Tách văn bản gốc trong Inspector khỏi số chưa chắc chắn dùng cho truy xuất.
- Khi quay lui, dùng lại build `acdfe46`, khôi phục phiên bản tài liệu trước nếu đã đổi bản active và giữ cache theo cấu hình tương ứng. Không tự xử lý lại thư viện hoặc dọn cache cũ. Dùng Layout hoặc Auto trên bản sao để lấy vùng từng bị lọc.

### 2B.1 · Giữ chú thích VAT và mã OMB ở Stage 2

[Stage 2](../../../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.Stage1And2.cs#L140) vẫn giữ dấu màu và mã vạch dưới dạng `figure`. [Phân tích nét và dòng](../../../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.MarginText.cs) cho phép đổi vùng `abandon` có bằng chứng chữ ở lề thành `plain_text`. Tiêu đề rộng có đường kẻ dọc và ô bên phải có chữ được tách khi còn ngân sách. [Inspector](../../../src/DocMind.Application/Abstractions/OcrDiagnosticsAbstractions.cs#L5) giữ nhãn gốc, lý do và vị trí đầu tiên trong thứ tự đọc. Các ảnh cắt dùng chung `RawIndex` và có bbox riêng. Các vùng còn là nhiễu bị loại trước OCR. Không dùng lớp chữ ẩn.

**Nghiệm thu.** Trang Solar Q4.1 phải giữ cả ý “chưa bao gồm” và VAT 8%. Mẫu IRS SS-4 phải giữ `OMB No. 1545-0003`. Kiểm tra từ vùng được giữ tới đoạn đã lập chỉ mục và trích dẫn đúng trang. Loại số trang, đầu trang lặp vô nghĩa và vùng trống, vẫn giữ điều khoản có nghĩa dù lặp. Đối chiếu [dấu màu và mã vạch](../../../tests/DocMind.IntegrationTests/LayoutDecoupledPdfParserTests.cs#L1074) và [dữ liệu gốc của Inspector](../../../tests/DocMind.IntegrationTests/AdminOcrInspectorTests.cs#L99).

### 2B.2 · Xác minh số tiền bị gạch bỏ ở Stage 3

[Q4.3](../../../README.md#L427) có giá hiệu lực **1.620.000.000 VND** và giá đã hủy **1.850.000.000 VND**. Bản ghi OCR của lần thử cũ vẫn giữ `SUPERSEDED` nhưng đọc giá đã hủy thành `1.950.000.000`, với `ocrConfidence=0.95`, `cacheHit=false`, `needsReview=false`. Lỗi đọc xảy ra ngay lần gọi đầu. Kiểm tra việc tái dùng kết quả sai ở mục 2B.3.

- Khi số tiền đi kèm dấu gạch, `SUPERSEDED` hoặc `ĐÃ HỦY BỎ`, phân biệt trạng thái hiệu lực của giá với mức chắc chắn khi đọc chữ số. Giữ giá đã hủy để tra lịch sử, loại khỏi phép tính giá hiện hành. Nếu chưa xác minh được số cũ, chỉ rõ phần cần kiểm tra và vẫn trả giá hiệu lực khi có căn cứ riêng.
- Truyền [`ForceNeedsReview`](../../../src/DocMind.Application/Services/OcrQualityValidator.cs#L10) qua [quyết định xác minh](../../../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs#L301), [Stage 3](../../../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.Stage3Ocr.cs#L175), [OCR lại từng trang](../../../src/DocMind.Application/Services/OcrPageProcessor.cs#L11) và [Inspector](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L799). Cờ cuối phải nhất quán ở chẩn đoán, dữ liệu lưu, segment và chunk. Lưu lý do trong chẩn đoán. Tránh bật lại cờ chỉ vì kết quả đã xác minh vẫn còn dấu gạch.
- [So sánh hai lần đọc](../../../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs#L513) theo bằng chứng xác minh. Khi cả hai hợp lệ, điểm tin cậy cao hơn chưa đủ để chọn giá. Kiểm tra ca có bằng chứng rõ hơn dù điểm thấp hơn, hai lần đọc mâu thuẫn chưa phân giải, phản hồi hỏng, thiếu model xác minh và hết ngân sách. Với ca chưa giải quyết, giữ `NeedsReview` và không khẳng định số còn nghi vấn. Kiểm tra lô một vùng và nhiều vùng, giới hạn theo trang, tài liệu, quota và hủy yêu cầu.

### 2B.3 · Kiểm tra cache cùng từng bản sửa

[Stage 3](../../../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.Stage3Ocr.cs#L387) dùng phiên bản validator, mã cấu hình Stage 2, model OCR hiệu lực và các phiên bản prompt. Checkpoint cũng dùng mã Stage 3. [Kiểm tra cache vùng](../../../src/DocMind.Infrastructure/AI/VisionLlmOcrService.cs#L534) giữ nguyên `ImageHash` và phạm vi tenant, provider, model.

[OcrResult](../../../src/DocMind.Application/Abstractions/RagAbstractions.cs#L47) truyền trạng thái xác minh, cờ kiểm tra và lý do. [OcrCacheEntry](../../../src/DocMind.Domain/Entities/OcrCacheEntry.cs#L6) dùng trường `Warning` hiện có để lưu dấu xác minh nội bộ cho giá đã đối chiếu. Dấu gắn với phiên bản validator, nhà cung cấp, model xác minh, ngưỡng và nội dung OCR. Không chuyển dấu này thành cảnh báo cho người dùng. Giá nhạy cảm thiếu dấu hợp lệ phải được đọc lại. Không xóa cache hàng loạt.

| Tình huống | Kết quả cần kiểm chứng |
| --- | --- |
| Nhập mới, sau đó lặp lại với cùng cấu hình | Kết quả, cờ kiểm tra và nguồn trùng nhau. Không gọi lại Vision cho kết quả hợp lệ có thể dùng lại. |
| Thay quy tắc phân loại ở 2B.1 | Tăng [phiên bản cấu hình Stage 2](../../../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.Stage1And2.cs#L395). Giữ ảnh Stage 1 hợp lệ, chạy lại layout và tạo kết quả Stage 3 tương ứng. Chỉ tái dùng vùng có cùng đầu vào và chính sách hợp lệ. |
| Tăng `ValidatorVersion` khi đổi quy tắc ở 2B.2, đổi prompt hoặc đổi model | Giữ Stage 1–2 khi còn hợp lệ. Không nhận kết quả cũ như đã xác minh. Kiểm tra cả cache vùng, manifest, lần chạy bị gián đoạn và cách ly tenant, provider, model. |
| Chạy lại trên tài liệu cũ | [Auto](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L252) cần manifest đúng cấu hình. [Embed](../../../src/DocMind.Infrastructure/Ocr/ObjectPdfStageStore.cs#L156) có thể dùng bản mới nhất đã lưu. Không dùng riêng Embed để nghiệm thu OCR. [OCR lại trang](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L572) chỉ đọc ảnh vùng đã lưu, nên cần chạy lại từ Layout để lấy vùng từng bị loại. |

**Điều kiện chuyển bước.** Đối chiếu [cache theo vùng](../../../tests/DocMind.IntegrationTests/LayoutDecoupledPdfParserTests.cs#L269), [xác minh OCR](../../../tests/DocMind.IntegrationTests/LayoutDecoupledPdfParserTests.cs#L535) và [chạy lại từng stage](../../../tests/DocMind.IntegrationTests/PdfStagePipelineTests.cs#L176). Giữ phiên bản tài liệu đang dùng nếu xử lý lại thất bại. Ghi riêng kết quả giả lập và kết quả trên PDF với model thật. N1.1 vẫn đo được trên chỉ mục cố định trong khi chờ xác nhận chất lượng OCR thực tế.

## Hành vi truy xuất hiện tại cần giữ khi đo V4

- [AgentPlanner](../../../src/DocMind.Application/Services/AgentPlanner.cs#L16) đã có ba công cụ. Khi bật, kế hoạch có tối đa ba bước, mỗi bước tìm kiếm nhận tối đa sáu truy vấn. [Luồng thu thập](../../../src/DocMind.Application/Services/RagChatService.Agent.cs#L172) có thể tìm bù một lần khi thiếu nguồn hoặc không có kết quả. [Test hiện tại](../../../tests/DocMind.IntegrationTests/AdaptiveRetrievalTests.cs#L145) kiểm tra số lần tìm bù. N2–N3 bổ sung khả năng quyết định dựa trên dữ kiện còn thiếu.
- Giữ [phép tính bảng bằng C#](../../../src/DocMind.Application/Services/StructuredTableQueryService.cs#L187), [ngân sách ngữ cảnh hiệu lực](../../../src/DocMind.Application/Abstractions/SystemSettingsAbstractions.cs#L38) và [tìm kiếm lai](../../../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.HybridSearch.cs#L82). Khi biết kích thước cửa sổ model, ngưỡng lấy toàn bộ ngữ cảnh là giá trị nhỏ hơn giữa mức cấu hình (mặc định 40.000 token) và 60% cửa sổ đó. Ghi rõ reranker nào được bật trong từng lần đo.
- Dùng cùng [phạm vi tài liệu và nhánh cây](../../../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.DocumentTree.cs#L330) xuyên suốt các vòng. Giữ tenant, notebook, lựa chọn của người dùng, phiên bản đang hoạt động, kiểm tra phiên và quota. Văn bản OCR, nội dung web và kết quả công cụ chỉ là dữ liệu tham khảo, không cấp quyền gọi công cụ hay mở rộng phạm vi.

<a name="n1"></a>

## N1 · P0 · Đánh giá đa tài liệu, hạn mức OCR và telemetry gọn

### N1.1 · Đo riêng thứ hạng và độ phủ bằng chứng

**Đã chuẩn bị dữ liệu, chưa triển khai phép đo.** [Mốc trước Wave 2B](../../walkthrough.md#wave-2b-live) giữ 23 tệp gốc của 4 notebook và bản chụp chỉ mục có 397 đoạn kèm vector, 216 nút, 16 bảng, 124 dòng. PDF có mật khẩu và CSV rỗng chỉ tham gia kiểm tra nhập liệu. Trước N1.1, kiểm tra lại mã băm, gán nguồn bắt buộc và vị trí bằng chứng theo phiên bản tài liệu. Không dùng các đoạn đã OCR lại để thay dữ liệu xếp hạng gốc.

[FullPipeline](../../../src/DocMind.Application/Services/RetrievalEvaluator.cs#L55) hiện đưa toàn bộ `full.Hits` vào [hàm tìm thứ hạng](../../../src/DocMind.Application/Services/RetrievalEvaluator.cs#L246). [Báo cáo tổng hợp](../../../src/DocMind.Application/Services/RetrievalEvaluator.cs#L218) còn dùng lại mọi ca để tính MRR nếu không còn ca xếp hạng sau khi lọc. Sửa phép đo trước khi thay đổi chiến lược tìm kiếm.

1. Mở rộng [ca đánh giá](../../../src/DocMind.Domain/Models/RagModels.cs#L143) với danh sách nguồn bắt buộc, dữ kiện, vị trí bằng chứng và kết quả từ chối mong đợi. Dùng ID ổn định kèm phiên bản để phân biệt tệp trùng tên. Giữ khả năng đọc ca một nguồn và báo cáo cũ.
2. [RetrieveAsync](../../../src/DocMind.Application/Services/RagChatService.cs#L310) đã tách `Ranked` và `Hits`. Bổ sung thứ hạng trực tiếp vào [hợp đồng trả kết quả từng nhánh](../../../src/DocMind.Application/Abstractions/DocumentTreeAbstractions.cs#L64) qua cả [đường song song](../../../src/DocMind.Infrastructure/Persistence/ParallelRetrieval.cs#L25) và [đường tuần tự](../../../src/DocMind.Application/Services/RagChatService.Agent.cs#L229). Khi đo, hợp nhất riêng các kết quả trực tiếp bằng quy tắc hiện hành, loại trùng theo `ChunkId` rồi lấy tối đa K đoạn đầu. Ghi riêng bằng chứng sau mở rộng và sau tìm bù, kèm vòng, bước và công cụ. Không đổi danh sách hay thứ tự nguồn gửi chat để phục vụ phép đo.
3. Tính **Multi-document Recall@K** bằng số nguồn bắt buộc khác nhau có trong K đoạn trực tiếp đầu tiên chia cho tổng số nguồn bắt buộc. RR@K là nghịch đảo thứ hạng đầu tiên khớp đáp án trong K đoạn. MRR@K là trung bình RR@K của các ca áp dụng. Với kế hoạch nhiều bước, báo theo bước có xếp hạng và đo độ phủ cuối trên toàn yêu cầu. Không gán thứ hạng cho hàng tính bằng SQL, tóm tắt, đoạn lân cận hoặc nguồn do tìm bù bổ sung.
4. Ca có xếp hạng và đáp án nhưng tìm trượt được 0. Ca chỉ tính bảng, lấy toàn văn, tổng quan thuần hoặc từ chối không qua xếp hạng có chỉ số thứ hạng `null`. Ca không có nguồn bắt buộc được chấm riêng về từ chối. Báo mẫu số của từng chỉ số và trả `null` khi không có ca áp dụng.
5. [Các trường cũ](../../../src/DocMind.Domain/Models/RagModels.cs#L169) có kiểu bắt buộc. Dùng trường tùy chọn mới kèm phiên bản cách tính hoặc DTO có phiên bản, giữ hợp đồng cũ. Kiểm tra [REST, SSE và tải lại báo cáo](../../../src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs#L210) trên cả dữ liệu cũ và mới. Giao diện phải phân biệt chưa áp dụng với 0. Đối chiếu chênh lệch về `SummaryOnly` ở mục 5 của [kế hoạch refactor](../v3-backend-refactor/implementation_plan.md), thông báo nguồn thiếu và giới hạn trang giữa evaluator và chat.

**Phạm vi N1.1 đã duyệt.** Dùng báo cáo JSON phiên bản 2 trong cột hiện có, không migration. Đầu vào thêm `requiredSources` với ID, phiên bản và các dữ kiện kèm vị trí. Đầu ra thêm `retrieval` ở từng ca và toàn báo cáo. Giữ các trường bắt buộc cũ, POST, SSE và chính sách quota. Khi quay lui, bản cũ có thể bỏ qua trường bổ sung. Không so các báo cáo khác phiên bản phép đo.

- `Domain/Models` gồm `RagModels.cs` và `EvalRetrievalModels.cs`. Trong Application, đổi `DocumentTreeAbstractions.cs`, `RagChatService.cs`, `RagChatService.Agent.cs`, `RetrievalEvaluator.cs` và thêm `RetrievalEvaluation.cs`. Dùng riêng dữ liệu xếp hạng để chấm, giữ nguyên danh sách nguồn chat. Đối chiếu prompt của hai đường gọi.
- Infrastructure chuyển kết quả nhánh trong `ParallelRetrieval.cs`. API kiểm tra dữ liệu trong `ChatAndEvalEndpoints.cs`. Phía web dùng các ô sẵn có trong `EvalPanel.tsx` và `evalSummary.ts` để phân biệt giá trị không áp dụng với số 0.
- Kiểm tra qua `RetrievalEvaluationTests.cs` ở unit và integration, cập nhật kiểu trả về của fake trong `V3Wave1And2ATests.TableFusion.cs` và `FeedbackFollowupTests.cs`. Bổ sung contract web trong `web/tests/evalSummary.test.mjs`. Ghi kết quả và bộ ca đối chứng trong tài liệu V4, roadmap và walkthrough. Giữ dữ liệu gốc ngoài Git.

**Ba ca nghiệm thu với K = 3.** Dùng ba báo giá giả lập A, B, C cùng SKU và đơn vị. [Ba mẫu OCR hiện có](../ocr-and-format-test-plan.md) dành cho kiểm thử trích xuất vì chúng là ba mặt hàng khác nhau.

| Ca | Dữ liệu kiểm thử | Kết quả |
| --- | --- | --- |
| Cắt đúng K | Truyền thẳng danh sách A₁, A₂, B₁, C₁ cho phép tính, độc lập với `DiverseTop`. | Recall@3 đa tài liệu bằng 2/3. Nếu chỉ kỳ vọng C thì `Hit@3 = false` và `RR@3 = 0`. |
| Mở rộng trong một tệp | A₁, B₁, C₁ đã có đủ ba nguồn. C₂ là đoạn lân cận chứa VAT của C. | Độ phủ nguồn vẫn 3/3, chỉ độ phủ dữ kiện tăng. [PostgreSQL](../../../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.DocumentTree.cs#L165) và [bộ nhớ](../../../src/DocMind.Application/Services/DocumentTreeContext.cs#L59) chỉ mở rộng trong cùng tài liệu. |
| Tìm bù nguồn thiếu | Bật Planner và `RequireCoverage` với A, B, C trong phạm vi. Lượt đầu chỉ trả A và B. [CRAG](../../../src/DocMind.Application/Services/RagChatService.Agent.cs#L172) tìm lại riêng C. | Recall@3 ban đầu vẫn 2/3, độ phủ nguồn cuối đạt 3/3. Nếu C vẫn thiếu VAT thì ghi nhận thiếu dữ kiện. |

Kiểm tra thêm ca chỉ có kết quả không xếp hạng, ca hỗn hợp, hai tệp trùng tên, nhánh chạy song song trả về khác thứ tự và trường hợp reranker lỗi. So sánh danh sách nguồn, trích dẫn và số lần gọi dịch vụ với mốc gốc.

### N1.2 · Đồng bộ hạn mức OCR

[Backend](../../../src/DocMind.Api/appsettings.json#L85) mặc định 30 trang, [form cấp tài khoản](../../../web/components/manage/AccountsPanel.tsx#L24) khởi tạo 20 và [bảng tài khoản](../../../web/components/manage/AccountsPanel.tsx#L390) cũng hiện 20 khi thiếu giá trị. [Parser](../../../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs#L166) lấy mức nhỏ hơn giữa cấu hình hệ thống hiệu lực và giới hạn tài khoản nếu có, rồi [giới hạn số trang trước khi xử lý](../../../src/DocMind.Infrastructure/Parsing/LayoutDecoupledPdfParser.cs#L82).

- Hiển thị riêng mức hệ thống, mức tài khoản, giới hạn hiệu lực và số trang đã lập chỉ mục. Chốt cách hiển thị khi tài khoản chưa đặt giới hạn trước khi đồng bộ form và tài liệu. Không tự chọn 20 hay 30 làm mặc định mới.
- Kiểm tra PDF 50 trang với hệ thống 30 và tài khoản lần lượt không đặt, 20, 40. Khi các quota khác còn đủ, số trang xử lý lần lượt phải là 30, 20, 30. Đối chiếu thông báo trong chat với [test PDF bị cắt](../../../tests/DocMind.IntegrationTests/DemoCostCapAndAccountLifecycleTests.cs#L386). Không tự tăng hạn mức cho tài khoản hiện hữu.
- Tách tính năng chọn khoảng trang (ví dụ trang 250–270) và OCR bổ sung thành đề xuất riêng sau khi đo chi phí, vì [thông báo hiện tại](../../../src/DocMind.Application/Services/RagChatService.cs#L479) giả định bắt đầu từ trang 1.

### N1.3 · Theo dõi lỗi và chi phí

- Cho phép bật OTLP exporter qua biến môi trường để xuất [các chỉ số hiện có](../../../src/DocMind.Application/Services/DocMindTelemetry.cs#L8). Tắt mặc định khi chạy cục bộ. Không yêu cầu dựng toàn bộ hệ thống thu thập và hiển thị log ở N1.
- Bổ sung structured log và counter rõ ràng cho [fallback của Cross-Encoder](../../../src/DocMind.Infrastructure/AI/HttpCrossEncoderReranker.cs#L81) và sự kiện bị rớt ở [retry log](../../../src/DocMind.Api/RetryFileLoggerProvider.cs#L51) (chỉ dùng tệp này để chẩn đoán cục bộ, không dùng làm audit log). Duy trì luồng trả lời khi exporter gián đoạn và không ghi nội dung tài liệu, prompt hay khóa truy cập vào log.

**Bàn giao N1.** Lưu bộ ca, phiên bản chỉ mục, model, cấu hình, số mẫu và kết quả theo từng luồng. Báo Recall@K đa tài liệu, MRR@K, độ phủ nguồn và dữ kiện, độ chính xác số và hàng bảng, tỷ lệ từ chối đúng, Faithfulness, độ chính xác và độ bao phủ trích dẫn, độ liên quan câu trả lời, tỷ lệ ca chấm được, số vòng, fallback, p95 TTFT và tổng thời gian, token và chi phí mỗi câu. Tách kết quả giả lập khỏi số đo trên model thật.

<a name="n2"></a>

## N2 · P1 · Kiểm tra từng dữ kiện trước khi trả lời

1. Trong [luồng thu thập bằng chứng](../../../src/DocMind.Application/Services/RagChatService.Agent.cs#L37), lập danh sách dữ kiện theo nguồn và yêu cầu thực tế của câu hỏi. Với báo giá, có thể gồm SKU, đơn vị, số lượng, giá hiệu lực, VAT, ngày tỷ giá và bảo hành. Gắn từng kết luận với ID, phiên bản, trang, vùng và dòng tương ứng.
2. Phân biệt đã xác minh, thiếu trong bằng chứng hiện có, mâu thuẫn và chưa xác định. Chỉ kết luận “chưa lập chỉ mục” khi biết vị trí dữ kiện nằm ngoài các trang đã xử lý. Một lần tìm trượt chưa chứng minh tài liệu thiếu thông tin. Giá đã hủy và số đang chờ kiểm tra không tham gia tính giá hiệu lực.
3. Trước khi [phát trích dẫn qua SSE](../../../src/DocMind.Application/Services/RagChatService.cs#L143), chốt nguồn đủ điều kiện và đánh số. Độ phủ bằng số dữ kiện bắt buộc đã xác minh chia cho tổng số bắt buộc, loại mục không áp dụng. Sau khi sinh, đối chiếu từng nhận định với nguồn được dẫn và báo cả tỷ lệ nhận định có căn cứ lẫn số ca chấm được.

**Nghiệm thu.** Đủ A, B, C nhưng thiếu VAT của C thì chỉ nêu phần so sánh có căn cứ và chỉ rõ dữ kiện thiếu. Nếu phụ lục mâu thuẫn với bảng giá, dẫn cả hai vị trí và không tự chọn giá thắng. Một nguồn ở tenant khác, nhánh chưa chọn hoặc bản cũ không được xuất hiện trong prompt, kết quả hay trích dẫn. Đối chiếu [ca VAT theo hàng](../../../tests/DocMind.IntegrationTests/QuoteCompatibilityTests.cs#L24) và [quy tắc quy đổi](../currency-conversion-fx-plan.md).

<a name="n3"></a>

## N3 · P1 · Truy xuất bổ sung có giới hạn

Chỉ thử Auto sau khi N2 chỉ ra dữ kiện còn thiếu. Một vòng là một lượt lập và chạy các bước tìm bằng chứng dựa trên thông tin đã biết. Nhiều truy vấn song song trong cùng lượt vẫn là một vòng. Thử lại do lỗi kỹ thuật vẫn tiêu ngân sách gọi dịch vụ.

| Chế độ thử nghiệm | Chính sách đề xuất |
| --- | --- |
| Fast | Giữ nguyên luồng hiện hành, kể cả một lần tìm bù có điều kiện. |
| Auto (ưu tiên thử trước) | Tối đa **2 vòng tổng cộng**. Vòng 1 chạy kế hoạch ban đầu. Vòng 2 là một lần tìm bù nguồn hoặc dữ kiện còn thiếu. [CRAG hiện có](../../../src/DocMind.Application/Services/RagChatService.Agent.cs#L172) dùng chung suất này. |

Đặt trần chung cho số lần gọi công cụ, token, chi phí và thời gian của cả yêu cầu. Nếu CRAG đã chạy, không mở vòng thứ ba. Dừng khi đủ bằng chứng, không có thông tin mới, chỉ còn trang xác định chưa OCR, hết ngân sách hoặc người dùng hủy. Giữ nguyên phạm vi tenant, notebook, phiên bản và nhánh đã chọn. Chỉ cân nhắc 3–4 vòng khi có số đo lợi ích và chi phí cùng độ trễ p95 trên bộ ca N1.

**Nghiệm thu.** Dùng model giả lấy mã hợp đồng ở vòng 1, tìm đúng phụ lục ở vòng 2. Kiểm tra ca CRAG đã chạy mà vẫn thiếu VAT, đủ ngay từ vòng 1, lặp bằng chứng, hết quota và hủy trước vòng 2. Kiểm đếm vòng và số lần gọi riêng. Chỉ phát một bộ trích dẫn cuối qua SSE trước token đầu. Giữ [phạm vi tìm bù](../../../tests/DocMind.IntegrationTests/AdaptiveRetrievalTests.cs#L190), lời chào, tổng quan thuần và [xử lý lỗi giữa stream](../../../tests/DocMind.IntegrationTests/ChatStreamFailureTests.cs#L13).

<a name="n4"></a>

## N4 · P1 · Chia đoạn tự thích ứng theo cấu trúc tài liệu

Có thể bắt đầu sau N1, song song với N2. [Nhập lần đầu](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L311) và [OCR lại](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L600) đều gọi chunker theo từng segment. Bổ sung bước nhận diện theo nhóm trước vòng lặp này. Tận dụng [liên kết bảng qua trang](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L869) và giữ liên kết giữa các đoạn cùng vị trí gốc của từng đoạn. Khi thiếu căn cứ, dùng `General` tương thích với [MarkdownAwareTextChunker](../../../src/DocMind.Application/Services/MarkdownAwareTextChunker.cs#L66). Chỉ xem xét cho admin chọn lại khi đo được xung đột.

| Nhóm cấu trúc tự động | Đơn vị cần giữ cùng nhau | Ca đối chứng |
| --- | --- | --- |
| Bảng giá / Báo giá (`Quotation`) | SKU, đơn vị, hàng giá, tiêu đề và chú thích VAT / điều kiện đi kèm | Ngoại lệ VAT của một dòng không lan sang dòng khác. Tiêu đề lặp không được cộng vào tổng. |
| Hợp đồng / Pháp lý (`Contract`) | Chương, điều, khoản, điểm và tham chiếu phụ lục | Hai điều cùng số trong hai hợp đồng phải dẫn về đúng tài liệu và trang. |
| Báo cáo tài chính (`FinancialReport`) | Kỳ, đơn vị, hàng bảng và thuyết minh | Không trộn năm, cột hoặc hệ số nghìn và triệu khi bảng qua trang. |

**Nghiệm thu.** So sánh từng nhóm với `General` trên cùng kết quả OCR. Kiểm tra bảng và chú thích ở hai vùng riêng, bảng qua trang, [xử lý lại từ dữ liệu đã lưu](../../../src/DocMind.Application/Services/DocumentIngestionService.cs#L252) và OCR lại một trang. Kiểm tra lại các liên kết sang trang bên cạnh, giữ nguyên nội dung ngoài trang được sửa. Lưu phiên bản chiến lược cùng chỉ mục. Nếu OCR còn hợp lệ, chia lại đoạn không gọi Vision. Bảo toàn trang, bbox, dòng, XPath và chỉnh sửa thủ công hoặc báo xung đột trước khi thay thế. Nếu lập chỉ mục mới thất bại, bản cũ vẫn truy xuất được.

<a name="n5"></a>

## N5 · P2 · MCP Server chỉ đọc trên backend .NET

Đặt lớp giao tiếp MCP tại API, gọi tầng Application với danh tính đã xác thực của từng client. [Worker thư viện](../../../cloudflare/src/libraryRetrieval.ts#L77) có cơ chế tìm kiếm riêng. Chốt cách cấp, giới hạn, thu hồi token và nhu cầu migration trước khi ước lượng chi phí.

1. **N5.1 · Tra cứu.** Bắt đầu với `list_notebooks`, `list_documents`, `search_documents` và `get_citation`. Kiểm tra quyền trên từng lần đọc, kể cả đọc lại trích dẫn bằng ID cũ. Không nhận tenant do client tự chọn. [GET /api/notebooks](../../../src/DocMind.Api/Endpoints/NotebookAndDocumentEndpoints.cs#L16) có thể tạo notebook mặc định. MCP gọi [ListNotebooksAsync](../../../src/DocMind.Infrastructure/Persistence/PostgresDocumentStore.cs#L35) trực tiếp qua Application. Tenant mới phải nhận danh sách rỗng.
2. **N5.2 · Hỏi đáp và tính bảng.** Chỉ mở `ask_documents` và `query_tables` sau khi có đường gọi không lưu hội thoại. Chat hiện có thể [tạo phiên và notebook mặc định](../../../src/DocMind.Application/Services/RagChatService.cs#L362), [ghi tin nhắn và cập nhật phiên](../../../src/DocMind.Application/Services/RagChatService.cs#L249). Tái sử dụng phần truy xuất và tính toán, áp dụng [kiểm tra quota](../../../src/DocMind.Api/Endpoints/ChatAndEvalEndpoints.cs#L75) và ghi nhận mức sử dụng đúng một lần theo chính sách.

**Nghiệm thu.** Với dữ liệu giả lập đã có, dùng client nhỏ so sánh tập nguồn hợp lệ qua REST và MCP cho cùng danh tính và lựa chọn. So sánh dữ liệu trước và sau cả khi thành công, lỗi và hủy. Không tạo hay sửa notebook, tài liệu, phiên hoặc tin nhắn. Kiểm tra token hết hạn, truy cập chéo tenant, nguồn bị thu hồi, hết quota và tính phí trùng. Chỉ sau đó mới cân nhắc `get_document_tree`, `get_document_summary` và nhu cầu SDK.

<a name="n6"></a>

## N6 · P2 · PageIndex nâng cao và Entity Index trên PostgreSQL

Mở rộng [cây tài liệu](../../../src/DocMind.Application/Services/DocumentTreeBuilder.cs#L63) với đường dẫn chương và khoảng trang. Thử chỉ mục thực thể trên PostgreSQL cho SKU, nhà cung cấp và hợp đồng. Mỗi liên kết giữ tenant, notebook, tài liệu, phiên bản và đoạn gốc. Phân biệt chỉ mục phục vụ truy xuất với [nội dung do Studio tạo](../../../src/DocMind.Application/Services/StudioService.cs#L167).

**Nghiệm thu.** Tra cùng SKU ở hai nhà cung cấp phải thấy hai nguồn riêng. Bí danh trùng nhau cần có thêm bằng chứng định danh trước khi gộp. Khi thay v1 bằng v2, xóa nguồn hoặc bỏ chọn nhánh, truy vấn không còn trả liên kết cũ. Nếu v2 lỗi, v1 vẫn dùng được. So sánh với cây hiện tại trên cùng bộ ca N1/N2 trước khi đầu tư sâu hơn.

<a name="n7"></a>

## N7 · P2 · Đồng bộ URL và sitemap

Bắt đầu với một URL đơn lẻ, sau đó mở rộng sang sitemap. Gắn định danh nguồn ngoài, phiên bản nội dung và mốc đồng bộ với tenant và notebook. Đưa nội dung qua [luồng nạp có thể khôi phục](../../../src/DocMind.Application/Services/DocumentIngestionService.Durable.cs#L187). Giới hạn miền, địa chỉ mạng, số lần chuyển hướng, dung lượng, thời gian và quota. Kiểm tra lại đích ở từng bước chuyển hướng để phòng SSRF.

**Nghiệm thu.** Chốt lịch đồng bộ và thời gian lưu bản cũ trước khi tự động hóa. Đồng bộ hai lần nội dung không đổi không nhân đôi tài liệu hoặc embedding. Khi bị ngắt, tiếp tục từ mốc đã ghi. Không suy diễn xóa từ một lần quét dở. Phân biệt nguồn bị gỡ với quyền bị thu hồi. Chặn truy xuất ngay khi quyền bị thu hồi và kiểm tra chuyển hướng tới mạng nội bộ.

## Điều kiện triển khai và bàn giao từng đợt

1. Duyệt từng đợt theo danh sách file, hợp đồng API/DTO, phạm vi dữ liệu, nhu cầu migration và cách quay lại hành vi cũ. Với N2 trở đi, chốt trước mức cải thiện cần đạt và trần chi phí, độ trễ p95 theo số đo N1. Chỉ so sánh hai lần chạy dùng cùng cách chấm và dữ liệu đầu vào tương ứng.
2. Với thay đổi hành vi, viết test qua hợp đồng công khai, xác nhận biên dịch thành công và thất bại ở assertion trước khi sửa. Dùng PostgreSQL test và dịch vụ giả lập. Không gọi AI thật hoặc tải ONNX trong test tự động. Dừng mở rộng ngay khi có bằng chứng vượt tenant, notebook, phiên bản hoặc nhánh được phép.
3. Chạy `bash scripts/verify.sh backend` cho backend hoặc `bash scripts/verify.sh` khi có giao diện, kiểm tra migration bằng `bash scripts/ef-check.sh` nếu thay đổi schema và kiểm tra trình duyệt nếu đổi UI. Áp dụng [quy tắc dự án](../../../AGENTS.md). Lưu kết quả, số ca bỏ qua, số đo trước và sau, rủi ro cùng quyết định giữ hay tắt tính năng trong [walkthrough](../../walkthrough.md). Ghi rõ phần chưa kiểm chứng bằng model thật.

[Roadmap](../../ROADMAP.md) lưu các đề xuất dài hạn về Knowledge Graph, Notebook Wiki, Timeline đa tài liệu, Google Drive/SharePoint, BigQuery/Data Warehouse và Python SDK. Các mục này chưa có lịch triển khai.
