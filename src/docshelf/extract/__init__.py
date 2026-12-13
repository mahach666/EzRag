"""Pick the right reader for each file and normalise the result into blocks."""

from __future__ import annotations

import shutil
from pathlib import Path

from PIL import Image, ImageOps

from .base import (
    CODE_EXTS,
    DOCLING_EXTS,
    DRAWING_EXTS,
    FIGURE,
    IMAGE_EXTS,
    LEGACY_OFFICE,
    PLAIN_EXTS,
    Block,
    ExtractOptions,
    ExtractorError,
    ParsedDocument,
    Unsupported,
    warn,
)
from .docling_client import DoclingExtractor, docling_installed
from .dxf import DxfExtractor, find_dwg_converter
from .office import convert_legacy, soffice_path
from .pdf_simple import SimplePdfExtractor
from .plain import PlainExtractor, looks_like_text

__all__ = ["ExtractorHub", "capabilities", "ExtractOptions", "ExtractorError", "Unsupported"]


def capabilities() -> dict:
    return {
        "docling": docling_installed(),
        "libreoffice": bool(soffice_path()),
        "tesseract": bool(shutil.which("tesseract")),
        "dwg_converter": bool(find_dwg_converter()),
    }


class ExtractorHub:
    def __init__(self) -> None:
        self.docling = DoclingExtractor()
        self.plain = PlainExtractor()
        self.simple_pdf = SimplePdfExtractor()
        self.dxf = DxfExtractor()

    def close(self) -> None:
        self.docling.close()

    def extract(
        self, path: Path, out_dir: Path, opts: ExtractOptions, name: str | None = None
    ) -> ParsedDocument:
        ext = (Path(name).suffix if name else path.suffix).lower()
        out_dir.mkdir(parents=True, exist_ok=True)

        if ext in LEGACY_OFFICE:
            converted = convert_legacy(path, out_dir / "_converted")
            parsed = self.docling.extract(converted, out_dir, opts)
            parsed.warnings.append(
                warn("legacy_converted", f"Converted from {ext} with LibreOffice.", ext=ext)
            )
            return parsed
        if ext in IMAGE_EXTS:
            return self._image(path, out_dir, opts)
        if ext == ".pdf":
            return self._pdf(path, out_dir, opts)
        if ext in DRAWING_EXTS:
            return self.dxf.extract(path, out_dir, opts)
        if ext in DOCLING_EXTS:
            return self.docling.extract(path, out_dir, opts)
        if ext in PLAIN_EXTS or ext in CODE_EXTS or ext == "" or looks_like_text(path):
            return self.plain.extract(path, out_dir, opts)
        raise Unsupported(f"Unsupported file type {ext or '(no extension)'}.")

    # -- PDFs -----------------------------------------------------------------
    def _pdf(self, path: Path, out_dir: Path, opts: ExtractOptions) -> ParsedDocument:
        if docling_installed():
            try:
                return self.docling.extract(path, out_dir, opts)
            except ExtractorError as e:
                fallback = self.simple_pdf.extract(path, out_dir, opts)
                fallback.warnings.append(
                    warn(
                        "docling_failed",
                        f"Full document analysis failed ({e}); fell back to the text layer.",
                        e=str(e)[:200],
                    )
                )
                return fallback
        return self.simple_pdf.extract(path, out_dir, opts)

    # -- images ---------------------------------------------------------------
    def _image(self, path: Path, out_dir: Path, opts: ExtractOptions) -> ParsedDocument:
        try:
            with Image.open(path) as im:
                im.seek(0)
                im = ImageOps.exif_transpose(im)
                if im.mode not in ("RGB", "L"):
                    bg = Image.new("RGB", im.size, "white")
                    rgba = im.convert("RGBA")
                    bg.paste(rgba, mask=rgba.split()[-1])
                    im = bg
                if max(im.size) > 4000:
                    im.thumbnail((4000, 4000))
                im.convert("RGB").save(out_dir / "original.jpg", "JPEG", quality=90)
        except Exception as e:  # noqa: BLE001
            raise ExtractorError(f"The image cannot be opened: {e}") from e

        blocks: list[Block] = []
        warnings: list[dict] = []
        parser = "image"
        if docling_installed():
            try:
                parsed = self.docling.extract(path, out_dir, opts)
                blocks.extend(b for b in parsed.blocks if b.type != FIGURE)
                parser = "docling"
                warnings.extend(parsed.warnings)
            except ExtractorError as e:
                warnings.append(warn("ocr_failed", f"Text recognition failed: {e}", e=str(e)[:200]))
        else:
            warnings.append(warn("ocr_missing", "Text recognition (OCR) is not available."))
        blocks.append(Block(FIGURE, "", page=1, image="original.jpg", meta={"whole_image": True}))
        return ParsedDocument(blocks=blocks, parser=parser, pages=1, warnings=warnings)
