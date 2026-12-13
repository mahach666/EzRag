"""Docling worker process.

Runs as ``python -m docshelf.extract.docling_worker``: reads one JSON request per line from stdin and
answers one JSON line on the real stdout.  Isolating Docling in a child process keeps its memory and
crashes away from the server and lets the server enforce a per-file timeout.
"""

from __future__ import annotations

import json
import os
import shutil
import sys
import traceback
from pathlib import Path

from .base import CODE, FIGURE, HEADING, TABLE, TEXT, Block, ParsedDocument

_converter_cache: dict[tuple, object] = {}


def _ocr_options(engine: str, languages: str, force: bool):
    from docling.datamodel import pipeline_options as po

    langs = [x.strip() for x in languages.replace(";", ",").split(",") if x.strip()]
    mode = po.OcrMode.FULL_PAGE if force else po.OcrMode.DEFAULT
    if engine == "auto":
        engine = "tesseract" if shutil.which("tesseract") else "rapidocr"
    if engine == "tesseract":
        return po.TesseractCliOcrOptions(
            lang=langs or ["rus", "eng"], mode=mode, replace_broken_text_layer=True
        )
    iso = {"rus": "iso:ru", "eng": "iso:en", "ru": "iso:ru", "en": "iso:en"}
    mapped = [iso.get(x, x) for x in langs] or ["iso:ru", "iso:en"]
    if engine == "easyocr":
        return po.EasyOcrOptions(lang=mapped, mode=mode, replace_broken_text_layer=True)
    return po.RapidOcrOptions(lang=mapped, mode=mode, replace_broken_text_layer=True)


def _converter(engine: str, languages: str, force: bool):
    key = (engine, languages, force)
    if key in _converter_cache:
        return _converter_cache[key]
    from docling.datamodel.base_models import InputFormat
    from docling.datamodel.pipeline_options import PdfPipelineOptions
    from docling.document_converter import DocumentConverter, ImageFormatOption, PdfFormatOption

    opts = PdfPipelineOptions()
    opts.do_table_structure = True
    opts.generate_picture_images = True
    opts.images_scale = 2.0
    if engine == "off":
        opts.do_ocr = False
    else:
        opts.do_ocr = True
        opts.ocr_options = _ocr_options(engine, languages, force)
    conv = DocumentConverter(
        format_options={
            InputFormat.PDF: PdfFormatOption(pipeline_options=opts),
            InputFormat.IMAGE: ImageFormatOption(pipeline_options=opts),
        }
    )
    _converter_cache[key] = conv
    return conv


def _save_picture(item, doc, out_dir: Path, n: int, page: int | None) -> str:
    try:
        img = item.get_image(doc)
    except Exception:
        img = None
    if img is None:
        return ""
    rel = f"figures/p{page or 0}_{n}.png"
    target = out_dir / rel
    target.parent.mkdir(parents=True, exist_ok=True)
    img.save(target, "PNG")
    return rel


def to_blocks(doc, out_dir: Path) -> ParsedDocument:
    from docling_core.types.doc import (
        CodeItem,
        FormulaItem,
        ListItem,
        PictureItem,
        SectionHeaderItem,
        TableItem,
        TitleItem,
    )

    blocks: list[Block] = []
    warnings: list[str] = []
    pending_list: list[str] = []
    list_page: int | None = None
    pic_n = 0

    def flush_list() -> None:
        nonlocal pending_list, list_page
        if pending_list:
            blocks.append(Block(TEXT, "\n".join(pending_list), page=list_page))
        pending_list, list_page = [], None

    for item, _level in doc.iterate_items():
        page = item.prov[0].page_no if getattr(item, "prov", None) else None
        label = str(getattr(getattr(item, "label", ""), "value", getattr(item, "label", "")))
        if isinstance(item, ListItem):
            if not pending_list:
                list_page = page
            marker = (getattr(item, "marker", "") or "-").strip() or "-"
            pending_list.append(f"{marker} {item.text}".strip())
            continue
        flush_list()
        if isinstance(item, TitleItem):
            blocks.append(Block(HEADING, item.text, level=1, page=page))
        elif isinstance(item, SectionHeaderItem):
            blocks.append(Block(HEADING, item.text, level=min(6, int(item.level) + 1), page=page))
        elif isinstance(item, TableItem):
            try:
                md = item.export_to_markdown(doc=doc)
            except Exception:
                md = ""
            if md.strip():
                caption = ""
                try:
                    caption = item.caption_text(doc)
                except Exception:
                    pass
                blocks.append(Block(TABLE, md, page=page, meta={"caption": caption} if caption else {}))
        elif isinstance(item, PictureItem):
            pic_n += 1
            caption = ""
            try:
                caption = item.caption_text(doc)
            except Exception:
                pass
            rel = _save_picture(item, doc, out_dir, pic_n, page)
            blocks.append(
                Block(FIGURE, caption, page=page, image=rel, meta={"caption": caption} if caption else {})
            )
        elif isinstance(item, CodeItem):
            blocks.append(Block(CODE, item.text, page=page))
        elif isinstance(item, FormulaItem):
            if item.text.strip():
                blocks.append(Block(TEXT, f"$${item.text}$$", page=page))
        elif hasattr(item, "text"):
            if label in ("page_header", "page_footer", "caption"):
                continue
            if item.text.strip():
                blocks.append(Block(TEXT, item.text, page=page))
    flush_list()
    pages = len(doc.pages) if getattr(doc, "pages", None) else 0
    if not pages:
        pages = max((b.page or 0 for b in blocks), default=0)
    return ParsedDocument(blocks=blocks, parser="docling", pages=pages, warnings=warnings)


def convert(path: str, out_dir: str, opts: dict) -> dict:
    out = Path(out_dir)
    out.mkdir(parents=True, exist_ok=True)
    conv = _converter(
        opts.get("ocr_engine", "auto"), opts.get("ocr_languages", "rus,eng"), bool(opts.get("force_ocr"))
    )
    result = conv.convert(path, raises_on_error=True)
    parsed = to_blocks(result.document, out)
    (out / "blocks.json").write_text(parsed.to_json(), "utf-8")
    return {"ok": True, "blocks": str(out / "blocks.json")}


def main() -> None:
    proto = sys.stdout
    sys.stdout = sys.stderr  # libraries may print; the protocol uses the real stdout only
    os.environ.setdefault("TOKENIZERS_PARALLELISM", "false")
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
            if req.get("cmd") == "ping":
                reply = {"ok": True}
            else:
                reply = convert(req["path"], req["out"], req.get("opts", {}))
        except Exception as e:  # noqa: BLE001 - report everything to the parent
            reply = {
                "ok": False,
                "error": f"{type(e).__name__}: {e}",
                "trace": traceback.format_exc()[-1500:],
            }
        proto.write(json.dumps(reply, ensure_ascii=False) + "\n")
        proto.flush()


if __name__ == "__main__":
    main()
