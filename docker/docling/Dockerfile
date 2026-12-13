# syntax=docker/dockerfile:1.7
# docling-serve (https://github.com/docling-project/docling-serve) for DocShelf: CPU only, Tesseract with Russian
# for scans, and the layout/table models baked in, so the first run works without internet.
FROM python:3.12-slim-bookworm

# PRELOAD_MODELS=0 skips the ~1 GB of models (then they are downloaded on first use; needs internet).
ARG PRELOAD_MODELS=1

ENV PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1 \
    PIP_DISABLE_PIP_VERSION_CHECK=1 \
    DEBIAN_FRONTEND=noninteractive

RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      tesseract-ocr tesseract-ocr-rus tesseract-ocr-eng \
      libgl1 libglib2.0-0 libgomp1 curl \
 && rm -rf /var/lib/apt/lists/*

RUN useradd --create-home --uid 10001 docling \
 && mkdir -p /opt/docling-models \
 && chown docling:docling /opt/docling-models

# CPU-only PyTorch (the default wheel drags in ~2 GB of CUDA libraries that a CPU container never uses).
RUN pip install --index-url https://download.pytorch.org/whl/cpu torch torchvision
RUN pip install "docling-serve>=1.40"

USER docling
RUN if [ "$PRELOAD_MODELS" = "1" ]; then docling-tools models download -o /opt/docling-models; fi

ENV DOCLING_SERVE_ARTIFACTS_PATH=/opt/docling-models \
    DOCLING_SERVE_ENABLE_UI=false \
    HF_HOME=/home/docling/.cache/huggingface \
    UVICORN_PORT=5001
EXPOSE 5001
HEALTHCHECK --interval=30s --timeout=5s --start-period=120s --retries=5 \
  CMD curl -fsS http://127.0.0.1:5001/health || exit 1
CMD ["docling-serve", "run", "--host", "0.0.0.0", "--port", "5001"]
