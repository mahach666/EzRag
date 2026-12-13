from __future__ import annotations

import io
import time
from pathlib import Path

import pytest
from fastapi.testclient import TestClient

from docshelf.api import create_app
from docshelf.core import Core


@pytest.fixture()
def core(tmp_path: Path):
    c = Core(tmp_path / "data")
    c.settings.update(
        {
            "embeddings": {"enabled": True, "base_url": "fake:", "model": "fake"},
            "vision": {"enabled": True, "base_url": "fake:", "model": "fake"},
        }
    )
    yield c
    c.close()


@pytest.fixture()
def client(core: Core):
    app = create_app(core)
    with TestClient(app) as tc:
        tc.headers["Authorization"] = f"Bearer {core.settings.current.access_key}"
        yield tc


def upload(client: TestClient, name: str, data: bytes, path: str | None = None):
    files = {"files": (name, io.BytesIO(data), "application/octet-stream")}
    form = {"paths": path} if path else {}
    r = client.post("/api/files", files=files, data=form)
    assert r.status_code == 200, r.text
    return r.json()["results"][0]


def wait_idle(client: TestClient, timeout: float = 120.0) -> dict:
    deadline = time.time() + timeout
    while time.time() < deadline:
        st = client.get("/api/status").json()
        if not st["busy"] and not st["working"]:
            return st
        time.sleep(0.2)
    raise AssertionError("indexing did not finish")


def index_all(client: TestClient) -> dict:
    r = client.post("/api/index", json={})
    assert r.status_code == 200
    return wait_idle(client)


def file_by_name(client: TestClient, name: str) -> dict:
    for f in client.get("/api/files").json():
        if f["name"] == name:
            return f
    raise AssertionError(f"{name} not listed")
