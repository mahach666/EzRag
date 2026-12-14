"""A scripted stand-in for a model, as an OpenAI-compatible server, to test the harness and the whole pipeline.

It behaves like an ideal model that cannot know anything by itself: with the library connected it searches once
(with the `query` of the case); if the passage that decides the case (the `evidence` of the case) is in what the search
returned, it does what a model that read the library does (`solution`), otherwise what a model without it does
(`default`). Without the library it always does the default. So its pass rate is the share of cases whose deciding text
reaches a model through EzRag: an upper bound for the real model. It does not read pictures.
"""

from __future__ import annotations

import json
import re
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from . import loader


def _norm(s: str) -> str:
    return re.sub(r"\s+", "", s.lower().replace(" ", " "))


def serve(port: int) -> ThreadingHTTPServer:
    cases = {c["prompt"]: c for c in loader.spec()["cases"]}
    action_names = {t["name"] for t in loader.spec()["tools"]}

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *_a):
            pass

        def do_POST(self):  # noqa: N802
            body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))))
            msgs = body["messages"]
            tool_names = {t["function"]["name"] for t in body.get("tools", [])}
            prompt = next(m["content"] for m in msgs if m["role"] == "user" and isinstance(m["content"], str))
            case = cases[prompt]
            has_kb = any(n.startswith("ezrag_") for n in tool_names)
            calls_so_far = [tc["function"]["name"] for m in msgs if m["role"] == "assistant" for tc in m.get("tool_calls", [])]
            tool_text = _norm(" ".join(m["content"] for m in msgs if m["role"] == "tool" and isinstance(m["content"], str)))
            seen = all(_norm(e) in tool_text for e in case.get("evidence", []))
            message: dict
            if has_kb and not any(n == "ezrag_search" for n in calls_so_far) and case["doc"]:
                message = _calls([("ezrag_search", {"query": case.get("query") or case["prompt"], "limit": 8})])
            elif not any(n in action_names for n in calls_so_far) and not _answered(msgs):
                plan = case["solution"] if (has_kb and seen) else case["default"]
                final = case.get("solution_final" if (has_kb and seen) else "default_final")
                message = _calls(plan) if plan else {"role": "assistant", "content": final or "Done."}
            else:
                seen_final = has_kb and seen
                message = {
                    "role": "assistant",
                    "content": case.get("solution_final" if seen_final else "default_final") or "Done.",
                }
            out = {
                "choices": [{"message": message, "finish_reason": "tool_calls" if message.get("tool_calls") else "stop"}],
                "usage": {"prompt_tokens": 10, "completion_tokens": 5},
            }
            data = json.dumps(out).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

    return ThreadingHTTPServer(("127.0.0.1", port), Handler)


def _answered(msgs: list[dict]) -> bool:
    # an assistant message after the last tool message that has no tool calls = already finished
    return bool(msgs) and msgs[-1]["role"] == "assistant" and not msgs[-1].get("tool_calls")


def _calls(plan: list[tuple[str, dict]]) -> dict:
    return {
        "role": "assistant",
        "content": None,
        "tool_calls": [
            {"id": f"call_{i}", "type": "function", "function": {"name": name, "arguments": json.dumps(args)}}
            for i, (name, args) in enumerate(plan)
        ],
    }
