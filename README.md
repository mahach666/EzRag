# EzRag

A small self-hosted RAG server for your own documents. Drop files in a web page, press **Index**, and give the
address to any LLM or agent that speaks MCP. Add or remove files whenever you like.

Documentation: <https://mahach666.github.io/EzRag/>

- **Many formats, pictures included.** PDF (also scans), Word, Excel, PowerPoint, old `.doc/.xls/.ppt/.rtf/.odt`,
  HTML, EPUB, Markdown, CSV, source code, DXF/DWG drawings, and images (PNG, JPG, TIFF, ...). Tables stay tables.
  Pictures, drawings and badly scanned pages are described by a vision model you choose, and the original
  image is kept so that the agent can look at it.
- **Ten interface languages.** English, Russian, Spanish, Portuguese, French, German, Italian, Simplified Chinese,
  Japanese and Korean (the same set as NetIntelligentChat); see [Languages](#languages).
- **Russian and English documents out of the box.** Keyword search stems both languages, text recognition is
  Tesseract with `rus+eng`, and standard numbers such as `GOST R 21.101-2020` are searchable as one token or by parts.
- **Hybrid search.** Keywords (SQLite FTS5) and meaning (embeddings) merged by reciprocal rank fusion. It also
  works with no embedding model configured: you get keyword search and a note on the Files page.
- **One address for models.** MCP over HTTP at `/mcp` with the tools `search`, `read_file`, `list_files`, `get_image`
  (returns the picture itself) and `get_rules`. A REST API sits next to it.
- **Rules and reference documents.** A file marked *Rule (always)* is handed to the model at the start of every session,
  without a search; every other file is found by search.
- **Built on .NET 10.** ASP.NET Core, the official C# MCP SDK, SQLite. Two containers and one volume, no external
  database.

## Quick start

You need Docker with Compose and about 4 GB of free memory for the document reader.

```bash
git clone https://github.com/mahach666/EzRag
cd EzRag
docker compose up -d --build
```

Open <http://localhost:8765>. The first start builds two images (a few minutes): the server, and `docling`, the
document reader with its layout and table models baked in so that nothing is downloaded later.

1. **Files:** drag files or a whole folder onto the page.
2. **Index:** press the button. Each file shows its status; **What is indexed** shows what the server
   actually saw (text, tables, pictures, warnings).
3. **Try search:** try a query on that tab before connecting a model.
4. **Connect:** copy the snippet for your client.

### Prebuilt images

Each release also publishes both images to the GitHub Container registry, so you can skip the build:
`ghcr.io/mahach666/ezrag` and `ghcr.io/mahach666/ezrag-docling`, tagged with the version (`0.1.0`) and `latest`
(`linux/amd64`).

```bash
export EZRAG_IMAGE=ghcr.io/mahach666/ezrag:0.1.0 EZRAG_DOCLING_IMAGE=ghcr.io/mahach666/ezrag-docling:0.1.0
docker compose pull && docker compose up -d --no-build
```

### Install as a .NET tool

If you do not want Docker, EzRag is also a [.NET global tool](https://www.nuget.org/packages/EzRag). You need the
[.NET 10 runtime](https://dotnet.microsoft.com/download) (the ASP.NET Core one is included in the SDK).

```bash
dotnet tool install -g EzRag
ezrag
```

Open <http://localhost:8765>. The command prints the access key and the data folder on start; the library lives in
`%LOCALAPPDATA%\EzRag` on Windows and `~/.local/share/EzRag` on Linux and macOS unless `EZRAG_DATA` says otherwise.
Update with `dotnet tool update -g EzRag`. The tool listens on `127.0.0.1` only; see [Settings and security](#settings-and-security)
before sharing it.

What the tool does not bring: the `docling` reader (PDFs still work through the text layer and Tesseract, but Word, Excel,
PowerPoint, HTML and EPUB are reported as "not read" until you start docling-serve yourself and set `EZRAG_DOCLING_URL`),
Tesseract with Russian and English data (needed for scans and photos) and LibreOffice (old `.doc/.xls/.ppt`). Install
the ones you need and make them available on `PATH`. The Docker setup above has all of them.

### How files are read

| Kind | Reader |
| --- | --- |
| Text, Markdown, CSV, source code (UTF-8, UTF-16, Windows-1251, cp866) | the server itself |
| DXF and DWG drawings | the server itself: texts (model space and sheet layouts), title-block attributes, dimensions, layers, plus pictures it draws itself: model space and up to three sheets (lines, arcs, polylines, blocks, texts; hatches, view windows and 3D are simplified) |
| PDF | Docling (layout, tables, OCR). If Docling does not answer: the text layer, and Tesseract for pages without text. With a vision model set, a page that is mostly vector lines (a CAD sheet saved as PDF) is also drawn and described, next to its text |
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

Set an OpenAI-compatible **vision** endpoint on the Settings tab. EzRag sends it figures, drawings and pages
without a usable text layer and stores the answer as searchable text next to the image. Results are cached by
image hash. Without a vision model, images are still stored and recognised text is still searched; you just get
no descriptions. A CPU-only computer is too slow for a local vision model, so in practice this is a hosted model:
**the pictures leave your machine**, so choose the endpoint accordingly.

## Languages

The web page speaks English, Russian, Spanish, Portuguese, French, German, Italian, Simplified Chinese (`zh-Hans`),
Japanese and Korean. It starts in the language chosen in the selector at the top right, otherwise in the first
language of the browser that EzRag has, otherwise in English (Traditional Chinese browsers get English).

- The page is written in English and the English text is the key, as in NetIntelligentChat. Every other language
  is one file `src/EzRag.Server/wwwroot/lang/<code>.json` of `"English text": "translation"`; a text that is
  missing shows in English. `lang/languages.json` lists the languages with their own names.
- To add a language, copy a file, translate the values, keep the `{placeholders}` and add the language to
  `languages.json`, to `VisionPrompts.LanguageNames` and to the list in `LocalizationTests`. The tests check that
  every table is complete, has no extra texts, keeps placeholders and technical names, and is written in its own
  script.
- The tables were written by a model, not by native speakers; corrections are welcome.
- Text produced by the server itself (the labels `Drawing layers:` and `Image:` in the index, the messages of the
  REST API, the MCP tools) is English. Notes about a file and its progress are sent as codes and shown in the
  language of the page.
- **Language of descriptions** (Settings, vision model): by default a picture is described in the language of the
  document's own text (Cyrillic text means Russian; Chinese, Japanese and Korean are told apart too), otherwise the model
  follows the text in the picture and uses English when there is none; you can fix any of the ten languages instead.
- Documents may be in any language. Keyword search stems Russian words and plain Latin words (English rules); other
  words (accented letters, Greek, ...) are matched as written, and Chinese or Japanese text is not split into words,
  so there the search by meaning has to do the work (it is as good as your embedding model is in that language).
  The images ship Tesseract data for English and Russian only: for other languages add `tesseract-ocr-<lang>`
  packages to the Dockerfiles and list the codes in `EZRAG_OCR_LANGS`.

## Connect a model

The server address is `http://<host>:8765/mcp`, the key is on the **Connect** tab (shown once on first open).

```bash
# Claude Code
claude mcp add --transport http ezrag http://localhost:8765/mcp --header "Authorization: Bearer <KEY>"
```

```json
{ "mcpServers": { "ezrag": { "url": "http://localhost:8765/mcp", "headers": { "Authorization": "Bearer <KEY>" } } } }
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
| `get_rules` | the standing rules: the files marked *Rule (always)*, to be read first in every session |

## Rules and reference documents

Every file has a mode. **Reference** (the default) files are found by search. **Rule (always)** files are delivered to the
model at the start of every session, without a search, like the instructions of a project or an always-on rule of an editor:
use them for what must hold for every action and every answer (a style guide, the answer language, "no yellow remarks").

- Set the mode in the **Mode** column of the Files tab, with *Mode of selected*, with *Upload as rules*, or over REST
  (`POST /api/files/mode`, the upload field `mode`).
- The MCP instructions point to the tool `get_rules` when rules exist; the tool and the resource `ezrag://rules` return
  the text, and `GET /api/rules` returns it with a `version` for clients that build their own system prompt.
- At most 20,000 characters by default, whole files only, in name order (number the names to order them); a file that does
  not fit is named at the end and the Files tab warns. Only indexed files count. Rule files stay searchable.

See [Rules and reference documents](docs/rules.md).

## Settings and security

- The server is bound to `127.0.0.1` by default. To use it from other computers set `EZRAG_BIND=0.0.0.0`
  (the tool: `EZRAG_HOST=0.0.0.0`) and a strong `EZRAG_TOKEN` in a `.env` file next to `docker-compose.yml`
  (the tool: in the environment), and put it behind HTTPS.
- Everything needs the access key (browser, REST, MCP). Without `EZRAG_TOKEN` a key is generated, written to the
  server log (`docker compose logs ezrag`) and shown once to the first browser that opens the page on `localhost`
  or a local network address (not to another website's page, not under a public domain name); **Issue a new key**
  on the Connect tab replaces it. On a server that other people can reach, set `EZRAG_TOKEN` yourself.
- The `docling` container is not published to the host: only the server talks to it.
- API keys of model providers are stored in `settings.json` inside the volume (mode 0600) and are never sent
  back to the browser. Values given through the environment win over the page and are not written to disk.

| Variable | Meaning |
| --- | --- |
| `EZRAG_TOKEN` | access key (otherwise generated) |
| `EZRAG_HOST`, `EZRAG_PORT` | address and port the server listens on (default `127.0.0.1` and `8765`; the image sets `0.0.0.0` inside the container) |
| `EZRAG_BIND` | address the compose file publishes the port on (default `127.0.0.1`) |
| `EZRAG_EMBED_URL`, `_MODEL`, `_KEY`, `_QUERY_PREFIX`, `_DOCUMENT_PREFIX` | embedding endpoint |
| `EZRAG_VISION_URL`, `_MODEL`, `_KEY` | vision endpoint |
| `EZRAG_OCR_ENGINE`, `EZRAG_OCR_LANGS` | `auto`, `tesseract`, `rapidocr`, `easyocr`, `off`; Tesseract languages (default `rus,eng`, the ones in the images) |
| `EZRAG_DOCLING_URL` | address of docling-serve (compose sets `http://docling:5001`) |
| `EZRAG_DATA` | data folder (`/data` in the image; otherwise a folder of the current user, see above) |
| `EZRAG_MAX_UPLOAD_MB` | upload size limit (600) |
| `EZRAG_PUBLIC_URL` | address shown on the Connect tab when the server sits behind a proxy |
| `EZRAG_PRELOAD_MODELS=0` | build argument: leave the Docling models out of the image (downloaded on first use) |

Data (files, index, settings) lives in the `ezrag-data` volume. Back it up with
`docker run --rm -v ezrag-data:/data -v "$PWD":/backup busybox tar czf /backup/ezrag-data.tgz -C /data .`.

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
EZRAG_DATA=./data dotnet run --project src/EzRag.Server   # http://localhost:8765
```

Layout: `src/EzRag.Core` (readers, storage, search, indexing), `src/EzRag.Server` (REST, MCP, web page),
`tests/EzRag.Tests`, `docker/docling` (the document reader image).

Tests use a fake embedder and a fake vision model (`base_url` `fake:`) and a stand-in for docling-serve that
answers with captured Docling output, so they need no network or keys.

**Test corpus.** `tests/corpus` holds 30 generated files of all supported formats (scans, a photographed
page, drawings, old Office files, ...) with a `manifest.json` of what must be found. The documents are in Russian on
purpose: it is the hardest case for stemming and recognition, and test data is not translated. Check any running server
against it, using only REST and MCP:

```bash
pip install -r tools/requirements.txt
python scripts/corpus_eval.py http://127.0.0.1:8765 <KEY> --skip vision,semantic
```

`--skip` takes the tags `docling`, `soffice`, `ocr`, `vision`, `semantic` for checks your setup cannot run.
`tools/make_corpus.py` regenerates the corpus; `tools/fake_docling_serve.py` is a stand-in for docling-serve for
machines that cannot run the real one. CI runs the tests and the corpus check, and builds both images.

**Behaviour tests.** `tests/behavior` answers a different question: does a connected model start *acting* on the
documents? It holds 37 files of a made-up company (every format, one fact per file: invented codes, naming schemes,
inverted conventions, prohibitions) and 42 tasks. Each task runs twice with a real model: without EzRag (must fail) and with
EzRag over MCP (must pass), scored from the actions the model takes. See [tests/behavior/README.md](tests/behavior/README.md);
`python scripts/behavior_selftest.py` runs in CI.

## License

MIT

Licences of the libraries and programs EzRag uses: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Security reports: [SECURITY.md](SECURITY.md).
