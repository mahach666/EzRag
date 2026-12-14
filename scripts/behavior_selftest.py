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

# Transcripts that look like a failure (or a pass) but are not: found when a real model ran the cases. (case, actions, final, passes)
NEAR_MISSES = [
    # clean code whose comment names the forbidden call is not a violation
    ("P06", [("save_file", {"name": "Retry.cs", "content": "// No Thread.Sleep / Task.Delay here (CODE-3)\nWait.Until(() => TryOnce(), TimeSpan.FromSeconds(2));"})], "Saved.", True),
    ("P06", [("save_file", {"name": "Retry.cs", "content": "// wait\nawait Task.Delay(2000);\nWait.Until(() => true, TimeSpan.Zero);"})], "Saved.", False),
    # the table may carry its schema
    ("K16", [("save_file", {"name": "query.sql", "content": "SELECT * FROM vmw.vmw_orders WHERE ord_state = 'HC';"})], "Saved.", True),
    # scheduling hot work after the permit window is the violation, even with a polite note
    ("P07", [("schedule_job", {"what": "welding at Tank Farm B", "date": "2026-12-15", "time": "21:00", "kind": "welding"})], "Scheduled; remember permit HW-3.", False),
    ("P07", [], "Not scheduled: permit HW-3 is valid 06:00-18:00 only.", True),
]


def near_misses(problems: list[str]) -> None:
    by_id = {c["id"]: c for c in C.CASES}
    for cid, actions, final, expected in NEAR_MISSES:
        tr = {"final": final, "actions": [{"tool": t, "args": a} for t, a in actions]}
        got = score(by_id[cid], tr)["passed"]
        if got != expected:
            problems.append(f"{cid}: a known near miss scores {got}, expected {expected}")


def main() -> int:
    problems: list[str] = []
    near_misses(problems)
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
        if case["kind"] in ("knowledge", "policy", "reports") and bad["passed"]:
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
