"""Command line: ``docshelf serve`` starts the server."""

from __future__ import annotations

import argparse
import os


def main() -> None:
    parser = argparse.ArgumentParser(prog="docshelf", description="Simple self-hosted RAG server")
    sub = parser.add_subparsers(dest="cmd")
    serve = sub.add_parser("serve", help="start the web UI, REST API and MCP endpoint")
    serve.add_argument("--host", default=os.environ.get("DOCSHELF_HOST", "0.0.0.0"))
    serve.add_argument("--port", type=int, default=int(os.environ.get("DOCSHELF_PORT", "8765")))
    args = parser.parse_args()
    if args.cmd in (None, "serve"):
        import uvicorn

        from .api import create_app

        host = getattr(args, "host", os.environ.get("DOCSHELF_HOST", "0.0.0.0"))
        port = getattr(args, "port", int(os.environ.get("DOCSHELF_PORT", "8765")))
        uvicorn.run(create_app(), host=host, port=port, log_level="info")


if __name__ == "__main__":
    main()
