"""Parent side of the Docling worker: one long-lived child process, restarted on crash or timeout."""

from __future__ import annotations

import importlib.util
import json
import queue
import subprocess
import sys
import threading
from pathlib import Path

from .base import ExtractOptions, ExtractorError, ParsedDocument, Unsupported


def docling_installed() -> bool:
    return importlib.util.find_spec("docling") is not None


class DoclingExtractor:
    name = "docling"

    def __init__(self) -> None:
        self._proc: subprocess.Popen | None = None
        self._lines: queue.Queue[str | None] = queue.Queue()
        self._lock = threading.Lock()

    # -- process management ------------------------------------------------
    def _start(self) -> None:
        self._lines = queue.Queue()
        self._proc = subprocess.Popen(
            [sys.executable, "-m", "docshelf.extract.docling_worker"],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=None,
            text=True,
            encoding="utf-8",
            bufsize=1,
        )
        threading.Thread(target=self._pump, args=(self._proc, self._lines), daemon=True).start()

    @staticmethod
    def _pump(proc: subprocess.Popen, lines: queue.Queue) -> None:
        assert proc.stdout is not None
        for line in proc.stdout:
            lines.put(line)
        lines.put(None)

    def _kill(self) -> None:
        if self._proc and self._proc.poll() is None:
            self._proc.kill()
        self._proc = None

    def close(self) -> None:
        with self._lock:
            self._kill()

    # -- API ------------------------------------------------------------------
    def extract(self, path: Path, out_dir: Path, opts: ExtractOptions) -> ParsedDocument:
        if not docling_installed():
            raise Unsupported(
                "Docling is not installed. Use the Docker image or `pip install docshelf[docling]`."
            )
        with self._lock:
            if self._proc is None or self._proc.poll() is not None:
                self._start()
            assert self._proc and self._proc.stdin
            request = {
                "path": str(path),
                "out": str(out_dir),
                "opts": {
                    "ocr_engine": opts.ocr_engine,
                    "ocr_languages": opts.ocr_languages,
                    "force_ocr": opts.force_ocr,
                },
            }
            try:
                self._proc.stdin.write(json.dumps(request, ensure_ascii=False) + "\n")
                self._proc.stdin.flush()
            except OSError as e:
                self._kill()
                raise ExtractorError(f"Document reader crashed: {e}") from e
            try:
                line = self._lines.get(timeout=opts.timeout)
            except queue.Empty:
                self._kill()
                raise ExtractorError(
                    f"Reading took longer than {opts.timeout // 60} minutes and was stopped."
                ) from None
            if line is None:
                self._kill()
                raise ExtractorError("Document reader stopped unexpectedly (probably out of memory).")
        reply = json.loads(line)
        if not reply.get("ok"):
            raise ExtractorError(reply.get("error", "unknown error"))
        return ParsedDocument.from_json(Path(reply["blocks"]).read_text("utf-8"))
