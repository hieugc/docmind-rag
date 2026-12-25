#!/usr/bin/env python3
"""Download and prepare the 10-file real-world test corpus into gitignored test-corpus/."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import tempfile
import urllib.request
import zipfile
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CORPUS_DIR = ROOT / "test-corpus"
RAW_DIR = CORPUS_DIR / "raw"
TRIMMED_DIR = CORPUS_DIR / "trimmed"
MANIFEST_PATH = CORPUS_DIR / "manifest.json"


@dataclass(frozen=True)
class CorpusItem:
    file_name: str
    url: str
    kind: str
    magic: bytes
    note: str | None = None


ITEMS: tuple[CorpusItem, ...] = (
    CorpusItem(
        "01_nghi-dinh-141-2026.pdf",
        "https://cdn.haiphong.gov.vn/gov-hpg/6837/tintuc/2026/5/nghi-dinh-so-1412026nd-cp-cua-chinh-phu_1639151227801045072.pdf",
        "pdf",
        b"%PDF-",
    ),
    CorpusItem(
        "02_bao-cao-trai-phieu-mof.pdf",
        "https://www.mof.gov.vn/api/mediafile/media-article/d2ccc070-e914-44e4-bb37-e3b1230393b3/38430712-317b-4250-ad34-f648e8d05c77.pdf",
        "pdf",
        b"%PDF-",
    ),
    CorpusItem(
        "03_attention-is-all-you-need.pdf",
        "https://arxiv.org/pdf/1706.03762.pdf",
        "pdf",
        b"%PDF-",
    ),
    CorpusItem(
        "04_esp32-s3-datasheet.pdf",
        "https://documentation.espressif.com/esp32-s3_datasheet_en.pdf",
        "pdf",
        b"%PDF-",
    ),
    CorpusItem(
        "05_irs-form-1040-2026.pdf",
        "https://www.irs.gov/pub/irs-pdf/f1040.pdf",
        "pdf",
        b"%PDF-",
    ),
    CorpusItem(
        "06_ipa-security-jp.pdf",
        "https://www.ipa.go.jp/publish/wp-security/rqr7mi0000003j68-att/ISWP2026PDF_kaiteirireki1019.pdf",
        "pdf",
        b"%PDF-",
    ),
    CorpusItem(
        "07_kaggle_scanned_ocr.zip",
        "https://www.kaggle.com/api/v1/datasets/download/structmint/scanned-pdf-and-receipt-ocr-benchmark-zero-pii",
        "zip",
        b"PK\x03\x04",
    ),
    CorpusItem(
        "08_financial-sample.xlsx",
        "https://go.microsoft.com/fwlink/?LinkID=521962",
        "xlsx",
        b"PK\x03\x04",
    ),
    CorpusItem(
        "09_technical-report.docx",
        "https://calibre-ebook.com/downloads/demos/demo.docx",
        "docx",
        b"PK\x03\x04",
        note="Public unblocked DOCX fallback (GRDC v1.2.docx returned HTTP 403); preserves local file if supplied.",
    ),
    CorpusItem(
        "10_ubl-invoice-2.1.xml",
        "https://raw.githubusercontent.com/Tradeshift/tradeshift-ubl-examples/master/src/main/resources/org/oasis-open/ubl/examples/UBL-Invoice-2.1-Example.xml",
        "xml",
        b"<",
    ),
)

# Representative page selections matching tables, charts, pinouts, and technical specs
DEFAULT_TRIM_SPECS: dict[str, tuple[int, ...]] = {
    "02_bao-cao-trai-phieu-mof.pdf": (3, 15, 20, 25, 50),
    "04_esp32-s3-datasheet.pdf": (1, 13, 16, 18, 29, 52),
}


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while chunk := f.read(1024 * 1024):
            h.update(chunk)
    return h.hexdigest()


def pdf_page_count(path: Path) -> int | None:
    if shutil.which("pdfinfo") is None:
        return None
    proc = subprocess.run(["pdfinfo", str(path)], capture_output=True, text=True, check=False)
    if proc.returncode != 0:
        return None
    match = re.search(r"^Pages:\s+(\d+)", proc.stdout, re.MULTILINE)
    return int(match.group(1)) if match else None


def download_file(item: CorpusItem, dest: Path, force: bool) -> str:
    if dest.exists() and not force:
        return "cached"
    dest.parent.mkdir(parents=True, exist_ok=True)
    req = urllib.request.Request(item.url, headers={"User-Agent": "curl/8.7.1", "Accept": "*/*"})
    tmp = dest.with_suffix(dest.suffix + ".part")
    try:
        with urllib.request.urlopen(req, timeout=120) as resp:
            first = resp.read(64)
            trimmed = first.lstrip() if item.kind == "xml" else first
            if not trimmed.startswith(item.magic):
                raise RuntimeError(f"{item.file_name}: unexpected file header {first[:16]!r} from {item.url}")
            with tmp.open("wb") as out:
                out.write(first)
                while chunk := resp.read(1024 * 256):
                    out.write(chunk)
        os.replace(tmp, dest)
        return "downloaded"
    finally:
        if tmp.exists():
            tmp.unlink()


def safe_extract_zip(archive: Path, out_dir: Path) -> list[str]:
    out_dir.mkdir(parents=True, exist_ok=True)
    root = out_dir.resolve()
    extracted: list[str] = []
    with zipfile.ZipFile(archive, "r") as zf:
        for info in zf.infolist():
            if info.is_dir():
                continue
            target = (root / info.filename).resolve()
            if not target.is_relative_to(root):
                raise RuntimeError(f"Unsafe zip entry path blocked: {info.filename}")
            target.parent.mkdir(parents=True, exist_ok=True)
            with zf.open(info, "r") as src, target.open("wb") as dst:
                shutil.copyfileobj(src, dst)
            extracted.append(info.filename)
    return sorted(extracted)


def trim_pdf_pages(src: Path, dest: Path, pages: tuple[int, ...], force: bool) -> list[int]:
    total = pdf_page_count(src) or 0
    selected = [p for p in pages if 1 <= p <= total] if total > 0 else list(pages)
    if not selected:
        raise RuntimeError(f"No valid pages selected for {src.name} (total={total}).")
    if dest.exists() and not force:
        return selected
    if shutil.which("pdfunite") is None or (shutil.which("pdftocairo") is None and shutil.which("pdfseparate") is None):
        raise RuntimeError("Poppler pdftocairo/pdfseparate and pdfunite are required to trim large PDFs.")

    dest.parent.mkdir(parents=True, exist_ok=True)
    use_cairo = shutil.which("pdftocairo") is not None
    with tempfile.TemporaryDirectory() as tmp_dir:
        tmp_path = Path(tmp_dir)
        parts: list[str] = []
        for idx, page in enumerate(selected, start=1):
            part = tmp_path / f"p_{idx:04d}.pdf"
            cmd = (
                ["pdftocairo", "-pdf", "-f", str(page), "-l", str(page), str(src), str(part)]
                if use_cairo
                else ["pdfseparate", "-f", str(page), "-l", str(page), str(src), str(part)]
            )
            subprocess.run(cmd, check=True, capture_output=True)
            parts.append(str(part))
        out_tmp = dest.with_suffix(".tmp.pdf")
        try:
            subprocess.run(["pdfunite", *parts, str(out_tmp)], check=True, capture_output=True)
            os.replace(out_tmp, dest)
        finally:
            if out_tmp.exists():
                out_tmp.unlink()
    return selected


def parse_pages(spec: str) -> tuple[int, ...]:
    pages: list[int] = []
    for token in spec.split(","):
        token = token.strip()
        if not token:
            continue
        if "-" in token:
            start_s, end_s = token.split("-", 1)
            start, end = int(start_s), int(end_s)
            pages.extend(range(start, end + 1))
        else:
            pages.append(int(token))
    return tuple(dict.fromkeys(pages))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--force", action="store_true", help="Re-download existing files and rebuild trimmed PDFs.")
    parser.add_argument("--mof-pages", type=str, default=None, help="Override comma/range page list for #2 MOF PDF.")
    parser.add_argument("--esp-pages", type=str, default=None, help="Override comma/range page list for #4 ESP32 PDF.")
    args = parser.parse_args()

    trim_specs = dict(DEFAULT_TRIM_SPECS)
    if args.mof_pages:
        trim_specs["02_bao-cao-trai-phieu-mof.pdf"] = parse_pages(args.mof_pages)
    if args.esp_pages:
        trim_specs["04_esp32-s3-datasheet.pdf"] = parse_pages(args.esp_pages)

    entries: list[dict[str, object]] = []
    for item in ITEMS:
        dest = RAW_DIR / item.file_name
        status = download_file(item, dest, force=args.force)
        record: dict[str, object] = {
            "fileName": item.file_name,
            "kind": item.kind,
            "sourceUrl": item.url,
            "status": status,
            "bytes": dest.stat().st_size,
            "sha256": sha256_file(dest),
        }
        if item.note:
            record["note"] = item.note
        if item.kind == "pdf":
            record["pageCount"] = pdf_page_count(dest)
        if item.kind == "zip":
            extract_dir = RAW_DIR / dest.stem
            extracted = safe_extract_zip(dest, extract_dir)
            record["extractedDir"] = str(extract_dir.relative_to(ROOT))
            record["extractedFiles"] = extracted
            record["extractedPdfPages"] = {
                name: pdf_page_count(extract_dir / name)
                for name in extracted
                if name.lower().endswith(".pdf")
            }
        if item.file_name in trim_specs:
            trimmed_name = item.file_name.replace(".pdf", ".trimmed.pdf")
            trimmed_path = TRIMMED_DIR / trimmed_name
            selected = trim_pdf_pages(dest, trimmed_path, trim_specs[item.file_name], force=args.force or bool(args.mof_pages or args.esp_pages))
            record["trimmedFile"] = str(trimmed_path.relative_to(ROOT))
            record["trimmedPages"] = selected
            record["trimmedPageCount"] = pdf_page_count(trimmed_path)
        entries.append(record)
        print(f"[{status}] {item.file_name} ({record['bytes']} bytes)", flush=True)

    manifest = {
        "generatedAtUtc": datetime.now(timezone.utc).isoformat(),
        "rawDir": str(RAW_DIR.relative_to(ROOT)),
        "trimmedDir": str(TRIMMED_DIR.relative_to(ROOT)),
        "files": entries,
    }
    CORPUS_DIR.mkdir(parents=True, exist_ok=True)
    MANIFEST_PATH.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Wrote manifest: {MANIFEST_PATH}")


if __name__ == "__main__":
    main()
