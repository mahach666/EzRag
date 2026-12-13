"""Black-box check of a running DocShelf server (REST + MCP), used by CI and for manual checks.

    python scripts/smoke.py http://127.0.0.1:8765 <access key> [--skip-ocr]

It uploads generated Russian samples (text, Word, Excel, a scan as PNG and as image-only PDF), presses
Index, waits, then searches over REST and calls the MCP tools.  The server should run with fake
providers (DOCSHELF_EMBED_URL=fake: DOCSHELF_VISION_URL=fake:) so no key or network is needed; the OCR
check only passes when Tesseract (or another OCR engine) really reads the scan.
Needs the dev extras (python-docx, openpyxl, reportlab, pillow) and httpx.
"""

from __future__ import annotations

import argparse
import asyncio
import io
import sys
import tempfile
import time
from pathlib import Path

import httpx

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tests"))

import samples  # noqa: E402  (tests/samples.py builds the files)

FONTS = (
    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
    "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
    "C:/Windows/Fonts/arial.ttf",
)

SCAN_LINES = ["Огнезащита стальных конструкций", "ГОСТ 12.1.044-2018", "Пределы огнестойкости"]


def scan_png() -> bytes:
    from PIL import Image, ImageDraw, ImageFont

    font_path = next((p for p in FONTS if Path(p).exists()), None)
    font = ImageFont.truetype(font_path, 44) if font_path else ImageFont.load_default()
    im = Image.new("RGB", (1300, 420), "white")
    d = ImageDraw.Draw(im)
    for i, line in enumerate(SCAN_LINES):
        d.text((50, 40 + i * 110), line, fill="black", font=font)
    buf = io.BytesIO()
    im.save(buf, "PNG")
    return buf.getvalue()


def scan_pdf(png: bytes, path: Path) -> None:
    from reportlab.lib.pagesizes import A4, landscape
    from reportlab.lib.utils import ImageReader
    from reportlab.pdfgen import canvas

    w, h = landscape(A4)
    c = canvas.Canvas(str(path), pagesize=(w, h))
    c.drawImage(ImageReader(io.BytesIO(png)), 20, h / 2 - 140, w - 40, (w - 40) * 420 / 1300)
    c.showPage()
    c.save()


class Check:
    def __init__(self) -> None:
        self.failed: list[str] = []

    def ok(self, cond: bool, what: str, detail: str = "") -> None:
        print(("  ok   " if cond else "  FAIL ") + what + (f"  [{detail}]" if detail and not cond else ""))
        if not cond:
            self.failed.append(what)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("base")
    ap.add_argument("key")
    ap.add_argument("--skip-ocr", action="store_true", help="do not require OCR of the scan")
    ap.add_argument("--timeout", type=int, default=600)
    args = ap.parse_args()
    base = args.base.rstrip("/")
    chk = Check()
    http = httpx.Client(base_url=base, headers={"Authorization": f"Bearer {args.key}"}, timeout=60)

    print("server")
    chk.ok(http.get("/healthz").status_code == 200, "healthz answers")
    chk.ok(httpx.get(base + "/api/status").status_code == 401, "API refuses requests without the key")
    st = http.get("/api/status").json()
    caps = st.get("capabilities") or {}
    print("  capabilities:", caps)
    if not args.skip_ocr:
        chk.ok(
            all(caps.get(k) for k in ("docling", "libreoffice", "tesseract")),
            "server has Docling, LibreOffice and Tesseract",
            str(caps),
        )

    with tempfile.TemporaryDirectory() as tmp:
        tmpdir = Path(tmp)
        docx, xlsx = tmpdir / "report.docx", tmpdir / "table.xlsx"
        samples.make_docx(docx)
        samples.make_xlsx(xlsx)
        png = scan_png()
        pdf = tmpdir / "scan.pdf"
        scan_pdf(png, pdf)
        files = [
            ("note.txt", "Заметка: лифты проверяются раз в год.".encode()),
            ("report.docx", docx.read_bytes()),
            ("table.xlsx", xlsx.read_bytes()),
            ("scan.png", png),
            ("scan.pdf", pdf.read_bytes()),
        ]
        print("upload")
        for name, data in files:
            r = http.post("/api/files", files={"files": (name, data, "application/octet-stream")})
            chk.ok(r.status_code == 200, f"upload {name}", r.text[:200])

    print("index")
    chk.ok(http.post("/api/index", json={}).status_code == 200, "index started")
    deadline = time.time() + args.timeout
    while time.time() < deadline:
        st = http.get("/api/status").json()
        if not st["busy"] and not st["working"]:
            break
        time.sleep(1)
    listing = {f["name"]: f for f in http.get("/api/files").json()}
    for name, _ in files:
        f = listing.get(name, {})
        detail = f"{f.get('status')} {f.get('error') or ''}"
        required = not (args.skip_ocr and name.startswith("scan"))
        if required:
            chk.ok(f.get("status") == "indexed", f"{name} indexed", detail)
        else:
            print(f"  --   {name}: {detail}")

    print("search over REST")

    def search(query: str, **extra) -> list[dict]:
        return http.post("/api/search", json={"query": query, "limit": 8, **extra}).json()["hits"]

    chk.ok(any(h["file"] == "note.txt" for h in search("лифты проверяются")), "txt found")
    chk.ok(
        any(h["file"] == "report.docx" and "30247" in h["text"] for h in search("ГОСТ 30247.0-94")),
        "docx found by the standard number",
    )
    chk.ok(
        any(h["file"] == "table.xlsx" and "Сталь" in h["text"] for h in search("Сталь С345 плотность")),
        "xlsx table found",
    )
    if not args.skip_ocr:
        scan_hits = [h for h in search("огнезащита стальных конструкций") if h["file"].startswith("scan.")]
        text_hits = [
            h for h in scan_hits if h["kind"] not in ("figure", "page") and "огнезащит" in h["text"].lower()
        ]
        chk.ok(
            bool(text_hits),
            "OCR read the Russian scan",
            f"scan hits: {[(h['file'], h['kind']) for h in scan_hits]}",
        )
        gost = [h for h in search("12.1.044-2018") if h["file"].startswith("scan.")]
        chk.ok(bool(gost), "OCR kept the standard number searchable")

    print("MCP")

    async def mcp_scenario() -> None:
        import httpx2
        from mcp import Client
        from mcp.client.streamable_http import streamable_http_client

        async with httpx2.AsyncClient(
            headers={"Authorization": f"Bearer {args.key}"}, timeout=httpx2.Timeout(30, read=120)
        ) as h:
            async with Client(streamable_http_client(base + "/mcp", http_client=h)) as client:
                tools = {t.name for t in (await client.list_tools()).tools}
                chk.ok(
                    {"search", "read_file", "list_files", "get_image"} <= tools,
                    "MCP tools listed",
                    str(tools),
                )
                res = await client.call_tool("search", {"query": "лифты проверяются", "limit": 3})
                chk.ok("note.txt" in res.content[0].text, "MCP search finds the text file")
                lst = (await client.call_tool("list_files", {})).content[0].text
                chk.ok("scan.pdf" in lst and "report.docx" in lst, "MCP list_files")
                img = await client.call_tool("get_image", {"file": "scan.pdf", "page": 1})
                chk.ok(bool(img.content) and img.content[0].type == "image", "MCP get_image returns an image")

    asyncio.run(mcp_scenario())
    anon = httpx.post(
        base + "/mcp",
        json={"jsonrpc": "2.0", "id": 1, "method": "ping"},
        headers={"Accept": "application/json, text/event-stream"},
    )
    chk.ok(anon.status_code == 401, "MCP refuses requests without the key")

    print()
    if chk.failed:
        print(f"{len(chk.failed)} check(s) failed:", *chk.failed, sep="\n  - ")
        return 1
    print("all checks passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
