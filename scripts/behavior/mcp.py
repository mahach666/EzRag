"""A small MCP client over HTTP (Streamable HTTP, JSON or SSE answers) for the behaviour harness."""

from __future__ import annotations

import json
import threading
from dataclasses import dataclass, field

import httpx

PROTOCOL = "2025-06-18"


@dataclass
class ToolResult:
    text: str = ""
    images: list[tuple[str, str]] = field(default_factory=list)  # (mime type, base64)
    is_error: bool = False


class McpHttp:
    def __init__(self, url: str, headers: dict[str, str] | None = None, timeout: float = 120.0):
        self.url = url
        self.http = httpx.Client(timeout=timeout, headers=headers or {})
        self.session: str | None = None
        self.version = PROTOCOL
        self.instructions = ""
        self.server_name = ""
        self._id = 0
        self._lock = threading.Lock()

    def _headers(self) -> dict[str, str]:
        h = {"Accept": "application/json, text/event-stream", "MCP-Protocol-Version": self.version}
        if self.session:
            h["Mcp-Session-Id"] = self.session
        return h

    def _request(self, method: str, params: dict | None = None) -> dict:
        with self._lock:
            self._id += 1
            rid = self._id
        body = {"jsonrpc": "2.0", "id": rid, "method": method}
        if params is not None:
            body["params"] = params
        r = self.http.post(self.url, json=body, headers=self._headers())
        r.raise_for_status()
        if sid := r.headers.get("mcp-session-id"):
            self.session = sid
        message = self._parse(r, rid)
        if "error" in message:
            raise RuntimeError(f"{method}: {message['error'].get('message', message['error'])}")
        return message.get("result", {})

    @staticmethod
    def _parse(r: httpx.Response, rid: int) -> dict:
        if "text/event-stream" in r.headers.get("content-type", ""):
            for line in r.text.splitlines():
                if line.startswith("data:"):
                    data = line[5:].strip()
                    if not data:
                        continue
                    msg = json.loads(data)
                    if msg.get("id") == rid:
                        return msg
            raise RuntimeError("no answer in the event stream")
        return r.json()

    def initialize(self) -> None:
        result = self._request(
            "initialize",
            {"protocolVersion": PROTOCOL, "capabilities": {}, "clientInfo": {"name": "ezrag-behavior-harness", "version": "1"}},
        )
        self.version = result.get("protocolVersion", PROTOCOL)
        self.instructions = result.get("instructions") or ""
        self.server_name = (result.get("serverInfo") or {}).get("name", "")
        self.http.post(
            self.url, json={"jsonrpc": "2.0", "method": "notifications/initialized"}, headers=self._headers()
        )

    def list_tools(self) -> list[dict]:
        tools: list[dict] = []
        cursor = None
        for _ in range(20):
            result = self._request("tools/list", {"cursor": cursor} if cursor else None)
            tools += result.get("tools", [])
            cursor = result.get("nextCursor")
            if not cursor:
                break
        return tools

    def call_tool(self, name: str, arguments: dict) -> ToolResult:
        result = self._request("tools/call", {"name": name, "arguments": arguments})
        out = ToolResult(is_error=bool(result.get("isError")))
        texts: list[str] = []
        for part in result.get("content", []):
            kind = part.get("type")
            if kind == "text":
                texts.append(part.get("text", ""))
            elif kind == "image":
                out.images.append((part.get("mimeType", "image/jpeg"), part.get("data", "")))
            elif kind == "resource":
                texts.append((part.get("resource") or {}).get("text", ""))
        out.text = "\n".join(texts)
        return out

    def close(self) -> None:
        self.http.close()
