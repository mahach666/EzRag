# Connect a model

The server address is `http://<host>:8765/mcp`, the key is on the **Connect** tab (shown once on first open).

```bash
# Claude Code
claude mcp add --transport http ezrag http://localhost:8765/mcp --header "Authorization: Bearer <KEY>"
```

```json
{ "mcpServers": { "ezrag": { "url": "http://localhost:8765/mcp", "headers": { "Authorization": "Bearer <KEY>" } } } }
```

Clients that cannot send headers can use `http://localhost:8765/mcp?key=<KEY>`. Clients that only speak stdio can use `npx mcp-remote http://localhost:8765/mcp --header "Authorization: Bearer <KEY>"`.

## Tools

The tools are read-only; nothing in MCP can change or delete your files.

| Tool | What it does |
| --- | --- |
| `search` | hybrid search; optional `file` and `kind` filters; returns passages with file, page and score |
| `read_file` | the text of a file (or one `page`), for when a passage is not enough |
| `list_files` | what is in the library |
| `get_image` | the picture or page image behind a search hit (`chunk_id`), or any page of a file |
| `get_rules` | the standing rules: the files marked *Rule (always)*, to be read first in every session ([rules](rules.md)) |

Search always returns the nearest passages even when none is relevant; there is no relevance threshold yet. Agents should read the scores and the text.

## REST

A REST API sits next to MCP (the web page uses it). Every request needs the access key as `Authorization: Bearer <KEY>`. The black-box check in [`scripts/corpus_eval.py`](https://github.com/mahach666/EzRag/blob/main/scripts/corpus_eval.py) is a working example of the upload, index and search calls.
