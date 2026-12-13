# DocShelf

A small self-hosted RAG server for your own documents. Drop files in a web page, press **Index**, and give the
address to any LLM or agent that speaks MCP. Add or remove files whenever you like.

Russian version: [README.ru.md](README.ru.md)

- **Many formats, pictures included.** PDF (also scans), Word, Excel, PowerPoint, old `.doc/.xls/.ppt/.rtf/.odt`,
  HTML, EPUB, Markdown, CSV, source code, DXF/DWG drawings, and images (PNG, JPG, TIFF, ...). Tables stay tables.
  Pictures, drawings and badly scanned pages are described by a vision model you choose, and the original
  image is kept so that the agent can look at it.
- **Works with Russian.** Text recognition (Tesseract, `rus+eng`), stemming for Russian and English, and standard
  numbers such as `ГОСТ Р 21.101-2020` are searchable as one token or by parts.
- **Hybrid search.** Keywords (SQLite FTS5) and meaning (embeddings) merged by reciprocal rank fusion. It also
  works with no embedding model configured: you get keyword search and a note on the Files page.
- **One address for models.** MCP over HTTP at `/mcp` with the tools `search`, `read_file`, `list_files` and
  `get_image` (returns the picture itself). A REST API sits next to it.
- **Built on .NET 10.** ASP.NET Core, the official C# MCP SDK, SQLite. Two containers and one volume, no external
  database.

## Quick start

You need Docker with Compose and about 4 GB of free memory for the document reader.

```bash
git clone https://github.com/mahach666/docshelf
cd docshelf
docker compose up -d --build
```

Open <http://localhost:8765>. The first start builds two images (a few minutes): the server, and `docling`, the
document reader with its layout and table models baked in so that nothing is downloaded later.

1. **Files:** drag files or a whole folder onto the page.
2. **Index:** press the button. Each file shows its status; **What is indexed** shows what the server
   actually saw (text, tables, pictures, warnings).
3. **Try search:** try a query on that tab before connecting a model.
4. **Connect:** copy the snippet for your client.

### How files are read

| Kind | Reader |
| --- | --- |
| Text, Markdown, CSV, source code (UTF-8, UTF-16, Windows-1251, cp866) | the server itself |
| DXF and DWG drawings | the server itself: texts (model space and sheet layouts), title-block attributes, dimensions, layers, plus pictures it draws itself: model space and up to three sheets (lines, arcs, polylines, blocks, texts; hatches, view windows and 3D are simplified) |
| PDF | Docling (layout, tables, OCR). If Docling does not answer: the text layer, and Tesseract for pages without text |
| Images and scans (PNG, JPEG, TIFF incl. multi-page fax, BMP, GIF, WebP) | Docling OCR, plus plain Tesseract when Docling finds much less text than Tesseract does (scanned tables); without Docling, Tesseract alone (table grids are erased first). Phone photos stored sideways (EXIF) are turned upright; a multi-page TIFF is read like a scanned PDF |
| Word, Excel, PowerPoint, HTML, EPUB | Docling |
| `.doc .xls .ppt .rtf .odt .ods .odp` | converted by LibreOffice to the modern format, then Docling |

The server works without the `docling` container, but then Word, Excel, PowerPoint, HTML and EPUB are reported as
"not read" in the file list, and PDFs lose layout and table analysis.

### Embeddings (search by meaning)

Pick one on the **Settings** tab (the page has presets and a **Test** button), or set it in the environment:

| Option | How |
| --- | --- |
| Local, nothing leaves the machine | `docker compose -f docker-compose.yml -f docker-compose.ollama.yml up -d --build` starts Ollama with `qwen3-embedding:0.6b` and wires it up (the first start downloads the Ollama image, about 8 GB, and the model) |
| Ollama already on this computer | preset "Ollama on this computer" (`http://host.docker.internal:11434/v1`) |
| A hosted service | any OpenAI-compatible endpoint: OpenAI, OpenRouter, vLLM, ... (you enter the key yourself) |

Changing the embedding model re-embeds the files on the next **Index**; text extraction is not repeated.

### Pictures, drawings, bad scans (vision model)

Set an OpenAI-compatible **vision** endpoint on the Settings tab. DocShelf sends it figures, drawings and pages
without a usable text layer and stores the answer as searchable text next to the image. Results are cached by
image hash. Without a vision model, images are still stored and recognised text is still searched; you just get
no descriptions. A CPU-only computer is too slow for a local vision model, so in practice this is a hosted model:
**the pictures leave your machine**, so choose the endpoint accordingly.

## Connect a model

The server address is `http://<host>:8765/mcp`, the key is on the **Connect** tab (shown once on first open).

```bash
# Claude Code
claude mcp add --transport http docshelf http://localhost:8765/mcp --header "Authorization: Bearer <KEY>"
```

```json
{ "mcpServers": { "docshelf": { "url": "http://localhost:8765/mcp", "headers": { "Authorization": "Bearer <KEY>" } } } }
```

Clients that cannot send headers can use `http://localhost:8765/mcp?key=<KEY>`. Clients that only speak stdio
can use `npx mcp-remote http://localhost:8765/mcp --header "Authorization: Bearer <KEY>"`.

Tools (read-only; nothing in MCP can change or delete your files):

| Tool | What it does |
| --- | --- |
| `search` | hybrid search; optional `file` and `kind` filters; returns passages with file, page and score |
| `read_file` | the text of a file (or one `page`), for when a passage is not enough |
| `list_files` | what is in the library |
| `get_image` | the picture or page image behind a search hit (`chunk_id`), or any page of a file |

## Settings and security

- The server is bound to `127.0.0.1` by default. To use it from other computers set `DOCSHELF_BIND=0.0.0.0`
  and a strong `DOCSHELF_TOKEN` in a `.env` file next to `docker-compose.yml`, and put it behind HTTPS.
- Everything needs the access key (browser, REST, MCP). Without `DOCSHELF_TOKEN` a key is generated, written to the
  server log (`docker compose logs docshelf`) and shown once to the first browser that opens the page on `localhost`
  or a local network address (not to another website's page, not under a public domain name); **Issue a new key**
  on the Connect tab replaces it. On a server that other people can reach, set `DOCSHELF_TOKEN` yourself.
- The `docling` container is not published to the host: only the server talks to it.
- API keys of model providers are stored in `settings.json` inside the volume (mode 0600) and are never sent
  back to the browser. Values given through the environment win over the page and are not written to disk.

| Variable | Meaning |
| --- | --- |
| `DOCSHELF_TOKEN` | access key (otherwise generated) |
| `DOCSHELF_BIND`, `DOCSHELF_PORT` | published address and port (compose) |
| `DOCSHELF_EMBED_URL`, `_MODEL`, `_KEY`, `_QUERY_PREFIX`, `_DOCUMENT_PREFIX` | embedding endpoint |
| `DOCSHELF_VISION_URL`, `_MODEL`, `_KEY` | vision endpoint |
| `DOCSHELF_OCR_ENGINE`, `DOCSHELF_OCR_LANGS` | `auto`, `tesseract`, `rapidocr`, `easyocr`, `off`; languages (default `rus,eng`) |
| `DOCSHELF_DOCLING_URL` | address of docling-serve (compose sets `http://docling:5001`) |
| `DOCSHELF_DATA` | data folder (`/data` in the image) |
| `DOCSHELF_MAX_UPLOAD_MB` | upload size limit (600) |
| `DOCSHELF_PUBLIC_URL` | address shown on the Connect tab when the server sits behind a proxy |
| `DOCSHELF_PRELOAD_MODELS=0` | build argument: leave the Docling models out of the image (downloaded on first use) |

Data (files, index, settings) lives in the `docshelf-data` volume. Back it up with
`docker run --rm -v docshelf-data:/data -v "$PWD":/backup busybox tar czf /backup/docshelf-data.tgz -C /data .`.

## Limits worth knowing

- DXF is read fully; DWG is read by a pure C# library, which handles the common versions but not every one.
  Export DXF or PDF from your CAD for the most reliable result.
- Search always returns the nearest passages even when none is relevant; there is no relevance threshold yet.
  Agents should read the scores and the text.
- CPU only. Large scanned PDFs take minutes per file; progress is shown per file. A GPU is not used.
- Handwriting and low-quality photos depend on the recognition engine and the vision model you pick.
- Not built for many users or huge libraries: vectors are searched by brute force in memory (fine for tens of
  thousands of passages).

## Development

You need the .NET 10 SDK. For the readers' external programs: Tesseract with Russian data and LibreOffice
(tests that need them are skipped when they are missing).

```bash
dotnet build
dotnet test                                   # unit and integration tests, no network or keys
DOCSHELF_DATA=./data dotnet run --project src/DocShelf.Server   # http://localhost:8765
```

Layout: `src/DocShelf.Core` (readers, storage, search, indexing), `src/DocShelf.Server` (REST, MCP, web page),
`tests/DocShelf.Tests`, `docker/docling` (the document reader image).

Tests use a fake embedder and a fake vision model (`base_url` `fake:`) and a stand-in for docling-serve that
answers with captured Docling output, so they need no network or keys.

**Test corpus.** `tests/corpus` holds 30 generated Russian files of all supported formats (scans, a photographed
page, drawings, old Office files, ...) with a `manifest.json` of what must be found. Check any running server
against it, using only REST and MCP:

```bash
pip install -r tools/requirements.txt
python scripts/corpus_eval.py http://127.0.0.1:8765 <KEY> --skip vision,semantic
```

`--skip` takes the tags `docling`, `soffice`, `ocr`, `vision`, `semantic` for checks your setup cannot run.
`tools/make_corpus.py` regenerates the corpus; `tools/fake_docling_serve.py` is a stand-in for docling-serve for
machines that cannot run the real one. CI runs the tests and the corpus check, and builds both images.

## License

MIT
