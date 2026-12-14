# Files and formats

## How files are read

| Kind | Reader |
| --- | --- |
| Text, Markdown, CSV, source code (UTF-8, UTF-16, Windows-1251, cp866) | the server itself |
| DXF and DWG drawings | the server itself: texts (model space and sheet layouts), title-block attributes, dimensions, layers, plus pictures it draws itself: model space and up to three sheets (lines, arcs, polylines, blocks, texts; hatches, view windows and 3D are simplified) |
| PDF | Docling (layout, tables, OCR). If Docling does not answer: the text layer, and Tesseract for pages without text. With a vision model set, a page that is mostly vector lines (a CAD sheet saved as PDF) is also drawn and described, next to its text |
| Images and scans (PNG, JPEG, TIFF incl. multi-page fax, BMP, GIF, WebP) | Docling OCR, plus plain Tesseract when Docling finds much less text than Tesseract does (scanned tables); without Docling, Tesseract alone (table grids are erased first). Phone photos stored sideways (EXIF) are turned upright; a multi-page TIFF is read like a scanned PDF |
| Word, Excel, PowerPoint, HTML, EPUB | Docling |
| `.doc .xls .ppt .rtf .odt .ods .odp` | converted by LibreOffice to the modern format, then Docling |

The server works without the `docling` container, but then Word, Excel, PowerPoint, HTML and EPUB are reported as "not read" in the file list, and PDFs lose layout and table analysis.

## Pictures, drawings, bad scans (vision model)

Set an OpenAI-compatible **vision** endpoint on the Settings tab. EzRag sends it figures, drawings and pages without a usable text layer and stores the answer as searchable text next to the image. Results are cached by image hash. Without a vision model, images are still stored and recognised text is still searched; you just get no descriptions. A CPU-only computer is too slow for a local vision model, so in practice this is a hosted model: **the pictures leave your machine**, so choose the endpoint accordingly.

By default a picture is described in the language of the document's own text (Cyrillic text means Russian; Chinese, Japanese and Korean are told apart too), otherwise the model follows the text in the picture and uses English when there is none; you can fix any of the ten [languages](languages.md) instead.

## Search and languages of documents

Documents may be in any language. Keyword search stems Russian words and plain Latin words (English rules); other words (accented letters, Greek, ...) are matched as written, and Chinese or Japanese text is not split into words, so there the search by meaning has to do the work (it is as good as your embedding model is in that language).

The images ship Tesseract data for English and Russian only: for other languages add `tesseract-ocr-<lang>` packages to the Dockerfiles and list the codes in `EZRAG_OCR_LANGS`.

## Limits worth knowing

- DXF is read fully; DWG is read by a pure C# library, which handles the common versions but not every one. Export DXF or PDF from your CAD for the most reliable result.
- CPU only. Large scanned PDFs take minutes per file; progress is shown per file. A GPU is not used.
- Handwriting and low-quality photos depend on the recognition engine and the vision model you pick.
- Not built for many users or huge libraries: vectors are searched by brute force in memory (fine for tens of thousands of passages).
