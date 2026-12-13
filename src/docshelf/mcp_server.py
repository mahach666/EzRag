"""The MCP endpoint: read-only tools an LLM agent uses to search and read the indexed documents."""

from __future__ import annotations

import secrets
from typing import TYPE_CHECKING
from urllib.parse import parse_qs

from mcp.server import MCPServer
from mcp.server.mcpserver import Image
from mcp.server.transport_security import TransportSecuritySettings

from .models import prepare_image
from .text import clip

if TYPE_CHECKING:
    from .core import Core

INSTRUCTIONS = (
    "Private document library (regulations, standards, code samples, drawings, internal documents; mostly "
    "Russian). Workflow: call `search` with a natural-language question or exact terms (standard numbers, "
    "clause numbers, identifiers work well); each result names the file and page. Use `read_file` to read more "
    "around a hit, `get_image` to look at the actual picture/drawing/page when the text description is not "
    "enough, and `list_files` to see what is available. Always cite file and page in your answer."
)


def build_mcp(core: Core) -> MCPServer:
    mcp = MCPServer("DocShelf", instructions=INSTRUCTIONS)

    @mcp.tool()
    def search(query: str, limit: int = 8, file: str | None = None, kind: str | None = None) -> str:
        """Search the library by meaning and by exact words. Returns the best fragments with file and page.

        Args:
            query: A question or keywords, in any language (Russian works best for Russian documents).
            limit: How many fragments to return (1-20).
            file: Optional file name (or part of it) to search inside only that file.
            kind: Optional filter: text, table, figure (pictures, drawings), code or page (scanned pages).
        """
        hits = core.search.search(query, limit=max(1, min(limit, 20)), file=file, kind=kind)
        if not hits:
            return f"Nothing found for: {query}"
        out = [f"Found {len(hits)} fragment(s) for: {query}", ""]
        for i, h in enumerate(hits, 1):
            where = h.file
            if h.page_from:
                where += f", p. {h.page_from}" + (
                    f"-{h.page_to}" if h.page_to and h.page_to != h.page_from else ""
                )
            head = f" · {h.heading}" if h.heading else ""
            img = f" · picture available: get_image(chunk_id={h.chunk_id})" if h.image else ""
            out.append(f"[{i}] {where}{head} · {h.kind} · chunk {h.chunk_id}{img}")
            out.append(clip(h.text, 1200))
            out.append("")
        return "\n".join(out).strip()

    @mcp.tool()
    def read_file(file: str, page: int | None = None, offset: int = 0, max_chars: int = 12000) -> str:
        """Read the indexed text of a file in order (optionally one page), to get context around a search hit.

        Args:
            file: File name as shown by list_files (a part of the name is enough if it is unique).
            page: Only this page (1-based), when the file has pages.
            offset: Character offset to continue reading a long file.
            max_chars: Maximum characters to return (up to 30000).
        """
        row = core.db.get_file_by_name(file)
        if row is None:
            like = core.db.query(
                "SELECT * FROM files WHERE name LIKE ? ORDER BY name LIMIT 5", (f"%{file}%",)
            )
            if len(like) == 1:
                row = like[0]
            elif like:
                raise ValueError("Several files match: " + "; ".join(r["name"] for r in like))
            else:
                raise ValueError(f"No such file: {file}")
        if row["status"] != "indexed":
            raise ValueError(f"The file is not indexed yet (status: {row['status']}).")
        chunks = core.db.file_chunks(row["id"])
        if page is not None:
            chunks = [
                c
                for c in chunks
                if c["page_from"] is not None and c["page_from"] <= page <= (c["page_to"] or c["page_from"])
            ]
        parts = []
        for c in chunks:
            label = f"[{c['kind']}" + (f", p. {c['page_from']}" if c["page_from"] else "") + "]"
            parts.append(f"{label} {c['text']}")
        text = "\n\n".join(parts)
        if not text:
            return "No text on that page." if page is not None else "The file has no text."
        max_chars = max(500, min(max_chars, 30000))
        chunk = text[offset : offset + max_chars]
        tail = len(text) - (offset + len(chunk))
        if tail > 0:
            chunk += f"\n\n… {tail} more characters; continue with offset={offset + len(chunk)}."
        return chunk

    @mcp.tool()
    def list_files(contains: str | None = None) -> str:
        """List the files in the library with their type, pages and indexing status."""
        rows = core.db.list_files()
        if contains:
            rows = [r for r in rows if contains.lower() in r["name"].lower()]
        if not rows:
            return "The library is empty." if not contains else "No files match."
        lines = []
        for r in rows[:300]:
            pages = f", {r['pages']} p." if r["pages"] else ""
            lines.append(f"- {r['name']} ({r['status']}{pages}, {r['chunk_count']} fragments)")
        if len(rows) > 300:
            lines.append(f"… and {len(rows) - 300} more")
        return "\n".join(lines)

    @mcp.tool()
    def get_image(chunk_id: int | None = None, file: str | None = None, page: int | None = None) -> Image:
        """Return a picture to look at: the figure/drawing/page behind a search hit, or a page of a PDF.

        Use chunk_id from a search result that says a picture is available, or give file and page.
        """
        data: tuple[bytes, str] | None = None
        if chunk_id is not None:
            data = core.chunk_image(chunk_id)
            if data is None:
                raise ValueError("That fragment has no picture.")
        elif file and page:
            row = core.db.get_file_by_name(file)
            if row is None:
                like = core.db.query(
                    "SELECT * FROM files WHERE name LIKE ? ORDER BY name LIMIT 2", (f"%{file}%",)
                )
                row = like[0] if len(like) == 1 else None
            if row is None:
                raise ValueError(f"No single file matches: {file}")
            try:
                data = core.page_image(row, page)
            except (LookupError, Exception) as e:  # noqa: BLE001
                raise ValueError(str(e)) from e
        else:
            raise ValueError("Give chunk_id, or file and page.")
        raw, _mime = data
        jpeg, _ = prepare_image(raw, 1600)
        return Image(data=jpeg, format="jpeg")

    return mcp


class KeyGate:
    """ASGI wrapper: the MCP and REST endpoints need the access key (Bearer header or ?key=)."""

    def __init__(self, app, get_key):
        self.app = app
        self.get_key = get_key

    async def __call__(self, scope, receive, send):
        if scope["type"] != "http" or scope["method"] == "OPTIONS":
            return await self.app(scope, receive, send)
        provided = ""
        for k, v in scope.get("headers", []):
            if k == b"authorization" and v[:7].lower() == b"bearer ":
                provided = v[7:].decode("latin-1").strip()
                break
        if not provided:
            q = parse_qs(scope.get("query_string", b"").decode("latin-1"))
            provided = (q.get("key") or [""])[0]
        expected = self.get_key()
        if not provided or not secrets.compare_digest(provided.encode(), expected.encode()):
            body = b'{"error":"unauthorized","hint":"send the access key as Authorization: Bearer <key>"}'
            await send(
                {
                    "type": "http.response.start",
                    "status": 401,
                    "headers": [
                        (b"content-type", b"application/json"),
                        (b"www-authenticate", b'Bearer realm="docshelf"'),
                        (b"content-length", str(len(body)).encode()),
                    ],
                }
            )
            await send({"type": "http.response.body", "body": body})
            return
        await self.app(scope, receive, send)


def mcp_asgi(core: Core, mcp: MCPServer):
    app = mcp.streamable_http_app(
        streamable_http_path="/mcp",
        stateless_http=True,
        json_response=True,
        transport_security=TransportSecuritySettings(enable_dns_rebinding_protection=False),
    )
    return KeyGate(app, lambda: core.settings.current.access_key)
