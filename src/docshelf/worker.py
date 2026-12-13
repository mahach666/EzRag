"""One background thread that indexes queued files, one at a time."""

from __future__ import annotations

import logging
import queue
import threading
from typing import TYPE_CHECKING

from .pipeline import Indexer

if TYPE_CHECKING:
    from .core import Core

log = logging.getLogger("docshelf.worker")


class Worker:
    def __init__(self, core: Core):
        self.core = core
        self._q: queue.Queue[tuple[int, bool] | None] = queue.Queue()
        self._queued: set[int] = set()
        self._lock = threading.Lock()
        self._cancel = threading.Event()
        self._current: int | None = None
        self._stop = False
        self._thread = threading.Thread(target=self._loop, name="docshelf-worker", daemon=True)
        # Anything left half-done by a previous run starts over.
        core.db.run("UPDATE files SET status='uploaded', stage='' WHERE status IN ('queued','working')")
        self._thread.start()

    # -- queue ----------------------------------------------------------------
    def enqueue(self, ids: list[int], force_reread: bool = False) -> int:
        n = 0
        with self._lock:
            self._cancel.clear()
            for fid in ids:
                row = self.core.db.get_file(fid)
                if row is None or fid in self._queued or fid == self._current:
                    continue
                if row["status"] in ("uploaded", "error", "unsupported", "indexed"):
                    self.core.db.set_status(fid, "queued", "В очереди")
                    self._queued.add(fid)
                    self._q.put((fid, force_reread))
                    n += 1
        return n

    def forget(self, file_id: int) -> None:
        with self._lock:
            self._queued.discard(file_id)

    def cancel(self) -> None:
        self._cancel.set()
        with self._lock:
            for fid in list(self._queued):
                self.core.db.set_status(fid, "uploaded", "", "")
            self._queued.clear()

    @property
    def busy(self) -> bool:
        with self._lock:
            return bool(self._queued) or self._current is not None

    def stop(self) -> None:
        self._stop = True
        self._cancel.set()
        self._q.put(None)

    # -- loop ----------------------------------------------------------------
    def _loop(self) -> None:
        while not self._stop:
            item = self._q.get()
            if item is None:
                break
            fid, force = item
            with self._lock:
                if fid not in self._queued:
                    continue  # cancelled or deleted while waiting
                self._queued.discard(fid)
                self._current = fid
            try:
                if not self._cancel.is_set():
                    Indexer(self.core, cancelled=self._cancel.is_set).run(fid, force)
            except Exception:  # noqa: BLE001
                log.exception("indexing %s failed", fid)
            finally:
                with self._lock:
                    self._current = None
