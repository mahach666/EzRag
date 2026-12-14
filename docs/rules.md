# Rules and reference documents

Every file has a mode:

- **Reference** (the default). The file is found by search; a model reads it when a question needs it.
- **Rule (always)**. The text of the file goes to the model at the start of every session, without a search. Use it for what
  must hold for every action and every answer, not only for questions about documents: a style guide, naming rules, the answer
  language, "never use yellow remarks". It works like the instructions of a project, a `CLAUDE.md` file or an always-on rule
  of an editor.

A rule file also stays in the search index, so it can still be found and cited.

## Setting the mode

- **Files** tab: the *Mode* column has a switch for every file, and *Mode of selected* changes several at once. Tick
  *Upload as rules* before dropping files to add them as rules.
- REST: `POST /api/files/mode` with `{"ids": [1, 2], "mode": "rule"}` (or `"reference"`), the upload field `mode` on
  `POST /api/files`, and the `mode` of every file in `GET /api/files`. A new version of a file with the same name keeps its mode.

## How a model receives the rules

1. **Server instructions.** When at least one rule file exists, the instructions the server sends on connect say that the
   library has standing rules and that the model must call `get_rules` first. The rules themselves are not copied into the
   instructions, because some clients cut long ones.
2. **The `get_rules` tool.** It returns the rules as one text: a short preamble (binding, valid for every action and answer,
   before anything found by search), then `## <file name>` and the text of each rule file in name order. Number the names
   (`01-style.md`, `02-answers.md`) to control the order. Without rule files the text is exactly `No rules are set.`
3. **The resource `ezrag://rules`** has the same text, for clients that let a person attach a resource to a conversation.
4. **REST `GET /api/rules`** for clients that build their own system prompt: `text` (the same text), `version` (the first
   8 hex digits of its SHA-256, changes when the text changes), `count`, `truncated`, `chars`, `not_shown`, `not_indexed`.

The usage notes in the instructions also say that the library is the primary source (it wins over the model's own knowledge
when they disagree) and that a rule applies to every action and answer.

Some MCP clients ignore server instructions. The description of `get_rules` asks for the call too, and a client that must be
sure can fetch `/api/rules` and put the text into its system prompt itself.

## Limits

- The text is limited to 20,000 characters by default (`max_chars`, 1,000 to 200,000, on the tool and on the REST call).
  Whole files only: a file that does not fit is left out and named on the last line (`1 more rule file not shown: …; use
  search/read_file`). Smaller files after it are still included. The **Files** tab warns when a rule file does not fit.
- Only indexed files count. A rule file that is not indexed yet is not delivered, and the page says so.
- Keep rules short and concrete; one topic per file. Long reference material belongs in reference documents.
