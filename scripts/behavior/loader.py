"""Loads the cases (tests/behavior/cases.py) for the harness."""

from __future__ import annotations

import sys
from functools import lru_cache
from pathlib import Path

BEHAVIOR = Path(__file__).resolve().parent.parent.parent / "tests" / "behavior"


@lru_cache(maxsize=1)
def _module():
    sys.path.insert(0, str(BEHAVIOR))
    import cases  # noqa: PLC0415

    return cases


def spec() -> dict:
    c = _module()
    return {"tools": c.ACTION_TOOLS, "system_prompt": c.SYSTEM_PROMPT, "cases": c.CASES, "docs": c.DOCS, "today": c.TODAY}


def case_by_id() -> dict:
    return {c["id"]: c for c in spec()["cases"]}


def corpus_dir() -> Path:
    return BEHAVIOR / "corpus"
