from docshelf.chunking import build_chunks
from docshelf.extract.base import CODE, FIGURE, HEADING, TABLE, TEXT, Block
from docshelf.text import fts_body, fts_query, tokens


def test_russian_stemming_matches_forms():
    assert tokens("требования") == tokens("требованиям") or tokens("требования")[0].startswith("требован")
    a = set(tokens("Расчёт несущих конструкций"))
    b = set(tokens("расчет несущей конструкции"))
    assert a & b  # ё/е and word forms meet


def test_standard_numbers_stay_whole():
    t = tokens("ГОСТ Р 21.101-2020 п. 5.2.3")
    assert "21_101_2020" in t
    assert "5_2_3" in t
    assert "2020" in t


def test_fts_query_is_or_of_quoted_terms():
    q = fts_query("ГОСТ 21.101-2020")
    assert '"21_101_2020"' in q and " OR " in q


def test_fts_body_roundtrip():
    assert "21_101_2020" in fts_body("см. ГОСТ 21.101-2020").split()


def test_chunks_keep_headings_pages_tables_and_figures():
    blocks = [
        Block(HEADING, "Раздел 1", level=1, page=1),
        Block(TEXT, "Первый абзац. " * 20, page=1),
        Block(HEADING, "Подраздел", level=2, page=2),
        Block(TEXT, "Второй абзац.", page=2),
        Block(TABLE, "| a | b |\n|---|---|\n| 1 | 2 |", page=2, meta={"caption": "Таблица 1"}),
        Block(FIGURE, "Схема узла", page=3, image="figures/p3_1.png"),
        Block(CODE, "\n".join(f"line {i}" for i in range(200)), meta={"language": "python"}),
    ]
    chunks = build_chunks(blocks, "doc.pdf")
    kinds = [c.kind for c in chunks]
    assert "table" in kinds and "figure" in kinds and kinds.count("code") >= 3
    fig = next(c for c in chunks if c.kind == "figure")
    assert fig.image == "figures/p3_1.png" and fig.page_from == 3
    sub = next(c for c in chunks if "Второй абзац" in c.text)
    assert sub.heading == "Раздел 1 › Подраздел"
    tbl = next(c for c in chunks if c.kind == "table")
    assert tbl.text.startswith("Таблица 1")


def test_long_tables_repeat_the_header():
    rows = "\n".join(f"| {i} | значение {i} |" for i in range(2000))
    md = "| n | v |\n|---|---|\n" + rows
    chunks = build_chunks([Block(TABLE, md, page=1)], "t.xlsx")
    assert len(chunks) > 1
    assert all(c.text.startswith("| n | v |") for c in chunks)
