"""Clients for OpenAI-compatible embedding and vision endpoints, plus offline fakes for tests and demos."""

from __future__ import annotations

import base64
import hashlib
import io
import re
import time
from typing import Protocol

import httpx
import numpy as np
from PIL import Image

from .config import EmbeddingsCfg, VisionCfg
from .text import tokens

FAKE_URL = "fake:"


class ModelError(Exception):
    """A model endpoint refused or failed; the message is shown to the user."""


class RetryableError(ModelError):
    """Temporary failure (rate limit, server hiccup): worth another attempt."""


# --------------------------------------------------------------------------- embeddings
class Embedder(Protocol):
    model_id: str

    def embed_documents(self, texts: list[str]) -> np.ndarray: ...

    def embed_query(self, text: str) -> np.ndarray: ...


def _normalize(m: np.ndarray) -> np.ndarray:
    norms = np.linalg.norm(m, axis=1, keepdims=True)
    norms[norms == 0] = 1
    return (m / norms).astype(np.float32)


class FakeEmbedder:
    """Deterministic hashing bag-of-words embedder: good enough to test the whole pipeline offline."""

    def __init__(self, dim: int = 256):
        self.dim = dim
        self.model_id = f"fake-{dim}"

    def _one(self, text: str) -> np.ndarray:
        v = np.zeros(self.dim, dtype=np.float32)
        for t in tokens(text):
            h = int.from_bytes(hashlib.blake2b(t.encode(), digest_size=8).digest(), "big")
            v[h % self.dim] += 1.0
        return v

    def embed_documents(self, texts: list[str]) -> np.ndarray:
        return (
            _normalize(np.stack([self._one(t) for t in texts]))
            if texts
            else np.zeros((0, self.dim), np.float32)
        )

    def embed_query(self, text: str) -> np.ndarray:
        return self.embed_documents([text])[0]


class OpenAIEmbedder:
    def __init__(self, cfg: EmbeddingsCfg, batch: int = 24, timeout: float = 120.0):
        self.cfg = cfg
        self.batch = batch
        self.model_id = f"{cfg.model}@{cfg.dimensions or 'auto'}"
        self._client = httpx.Client(timeout=timeout)

    def _post(self, inputs: list[str]) -> np.ndarray:
        url = self.cfg.base_url.rstrip("/") + "/embeddings"
        headers = {"Content-Type": "application/json"}
        if self.cfg.api_key:
            headers["Authorization"] = f"Bearer {self.cfg.api_key}"
        body: dict = {"model": self.cfg.model, "input": inputs}
        if self.cfg.dimensions:
            body["dimensions"] = self.cfg.dimensions
        last: Exception | None = None
        for attempt in range(4):
            try:
                r = self._client.post(url, headers=headers, json=body)
                if r.status_code in (429, 500, 502, 503, 504):
                    raise RetryableError(f"embeddings endpoint answered {r.status_code}")
                if r.status_code >= 400:
                    raise ModelError(_short_error("embeddings", r))
                data = r.json()["data"]
                data.sort(key=lambda d: d.get("index", 0))
                return np.array([d["embedding"] for d in data], dtype=np.float32)
            except (httpx.HTTPError, ModelError, KeyError, ValueError) as e:
                last = e
                if isinstance(e, ModelError) and not isinstance(e, RetryableError):
                    break
                time.sleep(1.5 * (attempt + 1))
        raise ModelError(f"Embeddings failed: {last}")

    def embed_documents(self, texts: list[str]) -> np.ndarray:
        if not texts:
            return np.zeros((0, 1), np.float32)
        prefix = self.cfg.document_prefix
        out = []
        for i in range(0, len(texts), self.batch):
            part = [prefix + t[:8000] for t in texts[i : i + self.batch]]
            out.append(self._post(part))
        return _normalize(np.vstack(out))

    def embed_query(self, text: str) -> np.ndarray:
        return _normalize(self._post([self.cfg.query_prefix + text[:2000]]))[0]


def make_embedder(cfg: EmbeddingsCfg) -> Embedder | None:
    if not cfg.ready():
        return None
    if cfg.base_url.startswith(FAKE_URL):
        return FakeEmbedder()
    return OpenAIEmbedder(cfg)


# --------------------------------------------------------------------------- vision
PROMPTS = {
    "ru": {
        "figure": (
            "Ты помогаешь строить поисковый индекс по документам. Опиши изображение так, чтобы его можно было "
            "найти по описанию: что изображено, тип (чертёж, схема, график, таблица, фото, скан, диаграмма), "
            "все различимые надписи, обозначения, размеры и числа дословно, подписи осей и легенду. "
            "Пиши по-русски, без вступлений, не больше 250 слов. Если изображение ничего не несёт по смыслу "
            "(логотип, декоративный элемент, пустое место), ответь одним словом: ПУСТО."
        ),
        "page": (
            "Это страница документа (скан, чертёж или фото). Перепиши весь читаемый текст дословно в порядке "
            "чтения (таблицы оформи как Markdown), затем одной-двумя фразами опиши нетекстовые элементы: "
            "схемы, чертежи, штампы, печати, подписи. Без вступлений. Если на странице ничего нет, ответь: ПУСТО."
        ),
    },
    "en": {
        "figure": (
            "You help build a search index over documents. Describe the image so it can be found by its "
            "description: what is shown, its type (drawing, diagram, chart, table, photo, scan), every legible "
            "label, designation, dimension and number verbatim, axis titles and legend. No preamble, at most "
            "250 words. If it carries no meaning (logo, decoration, blank), answer with one word: EMPTY."
        ),
        "page": (
            "This is a page of a document (scan, drawing or photo). Transcribe all legible text verbatim in "
            "reading order (tables as Markdown), then describe non-text elements (diagrams, drawings, title "
            "blocks, stamps, signatures) in one or two sentences. No preamble. If the page is blank, answer: EMPTY."
        ),
    },
}
EMPTY_ANSWERS = {"пусто", "empty", "пусто.", "empty."}


class Vision(Protocol):
    model_id: str

    def describe(self, image: bytes, purpose: str = "figure") -> str: ...


def prepare_image(data: bytes, max_side: int = 1800) -> tuple[bytes, str]:
    """Normalise to a reasonably sized JPEG/PNG for a vision model."""
    with Image.open(io.BytesIO(data)) as im:
        im.load()
        if im.mode in ("P", "LA", "RGBA"):
            bg = Image.new("RGB", im.size, "white")
            im = im.convert("RGBA")
            bg.paste(im, mask=im.split()[-1])
            im = bg
        elif im.mode != "RGB":
            im = im.convert("RGB")
        if max(im.size) > max_side:
            im.thumbnail((max_side, max_side))
        buf = io.BytesIO()
        im.save(buf, "JPEG", quality=88)
        return buf.getvalue(), "image/jpeg"


class FakeVision:
    model_id = "fake-vision"

    def describe(self, image: bytes, purpose: str = "figure") -> str:
        with Image.open(io.BytesIO(image)) as im:
            w, h = im.size
        digest = hashlib.sha1(image).hexdigest()[:6]
        return f"Тестовое описание {purpose}: изображение {w}x{h}, код {digest}"


class OpenAIVision:
    def __init__(self, cfg: VisionCfg, timeout: float = 240.0):
        self.cfg = cfg
        self.model_id = cfg.model
        self._client = httpx.Client(timeout=timeout)

    def describe(self, image: bytes, purpose: str = "figure") -> str:
        data, mime = prepare_image(image)
        b64 = base64.b64encode(data).decode()
        lang = self.cfg.language if self.cfg.language in PROMPTS else "ru"
        url = self.cfg.base_url.rstrip("/") + "/chat/completions"
        headers = {"Content-Type": "application/json"}
        if self.cfg.api_key:
            headers["Authorization"] = f"Bearer {self.cfg.api_key}"
        body = {
            "model": self.cfg.model,
            "max_tokens": 1500 if purpose == "page" else 700,
            "temperature": 0.1,
            "messages": [
                {
                    "role": "user",
                    "content": [
                        {"type": "text", "text": PROMPTS[lang][purpose]},
                        {"type": "image_url", "image_url": {"url": f"data:{mime};base64,{b64}"}},
                    ],
                }
            ],
        }
        last: Exception | None = None
        for attempt in range(4):
            try:
                r = self._client.post(url, headers=headers, json=body)
                if r.status_code in (429, 500, 502, 503, 504):
                    raise RetryableError(f"vision endpoint answered {r.status_code}")
                if r.status_code >= 400:
                    raise ModelError(_short_error("vision", r))
                content = r.json()["choices"][0]["message"]["content"]
                if isinstance(content, list):  # some servers return parts
                    content = " ".join(p.get("text", "") for p in content if isinstance(p, dict))
                return _strip_think(content or "").strip()
            except (httpx.HTTPError, ModelError, KeyError, IndexError, ValueError) as e:
                last = e
                if isinstance(e, ModelError) and not isinstance(e, RetryableError):
                    break
                time.sleep(2.0 * (attempt + 1))
        raise ModelError(f"Vision model failed: {last}")


def _strip_think(text: str) -> str:
    return re.sub(r"<think>.*?</think>", "", text, flags=re.S)


def is_empty_answer(text: str) -> bool:
    return text.strip().lower().strip(".! ") in {"пусто", "empty"} or not text.strip()


def make_vision(cfg: VisionCfg) -> Vision | None:
    if not cfg.ready():
        return None
    if cfg.base_url.startswith(FAKE_URL):
        return FakeVision()
    return OpenAIVision(cfg)


def _short_error(what: str, r: httpx.Response) -> str:
    try:
        detail = r.json()
        detail = detail.get("error", detail)
        if isinstance(detail, dict):
            detail = detail.get("message", detail)
    except ValueError:
        detail = r.text
    return f"{what} endpoint answered {r.status_code}: {str(detail)[:300]}"
