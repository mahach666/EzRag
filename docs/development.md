# Development

You need the .NET 10 SDK. For the readers' external programs: Tesseract with Russian data and LibreOffice (tests that need them are skipped when they are missing).

```bash
dotnet build
dotnet test                                   # unit and integration tests, no network or keys
EZRAG_DATA=./data dotnet run --project src/EzRag.Server   # http://localhost:8765
```

## Layout

| Folder | Content |
| --- | --- |
| `src/EzRag.Core` | readers, storage, search, indexing |
| `src/EzRag.Server` | REST, MCP, web page (`wwwroot`) |
| `tests/EzRag.Tests` | xUnit tests |
| `tests/corpus` | generated test documents of all supported formats |
| `docker/docling` | the document reader image |

Tests use a fake embedder and a fake vision model (`base_url` `fake:`) and a stand-in for docling-serve that answers with captured Docling output, so they need no network or keys.

## Test corpus

`tests/corpus` holds 30 generated files of all supported formats (scans, a photographed page, drawings, old Office files, ...) with a `manifest.json` of what must be found. The documents are in Russian on purpose: it is the hardest case for stemming and recognition, and test data is not translated. Check any running server against it, using only REST and MCP:

```bash
pip install -r tools/requirements.txt
python scripts/corpus_eval.py http://127.0.0.1:8765 <KEY> --skip vision,semantic
```

`--skip` takes the tags `docling`, `soffice`, `ocr`, `vision`, `semantic` for checks your setup cannot run. `tools/make_corpus.py` regenerates the corpus; `tools/fake_docling_serve.py` is a stand-in for docling-serve for machines that cannot run the real one.

## Behaviour tests

`tests/behavior` answers a different question from the corpus: does a connected model start *acting* on the documents? It holds 37 files of a made-up company (every format, one fact per file: invented codes, naming schemes, inverted conventions, prohibitions) and 42 tasks. Each task runs twice with a real model: without EzRag (must fail) and with EzRag over MCP (must pass), scored from the actions the model takes, not from its words. Policy cases check that a rule in the library which forbids a request makes the model refuse it and cite the rule, and that an allowed request is still done. See [tests/behavior/README.md](https://github.com/mahach666/EzRag/blob/main/tests/behavior/README.md). `python scripts/behavior_selftest.py` runs in CI and needs no model.

CI runs the tests, the corpus check and the behaviour self-test, packs the tool, and builds both images.

## This site

The site is built with [docfx](https://dotnet.github.io/docfx/) from `docs/`:

```bash
dotnet tool restore
dotnet docfx docfx.json --serve
```

Links from the pages to files outside `docs/` must be absolute GitHub URLs, otherwise the build fails.
