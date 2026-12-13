# Security policy

## Reporting a vulnerability

Please do not open a public issue for a security problem. Use **Security > Report a vulnerability** on the
[repository page](https://github.com/mahach666/EzRag/security/advisories/new) (GitHub private vulnerability reporting). Say which
version you tested and how to reproduce the problem. You will get an answer as soon as possible; there is no bug bounty.

## Supported versions

Only the latest release gets fixes.

## What EzRag protects, and what it does not

- Every part of the server (web page, REST API, MCP) needs the access key. The server listens on `127.0.0.1` by default; if you
  open it to a network, set your own `EZRAG_TOKEN` and put it behind HTTPS.
- MCP tools are read-only.
- Documents and the index stay on your machine. The only things that leave it are what you send to the embedding and vision
  endpoints you configure yourself (pictures included), so choose those endpoints accordingly.
- API keys for those endpoints are stored in `settings.json` in the data folder (file mode 0600) and are never sent back to the
  browser.
