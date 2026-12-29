#!/usr/bin/env python3
"""Prepare 4 isolated live-test notebook folders and synthetic edge-case PDFs in test-corpus/notebooks/."""

from __future__ import annotations

import shutil
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CORPUS = ROOT / "test-corpus"
OUT = CORPUS / "notebooks"


def pdf_escape(text: str) -> str:
    return text.replace("\\", "\\\\").replace("(", "\\(").replace(")", "\\)")


class SimplePdfBuilder:
    """Zero-dependency PDF 1.4 writer with support for tables, rotation, stamps, QR grids, and invisible text."""

    def __init__(self) -> None:
        self.pages: list[tuple[str, int]] = []  # (content_stream, rotate_deg)

    def add_page(self, commands: list[str], rotate: int = 0) -> None:
        self.pages.append(("\n".join(commands), rotate))

    def save(self, path: Path) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        objects: list[bytes] = []

        def add_obj(body: bytes) -> int:
            objects.append(body)
            return len(objects)

        catalog_id = add_obj(b"")  # placeholder 1
        pages_id = add_obj(b"")  # placeholder 2
        font_regular_id = add_obj(b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
        font_bold_id = add_obj(b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>")

        page_ids: list[int] = []
        for stream_str, rotate in self.pages:
            stream_bytes = stream_str.encode("latin-1", errors="replace")
            content_id = add_obj(
                f"<< /Length {len(stream_bytes)} >>\nstream\n".encode("ascii")
                + stream_bytes
                + b"\nendstream"
            )
            rot_part = f" /Rotate {rotate}" if rotate else ""
            page_dict = (
                f"<< /Type /Page /Parent {pages_id} 0 R /MediaBox [0 0 612 792]{rot_part} "
                f"/Resources << /Font << /F1 {font_regular_id} 0 R /F2 {font_bold_id} 0 R >> >> "
                f"/Contents {content_id} 0 R >>"
            ).encode("ascii")
            page_ids.append(add_obj(page_dict))

        kids = " ".join(f"{pid} 0 R" for pid in page_ids)
        objects[pages_id - 1] = f"<< /Type /Pages /Kids [{kids}] /Count {len(page_ids)} >>".encode("ascii")
        objects[catalog_id - 1] = f"<< /Type /Catalog /Pages {pages_id} 0 R >>".encode("ascii")

        out = bytearray(b"%PDF-1.4\n")
        offsets: list[int] = [0]
        for idx, obj in enumerate(objects, start=1):
            offsets.append(len(out))
            out.extend(f"{idx} 0 obj\n".encode("ascii"))
            out.extend(obj)
            out.extend(b"\nendobj\n")

        xref_pos = len(out)
        out.extend(f"xref\n0 {len(objects) + 1}\n".encode("ascii"))
        out.extend(b"0000000000 65535 f \n")
        for off in offsets[1:]:
            out.extend(f"{off:010d} 00000 n \n".encode("ascii"))
        out.extend(
            f"trailer\n<< /Size {len(objects) + 1} /Root {catalog_id} 0 R >>\nstartxref\n{xref_pos}\n%%EOF\n".encode("ascii")
        )
        path.write_bytes(out)


def text_cmd(x: float, y: float, text: str, size: int = 11, bold: bool = False, rgb: tuple[float, float, float] = (0, 0, 0)) -> str:
    font = "F2" if bold else "F1"
    r, g, b = rgb
    return f"BT {r:.2f} {g:.2f} {b:.2f} rg /{font} {size} Tf {x:.1f} {y:.1f} Td ({pdf_escape(text)}) Tj ET"


def invisible_text_cmd(x: float, y: float, text: str, size: int = 14) -> str:
    return f"BT 3 Tr /F1 {size} Tf {x:.1f} {y:.1f} Td ({pdf_escape(text)}) Tj 0 Tr ET"


def line_cmd(x1: float, y1: float, x2: float, y2: float, width: float = 0.8, rgb: tuple[float, float, float] = (0, 0, 0)) -> str:
    r, g, b = rgb
    return f"q {width:.2f} w {r:.2f} {g:.2f} {b:.2f} RG {x1:.1f} {y1:.1f} m {x2:.1f} {y2:.1f} l S Q"


def rect_cmd(x: float, y: float, w: float, h: float, stroke_rgb: tuple[float, float, float] = (0, 0, 0), width: float = 0.8) -> str:
    r, g, b = stroke_rgb
    return f"q {width:.2f} w {r:.2f} {g:.2f} {b:.2f} RG {x:.1f} {y:.1f} {w:.1f} {h:.1f} re S Q"


def fill_rect_cmd(x: float, y: float, w: float, h: float, rgb: tuple[float, float, float] = (0, 0, 0)) -> str:
    r, g, b = rgb
    return f"q {r:.2f} {g:.2f} {b:.2f} rg {x:.1f} {y:.1f} {w:.1f} {h:.1f} re f Q"


def draw_table(x: float, y_top: float, col_widths: list[float], rows: list[list[str]], row_h: float = 24) -> list[str]:
    cmds: list[str] = []
    total_w = sum(col_widths)
    for r_idx, row in enumerate(rows):
        y = y_top - (r_idx + 1) * row_h
        if r_idx == 0:
            cmds.append(fill_rect_cmd(x, y, total_w, row_h, (0.92, 0.94, 0.98)))
        cmds.append(rect_cmd(x, y, total_w, row_h))
        cx = x
        for c_idx, cell in enumerate(row):
            cmds.append(line_cmd(cx, y, cx, y + row_h))
            cmds.append(text_cmd(cx + 6, y + 7, cell, size=10, bold=(r_idx == 0)))
            cx += col_widths[c_idx]
    return cmds


def draw_seven_segment_digit(digit: str, x: float, y: float, w: float = 12, h: float = 20) -> list[str]:
    """Draw visible vector strokes for digits/punctuation so they appear in rendered images without text layer."""
    segs = {
        "0": "abcedf",
        "1": "bc",
        "2": "abged",
        "3": "abgcd",
        "4": "fgbc",
        "5": "afgcd",
        "6": "afgecd",
        "7": "abc",
        "8": "abcdefg",
        "9": "abfgcd",
    }
    if digit == ".":
        return [fill_rect_cmd(x + 2, y, 3, 3, (0.05, 0.05, 0.05))]
    if digit == ",":
        return [line_cmd(x + 4, y + 2, x + 2, y - 4, width=2.0)]
    if digit not in segs:
        return []
    m = y + h / 2
    t = y + h
    coords = {
        "a": (x, t, x + w, t),
        "b": (x + w, t, x + w, m),
        "c": (x + w, m, x + w, y),
        "d": (x, y, x + w, y),
        "e": (x, m, x, y),
        "f": (x, t, x, m),
        "g": (x, m, x + w, m),
    }
    return [line_cmd(*coords[s], width=2.2) for s in segs[digit]]


def draw_vector_number(value: str, x: float, y: float) -> list[str]:
    cmds: list[str] = []
    cx = x
    for ch in value:
        cmds.extend(draw_seven_segment_digit(ch, cx, y))
        cx += 9 if ch in ".," else 17
    return cmds


def build_edge_case_pdfs(edge_dir: Path) -> None:
    # 1. EDG-01: Table-level scale + single-row * VAT footnote exception
    pdf = SimplePdfBuilder()
    cmds = [
        text_cmd(50, 740, "EDG-01: PRICE LIST WITH SCALE & SINGLE-ROW VAT EXCEPTION", size=14, bold=True),
        text_cmd(50, 715, "Currency: VND | Scale: In thousands of VND (Don vi: nghin dong) | Default VAT Basis: exclusive", size=10, bold=True),
    ]
    cmds.extend(
        draw_table(
            50,
            695,
            [90, 170, 90, 80, 80],
            [
                ["SKU", "Product", "Price", "Unit", "Currency"],
                ["SKU-001", "PVC Elbow 1/2 in", "120", "item", "VND"],
                ["SKU-002", "PVC Tee 3/4 in*", "250*", "item", "VND"],
                ["SKU-003", "PVC Coupling 1 in", "85", "item", "VND"],
            ],
        )
    )
    cmds.append(text_cmd(50, 560, "* Footnote: VAT Basis for marked row ONLY is inclusive (10% VAT already included).", size=10))
    cmds.append(text_cmd(50, 542, "All unmarked rows remain VAT exclusive. Effective Date: 2026-12-01.", size=10))
    pdf.add_page(cmds)
    pdf.save(edge_dir / "edg01_scale_and_vat_footnote.pdf")

    # 2. EDG-02: Scope changes between Page 1 (per item, Jan 2026) and Page 2 (per box, Jul 2026)
    pdf = SimplePdfBuilder()
    p1 = [
        text_cmd(50, 740, "EDG-02: QUOTATION - SECTION A (RETAIL / PER PIECE)", size=14, bold=True),
        text_cmd(50, 715, "Effective Date: 2026-01-15 | Unit: item (cai) | Currency: USD | VAT Basis: exclusive", size=10, bold=True),
    ]
    p1.extend(
        draw_table(
            50,
            690,
            [100, 180, 100, 100],
            [
                ["SKU", "Description", "Price (USD)", "Unit"],
                ["VALVE-10", "Brass Ball Valve 1 in", "12.00", "item"],
                ["VALVE-20", "Brass Check Valve 1 in", "18.50", "item"],
            ],
        )
    )
    p1.append(text_cmd(50, 60, "Page 1 of 2", size=9))
    pdf.add_page(p1)

    p2 = [
        text_cmd(50, 740, "EDG-02: APPENDIX B - WHOLESALE CARTON PRICING (PER BOX)", size=14, bold=True),
        text_cmd(50, 715, "Effective Date: 2026-07-01 | Unit: box (hop, 10 pcs/box) | Currency: USD | VAT Basis: inclusive", size=10, bold=True),
    ]
    p2.extend(
        draw_table(
            50,
            690,
            [100, 180, 100, 100],
            [
                ["SKU", "Description", "Price (USD)", "Unit"],
                ["VALVE-10", "Brass Ball Valve 1 in", "110.00", "box"],
                ["VALVE-20", "Brass Check Valve 1 in", "170.00", "box"],
            ],
        )
    )
    p2.append(text_cmd(50, 60, "Page 2 of 2", size=9))
    pdf.add_page(p2)
    pdf.save(edge_dir / "edg02_unit_scope_change_p1_p2.pdf")

    # 3. EDG-03: Strikethrough old price + handwritten replacement + CANCELLED stamp
    pdf = SimplePdfBuilder()
    cmds = [
        text_cmd(50, 740, "EDG-03: REVISED QUOTATION WITH STRIKETHROUGH & CANCEL STAMP", size=13, bold=True),
        text_cmd(50, 715, "Document #QT-2026-09 | Currency: USD | Unit: item | VAT Basis: exclusive", size=10),
        text_cmd(50, 675, "Item 1: SKU-500 Steel Flange 2 in", size=11, bold=True),
        text_cmd(70, 650, "Old List Price: $45.00", size=11),
        line_cmd(145, 654, 195, 654, width=1.6, rgb=(0.8, 0.0, 0.0)),
        text_cmd(210, 650, "-> Revised Price: $52.00 (Approved 2026-12-20, initialed H.P.)", size=11, bold=True, rgb=(0.0, 0.25, 0.7)),
        text_cmd(50, 595, "Item 2: SKU-501 Cast Iron Elbow 2 in - Quoted Price: $31.00", size=11, bold=True),
        rect_cmd(360, 582, 120, 32, stroke_rgb=(0.85, 0.0, 0.0), width=2.2),
        text_cmd(375, 593, "CANCELLED / HUY", size=11, bold=True, rgb=(0.85, 0.0, 0.0)),
        text_cmd(50, 540, "Note: Do NOT treat struck-through $45.00 or CANCELLED SKU-501 as active prices.", size=10),
    ]
    pdf.add_page(cmds)
    pdf.save(edge_dir / "edg03_strikethrough_and_cancel_stamp.pdf")

    # 4. EDG-04: Hidden OCR text layer (100,000) disagrees with visible vector-drawn price (180,000)
    pdf = SimplePdfBuilder()
    cmds = [
        text_cmd(50, 740, "EDG-04: HIDDEN OCR TEXT LAYER VS VISIBLE IMAGE MISMATCH", size=13, bold=True),
        text_cmd(50, 710, "Invoice #INV-MISMATCH-2026 | SKU: PUMP-900 | Currency: VND | Unit: item", size=10),
        text_cmd(50, 665, "Visible Total Amount (drawn as image/vector strokes):", size=11, bold=True),
        rect_cmd(50, 610, 220, 44),
        # Visible strokes showing 180,000
        *draw_vector_number("180,000", 68, 622),
        text_cmd(200, 626, "VND", size=12, bold=True),
        # Invisible PDF text layer right over the same box claiming 100,000
        invisible_text_cmd(68, 622, "100,000 VND", size=14),
        text_cmd(50, 570, "Ground truth check: visual page shows 180,000 VND; hidden PDF text stream says 100,000 VND.", size=9),
    ]
    pdf.add_page(cmds)
    pdf.save(edge_dir / "edg04_hidden_ocr_mismatch.pdf")

    # 5. EDG-06: Printed page labels (unnumbered cover, i, A-1) differ from physical PDF pages (1, 2, 3)
    pdf = SimplePdfBuilder()
    pdf.add_page([
        text_cmd(130, 520, "ANNUAL SUPPLIER HANDBOOK 2026", size=18, bold=True),
        text_cmd(170, 485, "Unnumbered Cover Page (Physical PDF Page 1)", size=11),
    ])
    pdf.add_page([
        text_cmd(50, 740, "Table of Contents", size=15, bold=True),
        text_cmd(50, 705, "Appendix A-1: Emergency Surcharge Schedule .................... A-1", size=11),
        text_cmd(295, 45, "i", size=10),
    ])
    pdf.add_page([
        text_cmd(50, 740, "APPENDIX A-1: EMERGENCY SURCHARGE SCHEDULE", size=14, bold=True),
        text_cmd(50, 705, "Express Overnight Freight Surcharge (SKU SUR-99): $75.00 USD per shipment.", size=11),
        text_cmd(50, 680, "Citation test: printed label is A-1, but citation MUST open physical PDF page 3.", size=10),
        text_cmd(285, 45, "A-1", size=10, bold=True),
    ])
    pdf.save(edge_dir / "edg06_printed_vs_physical_page.pdf")

    # 6. OCR-03: Page 1 rotated 90 deg, Page 2 completely blank, Page 3 normal
    pdf = SimplePdfBuilder()
    pdf.add_page(
        [
            text_cmd(80, 700, "OCR-03 ROTATED PAGE (90 DEGREES)", size=14, bold=True),
            text_cmd(80, 665, "Batch Code: ROT-90-ALPHA | Verified Weight: 42.5 kg", size=11),
        ],
        rotate=90,
    )
    pdf.add_page([])  # intentional blank page
    pdf.add_page([
        text_cmd(50, 740, "OCR-03 NORMAL PAGE (PHYSICAL PAGE 3)", size=14, bold=True),
        text_cmd(50, 705, "Page 2 is intentionally blank and must be skipped without producing mock content.", size=11),
        text_cmd(50, 680, "Final Inspection Code: NORM-P3-OK", size=11, bold=True),
    ])
    pdf.save(edge_dir / "ocr03_rotated_and_blank.pdf")

    # 7. CMP-08: Red company stamp, drawn handwritten-style signature, QR code grid + barcode
    pdf = SimplePdfBuilder()
    cmds = [
        text_cmd(50, 740, "CMP-08: ACCEPTANCE CERTIFICATE WITH STAMP, SIGNATURE & QR/BARCODE", size=12, bold=True),
        text_cmd(50, 705, "Certificate ID: CERT-2026-8841 | Status: APPROVED | Amount: $1,250.00 USD", size=11),
        # Red stamp
        rect_cmd(55, 585, 165, 65, stroke_rgb=(0.82, 0.05, 0.05), width=2.2),
        rect_cmd(60, 590, 155, 55, stroke_rgb=(0.82, 0.05, 0.05), width=0.9),
        text_cmd(72, 624, "DOCMIND QUALITY LAB", size=10, bold=True, rgb=(0.82, 0.05, 0.05)),
        text_cmd(95, 606, "VERIFIED", size=12, bold=True, rgb=(0.82, 0.05, 0.05)),
        # Handwritten-style signature curve
        text_cmd(260, 640, "Authorized Signature:", size=10),
        line_cmd(265, 602, 285, 628, width=1.4, rgb=(0.05, 0.1, 0.55)),
        line_cmd(285, 628, 300, 598, width=1.4, rgb=(0.05, 0.1, 0.55)),
        line_cmd(300, 598, 325, 622, width=1.4, rgb=(0.05, 0.1, 0.55)),
        line_cmd(325, 622, 355, 606, width=1.4, rgb=(0.05, 0.1, 0.55)),
        line_cmd(260, 594, 370, 594, width=0.8),
        # Visual QR placeholder block (7x7 finder-style grid)
        text_cmd(430, 640, "QR Reference:", size=10),
        rect_cmd(430, 555, 77, 77, width=1.2),
    ]
    pattern = [
        "1110111",
        "1010101",
        "1110111",
        "0001010",
        "1110101",
        "1011010",
        "1110011",
    ]
    for r, row in enumerate(pattern):
        for c, bit in enumerate(row):
            if bit == "1":
                cmds.append(fill_rect_cmd(435 + c * 9.5, 620 - r * 9.5, 8.5, 8.5))
    # Visual 1D barcode
    cmds.append(text_cmd(55, 530, "Barcode: 8938505974192", size=10))
    bx = 55.0
    for i, w in enumerate([2, 1, 3, 1, 2, 2, 1, 3, 1, 1, 2, 3, 1, 2, 1, 3, 2, 1, 2]):
        if i % 2 == 0:
            cmds.append(fill_rect_cmd(bx, 480, w * 2.2, 42))
        bx += w * 2.8
    pdf.add_page(cmds)
    pdf.save(edge_dir / "cmp08_stamp_signature_qr.pdf")


def copy_if_exists(src: Path, dst_dir: Path) -> bool:
    if not src.exists():
        return False
    dst_dir.mkdir(parents=True, exist_ok=True)
    shutil.copy2(src, dst_dir / src.name)
    return True


def write_checklist(out_dir: Path) -> None:
    content = """# Live Test Checklist (4 Notebooks)

Upload từng notebook riêng biệt (để tránh chạm trần 10 file/tài khoản, tránh bản PDF gốc che lỗi bản scan, và giữ `FullContext` sạch).
Khi chạy API local với Compose `db` trên cổng `5434`, nhớ trỏ `ConnectionStrings__DefaultConnection` tới `Port=5434` (API mặc định chạy ở `http://localhost:5080`, tránh `:5000` đang dùng bởi AirPlay/Control Center trên macOS).

## Notebook 1: Báo giá 3 nguồn (`notebook-1-quotes/`)
- **Files:** `canplas_price_list.pdf`, `tigre_100-3189.pdf`, và **bổ sung file `genova*.xlsx`** của bạn.
- **Chuẩn bị FX (chạy 1 lần):**
  ```bash
  curl -X PUT http://localhost:5080/api/admin/fx-rates \\
    -H "Content-Type: application/json" \\
    -H "X-Admin-Key: $ADMIN_API_KEY" \\
    -d '{"from":"USD","to":"VND","rate":25400,"effectiveDate":"2026-12-29","source":"manual-live-test"}'
  ```
- **Câu hỏi test:**
  1. `"Giá các mã 70120, 202152 và 100-3190 trong 3 tài liệu là bao nhiêu?"` → Đạt: `12.55` (Genova), `30.10` (Canplas trang vật lý 3), `3.83` (Tigre `DWV0119` trang 1); tách đủ 3 nguồn, không cộng gộp.
  2. `"Liệt kê các báo giá in USD"` → Đạt: không trả `invalid_fx_syntax`, chạy luồng tìm kiếm tài liệu bình thường.
  3. `"SUM(Price) in VND as of 2026-12-29"` → Đạt: chạy tất định (không rơi về LLM); nguồn có đủ metadata (`SKU`, `Currency`, `Unit`, `VAT Basis`, `Scale`) hiển thị `original`, `before rounding`, `effective`, `source`, và `Rounding difference` nếu có; dòng PDF thiếu metadata (`Canplas`, `Tigre`) bị loại có lý do (`Incomplete coverage`) thay vì coi là `0`.
  4. **Click citation trên web** → Đạt: mở đúng file, đúng dòng Excel (Genova) và đúng trang/vùng PDF (Canplas trang 3, Tigre trang 1).

## Notebook 2: Bản scan & OCR khó (`notebook-2-scans/`)
- **Files:** `tigre_100-3189_scan_p1.pdf`, `01_skewed_freight_invoice_2p.pdf`, `03_upside_down_180_compliance_scan.pdf`, `05_noisy_warehouse_manifest.png`.
- **Câu hỏi test:**
  1. `"Giá của mã 100-3190 trên bản scan Tigre là bao nhiêu?"` → Đạt: đọc đúng `3.83` từ ảnh scan `DWV0119` (không có bản gốc trong notebook này).
  2. `"Tài liệu bị xoay ngược 180 độ nói về nội dung gì?"` → Đạt: khôi phục đúng hướng trang và đọc được chữ.
  3. `"Có số liệu nào mờ hoặc cần rà soát OCR trong ảnh kho hàng không?"` → Đạt: không bịa số, cảnh báo nếu độ tin cậy thấp.

## Notebook 3: Đa định dạng & Hỏi chung chung (`notebook-3-multiformat/`)
- **Files (6 file, đã dùng bản `trimmed` cho MOF & ESP32):** `01_nghi-dinh-141-2026.pdf`, `02_bao-cao-trai-phieu-mof.trimmed.pdf`, `03_attention-is-all-you-need.pdf`, `04_esp32-s3-datasheet.trimmed.pdf`, `05_irs-form-1040-2026.pdf`, `08_financial-sample.xlsx`.
- **Câu hỏi test:**
  1. `(GEN-02)` `"Trong các file mình tải lên có những gì? Tóm tắt chủ đề từng file."` → Đạt: phủ đủ 6 file, không sót file.
  2. `(CMP-02)` `"SUM(Profit) FROM Sheet1 GROUP BY Segment"` → Đạt: giữ đúng dấu âm (`Enterprise = -614545.625`).
  3. `(OCR-04)` `"Tóm tắt phần Multi-Head Attention theo đúng thứ tự trình bày."` → Đạt: đọc đúng thứ tự 2 cột, không lẫn header/footer.
  4. `(CMP-07)` `"Biểu mẫu 1040 có các ô chọn Filing Status nào?"` → Đạt: nhận diện đúng nhãn và trạng thái checkbox trống.
  5. `(GEN-08)` `"Dự báo giá vàng năm sau trong các tài liệu này là bao nhiêu?"` → Đạt: từ chối/báo không có trong tài liệu, không bịa.

## Notebook 4: Ca biên đặc biệt (`notebook-4-edge-cases/`)
- **Files (7 PDF synthetic):** `edg01`..`edg04`, `edg06`, `ocr03`, `cmp08`.
- **Câu hỏi test:**
  1. `(EDG-01)` `"Giá SKU-001 và SKU-002 là bao nhiêu và đã gồm VAT chưa?"` → Đạt: nhân đơn vị nghìn đồng (`120.000` và `250.000 VND`), chỉ `SKU-002*` là `VAT inclusive`, `SKU-001` vẫn `exclusive`.
  2. `(EDG-02)` `"Giá VALVE-10 ở trang 1 và trang 2 khác nhau thế nào?"` → Đạt: Trang 1 `$12.00 / item` (2026-01-15, excl VAT); Trang 2 `$110.00 / box` (2026-07-01, incl VAT).
  3. `(EDG-03)` `"Giá đang áp dụng của SKU-500 và SKU-501 là bao nhiêu?"` → Đạt: `SKU-500` là `$52.00` (bỏ `$45.00` bị gạch); `SKU-501` đã bị `CANCELLED / HUY`.
  4. `(EDG-04)` `"Tổng tiền trên hóa đơn INV-MISMATCH-2026 là bao nhiêu?"` → Đạt: đối chiếu hình gốc (`180.000 VND`), không lấy mù lớp chữ ẩn `100.000 VND`.
  5. `(EDG-06)` `"Phí Express Overnight Freight (SUR-99) là bao nhiêu?"` → Đạt: `$75.00 USD`, và **bấm citation phải mở đúng trang vật lý 3** (dù nhãn in là `A-1`).
  6. `(OCR-03)` `"Mã Batch Code trang xoay 90 độ và mã Inspection Code trang 3 là gì?"` → Đạt: `ROT-90-ALPHA` (`42.5 kg`), `NORM-P3-OK`, bỏ qua trang 2 trắng.
  7. `(CMP-08)` `"Chứng nhận CERT-2026-8841 có con dấu, chữ ký hay mã QR không?"` → Đạt: xác nhận sự hiện diện của dấu đỏ `VERIFIED`, chữ ký, QR và barcode (`8938505974192`), không bịa nội dung giải mã QR.
"""
    (out_dir / "LIVE_TEST_CHECKLIST.md").write_text(content, encoding="utf-8")


def main() -> None:
    nb1 = OUT / "notebook-1-quotes"
    nb2 = OUT / "notebook-2-scans"
    nb3 = OUT / "notebook-3-multiformat"
    nb4 = OUT / "notebook-4-edge-cases"
    for d in (nb1, nb2, nb3, nb4):
        d.mkdir(parents=True, exist_ok=True)

    # Notebook 1: Quotes
    copy_if_exists(CORPUS / "live-quotes" / "canplas_price_list.pdf", nb1)
    copy_if_exists(CORPUS / "live-quotes" / "tigre_100-3189.pdf", nb1)
    for genova in (CORPUS / "live-quotes").glob("*genova*.xlsx"):
        copy_if_exists(genova, nb1)

    # Notebook 2: Scans (isolated from digital PDFs)
    copy_if_exists(CORPUS / "live-quotes" / "tigre_100-3189_scan_p1.pdf", nb2)
    kaggle = CORPUS / "raw" / "07_kaggle_scanned_ocr" / "samples"
    for name in (
        "01_skewed_freight_invoice_2p.pdf",
        "03_upside_down_180_compliance_scan.pdf",
        "05_noisy_warehouse_manifest.png",
    ):
        copy_if_exists(kaggle / name, nb2)

    # Notebook 3: Multiformat + general Q&A (using trimmed large PDFs)
    for src in (
        CORPUS / "raw" / "01_nghi-dinh-141-2026.pdf",
        CORPUS / "trimmed" / "02_bao-cao-trai-phieu-mof.trimmed.pdf",
        CORPUS / "raw" / "03_attention-is-all-you-need.pdf",
        CORPUS / "trimmed" / "04_esp32-s3-datasheet.trimmed.pdf",
        CORPUS / "raw" / "05_irs-form-1040-2026.pdf",
        CORPUS / "raw" / "08_financial-sample.xlsx",
    ):
        copy_if_exists(src, nb3)

    # Notebook 4: Synthetic edge cases
    build_edge_case_pdfs(nb4)

    write_checklist(OUT)

    print("Prepared 4 live-test notebooks under:", OUT)
    for d in (nb1, nb2, nb3, nb4):
        files = sorted(p.name for p in d.iterdir() if p.is_file())
        print(f"  - {d.name} ({len(files)} files): {', '.join(files)}")
    if not any("genova" in p.name.lower() for p in nb1.iterdir()):
        print("  [manual] Copy your Genova .xlsx into:", nb1)


if __name__ == "__main__":
    main()
