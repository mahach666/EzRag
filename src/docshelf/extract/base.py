"""Common model for extracted documents and the extractor registry."""

from __future__ import annotations

import json
import mimetypes
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Protocol

# Block types produced by extractors.
HEADING = "heading"
TEXT = "text"
TABLE = "table"
CODE = "code"
FIGURE = "figure"  # a picture / drawing / diagram; `image` is a path relative to the output dir
PAGE_IMAGE = "page_image"  # a whole page that has no readable text (scan): `image` holds its render


def warn(code: str, text: str, **args) -> dict:
    """A note shown next to a file. ``code`` lets the web UI show it in the user's language."""
    return {"code": code, "text": text, "args": args}


@dataclass
class Block:
    type: str
    text: str = ""
    level: int = 0  # headings: 1..6
    page: int | None = None
    image: str = ""  # relative path under the file's derived directory
    meta: dict = field(default_factory=dict)


@dataclass
class ParsedDocument:
    blocks: list[Block]
    parser: str
    pages: int = 0
    warnings: list[dict] = field(default_factory=list)

    def to_json(self) -> str:
        return json.dumps(asdict(self), ensure_ascii=False)

    @staticmethod
    def from_json(raw: str) -> ParsedDocument:
        data = json.loads(raw)
        return ParsedDocument(
            blocks=[Block(**b) for b in data["blocks"]],
            parser=data["parser"],
            pages=data.get("pages", 0),
            warnings=[w if isinstance(w, dict) else warn("", str(w)) for w in data.get("warnings", [])],
        )


@dataclass
class ExtractOptions:
    ocr_engine: str = "auto"
    ocr_languages: str = "rus,eng"
    force_ocr: bool = False
    timeout: int = 1200


class ExtractorError(Exception):
    """The file could not be read; the message is shown to the user."""


class Unsupported(ExtractorError):
    """Nothing here knows how to read this kind of file."""


class Extractor(Protocol):
    name: str

    def extract(self, path: Path, out_dir: Path, opts: ExtractOptions) -> ParsedDocument: ...


IMAGE_EXTS = {".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp", ".gif", ".webp"}
PLAIN_EXTS = {".txt", ".log", ".md", ".markdown", ".rst", ".csv", ".tsv"}
CODE_EXTS = {
    ".py",
    ".cs",
    ".csproj",
    ".sln",
    ".js",
    ".mjs",
    ".ts",
    ".tsx",
    ".jsx",
    ".java",
    ".kt",
    ".go",
    ".rs",
    ".c",
    ".h",
    ".cpp",
    ".hpp",
    ".cc",
    ".sql",
    ".sh",
    ".bash",
    ".ps1",
    ".bat",
    ".cmd",
    ".json",
    ".jsonl",
    ".yaml",
    ".yml",
    ".toml",
    ".ini",
    ".cfg",
    ".conf",
    ".xml",
    ".xaml",
    ".config",
    ".props",
    ".targets",
    ".css",
    ".scss",
    ".lua",
    ".php",
    ".rb",
    ".swift",
    ".dart",
    ".vb",
    ".bas",
    ".pas",
    ".dpr",
    ".r",
    ".m",
    ".gradle",
    ".cmake",
    ".dockerfile",
    ".proto",
    ".graphql",
    ".razor",
    ".cshtml",
    ".vue",
    ".svelte",
}
DOCLING_EXTS = {
    ".pdf",
    ".docx",
    ".pptx",
    ".xlsx",
    ".html",
    ".htm",
    ".xhtml",
    ".epub",
    ".adoc",
    ".asciidoc",
    ".tex",
    ".latex",
    ".vtt",
} | IMAGE_EXTS
LEGACY_OFFICE = {
    ".doc": "docx",
    ".dot": "docx",
    ".rtf": "docx",
    ".odt": "docx",
    ".wpd": "docx",
    ".xls": "xlsx",
    ".xlsm": "xlsx",
    ".ods": "xlsx",
    ".ppt": "pptx",
    ".pps": "pptx",
    ".odp": "pptx",
}
DRAWING_EXTS = {".dxf", ".dwg"}


def guess_kind(ext: str) -> str:
    ext = ext.lower()
    if ext in IMAGE_EXTS:
        return "image"
    if ext in DRAWING_EXTS:
        return "drawing"
    if ext in CODE_EXTS:
        return "code"
    if ext in PLAIN_EXTS:
        return "text"
    if ext == ".pdf":
        return "pdf"
    if ext in DOCLING_EXTS or ext in LEGACY_OFFICE:
        return "document"
    return "other"


def mime_for(name: str) -> str:
    return mimetypes.guess_type(name)[0] or "application/octet-stream"
