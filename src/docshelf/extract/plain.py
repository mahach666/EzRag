"""Text, Markdown, CSV/TSV and source code: read natively, no heavy dependencies."""

from __future__ import annotations

import csv
import io
import re
from pathlib import Path

from .base import (
    CODE,
    CODE_EXTS,
    HEADING,
    TABLE,
    TEXT,
    Block,
    ExtractOptions,
    ExtractorError,
    ParsedDocument,
    Unsupported,
)

MAX_TEXT_BYTES = 64 * 1024 * 1024
MAX_CSV_ROWS = 200_000

LANGUAGES = {
    ".py": "python",
    ".cs": "csharp",
    ".js": "javascript",
    ".ts": "typescript",
    ".java": "java",
    ".go": "go",
    ".rs": "rust",
    ".cpp": "cpp",
    ".c": "c",
    ".h": "c",
    ".sql": "sql",
    ".sh": "bash",
    ".ps1": "powershell",
    ".xml": "xml",
    ".xaml": "xaml",
    ".json": "json",
    ".yaml": "yaml",
    ".yml": "yaml",
    ".vb": "vb",
    ".pas": "pascal",
    ".php": "php",
    ".rb": "ruby",
    ".kt": "kotlin",
    ".swift": "swift",
}


def decode_text(raw: bytes) -> str:
    if b"\x00" in raw[:8192] and not raw.startswith((b"\xff\xfe", b"\xfe\xff")):
        raise Unsupported("Binary file: no text found.")
    if raw.startswith(b"\xef\xbb\xbf"):
        return raw.decode("utf-8-sig")
    if raw.startswith((b"\xff\xfe", b"\xfe\xff")):
        return raw.decode("utf-16")
    try:
        return raw.decode("utf-8")
    except UnicodeDecodeError:
        pass
    for enc in ("cp1251", "cp866"):
        try:
            text = raw.decode(enc)
        except UnicodeDecodeError:
            continue
        if enc == "cp1251" or sum(ch.isalpha() for ch in text[:2000]) > 20:
            return text
    return raw.decode("utf-8", errors="replace")


def looks_like_text(path: Path) -> bool:
    try:
        head = path.read_bytes()[:8192]
    except OSError:
        return False
    if not head:
        return False
    if b"\x00" in head:
        return head.startswith((b"\xff\xfe", b"\xfe\xff"))
    bad = sum(1 for b in head if b < 9 or (13 < b < 32))
    return bad / len(head) < 0.02


def _read(path: Path) -> str:
    if path.stat().st_size > MAX_TEXT_BYTES:
        raise ExtractorError("File is too large to read as text.")
    return decode_text(path.read_bytes())


def _markdown_blocks(text: str) -> list[Block]:
    blocks: list[Block] = []
    para: list[str] = []
    lines = text.splitlines()
    i = 0

    def flush() -> None:
        if para:
            body = "\n".join(para).strip()
            if body:
                blocks.append(Block(TEXT, body))
            para.clear()

    while i < len(lines):
        line = lines[i]
        fence = re.match(r"^\s*(```|~~~)\s*([\w+-]*)", line)
        if fence:
            flush()
            marker, lang = fence.group(1), fence.group(2)
            i += 1
            code: list[str] = []
            while i < len(lines) and not lines[i].lstrip().startswith(marker):
                code.append(lines[i])
                i += 1
            i += 1
            if code:
                blocks.append(Block(CODE, "\n".join(code), meta={"language": lang}))
            continue
        h = re.match(r"^(#{1,6})\s+(.*?)\s*#*\s*$", line)
        if h:
            flush()
            blocks.append(Block(HEADING, h.group(2), level=len(h.group(1))))
            i += 1
            continue
        if (
            line.lstrip().startswith("|")
            and i + 1 < len(lines)
            and re.match(r"^\s*\|?[\s:\-|]+\|?\s*$", lines[i + 1])
        ):
            flush()
            tbl = []
            while i < len(lines) and lines[i].lstrip().startswith("|"):
                tbl.append(lines[i])
                i += 1
            blocks.append(Block(TABLE, "\n".join(tbl)))
            continue
        if not line.strip():
            flush()
        else:
            para.append(line)
        i += 1
    flush()
    return blocks


def _plain_blocks(text: str) -> list[Block]:
    blocks = []
    for part in re.split(r"\n\s*\n", text.replace("\r\n", "\n")):
        part = part.strip()
        if part:
            blocks.append(Block(TEXT, part))
    return blocks


def _csv_block(text: str, ext: str) -> list[Block]:
    sample = text[:4096]
    try:
        dialect = csv.Sniffer().sniff(sample, delimiters=",;\t|")
    except csv.Error:
        dialect = csv.excel_tab if ext == ".tsv" else csv.excel
    rows = []
    for n, row in enumerate(csv.reader(io.StringIO(text), dialect)):
        if n >= MAX_CSV_ROWS:
            break
        rows.append([c.replace("\n", " ").replace("|", "\\|").strip() for c in row])
    if not rows:
        return []
    width = max(len(r) for r in rows)
    rows = [r + [""] * (width - len(r)) for r in rows]
    lines = ["| " + " | ".join(rows[0]) + " |", "|" + "---|" * width]
    lines += ["| " + " | ".join(r) + " |" for r in rows[1:]]
    return [Block(TABLE, "\n".join(lines))]


class PlainExtractor:
    name = "text"

    def extract(self, path: Path, out_dir: Path, opts: ExtractOptions) -> ParsedDocument:
        ext = path.suffix.lower()
        text = _read(path)
        if not text.strip():
            raise ExtractorError("The file is empty.")
        if ext in (".csv", ".tsv"):
            blocks = _csv_block(text, ext)
        elif ext in (".md", ".markdown"):
            blocks = _markdown_blocks(text)
        elif ext in CODE_EXTS or ext == "":
            blocks = [Block(CODE, text, meta={"language": LANGUAGES.get(ext, ext.lstrip("."))})]
        else:
            blocks = _plain_blocks(text)
        return ParsedDocument(blocks=blocks, parser="text", pages=0)
