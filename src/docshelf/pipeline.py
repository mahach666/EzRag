"""Index one file: read -> look at pictures and poor pages -> chunk -> embed -> store."""

from __future__ import annotations

import hashlib
import io
import json
import shutil
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from typing import TYPE_CHECKING

from PIL import Image

from .chunking import build_chunks, embedding_text
from .extract.base import (
    FIGURE,
    HEADING,
    PAGE_IMAGE,
    TABLE,
    TEXT,
    Block,
    ExtractOptions,
    ExtractorError,
    ParsedDocument,
    Unsupported,
    warn,
)
from .models import ModelError, is_empty_answer
from .text import fts_body

if TYPE_CHECKING:
    from .core import Core

PARSE_VERSION = 2


class Cancelled(Exception):
    pass


class Indexer:
    def __init__(self, core: Core, cancelled=lambda: False):
        self.core = core
        self.db = core.db
        self.cancelled = cancelled

    def _check(self) -> None:
        if self.cancelled():
            raise Cancelled()

    def run(self, file_id: int, force_reread: bool = False) -> None:
        row = self.db.get_file(file_id)
        if row is None:
            return
        try:
            self._run(row, force_reread)
        except Cancelled:
            self.db.set_status(file_id, "uploaded", "", "")
        except Unsupported as e:
            self.db.set_status(file_id, "unsupported", "", str(e))
        except (ExtractorError, ModelError) as e:
            self.db.set_status(file_id, "error", "", str(e))
        except Exception as e:  # noqa: BLE001 - never kill the worker
            self.db.set_status(file_id, "error", "", f"{type(e).__name__}: {e}")

    # ------------------------------------------------------------------
    def _run(self, row, force_reread: bool) -> None:
        core = self.core
        file_id = row["id"]
        settings = core.settings.current
        self.db.set_status(file_id, "working", "Чтение файла")
        path = core.file_path(row)
        out_dir = core.derived_path(file_id)

        cache = out_dir / "parsed.json"
        signature = f"{PARSE_VERSION}:{row['sha256']}:{settings.ocr.engine}:{settings.ocr.languages}"
        parsed: ParsedDocument | None = None
        if force_reread:
            shutil.rmtree(out_dir, ignore_errors=True)
        elif cache.exists():
            try:
                data = json.loads(cache.read_text("utf-8"))
                if data.get("signature") == signature:
                    parsed = ParsedDocument.from_json(json.dumps(data["doc"]))
            except (OSError, ValueError, KeyError):
                parsed = None
        if parsed is None:
            shutil.rmtree(out_dir, ignore_errors=True)
            out_dir.mkdir(parents=True, exist_ok=True)
            opts = ExtractOptions(ocr_engine=settings.ocr.engine, ocr_languages=settings.ocr.languages)
            parsed = core.hub.extract(path, out_dir, opts, name=row["name"])
            self._check()
            self._poor_pages(row, path, out_dir, parsed)
            cache.write_text(
                json.dumps({"signature": signature, "doc": json.loads(parsed.to_json())}, ensure_ascii=False),
                "utf-8",
            )
        self._check()

        warnings = list(parsed.warnings)
        self._look_at_images(file_id, out_dir, parsed, warnings)
        self._check()

        title = Path(row["name"]).name
        for b in parsed.blocks:
            # A picture that is the whole point of the file stays findable by its name even if nobody described it.
            if b.type == FIGURE and not b.text.strip():
                if b.meta.get("whole_image"):
                    b.text = f"Изображение / image: {title}"
                elif b.meta.get("drawing"):
                    b.text = f"Чертёж / drawing: {title}"
        chunks = build_chunks(parsed.blocks, title)
        if not chunks:
            if any(b.type in (FIGURE, PAGE_IMAGE) for b in parsed.blocks):
                raise ExtractorError(
                    "No readable text. This looks like a scan or a picture: connect a vision model in Settings "
                    "or install text recognition (Tesseract)."
                )
            raise ExtractorError("No text, tables or pictures were found in this file.")

        vectors = None
        model = ""
        embedder = core.embedder()
        if embedder is not None:
            texts = [embedding_text(c, title) for c in chunks]
            parts = []
            step = 48
            for i in range(0, len(texts), step):
                self._check()
                self.db.set_stage(file_id, f"Эмбеддинги {min(i + step, len(texts))}/{len(texts)}")
                parts.append(embedder.embed_documents(texts[i : i + step]))
            import numpy as np

            vectors = np.vstack(parts)
            model = embedder.model_id
        else:
            warnings.append(
                warn(
                    "no_embeddings",
                    "Semantic search is off: no embeddings model is set (keyword search works).",
                )
            )

        bodies = [fts_body(f"{title} {c.heading} {c.text}") for c in chunks]
        self.db.replace_chunks(file_id, [c.as_row() for c in chunks], bodies, vectors, model)
        figures = sum(1 for c in chunks if c.kind in ("figure", "page"))
        self.db.finish_file(
            file_id,
            parser=parsed.parser,
            pages=parsed.pages,
            chunks=len(chunks),
            figures=figures,
            warnings=warnings[:12],
        )

    # ------------------------------------------------------------------
    def _poor_pages(self, row, path: Path, out_dir: Path, parsed: ParsedDocument) -> None:
        """PDF pages the reader found nothing on (scans, drawings) become page images for the vision model."""
        if row["ext"] != ".pdf" or parsed.parser == "pdf-text-layer":
            return
        from .extract.pdf_simple import POOR_PAGE_CHARS, page_count, render_page

        try:
            total = page_count(path)
        except Exception:  # noqa: BLE001
            return
        chars: dict[int, int] = {}
        has_figure: set[int] = set()
        for b in parsed.blocks:
            if b.page is None:
                continue
            if b.type in (TEXT, TABLE, HEADING):
                chars[b.page] = chars.get(b.page, 0) + len(b.text)
            elif b.type == FIGURE:
                has_figure.add(b.page)
        poor = [p for p in range(1, total + 1) if chars.get(p, 0) < POOR_PAGE_CHARS and p not in has_figure]
        if not poor:
            return
        vcfg = self.core.settings.current.vision
        if not (vcfg.ready() and vcfg.read_poor_pages):
            parsed.warnings.append(
                warn(
                    "poor_pages_no_vision",
                    f"{len(poor)} page(s) have no readable text (scan or drawing); "
                    "connect a vision model in Settings to read them.",
                    n=len(poor),
                )
            )
            return
        for p in poor[:200]:
            rel = f"pages/p{p}.jpg"
            target = out_dir / rel
            target.parent.mkdir(parents=True, exist_ok=True)
            try:
                target.write_bytes(render_page(path, p))
            except Exception as e:  # noqa: BLE001
                parsed.warnings.append(
                    warn("page_render_failed", f"Page {p} could not be rendered: {e}", p=p, e=str(e)[:200])
                )
                continue
            parsed.blocks.append(Block(PAGE_IMAGE, "", page=p, image=rel))
        if len(poor) > 200:
            parsed.warnings.append(
                warn(
                    "poor_pages_capped",
                    f"Only the first 200 of {len(poor)} unreadable pages were read.",
                    n=len(poor),
                )
            )
        parsed.blocks.sort(key=lambda b: (b.page is None, b.page or 0))  # stable: keeps order within a page

    # ------------------------------------------------------------------
    def _look_at_images(
        self, file_id: int, out_dir: Path, parsed: ParsedDocument, warnings: list[dict]
    ) -> None:
        vision = self.core.vision()
        vcfg = self.core.settings.current.vision
        targets = [
            b
            for b in parsed.blocks
            if b.type in (FIGURE, PAGE_IMAGE) and b.image and not b.meta.get("described")
        ]
        if not targets:
            return
        if vision is None:
            n = sum(1 for b in targets if b.type == FIGURE)
            if n:
                warnings.append(
                    warn(
                        "figures_not_described",
                        f"{n} picture(s) were not described: no vision model is set in Settings.",
                        n=n,
                    )
                )
            return

        jobs: list = []
        for b in targets:
            if b.type == FIGURE and not vcfg.describe_figures and not b.meta.get("whole_image"):
                continue
            if b.type == PAGE_IMAGE and not vcfg.read_poor_pages:
                continue
            f = out_dir / b.image
            if not f.exists():
                continue
            jobs.append(b)
        if not jobs:
            return

        failures = {"n": 0, "msg": ""}

        def work(b):
            if failures["n"] >= 3 or self.cancelled():
                return b, None
            data = (out_dir / b.image).read_bytes()
            try:
                with Image.open(io.BytesIO(data)) as im:
                    if min(im.size) < vcfg.min_side and not b.meta.get("whole_image"):
                        return b, ""
            except Exception:  # noqa: BLE001
                return b, ""
            purpose = "page" if b.type == PAGE_IMAGE else "figure"
            key = (
                "v:"
                + hashlib.sha256(data + f"|{purpose}|{vision.model_id}|{vcfg.language}".encode()).hexdigest()
            )
            cached = self.db.cache_get(key)
            if cached is not None:
                return b, cached
            try:
                text = vision.describe(data, purpose)
            except ModelError as e:
                failures["n"] += 1
                failures["msg"] = str(e)
                return b, None
            self.db.cache_put(key, text)
            return b, text

        done = 0
        with ThreadPoolExecutor(max_workers=3) as pool:
            for b, text in pool.map(work, jobs):
                done += 1
                self.db.set_stage(file_id, f"Описание картинок {done}/{len(jobs)}")
                self._check()
                if text is None:
                    continue
                b.meta["described"] = True
                if is_empty_answer(text):
                    b.text = b.meta.get("caption", "")
                    b.meta["empty"] = True
                    continue
                prefix = (b.meta["caption"] + "\n") if b.meta.get("caption") else ""
                b.text = prefix + text.strip()
        if failures["n"]:
            warnings.append(
                warn("vision_problem", f"Vision model problem: {failures['msg']}", msg=failures["msg"][:200])
            )
        # whole pages that stayed empty are dropped; empty figures that carry no text and were judged empty too
        parsed.blocks = [
            b
            for b in parsed.blocks
            if not (b.type == PAGE_IMAGE and not b.text.strip())
            and not (
                b.type == FIGURE
                and b.meta.get("empty")
                and not b.text.strip()
                and not b.meta.get("whole_image")
            )
        ]
