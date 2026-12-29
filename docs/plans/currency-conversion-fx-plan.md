# Plan: Công cụ chuyển đổi tỷ giá lấy từ Database (`DB-Backed FX Tools`)

> Trạng thái: **v1 đã triển khai (`121b65f` + hardening, `63/0/0` targeted / `483/0/7` backend full); các mục mở rộng nằm ở backlog**
> **Đã làm trong v1:** tỷ giá **global trực tiếp** trong PostgreSQL (`ExchangeRate`), chỉ quy đổi khi người dùng yêu cầu rõ ràng đặt cuối câu (`SUM(Price) in VND [as of YYYY-MM-DD]`), thiếu (`missing_rate`) hoặc quá hạn > 7 ngày (`stale_rate`) thì **loại khỏi tổng** kèm lý do, làm tròn `round-at-total` và báo chênh lệch làm tròn ở `SUM`, chặn ký hiệu tiền tệ mâu thuẫn (`CurrencyMatchesAmount`), fallback múi giờ `Asia/Ho_Chi_Minh` → `SE Asia Standard Time`, unique index **chỉ lọc bản ghi đang active (`IsActive = true`)**.
> **Còn trong backlog (chưa triển khai):** tenant override (`TenantId`), `inverse`/`pivot`, `RateType` (`buy_*`/`sell`), `warn` mode cấu hình qua `SystemSettings`, actor ID cá nhân (`CreatedBy`/`UpdatedBy`), đồng bộ tự động bên ngoài, API tra cứu/vô hiệu hóa mở rộng.
> Liên quan: [`ocr-and-format-test-plan.md`](./ocr-and-format-test-plan.md) (ma trận kiểm thử định dạng, OCR và cổng nghiệm thu dữ liệu thật Genova/Canplas/Tigre).

## 1. Mục tiêu & Nguyên tắc thiết kế

Cho phép hệ thống quy đổi tiền tệ **tất định (deterministic)** bằng tỷ giá lưu trong PostgreSQL trước khi so sánh, xếp hạng hoặc cộng gộp giá xuyên nhiều nguồn (Excel, CSV, PDF OCR báo giá).

Nguyên tắc bắt buộc:
- **Không hardcode tỷ giá** trong code, prompt hay config tĩnh.
- **Không bịa tỷ giá / không dùng `0` khi thiếu**: nếu thiếu tỷ giá hoặc tỷ giá quá hạn (stale), trả về trạng thái `unavailable` / `incompatible` và tách nhóm theo từng tiền tệ gốc.
- **Giữ nguyên chứng từ gốc**: mọi kết quả quy đổi luôn giữ cả `originalAmount`, `originalCurrency`, `convertedAmount`, `targetCurrency`, `rate`, `effectiveDate`, `source` và `citation` nguồn.
- **Ưu tiên theo tenant & nguồn**: hỗ trợ tỷ giá **global** (`TenantId = NULL`) và ghi đè theo **tenant** (`TenantId = <guid>`). Thứ tự chọn bản ghi tất định: *tenant override mới nhất `<= asOfDate`* → *global mới nhất `<= asOfDate`* → *không có (báo thiếu)*. Khi có nhiều `Source` trùng cùng `EffectiveDate` và cùng phạm vi tenant, ưu tiên: `manual` → `DefaultFxSource` cấu hình trong `SystemSettings` → `UpdatedAtUtc` mới nhất.

## 2. Thiết kế Database & EF Core Migration

### 2.1. Entity mới: `src/DocMind.Domain/Entities/ExchangeRate.cs`

| Cột | Kiểu đề xuất | Ràng buộc / Ghi chú |
| --- | --- | --- |
| `Id` | `Guid` | PK |
| `TenantId` | `Guid?` | `NULL` = tỷ giá dùng chung (global); có giá trị = ghi đè riêng cho tenant |
| `BaseCurrency` | `string` (ISO-4217, len 3) | Luôn uppercase (`USD`, `VND`, `EUR`, `JPY`…) |
| `QuoteCurrency` | `string` (ISO-4217, len 3) | Luôn uppercase, khác `BaseCurrency` |
| `RateType` | `string` (enum-like) | `mid` (mặc định) \| `buy_cash` \| `buy_transfer` \| `sell` |
| `Rate` | `decimal` | PostgreSQL `numeric(20, 8)`, bắt buộc `> 0` |
| `EffectiveDate` | `DateOnly` | Ngày áp dụng tỷ giá |
| `Source` | `string` | Ví dụ: `manual`, `vietcombank`, `ecb`, `openexchangerates` |
| `IsActive` | `bool` | Cho phép vô hiệu hóa bản ghi sai mà không xóa lịch sử |
| `UpdatedBy` | `string?` | Email/ID admin hoặc `system` |
| `CreatedAtUtc` | `DateTimeOffset` | Thời điểm tạo bản ghi |
| `UpdatedAtUtc` | `DateTimeOffset` | Thời điểm cập nhật gần nhất |

### 2.2. Index & Ràng buộc PostgreSQL
- Unique index cho global **(v1 đang lọc active)**: `(BaseCurrency, QuoteCurrency, EffectiveDate, Source)` (mở rộng `RateType` ở backlog) `WHERE IsActive = true` (và tách `TenantId IS NULL` / `IS NOT NULL` khi triển khai tenant override ở backlog).
- Unique index cho tenant *(backlog)*: `(TenantId, BaseCurrency, QuoteCurrency, RateType, EffectiveDate, Source)` `WHERE TenantId IS NOT NULL AND IsActive = true`.
- Check constraint: `Rate > 0`, `BaseCurrency <> QuoteCurrency`, `RateType IN ('mid', 'buy_cash', 'buy_transfer', 'sell')`.
- Lookup index: `(BaseCurrency, QuoteCurrency, RateType, EffectiveDate DESC, IsActive)`.

### 2.3. Tích hợp `DocMindDbContext`
- Thêm `DbSet<ExchangeRate> ExchangeRates` trong `src/DocMind.Infrastructure/Persistence/DocMindDbContext.cs`.
- Cấu hình fluent mapping rõ ràng, giữ nguyên migration cũ.
- Tạo migration mới trong `src/DocMind.Infrastructure/Persistence/Migrations/`.

## 3. Contracts tầng Application

Tạo file mới `src/DocMind.Application/Abstractions/CurrencyConversionAbstractions.cs`:

```csharp
public sealed record ExchangeRateRecord(
    Guid Id,
    Guid? TenantId,
    string BaseCurrency,
    string QuoteCurrency,
    string RateType,       // "mid" | "buy_cash" | "buy_transfer" | "sell"
    decimal Rate,
    DateOnly EffectiveDate,
    string Source,
    DateTimeOffset UpdatedAtUtc);

public sealed record ExchangeRateLeg(
    string BaseCurrency,
    string QuoteCurrency,
    string RateType,
    decimal Rate,
    DateOnly EffectiveDate,
    string Source,
    bool Inverted,
    bool IsStale);

public sealed record ResolvedExchangeRate(
    string BaseCurrency,
    string QuoteCurrency,
    string RateType,
    decimal Rate,
    DateOnly EffectiveDate, // ngày cũ nhất trong các Legs (conservative freshness)
    string Source,          // tóm tắt nguồn (hoặc "multi" nếu pivot trộn 2 nguồn)
    string ResolutionPath,  // "identity" | "direct" | "inverse" | "pivot:<CODE>"
    IReadOnlyList<ExchangeRateLeg> Legs,
    bool IsStale);

public sealed record CurrencyConversionResult(
    bool Succeeded,
    decimal OriginalAmount,
    string OriginalCurrency,
    string TargetCurrency,
    decimal? ConvertedAmount,
    ResolvedExchangeRate? RateUsed,
    string? ErrorCode,     // "missing_rate" | "stale_rate" | "invalid_currency"
    string? Message);

public interface IExchangeRateStore
{
    Task<ExchangeRateRecord?> GetLatestRateAsync(
        Guid? tenantId,
        string baseCurrency,
        string quoteCurrency,
        string rateType,
        DateOnly? asOfDate,
        CancellationToken ct = default);

    Task<IReadOnlyList<ExchangeRateRecord>> ListRatesAsync(
        Guid? tenantId,
        string? baseCurrency,
        string? quoteCurrency,
        string? rateType = null,
        int limit = 100,
        CancellationToken ct = default);

    Task<ExchangeRateRecord> UpsertRateAsync(
        ExchangeRateRecord rate,
        string? updatedBy,
        CancellationToken ct = default);
}

public interface ICurrencyConversionService
{
    Task<ResolvedExchangeRate?> ResolveRateAsync(
        Guid? tenantId,
        string fromCurrency,
        string toCurrency,
        string rateType = "mid",
        DateOnly? asOfDate = null,
        CancellationToken ct = default);

    Task<CurrencyConversionResult> ConvertAsync(
        decimal amount,
        string fromCurrency,
        string toCurrency,
        Guid? tenantId = null,
        string rateType = "mid",
        DateOnly? asOfDate = null,
        CancellationToken ct = default);
}
```

### Quy tắc tính tỷ giá (`CurrencyConversionService`)
1. Chuẩn hóa mã tiền tệ sang ISO-4217 uppercase (nhận diện alias an toàn như `VNĐ`, `đ`, `₫` → `VND`; `US$` → `USD`; riêng ký hiệu mơ hồ `$` nếu không có ngữ cảnh thì trả `invalid_currency` / `ambiguous`).
2. Cho phép **`amount <= 0`** (dòng chiết khấu, credit note `-50 USD`, hoặc giá `0`); chỉ bắt buộc `Rate > 0` ở validation và DB constraint.
3. Nếu `fromCurrency == toCurrency`: trả về `rate = 1m`, `ResolutionPath = "identity"`.
4. Quy tắc chọn `asOfDate` mặc định (dùng `TimeProvider` + `TimeZoneInfo` của tenant, mặc định `Asia/Ho_Chi_Minh`, tránh lệch ngày quanh nửa đêm giữa `UTC` và `UTC+7`):
   - Nếu câu hỏi người dùng nêu rõ ngày (ví dụ *"theo tỷ giá ngày 2026-12-20"*) → dùng ngày đó.
   - Nếu không nêu ngày trong câu hỏi → dùng **`localToday`** theo múi giờ tenant để lấy tỷ giá mới nhất trong DB (`EffectiveDate <= localToday`), đồng thời hiển thị rõ `EffectiveDate` thực tế của tỷ giá và ngày phát hành báo giá (nếu có) trong citation.
   - Nếu báo giá có yêu cầu đối chiếu lịch sử theo ngày chứng từ, caller truyền rõ `asOfDate = quoteDocumentDate` (không tự động trộn lẫn 2 mốc thời gian trong cùng 1 phép cộng).
5. Thứ tự phân giải tỷ giá (mỗi bước đều lọc `IsActive = true` trước khi sắp xếp để bản ghi override bị vô hiệu hóa không chặn fallback, lọc theo `rateType`, ưu tiên `tenant` trước `global`, và trong cùng `EffectiveDate` ưu tiên `manual` → `DefaultFxSource` → `UpdatedAtUtc` mới nhất):
   - **Direct**: `(from -> to)` mới nhất với `EffectiveDate <= asOfDate` (áp dụng cho mọi `rateType`).
   - **Inverse**: dùng trực tiếp **`amount / rate(to -> from)`** khi áp dụng `ExchangeRateLeg` (cờ `Inverted = true`), **không** tính `1m / rate` trước rồi mới nhân để tránh mất chữ số có nghĩa ở `numeric(20, 8)`. **Chỉ cho phép tự động với `rateType = mid`**; với `buy_cash` / `buy_transfer` / `sell`, trả `missing_rate` nếu không có cặp trực tiếp.
   - **Pivot** (tối đa 1 bước trung gian, ví dụ `USD` hoặc `VND`): áp tuần tự `ApplyLeg(ApplyLeg(amount, leg1), leg2)` — **chỉ cho phép tự động với `rateType = mid`**. Bắt buộc lưu đủ cả 2 chân vào `Legs`; `EffectiveDate` tổng hợp lấy **ngày cũ nhất** của 2 chân và `IsStale = Legs.Any(l => l.IsStale)` để không che giấu dữ liệu cũ hoặc trộn nguồn âm thầm.
6. Chính sách `stale`: **v1 hiện tại luôn chặn/loại khỏi tổng** khi quá 7 ngày (`stale_rate`) để tránh cộng bằng tỷ giá cũ âm thầm. Cấu hình `SystemSettings` (`MaxRateAgeDays` + `FxStaleMode`: `warn` | `strict`) để mở khóa quy đổi kèm cảnh báo trong kỳ nghỉ lễ dài nằm ở **backlog**.
7. Chính sách làm tròn & đối soát (`Rounding Reconciliation`): giữ `decimal` đầy đủ khi tính trung gian và chỉ làm tròn ở tổng cuối (`round-at-total`) theo tiền tệ đích (`VND`/`JPY`: `0` chữ số thập phân, `USD`/`EUR`: `2` chữ số). Nếu `sum(round(line)) != round(sum(line))`, bắt buộc hiển thị ghi chú chênh lệch làm tròn (ví dụ: *"Chênh lệch làm tròn: ±2 VND"*).

## 4. Tích hợp Tools vào RAG & Structured Tables

### 4.1. Tool cho Agent / Planner (`convert_currency`, `get_exchange_rate`)
- Bổ sung 2 tool tất định để `AgentPlanner` / `RagChatService.Agent.cs` có thể gọi trực tiếp khi người dùng hỏi quy đổi (ví dụ: *"100 USD bằng bao nhiêu VND theo tỷ giá ngày 2026-12-20?"* hoặc *"So sánh báo giá A (USD) và B (VND) theo VND"*).
- **Input schema**:
  - `get_exchange_rate`: `{ fromCurrency, toCurrency, rateType?, asOfDate? }` (mặc định `rateType = 'mid'`)
  - `convert_currency`: `{ amount, fromCurrency, toCurrency, rateType?, asOfDate? }` (mặc định `rateType = 'mid'`)
- **Output**: luôn kèm `rate`, `rateType`, `effectiveDate`, `source`, `resolutionPath`, `legs`, `isStale` để LLM trích dẫn nguyên văn, không tự nhân chia trong prompt.
- **Bảo mật**: tool luôn tự lấy `tenantId` từ `RetrievalScope` / phiên người dùng, không nhận `tenantId` từ prompt LLM.

### 4.2. Tích hợp với `StructuredTableQueryService` (`RAG-PRICE-COMPAT`)
- Mở rộng `TableQueryPlan` trong `src/DocMind.Application/Abstractions/StructuredTableAbstractions.cs` thêm các trường tùy chọn:
  - `string? TargetCurrency = null` (ISO-4217 uppercase khi người dùng yêu cầu quy đổi rõ ràng, ví dụ *"tổng theo VND"*).
  - `DateOnly? AsOfDate = null` (chỉ trích khi **câu hỏi** nêu ngày áp dụng tỷ giá rõ ràng — **không** lấy năm/ngày từ tên file hay tên sheet).
  - `string? RateType = null` (tùy chọn `mid` / `buy_cash` / `buy_transfer` / `sell`, mặc định `mid`).
- Cập nhật prompt `table.plan` và `TableQueryTranslator` để trích và validate `TargetCurrency`/`AsOfDate`/`RateType` ở tầng Application; nếu không hợp lệ thì bỏ qua và giữ tách nhóm tiền tệ gốc.
- **Tiền đề bội số đơn vị (`Scale`) & tiền tệ ngoài bảng**: parser Excel/PDF OCR cần trích sẵn `Scale` (ví dụ `"Đơn vị tính: triệu đồng"` → `1_000_000`, `"k USD"` → `1_000`), `Currency`, `Unit`, `VatBasis` trước khi đưa vào FX tool. Nếu không xác định được `Scale` hoặc `Currency`, gắn cờ `unknown` thay vì tự nhân/quy đổi.
- **Giới hạn cột & phép toán áp FX**:
  - **Bỏ qua FX khi `Operation == Count`** (không chặn `COUNT(Price)` dù thiếu tỷ giá).
  - Chỉ áp FX cho **cột tiền tệ**; tuyệt đối không nhân tỷ giá vào `Quantity`, `Discount%`, `VAT%` hoặc mã số.
  - Kể cả sau khi quy đổi cùng tiền tệ, vẫn bắt buộc kiểm tra đồng nhất **`unit` (`item`/`box`) và `vatBasis` (`inclusive`/`exclusive`)** — lệch thì tách nhóm.
- Khi phạm vi truy vấn có nhiều tiền tệ khác nhau:
  - **Không có `targetCurrency`** (và không có chỉ định quy đổi): **giữ tách nhóm** theo `(groupKey, currency, unit, vatBasis)` — tuyệt đối không cộng gộp `VND` + `USD`.
  - **Có `targetCurrency`** (người dùng yêu cầu *"tính tổng theo VND"* hoặc cấu hình tiền tệ báo cáo):
    - Gọi `ICurrencyConversionService.ResolveRateAsync` một lần cho từng cặp tiền tệ duy nhất trong batch (tránh N+1 query DB).
    - Chuyển đổi từng dòng sang `targetCurrency`, giữ lại cột gốc (`originalAmount`, `originalCurrency`) và ghi chú chân trang tỷ giá đã dùng (`1 USD = 25,400 VND, effective 2026-12-20, source: ...`), kèm lưu ý: *"Quy đổi dùng tỷ giá từ DB; kiểm tra nếu báo giá/hợp đồng có quy định tỷ giá riêng."*
    - Nếu một dòng có `currency = unknown` hoặc thiếu tỷ giá: tách riêng dòng/nhóm đó thành cảnh báo *"Excluded / unconvertible"*, không coi là `0`.

## 5. Quản trị & Đồng bộ tỷ giá (API Endpoints)

Tạo endpoint file mới `src/DocMind.Api/Endpoints/ExchangeRateEndpoints.cs`:

| Method & Route | Quyền | Chức năng |
| --- | --- | --- |
| `GET /api/fx-rates` | Authenticated | Tra cứu tỷ giá hiện hành theo tenant (gộp global + override) |
| `GET /api/fx-rates/convert` | Authenticated | Test/gọi quy đổi trực tiếp (`?amount=&from=&to=&rateType=mid&asOf=`) |
| `PUT /api/admin/fx-rates` | System Admin / Tenant Admin | System Admin được ghi global (`TenantId = NULL`) hoặc tenant bất kỳ; Tenant Admin chỉ được ghi `TenantId` của chính họ |
| `DELETE /api/admin/fx-rates/{id}` | System Admin / Tenant Admin | Vô hiệu hóa (`IsActive = false`) tỷ giá nhập sai theo đúng phạm vi quyền (chặn Tenant Admin xóa bản ghi global hoặc tenant khác) |

- **Bảo toàn lịch sử khi sửa (`UpsertRateAsync`)**: nếu cùng khóa logic đã có bản ghi active nhưng `Rate` mới khác `Rate` cũ, đặt `IsActive = false` cho dòng cũ (superseded) và insert dòng mới thay vì overwrite trực tiếp.
- *Tùy chọn mở rộng giai đoạn sau*: thêm `IExchangeRateSyncJob` chạy định kỳ (cron/background worker) gọi nguồn FX bên ngoài rồi ghi vào bảng `ExchangeRates` qua `UpsertRateAsync`. Tách biệt hoàn toàn khỏi request path của RAG để độ trễ query không phụ thuộc mạng ngoài.

## 6. Rủi ro & Negative Controls (bắt buộc có test)

| Tình huống | Hành vi bắt buộc |
| --- | --- |
| Thiếu tỷ giá `(EUR -> VND)` và không có pivot | Trả `missing_rate`, không fallback hardcode, không coi là `0` |
| Tỷ giá quá hạn (`IsStale = true`) | Ở `warn` vẫn quy đổi kèm cảnh báo số ngày trễ; ở `strict` chặn auto-sum |
| Ký hiệu tiền tệ mơ hồ (`$`) | Không tự đoán `USD` nếu không có metadata xác nhận |
| Rate `<= 0` hoặc `Base == Quote` | Từ chối ngay ở validation + DB check constraint |
| `amount <= 0` (chiết khấu, credit note, giá `0`) | Vẫn quy đổi hợp lệ (`0 -> 0`, `-50 USD -> -1,270,000 VND`) |
| `COUNT(Price)` khi thiếu tỷ giá | Không chặn; chỉ áp FX cho cột tiền tệ (`SUM`/`AVG`/`MIN`/`MAX`) |
| `inverse` với cặp chênh lớn (`VND -> USD`) | Tính trực tiếp `amount / rate`, không mất độ chính xác qua `1 / rate` |
| Bản ghi tenant override bị `IsActive = false` | Bỏ qua và fallback đúng về bản ghi hợp lệ trước đó hoặc global |
| Cross-tenant isolation | Tenant A không được đọc hoặc bị ảnh hưởng bởi override tỷ giá của Tenant B |
| N+1 DB calls khi bảng lớn | Cache kết quả `ResolveRateAsync` theo `(tenantId, from, to, rateType, asOfDate)` trong phạm vi request |
| `inverse` / `pivot` trên `buy_*` hoặc `sell` | Không tự nghịch đảo `1 / rate`; trả `missing_rate` nếu thiếu cặp trực tiếp |
| `Scale` ngoài bảng không xác định (`triệu đồng`, `k USD`) | Gắn cờ `unknown`, không tự nhân hoặc quy đổi sai bậc độ lớn |
| `pivot` qua 2 chân khác ngày hoặc khác nguồn | Lưu đủ 2 `Legs`, `EffectiveDate` = ngày cũ nhất, `IsStale = Legs.Any(l => l.IsStale)` |

## 7. Lộ trình triển khai theo từng lát cắt

1. **Slice 1 — Schema & Store**:
   - Tạo entity `ExchangeRate`, `CurrencyConversionAbstractions.cs`, `PostgresExchangeRateStore.cs`, cấu hình `DocMindDbContext`, EF migration.
   - Kiểm tra `dotnet ef migrations has-pending-model-changes` và `dotnet ef migrations script --idempotent`.
2. **Slice 2 — Service & Unit Tests (RED → GREEN)**:
   - Viết `CurrencyConversionService` (identity, direct, inverse/pivot chỉ cho `mid`, tenant precedence, stale detection, ambiguity guard).
   - Unit test cho toàn bộ bảng negative controls ở mục 6.
3. **Slice 3 — API & Admin Endpoints**:
   - Thêm `ExchangeRateEndpoints.cs` (tách quyền System Admin vs Tenant Admin) + integration test trên PostgreSQL thật (kể cả cách ly multi-tenant).
4. **Slice 4 — Tích hợp RAG Tool & `RAG-PRICE-COMPAT`**:
   - Mở rộng `TableQueryPlan` (`TargetCurrency`, `AsOfDate`, `RateType`) và prompt `table.plan` trong `TableQueryTranslator`.
   - Nối `convert_currency` / `get_exchange_rate` vào `RagChatService.Agent.cs` / `AgentPlanner.cs`.
   - Nối `ICurrencyConversionService` vào `StructuredTableQueryService.cs` cho bài test 2 Excel + 1 PDF quote nhiều tiền tệ.
5. **Slice 5 — Gate cuối**:
   - Chạy `bash scripts/verify.sh backend` (Release build `0` cảnh báo, unit + integration tests pass, không drift migration).
