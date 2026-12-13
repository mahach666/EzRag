"""Hybrid search: BM25 over stemmed text plus cosine similarity over embeddings, merged with RRF."""

from __future__ import annotations

import json
import threading
from collections.abc import Callable
from dataclasses import dataclass

import numpy as np

from .db import Database
from .models import Embedder
from .text import clip, fts_query

RRF_K = 60
POOL = 60


@dataclass
class Hit:
    chunk_id: int
    file_id: int
    file: str
    kind: str
    text: str
    heading: str
    page_from: int | None
    page_to: int | None
    image: str
    score: float
    sources: list[str]
    meta: dict

    def to_dict(self, snippet: int = 900) -> dict:
        return {
            "chunk_id": self.chunk_id,
            "file": self.file,
            "kind": self.kind,
            "heading": self.heading,
            "page_from": self.page_from,
            "page_to": self.page_to,
            "has_image": bool(self.image),
            "score": round(self.score, 4),
            "matched_by": self.sources,
            "text": clip(self.text, snippet),
        }


class VectorCache:
    """All vectors of one model as a matrix; rebuilt when the database changes."""

    def __init__(self, db: Database):
        self.db = db
        self._lock = threading.Lock()
        self._key: tuple[int, str] | None = None
        self._ids = np.zeros(0, dtype=np.int64)
        self._files = np.zeros(0, dtype=np.int64)
        self._kinds: list[str] = []
        self._mat = np.zeros((0, 1), dtype=np.float32)

    def get(self, model: str):
        with self._lock:
            key = (self.db.version, model)
            if key != self._key:
                rows = self.db.query(
                    "SELECT v.chunk_id, v.dim, v.vec, c.file_id, c.kind FROM vectors v"
                    " JOIN chunks c ON c.id = v.chunk_id WHERE v.model = ?",
                    (model,),
                )
                if rows:
                    dim = rows[0]["dim"]
                    rows = [r for r in rows if r["dim"] == dim]
                    self._mat = np.vstack([np.frombuffer(r["vec"], dtype=np.float32) for r in rows])
                    self._ids = np.array([r["chunk_id"] for r in rows], dtype=np.int64)
                    self._files = np.array([r["file_id"] for r in rows], dtype=np.int64)
                    self._kinds = [r["kind"] for r in rows]
                else:
                    self._mat = np.zeros((0, 1), dtype=np.float32)
                    self._ids = np.zeros(0, dtype=np.int64)
                    self._files = np.zeros(0, dtype=np.int64)
                    self._kinds = []
                self._key = key
            return self._ids, self._files, self._kinds, self._mat


class SearchEngine:
    def __init__(self, db: Database, embedder: Callable[[], Embedder | None]):
        self.db = db
        self._embedder = embedder
        self.cache = VectorCache(db)

    def search(
        self,
        query: str,
        limit: int = 8,
        file: str | None = None,
        kind: str | None = None,
    ) -> list[Hit]:
        query = (query or "").strip()
        if not query:
            return []
        file_id = None
        if file:
            row = self.db.get_file_by_name(file) or self.db.one(
                "SELECT * FROM files WHERE name LIKE ? ORDER BY length(name) LIMIT 1", (f"%{file}%",)
            )
            if not row:
                return []
            file_id = row["id"]

        ranked: dict[int, float] = {}
        sources: dict[int, list[str]] = {}

        # keyword side
        q = fts_query(query)
        if q:
            sql = (
                "SELECT chunks_fts.rowid AS id FROM chunks_fts JOIN chunks c ON c.id = chunks_fts.rowid"
                " WHERE chunks_fts MATCH ?"
            )
            params: list = [q]
            if file_id is not None:
                sql += " AND c.file_id = ?"
                params.append(file_id)
            if kind:
                sql += " AND c.kind = ?"
                params.append(kind)
            sql += " ORDER BY bm25(chunks_fts) LIMIT ?"
            params.append(POOL)
            for rank, row in enumerate(self.db.query(sql, params)):
                ranked[row["id"]] = ranked.get(row["id"], 0.0) + 1.0 / (RRF_K + rank + 1)
                sources.setdefault(row["id"], []).append("keywords")

        # semantic side
        embedder = self._embedder()
        if embedder is not None:
            ids, files, kinds, mat = self.cache.get(embedder.model_id)
            if len(ids):
                qv = embedder.embed_query(query)
                if qv.shape[0] == mat.shape[1]:
                    sims = mat @ qv
                    mask = np.ones(len(ids), dtype=bool)
                    if file_id is not None:
                        mask &= files == file_id
                    if kind:
                        mask &= np.array([k == kind for k in kinds], dtype=bool)
                    idx = np.where(mask)[0]
                    if len(idx):
                        order = idx[np.argsort(-sims[idx])[:POOL]]
                        for rank, i in enumerate(order):
                            cid = int(ids[i])
                            ranked[cid] = ranked.get(cid, 0.0) + 1.0 / (RRF_K + rank + 1)
                            sources.setdefault(cid, []).append("meaning")

        top = sorted(ranked.items(), key=lambda kv: -kv[1])[: max(1, min(limit, 50))]
        hits: list[Hit] = []
        for cid, score in top:
            c = self.db.get_chunk(cid)
            if not c:
                continue
            hits.append(
                Hit(
                    chunk_id=cid,
                    file_id=c["file_id"],
                    file=c["file_name"],
                    kind=c["kind"],
                    text=c["text"],
                    heading=c["heading"],
                    page_from=c["page_from"],
                    page_to=c["page_to"],
                    image=c["image"],
                    score=score,
                    sources=sources.get(cid, []),
                    meta=json.loads(c["meta"] or "{}"),
                )
            )
        return hits
