# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/), and the
project uses [Semantic Versioning](https://semver.org/). The text of a version section becomes the release notes of the
tag, so write it for people who read only that.

## [Unreleased]

## [0.2.0] - 2026-12-14

Rules for models, and fixes found by a live check of the picture descriptions with a real vision model (a 3B local model).
There was no 0.1.1 release: its changes are in this version.

### Added

- Every file has a mode: **Reference** (default, found by search) or **Rule (always)**. The text of the rule files goes to the
  model at the start of every session, without a search, like the instructions of a project or an always-on rule of an editor.
  Set it in the new Mode column of the Files tab (also for several files at once, and with *Upload as rules*), or over REST
  (`POST /api/files/mode`, the upload field `mode`, `mode` in `GET /api/files`).
- MCP tool `get_rules`, resource `ezrag://rules` and REST `GET /api/rules` (text, `version`, `count`, `truncated`, `not_shown`).
  The server instructions point to `get_rules` when rules exist. Limit 20,000 characters by default (`max_chars`), whole files
  only; a file that does not fit is named at the end and the Files tab warns.
- The usage notes sent to MCP clients say that the library is the primary source and wins over the model's own knowledge, and
  that rules apply to every action and answer, not only to questions.

### Fixed

- Descriptions of pictures were written in English for Russian drawings: small models ignore "the language of the text in the
  picture". With the setting "auto" the language is now taken from the document's own text (Cyrillic means Russian; Chinese,
  Japanese and Korean are told apart too) and named in the request. A fixed language still wins.
- With a language set, the request now asks the model to first say in full sentences what the picture is and shows, and only
  then to list the labels. Before, a small model mostly re-typed the labels in that language.
- A PDF read while no vision model was connected did not get its page pictures when one was connected later, until the file was
  read again from scratch. Turning the vision model or its two switches on or off now reads PDFs again on the next Index.
- A CAD sheet saved as PDF has a text layer, so it counted as a readable page and got no picture and no description. Pages that
  are mostly vector lines are now drawn and described like the pictures of DXF files (with a vision model set).
- While Docling was converting a file, EzRag asked for its status in a tight loop when the service answered at once (about 16,000
  requests and 4 MB of log in a minute for four documents). There is now a pause between the checks (0.5 s, growing to 3 s), and
  the compose file keeps at most three 10 MB log files per container.

### Changed

- Files read before this version are read again on the next Index (the reading version went from 3 to 4), so that PDF drawings
  get their pictures.

## [0.1.0] - 2026-12-13

First public version of EzRag, a small self-hosted RAG server for your own documents.

### Added

- Web page, REST API and an MCP endpoint (`/mcp`, tools `search`, `read_file`, `list_files`, `get_image`) behind one
  access key.
- Many formats: PDF (also scans), Word, Excel, PowerPoint, old Office files, HTML, EPUB, Markdown, CSV, source code,
  DXF/DWG drawings and images, with the original pictures kept for the agent.
- Hybrid search: SQLite FTS5 keywords with Russian and English stemming, merged with embeddings by reciprocal rank
  fusion; it also works with no embedding model.
- Optional vision model (any OpenAI-compatible endpoint) that describes figures, drawings and bad scans.
- Web page in ten languages: English, Russian, Spanish, Portuguese, French, German, Italian, Simplified Chinese,
  Japanese and Korean.
- Docker images (the server, and the Docling document reader) with a compose file, and the `EzRag` .NET tool:
  `dotnet tool install -g EzRag`, then `ezrag`.
