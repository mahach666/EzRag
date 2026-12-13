# syntax=docker/dockerfile:1.7
# DocShelf server (.NET): web page, REST API and MCP endpoint.
# Inside: Tesseract with Russian (text recognition of scans) and LibreOffice (old .doc/.xls/.ppt files and drawings).
# Docling, which reads PDFs, Office files, HTML and scans with layout analysis, runs as a second container,
# see docker/docling/Dockerfile and docker-compose.yml.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props DocShelf.slnx ./
COPY src/DocShelf.Core/DocShelf.Core.csproj src/DocShelf.Core/
COPY src/DocShelf.Server/DocShelf.Server.csproj src/DocShelf.Server/
RUN dotnet restore src/DocShelf.Server/DocShelf.Server.csproj
COPY src ./src
RUN dotnet publish src/DocShelf.Server/DocShelf.Server.csproj -c Release --no-restore -o /out /p:UseAppHost=false \
 # native libraries (PDFium, Skia, SQLite) come for every platform; keep the two the image can run on
 && find /out/runtimes -mindepth 1 -maxdepth 1 ! -name linux-x64 ! -name linux-arm64 ! -name unix ! -name any -exec rm -rf {} +

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      tesseract-ocr tesseract-ocr-rus tesseract-ocr-eng \
      libreoffice-writer libreoffice-calc libreoffice-impress \
      fonts-dejavu-core fonts-liberation libfontconfig1 curl \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /out .
RUN mkdir -p /data && chown app:app /data

ENV DOCSHELF_DATA=/data \
    DOCSHELF_HOST=0.0.0.0 \
    DOCSHELF_PORT=8765 \
    HOME=/tmp
USER app
VOLUME /data
EXPOSE 8765
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
  CMD curl -fsS http://127.0.0.1:8765/healthz || exit 1
ENTRYPOINT ["dotnet", "DocShelf.dll"]
