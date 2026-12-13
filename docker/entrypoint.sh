#!/bin/sh
# Use the models baked into the image when there are any; otherwise let Docling fetch them on first use.
set -e
if [ -z "$(ls -A "${DOCLING_ARTIFACTS_PATH:-/nonexistent}" 2>/dev/null)" ]; then
  unset DOCLING_ARTIFACTS_PATH
fi
mkdir -p "${HF_HOME:-/data/cache/huggingface}" 2>/dev/null || true
exec "$@"
