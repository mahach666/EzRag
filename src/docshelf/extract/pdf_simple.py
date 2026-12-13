"""Light PDF reading with pypdfium2: text layer per page, page rendering. Used as a fallback and for page images."""

from __future__ import annotations

import io
from pathlib import Path

import pypdfium2 as pdfium

from .base import HEADING, PAGE_IMAGE, TEXT, Block, ExtractOptions, ExtractorError, ParsedDocument, warn

POOR_PAGE_CHARS = 30


def render_page(path: Path, page_no: int, dpi: int = 150, max_side: int = 2200) -> bytes:
    """Render a 1-based page to JPEG bytes."""
    pdf = pdfium.PdfDocument(str(path))
    try:
        if page_no < 1 or page_no > len(pdf):
            raise ExtractorError(f"The document has {len(pdf)} pages.")
        page = pdf[page_no - 1]
        bitmap = page.render(scale=dpi / 72)
        img = bitmap.to_pil().convert("RGB")
        if max(img.size) > max_side:
            img.thumbnail((max_side, max_side))
        buf = io.BytesIO()
        img.save(buf, "JPEG", quality=85)
        return buf.getvalue()
    finally:
        pdf.close()


def page_count(path: Path) -> int:
    pdf = pdfium.PdfDocument(str(path))
    try:
        return len(pdf)
    finally:
        pdf.close()


def page_text_lengths(path: Path) -> list[int]:
    pdf = pdfium.PdfDocument(str(path))
    try:
        out = []
        for page in pdf:
            tp = page.get_textpage()
            out.append(len(tp.get_text_range().strip()))
            tp.close()
        return out
    finally:
        pdf.close()


class SimplePdfExtractor:
    """Text layer only; scanned pages become PAGE_IMAGE blocks for the vision model."""

    name = "pdf-text-layer"

    def extract(self, path: Path, out_dir: Path, opts: ExtractOptions) -> ParsedDocument:
        try:
            pdf = pdfium.PdfDocument(str(path))
        except Exception as e:  # noqa: BLE001
            raise ExtractorError(f"PDF cannot be opened: {e}") from e
        blocks: list[Block] = []
        try:
            for i, page in enumerate(pdf, start=1):
                tp = page.get_textpage()
                text = tp.get_text_range().strip()
                tp.close()
                if len(text) >= POOR_PAGE_CHARS:
                    for para in [p.strip() for p in text.replace("\r\n", "\n").split("\n\n") if p.strip()]:
                        blocks.append(Block(TEXT, para, page=i))
                else:
                    rel = f"pages/p{i}.jpg"
                    target = out_dir / rel
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_bytes(render_page(path, i))
                    blocks.append(Block(PAGE_IMAGE, text, page=i, image=rel))
            pages = len(pdf)
        finally:
            pdf.close()
        if not blocks:
            raise ExtractorError("The PDF has no pages.")
        notes = [
            warn("simple_pdf", "Read with the simple text layer reader (no layout analysis, tables or OCR).")
        ]
        return ParsedDocument(blocks=blocks, parser=self.name, pages=pages, warnings=notes)


__all__ = ["SimplePdfExtractor", "render_page", "page_count", "page_text_lengths", "HEADING"]
