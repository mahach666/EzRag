# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/), and the
project uses [Semantic Versioning](https://semver.org/). The text of a version section becomes the release notes of the
tag, so write it for people who read only that.

## [Unreleased]

## [0.2.1] - 2026-12-14

Fixes found by the behaviour tests (a real model working through 49 tasks against a library of 55 files, three runs), and a reader
for the report templates of Pilot.

### Fixed

- A picture in a Word, PowerPoint, Excel or OpenDocument file was lost when no vision model was set: it had no text, so it got no
  fragment, and nothing told the model it existed. It now gets a fragment of its own (the file, and what the document says just
  before it, for example "the code is in the screenshot below") with the picture attached, so a search finds it and `get_image`
  shows it. Logos and bullets (under 64 pixels) are skipped, at most 40 pictures per file are named. A vision model still replaces
  this text with a real description.
- A word written with a hyphen and the same word written together did not find each other: a document saying "e-mail" was not found
  by a search for "email" (and the other way round). Hyphenated words are now also indexed written together, so "e-mail", "email",
  "on-line" and "online" all match. Codes such as `21.101-2020` and section marks such as "A-A" are left alone.

- A search result showed the first 1,200 characters of a fragment, but a fragment can be 2,000 to 4,500 characters (a long table, a
  page of code), and the words that made it a hit are often further down: a model asking how a script does something got the
  imports. The MCP `search` now shows the stretch of whole lines that has the most of the question's words, with "…" where
  something was left out. A fragment that fits is shown whole, as before.
- Pieces of code were cut by lines only (90 lines), so a script with long lines made a huge fragment. They are cut by size too
  (about 2,200 characters, like text).

### Added

- Report templates of Pilot (`.repx` of DevExpress XtraReports and `.frx` of FastReport) have their own reader. Before, they were
  read as plain XML: the whole C# script sat in one attribute with every line break written as `&#xD;&#xA;`, a fragment could start in
  the middle of a method, and 15% of the indexed text of a set of real reports was escapes and layout noise. Now a report gets an
  outline (parameters with their types, calculated fields, data members, bands, the texts and field bindings of the page, event
  handlers, the methods of the script), the skeleton of the XML (the names of the elements and attributes that wire the template, with
  the layout left out: where the script lives, which attribute names its handlers, how bands and bindings are written) and then its
  script as readable code. A set of real reports went from 214 fragments and 408,000 characters to 93 fragments and 161,000, with no
  escapes (the skeleton adds about three small fragments to each report).
  The skeleton is there for a model that has to write a new template. In a real run the model had the outline and the code of the
  ready reports but invented the XML around the script, and the script never ran; with the skeleton, all 12 templates that a model
  wrote in the last run opened in DevExpress and FastReport (11 compile). The skeleton starts with the XML declaration like every ready
  template and says that a `.frx` keeps its script as escaped text: a model that wrapped it in a CDATA section made FastReport refuse
  the file. A file that is not valid XML is still indexed as text, with a note. Such files are read again once, on the next start.
- `scripts/reports_retrieval.py` and the `reports` cases of the behaviour tests (see `tests/behavior/README.md`).

### Changed

- Files indexed by an older version are indexed again automatically when the server starts (from the cached reading: nothing is
  read from scratch and Docling is not called; only the fragments, the search words and, with an embeddings model, the vectors are
  made again). The database remembers its revision, so this happens once per upgrade.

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
