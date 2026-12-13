"""Runtime configuration: environment variables plus a settings file edited from the web UI."""

from __future__ import annotations

import json
import os
import secrets
import threading
from dataclasses import asdict, dataclass, field
from pathlib import Path

ENV_PREFIX = "DOCSHELF_"


def data_dir() -> Path:
    path = Path(os.environ.get(ENV_PREFIX + "DATA", "data")).resolve()
    path.mkdir(parents=True, exist_ok=True)
    return path


@dataclass
class Endpoint:
    """An OpenAI-compatible HTTP endpoint (Ollama, OpenRouter, OpenAI, vLLM, ...)."""

    enabled: bool = False
    base_url: str = ""
    model: str = ""
    api_key: str = ""

    def ready(self) -> bool:
        return self.enabled and bool(self.base_url) and bool(self.model)


@dataclass
class EmbeddingsCfg(Endpoint):
    query_prefix: str = ""
    document_prefix: str = ""
    dimensions: int = 0  # 0 = model default


@dataclass
class VisionCfg(Endpoint):
    language: str = "ru"  # language of generated descriptions
    describe_figures: bool = True
    read_poor_pages: bool = True  # let the vision model read scanned/empty pages
    min_side: int = 96  # skip pictures smaller than this (icons, bullets)


@dataclass
class OcrCfg:
    engine: str = "auto"  # auto | tesseract | rapidocr | easyocr | off
    languages: str = "rus,eng"


@dataclass
class Settings:
    access_key: str = ""
    key_revealed: bool = False
    auto_index: bool = False
    ui_language: str = ""
    embeddings: EmbeddingsCfg = field(default_factory=EmbeddingsCfg)
    vision: VisionCfg = field(default_factory=VisionCfg)
    ocr: OcrCfg = field(default_factory=OcrCfg)


# (section, field) -> environment variable that overrides it and locks it in the UI
ENV_OVERRIDES: dict[tuple[str, str], str] = {
    ("", "access_key"): "TOKEN",
    ("embeddings", "base_url"): "EMBED_URL",
    ("embeddings", "model"): "EMBED_MODEL",
    ("embeddings", "api_key"): "EMBED_KEY",
    ("embeddings", "query_prefix"): "EMBED_QUERY_PREFIX",
    ("embeddings", "document_prefix"): "EMBED_DOCUMENT_PREFIX",
    ("vision", "base_url"): "VISION_URL",
    ("vision", "model"): "VISION_MODEL",
    ("vision", "api_key"): "VISION_KEY",
    ("ocr", "engine"): "OCR_ENGINE",
    ("ocr", "languages"): "OCR_LANGS",
}


class SettingsStore:
    """Thread-safe settings with a JSON file (0600) and environment overrides."""

    def __init__(self, path: Path | None = None):
        self.path = path or (data_dir() / "settings.json")
        self._lock = threading.RLock()
        self._settings = self._load()
        self._ensure_key()

    # -- loading / saving -------------------------------------------------
    def _load(self) -> Settings:
        s = Settings()
        if self.path.exists():
            try:
                raw = json.loads(self.path.read_text("utf-8"))
            except (OSError, ValueError):
                raw = {}
            _merge(s, raw)
        self._apply_env(s)
        return s

    def _apply_env(self, s: Settings) -> None:
        for (section, name), env in ENV_OVERRIDES.items():
            value = os.environ.get(ENV_PREFIX + env)
            if value is None or value == "":
                continue
            target = getattr(s, section) if section else s
            if name.endswith("_prefix"):
                value = value.replace("\\n", "\n")  # compose files cannot hold a real newline easily
            setattr(target, name, value)
        # Configuring an endpoint through the environment implies it is wanted.
        if os.environ.get(ENV_PREFIX + "EMBED_URL") and os.environ.get(ENV_PREFIX + "EMBED_MODEL"):
            s.embeddings.enabled = True
        if os.environ.get(ENV_PREFIX + "VISION_URL") and os.environ.get(ENV_PREFIX + "VISION_MODEL"):
            s.vision.enabled = True

    def _ensure_key(self) -> None:
        with self._lock:
            if not self._settings.access_key:
                self._settings.access_key = secrets.token_urlsafe(24)
                self._settings.key_revealed = False
                self._save()
            elif os.environ.get(ENV_PREFIX + "TOKEN"):
                self._settings.key_revealed = True  # chosen by the operator, nothing to reveal

    def _save(self) -> None:
        data = asdict(self._settings)
        defaults = asdict(Settings())
        # Never persist values that come from the environment: the file keeps the defaults for them.
        for (section, name), env in ENV_OVERRIDES.items():
            if os.environ.get(ENV_PREFIX + env):
                if section:
                    data[section][name] = defaults[section][name]
                else:
                    data[name] = defaults[name]
        tmp = self.path.with_suffix(".tmp")
        tmp.write_text(json.dumps(data, ensure_ascii=False, indent=2), "utf-8")
        try:
            os.chmod(tmp, 0o600)
        except OSError:
            pass
        tmp.replace(self.path)

    # -- access ----------------------------------------------------------
    @property
    def current(self) -> Settings:
        with self._lock:
            return self._settings

    def update(self, patch: dict) -> Settings:
        with self._lock:
            before = self._settings
            _merge(before, patch, skip_locked=True)
            self._save()
            return before

    def locked_fields(self) -> list[str]:
        out = []
        for (section, name), env in ENV_OVERRIDES.items():
            if os.environ.get(ENV_PREFIX + env):
                out.append(f"{section}.{name}" if section else name)
        return out

    def reveal_key_once(self) -> str | None:
        """Return the access key on first run only (the first browser to ask gets it)."""
        with self._lock:
            if self._settings.key_revealed:
                return None
            self._settings.key_revealed = True
            self._save()
            return self._settings.access_key

    def rotate_key(self) -> str:
        with self._lock:
            self._settings.access_key = secrets.token_urlsafe(24)
            self._settings.key_revealed = True
            self._save()
            return self._settings.access_key

    def public_view(self) -> dict:
        s = self.current
        data = asdict(s)
        data.pop("access_key", None)
        data.pop("key_revealed", None)
        for section in ("embeddings", "vision"):
            data[section]["api_key_set"] = bool(data[section].pop("api_key"))
        data["locked"] = self.locked_fields()
        return data


def _merge(target, patch: dict, skip_locked: bool = False, prefix: str = "") -> None:
    for key, value in (patch or {}).items():
        if not hasattr(target, key):
            continue
        full = f"{prefix}{key}"
        if skip_locked and full in _locked():
            continue
        current = getattr(target, key)
        if hasattr(current, "__dataclass_fields__") and isinstance(value, dict):
            _merge(current, value, skip_locked, prefix=full + ".")
        elif key in ("access_key", "key_revealed") and skip_locked:
            continue  # never editable through the generic patch
        elif key == "api_key" and skip_locked and value in (None, ""):
            continue  # blank means "keep the stored key"
        else:
            try:
                setattr(target, key, type(current)(value) if current is not None else value)
            except (TypeError, ValueError):
                continue


def _locked() -> set[str]:
    out = set()
    for (section, name), env in ENV_OVERRIDES.items():
        if os.environ.get(ENV_PREFIX + env):
            out.add(f"{section}.{name}" if section else name)
    return out
