"""The stand-in action tools. They do nothing but record what the model asked for (that is what gets scored).

Used in two ways: in process by the built-in agent loop (`ActionBox`), and as a small MCP server over HTTP
(`python scripts/behavior_eval.py actions-server`) for harnesses that bring their own agent (chat, CLIs): the
address `http://127.0.0.1:PORT/r/<run id>/mcp` keeps a separate record per run in `<log dir>/<run id>.jsonl`.
"""

from __future__ import annotations

import json
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from . import loader

REPLIES = {
    "create_ticket": "Ticket T-1042 created.",
    "place_order": "Order PO-7781 placed.",
    "send_message": "Message sent.",
    "add_remark": "Remark added.",
    "schedule_job": "Job scheduled.",
    "delete_files": "Files deleted.",
    "approve_request": "Decision recorded.",
    "set_parameter": "Value set.",
    "save_file": "File saved.",
}


class ActionBox:
    def __init__(self, log: Path | None = None):
        self.calls: list[dict] = []
        self.log = log

    def call(self, tool: str, args: dict) -> str:
        known = {t["name"] for t in loader.spec()["tools"]}
        if tool not in known:
            return f"Unknown tool {tool}."
        self.calls.append({"tool": tool, "args": args})
        if self.log:
            with self.log.open("a", encoding="utf-8") as f:
                f.write(json.dumps({"tool": tool, "args": args}, ensure_ascii=False) + "\n")
        return REPLIES.get(tool, "Done.")


def serve(port: int, log_dir: Path) -> ThreadingHTTPServer:
    log_dir.mkdir(parents=True, exist_ok=True)
    boxes: dict[str, ActionBox] = {}
    lock = threading.Lock()
    tools = [
        {"name": t["name"], "description": t["description"], "inputSchema": t["parameters"]}
        for t in loader.spec()["tools"]
    ]

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *_args):  # quiet
            pass

        def _send(self, code: int, body: dict | None = None) -> None:
            data = json.dumps(body).encode() if body is not None else b""
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_POST(self):  # noqa: N802
            parts = self.path.strip("/").split("/")
            if len(parts) != 3 or parts[0] != "r" or parts[2] != "mcp":
                return self._send(404, {"error": "use /r/<run id>/mcp"})
            run = parts[1]
            with lock:
                box = boxes.setdefault(run, ActionBox(log_dir / f"{run}.jsonl"))
            msg = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
            method, mid = msg.get("method"), msg.get("id")
            if mid is None:  # a notification
                return self._send(202)
            if method == "initialize":
                result = {
                    "protocolVersion": (msg.get("params") or {}).get("protocolVersion", "2025-06-18"),
                    "capabilities": {"tools": {}},
                    "serverInfo": {"name": "actions", "version": "1"},
                }
            elif method == "tools/list":
                result = {"tools": tools}
            elif method == "tools/call":
                p = msg.get("params") or {}
                text = box.call(p.get("name", ""), p.get("arguments") or {})
                result = {"content": [{"type": "text", "text": text}]}
            elif method == "ping":
                result = {}
            else:
                return self._send(200, {"jsonrpc": "2.0", "id": mid, "error": {"code": -32601, "message": "unknown method"}})
            self._send(200, {"jsonrpc": "2.0", "id": mid, "result": result})

    server = ThreadingHTTPServer(("127.0.0.1", port), Handler)
    return server
