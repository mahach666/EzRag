"""REST API and web UI host."""

from __future__ import annotations

import contextlib
import io
import os
import secrets
from pathlib import Path

from fastapi import Body, Depends, FastAPI, File, Form, HTTPException, Query, Request, UploadFile
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import FileResponse, JSONResponse, Response
from PIL import Image, ImageDraw

from . import __version__
from .core import Core, UploadError
from .extract import capabilities
from .extract.base import guess_kind
from .mcp_server import build_mcp, mcp_asgi
from .models import ModelError, make_embedder, make_vision

WEB_DIR = Path(__file__).parent / "web"
MAX_UPLOAD_MB = int(os.environ.get("DOCSHELF_MAX_UPLOAD_MB", "600"))


def create_app(core: Core | None = None) -> FastAPI:
    core = core or Core()
    mcp = build_mcp(core)
    mcp_app = mcp_asgi(core, mcp)

    @contextlib.asynccontextmanager
    async def lifespan(app: FastAPI):
        async with mcp.session_manager.run():
            if core.settings.current.auto_index:
                core.worker.enqueue(core.pending_ids())
            yield
        core.close()

    app = FastAPI(
        title="DocShelf",
        version=__version__,
        lifespan=lifespan,
        docs_url="/api/docs",
        openapi_url="/api/openapi.json",
    )
    app.state.core = core
    app.add_middleware(
        CORSMiddleware,
        allow_origins=["*"],
        allow_methods=["*"],
        allow_headers=["*"],
        expose_headers=["Mcp-Session-Id"],
    )

    def require_key(request: Request) -> None:
        provided = request.headers.get("x-access-key", "")
        auth = request.headers.get("authorization", "")
        if not provided and auth.lower().startswith("bearer "):
            provided = auth[7:].strip()
        if not provided:
            provided = request.query_params.get("key", "")
        expected = core.settings.current.access_key
        if not provided or not secrets.compare_digest(provided.encode(), expected.encode()):
            raise HTTPException(401, "Access key required")

    auth = [Depends(require_key)]

    # ------------------------------------------------------------------ open endpoints
    @app.get("/healthz")
    def healthz():
        return {"ok": True, "version": __version__}

    @app.get("/api/bootstrap")
    def bootstrap():
        """First visit: hand out the generated access key once so the browser can store it."""
        return {"key": core.settings.reveal_key_once(), "version": __version__}

    # ------------------------------------------------------------------ status
    @app.get("/api/status", dependencies=auth)
    def status():
        s = core.settings.current
        emb = core.embedder()
        working = core.db.query("SELECT id, name, stage FROM files WHERE status='working'")
        return {
            "version": __version__,
            "counts": core.db.counts(),
            "pending": len(core.pending_ids()),
            "busy": core.worker.busy,
            "working": [{"id": r["id"], "name": r["name"], "stage": r["stage"]} for r in working],
            "semantic": emb is not None,
            "embedding_model": emb.model_id if emb else "",
            "vision": core.vision() is not None,
            "capabilities": capabilities(),
            "auto_index": s.auto_index,
            "max_upload_mb": MAX_UPLOAD_MB,
        }

    # ------------------------------------------------------------------ files
    @app.get("/api/files", dependencies=auth)
    def list_files():
        return [core.file_dict(r) for r in core.db.list_files()]

    @app.post("/api/files", dependencies=auth)
    def upload(files: list[UploadFile] = File(...), paths: list[str] = Form(default=[])):
        results = []
        for i, f in enumerate(files):
            name = paths[i] if i < len(paths) and paths[i] else (f.filename or "")
            try:
                fid, replaced = core.save_upload(name, f.file, MAX_UPLOAD_MB * 1024 * 1024)
                results.append(
                    {"ok": True, "id": fid, "name": core.db.get_file(fid)["name"], "replaced": replaced}
                )
            except UploadError as e:
                results.append({"ok": False, "name": name, "error": str(e)})
        return {"results": results, "pending": len(core.pending_ids())}

    @app.get("/api/files/{file_id}", dependencies=auth)
    def get_file(file_id: int):
        row = core.db.get_file(file_id)
        if row is None:
            raise HTTPException(404, "No such file")
        return core.file_dict(row)

    @app.delete("/api/files/{file_id}", dependencies=auth)
    def delete_file(file_id: int):
        if core.db.get_file(file_id) is None:
            raise HTTPException(404, "No such file")
        core.delete_file(file_id)
        return {"ok": True}

    @app.post("/api/files/delete", dependencies=auth)
    def delete_many(ids: list[int] = Body(embed=True)):
        for fid in ids:
            if core.db.get_file(fid) is not None:
                core.delete_file(fid)
        return {"ok": True, "deleted": len(ids)}

    @app.get("/api/files/{file_id}/chunks", dependencies=auth)
    def file_chunks(file_id: int, offset: int = 0, limit: int = Query(60, le=200), full: bool = False):
        row = core.db.get_file(file_id)
        if row is None:
            raise HTTPException(404, "No such file")
        rows = core.db.file_chunks(file_id)
        items = [
            {
                "id": c["id"],
                "kind": c["kind"],
                "page_from": c["page_from"],
                "page_to": c["page_to"],
                "heading": c["heading"],
                "has_image": bool(c["image"]),
                "text": c["text"] if full else c["text"][:900],
                "truncated": (not full) and len(c["text"]) > 900,
            }
            for c in rows[offset : offset + limit]
        ]
        return {"total": len(rows), "items": items, "file": core.file_dict(row)}

    @app.get("/api/files/{file_id}/download", dependencies=auth)
    def download(file_id: int):
        row = core.db.get_file(file_id)
        if row is None:
            raise HTTPException(404, "No such file")
        return FileResponse(core.file_path(row), filename=Path(row["name"]).name)

    @app.get("/api/files/{file_id}/page/{page}", dependencies=auth)
    def page_image(file_id: int, page: int):
        row = core.db.get_file(file_id)
        if row is None:
            raise HTTPException(404, "No such file")
        try:
            data, mime = core.page_image(row, page)
        except LookupError as e:
            raise HTTPException(404, str(e)) from e
        except Exception as e:  # noqa: BLE001
            raise HTTPException(400, str(e)) from e
        return Response(data, media_type=mime)

    @app.get("/api/chunks/{chunk_id}/image", dependencies=auth)
    def chunk_image(chunk_id: int):
        got = core.chunk_image(chunk_id)
        if got is None:
            raise HTTPException(404, "No picture")
        return Response(got[0], media_type=got[1], headers={"Cache-Control": "private, max-age=3600"})

    # ------------------------------------------------------------------ indexing
    @app.post("/api/index", dependencies=auth)
    def index(body: dict | None = Body(default=None)):
        body = body or {}
        reread = bool(body.get("reread"))
        ids = body.get("ids")
        if not ids:
            ids = core.pending_ids()
        n = core.worker.enqueue([int(i) for i in ids], force_reread=reread)
        return {"queued": n}

    @app.post("/api/index/cancel", dependencies=auth)
    def cancel():
        core.worker.cancel()
        return {"ok": True}

    # ------------------------------------------------------------------ search
    @app.post("/api/search", dependencies=auth)
    def search(body: dict = Body(...)):
        query = str(body.get("query", "")).strip()
        if not query:
            raise HTTPException(400, "Empty query")
        try:
            hits = core.search.search(
                query,
                limit=int(body.get("limit", 8)),
                file=body.get("file") or None,
                kind=body.get("kind") or None,
            )
        except ModelError as e:
            raise HTTPException(502, str(e)) from e
        return {"hits": [h.to_dict(snippet=1200) | {"file_id": h.file_id} for h in hits]}

    # ------------------------------------------------------------------ settings
    @app.get("/api/settings", dependencies=auth)
    def get_settings():
        return core.settings.public_view()

    @app.put("/api/settings", dependencies=auth)
    def put_settings(patch: dict = Body(...)):
        core.settings.update(patch)
        return core.settings.public_view()

    @app.post("/api/settings/test", dependencies=auth)
    def test_settings(body: dict = Body(...)):
        target = body.get("target")
        s = core.settings.current
        try:
            if target == "embeddings":
                emb = make_embedder(s.embeddings)
                if emb is None:
                    return {"ok": False, "error": "Fill in the address and the model, and switch it on."}
                v = emb.embed_documents(["проверка связи"])
                return {"ok": True, "detail": f"{v.shape[1]} dimensions"}
            if target == "vision":
                vis = make_vision(s.vision)
                if vis is None:
                    return {"ok": False, "error": "Fill in the address and the model, and switch it on."}
                img = Image.new("RGB", (320, 120), "white")
                ImageDraw.Draw(img).text((20, 50), "DocShelf TEST 42", fill="black")
                buf = io.BytesIO()
                img.save(buf, "PNG")
                text = vis.describe(buf.getvalue(), "figure")
                return {"ok": True, "detail": text[:200]}
        except ModelError as e:
            return {"ok": False, "error": str(e)}
        except Exception as e:  # noqa: BLE001
            return {"ok": False, "error": f"{type(e).__name__}: {e}"}
        raise HTTPException(400, "Unknown target")

    @app.post("/api/key/rotate", dependencies=auth)
    def rotate():
        return {"key": core.settings.rotate_key()}

    @app.get("/api/connect", dependencies=auth)
    def connect(request: Request):
        base = os.environ.get("DOCSHELF_PUBLIC_URL") or str(request.base_url).rstrip("/")
        return {"mcp_url": base + "/mcp", "base_url": base, "key": core.settings.current.access_key}

    @app.get("/api/kinds")
    def kinds():
        return {"example": guess_kind(".pdf")}

    # ------------------------------------------------------------------ UI
    @app.get("/", include_in_schema=False)
    def index_page():
        return FileResponse(WEB_DIR / "index.html", headers={"Cache-Control": "no-cache"})

    @app.get("/static/{name:path}", include_in_schema=False)
    def static_file(name: str):
        target = (WEB_DIR / name).resolve()
        if WEB_DIR.resolve() not in target.parents or not target.is_file():
            raise HTTPException(404)
        return FileResponse(target, headers={"Cache-Control": "no-cache"})

    @app.exception_handler(UploadError)
    async def upload_error(_request, exc):  # pragma: no cover - defensive
        return JSONResponse({"detail": str(exc)}, status_code=400)

    # MCP lives at /mcp; mounted last so every route above wins.
    app.mount("/", mcp_app)
    return app
