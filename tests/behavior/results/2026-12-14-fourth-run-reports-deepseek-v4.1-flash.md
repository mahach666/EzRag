# Fourth real run (writing new reports, three repeats): deepseek-v4.1-flash, 14 December 2026

The two cases that ask for a new report, R06 (`.repx`) and R07 (`.frx`), with the XML skeleton as it is now (it starts with the XML
declaration and says that a `.frx` script is escaped text, not a CDATA section), `rag-ref` and `rag-modes` three repeats each,
`baseline` once. 14 runs, 83 model requests (1.18 M prompt and 110 k completion tokens), no errors, about 10 minutes. Same model,
harness (NetIntelligentChat 62d8629) and Docling 0.2.0 image as before; the EzRag server is `main` at 4382908.

## Result

| | baseline | `rag-ref` | `rag-modes` |
| --- | ---: | ---: | ---: |
| checks of the cases (R06, R07) | 0 of 2 | 6 of 6 | 6 of 6 |
| saved files that **open** in FastReport / DevExpress | 1 of 2 | 6 of 6 | 6 of 6 |
| saved files whose script **compiles** | 1 of 2 | 5 of 6 | 6 of 6 |
| saved files that work as a template (opens, compiles, the data handler or start method exists, the script fills the data source) | 0 of 2 | 5 of 6 | 6 of 6 |

Requests per run: baseline 3, `rag-ref` 7.3 (8.5 library calls), `rag-modes` 5.5 (6.2 library calls). In the third run (one repeat)
1 of 4 files opened as saved; now 12 of 12 open. The checks of the cases only read text; the files were also loaded with the
DevExpress 20.1.8 and FastReport 2026.1.2 libraries of a Pilot installation (`XtraReport.FromFile` and `LoadLayoutFromXml` for a
`.repx`, `Report.Load` and `Compile` for a `.frx`; scripts compiled, no data loaded, no script run). The ready reports of the library
pass the same check, copies with an undefined name in the script fail it.

## What was found in the files

* **No CDATA in any of the 6 `.frx`, the XML declaration in all 12**, the script in `ScriptsSource` / `ScriptText`, the handler in
  `Scripts`, `StartReportEvent` on `Report` with a method that exists, a data band bound to the data source that the script registers.
* **One script does not compile** (R06 `rag-ref`, repeat 1): `ObjectFields` is not defined, the file has no
  `using Ascon.Pilot.ClientCore.Search;` which the other five have. A slip of the model. The check of the case passed this file.
* One `.frx` (R07 `rag-modes`, repeat 0) first saved a script that called `IReportProgressListener.EndStage`, which does not exist;
  the second save of the same run compiles.
* One `.repx` (R06 `rag-modes`, repeat 0) names `OnAfterPrint="PilotReport_AfterPrint"` for a method its script does not have. The
  ready report "Отчет о чатах по проекту" has exactly this, so the model copied it from the source; both libraries accept it.
* Without the library: the `.repx` is an invented DevExpress 23.1 layout with an SQL data source (it loads as an empty report); the
  `.frx` opens but has no `StartReportEvent`, an empty script and a data band bound to a table nothing fills.

Not checked: building the report on real data, how Pilot itself opens a `.repx`, other models, the 204 production reports of a real
database. A check that compiles the script would catch the missing `using`; it is not part of the CI (it needs the libraries of Pilot).
