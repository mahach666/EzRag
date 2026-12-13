"""SQLite storage: files, chunks, full-text index, vectors."""

from __future__ import annotations

import json
import sqlite3
import threading
import time
from collections.abc import Iterable
from contextlib import contextmanager
from pathlib import Path
from typing import Any

import numpy as np

SCHEMA = """
PRAGMA journal_mode=WAL;
PRAGMA foreign_keys=ON;

CREATE TABLE IF NOT EXISTS files(
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  name TEXT NOT NULL UNIQUE,
  ext TEXT NOT NULL DEFAULT '',
  size INTEGER NOT NULL DEFAULT 0,
  sha256 TEXT NOT NULL DEFAULT '',
  status TEXT NOT NULL DEFAULT 'uploaded',
  stage TEXT NOT NULL DEFAULT '',
  error TEXT NOT NULL DEFAULT '',
  warnings TEXT NOT NULL DEFAULT '[]',
  parser TEXT NOT NULL DEFAULT '',
  pages INTEGER NOT NULL DEFAULT 0,
  chunk_count INTEGER NOT NULL DEFAULT 0,
  figure_count INTEGER NOT NULL DEFAULT 0,
  added_at REAL NOT NULL,
  indexed_at REAL
);

CREATE TABLE IF NOT EXISTS chunks(
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
  ord INTEGER NOT NULL,
  kind TEXT NOT NULL,
  text TEXT NOT NULL,
  heading TEXT NOT NULL DEFAULT '',
  page_from INTEGER,
  page_to INTEGER,
  image TEXT NOT NULL DEFAULT '',
  meta TEXT NOT NULL DEFAULT '{}'
);
CREATE INDEX IF NOT EXISTS chunks_file ON chunks(file_id, ord);

CREATE VIRTUAL TABLE IF NOT EXISTS chunks_fts USING fts5(
  body, tokenize = "unicode61 remove_diacritics 0 tokenchars '_'"
);

CREATE TABLE IF NOT EXISTS vectors(
  chunk_id INTEGER PRIMARY KEY REFERENCES chunks(id) ON DELETE CASCADE,
  model TEXT NOT NULL,
  dim INTEGER NOT NULL,
  vec BLOB NOT NULL
);

CREATE TABLE IF NOT EXISTS cache(
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL,
  created REAL NOT NULL
);
"""


class Database:
    """One shared connection guarded by a re-entrant lock (the workload is small and bursty)."""

    def __init__(self, path: Path | str):
        self.path = str(path)
        self._lock = threading.RLock()
        self._conn = sqlite3.connect(self.path, check_same_thread=False, isolation_level=None)
        self._conn.row_factory = sqlite3.Row
        self._conn.executescript(SCHEMA)
        self.version = 0  # bumped whenever searchable content changes

    def close(self) -> None:
        with self._lock:
            self._conn.close()

    @contextmanager
    def tx(self):
        with self._lock:
            self._conn.execute("BEGIN IMMEDIATE")
            try:
                yield self._conn
            except BaseException:
                self._conn.execute("ROLLBACK")
                raise
            else:
                self._conn.execute("COMMIT")

    def query(self, sql: str, params: Iterable[Any] = ()) -> list[sqlite3.Row]:
        with self._lock:
            return self._conn.execute(sql, tuple(params)).fetchall()

    def one(self, sql: str, params: Iterable[Any] = ()) -> sqlite3.Row | None:
        rows = self.query(sql, params)
        return rows[0] if rows else None

    def run(self, sql: str, params: Iterable[Any] = ()) -> int:
        with self._lock:
            cur = self._conn.execute(sql, tuple(params))
            return cur.lastrowid or 0

    # -- files ------------------------------------------------------------
    def add_file(self, name: str, ext: str, size: int, sha256: str) -> int:
        return self.run(
            "INSERT INTO files(name, ext, size, sha256, status, added_at) VALUES(?,?,?,?, 'uploaded', ?)",
            (name, ext, size, sha256, time.time()),
        )

    def get_file(self, file_id: int) -> sqlite3.Row | None:
        return self.one("SELECT * FROM files WHERE id=?", (file_id,))

    def get_file_by_name(self, name: str) -> sqlite3.Row | None:
        return self.one("SELECT * FROM files WHERE name=?", (name,))

    def list_files(self) -> list[sqlite3.Row]:
        return self.query("SELECT * FROM files ORDER BY name COLLATE NOCASE")

    def set_status(self, file_id: int, status: str, stage: str = "", error: str = "") -> None:
        self.run("UPDATE files SET status=?, stage=?, error=? WHERE id=?", (status, stage, error, file_id))

    def set_stage(self, file_id: int, stage: str) -> None:
        self.run("UPDATE files SET stage=? WHERE id=?", (stage, file_id))

    def delete_file(self, file_id: int) -> None:
        with self.tx() as c:
            self._delete_chunks(c, file_id)
            c.execute("DELETE FROM files WHERE id=?", (file_id,))
        self.version += 1

    def _delete_chunks(self, c: sqlite3.Connection, file_id: int) -> None:
        c.execute("DELETE FROM chunks_fts WHERE rowid IN (SELECT id FROM chunks WHERE file_id=?)", (file_id,))
        c.execute("DELETE FROM chunks WHERE file_id=?", (file_id,))

    def replace_chunks(
        self,
        file_id: int,
        chunks: list[dict],
        fts_bodies: list[str],
        vectors: np.ndarray | None,
        model: str,
    ) -> None:
        """Atomically swap a file's chunks (and their FTS rows and vectors)."""
        with self.tx() as c:
            self._delete_chunks(c, file_id)
            for i, ch in enumerate(chunks):
                cur = c.execute(
                    "INSERT INTO chunks(file_id, ord, kind, text, heading, page_from, page_to, image, meta)"
                    " VALUES(?,?,?,?,?,?,?,?,?)",
                    (
                        file_id,
                        i,
                        ch["kind"],
                        ch["text"],
                        ch.get("heading", ""),
                        ch.get("page_from"),
                        ch.get("page_to"),
                        ch.get("image", ""),
                        json.dumps(ch.get("meta", {}), ensure_ascii=False),
                    ),
                )
                cid = cur.lastrowid
                c.execute("INSERT INTO chunks_fts(rowid, body) VALUES(?,?)", (cid, fts_bodies[i]))
                if vectors is not None:
                    vec = np.asarray(vectors[i], dtype=np.float32)
                    c.execute(
                        "INSERT INTO vectors(chunk_id, model, dim, vec) VALUES(?,?,?,?)",
                        (cid, model, int(vec.shape[0]), vec.tobytes()),
                    )
        self.version += 1

    def finish_file(
        self, file_id: int, *, parser: str, pages: int, chunks: int, figures: int, warnings: list[dict]
    ) -> None:
        self.run(
            "UPDATE files SET status='indexed', stage='', error='', parser=?, pages=?, chunk_count=?,"
            " figure_count=?, warnings=?, indexed_at=? WHERE id=?",
            (parser, pages, chunks, figures, json.dumps(warnings, ensure_ascii=False), time.time(), file_id),
        )

    # -- chunks -----------------------------------------------------------
    def file_chunks(self, file_id: int) -> list[sqlite3.Row]:
        return self.query("SELECT * FROM chunks WHERE file_id=? ORDER BY ord", (file_id,))

    def get_chunk(self, chunk_id: int) -> sqlite3.Row | None:
        return self.one(
            "SELECT c.*, f.name AS file_name FROM chunks c JOIN files f ON f.id=c.file_id WHERE c.id=?",
            (chunk_id,),
        )

    def counts(self) -> dict:
        row = self.one(
            "SELECT COUNT(*) AS files,"
            " SUM(status='indexed') AS indexed,"
            " SUM(status IN ('uploaded')) AS pending,"
            " SUM(status IN ('queued','working')) AS running,"
            " SUM(status IN ('error','unsupported')) AS failed,"
            " COALESCE(SUM(chunk_count),0) AS chunks FROM files"
        )
        return {k: int(row[k] or 0) for k in row.keys()}

    # -- cache ------------------------------------------------------------
    def cache_get(self, key: str) -> str | None:
        row = self.one("SELECT value FROM cache WHERE key=?", (key,))
        return row["value"] if row else None

    def cache_put(self, key: str, value: str) -> None:
        self.run("INSERT OR REPLACE INTO cache(key, value, created) VALUES(?,?,?)", (key, value, time.time()))
