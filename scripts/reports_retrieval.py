"""How well does a running EzRag server find things inside Pilot report templates?

    python scripts/reports_retrieval.py http://127.0.0.1:8765 <access key> [--top 8] [--json out.json]

It uploads the report templates of tests/behavior/static/reports (15 DevExpress .repx of PilotMCP and 3 FastReport .frx), presses
Index, and asks the questions of tests/behavior/reports_questions.json through POST /api/search. For each question it prints the
rank of the first expected file (1 = best) and at the end hit@1, hit@3 and the mean reciprocal rank (MRR).
Only REST is used, so the same run measures any version of the server: compare a build before and after a change to the reader.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path

import httpx

ROOT = Path(__file__).resolve().parent.parent / "tests" / "behavior"


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("base")
    ap.add_argument("key")
    ap.add_argument("--top", type=int, default=8, help="how many fragments to ask for (ranks are of files, from these)")
    ap.add_argument("--timeout", type=int, default=600, help="seconds to wait for indexing")
    ap.add_argument("--json", help="write the per-question result to this file")
    args = ap.parse_args()
    http = httpx.Client(base_url=args.base.rstrip("/"), headers={"Authorization": f"Bearer {args.key}"}, timeout=120)

    files = sorted((ROOT / "static" / "reports").iterdir())
    for path in files:
        r = http.post("/api/files", files={"files": (path.name, path.read_bytes(), "application/octet-stream")})
        if r.status_code != 200 or not r.json()["results"][0].get("ok"):
            print(f"upload {path.name} failed: {r.text[:200]}")
            return 1
    http.post("/api/index", json={})
    started = time.time()
    while time.time() - started < args.timeout:
        st = http.get("/api/status").json()
        if not st["busy"] and not st["working"]:
            break
        time.sleep(1)
    listing = http.get("/api/files").json()
    bad = [f["name"] for f in listing if f["status"] != "indexed"]
    chunks = sum(f["chunks"] for f in listing)
    parsers = sorted({f["parser"] for f in listing})
    print(f"{len(listing)} files indexed in {time.time() - started:.0f} s, {chunks} chunks, parsers {parsers}")
    if bad:
        print("not indexed:", bad)
        return 1

    questions = json.loads((ROOT / "reports_questions.json").read_text(encoding="utf-8"))
    rows = []
    for item in questions:
        hits = http.post("/api/search", json={"query": item["q"], "limit": args.top}).json()["hits"]
        order: list[str] = []
        for h in hits:
            if h["file"] not in order:
                order.append(h["file"])
        rank = next((i + 1 for i, name in enumerate(order) if name in item["expect"]), None)
        rows.append({"q": item["q"], "rank": rank, "top": order[:3]})
        print(f"  {rank if rank else '-':>2}  {item['q'][:78]}")
    n = len(rows)
    at1 = sum(1 for r in rows if r["rank"] == 1)
    at3 = sum(1 for r in rows if r["rank"] and r["rank"] <= 3)
    missed = sum(1 for r in rows if r["rank"] is None)
    mrr = sum(1 / r["rank"] for r in rows if r["rank"]) / n
    print(f"questions {n}: hit@1 {at1}, hit@3 {at3}, not found in the top {args.top} files {missed}, MRR {mrr:.3f}")
    if args.json:
        Path(args.json).write_text(json.dumps({"hit1": at1, "hit3": at3, "missed": missed, "mrr": mrr, "rows": rows}, ensure_ascii=False, indent=1), encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main())
