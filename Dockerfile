# syntax=docker/dockerfile:1.7
# DocShelf: one image with everything the readers need (Tesseract with Russian, LibreOffice for
# legacy Office files, Docling with its layout/table models baked in), so that the first run works offline.
FROM python:3.12-slim-bookworm

# PRELOAD_MODELS=0 skips the ~1 GB of Docling models (they are then downloaded on first use into the data volume).
ARG PRELOAD_MODELS=1
# WITH_DWG=0 leaves out the DWG -> DXF converter (LibreDWG), which is best effort anyway.
ARG WITH_DWG=1

ENV PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1 \
    PIP_DISABLE_PIP_VERSION_CHECK=1 \
    DEBIAN_FRONTEND=noninteractive

RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      tesseract-ocr tesseract-ocr-rus tesseract-ocr-eng \
      libreoffice-writer libreoffice-calc libreoffice-impress \
      fonts-dejavu-core fonts-liberation \
      libgl1 libglib2.0-0 libgomp1 \
 && if [ "$WITH_DWG" = "1" ]; then \
      apt-get install -y --no-install-recommends libredwg-tools || echo "WARNING: libredwg-tools not available, DWG files will be reported as unsupported"; \
    fi \
 && rm -rf /var/lib/apt/lists/*

RUN useradd --create-home --uid 10001 docshelf \
 && mkdir -p /data /opt/docling-models \
 && chown docshelf:docshelf /data /opt/docling-models

# 1. CPU-only PyTorch (the default wheel drags in ~2 GB of CUDA libraries that a CPU container never uses).
RUN pip install --index-url https://download.pytorch.org/whl/cpu torch torchvision

# 2. Docling and its models: a heavy layer that only changes when this line does.
RUN pip install "docling>=2.50"
USER docshelf
RUN if [ "$PRELOAD_MODELS" = "1" ]; then \
      docling-tools models download layout tableformer code_formula picture_classifier -o /opt/docling-models \
      && (docling-tools models download rapidocr --rapidocr-backend-lang onnxruntime:ru --rapidocr-backend-lang onnxruntime:en -o /opt/docling-models \
          || echo "WARNING: RapidOCR models were not preloaded; Tesseract is the default OCR engine anyway"); \
    fi
USER root

# 3. The application itself (small, changes often).
WORKDIR /app
COPY pyproject.toml README.md LICENSE ./
COPY src ./src
RUN pip install .

COPY docker/entrypoint.sh /usr/local/bin/docshelf-entrypoint
RUN chmod +x /usr/local/bin/docshelf-entrypoint

ENV DOCSHELF_DATA=/data \
    DOCSHELF_HOST=0.0.0.0 \
    DOCSHELF_PORT=8765 \
    DOCLING_ARTIFACTS_PATH=/opt/docling-models \
    HF_HOME=/data/cache/huggingface \
    HOME=/home/docshelf

USER docshelf
VOLUME /data
EXPOSE 8765
HEALTHCHECK --interval=30s --timeout=5s --start-period=40s --retries=3 \
  CMD python -c "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8765/healthz', timeout=4)"

ENTRYPOINT ["docshelf-entrypoint"]
CMD ["docshelf", "serve"]
