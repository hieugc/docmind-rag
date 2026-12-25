# DocMind Demo Cost-Cap, Partial PDF Ingestion & Account Lifecycle

* **Author:** hieugc
* **Date:** 2026-12-26

## Overview

DocMind RAG đang vận hành ở chế độ demo cho tối đa 5 tester được mời qua email (mỗi người tối đa 5 PDF đang hoạt động, mỗi PDF xử lý tối đa 20 trang) cùng 1 tài khoản Admin, dưới ngân sách API khoảng \$5/tháng (Gemini cho Vision OCR và Chat, OpenAI `text-embedding-3-small` cho Embedding). Admin kiểm tra hệ thống hằng ngày, gia hạn hoặc khóa/mở lại tester khi cần.

Mục tiêu của đợt cải tiến này là giữ chi phí từ các tài khoản tester nằm trong giới hạn dự đoán được giữa các lần kiểm tra hằng ngày mà không làm giảm độ chính xác trích dẫn và cấu trúc layout của pipeline v3.1 (`LayoutDecoupledVision`). Tốc độ xử lý là mục tiêu phụ sau kiểm soát chi phí và độ chính xác.

## Analysis

Đối chiếu trực tiếp giả thuyết với mã nguồn hiện tại của `docmind-rag` cho thấy các điểm cần xử lý trước khi thiết kế chi tiết:

### 1. Đếm trang vật lý vs. Chặn bão request khi lỗi/chia batch
* **Thực trạng trong code:** `VisionLlmOcrService.ProcessSliceAsync` gọi `TryReservePageAsync` bên trong vòng retry, và `TryExecuteSingleRegionAsync` lại gọi thêm khi leo thang hoặc tách vùng lỗi. Ngoài ra `LayoutDecoupledPdfParser` chia batch theo từng `PromptTask` (`ocr.vision.text`, `table`, `formula`, `figure`), nên 1 trang có nhiều loại vùng sẽ gọi API nhiều lần và trừ nhiều đơn vị vào `ocr_daily_usage` (khóa theo `(TenantId, UtcDay)`).
* **Giải pháp:** Tách làm 2 bộ đếm rõ ràng: (a) đặt chỗ trang vật lý đúng 1 lần trước khi tách batch theo task, và (b) đặt trần số lượt gọi Vision API / retry mỗi ngày (`MaxOcrCallsPerDay`) để chặn vòng lặp bisect/retry tiêu tốn token bất thường trên 1 trang khó.

### 2. Cắt PDF ở trang 20 trước Stage 1 & Cảnh báo chat
* **Thực trạng trong code:** `LayoutDecoupledPdfParser.ParseAsync` chạy Stage 1 (`PopplerPdfRenderer`) và Stage 2 (`OnnxDocLayoutDetector` + crop PNG) cho toàn bộ `totalPages`, rồi mới chạy Stage 3 song song và ném `OcrQuotaExceededException` khi vượt `MaxOcrPagesPerFile`. Nếu upload file 25 trang với giới hạn 20, hệ thống đã tiêu tiền OCR 20 trang rồi mới làm fail cả tài liệu.
* **Giải pháp:** Cắt ngay trước Stage 1 (`effectivePages = Math.Min(totalPages, maxOcrPagesPerFile)`), lưu `OriginalPageCount` và `IndexedPageCount` lên `KnowledgeDocument`, hiển thị nhãn giới hạn trên UI nguồn, và chèn thông báo tất định vào ngữ cảnh chat của `RagChatService` khi tài liệu trong phạm vi hỏi bị cắt trang để tránh trả lời sai "không tìm thấy" cho nội dung ở trang 21 trở đi. Khi áp dụng, cần cập nhật có phiên bản trong `BUSINESS-SPEC.md` (hoặc ghi rõ ngoại lệ cho giới hạn demo).

### 3. Chặn lách quota qua xóa tài liệu nhưng vẫn cho dọn workspace
* **Thực trạng trong code:** `CountLogicalDocumentsAsync` chỉ đếm bản ghi có `DeletedFromWorkspaceAtUtc == null`, và `DELETE /api/documents/{id}` mặc định `preserveLogs = false` sẽ gọi `store.DeleteAsync(id)` xóa cứng bản ghi khỏi DB.
* **Giải pháp:** Chặn xóa cứng đối với tài khoản non-Admin (`preserveLogs = true` bắt buộc phía server). Giữ giới hạn tối đa **5 file đang hoạt động** (`MaxDocuments = 5`) để tester có thể xóa file cũ dọn chỗ upload file mới, nhưng chặn tiêu thụ cộng dồn bằng **trần tổng số trang OCR** cho mỗi tài khoản tester (ví dụ tối đa `100` trang OCR cộng dồn).

### 4. Đo usage theo tài khoản & Vòng đời tài khoản 2 chiều
* **Thực trạng trong code:** `AuthAndAdminEndpoints` chỉ có `POST /api/admin/accounts/{id}/revoke` (`IsRevoked = true`) một chiều, chưa có API/UI mở lại (`IsRevoked = false`) hoặc gia hạn `ExpiresAtUtc`, và chưa lưu số liệu token/call theo từng tài khoản.
* **Giải pháp:** Ghi nhận bộ đếm số nguyên theo `(AccountId, TenantId, UtcDay)` (`OcrPages`, `OcrApiCalls`, `OcrInputTokens`, `OcrOutputTokens`, `ChatCalls`, `ChatInputTokens`, `ChatOutputTokens`, `EmbeddingTokens`) đọc từ `UsageContent` của `Microsoft.Extensions.AI`, hiển thị ở `AccountsPanel.tsx` cùng thao tác khóa/mở lại 2 chiều và gia hạn TTL. Không cần bảng giá USD động theo từng model (YAGNI).

## Goals vs. Non-Goals

* **In-Scope Goals:**
  * Đếm quota OCR theo trang vật lý (1 lần/trang) tách bạch với trần số lần gọi API/retry mỗi ngày.
  * Cắt PDF dài hơn giới hạn về `1..MaxOcrPagesPerFile` (20 trang) trước Stage 1, lưu metadata cắt trang và cảnh báo rõ trên UI + trong câu trả lời chat.
  * Bắt buộc soft-delete với tester, giữ tối đa 5 file đang hoạt động, và áp trần tổng số trang OCR cộng dồn cho mỗi tài khoản tester.
  * Ghi telemetry token/call/page theo từng tài khoản và bổ sung API/UI khóa/mở lại 2 chiều (`IsRevoked`) + gia hạn `ExpiresAtUtc`.
  * Giữ tách 4 `PromptTask` và đặt `MaxRegionsPerBatch = 6` trong `.env.local` để giảm chi phí system prompt lặp.
* **Out-of-Scope Non-Goals:**
  * Áp trần request/document riêng cho tài khoản Admin (Admin chỉ giữ `MaxOcrPagesPerDay` hiện có; các trần chi tiết chỉ áp cho tài khoản user/tester).
  * Gộp chung các `PromptTask` khác loại (`table`, `formula`, `text`, `figure`) vào cùng 1 batch OCR.
  * Bảng tính tiền USD thời gian thực hoặc billing tự động.
  * Mở khóa Fast-path đọc embedded text từ `PdfPig` (giữ nguyên nguyên tắc v3.1 chỉ dùng `LayoutDecoupledVision`).

## Alternatives Weighed

1. **Chặn theo trang + fail cả file như hiện tại:** Bị loại vì khi file > 20 trang vẫn tiêu tiền OCR 20 trang trước khi fail ở trang 21.
2. **Khóa cứng 5 lần upload trọn đời cho mỗi tài khoản:** Bị loại bởi tác giả vì tester không thể xóa file thử nhầm để upload file khác; thay bằng giới hạn 5 file đang hoạt động kết hợp trần tổng số trang OCR cộng dồn.
3. **Gộp `text` + `figure` hoặc gộp cả 4 `PromptTask` vào 1 batch/trang:** Bị loại bởi tác giả để giữ độ chính xác chuyên biệt của từng loại vùng (`ocr.vision.text`, `table`, `formula`, `figure`), chỉ nâng `MaxRegionsPerBatch` lên `6`.
4. **Áp trần request/tài liệu riêng cho Admin:** Bị loại bởi tác giả; trần mới chỉ áp cho tài khoản tester/user, Admin vẫn giữ cơ chế hiện tại.
5. **Làm engine tính USD theo bảng giá từng model trong DB:** Bị loại (YAGNI) vì bảng giá API thay đổi thường xuyên và quy mô 5 tester chỉ cần đếm số trang + token + số lần gọi theo ngày.

## Key Decisions & Staging for Next Steps

Các quyết định đã chốt để đưa vào `/egm-draft`:
1. **Quota tài khoản tester:** Tối đa `5` file đang hoạt động (`MaxDocuments = 5`), bắt buộc soft-delete (`preserveLogs = true` với non-Admin), giới hạn mỗi file `1..20` trang (cắt trước Stage 1 kèm thông báo UI + ngữ cảnh chat), và chặn cộng dồn theo **tổng số trang OCR** của từng tài khoản (ví dụ `100` trang).
2. **Batching & độ chính xác OCR:** Giữ nguyên tách 4 `PromptTask`, chỉnh `MaxRegionsPerBatch = 6` trong `.env.local`, sửa `TryReservePageAsync` để tính theo trang vật lý + thêm trần call/retry ngày.
3. **Phạm vi trần & nền:** Trần mới chỉ áp cho tài khoản user/tester; Admin và `QueryRewrite` giữ cơ chế hiện có (tắt mặc định `OcrEscalation`).
4. **Vòng đời tài khoản & quan sát chi phí:** Bổ sung telemetry usage theo tài khoản và API/UI bật-tắt 2 chiều (`IsRevoked`) + gia hạn `ExpiresAtUtc`.
