"""Generate small sample documents of many formats for tests (no binary fixtures in git)."""

from __future__ import annotations

import io
from pathlib import Path

from PIL import Image, ImageDraw


def png_bytes(text: str = "TEST", size=(400, 240), color="white") -> bytes:
    im = Image.new("RGB", size, color)
    d = ImageDraw.Draw(im)
    d.rectangle((10, 10, size[0] - 10, size[1] - 10), outline="black", width=3)
    d.text((30, size[1] // 2), text, fill="black")
    buf = io.BytesIO()
    im.save(buf, "PNG")
    return buf.getvalue()


def make_docx(path: Path) -> None:
    from docx import Document

    doc = Document()
    doc.add_heading("Требования к огнестойкости", level=1)
    doc.add_paragraph(
        "Предел огнестойкости несущих конструкций определяется по ГОСТ 30247.0-94 и СП 2.13130.2020."
    )
    doc.add_heading("Таблицы", level=2)
    t = doc.add_table(rows=3, cols=2)
    t.cell(0, 0).text = "Степень огнестойкости"
    t.cell(0, 1).text = "Предел, мин"
    t.cell(1, 0).text = "I"
    t.cell(1, 1).text = "120"
    t.cell(2, 0).text = "II"
    t.cell(2, 1).text = "90"
    img = path.parent / "pic.png"
    img.write_bytes(png_bytes("SCHEME 7", (600, 300)))
    doc.add_paragraph("Схема узла примыкания:")
    doc.add_picture(str(img))
    doc.save(str(path))


def make_xlsx(path: Path) -> None:
    from openpyxl import Workbook

    wb = Workbook()
    ws = wb.active
    ws.title = "Материалы"
    ws.append(["Материал", "Плотность, кг/м3"])
    ws.append(["Бетон B25", 2400])
    ws.append(["Сталь С345", 7850])
    wb.save(str(path))


def make_pptx(path: Path) -> None:
    from pptx import Presentation

    prs = Presentation()
    slide = prs.slides.add_slide(prs.slide_layouts[1])
    slide.shapes.title.text = "Обзор проекта"
    slide.placeholders[1].text = "Пилотный запуск модуля планируется на март."
    prs.save(str(path))


def make_pdf(path: Path, text_pages: list[str] | None = None, scan_pages: int = 0) -> None:
    """Text pages written as real text; scan pages are bitmaps only (no text layer)."""
    from reportlab.lib.pagesizes import A4
    from reportlab.lib.utils import ImageReader
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont
    from reportlab.pdfgen import canvas

    font = "Helvetica"
    for candidate in (
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
        "C:/Windows/Fonts/arial.ttf",
    ):
        if Path(candidate).exists():
            pdfmetrics.registerFont(TTFont("TestFont", candidate))
            font = "TestFont"
            break
    c = canvas.Canvas(str(path), pagesize=A4)
    c.setFont(font, 12)
    for t in text_pages or []:
        y = 800
        for line in t.split("\n"):
            c.drawString(60, y, line)
            y -= 16
        c.showPage()
        c.setFont(font, 12)
    for i in range(scan_pages):
        c.drawImage(ImageReader(io.BytesIO(png_bytes(f"SCAN PAGE {i + 1}", (500, 700)))), 40, 60, 500, 700)
        c.showPage()
    c.save()


def make_dxf(path: Path) -> None:
    import ezdxf

    doc = ezdxf.new("R2010")
    msp = doc.modelspace()
    msp.add_line((0, 0), (100, 0))
    msp.add_line((100, 0), (100, 60))
    msp.add_circle((50, 30), 15)
    msp.add_text("План этажа 1:100").set_placement((5, 70))
    msp.add_mtext("Примечание: размеры в мм").set_location((5, -10))
    blk = doc.blocks.new("STAMP")
    blk.add_attdef("ЛИСТ", (0, 0), text="")
    ins = msp.add_blockref("STAMP", (80, -30))
    ins.add_auto_attribs({"ЛИСТ": "Лист 7 из 12"})
    doc.saveas(str(path))
