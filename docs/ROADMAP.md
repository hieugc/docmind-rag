# Lộ trình nâng cấp DocMind RAG

**31/12/2026 · V3 hoàn thành 7 đợt refactor và kiểm tra Wave 2B trên 3 PDF · V4 N1.1 tiếp theo**

## Thứ tự triển khai

1. **V3 đã thực hiện.** [Bảy đợt refactor](plans/v3-backend-refactor/implementation_plan.md) kết thúc ở `acdfe46`. [Wave 2B](plans/v4-retrieval-upgrade/implementation_plan.md#wave-2b) tiếp tục từ mốc này. [Kết quả trên ba PDF](walkthrough.md#wave-2b-live) gồm chú thích VAT, ô OMB và phân biệt giá hiện hành với giá bị gạch. Giá đã hủy vẫn có thể cần kiểm tra thủ công khi hai lần OCR mâu thuẫn. Tài liệu cũ cần xử lý lại từ Auto hoặc Layout để lấy vùng từng bị loại.
2. **V4 N1.1 cần duyệt tiếp.** [Bộ đo](plans/v4-retrieval-upgrade/implementation_plan.md#n1) đã tách 23 tệp gốc khỏi chỉ mục cũ gồm 397 đoạn thuộc 21 tài liệu. Dùng chỉ mục cố định để đo xếp hạng và độ phủ. Dùng tệp gốc để đo toàn luồng từ nhập liệu tới trích dẫn. Ba ca OCR chưa đại diện cho toàn bộ Live V3.
3. **Các đợt sau.** Hoàn tất N1.2 và N1.3. Sau N1, làm N2 và N4 song song nếu có đủ nguồn lực. Chỉ thử N3 sau khi N2 xác định được dữ kiện cần tìm bù. Thứ tự ưu tiên tiếp theo là N5, N6, N7.

## Kết quả cần đạt từng đợt

| Đợt | Ưu tiên | Kết quả người dùng hoặc đội vận hành cần thấy | Khi nào mở rộng |
| --- | --- | --- | --- |
| [Wave 2B · OCR và layout V3](plans/v4-retrieval-upgrade/implementation_plan.md#wave-2b) | P0 | Giữ chú thích VAT 8% và mã OMB. Phân biệt giá hiệu lực 1,62 tỷ VND với giá đã hủy 1,85 tỷ VND, báo rõ khi chưa xác minh được. | So sánh khi chưa có cache, khi dùng lại cache và khi xử lý lại PDF cũ. Ghi riêng kết quả mô phỏng và kết quả với model thật. |
| [N1 · Đánh giá đa tài liệu, hạn mức OCR và theo dõi lỗi](plans/v4-retrieval-upgrade/implementation_plan.md#n1) | P0 | Tách top K trực tiếp, bằng chứng mở rộng và nguồn tìm bù. Làm rõ hạn mức 20/30 trang, đo lỗi reranker và chi phí, hỗ trợ OTLP tùy chọn. | Tái lập được số đo theo luồng, ghi mẫu số và phân biệt chỉ số không áp dụng với 0. |
| [N2 · Độ đầy đủ của bằng chứng](plans/v4-retrieval-upgrade/implementation_plan.md#n2) | P1 | Thấy rõ dữ kiện nào có nguồn, còn thiếu, mâu thuẫn, chưa xác định hoặc nằm ngoài phần đã lập chỉ mục. | Bộ ca N1 phân biệt được thiếu tài liệu với thiếu dữ kiện trong tài liệu đã tìm thấy. |
| [N3 · Truy xuất bổ sung có giới hạn](plans/v4-retrieval-upgrade/implementation_plan.md#n3) | P1 | Auto tối đa 2 vòng tổng cộng, gồm lượt đầu và một lượt tìm bù dùng chung với CRAG. | Sau N2, so với Fast trên cùng bộ ca. Chỉ mở rộng khi lợi ích đạt mức đã chốt với chi phí và độ trễ p95 cho phép. |
| [N4 · Chia đoạn tự thích ứng theo cấu trúc](plans/v4-retrieval-upgrade/implementation_plan.md#n4) | P1 | Tự động giữ bảng giá kèm chú thích VAT, hợp đồng kèm điều/khoản, báo cáo kèm kỳ và đơn vị mà không bắt người dùng chọn tay. | Thử từng nhóm cấu trúc sau N1, có thể làm song song với N2–N3. |
| [N5 · MCP Server chỉ đọc](plans/v4-retrieval-upgrade/implementation_plan.md#n5) | P2 | N5.1 cho phép liệt kê, tìm và đọc trích dẫn. N5.2 thêm hỏi đáp và tính bảng không lưu hội thoại. | Kiểm tra quyền, quota và mức sử dụng. Không tạo notebook, phiên hay tin nhắn. |
| [N6 · PageIndex nâng cao và Entity Index](plans/v4-retrieval-upgrade/implementation_plan.md#n6) | P2 | Tra một mã hàng, nhà cung cấp hay điều khoản để tìm đúng trang và phiên bản trên PostgreSQL. | Dùng bộ ca N1/N2 để chứng minh chỉ mục bổ sung cải thiện độ phủ. |
| [N7 · Đồng bộ URL và sitemap](plans/v4-retrieval-upgrade/implementation_plan.md#n7) | P2 | Nạp một URL, sau đó đồng bộ website qua sitemap, nhận biết nội dung thay đổi hoặc bị gỡ kèm kiểm soát SSRF. | Kiểm chứng đồng bộ lặp, xóa và khôi phục trước khi cân nhắc Drive hoặc SharePoint. |

## Quyết định sau lần đo đầu

| Tín hiệu quan sát được | Hành động ưu tiên |
| --- | --- |
| Dữ liệu mất ngay từ Stage 2/3 hoặc trang chưa được OCR | Xử lý Wave 2B và phạm vi trang/quota ở N1. Tìm nhiều vòng trên cùng chỉ mục không thể lấy lại dữ liệu bị thiếu. |
| Văn bản OCR có chú thích VAT nhưng đoạn được trả về thiếu chú thích | Thử N4 trên cùng kết quả OCR, giữ nguyên model và chiến lược tìm kiếm. |
| Dữ liệu đã có trong chỉ mục nhưng câu hỏi phụ chưa được trả lời | Dùng N2 chỉ ra phần thiếu, sau đó thử N3 trên chính phần đó. So hai chế độ trên cùng một phiên bản chỉ mục, kể cả khi N4 đang thử cách chia đoạn mới. |
| Chứng cứ đã đủ nhưng kết luận hoặc số tiền sai | Kiểm tra phép tính, cách tổng hợp và trích dẫn trước khi tăng số kết quả tìm kiếm. |

**Các hướng dài hạn P3** gồm Knowledge Graph, Notebook Wiki, Timeline đa tài liệu, Google Drive/SharePoint, BigQuery/Data Warehouse và Python SDK đóng gói rộng. Chỉ cân nhắc 3–4 vòng truy xuất sau khi đo N3. Trước mắt giữ PostgreSQL, pgvector và một pipeline PDF. [Quy tắc nghiệp vụ](BUSINESS-SPEC.md) và [đặc tả hiện hành](SPEC.md) giữ nguyên.

## Căn cứ đối chiếu

RAGFlow đã thay bốn mức Low, Medium, High, Ultra bằng chế độ Agentic từ v1.0.0-rc2. Chế độ truy xuất bổ sung của DocMind ở N3 là thiết kế riêng tối ưu cho ngân sách và độ trễ. Xem [lịch sử phiên bản](https://ragflow.io/docs/v1.1.0/release_notes), [cấu hình chat](https://ragflow.io/docs/v1.1.0/chat_configuration) và [vòng truy xuất của RAGFlow v1.1.0](https://github.com/infiniflow/ragflow/blob/v1.1.0/internal/service/agentic_pipeline.go#L39-L144).

Các hướng mở rộng tham khảo [chia đoạn](https://ragflow.io/docs/v1.1.0/configure_chunker_component), [biên dịch tri thức](https://ragflow.io/docs/v1.1.0/knowledge_compilation/overview), [công cụ MCP](https://ragflow.io/docs/v1.1.0/mcp_tools) và [nguồn dữ liệu](https://ragflow.io/docs/v1.1.0/add_data_source/data_source_configuration) của cùng phiên bản.
