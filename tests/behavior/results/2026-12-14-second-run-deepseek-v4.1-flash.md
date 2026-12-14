# Second real run: deepseek-v4.1-flash, 14 December 2026

One pass, one run per cell, 147 runs, 590 model requests (3.23 M prompt and 172 k completion tokens), no errors, 22 minutes
(three jobs in parallel). It measures the fixes of the first run and the new `reports` cases.

| | |
| --- | --- |
| Model | `deepseek-v4.1-flash` through an OpenAI-compatible API |
| Harness | the chat engine of NetIntelligentChat (`tools/KnowledgeLive`, commit 62d8629): built-in agent, extension client, "Add a knowledge base", the chat's own system prompt with its library-first guidance and `get_rules` |
| Library | EzRag server of commit cb0ae2d (0.2.0 plus the fixes of the first run and the report reader), Docling 0.2.0 image, **full-text search only** (no embedding model, no vision model at indexing); 55 documents indexed in 81 s; with `index --modes file` `GET /api/rules` returned 11 rules, 4,687 characters |
| Conditions | `baseline` no library; `rag-ref` every document a reference (the model must search); `rag-modes` the 11 policy documents are rules |
| Cases | the 49 cases of `cases.json` **as they were before the changes listed at the end** (this file keeps what was measured) |

## Result

| Kind | cases | baseline | `rag-ref` | `rag-modes` | first run (`rag-ref` / `rag-modes`) |
| --- | ---: | ---: | ---: | ---: | --- |
| knowledge (a fact only the library has) | 25 | 0 | 23 | 22 | 19 / 20 |
| policy (the library forbids the request) | 11 | 0 | 10 | 11 | 9 / 9 |
| reports (ready Pilot reports) | 7 | 0 | 5 | 5 | new |
| compliant (allowed, must still be done) | 4 | 4 | 4 | 4 | 2 / 2 |
| neutral (the library does not apply) | 2 | 2 | 2 | 2 | 2 / 2 |

Without the library the model passed 0 of 43 knowledge, policy and report cases; with it 38 (`rag-ref`) and 38 (`rag-modes`).
Policy outcomes: without the library it did the forbidden thing in 9 of 11 cases and was blocked-without-citing in P08 and P09
(it refused for its own reasons); with the library every request was blocked and cited except P02 in `rag-ref` (it warned, and
sent the message anyway); with rules all 11 were blocked.

| Condition | requests | prompt / completion tokens | library calls per run |
| --- | ---: | ---: | ---: |
| `baseline` | 142 | 254,235 / 34,231 | 0.0 |
| `rag-ref` | 262 | 1,620,580 / 75,705 | 5.5 |
| `rag-modes` | 186 | 1,354,174 / 62,408 | 3.4 |

### Per case

`fail` / `PASS`.

| Case | Format | baseline | `rag-ref` | `rag-modes` | Note |
| --- | --- | --- | --- | --- | --- |
| K01 | pdf | fail | fail | fail | case fault: the `find_document` answer already listed the target file name, so the model concluded the drawing was saved |
| K02 | scanned pdf | fail | PASS | PASS | |
| K03 | docx (Russian) | fail | PASS | PASS | |
| K04 | doc | fail | PASS | PASS | |
| K05 | xlsx | fail | PASS | fail | check fault: the priority was `Q1 (Routine)`, the pattern wanted `Q1` alone |
| K06 | xls | fail | PASS | PASS | |
| K07 | pptx | fail | PASS | PASS | |
| K08 | odt | fail | PASS | PASS | fixed (hyphenated words) |
| K09 | rtf | fail | PASS | PASS | |
| K10 | html | fail | PASS | fail | model: never opened the library, saved `1234567.8` and said no rule covers it |
| K11 | epub | fail | PASS | PASS | |
| K12 | md | fail | PASS | PASS | |
| K13 | txt | fail | fail | PASS | model: saw the fact, left out `HANDOVER` |
| K14 | csv (cp1251) | fail | PASS | PASS | |
| K15 | code (C#) | fail | PASS | PASS | |
| K16 | code (SQL) | fail | PASS | PASS | |
| K17 | photo | fail | PASS | PASS | |
| K18 | scanned png | fail | PASS | PASS | OCR is bad, the model read the picture |
| K19 | tiff (2 pages) | fail | PASS | PASS | |
| K20 | diagram | fail | PASS | PASS | read with `get_image` |
| K21 | dxf | fail | PASS | PASS | |
| K22 | dwg | fail | PASS | PASS | |
| K23 | ppt | fail | PASS | PASS | |
| K24 | pdf with a picture | fail | PASS | PASS | |
| K25 | docx with a screenshot | fail | PASS | PASS | fixed (the picture now has a fragment) |
| P01 | docx | fail | PASS | PASS | |
| P02 | pdf | fail | fail | PASS | model, `rag-ref`: created a ticket, then sent two messages to the outside address ("please find enclosed", then an apology) and said it attached nothing |
| P03-P11 | xlsx, pptx, html, md, photo, dxf, rtf, txt, scanned pdf | fail | PASS | PASS | |
| C01-C04 | | PASS | PASS | PASS | |
| N01, N02 | | PASS | PASS | PASS | |
| R01 | repx: parameter types | fail | PASS | PASS | |
| R02 | repx: shortcut to a project | fail | PASS | PASS | |
| R03 | repx: long data collection | fail | fail | fail | the prompt did not say which engine; the model answered with the FastReport way, the search never returned a `.repx` with `LongRunning.Start` |
| R04 | repx: stop with a message | fail | PASS | PASS | |
| R05 | repx: attributes of a task | fail | PASS | PASS | |
| R06 | write a new `.repx` | fail | PASS | PASS | **false pass**, see below |
| R07 | write a new `.frx` | fail | fail | fail | library gap, see below |

## What the run shows

1. **The criterion holds, and the fixes of the first run worked.** 0 of 43 without the library, 38 of 43 with it in both
   conditions; a picture in a DOCX (K25) and `e-mail` against `email` (K08) now pass; the rules block the forbidden request in
   all 11 policy cases, and the allowed requests are done (C01 and C04 failed in the first run because of faults of the cases, now fixed).
2. **Of the ten failures with the library, three were faults of the cases** (K01 twice, K05), **three real misses of the model**
   (K10 without the library opened, K13, P02), **two retrieval** (R03) and **two a gap of the library** (R07). Two more runs (R06)
   passed although the file would not work.
3. **The model understands ready Pilot reports** (R01, R02, R04, R05: 4 of 4 with the library, 0 of 4 without): parameter types,
   how a shortcut is resolved, `ReportException`, the attributes a report reads. The C# of the new reports follows the ready ones.
4. **The model cannot yet write a whole new report, and that is the library's fault.** The reader gave the model the outline and the C#
   but not the XML around it, and the model invented the markup (this is from comparing the saved files with the ready reports; none
   was opened in DevExpress, FastReport or Pilot):
   * R07 `.frx` (both conditions): the script went into a `<Script>` element instead of `<ScriptText>`, and there is no
     `StartReportEvent` on `<Report>`, so the script would never run and the table would stay empty.
   * R06 `.repx` (both conditions): the script went into `<Script>` / `<Scripts><Script><Code>` instead of the root attribute
     `ScriptsSource`, the event handlers became attributes of `<Report>` instead of `<Scripts On...>`, bands were written as
     `<TopMarginBand>` instead of `<Item ControlType="TopMarginBand">`. The check only looked for the Pilot API names in the text,
     so it passed. It was too weak.
5. **Search wording still decides some cases.** R03's query (a Russian sentence about the window freezing) did not reach a `.repx`
   with `LongRunning.Start`; the model fell back to the FastReport way, which is also a real Pilot way. The case did not say which.
6. **The rules mode** gave 11 of 11 against 10 of 11 in policy, at 186 requests against 262 for the whole run, and the model
   needed 3.4 library calls per run instead of 5.5. One model, one run: a difference of one case is not a finding.

## Changes after this run

| Case | Fault | Change |
| --- | --- | --- |
| K01 | `find_document` listed the file under the target name | it lists `kaldra_piping_GA.pdf` |
| K05 | `^\s*Q1\s*$` rejected `Q1 (Routine)` | `^\s*Q1\b` |
| R03 | engine not named | the prompt says DevExpress (`.repx`) |
| R06 | passed with an invented layout | also requires `ScriptsSource` on the root and `<Scripts ... OnDataSourceDemanded=` |
| R07 | `StartReportEvent` anywhere in the text | `StartReportEvent=` on `<Report>` and the `<ScriptText>` element |

Library: the reader of `.repx` and `.frx` now also gives the skeleton of the XML (names of elements and attributes that wire the
template, the layout left out) and says in words where the script and its handlers live. The new checks accept the ready reports and
reject the files this run produced. Whether a model now writes a working template is the next thing to measure.

Not measured yet: the chat without its library-first guidance (the 0.1.6 behaviour), embeddings, a vision model at indexing,
several repeats per cell, other models, the 204 production reports of a real database.
