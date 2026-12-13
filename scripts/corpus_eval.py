"""Quality check of a running EzRag server on the synthetic corpus in tests/corpus.

    python scripts/corpus_eval.py http://127.0.0.1:8765 <access key> [--skip vision,semantic]

It uploads the corpus (keeping folder names), presses Index, then checks against tests/corpus/manifest.json:
  * every file is indexed;
  * phrases that must be in the extracted text are there (and the ones that must not, are not);
  * OCR word recall of the scans and photos reaches the per-file minimum;
  * pictures without text are kept as pictures;
  * each query finds one of the expected files in the top 3.
Only REST is used, so it works with any implementation of the EzRag API. Files and queries that need
a capability you do not have are skipped with --skip (tags: docling, soffice, ocr, vision, semantic).
By default `vision` and `semantic` are skipped because they need real model endpoints.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import time
from pathlib import Path

import httpx

CORPUS = Path(__file__).resolve().parent.parent / "tests" / "corpus"


def norm(text: str) -> str:
    text = text.lower().replace("ё", "е").replace("­", "").replace(" ", " ")
    return re.sub(r"\s+", " ", text)


def words(text: str) -> set[str]:
    return set(re.findall(r"[\w\-+,.№]+", norm(text)))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("base")
    ap.add_argument("key")
    ap.add_argument("--skip", default="vision,semantic", help="comma separated capability tags to skip")
    ap.add_argument("--timeout", type=int, default=1800, help="seconds to wait for indexing")
    ap.add_argument("--top", type=int, default=3, help="an expected file must be within this rank")
    ap.add_argument("--json", help="write the full result to this file")
    args = ap.parse_args()
    skip = {s.strip() for s in args.skip.split(",") if s.strip()}
    manifest = json.loads((CORPUS / "manifest.json").read_text(encoding="utf-8"))
    http = httpx.Client(
        base_url=args.base.rstrip("/"), headers={"Authorization": f"Bearer {args.key}"}, timeout=120
    )
    failures: list[str] = []
    report: dict = {"files": {}, "queries": []}

    def fail(msg: str) -> None:
        failures.append(msg)
        print("  FAIL", msg)

    wanted = {rel: f for rel, f in manifest["files"].items() if not (set(f.get("needs", [])) & skip)}
    skipped = sorted(set(manifest["files"]) - set(wanted))
    print(f"corpus: {len(wanted)} files to check, {len(skipped)} skipped by tags {sorted(skip)}")

    print("upload")
    for rel in wanted:
        data = (CORPUS / rel).read_bytes()
        r = http.post(
            "/api/files",
            files={"files": (Path(rel).name, data, "application/octet-stream")},
            data={"paths": rel},
        )
        if r.status_code != 200 or not r.json()["results"][0].get("ok"):
            fail(f"upload {rel}: {r.text[:200]}")
    http.post("/api/index", json={})
    started = time.time()
    while time.time() - started < args.timeout:
        st = http.get("/api/status").json()
        if not st["busy"] and not st["working"]:
            break
        time.sleep(2)
    print(f"indexing took {time.time() - started:.0f} s; capabilities {st.get('capabilities')}")
    listing = {f["name"]: f for f in http.get("/api/files").json()}

    print("files")
    for rel, spec in wanted.items():
        f = listing.get(rel)
        if f is None:
            fail(f"{rel}: not in the library")
            continue
        info = {
            "status": f["status"],
            "parser": f.get("parser"),
            "chunks": f["chunks"],
            "warnings": [w["code"] for w in f["warnings"]],
        }
        report["files"][rel] = info
        if f["status"] != "indexed":
            fail(f"{rel}: status {f['status']} {f.get('error') or ''}")
            continue
        chunks = http.get(f"/api/files/{f['id']}/chunks", params={"limit": 200, "full": "true"}).json()[
            "items"
        ]
        text = norm("\n".join(f"{c.get('heading') or ''}\n{c['text']}" for c in chunks))
        kinds = sorted({c["kind"] for c in chunks})
        notes = []
        for phrase in spec.get("must", []):
            if norm(phrase) not in text:
                fail(f"{rel}: text lacks '{phrase}'")
                notes.append("missing text")
        for phrase in spec.get("must_not", []):
            if norm(phrase) in text:
                fail(f"{rel}: text contains '{phrase}' which must be ignored")
        if "ocr_truth" in spec:
            truth = words(spec["ocr_truth"])
            # headings are searchable too (they are part of what is indexed), so they count as recognised text
            ocr_text = norm(
                "\n".join(f"{c.get('heading') or ''}\n{c['text']}" for c in chunks if c["kind"] not in ("figure", "page"))
            )
            got = words(ocr_text)
            recall = len(truth & got) / max(1, len(truth))
            info["ocr_recall"] = round(recall, 2)
            notes.append(f"OCR recall {recall:.2f} (min {spec.get('min_recall', 0.8)})")
            if recall < spec.get("min_recall", 0.8):
                fail(
                    f"{rel}: OCR recall {recall:.2f} below {spec.get('min_recall', 0.8)}; missing {sorted(truth - got)[:10]}"
                )
        if spec.get("picture_only") and not any(c["kind"] == "figure" and c["has_image"] for c in chunks):
            fail(f"{rel}: expected a picture chunk with the image kept")
        # a vector drawing saved as PDF has a text layer, yet its page must still be drawn and described when a vision model is set
        if spec.get("page_picture") and "vision" not in skip and not any(c["kind"] == "figure" and c["has_image"] for c in chunks):
            fail(f"{rel}: expected a described picture of the drawing page")
        if "pages" in spec and f["pages"] != spec["pages"]:
            fail(f"{rel}: {f['pages']} pages, expected {spec['pages']}")
        print(f"  {rel}: {f['chunks']} chunks {kinds} parser={f.get('parser')} {'; '.join(notes)}")
        if f["warnings"]:
            print(f"      warnings: {[w['code'] for w in f['warnings']]}")

    print(f"queries (expected file within top {args.top})")
    ok_count = 0
    checked = 0
    for q in manifest["queries"]:
        if set(q.get("needs", [])) & skip:
            continue
        expect = [e for e in q["expect"] if e in wanted]
        if not expect:
            continue
        checked += 1
        hits = http.post("/api/search", json={"query": q["q"], "limit": 10}).json()["hits"]
        order = []
        for h in hits:
            if h["file"] not in order:
                order.append(h["file"])
        ranks = [order.index(e) + 1 for e in expect if e in order]
        best = min(ranks) if ranks else None
        ok = best is not None and best <= args.top
        ok_count += ok
        report["queries"].append({"q": q["q"], "rank": best, "top": order[:3]})
        print(f"  {'ok  ' if ok else 'FAIL'} rank {best or '-'}  «{q['q']}» -> {', '.join(order[:3])}")
        if not ok:
            failures.append(f"query «{q['q']}»: expected {expect}, got {order[:3]}")

    print()
    print(f"queries: {ok_count}/{checked} within top {args.top}")
    if args.json:
        Path(args.json).write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    if failures:
        print(f"{len(failures)} check(s) failed")
        return 1
    print("all checks passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
