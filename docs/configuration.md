# Settings and security

## Security

- The server is bound to `127.0.0.1` by default. To use it from other computers set `EZRAG_BIND=0.0.0.0` (the tool: `EZRAG_HOST=0.0.0.0`) and a strong `EZRAG_TOKEN` in a `.env` file next to `docker-compose.yml` (the tool: in the environment), and put it behind HTTPS.
- Everything needs the access key (browser, REST, MCP). Without `EZRAG_TOKEN` a key is generated, written to the server log (`docker compose logs ezrag`) and shown once to the first browser that opens the page on `localhost` or a local network address (not to another website's page, not under a public domain name); **Issue a new key** on the Connect tab replaces it. On a server that other people can reach, set `EZRAG_TOKEN` yourself.
- The `docling` container is not published to the host: only the server talks to it.
- API keys of model providers are stored in `settings.json` inside the data folder (mode 0600) and are never sent back to the browser. Values given through the environment win over the page and are not written to disk.
- MCP tools are read-only.

To report a vulnerability see the [security policy](https://github.com/mahach666/EzRag/blob/main/SECURITY.md).

## Environment variables

| Variable | Meaning |
| --- | --- |
| `EZRAG_TOKEN` | access key (otherwise generated) |
| `EZRAG_HOST`, `EZRAG_PORT` | address and port the server listens on (default `127.0.0.1` and `8765`; the image sets `0.0.0.0` inside the container) |
| `EZRAG_BIND` | address the compose file publishes the port on (default `127.0.0.1`) |
| `EZRAG_EMBED_URL`, `_MODEL`, `_KEY`, `_QUERY_PREFIX`, `_DOCUMENT_PREFIX` | embedding endpoint |
| `EZRAG_VISION_URL`, `_MODEL`, `_KEY` | vision endpoint |
| `EZRAG_OCR_ENGINE`, `EZRAG_OCR_LANGS` | `auto`, `tesseract`, `rapidocr`, `easyocr`, `off`; Tesseract languages (default `rus,eng`, the ones in the images) |
| `EZRAG_DOCLING_URL` | address of docling-serve (compose sets `http://docling:5001`) |
| `EZRAG_DATA` | data folder (`/data` in the image; otherwise a folder of the current user) |
| `EZRAG_MAX_UPLOAD_MB` | upload size limit (600) |
| `EZRAG_PUBLIC_URL` | address shown on the Connect tab when the server sits behind a proxy |
| `EZRAG_PRELOAD_MODELS=0` | build argument: leave the Docling models out of the image (downloaded on first use) |
