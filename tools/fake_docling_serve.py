"""A stand-in for docling-serve that needs no AI models, for tests and for machines without the real container.

It speaks the same async HTTP API DocShelf uses (health, convert/file/async, status/poll, result) and converts with
the `docling` Python library, but only formats that need no models work (docx, xlsx, pptx, html, md, epub, csv,
asciidoc ...). PDFs and images fail with a clear error, like the real service does when its models are missing.

    pip install docling fastapi uvicorn python-multipart
    python tools/fake_docling_serve.py --port 5001
"""

from __future__ import annotations

import argparse
import tempfile
import threading
import uuid
from pathlib import Path

import uvicorn
from fastapi import FastAPI, File, UploadFile
from fastapi.responses import JSONResponse

app = FastAPI(title="fake docling-serve")
TASKS: dict[str, dict] = {}
_converter = None
_lock = threading.Lock()


def converter():
    global _converter
    with _lock:
        if _converter is None:
            from docling.document_converter import DocumentConverter

            _converter = DocumentConverter()
        return _converter


def run(task_id: str, path: Path) -> None:
    task = TASKS[task_id]
    task["task_status"] = "started"
    try:
        if path.suffix.lower() in {".pdf", ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp", ".gif", ".webp"}:
            raise RuntimeError("this stand-in has no PDF/image models (use the real docling-serve)")
        doc = converter().convert(str(path)).document
        task["result"] = {
            "document": {"filename": path.name, "json_content": doc.export_to_dict()},
            "status": "success",
            "errors": [],
            "processing_time": 0.1,
        }
        task["task_status"] = "success"
    except Exception as e:  # noqa: BLE001
        task["task_status"] = "failure"
        task["error_message"] = f"{type(e).__name__}: {e}"
    finally:
        task["done"].set()


def view(task_id: str) -> dict:
    t = TASKS[task_id]
    out = {"task_id": task_id, "task_type": "convert", "task_status": t["task_status"], "task_position": 0}
    if t.get("error_message"):
        out["error_message"] = t["error_message"]
    return out


@app.get("/health")
def health():
    return {"status": "ok"}


@app.post("/v1/convert/file/async")
async def convert_async(files: UploadFile = File(...)):
    task_id = uuid.uuid4().hex
    folder = Path(tempfile.mkdtemp(prefix="fakedocling-"))
    path = folder / (Path(files.filename or "file").name)
    path.write_bytes(await files.read())
    TASKS[task_id] = {"task_status": "pending", "done": threading.Event()}
    threading.Thread(target=run, args=(task_id, path), daemon=True).start()
    return view(task_id)


@app.get("/v1/status/poll/{task_id}")
def poll(task_id: str, wait: float = 0.0):
    if task_id not in TASKS:
        return JSONResponse({"detail": "Task not found."}, status_code=404)
    TASKS[task_id]["done"].wait(timeout=min(wait, 20.0))
    return view(task_id)


@app.get("/v1/result/{task_id}")
def result(task_id: str):
    t = TASKS.get(task_id)
    if not t or "result" not in t:
        return JSONResponse({"detail": "No result."}, status_code=404)
    return t["result"]


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=5001)
    a = ap.parse_args()
    uvicorn.run(app, host=a.host, port=a.port, log_level="warning")
