#!/usr/bin/env python3
"""Run the frozen sample evaluation on a local DocMind API."""

import argparse
import hashlib
import json
import platform
from datetime import datetime, timezone
from pathlib import Path
from time import monotonic, sleep
from urllib.parse import urlencode
from urllib.request import Request, urlopen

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


def request(base, path, method="GET", data=None, query=None):
    url = base.rstrip("/") + path
    if query:
        url += "?" + urlencode(query)
    body = json.dumps(data).encode() if data is not None else None
    call = Request(url, body, {"Content-Type": "application/json"}, method=method)
    with urlopen(call, timeout=900) as response:
        return json.load(response)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--api", default="http://localhost:5080")
    parser.add_argument("--out", required=True, type=Path)
    args = parser.parse_args()

    notebook = request(args.api, "/api/notebooks", "POST",
                       {"title": "Sample retrieval benchmark", "description": "Frozen judgments on the bundled markdown examples."})
    notebook_id = notebook["id"]
    seeded = request(args.api, "/api/demo/seed", "POST", query={"notebookId": notebook_id})["seeded"]
    expected_files = {file for _, file, _ in CASES}
    if {doc["fileName"] for doc in seeded} != expected_files:
        raise RuntimeError("The API's sample files differ from the frozen evaluation corpus.")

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

    queries = [{"query": query, "expectedSourceFile": source, "expectedKeywords": keywords}
               for query, source, keywords in CASES]
    top_k = 3
    reports = []
    for pipeline in PIPELINES:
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
            for path in sorted((ROOT / "docs/sample-docs").glob("*.md"))
        ],
        "queries": queries,
        "reports": reports,
    }
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(result, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Verified {len(reports)} persisted runs. Wrote {args.out}.", flush=True)


if __name__ == "__main__":
    main()
