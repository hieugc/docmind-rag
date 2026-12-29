# Plan: Kiểm thử định dạng tài liệu, OCR & ma trận 9 thành phần

> Trạng thái: **Draft — đã cập nhật theo commit `121b65f` + hardening (`63/0/0` targeted, `483/0/7` backend full); chưa nghiệm thu dữ liệu thật Genova/Canplas/Tigre**
> Liên quan: [`currency-conversion-fx-plan.md`](./currency-conversion-fx-plan.md) (FX v1 global direct đã triển khai) và `RAG-PRICE-COMPAT` trong `docs/AGENT-SETUP.md`.

## 1. Phạm vi định dạng & giới hạn mặc định (từ PDF nguồn)

13 đuôi file, 5 nhóm (**chỉ PDF và ảnh rời đi qua OCR**; định dạng `.xls` cũ không được hỗ trợ):

| Nhóm | Đuôi file | Cách xử lý |
| --- | --- | --- |
| PDF | `.pdf` | Render trang → nhận diện bố cục → sắp thứ tự đọc → Vision OCR theo vùng. Trích dẫn về trang và vùng PDF. |
| Ảnh rời | `.png` · `.jpg` · `.jpeg` · `.webp` | OCR ảnh như một trang. Không mặc định tách vùng chi tiết như PDF. |
| Bảng tính | `.xlsx` · `.csv` | Đọc ô, cột và dòng theo cấu trúc. Không OCR ảnh chèn trong sheet. |
| Word | `.docx` · `.doc` | Đọc nội dung tài liệu (`.doc` cần LibreOffice). Không mặc định OCR ảnh chèn. |
| Văn bản / dữ liệu | `.xml` · `.md` · `.markdown` · `.txt` | Đọc trực tiếp. XML có thể dẫn về XPath. |

Giới hạn mặc định: **10 tài liệu/tài khoản · 25 MiB/file** (quota thực tế tùy cấu hình).

## 2. Bộ mẫu kiểm thử đa nguồn (cần bổ sung vào fixture)

| Nguồn | Loại | Mốc đối chiếu trích xuất | Trạng thái trong `tests/*.cs` |
| --- | --- | --- | --- |
| **Genova** | Excel (`.xlsx`) | Dòng 14, mã `70120` → `12.55` | **Chưa có** |
| **Canplas** | Excel (`.xlsx`) | Dòng 19, mã `202152` → `30.10` | **Chưa có** |
| **Tigre USA** | PDF có lớp chữ | Trang 1, mã `100-3190` → `16.41` | **Chưa có** (cần bổ sung thêm ca PDF scan riêng) |

> **Lưu ý nghiệp vụ**: 3 mốc trên chỉ dùng để kiểm **trích xuất đúng và đủ 3 nguồn**, không phải 3 mặt hàng tương đương để cộng hoặc xếp hạng giá.

## 3. Đối chiếu Checklist OCR (Ca 01–09) với repo hiện tại

| Ca | Tình huống | Tiêu chí đối chiếu | Trạng thái test hiện có |
| --- | --- | --- | --- |
| **01** | PDF có lớp chữ | So mã hàng, số âm, dấu thập phân và vị trí trích dẫn với bản gốc. | **Một phần** (`LayoutDecoupledPdfParserTests.cs`, `StructuredTableQueryTests.cs`; thiếu fixture Tigre USA). |
| **02** | PDF scan / ảnh chụp | Thử bản rõ, mờ, nghiêng, cắt, chữ nhỏ; `Ready` không đồng nghĩa đọc đúng. | **Một phần** (`OcrQualityValidatorTests.cs`, `ExternalCorpusFixtureTests.cs` có `07_kaggle_scanned_ocr` nhưng phụ thuộc corpus ngoài). |
| **03** | Trang xoay / trắng / không tìm thấy vùng | Khôi phục hướng trang; bỏ qua trang trắng; fallback OCR cả trang khi có nội dung nhưng không thấy vùng. | **Một phần** (`AdaptivePdfTests.cs`, `PdfPageClassifierTests.cs`, `LayoutDecoupledPdfParserTests.cs`). |
| **04** | Hai–ba cột / header & footer | Đúng thứ tự đọc từng cột, không mất chú thích; tiếng Nhật viết dọc & chữ viết tay cần ca riêng. | **Một phần** (`LayoutReadingOrderTests.cs`; **chưa có** test tiếng Nhật viết dọc & chữ viết tay). |
| **05** | Bảng thường / bảng xuyên trang | So hàng, cột, đơn vị, trích dẫn; header lặp không tính thành dòng dữ liệu; chuyển `ParsedSheet` khi hợp lệ. | **Đã có nền tảng** (`OcrTableSheetExtractorTests.cs`). |
| **06** | Bảng lồng / ô gộp phức tạp | Bảng có `rowspan > 1` hoặc ô gộp ở dòng dữ liệu giữ dạng HTML để tìm kiếm, không ép thành bảng tính. | **Đã có** (`OcrTableSheetExtractorTests.cs:134` test `rowspan="2"`). |
| **07** | Hình / biểu đồ / sơ đồ / công thức | So chú thích, trục, chú giải, ký hiệu và số với ảnh gốc; mô tả đúng hình chưa chứng minh đúng mọi số liệu. | **Chưa có**. |
| **08** | Lỗi vận hành / quota | Thiếu Vision/ONNX/renderer báo `OCR_ENGINE_UNAVAILABLE` (503); kiểm riêng timeout, `429`, số trang gốc vs trang đã lập chỉ mục. | **Đã có** (`PdfEngineReadinessTests.cs:34,41`, `RetryPolicyTests.cs`, `DemoCostCapAndAccountLifecycleTests.cs`, `ExternalCorpusFixtureTests.cs`). |
| **09** | Trích dẫn / OCR lại | Mở đúng trang & vùng gốc; sau OCR lại dùng dữ liệu mới, không trộn bằng chứng cũ. | **Đã có** (`OcrCacheAndReOcrTests.cs`, `PdfStagePipelineTests.cs`). |

**Nguyên tắc khoanh vùng lỗi**:
- Giá sai ngay trong dữ liệu trích → kiểm OCR / parser.
- Giá trích đúng mà hỏi chung thiếu nguồn → kiểm truy vấn RAG.
- Với câu hỏi báo giá, không tự gộp khác tiền tệ, đơn vị hoặc cơ sở thuế (kết nối với [`currency-conversion-fx-plan.md`](./currency-conversion-fx-plan.md)).

## 4. Ma trận trường hợp test chi tiết theo 9 thành phần (Cần bổ sung)

| Thành phần | Ví dụ | Điều cần kiểm | Trạng thái repo |
| --- | --- | --- | --- |
| **Văn bản** | Tiêu đề, đoạn văn, danh sách, chữ viết tay, tiếng Nhật viết dọc | Đúng chữ, đúng thứ tự, giữ phân cấp tiêu đề. | Một phần (`LayoutReadingOrderTests.cs`, `DocumentTreeTests.cs`); **chưa có** chữ viết tay & tiếng Nhật viết dọc. |
| **Số liệu và trường nghiệp vụ** | Giá, số lượng, ngày, SKU, đơn vị, tiền tệ, VAT | Không nhầm mã với số lượng; giữ số 0 đầu, dấu âm và đơn vị. | **Đã có v1 (fixture tự tạo)** (`QuoteCompatibilityTests.cs`, `StructuredTableQueryTests.cs`, `QuoteCurrencyConversionTests.cs`: 2 Excel + bảng PDF OCR giả lập, VAT theo dòng, trích đúng trang/vùng, FX global direct & làm tròn `SUM`/`AVG`). **Chưa nghiệm thu dữ liệu thật** (Genova/Canplas/Tigre, bản scan Tigre, đổi đơn vị giữa 2 trang, bấm citation trên web). |
| **Bảng** | Báo giá, bảng nhiều tầng tiêu đề, ô gộp, bảng nối qua trang | Đúng quan hệ hàng–cột; giữ chú thích, đơn vị và dòng nguồn. | Một phần (`OcrTableSheetExtractorTests.cs`); **chưa có** fixture báo giá 3 nguồn & header nhiều tầng. |
| **Ảnh và hình minh họa** | Ảnh chụp, bản scan, ảnh có chữ, bản vẽ kỹ thuật | Phân biệt chữ nhìn thấy với phần AI diễn giải; dẫn đúng vùng ảnh. | **Chưa có**. |
| **Biểu đồ, sơ đồ, bản đồ** | Biểu đồ cột, lưu đồ, sơ đồ mạch, bản đồ có chú giải | Giữ nhãn, trục, chú giải, mũi tên; không bịa số từ hình. | **Chưa có**. |
| **Công thức và ký hiệu** | Phương trình toán, công thức hóa học, phân số, chỉ số trên/dưới | Giữ cấu trúc và ký hiệu, không biến thành chuỗi chữ phẳng sai nghĩa. | **Chưa có**. |
| **Biểu mẫu** | Ô điền, checkbox, radio, trường trống | Ghép đúng nhãn với giá trị; phân biệt ô trống, ô không tích và ô không đọc được. | **Chưa có**. |
| **Dấu và mã** | Con dấu, chữ ký tay, watermark, QR, mã vạch | Nhận ra sự hiện diện khác với giải mã QR hay xác thực chữ ký. | **Chưa có**. |
| **Chú thích và tham chiếu** | Caption, chú thích cuối trang, mục lục, link, số trang | Gắn chú thích với đúng bảng/hình; không trộn header/footer lặp vào nội dung chính. | **Chưa có**. |

### 4.1. Ca bổ sung đặc biệt (Phạm vi, xung đột & bố cục hỗn hợp)

| Ca bổ sung | Ví dụ cần test | Trạng thái repo |
| --- | --- | --- |
| **Một thông tin áp dụng cho nhiều dòng** | “Đơn vị: nghìn đồng” nằm trên bảng; dấu `*` ở một ô trỏ tới ngoại lệ VAT cuối trang. Kiểm ngoại lệ chỉ áp dụng đúng dòng. | **Chưa có** (liên kết trực tiếp với tiền đề `Scale` / `VatBasis` ở `currency-conversion-fx-plan.md`). |
| **Thông tin thay đổi phạm vi giữa chừng** | Trang 1 báo giá theo cái, trang 2 theo hộp; phụ lục có ngày hiệu lực khác. Không lấy đơn vị hay ngày của trang trước áp cho trang sau. | **Chưa có**. |
| **Nội dung bị sửa trên bản gốc** | Giá cũ bị gạch, giá mới viết tay bên cạnh, hoặc có dấu “HỦY”. Không lấy cả hai làm giá đang áp dụng. | **Chưa có**. |
| **Chữ OCR ẩn khác chữ nhìn thấy** | Lớp chữ ẩn ghi `100.000`, nhưng ảnh scan hiện `180.000`. So với hình gốc; nếu không chắc thì đánh dấu cần rà soát. | **Chưa có** (hiện PDF có lớp chữ vẫn đi qua luồng OCR ảnh trang). |
| **Một trang có nhiều kiểu bố cục** | Tiêu đề ngang toàn trang, thân hai cột, cuối trang lại có bảng ngang. Kiểm thứ tự đọc thay đổi đúng theo từng phần. | **Một phần** (`LayoutReadingOrderTests.cs`; cần thêm ca lai tiêu đề + 2 cột + bảng ngang). |
| **Số trang in khác số trang trong file** | Bìa không đánh số, phụ lục dùng `A-1`. Trích dẫn phải mở đúng trang vật lý, không chỉ khớp con số in trên giấy. | **Chưa có** (hiện citation dùng số trang vật lý PDF; cần kiểm chứng không lệch khi hiển thị nhãn `A-1`). |

## 5. Lộ trình bổ sung test

1. **P0 — Cổng nghiệm thu dữ liệu thật (3 nguồn báo giá)**: `RAG-PRICE-COMPAT` v1 đã có test fixture tự tạo; bước nghiệm thu tiếp theo là upload 3 file thật Genova (`70120` → `12.55`), Canplas (`202152` → `30.10`), Tigre USA (`100-3190` → `16.41`) trên môi trường test, mở đúng dòng/trang nguồn trên web, rồi lặp lại với bản scan Tigre và ca đổi đơn vị/ngày giữa trang 1 và trang 2.
2. **P1 — PDF scan, chữ viết tay & tiếng Nhật viết dọc**: bổ sung fixture ảnh/PDF thật cho thành phần *Văn bản* và Ca 02/04 (chấm tách biệt OCR quality vs retrieval), kèm ca **lớp chữ OCR ẩn khác ảnh scan** và **nội dung bị gạch/dấu “HỦY”**.
3. **P1 — Bảng nhiều tầng, bố cục hỗn hợp & Chú thích/Tham chiếu**: mở rộng `OcrTableSheetExtractorTests.cs` và `LayoutReadingOrderTests.cs` cho header nhiều tầng, bảng nối trang, bố cục hỗn hợp (tiêu đề ngang + thân 2 cột + bảng ngang), caption gắn đúng bảng/hình, loại trừ header/footer lặp, và **số trang in (`A-1`) khác số trang vật lý PDF**.
4. **P2 — Thành phần phi văn bản nâng cao**: tạo bộ đánh giá mẫu (real Vision LLM, chạy riêng khỏi CI deterministic) cho *Ảnh & bản vẽ*, *Biểu đồ/sơ đồ/bản đồ*, *Công thức*, *Biểu mẫu* (checkbox/radio/trống/không đọc được), và *Dấu/chữ ký/QR/mã vạch*.
5. **Gate**:
   - Deterministic unit + integration tests: `bash scripts/verify.sh backend`.
   - Live Vision/OCR benchmark: báo riêng là *not run* cho tới khi được cấp quyền và đo thực tế.
