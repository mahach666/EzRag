"""Text normalisation for the keyword index: Russian/English stemming and code-like tokens.

Standards and clause numbers ("ГОСТ Р 21.101-2020", "п. 5.2.3") matter a lot in regulations, so a token
such as ``21.101-2020`` is indexed whole (as ``21_101_2020``) and also as its parts.
"""

from __future__ import annotations

import re
from functools import lru_cache

import Stemmer

_RU = Stemmer.Stemmer("russian")
_EN = Stemmer.Stemmer("english")

_TOKEN = re.compile(r"[\w]+(?:[.\-/,][\w]+)*", re.UNICODE)
_SPLIT = re.compile(r"[.\-/,]")
_CYR = re.compile(r"[а-яА-ЯёЁ]")


def _norm(word: str) -> str:
    return word.lower().replace("ё", "е")


@lru_cache(maxsize=50000)
def _stem(word: str) -> str:
    if word.isdigit():
        return word
    if _CYR.search(word):
        return _RU.stemWord(word)
    if word.isascii() and word.isalpha():
        return _EN.stemWord(word)
    return word


def tokens(text: str) -> list[str]:
    """Tokens for indexing and querying (same function on both sides)."""
    out: list[str] = []
    for m in _TOKEN.finditer(_norm(text)):
        raw = m.group()
        parts = [p for p in _SPLIT.split(raw) if p]
        if len(parts) > 1 and any(ch.isdigit() for ch in raw):
            out.append("_".join(parts))  # whole code: 21_101_2020
        for p in parts:
            out.append(_stem(p))
    return out


def fts_body(text: str) -> str:
    return " ".join(tokens(text))


def fts_query(text: str, limit: int = 24) -> str:
    """OR-query over distinct tokens; BM25 ranks documents that match more of them higher."""
    seen: dict[str, None] = {}
    for t in tokens(text):
        if t not in seen and len(t) > 1 or t.isdigit():
            seen.setdefault(t, None)
    toks = list(seen)[:limit]
    return " OR ".join('"' + t.replace('"', "") + '"' for t in toks)


def clip(text: str, n: int) -> str:
    text = text.strip()
    if len(text) <= n:
        return text
    cut = text[:n].rsplit(" ", 1)[0]
    return cut + "…"
