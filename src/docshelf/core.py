"""Application core: wires storage, readers, models, search and the background worker together."""

from __future__ import annotations

import hashlib
import re
import shutil
import threading
from pathlib import Path, PurePosixPath

from .config import SettingsStore, data_dir
from .db import Database
from .extract import ExtractorHub
from .extract.base import guess_kind
from .models import Embedder, Vision, make_embedder, make_vision
from .search import SearchEngine

MAX_NAME = 240
_BAD = re.compile(r'[\x00-\x1f<>:"|?*\\]')


class UploadError(ValueError):
    pass


def _safe_ext(ext: str) -> str:
    """Readers pick the format from the extension, so keep it (but only harmless characters)."""
    return ext if re.fullmatch(r"\.[a-z0-9]{1,10}", ext or "") else ""


def clean_name(raw: str) -> str:
    """Relative path with forward slashes; folder structure of an upload is kept."""
    raw = (raw or "").replace("\\", "/").strip().strip("/")
    parts = [
        p for p in PurePosixPath(raw).parts if p not in ("", ".", "..") and not re.fullmatch(r"[A-Za-z]:", p)
    ]
    parts = [_BAD.sub("_", p).strip(" .") for p in parts]
    parts = [p for p in parts if p]
    if not parts:
        raise UploadError("The file name is empty.")
    name = "/".join(parts)
    if len(name) > MAX_NAME:
        stem, dot, ext = name.rpartition(".")
        name = (stem[: MAX_NAME - len(ext) - 1] + dot + ext) if dot and len(ext) < 12 else name[:MAX_NAME]
    return name


class Core:
    def __init__(self, data: Path | None = None):
        self.data = Path(data) if data else data_dir()
        self.data.mkdir(parents=True, exist_ok=True)
        self.files_dir = self.data / "files"
        self.derived_dir = self.data / "derived"
        self.files_dir.mkdir(exist_ok=True)
        self.derived_dir.mkdir(exist_ok=True)
        self.settings = SettingsStore(self.data / "settings.json")
        self.db = Database(self.data / "docshelf.db")
        self.hub = ExtractorHub()
        self._lock = threading.Lock()
        self._embedder: tuple[tuple, Embedder | None] | None = None
        self._vision: tuple[tuple, Vision | None] | None = None
        self.search = SearchEngine(self.db, self.embedder)
        from .worker import Worker  # late import: the worker uses the core

        self.worker = Worker(self)

    # -- model clients (rebuilt when settings change) ---------------------------
    def embedder(self) -> Embedder | None:
        cfg = self.settings.current.embeddings
        sig = (
            cfg.enabled,
            cfg.base_url,
            cfg.model,
            cfg.api_key,
            cfg.dimensions,
            cfg.query_prefix,
            cfg.document_prefix,
        )
        with self._lock:
            if self._embedder is None or self._embedder[0] != sig:
                self._embedder = (sig, make_embedder(cfg))
            return self._embedder[1]

    def vision(self) -> Vision | None:
        cfg = self.settings.current.vision
        sig = (cfg.enabled, cfg.base_url, cfg.model, cfg.api_key, cfg.language)
        with self._lock:
            if self._vision is None or self._vision[0] != sig:
                self._vision = (sig, make_vision(cfg))
            return self._vision[1]

    # -- paths ---------------------------------------------------------------------
    def file_path(self, row) -> Path:
        return self.files_dir / str(row["id"]) / ("original" + _safe_ext(row["ext"]))

    def derived_path(self, file_id: int) -> Path:
        return self.derived_dir / str(file_id)

    # -- files ---------------------------------------------------------------------
    def save_upload(self, name: str, stream, max_bytes: int) -> tuple[int, bool]:
        """Store an uploaded file. Returns (file_id, replaced_existing)."""
        name = clean_name(name)
        ext = PurePosixPath(name).suffix.lower()
        tmp = (
            self.files_dir / f".upload-{threading.get_ident()}-{hashlib.sha1(name.encode()).hexdigest()[:8]}"
        )
        digest = hashlib.sha256()
        size = 0
        with tmp.open("wb") as out:
            while chunk := stream.read(1024 * 1024):
                size += len(chunk)
                if size > max_bytes:
                    out.close()
                    tmp.unlink(missing_ok=True)
                    raise UploadError(f"The file is larger than {max_bytes // (1024 * 1024)} MB.")
                digest.update(chunk)
                out.write(chunk)
        if size == 0:
            tmp.unlink(missing_ok=True)
            raise UploadError("The file is empty.")
        sha = digest.hexdigest()
        existing = self.db.get_file_by_name(name)
        replaced = False
        if existing:
            if existing["sha256"] == sha:
                tmp.unlink(missing_ok=True)
                return existing["id"], False
            self.worker.forget(existing["id"])
            self.delete_file(existing["id"])
            replaced = True
        file_id = self.db.add_file(name, ext, size, sha)
        target = self.files_dir / str(file_id)
        target.mkdir(parents=True, exist_ok=True)
        tmp.replace(target / ("original" + _safe_ext(ext)))
        if self.settings.current.auto_index:
            self.worker.enqueue([file_id])
        return file_id, replaced

    def delete_file(self, file_id: int) -> None:
        self.worker.forget(file_id)
        self.db.delete_file(file_id)
        shutil.rmtree(self.files_dir / str(file_id), ignore_errors=True)
        shutil.rmtree(self.derived_path(file_id), ignore_errors=True)

    def file_dict(self, row) -> dict:
        import json

        return {
            "id": row["id"],
            "name": row["name"],
            "ext": row["ext"],
            "kind": guess_kind(row["ext"]),
            "size": row["size"],
            "status": row["status"],
            "stage": row["stage"],
            "error": row["error"],
            "warnings": json.loads(row["warnings"] or "[]"),
            "parser": row["parser"],
            "pages": row["pages"],
            "chunks": row["chunk_count"],
            "figures": row["figure_count"],
            "added_at": row["added_at"],
            "indexed_at": row["indexed_at"],
        }

    # -- images ----------------------------------------------------------------------
    def chunk_image(self, chunk_id: int) -> tuple[bytes, str] | None:
        """The picture a chunk was made from (figure crop, page render, whole image), if it has one."""
        c = self.db.get_chunk(chunk_id)
        if not c or not c["image"]:
            return None
        path = (self.derived_path(c["file_id"]) / c["image"]).resolve()
        if not path.is_file() or self.derived_path(c["file_id"]).resolve() not in path.parents:
            return None
        mime = "image/png" if path.suffix.lower() == ".png" else "image/jpeg"
        return path.read_bytes(), mime

    def page_image(self, row, page: int) -> tuple[bytes, str]:
        """Render a page of a PDF or return the picture itself for image files."""
        from .extract.base import IMAGE_EXTS
        from .extract.pdf_simple import render_page

        if row["ext"] == ".pdf":
            return render_page(self.file_path(row), page), "image/jpeg"
        if row["ext"] in IMAGE_EXTS:
            original = self.derived_path(row["id"]) / "original.jpg"
            if original.is_file():
                return original.read_bytes(), "image/jpeg"
        raise LookupError("Page images are available for PDF files and pictures only.")

    # -- indexing queue helpers ----------------------------------------------------------
    def files_needing_reembed(self) -> list[int]:
        emb = self.embedder()
        if emb is None:
            return []
        rows = self.db.query(
            "SELECT f.id FROM files f WHERE f.status='indexed' AND EXISTS ("
            " SELECT 1 FROM chunks c LEFT JOIN vectors v ON v.chunk_id=c.id AND v.model=?"
            " WHERE c.file_id=f.id AND v.chunk_id IS NULL)",
            (emb.model_id,),
        )
        return [r["id"] for r in rows]

    def pending_ids(self) -> list[int]:
        rows = self.db.query("SELECT id FROM files WHERE status IN ('uploaded','error') ORDER BY id")
        return [r["id"] for r in rows] + self.files_needing_reembed()

    def close(self) -> None:
        self.worker.stop()
        self.hub.close()
        self.db.close()
