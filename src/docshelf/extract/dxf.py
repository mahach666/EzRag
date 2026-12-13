"""DXF drawings: every text, title-block attribute and dimension label, plus a rendered picture.

DWG is converted to DXF first when a converter is installed (LibreDWG ``dwg2dxf`` or the free ODA File
Converter, configured with ``DOCSHELF_DWG_CONVERTER``).
"""

from __future__ import annotations

import os
import shutil
import subprocess
import tempfile
from pathlib import Path

from .base import FIGURE, TEXT, Block, ExtractOptions, ExtractorError, ParsedDocument, Unsupported, warn

MAX_ENTITIES_FOR_RENDER = 150_000
TEXT_TYPES = ("TEXT", "MTEXT", "ATTRIB", "ATTDEF", "DIMENSION", "MLEADER", "INSERT")


def find_dwg_converter() -> list[str] | None:
    custom = os.environ.get("DOCSHELF_DWG_CONVERTER")
    if custom and shutil.which(custom):
        return [custom]
    if shutil.which("dwg2dxf"):
        return ["dwg2dxf"]
    return None


def _dwg_to_dxf(path: Path, work: Path) -> Path:
    conv = find_dwg_converter()
    if not conv:
        raise Unsupported(
            "DWG files need a converter. Export the drawing to DXF or PDF in your CAD program, "
            "or install LibreDWG (dwg2dxf) and set DOCSHELF_DWG_CONVERTER."
        )
    target = work / (path.stem + ".dxf")
    try:
        subprocess.run(
            [*conv, "-y", "-o", str(target), str(path)], check=True, capture_output=True, timeout=300
        )
    except (subprocess.SubprocessError, OSError) as e:
        raise ExtractorError(f"DWG conversion failed: {e}") from e
    if not target.exists():
        raise ExtractorError("DWG conversion produced no file.")
    return target


def _entity_texts(entity, depth: int = 0) -> list[tuple[float, float, str]]:
    out: list[tuple[float, float, str]] = []
    kind = entity.dxftype()
    try:
        if kind == "TEXT":
            pos = entity.dxf.insert
            out.append((pos.x, pos.y, entity.dxf.text))
        elif kind == "MTEXT":
            pos = entity.dxf.insert
            out.append((pos.x, pos.y, entity.plain_text()))
        elif kind in ("ATTRIB", "ATTDEF"):
            pos = entity.dxf.insert
            tag = entity.dxf.tag
            value = entity.dxf.text
            if value:
                out.append((pos.x, pos.y, f"{tag}: {value}" if tag else value))
        elif kind == "DIMENSION":
            override = entity.dxf.get("text", "")
            pos = entity.dxf.get("text_midpoint", None) or entity.dxf.get("defpoint", None)
            if override and override != "<>" and pos is not None:
                out.append((pos.x, pos.y, override))
        elif kind == "INSERT":
            pos = entity.dxf.insert
            for attrib in entity.attribs:
                value = attrib.dxf.text
                if value:
                    out.append((pos.x, pos.y, f"{attrib.dxf.tag}: {value}"))
            if depth < 3:
                try:
                    block = entity.block()
                except Exception:
                    block = None
                if block is not None and not entity.dxf.name.startswith("*"):
                    for sub in block:
                        out.extend(_entity_texts(sub, depth + 1))
    except Exception:
        pass
    return out


def read_texts(doc) -> list[str]:
    items: list[tuple[float, float, str]] = []
    for layout in doc.layouts:
        for e in layout:
            if e.dxftype() in TEXT_TYPES:
                items.extend(_entity_texts(e))
    seen: set[str] = set()
    lines: list[str] = []
    # reading order: top to bottom, then left to right
    for _x, _y, text in sorted(items, key=lambda t: (-round(t[1], 0), t[0])):
        clean = " ".join(text.replace("\\P", "\n").split())
        if clean and clean not in seen:
            seen.add(clean)
            lines.append(clean)
    return lines


def render_png(doc, target: Path, dpi: int = 130) -> None:
    import matplotlib

    matplotlib.use("Agg")
    from ezdxf import bbox
    from ezdxf.addons.drawing.matplotlib import qsave

    msp = doc.modelspace()
    ext = bbox.extents(msp, fast=True)
    if not ext.has_data:
        raise ExtractorError("The drawing has no geometry.")
    w, h = ext.size.x or 1.0, ext.size.y or 1.0
    ratio = w / h
    long_side = 14.0
    size = (
        (long_side, max(2.0, long_side / ratio)) if ratio >= 1 else (max(2.0, long_side * ratio), long_side)
    )
    qsave(msp, target, bg="#FFFFFF", fg="#000000", dpi=dpi, size_inches=size)


class DxfExtractor:
    name = "dxf"

    def extract(self, path: Path, out_dir: Path, opts: ExtractOptions) -> ParsedDocument:
        import ezdxf
        from ezdxf import recover

        ext = path.suffix.lower()
        out_dir.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory() as tmp:
            src = _dwg_to_dxf(path, Path(tmp)) if ext == ".dwg" else path
            try:
                doc = ezdxf.readfile(str(src))
            except Exception:
                try:
                    doc, _auditor = recover.readfile(str(src))
                except Exception as e:  # noqa: BLE001
                    raise ExtractorError(f"DXF cannot be read: {e}") from e

            warnings: list[dict] = []
            blocks: list[Block] = []
            lines = read_texts(doc)
            if lines:
                blocks.append(Block(TEXT, "\n".join(lines)))
            else:
                warnings.append(warn("dxf_no_text", "No text found in the drawing."))
            layers = sorted({la.dxf.name for la in doc.layers if not la.dxf.name.startswith("*")})
            if layers:
                blocks.append(Block(TEXT, "Слои чертежа / drawing layers: " + ", ".join(layers[:80])))

            count = len(doc.modelspace())
            if count > MAX_ENTITIES_FOR_RENDER:
                warnings.append(
                    warn(
                        "dxf_big", f"The drawing has {count} objects: the picture was not rendered.", n=count
                    )
                )
            else:
                target = out_dir / "drawing.png"
                try:
                    render_png(doc, target)
                    blocks.append(Block(FIGURE, "", image="drawing.png", meta={"drawing": True}))
                except Exception as e:  # noqa: BLE001
                    warnings.append(
                        warn(
                            "dxf_render_failed",
                            f"The drawing could not be rendered as a picture: {e}",
                            e=str(e)[:200],
                        )
                    )
        if not blocks:
            raise ExtractorError("Nothing could be read from the drawing.")
        return ParsedDocument(blocks=blocks, parser="dxf", pages=1, warnings=warnings)
