from __future__ import annotations

import asyncio
import socket
import threading
import time

import httpx2
import pytest
import uvicorn
from mcp import Client
from mcp.client.streamable_http import streamable_http_client

import samples
from docshelf.api import create_app
from docshelf.core import Core


def _free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


@pytest.fixture()
def server(tmp_path):
    core = Core(tmp_path / "data")
    core.settings.update(
        {
            "embeddings": {"enabled": True, "base_url": "fake:", "model": "fake"},
            "vision": {"enabled": True, "base_url": "fake:", "model": "fake"},
        }
    )
    pdf = tmp_path / "gost.pdf"
    samples.make_pdf(
        pdf,
        text_pages=[
            "ГОСТ Р 21.101-2020. Основные требования к проектной документации.",
            "Лист 2. Продолжение основных требований к проектной документации.",
        ],
        scan_pages=1,
    )
    import io

    core.save_upload("gost.pdf", io.BytesIO(pdf.read_bytes()), 10**8)
    core.save_upload("note.txt", io.BytesIO("Просто заметка про лифты.".encode()), 10**8)
    core.worker.enqueue(core.pending_ids())
    deadline = time.time() + 60
    while time.time() < deadline and (core.worker.busy or core.db.counts()["indexed"] < 2):
        time.sleep(0.1)
    port = _free_port()
    config = uvicorn.Config(create_app(core), host="127.0.0.1", port=port, log_level="warning")
    srv = uvicorn.Server(config)
    t = threading.Thread(target=srv.run, daemon=True)
    t.start()
    while not srv.started:
        time.sleep(0.05)
    yield core, f"http://127.0.0.1:{port}"
    srv.should_exit = True
    t.join(5)


def run(coro):
    return asyncio.run(coro)


def test_mcp_requires_key(server):
    _core, base = server
    r = httpx2.post(
        base + "/mcp",
        json={"jsonrpc": "2.0", "id": 1, "method": "ping"},
        headers={"Accept": "application/json, text/event-stream"},
    )
    assert r.status_code == 401


def test_mcp_tools_end_to_end(server):
    core, base = server
    key = core.settings.current.access_key

    async def scenario():
        async with httpx2.AsyncClient(
            headers={"Authorization": f"Bearer {key}"}, timeout=httpx2.Timeout(30, read=60)
        ) as http:
            transport = streamable_http_client(base + "/mcp", http_client=http)
            async with Client(transport) as client:
                tools = {t.name for t in (await client.list_tools()).tools}
                assert {"search", "read_file", "list_files", "get_image"} <= tools

                res = await client.call_tool("search", {"query": "ГОСТ 21.101-2020", "limit": 3})
                text = res.content[0].text
                assert "gost.pdf" in text and "p. 1" in text

                listing = (await client.call_tool("list_files", {})).content[0].text
                assert "gost.pdf" in listing and "note.txt" in listing

                page = (await client.call_tool("read_file", {"file": "gost", "page": 2})).content[0].text
                assert "Лист 2" in page

                hits = core.search.search("тестовое описание page", kind="page")
                assert hits
                img = await client.call_tool("get_image", {"chunk_id": hits[0].chunk_id})
                assert img.content[0].type == "image"

                pg = await client.call_tool("get_image", {"file": "gost.pdf", "page": 1})
                assert pg.content[0].type == "image"

                bad = await client.call_tool("read_file", {"file": "nope"})
                assert bad.is_error

    run(scenario())


def test_mcp_key_in_query_string(server):
    core, base = server
    key = core.settings.current.access_key

    async def scenario():
        async with httpx2.AsyncClient(timeout=httpx2.Timeout(30, read=60)) as http:
            transport = streamable_http_client(f"{base}/mcp?key={key}", http_client=http)
            async with Client(transport) as client:
                assert (await client.list_tools()).tools

    run(scenario())
