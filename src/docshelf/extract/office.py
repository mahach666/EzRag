"""Legacy Office formats (.doc .xls .ppt .rtf .odt ...) are converted by LibreOffice, then read like modern ones."""

from __future__ import annotations

import shutil
import subprocess
import tempfile
from pathlib import Path

from .base import LEGACY_OFFICE, ExtractorError, Unsupported


def soffice_path() -> str | None:
    return shutil.which("soffice") or shutil.which("libreoffice")


def convert_legacy(path: Path, work_dir: Path, timeout: int = 240) -> Path:
    """Convert to docx/xlsx/pptx inside ``work_dir`` and return the new file."""
    target_ext = LEGACY_OFFICE.get(path.suffix.lower())
    if not target_ext:
        raise Unsupported(f"{path.suffix} is not a legacy Office format.")
    exe = soffice_path()
    if not exe:
        raise Unsupported("LibreOffice is needed to read this old format (the Docker image includes it).")
    work_dir.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as profile:
        cmd = [
            exe,
            f"-env:UserInstallation=file://{Path(profile).as_posix()}",
            "--headless",
            "--norestore",
            "--convert-to",
            target_ext,
            "--outdir",
            str(work_dir),
            str(path),
        ]
        try:
            proc = subprocess.run(cmd, capture_output=True, timeout=timeout, text=True)
        except subprocess.TimeoutExpired as e:
            raise ExtractorError("LibreOffice took too long to convert the file.") from e
    out = work_dir / (path.stem + "." + target_ext)
    if proc.returncode != 0 or not out.exists():
        raise ExtractorError(f"LibreOffice could not convert the file: {(proc.stderr or proc.stdout)[:300]}")
    return out
