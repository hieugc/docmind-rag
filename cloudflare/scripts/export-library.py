"""Print the allowlisted Demo Ready snapshot as D1 seed SQL. Review before import."""
import html
import json
import re
import sqlite3
import subprocess
import unicodedata
from collections import Counter


def normalize_search(text):
    nfd = unicodedata.normalize("NFD", text.lower())
    stripped = "".join(ch for ch in nfd if unicodedata.category(ch) != "Mn")
    return stripped.replace("đ", "d")

FILES = {
    "01_nghi-dinh-141-2026.pdf": "decree",
    "01_skewed_freight_invoice_2p.pdf": "freight",
    "03_upside_down_180_compliance_scan.pdf": "packaging",
    "05_irs-form-1040-2026.pdf": "irs",
    "08_financial-sample.xlsx": "finance",
    "10_ubl-invoice-2.1.xml": "ubl",
}

QUERY = """
WITH selected AS (
 SELECT d."Id",d."FileName" FROM documents d
 JOIN notebooks n ON n."Id"=d."NotebookId" AND n."TenantId"=d."TenantId"
 WHERE n."TenantId"='11111111-1111-1111-1111-111111111111'
 AND n."Title"='Demo Ready (Multi-Format RAG)' AND d."IsActive"
 AND d."DeletedFromWorkspaceAtUtc" IS NULL AND d."Status"=1
)
SELECT json_build_array(d."FileName",d."Id",c."ChunkIndex",c."PageNumber",c."SectionTitle",c."Content")
FROM selected d JOIN document_chunks c ON c."DocumentId"=d."Id"
WHERE NOT c."NeedsReview" AND d."FileName" NOT LIKE '%.xlsx'
UNION ALL
SELECT json_build_array(d."FileName",d."Id",r."RowNumber",NULL,NULL,r."CellsJson"::jsonb)
FROM selected d JOIN spreadsheet_sheets s ON s."DocumentId"=d."Id"
JOIN spreadsheet_rows r ON r."SheetId"=s."Id" WHERE s."Name"='Sheet1'
"""
rows = subprocess.check_output([
    "docker", "compose", "exec", "-T", "-e", "PGOPTIONS=-c default_transaction_read_only=on",
    "db", "psql", "-XAt", "-v", "ON_ERROR_STOP=1", "-U", "docmind", "-d", "docmind", "-c", QUERY,
], text=True).splitlines()
ids = {}
counts = Counter()
sql = ["DELETE FROM passages;", "DELETE FROM sales;"]
db = sqlite3.connect(":memory:")


def insert(table, values):
    quoted = [db.execute("SELECT quote(?)", (v,)).fetchone()[0] for v in values]
    sql.append(f"INSERT INTO {table} VALUES({','.join(quoted)});")


for file, doc_id, index, page, title, value in sorted(map(json.loads, rows)):
    key = FILES[file]
    if ids.setdefault(key, doc_id) != doc_id:
        raise ValueError("Duplicate demo file")
    if key == "finance":
        segment, country, product = [col["text"] for col in value[:3]]
        year, units, sales, profit = [value[i]["number"] for i in (15, 4, 9, 11)]
        insert("sales", [index, segment, country, product, year, units, sales, profit])
        location = f"Sheet1 · dòng {index}"
        text = f"{country}, {segment}, {product}, {year}, units {units}, sales {sales}, profit {profit}"
    elif key == "ubl":
        if title not in {
            "UBLVersionID", "IssueDate", "DocumentCurrencyCode", "PaymentDueDate", "PayableAmount",
            "TaxAmount", "TaxInclusiveAmount", "TaxExclusiveAmount", "InvoicedQuantity", "PriceAmount",
            "TaxableAmount", "PrepaidAmount", "LineExtensionAmount", "Percent", "Description",
        } and not (index == 1 and title == "ID"):
            continue
        location = f"XML · {title}"
        text = f"UBL invoice {title}: {value}"
    else:
        location = f"Trang {page}" if page else f"Đoạn {index+1}"
        text = html.unescape(re.sub(r"<[^>]*>", " ", value))
        text = re.sub(r"(?im)^.*(?:Bill To:|Ship To:|Phone:|Fax:|Email:|Signature:).*$", "", text)
        if key == "freight":
            text = text.split("Remittance")[0]
        text = text.replace("**", "").strip("# ")
    text = " ".join(text.split())
    if not text:
        continue
    if re.search(r"\S+@\S+\.\w+|\b\d{3}-\d{2}-\d{4}\b|\b(?:sk|dm|dl)_[\w-]{12,}", text):
        raise ValueError(f"Review {file} entry {index} before export")
    counts[key] += 1
    insert("passages", [key, location, text, normalize_search(text)])

if counts.keys() != set(FILES.values()) or counts["finance"] != 700:
    raise ValueError("Incomplete demo library")
print("\n".join(sql))
