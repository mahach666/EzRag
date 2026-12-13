from __future__ import annotations

import pytest

import samples
from conftest import file_by_name, index_all, upload


def test_text_markdown_csv_and_code_are_found(client, tmp_path):
    upload(
        client,
        "заметка.txt",
        "Совещание по ГОСТ 21.101-2020 назначено на пятницу.\n\nВторой абзац про лифты.".encode(),
    )
    upload(
        client,
        "readme.md",
        "# Установка\n\nЗапустите docker compose up.\n\n## Настройка\n\nУкажите ключ.".encode(),
    )
    upload(client, "данные.csv", "Материал;Цена\nБетон;5400\nСталь;82000\n".encode("cp1251"))
    upload(client, "src/Calc.cs", b"public class Calc { public int Add(int a, int b) => a + b; }\n")
    st = index_all(client)
    assert st["counts"]["indexed"] == 4 and st["counts"]["failed"] == 0

    r = client.post("/api/search", json={"query": "ГОСТ 21.101-2020"}).json()
    assert r["hits"][0]["file"] == "заметка.txt"
    r = client.post("/api/search", json={"query": "сколько стоит сталь"}).json()
    assert any(h["file"] == "данные.csv" and h["kind"] == "table" for h in r["hits"])
    r = client.post("/api/search", json={"query": "Add int", "kind": "code"}).json()
    assert r["hits"] and r["hits"][0]["file"] == "src/Calc.cs"
    r = client.post("/api/search", json={"query": "ключ", "file": "readme"}).json()
    assert r["hits"][0]["heading"].endswith("Настройка")


def test_upload_replace_delete_and_pending_counter(client):
    res = upload(client, "a.txt", b"first version about apples")
    assert client.get("/api/status").json()["pending"] == 1
    index_all(client)
    assert client.get("/api/status").json()["pending"] == 0
    # same content again is a no-op, new content replaces and needs indexing again
    assert upload(client, "a.txt", b"first version about apples")["replaced"] is False
    assert upload(client, "a.txt", b"second version about pears")["replaced"] is True
    assert client.get("/api/status").json()["pending"] == 1
    index_all(client)
    hits = client.post("/api/search", json={"query": "pears"}).json()["hits"]
    assert hits and "second version" in hits[0]["text"]
    assert all(
        "apples" not in h["text"] for h in client.post("/api/search", json={"query": "apples"}).json()["hits"]
    )
    assert client.delete(f"/api/files/{res['id']}").status_code == 404  # replaced file got a new id
    fid = file_by_name(client, "a.txt")["id"]
    assert client.delete(f"/api/files/{fid}").status_code == 200
    assert client.get("/api/files").json() == []
    assert client.post("/api/search", json={"query": "pears"}).json()["hits"] == []


def test_unsupported_and_empty_files_get_clear_errors(client):
    upload(client, "blob.bin", bytes(range(256)) * 20)
    upload(client, "empty.txt", b"   \n  ")
    index_all(client)
    assert file_by_name(client, "blob.bin")["status"] == "unsupported"
    f = file_by_name(client, "empty.txt")
    assert f["status"] == "error" and "empty" in f["error"].lower()


def test_images_are_described_by_vision_and_findable(client):
    upload(client, "foto.png", samples.png_bytes("PUMP ROOM", (640, 480)))
    index_all(client)
    f = file_by_name(client, "foto.png")
    assert f["status"] == "indexed", f
    hits = client.post("/api/search", json={"query": "тестовое описание figure"}).json()["hits"]
    assert hits and hits[0]["kind"] == "figure" and hits[0]["has_image"]
    img = client.get(f"/api/chunks/{hits[0]['chunk_id']}/image")
    assert img.status_code == 200 and img.headers["content-type"] == "image/jpeg"


def test_scanned_pdf_pages_go_to_vision(client, tmp_path):
    pdf = tmp_path / "scan.pdf"
    samples.make_pdf(pdf, text_pages=["Приложение А. Нормы по ГОСТ 12345-2000."], scan_pages=2)
    upload(client, "scan.pdf", pdf.read_bytes())
    index_all(client)
    f = file_by_name(client, "scan.pdf")
    assert f["status"] == "indexed", f
    assert f["pages"] == 3
    page_hits = client.post("/api/search", json={"query": "тестовое описание page", "kind": "page"}).json()[
        "hits"
    ]
    assert len(page_hits) == 2
    assert {h["page_from"] for h in page_hits} == {2, 3}
    assert client.get(f"/api/files/{f['id']}/page/1").status_code == 200


def test_dxf_text_and_picture(client, tmp_path):
    p = tmp_path / "plan.dxf"
    samples.make_dxf(p)
    upload(client, "чертежи/plan.dxf", p.read_bytes())
    index_all(client)
    f = file_by_name(client, "чертежи/plan.dxf")
    assert f["status"] == "indexed", f
    hits = client.post("/api/search", json={"query": "План этажа"}).json()["hits"]
    assert hits and "План этажа" in hits[0]["text"]
    stamp = client.post("/api/search", json={"query": "Лист 7 из 12"}).json()["hits"]
    assert stamp and "Лист 7" in stamp[0]["text"]
    figs = client.post("/api/search", json={"query": "рисунок", "kind": "figure"}).json()["hits"]
    assert figs and figs[0]["has_image"]


def test_no_embeddings_means_keyword_search_still_works(core, client):
    core.settings.update({"embeddings": {"enabled": False}})
    upload(client, "x.txt", "Огнезащита стальных конструкций выполняется составами.".encode())
    index_all(client)
    st = client.get("/api/status").json()
    assert st["semantic"] is False
    assert (
        "огнезащит"
        in client.post("/api/search", json={"query": "огнезащита"}).json()["hits"][0]["text"].lower()
    )
    f = file_by_name(client, "x.txt")
    assert any(w["code"] == "no_embeddings" for w in f["warnings"])


def test_changing_the_embedding_model_reembeds_on_next_index(core, client):
    upload(client, "m.txt", "Тест смены модели эмбеддингов".encode())
    index_all(client)
    assert client.get("/api/status").json()["pending"] == 0
    from docshelf.models import FakeEmbedder

    orig = FakeEmbedder.__init__

    def patched(self, dim=64):
        orig(self, dim)

    FakeEmbedder.__init__ = patched  # a different dimension means a different model id
    try:
        core.settings.update({"embeddings": {"model": "fake2"}})
        core._embedder = None
        assert client.get("/api/status").json()["pending"] == 1
        index_all(client)
        assert client.get("/api/status").json()["pending"] == 0
    finally:
        FakeEmbedder.__init__ = orig


def test_cancel_and_status_fields(client):
    for i in range(3):
        upload(client, f"f{i}.txt", f"документ номер {i}".encode())
    client.post("/api/index", json={})
    client.post("/api/index/cancel")
    wait = client.get("/api/status").json()
    assert "counts" in wait


@pytest.mark.soffice
def test_legacy_doc_is_converted_and_read(client, tmp_path):
    from docshelf.extract.office import soffice_path

    if not soffice_path():
        pytest.skip("LibreOffice missing")
    pytest.importorskip("docling")
    import subprocess

    docx = tmp_path / "in.docx"
    samples.make_docx(docx)
    subprocess.run(
        ["soffice", "--headless", "--convert-to", "doc", "--outdir", str(tmp_path), str(docx)],
        check=True,
        capture_output=True,
        timeout=180,
    )
    upload(client, "старый.doc", (tmp_path / "in.doc").read_bytes())
    index_all(client)
    f = file_by_name(client, "старый.doc")
    assert f["status"] == "indexed", f
    hits = client.post("/api/search", json={"query": "предел огнестойкости"}).json()["hits"]
    assert hits and hits[0]["file"] == "старый.doc"


@pytest.mark.docling
def test_office_formats_via_docling(client, tmp_path):
    pytest.importorskip("docling")
    d, x, p = tmp_path / "t.docx", tmp_path / "t.xlsx", tmp_path / "t.pptx"
    samples.make_docx(d)
    samples.make_xlsx(x)
    samples.make_pptx(p)
    upload(client, "t.docx", d.read_bytes())
    upload(client, "t.xlsx", x.read_bytes())
    upload(client, "t.pptx", p.read_bytes())
    index_all(client)
    for n in ("t.docx", "t.xlsx", "t.pptx"):
        f = file_by_name(client, n)
        assert f["status"] == "indexed", f
    r = client.post("/api/search", json={"query": "предел огнестойкости ГОСТ 30247.0-94"}).json()["hits"]
    assert r and r[0]["file"] == "t.docx"
    tbl = client.post("/api/search", json={"query": "Плотность стали", "kind": "table"}).json()["hits"]
    assert tbl and tbl[0]["file"] == "t.xlsx" and "7850" in tbl[0]["text"]
    pic = client.post("/api/search", json={"query": "схема узла", "kind": "figure", "file": "t.docx"}).json()[
        "hits"
    ]
    assert pic and pic[0]["has_image"]
    slide = client.post("/api/search", json={"query": "пилотный запуск модуля"}).json()["hits"]
    assert slide and slide[0]["file"] == "t.pptx"
