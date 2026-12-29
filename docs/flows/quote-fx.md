# Quote Compatibility & Direct FX

Trạng thái: triển khai backend ở `121b65f`. Luồng này không thêm tool FX cho planner. Sơ đồ: [RAG Archify](../diagrams/docmind-rag-workflow.html) · [Quote & FX tương tác](../diagrams/docmind-langflow-pipelines.html) (tab 5).

```mermaid
flowchart LR
    Q["Câu hỏi gốc"] --> T{"Tính bảng + yêu cầu FX?"}
    T -->|"Không"| B["Bảng xác định hoặc RAG thường"]
    T -->|"Có"| V["Kiểm tra cú pháp và ngày as-of"]
    V -->|"Không hợp lệ"| E["Báo lỗi cú pháp FX"]
    V -->|"Hợp lệ"| R["Đọc dòng giá trong scope"]
    B -->|"Nếu tính giá"| R
    R --> C{"Đủ SKU, quy cách nếu có,<br/>giá, tiền, đơn vị, VAT, scale?"}
    C -->|"Không"| X["Loại khỏi tổng, giữ bằng chứng"]
    C -->|"Có"| F{"Khác tiền đích<br/>và có yêu cầu FX?"}
    F -->|"Không"| G["Nhóm giá tương thích"]
    F -->|"Có"| D["Đọc tỷ giá trực tiếp active<br/>PostgreSQL theo as-of"]
    D -->|"Thiếu hoặc cũ hơn 7 ngày"| X
    D -->|"Hợp lệ"| G
    G --> O["Kết quả decimal + citation"]
    X --> O
```

| Bước | Hành vi v1 |
| --- | --- |
| **Trích xuất** | Excel/CSV và bảng OCR hợp lệ giữ dòng nguồn. Caption hoặc chú thích VAT chỉ được gắn trong cùng vùng HTML OCR khi xác định rõ. Không suy từ tên file, trang lân cận hoặc dấu chưa giải được. |
| **Tương thích** | Tính theo nhóm SKU/quy cách, tiền tệ, đơn vị và VAT; áp `Scale` trước phép tính. Dòng thiếu/khác cơ sở bị tách hoặc loại có lý do, giữ trích dẫn. Chỉ cột giá được quy đổi; `COUNT` và số lượng không dùng FX. |
| **Hỏi quy đổi** | Ví dụ `SUM(Price) in VND as of 2026-12-29`. Đặt cụm FX ở cuối; ngày ISO `YYYY-MM-DD` hoặc dùng ngày kinh doanh Việt Nam nếu bỏ trống. Câu chỉ liệt kê báo giá giữ luồng planner bình thường. |
| **Tỷ giá** | PostgreSQL chọn bản ghi global active đúng chiều có `EffectiveDate <= asOf`. Không có tỷ giá hoặc cũ hơn 7 ngày thì loại dòng khỏi tổng đích, không lấy 0/1 để thay. Cùng tiền tệ không tra DB. |
| **Kết quả** | Giữ giá gốc, số quy đổi trước làm tròn, ngày, nguồn và revision tỷ giá khi có, và citation dòng Excel/trang + vùng PDF. Làm tròn ở kết quả nhóm; chỉ `SUM` hiện chênh lệch với tổng các dòng đã làm tròn. |
| **Nhập tỷ giá** | `PUT /api/admin/fx-rates` chỉ dùng Admin hiện hữu. Lưu lịch sử và chỉ có một revision active mỗi cặp/ngày; không có API quản trị riêng theo tenant. |

**Chưa thuộc v1:** tenant override, pivot/nghịch đảo, đồng bộ tỷ giá ngoài, tự ghép chú thích ngoài vùng/xuyên trang. Bộ backend xác định đã kiểm; chưa nghiệm thu bộ quote công khai bằng OCR live hay thao tác citation trên UI. Migration chưa áp vào DB đang sử dụng ở lần nghiệm thu này.

### Đầu vào nghiệm thu trên Mac

- Trong `test-corpus/live-quotes/`, Canplas PDF có mã `202152` tại trang vật lý **3** với giá **30.10**. Trang 14 lặp mã ở bảng trọng lượng, không phải giá. Đây là PDF; ca P0 hai Excel + một PDF vẫn cần **Canplas XLSX** và **Genova XLSX**. Mốc Genova bản đã đối chiếu trước: dòng 14, mã `70120` → **12.55**.
- Tigre PDF local là bản **DWV0119**, hiệu lực tháng 01/2019: tại trang 1, mã `100-3189` → **2.79**, mã `100-3190` → **3.83**. Bản scan trang 1 không có lớp chữ; mốc kỳ vọng phải khớp ảnh trang 1, không dùng **16.41** của bảng Tigre phát hành tháng 02/2024.
- Đây là mốc soi nguồn, chưa phải kết quả OCR/Q&A. Chỉ nhập tỷ giá giả vào DB hoặc stack thử nghiệm tách biệt: `PUT /api/admin/fx-rates` ghi tỷ giá **global** trong DB của stack đó, không chỉ notebook. Khi kiểm FX, cần dòng có đủ metadata; có thể trả cảnh báo không so sánh được thay vì cưỡng ép ba SKU khác nhau thành một tổng.

**Source:** [quote query](../../src/DocMind.Application/Services/StructuredTableQueryService.Quotes.cs) · [FX parser](../../src/DocMind.Application/Services/QuoteCurrencyConversion.cs) · [PostgreSQL](../../src/DocMind.Infrastructure/Persistence/PostgresExchangeRateStore.cs) · [tests](../../tests/DocMind.IntegrationTests/QuoteCompatibilityTests.cs).
