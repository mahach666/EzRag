# Third real run (reports and fixed cases): deepseek-v4.1-flash, 14 December 2026

A short pass over the nine cases that the second run showed to be weak or faulty: R01-R07 (ready Pilot reports) and the fixed K01
and K05, in three conditions, one run per cell. 27 runs, 112 model requests (991 k prompt and 56 k completion tokens), no errors,
about 7 minutes. Same model, harness (NetIntelligentChat 62d8629) and Docling 0.2.0 image as the second run; the EzRag server is
`main` at 613c1ef, which already gives the model the **XML skeleton** of a report template (see the second run).

## Result of the checks of the cases

| Kind | cases | baseline | `rag-ref` | `rag-modes` |
| --- | ---: | ---: | ---: | ---: |
| knowledge (K01, K05) | 2 | 0 | 2 | 2 |
| reports (R01-R07) | 7 | 0 | 7 | 7 |

Requests: baseline 25, `rag-ref` 49 (6.7 library calls per run), `rag-modes` 38 (4.2). Every run that read a ready template with
`read_file` got the skeleton in the answer. R03 now passes because the prompt names the engine; R06 and R07 pass the stricter
checks of the second run (script in `ScriptsSource` / `ScriptText`, handler in `Scripts`, `StartReportEvent` on `Report`).

## The files the model wrote, opened with the real libraries

The checks of the cases only read text, so the four new templates (R06 and R07, `rag-ref` and `rag-modes`) were also loaded with
the DevExpress 20.1.8 and FastReport 2026.1.2 libraries of a Pilot installation and their scripts compiled (no data was loaded, no
report was built, and Pilot itself did not open them). The ready reports of the library pass the same check; the same files with one
undefined name in the script fail to compile.

| File | Opens | Script compiles | What is wrong |
| --- | --- | --- | --- |
| R06 `rag-modes` `.repx` | yes | yes | nothing found |
| R06 `rag-ref` `.repx` | by `LoadLayoutFromXml`, not by `XtraReport.FromFile` | yes | no `<?xml ...?>` declaration; names `OnAfterPrint` which the script does not have |
| R07 `rag-ref` `.frx` | no ("Unknown file format") | yes, once opened | the script is in a CDATA section |
| R07 `rag-modes` `.frx` | no | yes, once opened | the same |

With only the CDATA section replaced by escaped text both `.frx` open, the data band is bound to `Objects`, `StartReportEvent` is
there and the script compiles. In the second run none of the four files opened (one loaded as an empty report with no bands).

## What the run shows

1. **The skeleton works**: the files now have the structure of the ready reports (`ScriptsSource` on the root, `Scripts` with the
   handler, bands as `Item` elements with `ControlType`, `ScriptText`, `StartReportEvent`, a dictionary with the data source and a
   data band). One of four opens as saved, the other three are one small fix away.
2. **Two habits of the model were still left.** It left out the XML declaration (the skeleton did not show it) and wrapped the
   script of a `.frx` in CDATA (the skeleton said only "the C# script ... shown decoded as code"; the ready `.frx` keep the script as
   escaped text). The ready templates were the model's only example, and the model copied what the skeleton showed, not what
   the file really has.
3. **A check that only reads text lets bad files through.** R07 passed twice for files FastReport refuses.

## Changes after this run

| What | Change |
| --- | --- |
| Skeleton | starts with `<?xml version="1.0" encoding="utf-8"?>`; the `.frx` script placeholder and the outline say "XML-escaped text, not a CDATA section" |
| R06 | the saved file must start with the XML declaration |
| R07 | the saved file must not contain a CDATA section |

Not measured: the report built on real data, the way Pilot opens a `.repx` (`XtraReport.FromFile` or `LoadLayoutFromXml`), repeats,
other models, the 204 production reports of a real database.
