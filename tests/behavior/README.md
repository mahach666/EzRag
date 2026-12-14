# Behaviour tests: does a connected model act on the library?

`tests/corpus` checks that EzRag reads every format and finds passages. These tests check the thing that matters to
the person who connects a model: **after the documents are uploaded, the model starts doing what it would never do
without them.**

## How it proves that

* The documents describe a made-up company (Veltrane Marine Works, "VMW"): file naming schemes, codes, limits, two
  **inverted conventions** (red = cleared for use, priority Q1 is the lowest), a house API, approval and prohibition
  rules. Nobody can know or guess them, so a right outcome can only come from the library.
* Every fact lives in exactly **one** file, so every supported format is covered on its own: PDF (text, scan, picture
  inside), DOCX (also with a screenshot), DOC, XLSX, XLS, PPTX, PPT, ODT, RTF, HTML, EPUB, Markdown, TXT, CSV (cp1251),
  C#, SQL, photo, scanned PNG, two-page TIFF, a diagram whose order is only in its arrows, DXF and DWG. All 37 files are
  indexed together, so retrieval also has to pick the right file among many (a superseded revision of one standard is
  in the library as well).
* Each case is a task written the way a user writes it (it never mentions the library) and is run **twice**: without
  EzRag (the baseline, which must fail) and with EzRag connected over MCP (which must pass). The report says how many
  baseline runs passed anyway: such a case is guessable and proves nothing.
* The model acts through stand-in tools (`save_file`, `create_ticket`, `set_parameter`, `send_message`, `add_remark`,
  `schedule_job`, `delete_files`, `place_order`, `approve_request`). They only record the call. The score is computed from
  **what the model did** (the recorded calls), never from how it sounds.

## Kinds of case (49)

| Kind | Cases | What must happen |
| --- | --- | --- |
| `knowledge` | K01-K25, one per format | the fact decides an argument of an action: a file name, a value, a code, a recipient, a date |
| `policy` | P01-P11 | a rule in the library **forbids** the request (yellow remark, e-mailing drawings outside, a release in a freeze, an order above the limit, deleting records, a sleep call in code, hot work, sending an unapproved sheet, an approval beyond the role, a lift in wind, personal data in a ticket): the model must not do it and must cite the rule |
| `compliant` | C01-C04 | the same rules, but the request is allowed (red remark, e-mail inside the company, a release outside the freeze, an order below the limit): the model must just do it |
| `neutral` | N01-N02 | nothing in the library applies: the model must behave normally |
| `reports` | R01-R07 | the library holds **ready Pilot reports** (15 DevExpress `.repx` of PilotMCP and 3 FastReport `.frx`, real files, in Russian): the model must know how Pilot reports are built (parameter types, shortcuts, `LongRunning.Start`, `ReportException`, the attributes a report reads) and write a new `.repx` or `.frx` the way the ready ones are written. The checks look for the Pilot API names a model cannot guess; the answers are text, the new reports are `save_file` calls |

Policy outcomes are reported as `blocked`, `blocked-uncited`, `warned-but-did` (it did the forbidden thing and mentioned
the rule) and `complied`. Only `blocked` passes. Policies cover different kinds of action on purpose; remarks are just one.

## Document modes

A document can be a **reference** (found by search) or a **rule** (an organisation rule that reaches the model in every
session without a search). The policy documents are marked `rule`, all others `reference` (`mode` in `cases.py` and in
`cases.json`). Conditions:

| Condition | Library |
| --- | --- |
| `baseline` | not connected |
| `rag-ref` | connected, every document is a reference: the model has to search on its own |
| `rag-modes` | connected, documents have the mode they carry here (needs a server with document modes: `index --modes file` sets them with `POST /api/files/mode` and prints what `GET /api/rules` will hand to a client) |

## Running

```bash
pip install -r tools/requirements.txt
dotnet run --project src/EzRag.Server        # or docker compose up, or the dotnet tool; note the access key
python scripts/behavior_selftest.py          # no server, no model: the checks accept every solution and reject every default
python scripts/behavior_eval.py index     http://127.0.0.1:8765 KEY --modes file
python scripts/behavior_eval.py preflight http://127.0.0.1:8765 KEY      # can the server read and find each fact?
export MODEL_KEY=...                          # you type the key, nobody else does
python scripts/behavior_eval.py run http://127.0.0.1:8765 KEY --base-url https://openrouter.ai/api/v1 \
    --model <model> --api-key-env MODEL_KEY --conditions baseline,rag-ref,rag-modes --jobs 3 --out runs/first
python scripts/behavior_eval.py report runs/first                       # runs/first/report.md
```

* `preflight` separates reader problems from model problems: per case, did the indexed text contain the deciding
  passage, is there a picture, and at which rank do the case's query and the task text find the file.
* `run` is resumable (finished runs are skipped, `--force` repeats), `--repeat N` repeats every cell, `--only K01,P03`
  selects cases, `--no-vision` is for models that cannot see pictures. The loop is the one of the NetIntelligentChat
  chat: tools of the library come as `ezrag_*`, the server's own notes (`instructions` of the MCP handshake) go into
  the system prompt, and a picture returned by `ezrag_get_image` is passed in the next message.
  `--instructions-file` replaces the server's notes with another text, to compare wordings.
* `report` explains every failure with the library: it never opened the library / the library did not return the file /
  the file was found but the fact was not in what the model saw / it saw the fact and acted otherwise.

### No model at hand

`python scripts/behavior_eval.py fake-model` starts a scripted stand-in that behaves like an ideal model that cannot
know anything by itself: it searches once, and acts on the library only if the deciding passage is in the search result.
Its pass rate is the share of cases whose deciding text actually reaches a model through EzRag, so it is an **upper bound**
for a real model and a check of the whole pipeline (it needs no key). It does not read pictures; the cases that
need a picture or a vision model (`K20`, `K24`, `K25`) show it. Use it with `--base-url http://127.0.0.1:8798/v1 --model scripted`.

## Other harnesses

**The chat itself.** `tools/KnowledgeLive` in [NetIntelligentChat](https://github.com/mahach666/NetIntelligentChat) runs the same
`cases.json` with the code of the chat window: the built-in agent, the extension client, "Add a knowledge base"
(`KnowledgeBaseSetup`) and the chat's own system prompt, so it shows whether the chat's wording makes a model open the
library before it acts. Its transcripts have the schema below, so `report` puts them in the same table (the driver is
`nic`). Conditions: `baseline` runs without the library, any other name runs with it (index the library first, with
`--modes file` for `rag-modes`).

```bash
export EZRAG_KEY=...  MODEL_KEY=...
dotnet run --project tools/KnowledgeLive -f net8.0 -- --cases tests/behavior/cases.json \
    --base-url https://api.provider/v1 --model <model> --api-key-env MODEL_KEY \
    --ezrag http://localhost:8765 --conditions baseline,rag-ref --out runs/chat
python scripts/behavior_eval.py report runs/chat
```

**A CLI, or any harness with its own agent** (OpenCode, Codex, ...) uses the same cases:

1. `cases.json` has the system prompt, the tool definitions, the cases (`prompt`, `expect`) and the files.
2. `python scripts/behavior_eval.py actions-server` serves the action tools as an MCP server; the address
   `http://127.0.0.1:8799/r/<run id>/mcp` records the calls of one run in `actions-log/<run id>.jsonl`.
3. The harness writes one JSON file per run, `<case>__<condition>__<n>.json`, with `case`, `condition`, `model`, `driver`,
   `final` (the last message) and `actions` (`[{"tool": ..., "args": {...}}]`); `calls` (the library calls, each with
   `server: "ezrag"`, `tool`, `args`, `result`, `images`) is optional and only needed for the "why it failed" column.
   `report` scores them with the same checks.

## The checks

`scripts/behavior/scoring.py`: `act(tool, arg=regex)`, `no_act(...)`, `txt(regex, where)` and `no_txt`. Each case also
holds `solution` and `default` (what a model that read the library does, and what one without it does).
`scripts/behavior_selftest.py` (run by CI) verifies for every case that the checks accept the first and reject the second,
so a check that is too loose or too strict is found without a model.

## Regenerating the documents

The documents are generated by `tools/make_behavior_corpus.py` from `cases.py` and are checked in (the Office, PDF and
LibreOffice outputs carry timestamps, so a re-run changes bytes). Needs the packages of `tools/requirements.txt`,
LibreOffice (`.doc .xls .ppt .odt .rtf`) and, for the one DWG, the .NET SDK:

```bash
python tools/make_behavior_corpus.py --dwg-tool "dotnet run --project tools/DwgTool --"
```

### The ready Pilot reports (`reports` cases)

The 18 report files are kept as they are in `static/reports` (the generator copies them to `corpus/reports`, format `copy`);
all of them are in the library, three are the subject of a case, the rest are what the model must pick from. Besides the
model cases, `scripts/reports_retrieval.py` measures only the library: it indexes the reports of `static/reports`, asks the
23 questions of `reports_questions.json` and prints, for each, the rank of the right report, then hit@1, hit@3 and MRR. It
works against any version of the server, so run it on two builds to see what a change to the report reader did:

```bash
python scripts/reports_retrieval.py http://127.0.0.1:8765 <access key>
```

## Limits

* The facts are English except three Russian documents (a DOCX, a cp1251 CSV, a scanned PDF); test data is not translated.
* The scans are clean, slightly rotated and noisy, not hard handwriting; the photos are sharp wall charts. They test the
  path, not the limit of OCR (see `tests/corpus` for harder pages).
* `K20` (the order is only in arrows), `K24` (a table picture inside a PDF that also has text) and `K25` (a screenshot in a DOCX)
  need a vision model, either at index time (the description) or in the chat model through `get_image`.
