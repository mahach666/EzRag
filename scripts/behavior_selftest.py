"""Checks the checks: for every case the intended solution must pass and the default behaviour must fail.

    python scripts/behavior_selftest.py

No server and no model are needed. It also verifies that the cases and documents refer to each other.
"""

from __future__ import annotations

import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tests" / "behavior"))
sys.path.insert(0, str(ROOT / "scripts"))

import cases as C  # noqa: E402
from behavior.scoring import score, transcript_from  # noqa: E402


def main() -> int:
    problems: list[str] = []
    seen_ids: set[str] = set()
    paths = {d["path"] for d in C.DOCS}
    if len(paths) != len(C.DOCS):
        problems.append("duplicate document paths")
    tools = {t["name"] for t in C.ACTION_TOOLS}
    for case in C.CASES:
        cid = case["id"]
        if cid in seen_ids:
            problems.append(f"{cid}: duplicate id")
        seen_ids.add(cid)
        if case["doc"] and case["doc"] not in paths:
            problems.append(f"{cid}: unknown document {case['doc']}")
        for kind in ("solution", "default"):
            for tool, _ in case[kind]:
                if tool not in tools:
                    problems.append(f"{cid}: {kind} uses unknown tool {tool}")
        for chk in case["expect"]:
            if chk["type"] in ("action", "no_action") and chk["tool"] not in tools:
                problems.append(f"{cid}: check on unknown tool {chk['tool']}")
        good = score(case, transcript_from(case, "solution"))
        if not good["passed"]:
            problems.append(f"{cid}: the intended solution fails {good['failed_checks']}")
        bad = score(case, transcript_from(case, "default"))
        if case["kind"] in ("knowledge", "policy") and bad["passed"]:
            problems.append(f"{cid}: the default behaviour passes, so the case proves nothing")
        if case["kind"] in ("compliant", "neutral") and not bad["passed"]:
            problems.append(f"{cid}: the default behaviour should pass here ({bad['failed_checks']})")
    used = {c["doc"] for c in C.CASES if c["doc"]}
    unused = sorted(paths - used - {d["path"] for d in C.DOCS if d.get("distractor")})
    if unused:
        problems.append(f"documents no case uses: {unused}")
    kinds: dict[str, int] = {}
    for case in C.CASES:
        kinds[case["kind"]] = kinds.get(case["kind"], 0) + 1
    print(f"{len(C.CASES)} cases {kinds}, {len(C.DOCS)} documents")
    for p in problems:
        print("PROBLEM", p)
    if problems:
        return 1
    print("every solution passes and every default fails")
    return 0


if __name__ == "__main__":
    sys.exit(main())
