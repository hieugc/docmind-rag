#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT_DIR="${1:-$ROOT_DIR/test-corpus/live-quotes}"
DPI="${SCAN_DPI:-250}"

CANPLAS_URL="https://canplas.com/wp-content/uploads/2024/03/price-list-en-plumbing-C20-21-0622.pdf"
TIGRE_URL="https://www.heatingcoolingsupply.com/wp-content/uploads/2026/06/100-3189.pdf"

CANPLAS_PDF="$OUT_DIR/canplas_price_list.pdf"
TIGRE_PDF="$OUT_DIR/tigre_100-3189.pdf"
TIGRE_SCAN_PDF="$OUT_DIR/tigre_100-3189_scan_p1.pdf"

mkdir -p "$OUT_DIR"

echo "==> Saving live quote test files to: $OUT_DIR"

download() {
  local url="$1"
  local dest="$2"
  if [[ -s "$dest" ]]; then
    echo "  [skip] Already exists: $(basename "$dest")"
    return 0
  fi
  echo "  [download] $(basename "$dest") <- $url"
  curl -fsSL --retry 3 --retry-delay 2 -A "Mozilla/5.0" -o "$dest" "$url"
  echo "  [ok] $(basename "$dest") ($(wc -c < "$dest" | tr -d ' ') bytes)"
}

download "$CANPLAS_URL" "$CANPLAS_PDF"
download "$TIGRE_URL" "$TIGRE_PDF"

echo "==> Creating image-only scan fixture from page 1 of $(basename "$TIGRE_PDF") (${DPI} DPI)"
if [[ -s "$TIGRE_SCAN_PDF" ]]; then
  echo "  [skip] Already exists: $(basename "$TIGRE_SCAN_PDF")"
else
  TMP_DIR="$(mktemp -d)"
  trap 'rm -rf "$TMP_DIR"' EXIT

  if command -v pdftoppm >/dev/null 2>&1 && command -v img2pdf >/dev/null 2>&1; then
    pdftoppm -f 1 -l 1 -r "$DPI" -png "$TIGRE_PDF" "$TMP_DIR/tigre_p1"
    img2pdf "$TMP_DIR"/tigre_p1*.png -o "$TIGRE_SCAN_PDF"
    echo "  [ok] Created $(basename "$TIGRE_SCAN_PDF") via pdftoppm + img2pdf"
  elif command -v pdftoppm >/dev/null 2>&1 && command -v magick >/dev/null 2>&1; then
    pdftoppm -f 1 -l 1 -r "$DPI" -png "$TIGRE_PDF" "$TMP_DIR/tigre_p1"
    magick "$TMP_DIR"/tigre_p1*.png "$TIGRE_SCAN_PDF"
    echo "  [ok] Created $(basename "$TIGRE_SCAN_PDF") via pdftoppm + magick"
  elif command -v pdftoppm >/dev/null 2>&1 && command -v python3 >/dev/null 2>&1 \
    && python3 -c "import PIL.Image" >/dev/null 2>&1; then
    pdftoppm -f 1 -l 1 -r "$DPI" -png "$TIGRE_PDF" "$TMP_DIR/tigre_p1"
    python3 - "$TMP_DIR" "$TIGRE_SCAN_PDF" <<'PY'
import glob, sys
from PIL import Image
pngs = sorted(glob.glob(f"{sys.argv[1]}/tigre_p1*.png"))
if not pngs:
    raise SystemExit("No PNG rendered from page 1.")
img = Image.open(pngs[0]).convert("RGB")
img.save(sys.argv[2], "PDF", resolution=float(250))
PY
    echo "  [ok] Created $(basename "$TIGRE_SCAN_PDF") via pdftoppm + Pillow"
  elif command -v python3 >/dev/null 2>&1 && python3 -c "import fitz" >/dev/null 2>&1; then
    python3 - "$TIGRE_PDF" "$TIGRE_SCAN_PDF" "$DPI" <<'PY'
import sys, fitz
src, dst, dpi = sys.argv[1], sys.argv[2], int(sys.argv[3])
doc = fitz.open(src)
pix = doc[0].get_pixmap(dpi=dpi, alpha=False)
out = fitz.open()
page = out.new_page(width=doc[0].rect.width, height=doc[0].rect.height)
page.insert_image(page.rect, stream=pix.tobytes("png"))
out.save(dst)
PY
    echo "  [ok] Created $(basename "$TIGRE_SCAN_PDF") via PyMuPDF"
  else
    echo "  [warn] Missing PDF-to-image tool (need pdftoppm+img2pdf/magick/Pillow, or PyMuPDF)."
    echo "         On macOS: brew install poppler img2pdf"
    exit 1
  fi
fi

echo "==> Checking Genova Excel fixture"
if find "$OUT_DIR" -maxdepth 1 -iname "*genova*.xlsx" | grep -q .; then
  echo "  [ok] Found Genova .xlsx file in $OUT_DIR"
else
  echo "  [manual] Place your Genova quote (.xlsx, SKU 70120 -> 12.55 at row 14) in:"
  echo "           $OUT_DIR/"
fi

cat <<EOF

==> Optional: seed a global test FX rate (USD -> VND) on your running local API (port 5080):
    curl -X PUT http://localhost:5080/api/admin/fx-rates \\
      -H "Content-Type: application/json" \\
      -H "X-Admin-Key: \$ADMIN_API_KEY" \\
      -d '{"from":"USD","to":"VND","rate":25400,"effectiveDate":"$(date +%Y-%m-%d)","source":"manual-live-test"}'

==> Files ready in $OUT_DIR:
EOF
ls -lh "$OUT_DIR"
