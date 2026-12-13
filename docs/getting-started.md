# Getting started

## With Docker

You need Docker with Compose and about 4 GB of free memory for the document reader.

```bash
git clone https://github.com/mahach666/EzRag
cd EzRag
docker compose up -d --build
```

Open <http://localhost:8765>. The first start builds two images (a few minutes): the server, and `docling`, the document reader with its layout and table models baked in so that nothing is downloaded later.

## With the prebuilt images

Each release also publishes both images to the GitHub Container registry, so you can skip the build: `ghcr.io/mahach666/ezrag` and `ghcr.io/mahach666/ezrag-docling`, tagged with the version (`0.1.0`) and `latest` (`linux/amd64`).

```bash
export EZRAG_IMAGE=ghcr.io/mahach666/ezrag:0.1.0 EZRAG_DOCLING_IMAGE=ghcr.io/mahach666/ezrag-docling:0.1.0
docker compose pull && docker compose up -d --no-build
```

## As a .NET tool

If you do not want Docker, EzRag is also a [.NET global tool](https://www.nuget.org/packages/EzRag). You need the [.NET 10 runtime](https://dotnet.microsoft.com/download) (the ASP.NET Core one is included in the SDK).

```bash
dotnet tool install -g EzRag
ezrag
```

Open <http://localhost:8765>. The command prints the access key and the data folder on start; the library lives in `%LOCALAPPDATA%\EzRag` on Windows and `~/.local/share/EzRag` on Linux and macOS unless `EZRAG_DATA` says otherwise. Update with `dotnet tool update -g EzRag`. The tool listens on `127.0.0.1` only; see [Settings and security](configuration.md) before sharing it.

What the tool does not bring: the `docling` reader (PDFs still work through the text layer and Tesseract, but Word, Excel, PowerPoint, HTML and EPUB are reported as "not read" until you start docling-serve yourself and set `EZRAG_DOCLING_URL`), Tesseract with Russian and English data (needed for scans and photos) and LibreOffice (old `.doc/.xls/.ppt`). Install the ones you need and make them available on `PATH`. The Docker setup has all of them.

## First steps

1. **Files:** drag files or a whole folder onto the page.
2. **Index:** press the button. Each file shows its status; **What is indexed** shows what the server actually saw (text, tables, pictures, warnings).
3. **Try search:** try a query on that tab before connecting a model.
4. **Connect:** copy the snippet for your client, see [Connect a model](connect.md).

## Search by meaning (embeddings)

Pick an embedding model on the **Settings** tab (the page has presets and a **Test** button), or set it in the environment:

| Option | How |
| --- | --- |
| Local, nothing leaves the machine | `docker compose -f docker-compose.yml -f docker-compose.ollama.yml up -d --build` starts Ollama with `qwen3-embedding:0.6b` and wires it up (the first start downloads the Ollama image, about 8 GB, and the model) |
| Ollama already on this computer | preset "Ollama on this computer" (`http://host.docker.internal:11434/v1`) |
| A hosted service | any OpenAI-compatible endpoint: OpenAI, OpenRouter, vLLM, ... (you enter the key yourself) |

Changing the embedding model re-embeds the files on the next **Index**; text extraction is not repeated.

## Back up

Data (files, index, settings) lives in the `ezrag-data` volume. Back it up with:

```bash
docker run --rm -v ezrag-data:/data -v "$PWD":/backup busybox tar czf /backup/ezrag-data.tgz -C /data .
```

For the tool, copy the data folder.
