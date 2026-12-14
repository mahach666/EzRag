"""A small tool-calling agent loop over an OpenAI-compatible chat API (OpenAI, OpenRouter, OpenCode Go, Ollama, ...).

It does what the chat of the NetIntelligentChat family does: the tools of the library server come with the prefix
`ezrag_`, the server's own notes ("instructions" of the MCP handshake) are added to the system prompt, and pictures
returned by a tool are passed to the model in the next user message.
"""

from __future__ import annotations

import json
import time
from collections.abc import Callable
from dataclasses import dataclass, field

import httpx

MAX_TOOL_CHARS = 24000


@dataclass
class Tool:
    name: str
    description: str
    parameters: dict
    handler: Callable[[dict], tuple[str, list[tuple[str, str]]]]  # -> (text, [(mime, base64)])
    server: str = "actions"  # "ezrag" or "actions"
    original: str = ""  # the name on its own server


@dataclass
class Result:
    final: str = ""
    calls: list[dict] = field(default_factory=list)
    requests: int = 0
    prompt_tokens: int = 0
    completion_tokens: int = 0
    error: str = ""
    stop: str = ""


def _post(client: httpx.Client, url: str, headers: dict, body: dict, tries: int = 4) -> dict:
    last = ""
    for attempt in range(tries):
        try:
            r = client.post(url, json=body, headers=headers)
        except httpx.HTTPError as e:
            last = f"{type(e).__name__}: {e}"
        else:
            if r.status_code == 200:
                return r.json()
            last = f"HTTP {r.status_code}: {r.text[:300]}"
            if r.status_code not in (408, 409, 425, 429, 500, 502, 503, 504):
                break
        time.sleep(2 * (attempt + 1) ** 2)
    raise RuntimeError(last)


def run_agent(
    *,
    base_url: str,
    model: str,
    api_key: str,
    system: str,
    prompt: str,
    tools: list[Tool],
    vision: bool = True,
    max_turns: int = 14,
    temperature: float | None = None,
    extra: dict | None = None,
    timeout: float = 240.0,
) -> Result:
    res = Result()
    by_name = {t.name: t for t in tools}
    payload_tools = [
        {"type": "function", "function": {"name": t.name, "description": t.description, "parameters": t.parameters}}
        for t in tools
    ]
    messages: list[dict] = [{"role": "system", "content": system}, {"role": "user", "content": prompt}]
    url = base_url.rstrip("/") + "/chat/completions"
    headers = {"Authorization": f"Bearer {api_key}", "Content-Type": "application/json"} if api_key else {}
    with httpx.Client(timeout=timeout) as client:
        for _turn in range(max_turns):
            body: dict = {"model": model, "messages": messages}
            if payload_tools:
                body["tools"] = payload_tools
            if temperature is not None:
                body["temperature"] = temperature
            body.update(extra or {})
            try:
                data = _post(client, url, headers, body)
            except Exception as e:  # noqa: BLE001
                res.error = str(e)
                return res
            res.requests += 1
            usage = data.get("usage") or {}
            res.prompt_tokens += usage.get("prompt_tokens", 0) or 0
            res.completion_tokens += usage.get("completion_tokens", 0) or 0
            choice = (data.get("choices") or [{}])[0]
            msg = choice.get("message") or {}
            res.stop = choice.get("finish_reason") or ""
            assistant: dict = {"role": "assistant", "content": msg.get("content") or ""}
            if msg.get("reasoning_content"):
                assistant["reasoning_content"] = msg["reasoning_content"]
            tool_calls = msg.get("tool_calls") or []
            if tool_calls:
                assistant["tool_calls"] = tool_calls
            messages.append(assistant)
            if not tool_calls:
                res.final = assistant["content"] or ""
                return res
            pictures: list[tuple[str, str]] = []
            for tc in tool_calls:
                fn = tc.get("function") or {}
                name = fn.get("name", "")
                raw = fn.get("arguments") or "{}"
                try:
                    args = json.loads(raw) if isinstance(raw, str) else dict(raw)
                except json.JSONDecodeError:
                    args = None
                tool = by_name.get(name)
                record = {"tool": name, "server": tool.server if tool else "?", "args": args, "ok": True, "images": 0}
                if tool is None:
                    text, imgs = f"Unknown tool {name}.", []
                    record["ok"] = False
                elif args is None:
                    text, imgs = "The arguments are not valid JSON.", []
                    record["ok"] = False
                else:
                    try:
                        text, imgs = tool.handler(args)
                    except Exception as e:  # noqa: BLE001
                        text, imgs = f"Tool error: {e}", []
                        record["ok"] = False
                record["result"] = text[:24000]
                record["images"] = len(imgs)
                record["original"] = tool.original if tool else name
                res.calls.append(record)
                note = ""
                if imgs:
                    if vision:
                        pictures += imgs[:4]
                        note = f"\n[Images: {len(imgs[:4])}, they are passed in the next message.]"
                    else:
                        note = f"\n[Images: {len(imgs)}, but this model does not accept images.]"
                if len(text) > MAX_TOOL_CHARS:
                    text = text[:MAX_TOOL_CHARS] + f"\n...[answer truncated to {MAX_TOOL_CHARS} characters]"
                messages.append({"role": "tool", "tool_call_id": tc.get("id", ""), "content": text + note})
            if pictures:
                parts: list[dict] = [{"type": "text", "text": "Images from tool results. This is not a message from the user."}]
                parts += [{"type": "image_url", "image_url": {"url": f"data:{m};base64,{d}"}} for m, d in pictures]
                messages.append({"role": "user", "content": parts})
        res.error = f"no final answer after {max_turns} turns"
        res.final = messages[-1].get("content") if isinstance(messages[-1].get("content"), str) else ""
    return res
