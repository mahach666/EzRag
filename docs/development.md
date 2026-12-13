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

CI runs the tests and the corpus check, packs the tool, and builds both images.

## This site

The site is built with [docfx](https://dotnet.github.io/docfx/) from `docs/`:

```bash
dotnet tool restore
dotnet docfx docfx.json --serve
```

Links from the pages to files outside `docs/` must be absolute GitHub URLs, otherwise the build fails.
