"""Builds the synthetic Russian test corpus in tests/corpus (files + manifest.json with ground truth).

    python tools/make_corpus.py [--out tests/corpus]

Everything here is invented: companies, people, numbers and "regulations" exist only to test indexing and
search (standard numbers are real references, the sentences around them are not from the standards).
The corpus is committed, so running the tests needs neither Python nor this script; rerun it only to change
the samples. Needs pillow, reportlab, python-docx, openpyxl, python-pptx, ezdxf and (for the legacy formats)
LibreOffice.
"""

from __future__ import annotations

import argparse
import io
import json
import random
import shutil
import subprocess
import tempfile
import zipfile
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter, ImageFont

FONT_CANDIDATES = (
    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
    "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
    "C:/Windows/Fonts/arial.ttf",
)
FONT_BOLD_CANDIDATES = (
    "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
    "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
    "C:/Windows/Fonts/arialbd.ttf",
)


def _font_path(cands: tuple[str, ...]) -> str:
    for c in cands:
        if Path(c).exists():
            return c
    raise SystemExit("No Cyrillic TrueType font found (install fonts-dejavu-core)")


FONT = _font_path(FONT_CANDIDATES)
FONT_BOLD = _font_path(FONT_BOLD_CANDIDATES)


def font(size: int, bold: bool = False) -> ImageFont.FreeTypeFont:
    return ImageFont.truetype(FONT_BOLD if bold else FONT, size)


# --------------------------------------------------------------------------- shared text

TECH_SPEC_TITLE = "Техническое задание на устройство фундаментной плиты"
TECH_SPEC_RULES = [
    "Предел огнестойкости несущих конструкций определяется по ГОСТ 30247.0-94 и СП 2.13130.2020.",
    "Бетон фундаментной плиты класса B30, марка по водонепроницаемости W8, морозостойкость F150.",
    "Арматура класса А500С диаметром 16 мм, шаг стержней 200 мм в обоих направлениях.",
    "Приёмка скрытых работ оформляется актом освидетельствования до начала бетонирования.",
]
STEEL_ROWS = [
    ("Сталь С345", 7850, "Колонны, балки"),
    ("Сталь С255", 7850, "Второстепенные элементы"),
    ("Бетон B30", 2400, "Фундаментная плита"),
]

KICKOFF = [
    (
        "Пилотный запуск модуля",
        [
            "Пилотный запуск модуля планируется на март 2026 года.",
            "Ответственный: руководитель проекта Соколова.",
        ],
    ),
    ("Риски проекта", ["Задержка поставки арматуры класса А500С.", "Нехватка специалистов по огнезащите."]),
    ("Следующие шаги", ["Согласовать график с заказчиком.", "Подготовить акты скрытых работ."]),
]
KICKOFF_NOTES = "Докладчик: подчеркнуть, что пилот проводится на одном объекте — жилой дом № 5."

STANDARD_PAGES = [
    [
        ("h1", "Тестовый документ. Правила оформления проектной документации"),
        ("h2", "1 Область применения"),
        (
            "p",
            "Настоящий документ устанавливает основные требования к составу и оформлению рабочей документации. "
            "Он составлен для проверки поиска и не является официальным стандартом.",
        ),
        ("h2", "2 Нормативные ссылки"),
        ("p", "ГОСТ Р 21.101-2020 Основные требования к проектной и рабочей документации."),
        ("p", "ГОСТ 2.104-2006 Основные надписи."),
        ("p", "СП 2.13130.2020 Системы противопожарной защиты. Обеспечение огнестойкости объектов защиты."),
    ],
    [
        ("h2", "3 Термины и определения"),
        (
            "p",
            "3.1 Рабочая документация: комплект документов, необходимых для производства строительных работ.",
        ),
        ("p", "3.2 Основная надпись: таблица в правом нижнем углу листа с данными о документе."),
        ("h2", "4 Оформление листов"),
        ("p", "Форматы листов выбирают по таблице 1."),
        (
            "table",
            [
                ["Формат", "Размер, мм", "Применение"],
                ["А0", "841×1189", "Общие виды, генеральные планы"],
                ["А1", "594×841", "Планы и разрезы"],
                ["А3", "297×420", "Узлы и детали"],
                ["А4", "210×297", "Текстовые документы"],
            ],
        ),
    ],
    [
        ("h2", "5 Основная надпись"),
        (
            "p",
            "Основная надпись располагается в правом нижнем углу листа. Для листов формата А4 она размещается вдоль короткой стороны.",
        ),
        ("h2", "Приложение А (справочное). Перечень условных обозначений"),
        ("p", "Условные обозначения материалов на разрезах приводят на первом листе комплекта."),
    ],
]

SCAN_PAGES = [
    [
        "ПРИЛОЖЕНИЕ Б",
        "Нормы расхода огнезащитного состава",
        "",
        "Для обеспечения предела огнестойкости R90 стальных колонн",
        "толщина покрытия составляет 2,4 мм, расход состава 3,1 кг",
        "на квадратный метр.",
        "",
        "Огнезащитная обработка выполняется при температуре",
        "воздуха не ниже +5 °C.",
    ],
    [
        "Журнал входного контроля",
        "",
        "Акт № 47 от 12.03.2026",
        "",
        "Принят арматурный прокат класса А500С диаметром 16 мм,",
        "партия 24 тонны, сертификат № 5589.",
        "",
        "Замечаний по качеству не выявлено.",
    ],
]
PHOTO_LINES = [
    "Протокол совещания № 12",
    "",
    "Присутствовали: главный инженер Петров,",
    "прораб Сидоров.",
    "",
    "Решили: заменить бетон класса B30 на B35",
    "для фундаментной плиты.",
    "",
    "Срок выполнения до 20 апреля 2026 года.",
]
TITLEBLOCK = [
    ("Объект", "Жилой дом № 5"),
    ("Шифр", "21-ПЗ-АР"),
    ("Стадия", "Р"),
    ("Лист", "3"),
    ("Листов", "12"),
    ("Разработал", "Иванов"),
    ("Проверил", "Кузнецов"),
    ("Наименование", "План первого этажа"),
]
PROFILE_ROWS = [
    ("Профиль", "Масса 1 м, кг"),
    ("Двутавр 20Б1", "21,0"),
    ("Двутавр 25Б1", "27,9"),
    ("Швеллер 20П", "18,4"),
]

HTML_TITLE = "Регламент приёмки бетонных работ"
EPUB_CHAPTERS = [
    (
        "Глава 1. Подготовка основания",
        "Перед бетонированием основание очищают, проверяют отметки и принимают по акту.",
    ),
    (
        "Глава 2. Приёмка бетонных работ",
        "Приёмка бетонных работ включает проверку класса бетона, защитного слоя арматуры и температуры смеси.",
    ),
]
LOG_LINES = [
    "2026-03-14 09:12:01 INFO Запуск службы расчёта",
    "2026-03-14 09:12:07 ERROR Ошибка соединения с базой данных: тайм-аут 30 с",
    "2026-03-14 09:12:09 INFO Повторное подключение выполнено",
]
PRICES = [
    ("Материал", "Единица", "Цена, руб."),
    ("Цемент М500", "тонна", "9 400"),
    ("Арматура А500С d16", "тонна", "68 900"),
    ("Щебень фр. 20-40", "куб. м", "1 850"),
]

CS_CODE = """using System;

namespace Calc
{
    /// <summary>Расчёт массы арматуры для фундаментной плиты.</summary>
    public static class RebarCalculator
    {
        // Масса одного погонного метра стержня d16 по ГОСТ 34028-2016, кг
        private const double MassPerMeterD16 = 1.578;

        /// <summary>Расчёт массы арматуры: длина стержней в метрах умножается на массу погонного метра.</summary>
        public static double CalculateRebarMass(double totalLengthMeters)
        {
            if (totalLengthMeters < 0) throw new ArgumentOutOfRangeException(nameof(totalLengthMeters));
            return totalLengthMeters * MassPerMeterD16;
        }
    }
}
"""
PY_CODE = '''"""Сочетания нагрузок для расчёта каркаса."""


def load_combination(dead: float, live: float, wind: float) -> float:
    """Основное сочетание нагрузок: постоянная + длительная + ветровая с коэффициентом 0,9."""
    return dead + live + 0.9 * wind
'''
SQL_CODE = "-- Отчёт по расходу материалов за месяц\nSELECT material_name, SUM(quantity) AS total\nFROM material_usage\nWHERE month = '2026-03'\nGROUP BY material_name;\n"
XML_CODE = '<?xml version="1.0" encoding="utf-8"?>\n<settings>\n  <!-- Каталог шаблонов отчётов -->\n  <templates path="D:\\Templates\\Reports" />\n</settings>\n'
MD_TEXT = "# Заметки по объекту\n\n## Лифты\n\nЛифты проверяются раз в год. Ответственный: главный механик.\n\n## Список дел\n\n- заказать бетон класса B30\n- согласовать график огнезащиты\n\n```python\nprint('бетон')\n```\n"
TXT_TEXT = "Инструкция по охране труда при работе на высоте.\nРаботы на высоте более 1,8 м выполняют только со страховочной привязью.\nПеред началом работ проверяют ограждения и анкерные точки.\n"
RTF_PARAGRAPHS = [
    "Исх. № 118 от 02.04.2026",
    "Письмо о переносе сроков поставки металлоконструкций",
    "Просим перенести срок поставки колонн серии К-1 с 10 апреля на 24 апреля 2026 года по причине задержки проката.",
]
ODT_PARAGRAPHS = [
    "Служебная записка",
    "Ответственным за приёмку арматуры назначить инженера Орлова. Приказ вступает в силу с 1 апреля 2026 года.",
]


# --------------------------------------------------------------------------- bitmap helpers


def wrap_lines(draw: ImageDraw.ImageDraw, text: str, fnt, width: int) -> list[str]:
    words, lines, cur = text.split(), [], ""
    for w in words:
        trial = (cur + " " + w).strip()
        if draw.textlength(trial, font=fnt) <= width:
            cur = trial
        else:
            lines.append(cur)
            cur = w
    if cur:
        lines.append(cur)
    return lines or [""]


def text_page(lines: list[str], size=(1654, 2339), font_size=40, margin=140) -> Image.Image:
    im = Image.new("L", size, 250)
    d = ImageDraw.Draw(im)
    y = margin
    for i, line in enumerate(lines):
        big = i == 0 and line.isupper() or i == 1 and lines[0].isupper()
        f = font(int(font_size * 1.25), True) if big else font(font_size)
        d.text((margin, y), line, fill=20, font=f)
        y += int(font_size * 1.7)
    return im


def degrade(im: Image.Image, angle: float, noise: float, blur: float, seed: int) -> Image.Image:
    rnd = random.Random(seed)
    im = im.convert("L")
    im = im.rotate(angle, resample=Image.BICUBIC, expand=False, fillcolor=245)
    if blur:
        im = im.filter(ImageFilter.GaussianBlur(blur))
    px = im.load()
    w, h = im.size
    for _ in range(int(w * h * noise)):
        x, y = rnd.randrange(w), rnd.randrange(h)
        px[x, y] = max(0, min(255, px[x, y] + rnd.randint(-70, 40)))
    return im


def photo_effect(im: Image.Image) -> Image.Image:
    """Looks like a phone snapshot: perspective, uneven light, blur, JPEG."""
    im = im.convert("RGB")
    w, h = im.size
    canvas = Image.new("RGB", (int(w * 1.15), int(h * 1.1)), (96, 84, 70))
    canvas.paste(im, (int(w * 0.07), int(h * 0.05)))
    coeffs = (1, 0.04, 0, 0.02, 1, 0, 0.00004, 0.00002)
    canvas = canvas.transform(canvas.size, Image.PERSPECTIVE, coeffs, Image.BICUBIC, fillcolor=(80, 70, 60))
    canvas = canvas.rotate(2.2, resample=Image.BICUBIC, fillcolor=(80, 70, 60))
    # uneven light: bright from the lower right, darker at the upper left, smooth
    shade = (
        Image.linear_gradient("L")
        .resize((canvas.width // 8, canvas.height // 8))
        .transpose(Image.FLIP_TOP_BOTTOM)
    )
    side = (
        Image.linear_gradient("L")
        .resize((canvas.width // 8, canvas.height // 8))
        .rotate(90, expand=True)
        .resize(shade.size)
    )
    light = (
        Image.blend(shade, side, 0.5).resize(canvas.size, Image.BICUBIC).point(lambda v: 165 + v * 90 // 255)
    )
    canvas = Image.composite(canvas, Image.new("RGB", canvas.size, (20, 20, 20)), light)
    canvas = canvas.filter(ImageFilter.GaussianBlur(0.9))
    return canvas.resize((int(canvas.width * 0.62), int(canvas.height * 0.62)), Image.LANCZOS)


def draw_table(
    d: ImageDraw.ImageDraw,
    rows: list[tuple[str, ...]],
    x: int,
    y: int,
    col_w: list[int],
    row_h: int,
    fsize: int,
) -> None:
    f = font(fsize)
    for row in rows:
        cx = x
        for c, cell in enumerate(row):
            d.rectangle((cx, y, cx + col_w[c], y + row_h), outline=0, width=3)
            d.text((cx + 14, y + (row_h - fsize) // 2 - 4), cell, fill=0, font=f)
            cx += col_w[c]
        y += row_h


def titleblock_png() -> Image.Image:
    im = Image.new("RGB", (1500, 640), "white")
    d = ImageDraw.Draw(im)
    d.rectangle((10, 10, 1490, 630), outline="black", width=6)
    for i, (k, v) in enumerate(TITLEBLOCK):
        col, row = i % 2, i // 2
        x = 40 + col * 730
        yy = 40 + row * 140
        d.rectangle((x, yy, x + 700, yy + 120), outline="black", width=3)
        d.text((x + 14, yy + 8), k, fill=(90, 90, 90), font=font(28))
        d.text((x + 14, yy + 50), v, fill="black", font=font(46, True))
    return im


def section_png() -> Image.Image:
    im = Image.new("RGB", (1600, 1000), "white")
    d = ImageDraw.Draw(im)
    d.rectangle((300, 300, 1300, 700), outline="black", width=6)  # walls
    d.rectangle((300, 700, 1300, 780), fill=(200, 200, 200), outline="black", width=4)  # slab
    d.line((200, 780, 1400, 780), fill="black", width=8)
    d.line((300, 300, 1300, 300), fill="black", width=8)
    for x in range(340, 1300, 90):  # hatch
        d.line((x, 700, x - 50, 780), fill="black", width=2)
    d.line((1380, 300, 1380, 780), fill="black", width=3)
    d.text((1395, 520), "3600", fill="black", font=font(34))
    d.text((120, 280), "Отм. +3,600", fill="black", font=font(34))
    d.text((120, 760), "Отм. 0,000", fill="black", font=font(34))
    d.text((520, 100), "Разрез А-А", fill="black", font=font(64, True))
    d.text((340, 830), "Фундаментная плита h=400", fill="black", font=font(38))
    d.text((340, 900), "Масштаб 1:50", fill="black", font=font(34))
    return im


def profile_table_png() -> Image.Image:
    im = Image.new("L", (1500, 520), 252)
    d = ImageDraw.Draw(im)
    d.text((40, 20), "Таблица 2 — Сортамент прокатных профилей", fill=0, font=font(40, True))
    draw_table(d, PROFILE_ROWS, 40, 100, [700, 500], 90, 40)
    return degrade(im, 0.6, 0.01, 0.5, 7)


def site_photo_jpg() -> Image.Image:
    """Looks like a photo: sky, ground, building under construction, crane. No text at all."""
    w, h = 1400, 900
    im = Image.new("RGB", (w, h))
    d = ImageDraw.Draw(im)
    for y in range(h):
        t = y / h
        d.line((0, y, w, y), fill=(int(120 + 100 * t), int(170 + 60 * t), int(235 - 20 * t)))
    d.rectangle((0, 650, w, h), fill=(110, 95, 70))
    d.rectangle((300, 300, 900, 650), fill=(150, 150, 155), outline=(60, 60, 60), width=4)
    for fx in range(330, 880, 110):
        for fy in range(330, 620, 90):
            d.rectangle((fx, fy, fx + 70, fy + 55), fill=(60, 80, 110))
    d.line((1050, 650, 1050, 120), fill=(220, 170, 20), width=14)  # crane mast
    d.line((850, 120, 1300, 120), fill=(220, 170, 20), width=12)  # jib
    d.line((1200, 120, 1200, 330), fill=(40, 40, 40), width=3)
    d.rectangle((1180, 330, 1220, 360), fill=(200, 60, 40))
    rnd = random.Random(3)
    px = im.load()
    for _ in range(60000):
        x, y = rnd.randrange(w), rnd.randrange(h)
        r, g, b = px[x, y]
        n = rnd.randint(-18, 18)
        px[x, y] = (max(0, min(255, r + n)), max(0, min(255, g + n)), max(0, min(255, b + n)))
    return im.filter(ImageFilter.GaussianBlur(0.8))


def png_bytes(im: Image.Image) -> bytes:
    buf = io.BytesIO()
    im.save(buf, "PNG", compress_level=9)
    return buf.getvalue()


# --------------------------------------------------------------------------- writers


def write_docx(path: Path, picture: Path) -> None:
    from docx import Document
    from docx.shared import Cm

    doc = Document()
    doc.add_heading(TECH_SPEC_TITLE, level=1)
    doc.add_heading("1 Общие требования", level=2)
    for rule in TECH_SPEC_RULES:
        doc.add_paragraph(rule, style="List Number")
    doc.add_heading("2 Материалы", level=2)
    t = doc.add_table(rows=len(STEEL_ROWS) + 1, cols=3)
    t.style = "Table Grid"
    for i, h in enumerate(("Материал", "Плотность, кг/м3", "Применение")):
        t.cell(0, i).text = h
    for r, row in enumerate(STEEL_ROWS, start=1):
        for c, v in enumerate(row):
            t.cell(r, c).text = str(v)
    doc.add_paragraph("Схема узла крепления колонны К-1 приведена на рисунке 1.")
    doc.add_picture(str(picture), width=Cm(12))
    doc.add_paragraph("Рисунок 1 — Узел К-1")
    doc.save(str(path))


def write_xlsx(path: Path) -> None:
    from openpyxl import Workbook

    wb = Workbook()
    ws = wb.active
    ws.title = "Материалы"
    ws.append(["Материал", "Плотность, кг/м3", "Применение"])
    for row in STEEL_ROWS:
        ws.append(list(row))
    ws2 = wb.create_sheet("Арматура")
    ws2.append(["Диаметр, мм", "Масса 1 м, кг", "Класс"])
    ws2.append([12, 0.888, "А500С"])
    ws2.append([16, 1.578, "А500С"])
    ws2.append([20, 2.466, "А500С"])
    wb.save(str(path))


def write_pptx(path: Path, picture: Path) -> None:
    from pptx import Presentation
    from pptx.util import Inches

    prs = Presentation()
    for i, (title, bullets) in enumerate(KICKOFF):
        slide = prs.slides.add_slide(prs.slide_layouts[1])
        slide.shapes.title.text = title
        slide.placeholders[1].text = "\n".join(bullets)
        if i == 2:
            slide.shapes.add_picture(str(picture), Inches(5.5), Inches(4.2), width=Inches(4))
            slide.notes_slide.notes_text_frame.text = KICKOFF_NOTES
    prs.save(str(path))


def write_pdf_text(path: Path) -> None:
    from reportlab.lib import colors
    from reportlab.lib.pagesizes import A4
    from reportlab.lib.styles import ParagraphStyle
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont
    from reportlab.platypus import PageBreak, Paragraph, SimpleDocTemplate, Spacer, Table, TableStyle

    pdfmetrics.registerFont(TTFont("F", FONT))
    pdfmetrics.registerFont(TTFont("FB", FONT_BOLD))
    h1 = ParagraphStyle("h1", fontName="FB", fontSize=16, leading=22, spaceAfter=10)
    h2 = ParagraphStyle("h2", fontName="FB", fontSize=13, leading=18, spaceBefore=10, spaceAfter=6)
    p = ParagraphStyle("p", fontName="F", fontSize=11, leading=16, spaceAfter=6)
    story = []
    for pi, page in enumerate(STANDARD_PAGES):
        for kind, content in page:
            if kind == "h1":
                story.append(Paragraph(content, h1))
            elif kind == "h2":
                story.append(Paragraph(content, h2))
            elif kind == "p":
                story.append(Paragraph(content, p))
            elif kind == "table":
                tb = Table(content, colWidths=[60, 90, 250])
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
                story += [Spacer(1, 6), tb]
        if pi < len(STANDARD_PAGES) - 1:
            story.append(PageBreak())
    SimpleDocTemplate(
        str(path),
        pagesize=A4,
        leftMargin=60,
        rightMargin=60,
        topMargin=60,
        bottomMargin=60,
        title="Тестовый документ: правила оформления",
    ).build(story)


def write_pdf_images(path: Path, pages: list[Image.Image], jpeg: bool = False) -> None:
    pages[0].save(str(path), "PDF", resolution=200.0, save_all=True, append_images=pages[1:])


def write_pdf_mixed(path: Path, table_png: Path, section_png_path: Path) -> None:
    from reportlab.lib.pagesizes import A4
    from reportlab.lib.utils import ImageReader
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont
    from reportlab.pdfgen import canvas

    pdfmetrics.registerFont(TTFont("F", FONT))
    pdfmetrics.registerFont(TTFont("FB", FONT_BOLD))
    c = canvas.Canvas(str(path), pagesize=A4)
    w, h = A4
    c.setFont("FB", 14)
    c.drawString(60, h - 70, "Отчёт о ходе работ за март")
    c.setFont("F", 11)
    for i, line in enumerate(
        [
            "Бетонирование фундаментной плиты завершено 18 марта.",
            "Прочность бетона на 7 сутки составила 78 процентов от проектной.",
            "Следующий этап — монтаж колонн серии К-1.",
        ]
    ):
        c.drawString(60, h - 100 - i * 18, line)
    c.showPage()
    c.setFont("F", 11)
    c.drawString(60, h - 60, "Лист 2. Сортамент (скан таблицы из приложения).")
    c.drawImage(ImageReader(str(table_png)), 40, h - 400, w - 80, (w - 80) * 520 / 1500)
    c.showPage()
    c.setFont("F", 11)
    c.drawImage(ImageReader(str(section_png_path)), 40, h - 480, w - 80, (w - 80) * 1000 / 1600)
    c.drawString(60, h - 520, "Рисунок 1 — Разрез А-А")
    c.showPage()
    c.save()


def write_pdf_drawing(path: Path) -> None:
    from reportlab.lib.pagesizes import A3, landscape
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont
    from reportlab.pdfgen import canvas

    pdfmetrics.registerFont(TTFont("F", FONT))
    pdfmetrics.registerFont(TTFont("FB", FONT_BOLD))
    w, h = landscape(A3)
    c = canvas.Canvas(str(path), pagesize=(w, h))
    c.setLineWidth(2)
    c.rect(40, 40, w - 80, h - 80)
    c.rect(150, 200, 700, 400)
    c.line(150, 400, 850, 400)
    c.line(500, 200, 500, 600)
    c.setLineWidth(0.8)
    for x in range(160, 850, 40):
        c.line(x, 200, x - 30, 160)
    c.setFont("FB", 22)
    c.drawString(160, 640, "Разрез 1-1")
    c.setFont("F", 12)
    c.drawString(870, 400, "Бетон B30, арматура А500С")
    c.rect(w - 460, 40, 420, 120)
    c.line(w - 460, 100, w - 40, 100)
    c.setFont("F", 14)
    c.drawString(w - 450, 125, "Шифр 21-ПЗ-АР   Лист 3   Стадия Р")
    c.drawString(w - 450, 65, "Жилой дом № 5. Разрез 1-1")
    c.showPage()
    c.save()


def write_scan_variants(out: Path, scans: list[Image.Image], photo: Image.Image) -> None:
    """A two-page fax TIFF (CCITT G4, bilevel) and a phone photo stored sideways with the EXIF rotation flag."""
    bw = [s.convert("L").point(lambda v: 255 if v > 150 else 0).convert("1") for s in scans]
    bw[0].save(out / "images/fax_2pages.tif", save_all=True, append_images=bw[1:], compression="group4", dpi=(200, 200))
    sideways = photo.rotate(90, expand=True)  # stored rotated 90 degrees counter-clockwise ...
    exif = Image.Exif()
    exif[0x0112] = 6  # ... and flagged "rotate 90 degrees clockwise to display"
    sideways.save(out / "images/photo_rotated.jpg", "JPEG", quality=62, exif=exif)


def write_dxf_plan(path: Path) -> None:
    import ezdxf

    doc = ezdxf.new("R2010", setup=True)
    for name, color in (("WALLS", 7), ("DOORS", 3), ("TEXT", 2), ("DIMS", 4)):
        doc.layers.add(name, color=color)
    msp = doc.modelspace()
    msp.add_lwpolyline(
        [(0, 0), (12000, 0), (12000, 8000), (0, 8000)], close=True, dxfattribs={"layer": "WALLS"}
    )
    msp.add_line((5000, 0), (5000, 8000), dxfattribs={"layer": "WALLS"})
    msp.add_line((5000, 4500), (12000, 4500), dxfattribs={"layer": "WALLS"})
    msp.add_arc((2500, 0), 900, 0, 90, dxfattribs={"layer": "DOORS"})
    for text, pos in (
        ("101 Холл", (1800, 3600)),
        ("102 Кабинет", (7500, 6200)),
        ("103 Санузел", (7500, 2000)),
    ):
        msp.add_text(text, height=300, dxfattribs={"layer": "TEXT", "insert": pos})
    msp.add_mtext(
        "Экспликация помещений:\\P101 Холл — 38 кв. м\\P102 Кабинет — 31 кв. м\\P103 Санузел — 16 кв. м",
        dxfattribs={"layer": "TEXT", "insert": (13000, 7500), "char_height": 250},
    )
    msp.add_aligned_dim(
        p1=(0, -600),
        p2=(12000, -600),
        distance=-800,
        dxfattribs={"layer": "DIMS"},
        override={"dimtxt": 300, "dimasz": 300, "dimexe": 150, "dimexo": 100, "dimdec": 0, "dimlfac": 1},
    ).render()
    block = doc.blocks.new("TITLE")
    for tag, y in (("ШИФР", 0), ("ЛИСТ", 400), ("ОБЪЕКТ", 800)):
        block.add_attdef(tag, (0, y), dxfattribs={"height": 250})
    ref = msp.add_blockref("TITLE", (13000, -2000))
    ref.add_auto_attribs({"ШИФР": "21-ПЗ-АР", "ЛИСТ": "3", "ОБЪЕКТ": "Жилой дом № 5"})
    doc.saveas(str(path))


def write_dxf_detail(path: Path) -> None:
    import ezdxf

    doc = ezdxf.new("R2010", setup=True)
    doc.layers.add("STEEL", color=5)
    doc.layers.add("TEXT", color=2)
    msp = doc.modelspace()
    msp.add_lwpolyline(
        [(0, 0), (600, 0), (600, 25), (0, 25)], close=True, dxfattribs={"layer": "STEEL"}
    )  # base plate
    msp.add_lwpolyline(
        [(250, 25), (350, 25), (350, 700), (250, 700)], close=True, dxfattribs={"layer": "STEEL"}
    )  # column
    for x in (50, 550):
        msp.add_circle((x, 12), 12, dxfattribs={"layer": "STEEL"})
    msp.add_text(
        "Узел К-1. Крепление колонны к фундаменту",
        height=40,
        dxfattribs={"layer": "TEXT", "insert": (-50, 780)},
    )
    msp.add_text("Анкерные болты М24 — 4 шт.", height=28, dxfattribs={"layer": "TEXT", "insert": (-50, -80)})
    msp.add_text(
        "Сталь С345, сварка электродами Э50А", height=28, dxfattribs={"layer": "TEXT", "insert": (-50, -130)}
    )
    doc.saveas(str(path))


def write_epub(path: Path) -> None:
    ns = 'xmlns="http://www.w3.org/1999/xhtml" xml:lang="ru"'
    with zipfile.ZipFile(path, "w") as z:
        z.writestr("mimetype", "application/epub+zip", compress_type=zipfile.ZIP_STORED)
        z.writestr(
            "META-INF/container.xml",
            '<?xml version="1.0"?><container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">'
            '<rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles></container>',
        )
        items = "".join(
            f'<item id="c{i}" href="c{i}.xhtml" media-type="application/xhtml+xml"/>'
            for i in range(len(EPUB_CHAPTERS))
        )
        spine = "".join(f'<itemref idref="c{i}"/>' for i in range(len(EPUB_CHAPTERS)))
        z.writestr(
            "OEBPS/content.opf",
            '<?xml version="1.0" encoding="utf-8"?><package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="id">'
            '<metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:identifier id="id">ezrag-test</dc:identifier>'
            "<dc:title>Справочник прораба</dc:title><dc:language>ru</dc:language></metadata>"
            f"<manifest>{items}</manifest><spine>{spine}</spine></package>",
        )
        for i, (title, body) in enumerate(EPUB_CHAPTERS):
            z.writestr(
                f"OEBPS/c{i}.xhtml",
                f'<?xml version="1.0" encoding="utf-8"?><html {ns}><head><title>{title}</title></head><body><h1>{title}</h1><p>{body}</p></body></html>',
            )


def write_html(path: Path) -> None:
    rows = "".join(
        f"<tr><td>{a}</td><td>{b}</td></tr>"
        for a, b in (
            ("Класс бетона", "не ниже проектного"),
            ("Температура смеси", "от +5 до +30 °C"),
            ("Защитный слой", "25 мм"),
        )
    )
    path.write_text(
        f'<!doctype html><html lang="ru"><head><meta charset="utf-8"><title>{HTML_TITLE}</title>'
        "<style>body{font-family:Arial}</style><script>var hidden='не должно попасть в индекс';</script></head><body>"
        f"<h1>{HTML_TITLE}</h1><p>Регламент составлен на основе ГОСТ Р 21.101-2020 и действует на всех объектах компании.</p>"
        "<h2>Контролируемые показатели</h2><table><tr><th>Показатель</th><th>Требование</th></tr>"
        + rows
        + "</table>"
        "<ul><li>Результаты оформляются актом.</li><li>Акт подписывает ответственный производитель работ.</li></ul></body></html>",
        encoding="utf-8",
    )


def write_docx_simple(path: Path, paragraphs: list[str]) -> None:
    from docx import Document

    doc = Document()
    doc.add_heading(paragraphs[0], level=1)
    for p in paragraphs[1:]:
        doc.add_paragraph(p)
    doc.save(str(path))


def soffice_convert(src: Path, fmt: str, outdir: Path, profile: Path) -> Path | None:
    exe = shutil.which("soffice") or shutil.which("libreoffice")
    if not exe:
        return None
    outdir.mkdir(parents=True, exist_ok=True)
    cmd = [
        exe,
        f"-env:UserInstallation=file://{profile.as_posix()}",
        "--headless",
        "--convert-to",
        fmt,
        "--outdir",
        str(outdir),
        str(src),
    ]
    subprocess.run(cmd, check=True, capture_output=True, timeout=180)
    produced = outdir / (src.stem + "." + fmt.split(":")[0])
    return produced if produced.exists() else None


# --------------------------------------------------------------------------- main


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=str(Path(__file__).resolve().parent.parent / "tests" / "corpus"))
    args = ap.parse_args()
    out = Path(args.out)
    if out.exists():
        shutil.rmtree(out)
    for sub in ("text", "code", "office", "legacy", "pdf", "images", "drawings"):
        (out / sub).mkdir(parents=True)

    # text and code
    (out / "text/notes.md").write_text(MD_TEXT, encoding="utf-8")
    (out / "text/instruction.txt").write_text(TXT_TEXT, encoding="utf-8")
    (out / "text/prices_cp1251.csv").write_bytes("\r\n".join(";".join(r) for r in PRICES).encode("cp1251"))
    (out / "text/log_utf16.txt").write_bytes(("\r\n".join(LOG_LINES)).encode("utf-16"))
    write_html(out / "text/regulation.html")
    write_epub(out / "text/handbook.epub")
    (out / "code/RebarCalculator.cs").write_text(CS_CODE, encoding="utf-8")
    (out / "code/load_combinations.py").write_text(PY_CODE, encoding="utf-8")
    (out / "code/material_usage.sql").write_text(SQL_CODE, encoding="utf-8")
    (out / "code/settings.xml").write_text(XML_CODE, encoding="utf-8")

    # images
    scans = [
        degrade(text_page(p), a, 0.012, 0.6, i)
        for i, (p, a) in enumerate(zip(SCAN_PAGES, (0.8, -0.5), strict=True))
    ]
    photo = photo_effect(text_page(PHOTO_LINES, size=(1300, 1700), font_size=44, margin=110))
    photo.save(out / "images/photo_page.jpg", "JPEG", quality=62)
    titleblock_png().save(out / "images/stamp_titleblock.png", optimize=True)
    section_png().save(out / "images/section_a_a.png", optimize=True)
    profile_table_png().save(out / "images/scan_table.png", optimize=True)
    site_photo_jpg().save(out / "images/site_photo.jpg", "JPEG", quality=80)
    write_scan_variants(out, scans, photo)

    # office
    node_png = out / "images/section_a_a.png"
    write_docx(out / "office/technical_spec.docx", node_png)
    write_xlsx(out / "office/materials.xlsx")
    write_pptx(out / "office/kickoff.pptx", out / "images/stamp_titleblock.png")

    # pdf
    write_pdf_text(out / "pdf/standard_text.pdf")
    write_pdf_images(out / "pdf/scan_2pages.pdf", scans)
    write_pdf_mixed(out / "pdf/mixed.pdf", out / "images/scan_table.png", out / "images/section_a_a.png")
    write_pdf_drawing(out / "pdf/drawing_sheet.pdf")

    # drawings
    write_dxf_plan(out / "drawings/plan_floor1.dxf")
    write_dxf_detail(out / "drawings/detail_k1.dxf")

    # legacy formats through LibreOffice
    legacy_ok = []
    with tempfile.TemporaryDirectory() as tmp:
        tmpd = Path(tmp)
        profile = tmpd / "profile"
        plan = [
            (out / "office/technical_spec.docx", "doc", "old_spec.doc"),
            (out / "office/materials.xlsx", "xls", "old_materials.xls"),
            (out / "office/kickoff.pptx", "ppt", "old_kickoff.ppt"),
            (out / "office/materials.xlsx", "ods", "prices.ods"),
        ]
        write_docx_simple(tmpd / "letter.docx", RTF_PARAGRAPHS)
        write_docx_simple(tmpd / "memo.docx", ODT_PARAGRAPHS)
        plan += [(tmpd / "letter.docx", "rtf", "letter.rtf"), (tmpd / "memo.docx", "odt", "memo.odt")]
        for src, fmt, name in plan:
            produced = soffice_convert(src, fmt, tmpd / "conv", profile)
            if produced:
                shutil.copy(produced, out / "legacy" / name)
                legacy_ok.append(name)
            else:
                print("skipped (no LibreOffice):", name)

    write_manifest(out, legacy_ok)
    total = sum(f.stat().st_size for f in out.rglob("*") if f.is_file())
    print(
        f"corpus: {sum(1 for f in out.rglob('*') if f.is_file()) - 1} files, {total / 1024:.0f} KiB in {out}"
    )


def write_manifest(out: Path, legacy_ok: list[str]) -> None:
    ocr_scan = " ".join(" ".join(p) for p in SCAN_PAGES)
    files: dict[str, dict] = {
        "text/notes.md": {"must": ["Лифты проверяются раз в год", "главный механик"]},
        "text/instruction.txt": {"must": ["страховочной привязью", "анкерные точки"]},
        "text/prices_cp1251.csv": {"must": ["Цемент М500", "68 900"]},
        "text/log_utf16.txt": {"must": ["Ошибка соединения с базой данных"]},
        "text/regulation.html": {
            "needs": ["docling"],
            "must": ["Регламент приёмки бетонных работ", "Защитный слой"],
            "must_not": ["не должно попасть в индекс"],
        },
        "text/handbook.epub": {
            "needs": ["docling"],
            "must": ["Приёмка бетонных работ", "защитного слоя арматуры"],
        },
        "code/RebarCalculator.cs": {"must": ["CalculateRebarMass", "Расчёт массы арматуры"]},
        "code/load_combinations.py": {"must": ["Сочетания нагрузок"]},
        "code/material_usage.sql": {"must": ["material_usage"]},
        "code/settings.xml": {"must": ["Каталог шаблонов отчётов"]},
        "office/technical_spec.docx": {
            "needs": ["docling"],
            "must": ["ГОСТ 30247.0-94", "водонепроницаемости W8", "Плотность, кг/м3"],
        },
        "office/materials.xlsx": {"needs": ["docling"], "must": ["Сталь С345", "Масса 1 м, кг"]},
        "office/kickoff.pptx": {"needs": ["docling"], "must": ["Пилотный запуск модуля планируется на март"]},
        "pdf/standard_text.pdf": {"must": ["ГОСТ Р 21.101-2020", "Основная надпись", "297×420"]},
        "pdf/drawing_sheet.pdf": {"must": ["Разрез 1-1", "21-ПЗ-АР"], "page_picture": True},
        "pdf/mixed.pdf": {"must": ["Бетонирование фундаментной плиты завершено 18 марта"]},
        "pdf/scan_2pages.pdf": {
            "needs": ["ocr"],
            "ocr_truth": ocr_scan,
            "min_recall": 0.85,
            "pages": 2,
        },
        "images/photo_page.jpg": {
            "needs": ["ocr"],
            "ocr_truth": " ".join(PHOTO_LINES),
            "min_recall": 0.8,
        },
        "images/fax_2pages.tif": {
            "needs": ["ocr"],
            "ocr_truth": ocr_scan,
            "min_recall": 0.8,
            "pages": 2,
        },
        "images/photo_rotated.jpg": {
            "needs": ["ocr"],
            "ocr_truth": " ".join(PHOTO_LINES),
            "min_recall": 0.75,
        },
        "images/stamp_titleblock.png": {
            "needs": ["ocr"],
            "ocr_truth": " ".join(f"{k} {v}" for k, v in TITLEBLOCK),
            "min_recall": 0.7,
        },
        "images/section_a_a.png": {
            "needs": ["ocr"],
            "ocr_truth": "Разрез А-А Отм. +3,600 Отм. 0,000 Фундаментная плита h=400 Масштаб 1:50",
            "min_recall": 0.7,
        },
        "images/scan_table.png": {
            "needs": ["ocr"],
            "ocr_truth": "Сортамент прокатных профилей Двутавр 20Б1 21,0 Двутавр 25Б1 27,9 Швеллер 20П 18,4",
            "min_recall": 0.3,
            "hard": True,
        },
        "images/site_photo.jpg": {"needs": ["vision"], "picture_only": True},
        "drawings/plan_floor1.dxf": {
            "must": ["101 Холл", "102 Кабинет", "Экспликация помещений", "21-ПЗ-АР", "Жилой дом № 5", "12000"]
        },
        "drawings/detail_k1.dxf": {"must": ["Узел К-1", "Анкерные болты М24", "Сталь С345"]},
    }
    legacy_must = {
        "old_spec.doc": ["ГОСТ 30247.0-94"],
        "old_materials.xls": ["Сталь С345"],
        "old_kickoff.ppt": ["Пилотный запуск модуля"],
        "prices.ods": ["Сталь С345"],
        "letter.rtf": ["Письмо о переносе сроков поставки"],
        "memo.odt": ["Служебная записка"],
    }
    for name in legacy_ok:
        files[f"legacy/{name}"] = {"needs": ["docling", "soffice"], "must": legacy_must[name]}

    def q(query, expect, needs=(), note=""):
        return {"q": query, "expect": expect, "needs": list(needs), "note": note}

    queries = [
        q("предел огнестойкости R90 толщина покрытия", ["pdf/scan_2pages.pdf"], ["ocr"]),
        q("журнал входного контроля акт № 47 сертификат 5589", ["pdf/scan_2pages.pdf"], ["ocr"]),
        q("заменить бетон на B35 фундаментная плита", ["images/photo_page.jpg"], ["ocr"]),
        q(
            "шифр 21-ПЗ-АР лист 3",
            ["drawings/plan_floor1.dxf", "images/stamp_titleblock.png", "pdf/drawing_sheet.pdf"],
        ),
        q("ГОСТ Р 21.101-2020", ["pdf/standard_text.pdf", "text/regulation.html"]),
        q("формат А3 размер 297×420", ["pdf/standard_text.pdf"]),
        q("масса 1 м двутавр 25Б1", ["images/scan_table.png", "pdf/mixed.pdf"], ["ocr"]),
        q("плотность стали С345", ["office/materials.xlsx", "office/technical_spec.docx"]),
        q("расчёт массы арматуры", ["code/RebarCalculator.cs"]),
        q("Кабинет 102 экспликация помещений", ["drawings/plan_floor1.dxf"]),
        q("анкерные болты М24", ["drawings/detail_k1.dxf"]),
        q("цена цемента тонна", ["text/prices_cp1251.csv"]),
        q("ошибка соединения с базой данных", ["text/log_utf16.txt"]),
        q("разрез А-А отметка +3,600", ["images/section_a_a.png", "pdf/mixed.pdf"], ["ocr"]),
        q("огнестойкость несущих конструкций ГОСТ 30247.0-94", ["office/technical_spec.docx"]),
        q("пилотный запуск модуля март", ["office/kickoff.pptx"]),
        q("приёмка бетонных работ глава 2", ["text/handbook.epub", "text/regulation.html"]),
        q("лифты проверяются раз в год", ["text/notes.md"]),
        q("страховочная привязь работы на высоте", ["text/instruction.txt"]),
        q("прочность бетона на 7 сутки", ["pdf/mixed.pdf"]),
        q("перенос срока поставки колонн К-1", ["legacy/letter.rtf"], ["soffice"]),
        q("приказ ответственный за приёмку арматуры Орлов", ["legacy/memo.odt"], ["soffice"]),
        q(
            "как долго конструкция выдерживает огонь",
            ["office/technical_spec.docx", "pdf/scan_2pages.pdf"],
            ["semantic"],
            "paraphrase, needs real embeddings",
        ),
        q(
            "сколько стоит арматура",
            ["text/prices_cp1251.csv"],
            ["semantic"],
            "paraphrase, needs real embeddings",
        ),
        q(
            "башенный кран на строительной площадке",
            ["images/site_photo.jpg"],
            ["vision"],
            "needs a real vision model",
        ),
    ]
    queries = [
        x
        for x in queries
        if all(not e.startswith("legacy/") or e.split("/", 1)[1] in legacy_ok for e in x["expect"])
    ]
    (out / "manifest.json").write_text(
        json.dumps({"files": files, "queries": queries}, ensure_ascii=False, indent=2), encoding="utf-8"
    )


if __name__ == "__main__":
    main()
