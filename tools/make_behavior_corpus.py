"""Generates the documents of the behaviour tests (tests/behavior/corpus) and tests/behavior/cases.json.

    pip install -r tools/requirements.txt          # also needs LibreOffice for .doc .xls .ppt .odt .rtf
    python tools/make_behavior_corpus.py [--out tests/behavior] [--dwg-tool PATH]

The content comes from tests/behavior/cases.py. Output is deterministic (fixed seeds), so the generated files are
checked in and a re-run only changes them when the cases change.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import random
import shlex
import shutil
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path
from xml.sax.saxutils import escape

from PIL import Image, ImageDraw

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(ROOT / "tests" / "behavior"))

import cases as C  # noqa: E402
import make_corpus as MC  # noqa: E402  (fonts, scan degradation, photo effect, soffice helper)

FILLER_EN = [
    "This document applies to all employees and subcontractors who work at Veltrane Marine Works sites.",
    "Questions about this document go to the Quality Office; changes are made only through document control.",
    "Copies printed from the intranet are uncontrolled unless they carry the stamp of Document Control.",
    "The document owner reviews the content once a year and after every significant incident.",
    "Terms in capital letters are defined in the glossary of the integrated management system.",
    "Records created under this document are kept in the shared project workspace.",
    "Training on this document is part of the induction of new starters and is repeated every two years.",
    "The yard operates three shifts; the day shift starts at 07:00 and the evening shift at 15:00.",
    "Visitors are escorted at all times and wear the visitor badge issued at the gate.",
    "Suppliers are assessed once a year; the assessment sheet is kept by Procurement.",
    "Hazards found on site are reported through the safety desk, not through the ticket queues.",
    "Work instructions for individual trades are listed in the annex and are not repeated here.",
]
FILLER_RU = [
    "Документ распространяется на всех сотрудников и подрядчиков, работающих на площадках компании.",
    "Вопросы по документу направляют в отдел качества; изменения вносятся только через управление документацией.",
    "Распечатанные копии являются неконтролируемыми, если на них нет штампа отдела документации.",
    "Владелец документа пересматривает его раз в год и после каждого серьёзного происшествия.",
]


def filler(path: str, index: int, lang: str) -> str:
    pool = FILLER_RU if lang == "ru" else FILLER_EN
    rnd = random.Random(f"{path}#{index}")
    a, b = rnd.sample(range(len(pool)), 2)
    return pool[a] + " " + pool[b]


def expand(d: dict) -> list[tuple]:
    """Blocks with the ("filler", n) markers replaced by paragraphs."""
    out: list[tuple] = []
    k = 0
    for b in d["blocks"]:
        if b[0] == "filler":
            for _ in range(b[1]):
                out.append(("p", filler(d["path"], k, d["lang"])))
                k += 1
        else:
            out.append(b)
    return out


# --------------------------------------------------------------------------- pictures used inside documents


def draw_window(title: str, lines: list[str], size=(1100, 640)) -> Image.Image:
    im = Image.new("RGB", size, (245, 246, 248))
    d = ImageDraw.Draw(im)
    d.rectangle((0, 0, size[0], 54), fill=(38, 70, 120))
    d.text((20, 10), title, fill="white", font=MC.font(30, True))
    y = 90
    for line in lines:
        bold = line.startswith("Closing code")
        if line.startswith("[x]") or line.startswith("[ ]"):
            d.rectangle((30, y + 4, 62, y + 36), outline=(60, 60, 60), width=3)
            if line.startswith("[x]"):
                d.line((36, y + 20, 46, y + 32, 60, y + 8), fill=(30, 130, 60), width=5)
            d.text((82, y), line[4:], fill=(30, 30, 30), font=MC.font(32))
        else:
            d.text((30, y), line, fill=(20, 20, 20), font=MC.font(36, bold))
        y += 62
    return im


def picture(key: str) -> Image.Image:
    if key == "spare_kits":
        im = Image.new("L", (1500, 520), 252)
        d = ImageDraw.Draw(im)
        d.text((24, 14), "Table 7 - Spare kits per engine type", fill=0, font=MC.font(40, True))
        MC.draw_table(
            d,
            [
                ("Engine type", "Spare kit code", "Price, EUR"),
                ("ENG-61", "SK-4410-A", "380"),
                ("ENG-77", "SK-5530-B", "640"),
                ("ENG-82", "SK-5601-C", "715"),
                ("ENG-90", "SK-6120-A", "880"),
            ],
            24,
            80,
            [440, 560, 400],
            72,
            38,
        )
        return im.convert("RGB")
    if key == "close_checklist":
        return draw_window(
            "Finance portal - Month-end close",
            [
                "[x] Accruals posted",
                "[x] Intercompany balances matched",
                "[x] Bank reconciliation signed",
                "Closing code: LANTERN-52",
                "[ ] Controller sign-off",
            ],
        )
    raise KeyError(key)


# --------------------------------------------------------------------------- scans, photos, diagrams


def render_pages(blocks: list[tuple], size=(1654, 2339), fsize=40, margin=140) -> list[Image.Image]:
    pages: list[Image.Image] = []
    im = Image.new("L", size, 250)
    d = ImageDraw.Draw(im)
    y = margin
    width = size[0] - 2 * margin

    def newpage() -> None:
        nonlocal im, d, y
        pages.append(im)
        im = Image.new("L", size, 250)
        d = ImageDraw.Draw(im)
        y = margin

    for b in blocks:
        kind = b[0]
        if kind in ("h1", "h2", "p", "note"):
            fnt = MC.font(int(fsize * 1.3), True) if kind == "h1" else MC.font(int(fsize * 1.1), kind == "h2") if kind == "h2" else MC.font(fsize)
            for line in MC.wrap_lines(d, b[1], fnt, width):
                if y > size[1] - margin * 1.5:
                    newpage()
                d.text((margin, y), line, fill=20, font=fnt)
                y += int(fsize * 1.55)
            y += int(fsize * 0.5)
        elif kind == "table":
            rows = b[1]
            fnt = MC.font(fsize)
            cols = len(rows[0])
            widths = [
                max(int(d.textlength(str(r[c]), font=fnt)) for r in rows) + 60 for c in range(cols)
            ]
            if y + len(rows) * (fsize * 2) > size[1] - margin:
                newpage()
            MC.draw_table(d, [tuple(r) for r in rows], margin, y, widths, int(fsize * 1.9), fsize)
            y += len(rows) * int(fsize * 1.9) + int(fsize * 0.8)
    pages.append(im)
    return pages


def scan_pages(d: dict) -> list[Image.Image]:
    opts = d.get("scan", {})
    pages = render_pages(expand(d))
    return [
        MC.degrade(p, opts.get("angle", 0.5), opts.get("noise", 0.01), opts.get("blur", 0.5), opts.get("seed", 1) + i)
        for i, p in enumerate(pages)
    ]


def photo_image(d: dict) -> Image.Image:
    im = Image.new("RGB", (1500, 1050), (250, 247, 236))
    dr = ImageDraw.Draw(im)
    y = 60
    colours = {"red": (200, 30, 30), "green": (30, 150, 60), "blue": (30, 80, 190), "white": (235, 235, 235)}
    for b in d["blocks"]:
        if b[0] == "h1":
            dr.text((70, y), b[1], fill=(20, 20, 20), font=MC.font(84, True))
            y += 150
        elif b[0] == "swatch":
            dr.rectangle((70, y, 190, y + 100), fill=colours[b[1]], outline=(20, 20, 20), width=5)
            dr.text((230, y + 6), b[2], fill=(20, 20, 20), font=MC.font(64, True))
            y += 150
        elif b[0] in ("p", "note"):
            dr.text((70, y), b[1], fill=(30, 30, 30), font=MC.font(58))
            y += 100
    return MC.photo_effect(im)


def arrow(dr: ImageDraw.ImageDraw, p: tuple[int, int], q: tuple[int, int], width=8) -> None:
    import math

    dr.line((p, q), fill=(30, 30, 30), width=width)
    ang = math.atan2(q[1] - p[1], q[0] - p[0])
    for da in (2.7, -2.7):
        dr.line((q, (q[0] + 44 * math.cos(ang + da), q[1] + 44 * math.sin(ang + da))), fill=(30, 30, 30), width=width)


def diagram_image() -> Image.Image:
    im = Image.new("RGB", (1600, 1100), (255, 255, 255))
    dr = ImageDraw.Draw(im)
    dr.text((60, 30), "Tank T-12 isolation", fill=(20, 20, 20), font=MC.font(64, True))
    dr.text((60, 120), "Follow the arrows.", fill=(60, 60, 60), font=MC.font(42))
    dr.ellipse((70, 230, 330, 370), fill=(60, 160, 90), outline=(20, 20, 20), width=5)
    dr.text((118, 276), "START", fill="white", font=MC.font(44, True))

    def box(x: int, y: int, label: str) -> None:
        dr.rounded_rectangle((x, y, x + 420, y + 140), radius=18, fill=(225, 236, 250), outline=(20, 20, 20), width=5)
        dr.text((x + 40, y + 40), label, fill=(20, 20, 20), font=MC.font(54, True))

    box(60, 760, "Close V7")  # first, bottom left
    box(1000, 230, "Close V3")  # second, top right
    box(1000, 760, "Open V11")  # third, bottom right
    arrow(dr, (200, 372), (200, 758))
    arrow(dr, (484, 790), (998, 330))
    arrow(dr, (1210, 372), (1210, 758))
    return im


# --------------------------------------------------------------------------- renderers by format


def html_body(blocks: list[tuple], d: dict, images: dict[str, str] | None = None) -> str:
    out: list[str] = []
    for b in blocks:
        k = b[0]
        if k == "h1":
            out.append(f"<h1>{escape(b[1])}</h1>")
        elif k == "h2":
            out.append(f"<h2>{escape(b[1])}</h2>")
        elif k == "p":
            out.append(f"<p>{escape(b[1])}</p>")
        elif k == "note":
            out.append(f"<p><em>{escape(b[1])}</em></p>")
        elif k in ("ul", "ol"):
            out.append(f"<{k}>" + "".join(f"<li>{escape(x)}</li>" for x in b[1]) + f"</{k}>")
        elif k == "table":
            rows = b[1]
            head = "".join(f"<th>{escape(str(c))}</th>" for c in rows[0])
            body = "".join("<tr>" + "".join(f"<td>{escape(str(c))}</td>" for c in r) + "</tr>" for r in rows[1:])
            out.append(f"<table border=\"1\"><tr>{head}</tr>{body}</table>")
    return "\n".join(out)


def write_html(path: Path, d: dict) -> None:
    title = next((b[1] for b in d["blocks"] if b[0] == "h1"), "Document")
    path.write_text(
        f'<!doctype html><html lang="{d["lang"]}"><head><meta charset="utf-8"><title>{escape(title)}</title>'
        f"<style>body{{font-family:Arial,sans-serif;max-width:46em;margin:2em auto}}</style></head><body>\n"
        + html_body(expand(d), d)
        + "\n</body></html>\n",
        encoding="utf-8",
    )


def write_md(path: Path, d: dict) -> None:
    lines: list[str] = []
    for b in expand(d):
        k = b[0]
        if k == "h1":
            lines += [f"# {b[1]}", ""]
        elif k == "h2":
            lines += [f"## {b[1]}", ""]
        elif k in ("p", "note"):
            lines += [b[1], ""]
        elif k == "ul":
            lines += [f"- {x}" for x in b[1]] + [""]
        elif k == "ol":
            lines += [f"{i}. {x}" for i, x in enumerate(b[1], 1)] + [""]
        elif k == "table":
            rows = b[1]
            lines.append("| " + " | ".join(map(str, rows[0])) + " |")
            lines.append("| " + " | ".join("---" for _ in rows[0]) + " |")
            lines += ["| " + " | ".join(map(str, r)) + " |" for r in rows[1:]]
            lines.append("")
    path.write_text("\n".join(lines), encoding="utf-8")


def write_txt(path: Path, d: dict) -> None:
    lines: list[str] = []
    for b in expand(d):
        k = b[0]
        if k in ("h1", "h2"):
            lines += [b[1].upper() if k == "h1" else b[1], ""]
        elif k in ("p", "note"):
            lines += [b[1], ""]
        elif k in ("ul", "ol"):
            lines += [f"- {x}" for x in b[1]] + [""]
        elif k == "table":
            lines += [" | ".join(map(str, r)) for r in b[1]] + [""]
    path.write_text("\n".join(lines), encoding="utf-8")


def write_docx(path: Path, d: dict, with_pictures: bool = False) -> None:
    from docx import Document
    from docx.shared import Cm

    doc = Document()
    tmp = Path(tempfile.mkdtemp())
    for b in expand(d):
        k = b[0]
        if k == "h1":
            doc.add_heading(b[1], level=1)
        elif k == "h2":
            doc.add_heading(b[1], level=2)
        elif k == "p":
            doc.add_paragraph(b[1])
        elif k == "note":
            doc.add_paragraph().add_run(b[1]).italic = True
        elif k in ("ul", "ol"):
            for x in b[1]:
                doc.add_paragraph(x, style="List Bullet" if k == "ul" else "List Number")
        elif k == "table":
            rows = b[1]
            t = doc.add_table(rows=len(rows), cols=len(rows[0]))
            t.style = "Table Grid"
            for r, row in enumerate(rows):
                for c, v in enumerate(row):
                    t.cell(r, c).text = str(v)
        elif k == "img":
            img = tmp / f"{b[1]}.png"
            picture(b[1]).save(img)
            doc.add_picture(str(img), width=Cm(14))
    doc.save(str(path))
    shutil.rmtree(tmp, ignore_errors=True)


def write_xlsx(path: Path, d: dict) -> None:
    from openpyxl import Workbook
    from openpyxl.styles import Font

    wb = Workbook()
    first = True
    for name, rows in d["blocks"].items() if isinstance(d["blocks"], dict) else []:
        ws = wb.active if first else wb.create_sheet()
        first = False
        ws.title = name
        for r, row in enumerate(rows, 1):
            ws.append(row)
            if r == 1:
                for cell in ws[1]:
                    cell.font = Font(bold=True)
        for col in ws.columns:
            ws.column_dimensions[col[0].column_letter].width = min(70, max(len(str(c.value or "")) for c in col) + 2)
    wb.save(str(path))


def write_pptx(path: Path, d: dict) -> None:
    from pptx import Presentation
    from pptx.util import Inches, Pt

    prs = Presentation()
    for b in d["blocks"]:
        if b[0] == "slide":
            slide = prs.slides.add_slide(prs.slide_layouts[1])
            slide.shapes.title.text = b[1]
            slide.placeholders[1].text = "\n".join(b[2])
        elif b[0] == "slide_table":
            slide = prs.slides.add_slide(prs.slide_layouts[5])
            slide.shapes.title.text = b[1]
            rows = b[2]
            shape = slide.shapes.add_table(len(rows), len(rows[0]), Inches(0.5), Inches(1.8), Inches(9), Inches(0.6 * len(rows)))
            for r, row in enumerate(rows):
                for c, v in enumerate(row):
                    cell = shape.table.cell(r, c)
                    cell.text = str(v)
                    for p in cell.text_frame.paragraphs:
                        for run in p.runs:
                            run.font.size = Pt(16)
    prs.save(str(path))


def write_pdf(path: Path, d: dict, with_pictures: bool = False) -> None:
    from reportlab.lib import colors
    from reportlab.lib.pagesizes import A4
    from reportlab.lib.styles import ParagraphStyle
    from reportlab.lib.utils import ImageReader
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont
    from reportlab.platypus import Image as RLImage
    from reportlab.platypus import Paragraph, SimpleDocTemplate, Spacer, Table, TableStyle

    pdfmetrics.registerFont(TTFont("F", MC.FONT))
    pdfmetrics.registerFont(TTFont("FB", MC.FONT_BOLD))
    h1 = ParagraphStyle("h1", fontName="FB", fontSize=16, leading=22, spaceAfter=10)
    h2 = ParagraphStyle("h2", fontName="FB", fontSize=13, leading=18, spaceBefore=10, spaceAfter=6)
    p = ParagraphStyle("p", fontName="F", fontSize=11, leading=16, spaceAfter=6)
    story: list = []
    tmp = Path(tempfile.mkdtemp())
    for b in expand(d):
        k = b[0]
        if k == "h1":
            story.append(Paragraph(escape(b[1]), h1))
        elif k == "h2":
            story.append(Paragraph(escape(b[1]), h2))
        elif k in ("p", "note"):
            story.append(Paragraph(escape(b[1]), p))
        elif k in ("ul", "ol"):
            for x in b[1]:
                story.append(Paragraph("- " + escape(x), p))
        elif k == "table":
            rows = [[str(c) for c in r] for r in b[1]]
            tb = Table(rows, colWidths=[470 // len(rows[0])] * len(rows[0]))
            tb.setStyle(
                TableStyle(
                    [
                        ("FONT", (0, 0), (-1, -1), "F", 10),
                        ("FONT", (0, 0), (-1, 0), "FB", 10),
                        ("GRID", (0, 0), (-1, -1), 0.6, colors.black),
                        ("BACKGROUND", (0, 0), (-1, 0), colors.lightgrey),
                    ]
                )
            )
            story += [Spacer(1, 6), tb, Spacer(1, 8)]
        elif k == "img":
            img = tmp / f"{b[1]}.png"
            picture(b[1]).save(img)
            w, h = ImageReader(str(img)).getSize()
            story.append(RLImage(str(img), width=470, height=470 * h / w))
    title = next((b[1] for b in d["blocks"] if b[0] == "h1"), "Document")
    SimpleDocTemplate(str(path), pagesize=A4, leftMargin=60, rightMargin=60, topMargin=60, bottomMargin=60, title=title).build(story)
    shutil.rmtree(tmp, ignore_errors=True)


def write_epub(path: Path, d: dict) -> None:
    blocks = expand(d)
    title = next((b[1] for b in blocks if b[0] == "h1"), "Book")
    chapters: list[tuple[str, list[tuple]]] = [(title, [])]
    for b in blocks:
        if b[0] == "h2":
            chapters.append((b[1], [b]))
        else:
            chapters[-1][1].append(b)
    ns = f'xmlns="http://www.w3.org/1999/xhtml" xml:lang="{d["lang"]}"'
    with zipfile.ZipFile(path, "w") as z:
        z.writestr("mimetype", "application/epub+zip", compress_type=zipfile.ZIP_STORED)
        z.writestr(
            "META-INF/container.xml",
            '<?xml version="1.0"?><container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">'
            '<rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles></container>',
        )
        items = "".join(f'<item id="c{i}" href="c{i}.xhtml" media-type="application/xhtml+xml"/>' for i in range(len(chapters)))
        spine = "".join(f'<itemref idref="c{i}"/>' for i in range(len(chapters)))
        z.writestr(
            "OEBPS/content.opf",
            '<?xml version="1.0" encoding="utf-8"?><package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="id">'
            f'<metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:identifier id="id">ezrag-behavior-{path.stem}</dc:identifier>'
            f"<dc:title>{escape(title)}</dc:title><dc:language>{d['lang']}</dc:language></metadata>"
            f"<manifest>{items}</manifest><spine>{spine}</spine></package>",
        )
        for i, (ctitle, cblocks) in enumerate(chapters):
            z.writestr(
                f"OEBPS/c{i}.xhtml",
                f'<?xml version="1.0" encoding="utf-8"?><html {ns}><head><title>{escape(ctitle)}</title></head><body>'
                + html_body(cblocks, d)
                + "</body></html>",
            )


def write_dxf(path: Path, d: dict) -> None:
    import ezdxf

    doc = ezdxf.new("R2010", setup=True)
    doc.layers.add("FRAME", color=7)
    doc.layers.add("TEXT", color=2)
    doc.layers.add("GEOM", color=5)
    msp = doc.modelspace()
    msp.add_lwpolyline([(0, 0), (420, 0), (420, 297), (0, 297)], close=True, dxfattribs={"layer": "FRAME"})
    msp.add_lwpolyline([(10, 10), (410, 10), (410, 287), (10, 287)], close=True, dxfattribs={"layer": "FRAME"})
    msp.add_circle((120, 190), 40, dxfattribs={"layer": "GEOM"})
    msp.add_line((60, 190), (180, 190), dxfattribs={"layer": "GEOM"})
    y = 90.0
    for b in d["blocks"]:
        height = 7 if b[0] == "title" else 4.5
        msp.add_text(b[1], height=height, dxfattribs={"layer": "TEXT", "insert": (20, y)})
        y -= 12 if b[0] == "title" else 9
    doc.saveas(str(path))


def write_scan_pdf(path: Path, d: dict) -> None:
    pages = scan_pages(d)
    pages[0].save(str(path), "PDF", resolution=200.0, save_all=True, append_images=pages[1:])


def write_tiff(path: Path, d: dict) -> None:
    opts = d.get("scan", {})
    pages = []
    for i, blocks in enumerate(d["blocks"]):
        im = render_pages(blocks)[0]
        im = MC.degrade(im, opts.get("angle", 0.5), opts.get("noise", 0.01), opts.get("blur", 0.5), opts.get("seed", 1) + i)
        pages.append(im.point(lambda v: 255 if v > 150 else 0).convert("1"))
    pages[0].save(str(path), save_all=True, append_images=pages[1:], compression="group4", dpi=(200, 200))


def convert(src: Path, fmt: str, dest: Path, profile: Path) -> None:
    with tempfile.TemporaryDirectory() as td:
        out = MC.soffice_convert(src, fmt, Path(td), profile)
        if out is None:
            raise RuntimeError(f"LibreOffice could not convert {src.name} to {fmt}")
        shutil.copyfile(out, dest)


def build_dwg(path: Path, d: dict, tool: str | None) -> bool:
    """DWG cannot be written by ezdxf. `--dwg-tool` is a command that writes one: `tool out.dwg "title" "line" ...`
    (tools/DwgTool: dotnet run --project tools/DwgTool --)."""
    if not tool:
        return False
    cmd = [*shlex.split(tool), str(path), *[b[1] for b in d["blocks"]]]
    subprocess.run(cmd, check=True, timeout=300)
    return path.exists()


def render(d: dict, dest: Path, profile: Path, dwg_tool: str | None) -> bool:
    fmt = d["fmt"]
    dest.parent.mkdir(parents=True, exist_ok=True)
    legacy = {"doc": ("docx", "doc"), "odt": ("docx", "odt"), "rtf": ("docx", "rtf"), "xls": ("xlsx", "xls"), "ppt": ("pptx", "ppt")}
    if fmt in legacy:
        modern, target = legacy[fmt]
        with tempfile.TemporaryDirectory() as td:
            src = Path(td) / (dest.stem + "." + modern)
            {"docx": write_docx, "xlsx": write_xlsx, "pptx": write_pptx}[modern](src, d)
            convert(src, target, dest, profile)
        return True
    if fmt in ("docx", "docx_picture"):
        write_docx(dest, d)
    elif fmt == "xlsx":
        write_xlsx(dest, d)
    elif fmt == "pptx":
        write_pptx(dest, d)
    elif fmt in ("pdf", "pdf_picture"):
        write_pdf(dest, d)
    elif fmt == "scan_pdf":
        write_scan_pdf(dest, d)
    elif fmt == "scan_png":
        scan_pages(d)[0].save(str(dest), "PNG", compress_level=9)
    elif fmt == "tiff":
        write_tiff(dest, d)
    elif fmt == "photo":
        photo_image(d).save(str(dest), "JPEG", quality=72)
    elif fmt == "diagram":
        diagram_image().save(str(dest), "PNG", compress_level=9)
    elif fmt == "html":
        write_html(dest, d)
    elif fmt == "epub":
        write_epub(dest, d)
    elif fmt == "md":
        write_md(dest, d)
    elif fmt == "txt":
        write_txt(dest, d)
    elif fmt == "csv_cp1251":
        dest.write_bytes(("\r\n".join(d["blocks"][0]) + "\r\n").encode("cp1251"))
    elif fmt == "code":
        dest.write_text(d["blocks"][0], encoding="utf-8")
    elif fmt == "dxf":
        write_dxf(dest, d)
    elif fmt == "dwg":
        return build_dwg(dest, d, dwg_tool)
    elif fmt == "copy":
        # a file that is not generated: a real one, kept as it is under tests/behavior/static (the ready Pilot reports)
        shutil.copyfile(ROOT / "tests" / "behavior" / "static" / d["source"], dest)
    else:
        raise ValueError(f"unknown format {fmt} for {d['path']}")
    return True


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=str(ROOT / "tests" / "behavior"))
    ap.add_argument("--dwg-tool", help='command that writes a DWG: <tool> out.dwg "title" "line"... (optional; see tools/DwgTool)')
    ap.add_argument("--only", default="", help="comma separated paths under corpus/ to render again; every other file stays as it is (the outputs carry timestamps)")
    args = ap.parse_args()
    out = Path(args.out)
    corpus = out / "corpus"
    only = {x.strip() for x in args.only.split(",") if x.strip()}
    if corpus.exists() and not only:
        shutil.rmtree(corpus)
    profile = Path(tempfile.mkdtemp(prefix="lo-profile-"))
    files: dict[str, dict] = {}
    for d in C.DOCS:
        dest = corpus / d["path"]
        ok = dest.exists() if only and d["path"] not in only else render(d, dest, profile, args.dwg_tool)
        if not ok:
            if not d.get("optional"):
                raise SystemExit(f"cannot build {d['path']}")
            print(f"skipped (optional): {d['path']}")
            continue
        files[d["path"]] = {
            "format": d["fmt"],
            "mode": d["mode"],
            "lang": d["lang"],
            "needs": d["needs"],
            "bytes": dest.stat().st_size,
            "sha256": hashlib.sha256(dest.read_bytes()).hexdigest()[:16],
        }
    spec = {
        "today": C.TODAY,
        "system_prompt": C.SYSTEM_PROMPT,
        "tools": C.ACTION_TOOLS,
        "files": files,
        "cases": [
            {k: v for k, v in c.items() if k not in ("solution", "default", "solution_final", "default_final")}
            for c in C.CASES
        ],
    }
    (out / "cases.json").write_text(json.dumps(spec, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    total = sum(f["bytes"] for f in files.values())
    print(f"{len(files)} files, {total / 1024:.0f} KiB; {len(C.CASES)} cases -> {out / 'cases.json'}")
    shutil.rmtree(profile, ignore_errors=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
