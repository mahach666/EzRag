"""Turn extracted blocks into searchable chunks that keep their page, heading and image."""

from __future__ import annotations

import re
from dataclasses import dataclass, field

from .extract.base import CODE, FIGURE, HEADING, PAGE_IMAGE, TABLE, TEXT, Block

MAX_CHARS = 2200
MIN_CHARS = 350
TABLE_MAX_CHARS = 4500
CODE_MAX_LINES = 90
CODE_OVERLAP = 8


@dataclass
class Chunk:
    kind: str  # text | table | figure | code | page
    text: str
    heading: str = ""
    page_from: int | None = None
    page_to: int | None = None
    image: str = ""
    meta: dict = field(default_factory=dict)

    def as_row(self) -> dict:
        return {
            "kind": self.kind,
            "text": self.text,
            "heading": self.heading,
            "page_from": self.page_from,
            "page_to": self.page_to,
            "image": self.image,
            "meta": self.meta,
        }


def _split_long(text: str, limit: int) -> list[str]:
    """Split on sentence/line boundaries, never mid-word, with a small overlap."""
    if len(text) <= limit:
        return [text]
    parts: list[str] = []
    sentences = re.split(r"(?<=[.!?;:])\s+|\n+", text)
    cur = ""
    for s in sentences:
        if len(s) > limit:  # a monster sentence: hard wrap on spaces
            for i in range(0, len(s), limit):
                piece = s[i : i + limit]
                if cur:
                    parts.append(cur)
                    cur = ""
                parts.append(piece)
            continue
        if cur and len(cur) + len(s) + 1 > limit:
            parts.append(cur)
            tail = cur[-200:].split(" ", 1)
            cur = (tail[1] if len(tail) > 1 else "") + " " + s
        else:
            cur = f"{cur} {s}".strip() if cur else s
    if cur:
        parts.append(cur)
    return parts


def _split_table(md: str, limit: int) -> list[str]:
    if len(md) <= limit:
        return [md]
    lines = md.splitlines()
    head: list[str] = []
    body = lines
    if len(lines) >= 2 and set(lines[1].replace("|", "").replace(":", "").strip()) <= {"-", " "}:
        head, body = lines[:2], lines[2:]
    out: list[str] = []
    cur: list[str] = []
    size = sum(len(x) + 1 for x in head)
    for line in body:
        if cur and size + len(line) + 1 > limit:
            out.append("\n".join(head + cur))
            cur, size = [], sum(len(x) + 1 for x in head)
        cur.append(line)
        size += len(line) + 1
    if cur:
        out.append("\n".join(head + cur))
    return out


def _split_code(text: str) -> list[tuple[str, int]]:
    """Windows of lines; prefer to cut at blank lines. Returns (text, first_line_number)."""
    lines = text.splitlines()
    if len(lines) <= CODE_MAX_LINES:
        return [(text, 1)]
    out: list[tuple[str, int]] = []
    start = 0
    while start < len(lines):
        end = min(start + CODE_MAX_LINES, len(lines))
        if end < len(lines):
            for k in range(end, start + CODE_MAX_LINES // 2, -1):
                if not lines[k - 1].strip():
                    end = k
                    break
        out.append(("\n".join(lines[start:end]), start + 1))
        if end >= len(lines):
            break
        start = max(end - CODE_OVERLAP, start + 1)
    return out


def build_chunks(blocks: list[Block], title: str = "") -> list[Chunk]:
    chunks: list[Chunk] = []
    stack: list[tuple[int, str]] = []  # heading path
    buf: list[str] = []
    buf_pages: list[int] = []

    def heading_path() -> str:
        return " › ".join(h for _, h in stack)

    def flush() -> None:
        nonlocal buf, buf_pages
        if not buf:
            return
        text = "\n\n".join(buf).strip()
        if text:
            for piece in _split_long(text, MAX_CHARS):
                chunks.append(
                    Chunk(
                        "text",
                        piece,
                        heading_path(),
                        min(buf_pages) if buf_pages else None,
                        max(buf_pages) if buf_pages else None,
                    )
                )
        buf, buf_pages = [], []

    for b in blocks:
        if b.type == HEADING:
            flush()
            level = max(1, b.level or 1)
            while stack and stack[-1][0] >= level:
                stack.pop()
            if b.text.strip():
                stack.append((level, b.text.strip()))
        elif b.type == TEXT:
            if not b.text.strip():
                continue
            if sum(len(x) for x in buf) + len(b.text) > MAX_CHARS and sum(len(x) for x in buf) >= MIN_CHARS:
                flush()
            buf.append(b.text.strip())
            if b.page:
                buf_pages.append(b.page)
        elif b.type == TABLE:
            flush()
            caption = b.meta.get("caption", "")
            for part in _split_table(b.text, TABLE_MAX_CHARS):
                text = (caption + "\n" if caption else "") + part
                chunks.append(Chunk("table", text, heading_path(), b.page, b.page, meta=dict(b.meta)))
        elif b.type == CODE:
            flush()
            for part, line_no in _split_code(b.text):
                meta = dict(b.meta)
                meta["line"] = line_no + int(meta.get("line_offset", 0))
                chunks.append(Chunk("code", part, heading_path(), b.page, b.page, meta=meta))
        elif b.type in (FIGURE, PAGE_IMAGE):
            flush()
            text = b.text.strip()
            if not text:
                continue  # nothing to search by (the picture stays reachable only if it was described)
            kind = "figure" if b.type == FIGURE else "page"
            chunks.append(Chunk(kind, text, heading_path(), b.page, b.page, b.image, dict(b.meta)))
    flush()
    return _context(chunks, title)


def _context(chunks: list[Chunk], title: str) -> list[Chunk]:
    """Prepend a short breadcrumb so each chunk stands on its own when read out of context."""
    for c in chunks:
        c.meta.setdefault("title", title)
    return chunks


def embedding_text(chunk: Chunk, title: str) -> str:
    """What gets embedded: breadcrumb + chunk text (not what gets shown)."""
    crumbs = " › ".join(x for x in (title, chunk.heading) if x)
    kind = {"figure": "[рисунок] ", "table": "[таблица] ", "page": "[страница] "}.get(chunk.kind, "")
    return f"{crumbs}\n{kind}{chunk.text}" if crumbs else f"{kind}{chunk.text}"
