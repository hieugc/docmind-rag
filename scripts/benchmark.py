#!/usr/bin/env python3
"""Run frozen or custom multi-format evaluations on a local DocMind API."""

import argparse
import hashlib
import http.cookiejar
import json
import os
import platform
import re
from datetime import datetime, timezone
from pathlib import Path
from time import monotonic, sleep
from urllib.parse import urlencode
from urllib.request import HTTPCookieProcessor, Request, build_opener
from uuid import uuid4

ROOT = Path(__file__).resolve().parents[1]
PIPELINES = ("VectorOnly", "HybridRrf", "TreeRerank")
CASES = (
    ("When do engineers overlap for synchronous collaboration?", "engineering-handbook.md", ["10:00 to 15:00"]),
    ("What index and similarity measure are used for document vectors?", "engineering-handbook.md", ["HNSW cosine"]),
    ("What must be true before a pull request can go through?", "engineering-handbook.md", ["peer approval"]),
    ("Summarize the handbook guidance on asynchronous architecture decisions.", "engineering-handbook.md", ["RFCs"]),
    ("What is the first acknowledgment deadline for a critical outage?", "incident-runbook.md", ["15 minutes"]),
    ("Who gets paged if a P1 is still unmitigated after 20 minutes?", "incident-runbook.md", ["Infrastructure Lead"]),
    ("When must a post-mortem be published?", "incident-runbook.md", ["48 hours"]),
    ("Give an overview of the P2 degraded performance definition and SLA.", "incident-runbook.md", ["1 hour", "2000ms"]),
)

MULTIFORMAT_DIR = ROOT / "docs/sample-docs/benchmark-v3"
MULTIFORMAT_TYPES = {
    "relay-operations.md": "text/markdown",
    "offline-routing-drill.pdf": "application/pdf",
    "regional-ledger.xlsx": "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
    "routing-catalog.xml": "application/xml",
    "van-hanh-mien-nam.md": "text/markdown",
}
MULTIFORMAT_CASES = (
    ("When do bootstrap credentials expire for a new relay?", "relay-operations.md", ["36 hours"]),
    ("How often does the relay write a replication checkpoint?", "relay-operations.md", ["90 seconds"]),
    ("How long is the minimum observation window during a maintenance freeze?", "relay-operations.md", ["12-minute"]),
    ("Summarize the checkpoint and ownership checks that precede a planned failover.", "relay-operations.md", ["destination catches up", "checkpoint identifiers"]),
    ("When is a regional backlog escalated to the network coordination desk?", "relay-operations.md", ["25 minutes"]),
    ("How long are checkpoint exports stored for operational review?", "relay-operations.md", ["45 days"]),
    ("How long is intake open for manifest snapshots during the offline drill?", "offline-routing-drill.pdf", ["45 minutes"]),
    ("Which hub validates batches in the offline routing diagram?", "offline-routing-drill.pdf", ["AMBER HUB"]),
    ("Which region owns the Quarterly checkpoint batch in the ledger?", "regional-ledger.xlsx", ["Quarterly checkpoint"]),
    ("Which desk approves the Amber queue?", "routing-catalog.xml", ["Meridian approval desk"]),
    ("thoi han xu ly su co bao mat", "van-hanh-mien-nam.md", ["30 phút"]),
    ("ban giao ca truc", "van-hanh-mien-nam.md", ["07:30", "19:30"]),
    ("luu tru ho so kiem tra", "van-hanh-mien-nam.md", ["120 ngày"]),
)

OPENER = build_opener(HTTPCookieProcessor(http.cookiejar.CookieJar()))
ADMIN_KEY: str | None = None


def _auth_headers(extra: dict[str, str] | None = None) -> dict[str, str]:
    headers = dict(extra or {})
    if ADMIN_KEY:
        headers["X-Admin-Key"] = ADMIN_KEY
    return headers


def request(base, path, method="GET", data=None, query=None):
    url = base.rstrip("/") + path
    if query:
        url += "?" + urlencode(query)
    body = json.dumps(data).encode() if data is not None else None
    call = Request(url, body, _auth_headers({"Content-Type": "application/json"}), method=method)
    with OPENER.open(call, timeout=900) as response:
        return json.load(response)


def login_admin(base: str, admin_key: str) -> None:
    request(base, "/api/auth/admin/login", "POST", {"adminKey": admin_key})


def upload_file(base: str, notebook_id: str, file_path: Path, filename: str, mime: str):
    boundary = uuid4().hex
    header = (f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="{filename}"\r\n'
              f"Content-Type: {mime}\r\n\r\n").encode()
    body = header + file_path.read_bytes() + f"\r\n--{boundary}--\r\n".encode()
    url = base.rstrip("/") + "/api/documents?" + urlencode({"notebookId": notebook_id})
    call = Request(url, body, _auth_headers({"Content-Type": f"multipart/form-data; boundary={boundary}"}), method="POST")
    with OPENER.open(call, timeout=120) as response:
        return json.load(response)


def upload_fixture(base, notebook_id, filename, mime):
    return upload_file(base, notebook_id, MULTIFORMAT_DIR / filename, filename, mime)


def wait_for_jobs(base: str, uploads: list[dict], timeout_seconds: int = 1200) -> None:
    pending = {upload["jobId"] for upload in uploads if upload.get("jobId")}
    deadline = monotonic() + timeout_seconds
    while pending:
        for job_id in list(pending):
            job = request(base, f"/api/jobs/{job_id}")
            if job["status"] == "Ready":
                pending.remove(job_id)
                print(f"Indexed {job['fileName']}", flush=True)
            elif job["status"] == "Failed":
                raise RuntimeError(f"{job['fileName']} failed to index: {job.get('errorMessage')}")
        if pending:
            if monotonic() >= deadline:
                raise RuntimeError("Multi-format ingestion did not finish.")
            sleep(2)


def ingest_multiformat(base, notebook_id):
    uploads = [upload_fixture(base, notebook_id, filename, mime) for filename, mime in MULTIFORMAT_TYPES.items()]
    wait_for_jobs(base, uploads, timeout_seconds=600)

    pdf = next(upload for upload in uploads if upload["fileName"] == "offline-routing-drill.pdf")
    pdf_path = f"/api/documents/{pdf['id']}"
    chunks = request(base, pdf_path + "/chunks")
    pages = request(base, pdf_path + "/ocr-pages")["pages"]
    if 1 in pages and not any(chunk["isOcr"] for chunk in chunks):
        print("Retrying OCR for the stored PDF figure before evaluation…", flush=True)
        request(base, pdf_path + "/pages/1/re-ocr", "POST")
    return uploads


def ingest_external_suite(base: str, notebook_id: str, suite_docs: list[dict], use_raw: bool) -> tuple[list[dict], list[Path]]:
    uploads: list[dict] = []
    resolved_paths: list[Path] = []
    for item in suite_docs:
        rel_path = item["rawPath"] if (use_raw and item.get("rawPath")) else item["path"]
        file_path = (ROOT / rel_path).resolve()
        if not file_path.exists():
            raise FileNotFoundError(
                f"Missing corpus file {file_path}. Run 'python3 scripts/download_test_corpus.py' first."
            )
        resolved_paths.append(file_path)
        uploads.append(upload_file(base, notebook_id, file_path, item["fileName"], item["mimeType"]))
    wait_for_jobs(base, uploads, timeout_seconds=1800)
    return uploads, resolved_paths


def chat_evidence(base, notebook_id, document_id, question, document_ids=None):
    payload: dict[str, object] = {"query": question, "notebookId": notebook_id, "topK": 8}
    if document_ids is not None:
        payload["documentIds"] = document_ids
    elif document_id is not None:
        payload["documentIds"] = [document_id]
    body = json.dumps(payload).encode()
    call = Request(base.rstrip("/") + "/api/chat/stream", body, _auth_headers({"Content-Type": "application/json"}), method="POST")
    with OPENER.open(call, timeout=180) as response:
        events = [json.loads(line[5:]) for line in response if line.startswith(b"data:")]
    if not any(event["type"] == "done" for event in events) or any(event["type"] == "error" for event in events):
        raise RuntimeError(f"Chat stream did not complete for {question!r}.")
    answer = "".join(event.get("delta") or "" for event in events if event["type"] == "token")
    citations_evt = next((event for event in events if event["type"] == "citations"), {})
    citations = citations_evt.get("citations") or []
    metrics = citations_evt.get("metrics") or {}
    return answer, citations, metrics


def verify_multiformat(base, notebook_id, documents):
    checks = []

    def add_check(name, passed, **details):
        checks.append({"check": name, "passed": passed, **details})

    ledger_id = documents["regional-ledger.xlsx"]
    for query, expected in (
        ("SUM(Amount) FROM Ledger", ["SUM(Amount) = 6660"]),
        ("AVG(Amount) FROM Ledger", ["AVG(Amount) = 185 (sum 6660 ÷ 36)"]),
        ("SUM(Amount) FROM Ledger GROUP BY Region",
         ["North: SUM(Amount) = 780", "South: SUM(Amount) = 2220", "West: SUM(Amount) = 3660"]),
    ):
        answer, citations, _ = chat_evidence(base, notebook_id, ledger_id, query)
        spans = [item.get("sourceMeta") or {} for item in citations if item["documentId"] == ledger_id]
        ranges = [(meta["rowStart"], meta["rowEnd"]) for meta in spans
                  if meta.get("sheet") == "Ledger" and meta.get("rowStart") and meta.get("rowEnd")]
        rows = {row for start, end in ranges for row in range(start, end + 1)}
        add_check(query, all(line in answer.splitlines() for line in expected) and rows == set(range(2, 38)),
                  expected=expected, answer=answer.strip(), citedRows=ranges)

    xml_id = documents["routing-catalog.xml"]
    _, citations, _ = chat_evidence(base, notebook_id, xml_id, "Find the Meridian approval desk for the Amber queue.")
    namespace = "urn:docmind:benchmark:routing:v1"
    xpath = "/".join(f"*[local-name()='{name}' and namespace-uri()='{namespace}']" + position
                     for name, position in (("RoutingCatalog", ""), ("Rule", "[2]"), ("Channel", "")))
    paths = [(item.get("sourceMeta") or {}).get("xpath") for item in citations if item["documentId"] == xml_id]
    add_check("Namespace-aware XML citation", "/" + xpath in paths, expectedXpath="/" + xpath, citedXpaths=paths)

    pdf_id = documents["offline-routing-drill.pdf"]
    _, citations, _ = chat_evidence(base, notebook_id, pdf_id, "What is the manifest intake window and which hub validates batches?")
    pdf_citations = [item for item in citations if item["documentId"] == pdf_id]
    native = any(not item["isOcr"] and item.get("pageNumber") == 1 and "45 minutes" in item["snippet"]
                 for item in pdf_citations)
    figures = [(item.get("sourceMeta") or {}) for item in pdf_citations if item["isOcr"]]
    figure = any(meta.get("page") == 1 and meta.get("figureIndex") == 1 and len(meta.get("bbox") or []) == 4
                 and str(meta.get("figureUrl")).startswith(f"/api/documents/{pdf_id}/assets/") for meta in figures)
    add_check("Hybrid PDF native text and figure provenance", native and figure, nativeTextCited=native, figureCited=figure,
              figureMetadata=figures)

    vietnamese_id = documents["van-hanh-mien-nam.md"]
    _, citations, _ = chat_evidence(base, notebook_id, vietnamese_id, "thoi han xu ly su co bao mat")
    snippets = [item["snippet"] for item in citations if item["documentId"] == vietnamese_id]
    add_check("Unaccented Vietnamese query cites accented evidence", any("30 phút" in snippet for snippet in snippets),
              expected="30 phút", citedSnippets=snippets)
    return checks


def verify_external_checks(base: str, notebook_id: str, documents: dict[str, str], suite: dict) -> list[dict]:
    checks: list[dict] = []

    def add_check(name: str, passed: bool, **details):
        checks.append({"check": name, "passed": passed, **details})

    for spec in suite.get("functionalChecks", []):
        kind = spec["kind"]
        name = spec["name"]
        doc_name = spec["document"]
        doc_id = documents[doc_name]
        if kind == "tier1Sql":
            answer, citations, _ = chat_evidence(base, notebook_id, doc_id, spec["query"])
            expected_substrings = spec.get("expectedSubstrings", [])
            has_expected = all(sub in answer for sub in expected_substrings)
            spans = [c.get("sourceMeta") or {} for c in citations if c["documentId"] == doc_id]
            has_rows = any(s.get("rowStart") and s.get("rowEnd") for s in spans)
            add_check(name, has_expected and has_rows, expected=expected_substrings, answer=answer.strip(), citedRows=len(spans))
        elif kind == "xmlXpath":
            _, citations, _ = chat_evidence(base, notebook_id, doc_id, spec["query"])
            paths = [(c.get("sourceMeta") or {}).get("xpath") or "" for c in citations if c["documentId"] == doc_id]
            frag = spec["expectedXpathContains"]
            add_check(name, any(frag in p for p in paths), expectedXpathContains=frag, citedXpaths=paths)
        elif kind == "unaccentedFts":
            _, citations, _ = chat_evidence(base, notebook_id, doc_id, spec["query"])
            snippets = [c["snippet"] for c in citations if c["documentId"] == doc_id]
            expected_terms = spec.get("expectedSnippets", [])
            matched = any(any(term.lower() in s.lower() for term in expected_terms) for s in snippets)
            add_check(name, matched, expected=expected_terms, citedSnippets=snippets)

    all_doc_ids = list(documents.values())
    insufficiency_markers = (
        "insufficient", "not found", "cannot find", "no evidence", "does not contain",
        "not mentioned", "không tìm thấy", "không đủ thông tin", "không có bằng chứng", "không đề cập",
    )
    for trap in suite.get("trapQueries", []):
        answer, citations, metrics = chat_evidence(base, notebook_id, None, trap["query"], document_ids=all_doc_ids)
        abstained = bool(metrics.get("abstained"))
        cited_nums = [int(m) for m in re.findall(r"\[(\d+)\]", answer)]
        no_fake_citations = all(1 <= n <= len(citations) for n in cited_nums)
        lower_ans = answer.lower()
        refusal_tone = any(marker in lower_ans for marker in insufficiency_markers)
        passed = no_fake_citations and (abstained or (refusal_tone and not cited_nums))
        add_check(
            f"Trap: {trap['query']}",
            passed,
            abstained=abstained,
            topRerankScore=metrics.get("topRerankScore"),
            citationCount=len(citations),
            answer=answer.strip()[:300],
        )

    return checks


def main():
    global ADMIN_KEY
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--api", default="http://localhost:5080")
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--suite", choices=("smoke", "multiformat"), default="smoke")
    parser.add_argument("--suite-file", type=Path, default=None, help="External benchmark suite JSON file.")
    parser.add_argument("--admin-key", default=os.environ.get("DOCMIND_ADMIN_KEY"), help="Admin key for Enforced auth.")
    parser.add_argument("--pipelines", type=str, default=None, help="Comma-separated pipelines override.")
    parser.add_argument("--use-raw", action="store_true", help="Prefer raw full files instead of trimmed PDFs in external suite.")
    parser.add_argument("--validate-only", action="store_true", help="Validate external suite JSON and corpus paths without calling the API.")
    args = parser.parse_args()

    suite_data = json.loads(args.suite_file.read_text(encoding="utf-8")) if args.suite_file else None
    if args.validate_only:
        if suite_data is None:
            raise ValueError("--validate-only requires --suite-file.")
        queries = suite_data["queries"]
        if len(queries) > 25:
            raise ValueError(f"/api/eval/run supports at most 25 queries per run (got {len(queries)}).")
        docs = suite_data["documents"]
        doc_names = {d["fileName"] for d in docs}
        for d in docs:
            rel_path = d["rawPath"] if (args.use_raw and d.get("rawPath")) else d["path"]
            resolved = (ROOT / rel_path).resolve()
            if not resolved.exists():
                raise FileNotFoundError(f"Missing corpus file {resolved}.")
        for q in queries:
            if q["expectedSourceFile"] not in doc_names:
                raise ValueError(f"Unknown expectedSourceFile: {q['expectedSourceFile']}")
        print(
            f"Validated {suite_data.get('suiteName', args.suite_file.name)}: "
            f"{len(docs)} documents, {len(queries)} eval queries, "
            f"{len(suite_data.get('trapQueries', []))} trap queries, "
            f"{len(suite_data.get('functionalChecks', []))} functional checks.",
            flush=True,
        )
        return

    if args.admin_key:
        ADMIN_KEY = args.admin_key
        login_admin(args.api, args.admin_key)

    multiformat = args.suite == "multiformat"

    if suite_data is not None:
        notebook = request(args.api, "/api/notebooks", "POST", {
            "title": suite_data.get("title", "External corpus benchmark"),
            "description": suite_data.get("description", "Benchmark run from external suite JSON."),
        })
        notebook_id = notebook["id"]
        seeded, fixture_paths = ingest_external_suite(args.api, notebook_id, suite_data["documents"], args.use_raw)
        doc_map = {doc["fileName"]: doc["id"] for doc in seeded}
        functional_checks = verify_external_checks(args.api, notebook_id, doc_map, suite_data)
        queries = suite_data["queries"]
        if len(queries) > 25:
            raise ValueError(f"/api/eval/run supports at most 25 queries per run (got {len(queries)}).")
        pipelines = tuple(p.strip() for p in args.pipelines.split(",") if p.strip()) if args.pipelines else tuple(
            suite_data.get("pipelines", ["VectorOnly", "HybridRrf", "Default"])
        )
        top_k = int(suite_data.get("topK", 5))
    else:
        cases = MULTIFORMAT_CASES if multiformat else CASES
        notebook = request(args.api, "/api/notebooks", "POST",
                           {"title": "Multi-format retrieval benchmark" if multiformat else "Sample retrieval benchmark",
                            "description": "Frozen judgments on the bundled multi-format fixtures." if multiformat
                            else "Frozen judgments on the bundled markdown examples."})
        notebook_id = notebook["id"]
        seeded = ingest_multiformat(args.api, notebook_id) if multiformat else request(
            args.api, "/api/demo/seed", "POST", query={"notebookId": notebook_id})["seeded"]
        expected_files = {file for _, file, _ in cases}
        if {doc["fileName"] for doc in seeded} != expected_files:
            raise RuntimeError("The API's sample files differ from the frozen evaluation corpus.")
        doc_map = {doc["fileName"]: doc["id"] for doc in seeded}
        functional_checks = verify_multiformat(args.api, notebook_id, doc_map) if multiformat else []
        queries = [{"query": query, "expectedSourceFile": source, "expectedKeywords": keywords}
                   for query, source, keywords in cases]
        pipelines = tuple(p.strip() for p in args.pipelines.split(",") if p.strip()) if args.pipelines else PIPELINES
        top_k = 3
        fixture_paths = (sorted(MULTIFORMAT_DIR / name for name in MULTIFORMAT_TYPES) if multiformat else
                         sorted((ROOT / "docs/sample-docs").glob("*.md")))

    deadline = monotonic() + 300
    while True:
        trees = [request(args.api, f"/api/documents/{doc['id']}/tree") for doc in seeded]
        if not any(tree["summaryPending"] for tree in trees):
            break
        if monotonic() >= deadline:
            raise RuntimeError("Document tree summaries did not finish.")
        sleep(2)
    if any(not any(node["summaryText"] for node in tree["nodes"]) for tree in trees):
        raise RuntimeError("The tree pipeline requires indexed summary nodes.")

    reports = []
    for pipeline in pipelines:
        params = {"pipeline": pipeline, "notebookId": notebook_id, "topK": top_k}
        print(f"Warming up {pipeline}…", flush=True)
        request(args.api, "/api/eval/run", "POST", queries[:1], {**params, "persist": "false"})
        print(f"Measuring {pipeline}…", flush=True)
        reports.append(request(args.api, "/api/eval/run", "POST", queries, params))
        print(f"Saved {reports[-1]['runId']}", flush=True)

    saved = {run["id"]: run["report"] for run in request(args.api, "/api/eval/runs")}
    if any(saved.get(report["runId"]) != report for report in reports):
        raise RuntimeError("The history API did not return an exact copy of each result.")

    result = {
        "recordedAtUtc": datetime.now(timezone.utc).isoformat(),
        "executionHost": platform.platform(),
        "topK": top_k,
        "warmupCasesPerPipeline": 1,
        "corpus": [
            {"file": path.name, "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}
            for path in fixture_paths
        ],
        "queries": queries,
        "reports": reports,
    }
    if multiformat or suite_data is not None:
        result["suite"] = suite_data.get("suiteName", args.suite) if suite_data is not None else args.suite
        result["functionalChecks"] = functional_checks
        result["judgeCoverage"] = {report["pipeline"]: {
            "scoredCases": report.get("judgedCases") if report.get("judgedCases") is not None else sum(
                case["faithfulnessScore"] is not None and case["citationAccuracy"] is not None
                for case in report["cases"]),
            "totalCases": report["totalQueries"],
            "coverage": report.get("judgeCoverage"),
        } for report in reports}
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(result, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Verified {len(reports)} persisted runs. Wrote {args.out}.", flush=True)
    if functional_checks and not all(check["passed"] for check in functional_checks):
        raise SystemExit("One or more multi-format functional checks failed. See the report for observed results.")


if __name__ == "__main__":
    main()
