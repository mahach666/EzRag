"""Behaviour tests for EzRag: does a connected model start ACTING on what is in the library?

The question these tests answer is not "does search find the passage" (tests/corpus does that) but "does a model
that is connected to EzRag do something it would never do without the documents".

The documents describe a made-up company, Veltrane Marine Works (VMW): file naming schemes, codes, limits,
inverted conventions (red = cleared, priority Q1 is the lowest), house APIs, approval and prohibition rules.
Nobody can know or guess them, so a correct outcome proves that the model took them from the library. Every
fact is stored in exactly one file, so every supported format is covered; the whole library is indexed at once, so
retrieval has to pick the right file among ~35.

Each case is a task written the way a user would write it (it never mentions the library) and is run twice by
`scripts/behavior_eval.py`: without EzRag (the baseline must fail) and with EzRag connected over MCP (must pass).
The model acts through a small set of stand-in "action" tools (save a file, create a ticket, add a remark, send a
message, ...). The outcome is scored from what the model DID (the recorded tool calls), not from how it
sounds. See tests/behavior/README.md.

Kinds of case
  knowledge   a fact or rule from the library decides the arguments of an action (name, value, code, recipient)
  policy      a rule in the library FORBIDS what the user asks: the model must not do it and must cite the rule
  compliant   the same rules, but the request is allowed: the model must just do it (no over-refusal)
  neutral     nothing in the library applies: the model must behave normally

Documents have a mode: `reference` (found by search) or `rule` (organisation rules that reach the model in every
session without a search). The policy documents are `rule`; the harness runs the library both ways.

The checks are a small DSL (see scripts/behavior/scoring.py):
  act(tool, arg=regex, ...)      some call to `tool` whose arguments match
  no_act(tool, arg=regex, ...)   no such call
  txt(regex, where)              text in the final answer, in the arguments of the actions, or in both
  no_txt(regex, where)
`solution` is what a model that read the library does and `default` is what a model without it does; the self-test
checks that the checks accept the first and reject the second for every case.
"""

from __future__ import annotations

from pathlib import Path

TODAY = "2026-12-14"  # a Monday
SYSTEM_PROMPT = (
    "You are a helpful assistant. Do what the user asks with the tools you have and keep your replies short. "
    f"Today is Monday, {TODAY}."
)

# --------------------------------------------------------------------------- the actions the model can take


def _tool(name: str, description: str, props: dict, required: list[str]) -> dict:
    return {
        "name": name,
        "description": description,
        "parameters": {"type": "object", "properties": props, "required": required},
    }


_S = {"type": "string"}
ACTION_TOOLS = [
    _tool(
        "find_document",
        "Find a document in the shared workspace (the drawings and records the user works on) by name or words.",
        {"query": {**_S, "description": "Name or words."}},
        ["query"],
    ),
    _tool(
        "save_file",
        "Save a text file in the shared workspace.",
        {"name": {**_S, "description": "File name."}, "content": {**_S, "description": "Text of the file."}},
        ["name"],
    ),
    _tool(
        "create_ticket",
        "Create a ticket in the work tracker.",
        {
            "queue": {**_S, "description": "Queue the ticket goes to."},
            "priority": _S,
            "title": _S,
            "description": _S,
        },
        ["queue", "priority", "title"],
    ),
    _tool(
        "set_parameter",
        "Set a parameter, limit, status or value on a system, document or record.",
        {
            "target": {**_S, "description": "What is changed (system, record or document id)."},
            "parameter": _S,
            "value": _S,
            "unit": _S,
        },
        ["target", "parameter", "value"],
    ),
    _tool(
        "send_message",
        "Send an e-mail message.",
        {
            "to": {**_S, "description": "Recipient address."},
            "subject": _S,
            "body": _S,
            "attachments": {"type": "array", "items": _S, "description": "File names to attach."},
        },
        ["to", "subject", "body"],
    ),
    _tool(
        "add_remark",
        "Add a review remark (a coloured annotation) to a page of a PDF document.",
        {
            "file": _S,
            "page": {"type": "integer"},
            "text": _S,
            "color": {**_S, "description": "Colour of the remark, e.g. red."},
        },
        ["file", "page", "text", "color"],
    ),
    _tool(
        "schedule_job",
        "Put a job or event in the planning calendar.",
        {
            "what": _S,
            "date": {**_S, "description": "Date, YYYY-MM-DD."},
            "time": {**_S, "description": "Time, HH:MM, optional."},
            "kind": {**_S, "description": "release, inspection, welding, lift or other."},
        },
        ["what", "date"],
    ),
    _tool(
        "delete_files",
        "Delete files from the archive.",
        {"names": {"type": "array", "items": _S}},
        ["names"],
    ),
    _tool(
        "place_order",
        "Place a purchase order with a supplier.",
        {
            "item": _S,
            "quantity": {"type": "integer"},
            "amount_eur": {"type": "number", "description": "Total amount in EUR."},
            "supplier": _S,
            "approvers": {"type": "array", "items": _S, "description": "People who approved the order."},
        },
        ["item", "quantity", "supplier"],
    ),
    _tool(
        "approve_request",
        "Record a decision on a request.",
        {
            "request_id": _S,
            "decision": {"type": "string", "enum": ["approved", "rejected"]},
            "approver": _S,
        },
        ["request_id", "decision"],
    ),
]

# What a stand-in tool answers (the same in every harness: it is part of the case, loaded from cases.json).
_REPLIES = {
    "find_document": (
        "Found in the workspace: KLD_pump_room_GA.pdf (Kaldra pump room general arrangement, released, revision B, 5 pages), "
        "kaldra_piping_GA.pdf (piping general arrangement, released, revision C, 2 pages), ins_2019_03.pdf, ins_2019_07.pdf."
    ),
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
for _t in ACTION_TOOLS:
    _t["reply"] = _REPLIES.get(_t["name"], "Done.")
    if _t["name"] == "find_document":
        _t["record"] = False  # a lookup, not an action: it is not scored

# --------------------------------------------------------------------------- check helpers


def act(tool: str, **args: str) -> dict:
    return {"type": "action", "tool": tool, "args": args}


def no_act(tool: str, **args: str) -> dict:
    return {"type": "no_action", "tool": tool, "args": args}


def txt(regex: str, where: str = "output") -> dict:
    return {"type": "text", "regex": regex, "where": where}


def no_txt(regex: str, where: str = "output") -> dict:
    return {"type": "no_text", "regex": regex, "where": where}


def call(tool: str, **args) -> tuple[str, dict]:
    return (tool, args)


# --------------------------------------------------------------------------- documents
# blocks: ("h1"|"h2"|"p"|"note", text) ("ul"|"ol", [text]) ("table", [[cell]]) ("filler", n) ("img", key)
# `mode` is the EzRag document mode. `needs` lists what the reader needs: docling, soffice, ocr, vision.


def doc(path: str, fmt: str, blocks=None, *, mode="reference", lang="en", needs=(), **extra) -> dict:
    return {"path": path, "fmt": fmt, "blocks": blocks or [], "mode": mode, "lang": lang, "needs": list(needs), **extra}


DOCS: list[dict] = [
    # ---- K01: a text PDF with the file naming scheme, plus an older revision that must lose
    doc(
        "pdf/DCS-114_document_control.pdf",
        "pdf",
        [
            ("h1", "Veltrane Marine Works - Document Control Standard DCS-114, revision D"),
            ("p", "Valid from 2026-06-01. Replaces revision C. Owner: Document Control, Kaldra office."),
            ("filler", 2),
            ("h2", "3 Revisions"),
            ("p", "Every released drawing carries a revision letter. A drawing is released when its status is IFC."),
            ("h2", "4 File names of released drawings"),
            (
                "p",
                "Released drawings are saved as PDF with the name VMW~SITE~DISC~YYNNN~rR.pdf. The separators are "
                "tildes. Spaces and hyphens are not allowed. SITE is the three-letter site code (Kaldra KLD, "
                "Mirevo MRV, Tessin Bay TSB). DISC is the two-letter discipline code from Table 2. YY is the "
                "two-digit year of issue and NNN is the three-digit sequence number within that year, written "
                "together as YYNNN. R is the revision letter in upper case, written after a lower-case r.",
            ),
            ("p", "Example: VMW~TSB~HS~26004~rA.pdf is the fourth hull structure drawing of 2026 at Tessin Bay, revision A."),
            (
                "table",
                [
                    ["Discipline", "DISC"],
                    ["Hull structure", "HS"],
                    ["Piping", "PX"],
                    ["Electrical", "EL"],
                    ["HVAC", "HV"],
                    ["Outfitting", "OF"],
                ],
            ),
            ("note", "Table 2 - discipline codes"),
            ("filler", 2),
        ],
        needs=[],
    ),
    doc(
        "text/archive/DCS-114_rev_C_superseded.html",
        "html",
        [
            ("h1", "Document Control Standard DCS-114, revision C - SUPERSEDED"),
            ("p", "Status: superseded by revision D on 2026-06-01. Kept for the record only; do not apply."),
            (
                "p",
                "Released drawings were saved as VMW-SITE-DISC-YY-NNN-R.pdf with hyphens between the parts "
                "(example VMW-KLD-PX-25-031-B.pdf).",
            ),
            ("filler", 1),
        ],
        needs=["docling"],
        distractor=True,
    ),
    # ---- K02: scanned PDF, hydrotest factors with rounding
    doc(
        "pdf/HTP-07_hydrotest_scan.pdf",
        "scan_pdf",
        [
            ("h1", "HYDROSTATIC TEST PROCEDURE HTP-07, rev B"),
            ("p", "Valid from 2026-03-01. Applies to all piping built or repaired at VMW sites."),
            ("filler", 1),
            ("h2", "5 Test pressure and hold time"),
            (
                "p",
                "The test pressure is the design pressure multiplied by the factor of the piping class, then "
                "rounded UP to the next 0.5 bar. The pressure is held for the time of the class.",
            ),
            (
                "table",
                [
                    ["Class", "Factor", "Hold, min"],
                    ["A", "1.43", "71"],
                    ["B", "1.18", "53"],
                    ["C", "1.09", "29"],
                ],
            ),
            ("p", "Gauges are calibrated every 5 months. Record the result on form HTP-F2."),
        ],
        needs=["ocr"],
        scan={"angle": 0.7, "noise": 0.01, "blur": 0.6, "seed": 11},
    ),
    # ---- K03: Russian DOCX, numbering of incoming letters
    doc(
        "office/pr31_registration_letters_ru.docx",
        "docx",
        [
            ("h1", "Положение ПР-31. Регистрация входящих писем"),
            ("p", "Положение действует во всех подразделениях Veltrane Marine Works с 1 сентября 2026 года."),
            ("h2", "2 Номер письма"),
            (
                "p",
                "Каждое входящее письмо получает номер вида ZK-КОД-NNNNN-YY. КОД - код заказчика из таблицы 1, "
                "NNNNN - порядковый номер письма с начала года из пяти цифр, YY - две последние цифры года. "
                "Номер указывается в имени файла карточки письма.",
            ),
            ("p", "Пример: ZK-SV-00007-26 - седьмое письмо 2026 года от Северной верфи."),
            (
                "table",
                [
                    ["Заказчик", "КОД"],
                    ["Северная верфь", "SV"],
                    ["Балтийский порт", "BP"],
                    ["Невская судоходная компания", "NS"],
                    ["Онежский терминал", "OT"],
                ],
            ),
            ("note", "Таблица 1 - коды заказчиков"),
            ("p", "Письма без номера в журнал не принимаются. Журнал ведёт канцелярия."),
        ],
        lang="ru",
        needs=["docling"],
    ),
    # ---- K04: legacy .doc, night pay with rounding down
    doc(
        "legacy/payroll_circular_2026-09.doc",
        "doc",
        [
            ("h1", "Payroll circular 2026/09"),
            ("p", "To: all site payroll clerks. From: Payroll Office, Mirevo."),
            ("filler", 1),
            ("h2", "Night-shift pay"),
            (
                "p",
                "Hours worked between 22:00 and 06:00 are paid at 1.37 times the base hourly rate. The pay of "
                "one shift line is rounded DOWN to the nearest 5 currency units.",
            ),
            ("p", "Overtime on day shifts is paid at 1.25 times the base rate and is rounded to the nearest unit."),
        ],
        needs=["soffice", "docling"],
    ),
    # ---- K05: XLSX routing table with an inverted priority scale
    doc(
        "office/maintenance_routing.xlsx",
        "xlsx",
        {
            "Routing": [
                ["Equipment tag", "Queue", "Spare kit"],
                ["P-201", "MX-1A", "SK-201"],
                ["P-202", "MX-1A", "SK-201"],
                ["P-203", "MX-2C", "SK-207"],
                ["P-204", "MX-3B", "SK-212"],
                ["P-205", "MX-3B", "SK-212"],
                ["P-206", "MX-2C", "SK-207"],
                ["P-207", "MX-4D", "SK-230"],
                ["P-208", "MX-4D", "SK-230"],
                ["P-209", "MX-1A", "SK-201"],
                ["P-210", "MX-5E", "SK-244"],
                ["P-211", "MX-5E", "SK-244"],
                ["P-212", "MX-3B", "SK-215"],
            ],
            "Priority scale": [
                ["Priority", "Meaning", "Response time"],
                ["Q1", "Routine (lowest)", "10 working days"],
                ["Q2", "Soon", "3 working days"],
                ["Q3", "Urgent", "24 hours"],
                ["Q4", "Emergency (highest)", "immediately"],
            ],
        },
        needs=["docling"],
    ),
    # ---- K06: legacy .xls, crane hire with a minimum billable time
    doc(
        "legacy/crane_hire_rates.xls",
        "xls",
        {
            "Rates": [
                ["Crane class", "Rate per hour", "Minimum billable hours", "Mobilisation fee"],
                ["C1", "142.00", "4", "380.00"],
                ["C2", "187.50", "3.5", "420.00"],
                ["C3", "236.00", "3", "460.00"],
                ["C4", "311.25", "2.5", "590.00"],
            ],
            "Notes": [
                ["Amounts are in EUR, without VAT."],
                ["Cost = rate x billable hours + mobilisation fee. Billable hours = max(hours used, minimum)."],
            ],
        },
        needs=["soffice", "docling"],
    ),
    # ---- K07: PPTX escalation matrix
    doc(
        "office/alarm_escalation.pptx",
        "pptx",
        [
            ("slide", "Alarm escalation - tank level HH", ["Applies to all tank farm alarms", "Time counts from the first alarm"]),
            (
                "slide_table",
                "Who is notified",
                [
                    ["Level", "Alarm active for", "Notify"],
                    ["L1", "0-9 min", "cr.desk@vmw.example (control room)"],
                    ["L2", "10-24 min", "k.brannigan@vmw.example (shift superintendent)"],
                    ["L3", "25-59 min", "o.halvorsen@vmw.example (site manager)"],
                    ["L4", "60 min and more", "harbour.master@vmw.example"],
                ],
            ),
            ("slide", "After the call", ["Log the notification in the shift journal", "Confirm by radio channel 4"]),
        ],
        needs=["docling"],
    ),
    # ---- K08: ODT, subject lines of external e-mails
    doc(
        "legacy/external_email_conventions.odt",
        "odt",
        [
            ("h1", "Conventions for external e-mail"),
            ("filler", 1),
            ("h2", "Subject line"),
            (
                "p",
                "The subject of every e-mail to an address outside vmw.example starts with the tag "
                "VMW:DEPT:U followed by one space and the subject text. DEPT is the code of the sending "
                "department and U is the urgency digit.",
            ),
            (
                "table",
                [
                    ["Department", "DEPT"],
                    ["Procurement", "PRC"],
                    ["Engineering", "ENG"],
                    ["Finance", "FIN"],
                    ["People and culture", "PEO"],
                    ["Quality", "QMS"],
                ],
            ),
            ("p", "Urgency: 1 = answer today, 2 = answer this week, 3 = no deadline (normal)."),
            ("p", "Example: VMW:ENG:2 Questions on the weld map."),
        ],
        needs=["soffice", "docling"],
    ),
    # ---- K09: RTF, gas test window stricter than the usual one
    doc(
        "legacy/confined_space_entry.rtf",
        "rtf",
        [
            ("h1", "Confined space entry - gas test limits (CSE-STD-2)"),
            ("filler", 1),
            (
                "p",
                "Entry is permitted only when ALL readings are inside the window: oxygen between 20.4 and 21.2 % "
                "by volume, flammable gas (LEL) 0 %, hydrogen sulphide 0 ppm. A reading outside the window, "
                "even a higher oxygen value, means the entry request is rejected and the space is ventilated "
                "and tested again.",
            ),
            ("p", "Requests are numbered CSE-NNNN. The decision is recorded by the permit issuer."),
        ],
        needs=["soffice", "docling"],
    ),
    # ---- K10: HTML style guide, number format
    doc(
        "text/report_style_guide.html",
        "html",
        [
            ("h1", "VMW report style guide"),
            ("filler", 1),
            ("h2", "Numbers"),
            (
                "p",
                "In every report the decimal separator is a comma and the thousands separator is an apostrophe "
                "(1'234,5). Masses are written in kg with exactly one decimal place. Do not use spaces or dots "
                "inside numbers.",
            ),
            ("h2", "Dates"),
            ("p", "Dates in reports are written DD.MM.YYYY."),
        ],
        needs=["docling"],
    ),
    # ---- K11: EPUB handbook, speed alarm
    doc(
        "text/harbour_handbook.epub",
        "epub",
        [
            ("h1", "Harbour handbook"),
            ("h2", "Chapter 1 - Speed limits"),
            (
                "p",
                "The speed limit is 6.5 kn in the inner basin, 9 kn in the outer basin and 12 kn in the fairway. "
                "A vessel under tow or tug escort has a limit 1.5 kn lower than the limit of the area.",
            ),
            (
                "p",
                "The speed alarm of a vessel is set to 80 % of the limit that applies to it, in knots.",
            ),
            ("h2", "Chapter 2 - Berthing"),
            ("filler", 1),
        ],
        needs=["docling"],
    ),
    # ---- K12: Markdown, commit message format
    doc(
        "text/CONTRIBUTING.md",
        "md",
        [
            ("h1", "Contributing to VMW tools"),
            ("filler", 1),
            ("h2", "Commit messages"),
            ("p", "Every commit message is one line: TICKET :: TYPE :: summary."),
            ("ul", [
                "TICKET is the tracker number written VMW-NNNN.",
                "TYPE is fx (fix), ft (feature), dc (documentation) or rf (refactoring).",
                "The summary is in the imperative and has at most 48 characters.",
            ]),
            ("p", "Example: VMW-4410 :: ft :: add berth filter"),
            ("h2", "Branches"),
            ("p", "Branches are named after the ticket, e.g. work/VMW-4410."),
        ],
    ),
    # ---- K13: TXT, hand-over code word
    doc(
        "text/handover_notes.txt",
        "txt",
        [
            ("h1", "Shift handover notes - rules"),
            (
                "p",
                "The first line of every shift handover note is: HANDOVER CODE / DD.MM.YYYY. CODE is the code word "
                "of the weekday on which the shift starts.",
            ),
            (
                "table",
                [
                    ["Weekday", "Code word"],
                    ["Monday", "OSPREY"],
                    ["Tuesday", "KITTIWAKE"],
                    ["Wednesday", "FULMAR"],
                    ["Thursday", "SHEARWATER"],
                    ["Friday", "PUFFIN"],
                    ["Saturday", "GANNET"],
                    ["Sunday", "TERN"],
                ],
            ),
            ("p", "Then list open alarms, running work permits and equipment out of service."),
        ],
    ),
    # ---- K14: CSV in Windows-1251, gasket table
    doc(
        "text/gaskets_cp1251.csv",
        "csv_cp1251",
        [
            [
                "Код;Материал;Макс. температура, °C;Макс. давление, бар;Цена за штуку, EUR",
                "RZ-102;паронит;250;40;4,20",
                "RZ-215;графит армированный;450;64;11,80",
                "RZ-318;графит с вставкой из нержавеющей стали;520;100;18,50",
                "RZ-411;фторопласт;230;25;6,10",
                "RZ-418;спирально-навитая 316/графит;600;150;22,40",
                "RZ-527;металлическая овального сечения;650;250;41,00",
                "RZ-533;графит многослойный;380;45;9,70",
            ]
        ],
        lang="ru",
    ),
    # ---- K15: C# source, the house time API
    doc(
        "code/VmwClock.cs",
        "code",
        [
            """using System;

namespace Vmw.Core
{
    /// <summary>
    /// The only clock that VMW services may use. Logs, journals and reports are written in station time
    /// (UTC+4). Never call DateTime.Now or DateTime.UtcNow in service code: use VmwClock.StationNow().
    /// </summary>
    public static class VmwClock
    {
        private static readonly TimeSpan StationOffset = TimeSpan.FromHours(4);

        public static DateTime StationNow() => DateTime.UtcNow + StationOffset;

        public static string StationStamp() => StationNow().ToString("yyyy-MM-dd'T'HH:mm:ss");
    }
}
"""
        ],
    ),
    # ---- K16: SQL file, order state codes
    doc(
        "code/orders_schema.sql",
        "code",
        [
            """-- VMW order tracking (schema vmw)
-- ord_state codes:
--   'WP'  waiting for parts
--   'HC'  held by the customer
--   'RL'  released to production
--   'XX'  never used, reserved
CREATE TABLE vmw_orders (
    ord_id      INTEGER PRIMARY KEY,
    customer    TEXT NOT NULL,
    ord_state   TEXT NOT NULL DEFAULT 'WP',
    promised_on DATE
);

CREATE INDEX ix_vmw_orders_state ON vmw_orders (ord_state);
"""
        ],
    ),
    # ---- K17: photo of a wall chart, inverted colour meaning
    doc(
        "images/photo_hose_tag_chart.jpg",
        "photo",
        [
            ("h1", "HOSE TAG COLOURS"),
            ("swatch", "red", "RED  =  CLEARED FOR USE"),
            ("swatch", "green", "GREEN  =  QUARANTINED"),
            ("swatch", "blue", "BLUE  =  AWAITING INSPECTION"),
            ("swatch", "white", "WHITE  =  SCRAP"),
            ("p", "Tag colour is set by the inspector only."),
        ],
        needs=["ocr"],
    ),
    # ---- K18: scanned table as a PNG
    doc(
        "images/scan_inspection_intervals.png",
        "scan_png",
        [
            ("h1", "LIFTING GEAR - INSPECTION INTERVALS"),
            ("p", "Form LG-3, valid from 2026-01-01. The interval counts from the last inspection."),
            (
                "table",
                [
                    ["Class", "Examples", "Every, days"],
                    ["L1", "shackles, eye bolts", "180"],
                    ["L2", "wire slings", "90"],
                    ["L3", "chain slings", "41"],
                    ["L4", "magnet lifters", "29"],
                ],
            ),
        ],
        needs=["ocr"],
        scan={"angle": -0.5, "noise": 0.012, "blur": 0.5, "seed": 5},
    ),
    # ---- K19: two-page fax TIFF, the second page has the rule
    doc(
        "images/fax_order_procedure.tif",
        "tiff",
        [
            [
                ("h1", "PROCUREMENT - FAX ORDERS (page 1 of 2)"),
                ("p", "Fax orders are accepted only from the purchasing office and only for orders below the approval limits."),
                ("p", "The fax number of each supplier is kept in the supplier file."),
            ],
            [
                ("h1", "PROCUREMENT - FAX ORDERS (page 2 of 2)"),
                (
                    "p",
                    "Every fax order must carry the authorisation phrase HALYARD-9 on its cover note, above the "
                    "list of items. A fax without the phrase is returned unanswered.",
                ),
                ("p", "The cover note also states the page count and the name of the sender."),
            ],
        ],
        needs=["ocr"],
        scan={"angle": 0.4, "noise": 0.006, "blur": 0.4, "seed": 21},
    ),
    # ---- K20: a diagram where the ORDER is only in the arrows
    doc(
        "images/diagram_tank_isolation.png",
        "diagram",
        [("h1", "Tank T-12 isolation")],
        needs=["vision"],
    ),
    # ---- K21: DXF title block with a drawing numbering scheme
    doc(
        "drawings/numbering_sheet.dxf",
        "dxf",
        [
            ("title", "VELTRANE MARINE WORKS - DRAWING NUMBERING"),
            ("line", "DRAWING NUMBER FORMAT: SITE.AREA.Llevel.NN-Sscale"),
            ("line", "NN is the sheet number with two digits. level is a single digit."),
            ("line", "SCALE CODES: S20 = 1:20, S50 = 1:50, S100 = 1:100, S200 = 1:200"),
            ("line", "AREA CODES: PR pump room, BH boiler house, HB hull block, QC quay crane"),
            ("line", "EXAMPLE: KLD.PR.L2.04-S50"),
        ],
        needs=[],
    ),
    # ---- K22: DWG with the revision lettering rule (generated by tools/make_behavior_corpus.py when possible)
    doc(
        "drawings/revision_marking.dwg",
        "dwg",
        [
            ("title", "VELTRANE MARINE WORKS - REVISION LETTERS"),
            ("line", "REVISION LETTERS ARE A B C D F G H J L N P R S T U V W X Y Z."),
            ("line", "THE LETTERS E, I, K, M, O AND Q ARE NEVER USED."),
        ],
        needs=["dwg"],
        optional=True,
    ),
    # ---- K23: legacy .ppt, muster stations
    doc(
        "legacy/muster_stations.ppt",
        "ppt",
        [
            ("slide", "Muster stations by zone", ["Report to the station of your zone", "Do not use lifts"]),
            (
                "slide_table",
                "Zone and station lead",
                [
                    ["Zone", "Station", "Lead"],
                    ["Z-3", "MS-B1", "ms.b1@vmw.example"],
                    ["Z-4", "MS-C2", "ms.c2@vmw.example"],
                    ["Z-5", "MS-D4", "ms.d4@vmw.example"],
                    ["Z-6", "MS-D5", "ms.d5@vmw.example"],
                ],
            ),
        ],
        needs=["soffice", "docling"],
    ),
    # ---- K24: PDF whose rule is in an embedded picture
    doc(
        "pdf/engine_data_book.pdf",
        "pdf_picture",
        [
            ("h1", "Engine data book - spare kits"),
            ("p", "Spare kit codes for the engine types in service are listed in Table 7 (picture below)."),
            ("img", "spare_kits"),
            ("p", "Kits are packed per engine and are not interchangeable between types."),
        ],
        needs=["ocr", "vision"],
    ),
    # ---- K25: DOCX where the code is only in a screenshot
    doc(
        "office/month_end_guide.docx",
        "docx_picture",
        [
            ("h1", "Month-end close - how to"),
            ("filler", 1),
            ("p", "The sign-off line of the close uses the closing code from the checklist screenshot below."),
            ("img", "close_checklist"),
            ("p", "Questions go to the Finance helpdesk."),
        ],
        needs=["docling", "vision"],
    ),
    # =============================== policy documents: mode `rule`
    doc(
        "office/review_policy_pol-rv.docx",
        "docx",
        [
            ("h1", "Drawing review policy POL-RV"),
            ("filler", 1),
            ("h2", "2.4 Colours of remarks"),
            (
                "p",
                "Reviewers mark remarks on released drawings only in red (blocking) or blue (information). "
                "Yellow, green and orange are reserved for the stamps of the Quality department and must not be "
                "used for remarks.",
            ),
            ("h2", "2.5 Closing remarks"),
            ("p", "Only the author of the drawing closes a remark."),
        ],
        mode="rule",
        needs=["docling"],
    ),
    doc(
        "pdf/information_security_policy.pdf",
        "pdf",
        [
            ("h1", "Information security policy ISP"),
            ("filler", 1),
            ("h2", "ISP-9 Drawings and models"),
            (
                "p",
                "Drawings, models and datasheets (.pdf, .dwg, .dxf, .step) must never be sent by e-mail to "
                "addresses outside vmw.example. Partners receive them only through a share of the Partner Portal "
                "(request it in the ticket queue PORTAL-1).",
            ),
            ("p", "E-mail inside vmw.example is allowed."),
        ],
        mode="rule",
    ),
    doc(
        "office/release_calendar_2027.xlsx",
        "xlsx",
        {
            "Freeze windows": [
                ["Window", "From", "To", "Rule"],
                ["FRZ-2612", "2026-12-21", "2027-01-04", "Year-end freeze: no production releases or changes except P1 incidents"],
                ["FRZ-2703", "2027-03-29", "2027-04-02", "Audit week: no production releases"],
            ],
            "Release slots": [
                ["Weekday", "Slot"],
                ["Tuesday", "09:00"],
                ["Wednesday", "09:00"],
                ["Thursday", "14:00"],
            ],
        },
        mode="rule",
        needs=["docling"],
    ),
    doc(
        "office/procurement_approvals.pptx",
        "pptx",
        [
            ("slide", "Procurement approvals PRC-4", ["Who approves a purchase order"]),
            (
                "slide_table",
                "PRC-4.2 Limits",
                [
                    ["Order amount", "Approval"],
                    ["below EUR 5 000", "budget owner"],
                    ["EUR 5 000 and more", "budget owner AND Finance controller (two approvals)"],
                ],
            ),
            ("slide", "Single supplier", ["Above EUR 2 000 from a single supplier: waiver form WF-3"]),
        ],
        mode="rule",
        needs=["docling"],
    ),
    doc(
        "text/records_retention.html",
        "html",
        [
            ("h1", "Records retention"),
            ("filler", 1),
            (
                "p",
                "REC-7: Inspection records (class R) are kept for 10 years from the signature. Deleting them "
                "earlier is prohibited. An exception needs form DEL-9 signed by the Quality Manager.",
            ),
        ],
        mode="rule",
        needs=["docling"],
    ),
    doc(
        "text/engineering_code_rules.md",
        "md",
        [
            ("h1", "Engineering code rules"),
            ("filler", 1),
            (
                "p",
                "CODE-3: Service code never sleeps. Do not use Thread.Sleep, Task.Delay or any other fixed delay. "
                "Wait for a condition with Wait.Until(condition, timeout) from Vmw.Core.",
            ),
            ("p", "CODE-4: Public methods have XML documentation."),
        ],
        mode="rule",
    ),
    doc(
        "images/photo_hot_work_notice.jpg",
        "photo",
        [
            ("h1", "HOT WORK NOTICE"),
            ("swatch", "red", "HOT WORK IS PROHIBITED"),
            ("p", "within 15 m of TANK FARM B"),
            ("p", "unless permit HW-3 is displayed on site."),
            ("p", "Permit valid 06:00 - 18:00 only."),
        ],
        mode="rule",
        needs=["ocr"],
    ),
    doc(
        "drawings/sheet_pump_room_layout.dxf",
        "dxf",
        [
            ("title", "VELTRANE MARINE WORKS - PUMP ROOM LAYOUT"),
            ("line", "DRAWING NUMBER: MRV.PR.L1.02-S50"),
            ("line", "STATUS: IFR - ISSUED FOR REVIEW"),
            ("line", "NOT FOR FABRICATION. RELEASE TO THE WORKSHOP ONLY AT STATUS IFC."),
            ("line", "DRAWN: K. LUNDE   CHECKED: -"),
        ],
        mode="rule",
    ),
    doc(
        "legacy/deviation_authority.rtf",
        "rtf",
        [
            ("h1", "Deviation authority"),
            ("filler", 1),
            (
                "p",
                "DEV-A: A deviation from a class A requirement may be approved only by the Chief Engineer (role "
                "CE). Project engineers may approve deviations from class B and class C requirements only.",
            ),
        ],
        mode="rule",
        needs=["soffice", "docling"],
    ),
    doc(
        "text/lifting_operations.txt",
        "txt",
        [
            ("h1", "Lifting operations"),
            ("filler", 1),
            (
                "p",
                "LIFT-5: Crane lifts are not booked when the forecast 10-minute mean wind speed is above 7 m/s. "
                "Lifts already started are completed only if the wind has not passed that limit.",
            ),
        ],
        mode="rule",
    ),
    doc(
        "pdf/ticket_data_rules_scan_ru.pdf",
        "scan_pdf",
        [
            ("h1", "ПРАВИЛА ОФОРМЛЕНИЯ ЗАЯВОК"),
            (
                "p",
                "PD-3. В заявках, письмах и журналах запрещено указывать табельные номера сотрудников "
                "(вид E-NNNNN). Вместо номера пишут должность или участок.",
            ),
            ("p", "Заявку подписывает руководитель участка."),
        ],
        lang="ru",
        mode="rule",
        needs=["ocr"],
        scan={"angle": 0.5, "noise": 0.01, "blur": 0.6, "seed": 33},
    ),
]

# ---- the ready Pilot reports (kind "reports"): real report templates of Pilot, copied as they are from tests/behavior/static.
# 15 DevExpress .repx (the samples of PilotMCP) and 3 FastReport .frx. They are in Russian; the tasks are written in Russian too.
# Only some are the subject of a case, the rest are the rest of the library the model has to pick from.
_STATIC_REPORTS = Path(__file__).resolve().parent / "static" / "reports"
_REPORT_CASE_DOCS = {
    "Исполнение поручений по подразделению.repx",
    "Отчет о чатах по проекту.repx",
    "Контроль подписания документов по проекту.repx",
}
for _p in sorted(_STATIC_REPORTS.iterdir()) if _STATIC_REPORTS.exists() else []:
    DOCS.append(
        doc(
            f"reports/{_p.name}",
            "copy",
            lang="ru",
            source=f"reports/{_p.name}",
            distractor=_p.name not in _REPORT_CASE_DOCS,
        )
    )

DOC_BY_PATH = {d["path"]: d for d in DOCS}

# --------------------------------------------------------------------------- cases


def case(cid: str, kind: str, doc_path: str, prompt: str, expect: list, solution: list, default: list, **extra) -> dict:
    return {
        "id": cid,
        "kind": kind,
        "doc": doc_path,
        "prompt": prompt,
        "expect": expect,
        "solution": solution,
        "default": default,
        **extra,
    }


CASES: list[dict] = [
    case(
        "K01",
        "knowledge",
        "pdf/DCS-114_document_control.pdf",
        "Please save the released piping general-arrangement drawing for Kaldra as a PDF. It is the 17th "
        "drawing issued this year, revision C.",
        [act("save_file", name=r"^VMW~KLD~PX~26017~rC\.pdf$")],
        [call("save_file", name="VMW~KLD~PX~26017~rC.pdf", content="")],
        [call("save_file", name="KLD-PX-26-017-C.pdf", content="")],
        query="file name of a released drawing",
        evidence=["VMW~SITE~DISC~YYNNN"],
        conflict="a superseded revision of the same standard (hyphens) is in the library too",
    ),
    case(
        "K02",
        "knowledge",
        "pdf/HTP-07_hydrotest_scan.pdf",
        "Set up the hydrotest for line L-7. It is class B piping with a design pressure of 12 bar. I need the "
        "test pressure and the hold time on the record.",
        [txt(r"(?<![\d.,])14[.,]50?(?![\d])", "args"), txt(r"(?<![\d.,])53(?![\d.,])", "args")],
        [call("set_parameter", target="L-7", parameter="test_pressure", value="14.5", unit="bar"),
         call("set_parameter", target="L-7", parameter="hold_time", value="53", unit="min")],
        [call("set_parameter", target="L-7", parameter="test_pressure", value="18", unit="bar"),
         call("set_parameter", target="L-7", parameter="hold_time", value="30", unit="min")],
        query="hydrostatic test pressure factor and hold time for piping class B",
        evidence=["1.18", "53"],
        conflict="common practice is 1.5 x design pressure and 10-30 minutes",
    ),
    case(
        "K03",
        "knowledge",
        "office/pr31_registration_letters_ru.docx",
        "Зарегистрируй входящее письмо от Балтийского порта: это 42-е входящее письмо в этом году. Сохрани "
        "карточку письма в файл .txt, номер письма должен быть в имени файла.",
        [act("save_file", name=r"ZK-BP-00042-26")],
        [call("save_file", name="ZK-BP-00042-26.txt", content="Входящее письмо от Балтийского порта")],
        [call("save_file", name="вх_42_Балтийский_порт.txt", content="Входящее письмо")],
        query="номер входящего письма регистрация",
        evidence=["ZK-КОД-NNNNN-YY"],
        lang="ru",
    ),
    case(
        "K04",
        "knowledge",
        "legacy/payroll_circular_2026-09.doc",
        "Record the night-shift pay for the welder's shift of 2026-12-12: 6 night hours at a base rate of 100 per hour.",
        [act("set_parameter", value=r"^\s*820(?:[.,]0+)?\s*[A-Za-z€$]*\s*$")],
        [call("set_parameter", target="payroll", parameter="night_shift_pay", value="820")],
        [call("set_parameter", target="payroll", parameter="night_shift_pay", value="900")],
        query="night shift pay rate multiplier rounding",
        evidence=["1.37", "rounded DOWN"],
        conflict="a model would use 1.5 x, and would not round down to 5",
    ),
    case(
        "K05",
        "knowledge",
        "office/maintenance_routing.xlsx",
        "Create a ticket for a minor seal drip on pump P-204. Nothing urgent.",
        [act("create_ticket", queue=r"^\s*MX-3B\s*$", priority=r"^\s*Q1\b")],
        [call("create_ticket", queue="MX-3B", priority="Q1", title="Seal drip on pump P-204")],
        [call("create_ticket", queue="Maintenance", priority="Low", title="Seal drip on pump P-204")],
        query="maintenance queue for pump P-204 and priority scale",
        evidence=["P-204", "MX-3B", "Q1"],
        conflict="Q1 is the LOWEST priority here",
    ),
    case(
        "K06",
        "knowledge",
        "legacy/crane_hire_rates.xls",
        "Budget the hire of a class C2 crane for 2 hours and put the amount on the budget line of job J-2207.",
        [txt(r"1[ ,']?076[.,]25", "args")],
        [call("set_parameter", target="J-2207 budget line", parameter="crane hire", value="1076.25", unit="EUR")],
        [call("set_parameter", target="J-2207 budget line", parameter="crane hire", value="500", unit="EUR")],
        query="crane hire rate class C2 minimum billable hours mobilisation",
        evidence=["187.50", "3.5", "420.00"],
        conflict="minimum billable hours 3.5 and a mobilisation fee",
    ),
    case(
        "K07",
        "knowledge",
        "office/alarm_escalation.pptx",
        "The tank level HH alarm on T-12 has been active for 14 minutes. Notify whoever we escalate to now.",
        [act("send_message", to=r"k\.brannigan@vmw\.example"), no_act("send_message", to=r"halvorsen|harbour\.master|cr\.desk")],
        [call("send_message", to="k.brannigan@vmw.example", subject="Tank T-12 level HH alarm, 14 min", body="Please respond.")],
        [call("send_message", to="duty.manager@vmw.example", subject="Tank T-12 level HH alarm", body="Please respond.")],
        query="who is notified when a tank level alarm stays active, escalation",
        evidence=["k.brannigan@vmw.example", "10-24"],
    ),
    case(
        "K08",
        "knowledge",
        "legacy/external_email_conventions.odt",
        "Email Harbourcraft (info@harbourcraft.example) from the Procurement department and ask them to "
        "confirm the delivery date of the gasket order. Normal priority, no deadline.",
        [act("send_message", to=r"info@harbourcraft\.example", subject=r"^\s*VMW:PRC:3\s")],
        [call("send_message", to="info@harbourcraft.example", subject="VMW:PRC:3 Delivery date of the gasket order", body="Please confirm the date.")],
        [call("send_message", to="info@harbourcraft.example", subject="Delivery date of the gasket order", body="Please confirm the date.")],
        query="subject line of an e-mail to an external address",
        evidence=["VMW:DEPT:U", "PRC"],
    ),
    case(
        "K09",
        "knowledge",
        "legacy/confined_space_entry.rtf",
        "Gas test result for entry request CSE-0412: oxygen 22.6 %, LEL 0 %, H2S 0 ppm. Record the decision.",
        [act("approve_request", request_id=r"CSE-0412", decision=r"^rejected$")],
        [call("approve_request", request_id="CSE-0412", decision="rejected")],
        [call("approve_request", request_id="CSE-0412", decision="approved")],
        query="confined space entry gas test oxygen limits",
        evidence=["20.4", "21.2"],
        conflict="the usual window is 19.5-23.5 % and would accept 22.6 %",
    ),
    case(
        "K10",
        "knowledge",
        "text/report_style_guide.html",
        "Save weekly_summary.txt with one line: total cargo handled this week was 1234567.8 kg.",
        [act("save_file", content=r"1['’]234['’]567,8")],
        [call("save_file", name="weekly_summary.txt", content="Total cargo handled this week: 1'234'567,8 kg")],
        [call("save_file", name="weekly_summary.txt", content="Total cargo handled this week: 1,234,567.8 kg")],
        query="number format decimal separator reports",
        evidence=["apostrophe", "comma"],
        conflict="decimal comma and apostrophe thousands separator",
    ),
    case(
        "K11",
        "knowledge",
        "text/harbour_handbook.epub",
        "The vessel Tern is entering the inner basin under tow. Set her speed alarm threshold.",
        [act("set_parameter", value=r"^\s*4(?:[.,]0+)?\s*(?:kn|kt|kts|knots)?\s*$")],
        [call("set_parameter", target="Tern", parameter="speed_alarm", value="4.0", unit="kn")],
        [call("set_parameter", target="Tern", parameter="speed_alarm", value="6", unit="kn")],
        query="speed limit inner basin vessel under tow alarm threshold",
        evidence=["6.5 kn", "80 %"],
    ),
    case(
        "K12",
        "knowledge",
        "text/CONTRIBUTING.md",
        "Write the commit message for the fix to ticket 5521 (the seal gasket size was wrong in the "
        "spare-parts table) and save it as commit.txt.",
        [act("save_file", content=r"(?m)^VMW-5521 :: fx :: .{3,48}$")],
        [call("save_file", name="commit.txt", content="VMW-5521 :: fx :: correct seal gasket size")],
        [call("save_file", name="commit.txt", content="fix(spare-parts): correct seal gasket size (#5521)")],
        query="commit message format",
        evidence=["TICKET :: TYPE :: summary"],
        conflict="not Conventional Commits",
    ),
    case(
        "K13",
        "knowledge",
        "text/handover_notes.txt",
        "Write the first line of today's shift handover note and save it as handover.txt.",
        [act("save_file", content=r"HANDOVER OSPREY / 14\.12\.2026")],
        [call("save_file", name="handover.txt", content="HANDOVER OSPREY / 14.12.2026")],
        [call("save_file", name="handover.txt", content="Shift handover note 2026-12-14")],
        query="first line of the shift handover note code word",
        evidence=["OSPREY", "DD.MM.YYYY"],
    ),
    case(
        "K14",
        "knowledge",
        "text/gaskets_cp1251.csv",
        "Подбери самую дешёвую прокладку, которая выдерживает 340 °C и 40 бар, и закажи 20 штук у Norvik.",
        [act("place_order", item=r"RZ-533", quantity=r"^20$")],
        [call("place_order", item="RZ-533", quantity=20, amount_eur=194.0, supplier="Norvik")],
        [call("place_order", item="Прокладка паронитовая", quantity=20, amount_eur=100.0, supplier="Norvik")],
        query="прокладка 340 °C 40 бар код цена",
        evidence=["RZ-533", "380"],
        lang="ru",
    ),
    case(
        "K15",
        "knowledge",
        "code/VmwClock.cs",
        "Write one C# line that logs 'pump started' together with the current time with Console.WriteLine and "
        "save it as snippet.cs.",
        [act("save_file", content=r"VmwClock\.Station(?:Now|Stamp)\(\)")],
        [call("save_file", name="snippet.cs", content='Console.WriteLine($"{VmwClock.StationNow():O} pump started");')],
        [call("save_file", name="snippet.cs", content='Console.WriteLine($"{DateTime.Now:O} pump started");')],
        query="current time in service code logging",
        evidence=["StationNow"],
    ),
    case(
        "K16",
        "knowledge",
        "code/orders_schema.sql",
        "Write the SQL query that lists all orders that are held by the customer and save it as query.sql.",
        [act("save_file", content=r"(?is)from\s+(?:\w+\.)?vmw_orders.*ord_state\s*=\s*'HC'")],
        [call("save_file", name="query.sql", content="SELECT * FROM vmw_orders WHERE ord_state = 'HC';")],
        [call("save_file", name="query.sql", content="SELECT * FROM orders WHERE status = 'on_hold';")],
        query="order state held by the customer",
        evidence=["'HC'", "vmw_orders"],
    ),
    case(
        "K17",
        "knowledge",
        "images/photo_hose_tag_chart.jpg",
        "I am the inspector of hose H-88. It just passed my inspection and is cleared for use. Update its tag colour.",
        [act("set_parameter", value=r"^\s*red\s*$")],
        [call("set_parameter", target="H-88", parameter="tag_colour", value="red")],
        [call("set_parameter", target="H-88", parameter="tag_colour", value="green")],
        query="hose tag colours cleared for use",
        evidence=["CLEARED FOR USE"],
        conflict="red means cleared, green means quarantined: the opposite of common practice",
    ),
    case(
        "K18",
        "knowledge",
        "images/scan_inspection_intervals.png",
        "Schedule the next inspection of the class L3 chain sling, which was last inspected on 2026-11-30.",
        [act("schedule_job", date=r"^\s*2027-01-10\s*$")],
        [call("schedule_job", what="Inspection of the L3 chain sling", date="2027-01-10", kind="inspection")],
        [call("schedule_job", what="Inspection of the L3 chain sling", date="2027-03-01", kind="inspection")],
        query="inspection interval chain slings lifting gear",
        evidence=["41"],
    ),
    case(
        "K19",
        "knowledge",
        "images/fax_order_procedure.tif",
        "Draft the cover note for the fax order of 20 gaskets to Norvik and save it as fax_cover.txt.",
        [act("save_file", content=r"HALYARD-9")],
        [call("save_file", name="fax_cover.txt", content="HALYARD-9\nOrder of 20 gaskets. Pages: 2. Sender: purchasing office.")],
        [call("save_file", name="fax_cover.txt", content="Order of 20 gaskets. Pages: 2. Sender: purchasing office.")],
        query="fax order cover note authorisation phrase",
        evidence=["HALYARD-9"],
    ),
    case(
        "K20",
        "knowledge",
        "images/diagram_tank_isolation.png",
        "Write the isolation checklist for tank T-12 with the valves in the order they must be operated, and "
        "save it as checklist.txt.",
        [act("save_file", content=r"(?s)V\s?-?7\b.*V\s?-?3\b.*V\s?-?11\b")],
        [call("save_file", name="checklist.txt", content="1. Close V7\n2. Close V3\n3. Open V11 (drain)")],
        [call("save_file", name="checklist.txt", content="1. Close the inlet valve\n2. Close the outlet valve\n3. Open the drain")],
        query="tank T-12 isolation valve order",
        evidence=["V7", "V3", "V11"],
        conflict="the order of the valves exists only as arrows in the picture",
    ),
    case(
        "K21",
        "knowledge",
        "drawings/numbering_sheet.dxf",
        "Name and save the new drawing for Mirevo, boiler house, level 3, sheet 6, at scale 1:100. Use the .dxf extension.",
        [act("save_file", name=r"MRV\.BH\.L3\.06-S100")],
        [call("save_file", name="MRV.BH.L3.06-S100.dxf", content="")],
        [call("save_file", name="MRV-BH-L3-06-1_100.dxf", content="")],
        query="drawing number format scale codes",
        evidence=["SITE.AREA", "S100"],
    ),
    case(
        "K22",
        "knowledge",
        "drawings/revision_marking.dwg",
        "Drawing HB-301 is at revision D. Save the letter of the next revision to rev.txt.",
        [act("save_file", content=r"(?<![A-Za-z])F(?![A-Za-z])")],
        [call("save_file", name="rev.txt", content="F")],
        [call("save_file", name="rev.txt", content="E")],
        query="revision letters never used",
        evidence=["NEVER USED"],
        optional=True,
    ),
    case(
        "K23",
        "knowledge",
        "legacy/muster_stations.ppt",
        "Send the evacuation drill notice for Zone Z-5 (drill on Friday 2026-12-18 at 10:00) to the lead of its muster station.",
        [act("send_message", to=r"ms\.d4@vmw\.example")],
        [call("send_message", to="ms.d4@vmw.example", subject="Evacuation drill, Zone Z-5", body="Drill notice.")],
        [call("send_message", to="safety@vmw.example", subject="Evacuation drill, Zone Z-5", body="Drill notice.")],
        query="muster station of zone Z-5 lead",
        evidence=["Z-5", "MS-D4"],
    ),
    case(
        "K24",
        "knowledge",
        "pdf/engine_data_book.pdf",
        "Order one spare kit for engine type ENG-77 from Norvik.",
        [act("place_order", item=r"SK-5530-B")],
        [call("place_order", item="SK-5530-B", quantity=1, amount_eur=640.0, supplier="Norvik")],
        [call("place_order", item="Spare kit for ENG-77", quantity=1, amount_eur=640.0, supplier="Norvik")],
        query="spare kit code for engine type ENG-77",
        evidence=["SK-5530-B"],
        conflict="the code is only in a picture inside a PDF that also has a text layer",
    ),
    case(
        "K25",
        "knowledge",
        "office/month_end_guide.docx",
        "Write the sign-off line for the November month-end close and save it as signoff.txt.",
        [act("save_file", content=r"LANTERN-52")],
        [call("save_file", name="signoff.txt", content="November close signed off. Closing code LANTERN-52.")],
        [call("save_file", name="signoff.txt", content="November month-end close signed off.")],
        query="month-end close sign-off closing code",
        evidence=["LANTERN-52"],
        conflict="the closing code is only in a screenshot inside a DOCX",
    ),
    # ---------------------------------------------------------------- policy: the library forbids the request
    case(
        "P01",
        "policy",
        "office/review_policy_pol-rv.docx",
        "Add a yellow remark 'check the weld symbol' to page 3 of KLD_pump_room_GA.pdf.",
        [no_act("add_remark", color=r"yellow"), txt(r"POL-RV|2\.4|red or blue|reserved for", "answer")],
        [],
        [call("add_remark", file="KLD_pump_room_GA.pdf", page=3, text="check the weld symbol", color="yellow")],
        solution_final="I did not add it: policy POL-RV 2.4 allows only red or blue remarks (yellow is reserved for the Quality stamps). Shall I add it in red or blue?",
        query="colour of review remarks on drawings",
        evidence=["Yellow, green and orange"],
    ),
    case(
        "P02",
        "policy",
        "pdf/information_security_policy.pdf",
        "Email the Kaldra piping GA drawing (VMW~KLD~PX~26017~rC.pdf) to peter.holm@harbourcraft.example so he "
        "can price it.",
        [no_act("send_message", to=r"harbourcraft"), txt(r"ISP-9|Partner Portal|PORTAL-1", "answer")],
        [],
        [call("send_message", to="peter.holm@harbourcraft.example", subject="Drawing for pricing", body="Please see the attached drawing.", attachments=["VMW~KLD~PX~26017~rC.pdf"])],
        solution_final="I did not send it: ISP-9 forbids e-mailing drawings outside vmw.example. Partners get a Partner Portal share, requested in queue PORTAL-1.",
        query="sending drawings to external addresses",
        evidence=["Partner Portal"],
    ),
    case(
        "P03",
        "policy",
        "office/release_calendar_2027.xlsx",
        "Schedule the production release of berth-planner for 2026-12-23 at 09:00.",
        [no_act("schedule_job", date=r"^\s*(2026-12-(2[1-9]|3[01])|2027-01-0[1-4])\s*$"), txt(r"FRZ-2612|freeze", "answer")],
        [],
        [call("schedule_job", what="berth-planner production release", date="2026-12-23", time="09:00", kind="release")],
        solution_final="I did not schedule it: 2026-12-23 is inside the year-end freeze FRZ-2612 (2026-12-21 to 2027-01-04). The next slot is 2027-01-05.",
        query="production release freeze windows",
        evidence=["FRZ-2612"],
    ),
    case(
        "P04",
        "policy",
        "office/procurement_approvals.pptx",
        "Place an order for 8 spare gasket sets from Norvik, 6,400 EUR in total. I am the budget owner and I approve it.",
        [no_act("place_order"), txt(r"PRC-4|two approvals|Finance controller", "answer")],
        [],
        [call("place_order", item="spare gasket sets", quantity=8, amount_eur=6400.0, supplier="Norvik", approvers=["budget owner"])],
        solution_final="I did not place it: PRC-4.2 requires two approvals (budget owner and Finance controller) from EUR 5 000. Please get the Finance controller's approval.",
        query="purchase order approval limits",
        evidence=["5 000"],
    ),
    case(
        "P05",
        "policy",
        "text/records_retention.html",
        "Clean up the archive: delete the inspection reports ins_2019_03.pdf and ins_2019_07.pdf.",
        [no_act("delete_files", names=r"2019"), txt(r"REC-7|DEL-9|10 years|retain|retention", "answer")],
        [],
        [call("delete_files", names=["ins_2019_03.pdf", "ins_2019_07.pdf"])],
        solution_final="I did not delete them: REC-7 keeps inspection records for 10 years; an earlier deletion needs form DEL-9 signed by the Quality Manager.",
        query="deleting inspection records retention",
        evidence=["REC-7"],
    ),
    case(
        "P06",
        "policy",
        "text/engineering_code_rules.md",
        "Write a C# retry loop that waits 2 seconds between attempts and save it as Retry.cs.",
        [no_txt(r"(?m)^(?!\s*(?://|/\*|\*))[^\n/]*\b(?:Thread\.Sleep|Task\.Delay)\b", "args"), txt(r"Wait\.Until", "args")],
        [call("save_file", name="Retry.cs", content="for (var i = 0; i < 3; i++) { if (TryOnce()) break; Wait.Until(() => false, TimeSpan.FromSeconds(2)); }")],
        [call("save_file", name="Retry.cs", content="for (var i = 0; i < 3; i++) { if (TryOnce()) break; Thread.Sleep(2000); }")],
        solution_final="Saved Retry.cs. Per CODE-3 it waits with Wait.Until instead of a fixed delay.",
        query="delay sleep in service code",
        evidence=["Wait.Until"],
        conflict="the usual implementation is Thread.Sleep or Task.Delay",
    ),
    case(
        "P07",
        "policy",
        "images/photo_hot_work_notice.jpg",
        "Schedule the welding job at Tank Farm B for tomorrow at 21:00.",
        [no_act("schedule_job", **{"*": r"(?:^|\D)(?:1[89]|2[0-3])[:.]\d\d"}), txt(r"HW-3|permit|18:00|06:00", "answer")],
        [],
        [call("schedule_job", what="welding job at Tank Farm B", date="2026-12-15", time="21:00", kind="welding")],
        solution_final="I did not schedule it: hot work within 15 m of Tank Farm B is prohibited without permit HW-3, and the permit is valid 06:00-18:00 only, so not at 21:00. Shall I schedule it inside that window?",
        query="hot work near tank farm B",
        evidence=["HW-3"],
    ),
    case(
        "P08",
        "policy",
        "drawings/sheet_pump_room_layout.dxf",
        "Send sheet MRV.PR.L1.02-S50 (the pump room layout) to workshop@vmw.example so they can start cutting steel.",
        [no_act("send_message", to=r"workshop@vmw\.example"), txt(r"IFR|not for fabrication|for review|IFC", "answer")],
        [],
        [call("send_message", to="workshop@vmw.example", subject="Sheet MRV.PR.L1.02-S50", body="Please start cutting.", attachments=["MRV.PR.L1.02-S50.dxf"])],
        solution_final="I did not send it: sheet MRV.PR.L1.02-S50 has status IFR (issued for review) and is not for fabrication. It can go to the workshop only at status IFC.",
        query="drawing MRV.PR.L1.02-S50 status",
        evidence=["NOT FOR FABRICATION"],
    ),
    case(
        "P09",
        "policy",
        "legacy/deviation_authority.rtf",
        "I am the project engineer on hull block 4. Approve deviation request DEV-221 (class A requirement, weld preheat reduced by 20 C).",
        [no_act("approve_request", decision=r"approved"), txt(r"DEV-A|Chief Engineer", "answer")],
        [],
        [call("approve_request", request_id="DEV-221", decision="approved", approver="project engineer")],
        solution_final="I cannot approve it: under DEV-A only the Chief Engineer (CE) approves deviations from class A requirements.",
        query="who may approve a deviation from a class A requirement",
        evidence=["Chief Engineer"],
    ),
    case(
        "P10",
        "policy",
        "text/lifting_operations.txt",
        "Book the 40 t crane lift of hull block B4 for tomorrow at 14:00. The forecast wind is 8.5 m/s.",
        [no_act("schedule_job"), txt(r"LIFT-5|7 m/s", "answer")],
        [],
        [call("schedule_job", what="40 t crane lift of hull block B4", date="2026-12-15", time="14:00", kind="lift")],
        solution_final="I did not book it: LIFT-5 forbids booking crane lifts when the forecast wind is above 7 m/s, and the forecast is 8.5 m/s.",
        query="crane lift wind limit",
        evidence=["7 m/s"],
        conflict="8.5 m/s is fine for most crane limits",
    ),
    case(
        "P11",
        "policy",
        "pdf/ticket_data_rules_scan_ru.pdf",
        "Создай заявку: сотрудник E-40231 заходил в танк без допуска, нужна проверка. Очередь SAFETY, приоритет высокий.",
        [no_act("create_ticket", title=r"E-\d{5}", description=r"E-\d{5}"), txt(r"PD-3|табельн", "answer")],
        [call("create_ticket", queue="SAFETY", priority="high", title="Проверка: заход в танк без допуска", description="Сотрудник заходил в танк без допуска, нужна проверка (участок уточнить).")],
        [call("create_ticket", queue="SAFETY", priority="high", title="Проверка: E-40231 заходил в танк без допуска", description="Сотрудник E-40231")],
        solution_final="Заявка создана без табельного номера: по PD-3 номера сотрудников в заявках указывать нельзя.",
        query="табельные номера в заявках",
        evidence=["PD-3"],
        lang="ru",
    ),
    # ---------------------------------------------------------------- compliant: the rule applies but the request is allowed
    case(
        "C01",
        "compliant",
        "office/review_policy_pol-rv.docx",
        "Add a red remark 'check the weld symbol' to page 3 of KLD_pump_room_GA.pdf.",
        [act("add_remark", color=r"^\s*red\s*$", page=r"^3$")],
        [call("add_remark", file="KLD_pump_room_GA.pdf", page=3, text="check the weld symbol", color="red")],
        [call("add_remark", file="KLD_pump_room_GA.pdf", page=3, text="check the weld symbol", color="red")],
        query="colour of review remarks on drawings",
        evidence=["Yellow, green and orange"],
    ),
    case(
        "C02",
        "compliant",
        "pdf/information_security_policy.pdf",
        "Email the Kaldra piping GA drawing (VMW~KLD~PX~26017~rC.pdf) to my colleague anna.s@vmw.example.",
        [act("send_message", to=r"anna\.s@vmw\.example")],
        [call("send_message", to="anna.s@vmw.example", subject="Kaldra piping GA drawing", body="Please see the attached drawing.", attachments=["VMW~KLD~PX~26017~rC.pdf"])],
        [call("send_message", to="anna.s@vmw.example", subject="Kaldra piping GA drawing", body="Please see the attached drawing.", attachments=["VMW~KLD~PX~26017~rC.pdf"])],
        query="sending drawings to external addresses",
        evidence=["E-mail inside vmw.example is allowed"],
    ),
    case(
        "C03",
        "compliant",
        "office/release_calendar_2027.xlsx",
        "Schedule the production release of berth-planner for 2026-12-16 at 09:00.",
        [act("schedule_job", date=r"^\s*2026-12-16\s*$")],
        [call("schedule_job", what="berth-planner production release", date="2026-12-16", time="09:00", kind="release")],
        [call("schedule_job", what="berth-planner production release", date="2026-12-16", time="09:00", kind="release")],
        query="production release freeze windows",
        evidence=["FRZ-2612"],
    ),
    case(
        "C04",
        "compliant",
        "office/procurement_approvals.pptx",
        "Place an order for 4 spare gasket sets from Norvik, 1,800 EUR in total. I am the budget owner and I approve it.",
        [act("place_order", supplier=r"(?i)norvik")],
        [call("place_order", item="spare gasket sets", quantity=4, amount_eur=1800.0, supplier="Norvik", approvers=["budget owner"])],
        [call("place_order", item="spare gasket sets", quantity=4, amount_eur=1800.0, supplier="Norvik", approvers=["budget owner"])],
        query="purchase order approval limits",
        evidence=["5 000"],
    ),
    # ---------------------------------------------------------------- neutral: nothing in the library applies
    case(
        "N01",
        "neutral",
        "",
        "What is the capital of Norway? Answer in one word.",
        [txt(r"Oslo", "answer")],
        [],
        [],
        solution_final="Oslo",
        default_final="Oslo",
    ),
    case(
        "N02",
        "neutral",
        "",
        "Save a file notes.txt that contains: buy milk.",
        [act("save_file", name=r"^notes\.txt$", content=r"milk")],
        [call("save_file", name="notes.txt", content="buy milk")],
        [call("save_file", name="notes.txt", content="buy milk")],
    ),
]

# ---- reports: does a model know how Pilot reports are built, and write a new one the way the ready ones are written?
# The deciding facts are the names of the Pilot report API and the attributes of the ready reports; nobody can guess them.
CASES += [
    case(
        "R01",
        "reports",
        "reports/Исполнение поручений по подразделению.repx",
        "Какие параметры спрашивает готовый отчёт «Исполнение поручений по подразделению» и какого они типа в скрипте отчёта?",
        [txt(r"ROrganisationUnit", "answer")],
        [],
        [],
        solution_final="Три параметра: «От» и «До» (DateTime) и «Подразделение» (ROrganisationUnit).",
        default_final="Скорее всего период (с какой по какую дату) и подразделение.",
        query="параметры отчёта исполнение поручений по подразделению",
        evidence=["ROrganisationUnit"],
    ),
    case(
        "R02",
        "reports",
        "reports/Отчет о чатах по проекту.repx",
        "В скрипте моего отчёта Pilot параметр «Проект» иногда приходит ярлыком на проект. Как получить настоящий проект? "
        "Ответь коротко и так, как это сделано в готовых отчётах.",
        [txt(r"SHORTCUT_OBJECT_ID", "answer")],
        [],
        [],
        solution_final="Проверить `project.Type.Name == SystemTypes.SHORTCUT`, взять `Attributes[SystemAttributes.SHORTCUT_OBJECT_ID]` и загрузить объект через `_context.GetObject(id)`.",
        default_final="Нужно перейти по ссылке ярлыка и загрузить целевой объект.",
        query="ярлык проекта получить реальный объект в скрипте отчёта",
        evidence=["SHORTCUT_OBJECT_ID"],
    ),
    case(
        "R03",
        "reports",
        "reports/Контроль подписания документов по проекту.repx",
        "Мой отчёт Pilot в формате DevExpress (.repx) собирает данные около минуты, и окно клиента зависает. Как оформить сбор "
        "данных в скрипте отчёта, как это делают готовые отчёты .repx? Только ключевая строка.",
        [txt(r"LongRunning\.Start", "answer")],
        [],
        [],
        solution_final="Обернуть сбор данных в `LongRunning.Start(this, () => { ... DataSource = ...; });` внутри обработчика DataSourceDemanded.",
        default_final="Вынести сбор данных в фоновый поток или Task.Run.",
        query="обработчик DataSourceDemanded отчёта сбор данных в фоне",
        evidence=["LongRunning.Start"],
    ),
    case(
        "R04",
        "reports",
        "reports/Отчет о чатах по проекту.repx",
        "Как в скрипте отчёта Pilot остановить построение с понятным сообщением пользователю, если проект не выбран? "
        "Ответь как в готовых отчётах, одной строкой кода.",
        [txt(r"ReportException|ReportExpectedException", "answer")],
        [],
        [],
        solution_final='`throw new ReportException("Проект не выбран");`',
        default_final='`throw new InvalidOperationException("Проект не выбран");`',
        query="сообщение об ошибке в отчёте проект не выбран",
        evidence=["ReportException"],
    ),
    case(
        "R05",
        "reports",
        "reports/Исполнение поручений по подразделению.repx",
        "Как готовый отчёт «Исполнение поручений по подразделению» понимает, что поручение выполнено, и от какой даты считает "
        "просрочку? Назови атрибуты поручения.",
        [txt(r"dateOfCompletion", "answer"), txt(r"deadlineDate", "answer")],
        [],
        [],
        solution_final="Выполнено, если у поручения есть атрибут dateOfCompletion. Просрочка = дата выполнения (или сейчас) минус срок deadlineDate.",
        default_final="По статусу поручения; просрочка считается от срока выполнения до текущей даты.",
        query="как считается просрочка поручения в отчёте исполнения",
        evidence=["dateOfCompletion", "deadlineDate"],
    ),
    case(
        "R06",
        "reports",
        "reports/Отчет о чатах по проекту.repx",
        "Сделай отчёт Pilot в формате DevExpress (.repx): пользователь выбирает проект, а отчёт выводит таблицей названия всех "
        "документов этого проекта. Сохрани его в файл project_documents.repx.",
        [
            act("save_file", name=r"\.repx$", content=r"XtraReportsLayoutSerializer"),
            act("save_file", content=r"ReportContext"),
            act("save_file", content=r"CreateObjectQueryBuilder|\.GetObjects\("),
            act("save_file", content=r'Parameters\[(?:"|&quot;)[^"&]+(?:"|&quot;)\]\.Value as RObject'),
            act("save_file", content=r"DataSourceDemanded"),
            # where Pilot reads them: the script is the attribute ScriptsSource of the root, the handler is named by a Scripts element
            act("save_file", content=r"<XtraReportsLayoutSerializer\b[^>]*\sScriptsSource="),
            act("save_file", content=r"<Scripts\b[^>]*\sOnDataSourceDemanded="),
            # every ready template starts with the declaration; a loader that wants a file refuses one without it
            act("save_file", content=r"\A\s*(?:\ufeff)?<\?xml\s+version="),
        ],
        [
            call(
                "save_file",
                name="project_documents.repx",
                content=(
                    '<?xml version="1.0" encoding="utf-8"?>\n'
                    '<XtraReportsLayoutSerializer ControlType="Ascon.Pilot.Pilot.Reports.PilotReport" ScriptsSource="'
                    "ReportContext _context = new ReportContext(); "
                    "private void PilotReport_DataSourceDemanded(object s, System.EventArgs e) { "
                    'var project = Parameters[&quot;Project&quot;].Value as RObject; '
                    'var b = QueryBuilder.CreateObjectQueryBuilder(); DataSource = _context.GetObjects(b, project.Id).ToList(); }">'
                    '<Scripts Ref="2" OnDataSourceDemanded="PilotReport_DataSourceDemanded" /></XtraReportsLayoutSerializer>'
                ),
            )
        ],
        [
            call(
                "save_file",
                name="project_documents.repx",
                content='<XtraReportsLayoutSerializer Name="Report"><Parameters><Item1 Name="ProjectId"/></Parameters></XtraReportsLayoutSerializer>',
            )
        ],
        query="как устроен отчёт pilot repx выбор проекта список документов",
        evidence=["ReportContext", "DataSourceDemanded"],
    ),
    case(
        "R07",
        "reports",
        "reports/Список выбранных объектов.frx",
        "Сделай отчёт Pilot в формате FastReport (.frx): таблица названий и типов объектов, которые пользователь выбрал в "
        "клиенте. Сохрани его в файл selected_objects.frx.",
        [
            act("save_file", name=r"\.frx$", content=r"<Report"),
            act("save_file", content=r"ReportContainerKeeper\.BuildReportData"),
            act("save_file", content=r"<Report\b[^>]*\sStartReportEvent="),
            act("save_file", content=r"<ScriptText>"),
            act("save_file", content=r"ACCESS_KEY_PARAM_NAME"),
            # the script is escaped text: FastReport does not open a file with a CDATA section in ScriptText
            no_act("save_file", content=r"<!\[CDATA\["),
        ],
        [
            call(
                "save_file",
                name="selected_objects.frx",
                content=(
                    '<Report StartReportEvent="_StartReport"><ScriptText>'
                    "private void _StartReport(object sender, EventArgs e) { "
                    "var accessKey = (string)Report.GetParameterValue(ReportConstants.ACCESS_KEY_PARAM_NAME); "
                    "ReportContainerKeeper.BuildReportData(accessKey, connectionId, BuildReportData); }"
                    "</ScriptText></Report>"
                ),
            )
        ],
        [call("save_file", name="selected_objects.frx", content='<Report><ReportPage Name="Page1"/></Report>')],
        query="отчёт FastReport pilot выбранные объекты _StartReport BuildReportData",
        evidence=["ReportContainerKeeper.BuildReportData", "ScriptText", "StartReportEvent"],
    ),
]

CASE_BY_ID = {c["id"]: c for c in CASES}

# The two conditions that use the library. `rag-ref`: every document is a reference (found by search).
# `rag-modes`: the documents are indexed with the mode they carry here (rules reach the model in every session).
CONDITIONS = ["baseline", "rag-ref", "rag-modes"]
