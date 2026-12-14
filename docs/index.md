# EzRag

A small self-hosted RAG server for your own documents. Drop files on a web page, press **Index**, and give the address to any LLM or agent that speaks MCP. Add or remove files whenever you like.

## What it does

- **Many formats, pictures included.** PDF (also scans), Word, Excel, PowerPoint, old `.doc/.xls/.ppt/.rtf/.odt`, HTML, EPUB, Markdown, CSV, source code, DXF/DWG drawings, and images (PNG, JPG, TIFF, ...). Tables stay tables. Pictures, drawings and badly scanned pages are described by a vision model you choose, and the original image is kept so that the agent can look at it.
- **Ten interface languages.** English, Russian, Spanish, Portuguese, French, German, Italian, Simplified Chinese, Japanese and Korean (see [Languages](languages.md)).
- **Russian and English documents out of the box.** Keyword search stems both languages, text recognition is Tesseract with `rus+eng`, and standard numbers such as `GOST R 21.101-2020` are searchable as one token or by parts.
- **Hybrid search.** Keywords (SQLite FTS5) and meaning (embeddings) merged by reciprocal rank fusion. It also works with no embedding model configured: you get keyword search and a note on the Files page.
- **One address for models.** MCP over HTTP at `/mcp` with the tools `search`, `read_file`, `list_files`, `get_image` (returns the picture itself) and `get_rules`. A REST API sits next to it.
- **Rules and reference documents.** A file marked *Rule (always)* is handed to the model at the start of every session, without a search; every other file is found by search. See [Rules and reference documents](rules.md).
- **Built on .NET 10.** ASP.NET Core, the official C# MCP SDK, SQLite. No external database.

## Install

| Way | Use it when |
| --- | --- |
| Docker Compose (two containers and one volume) | You want everything included: the Docling document reader, Tesseract, LibreOffice. |
| `dotnet tool install -g EzRag` | You have the .NET 10 runtime and no Docker. Install the readers you need yourself. |

Both are described in [Getting started](getting-started.md).

## Where next

- [Getting started](getting-started.md): install, index the first files, try a search.
- [Connect a model](connect.md): the MCP address, snippets for Claude Code and other clients, the tools.
- [Files and formats](formats.md): how each kind of file is read, embeddings, the vision model, limits.
- [Settings and security](configuration.md): the access key, the network, the environment variables.
- [Languages](languages.md): the interface languages and how to add one.
- [Development](development.md): build, tests, the test corpus.
- [Releasing](releasing.md): how a version reaches GitHub and nuget.org.

## Links

- Source code: [github.com/mahach666/EzRag](https://github.com/mahach666/EzRag)
- Releases: [GitHub Releases](https://github.com/mahach666/EzRag/releases)
- NuGet: [EzRag](https://www.nuget.org/packages/EzRag)
