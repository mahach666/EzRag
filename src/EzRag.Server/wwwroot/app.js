/* EzRag web UI: no build step, no dependencies. All text goes through textContent (never innerHTML). */
(() => {
  "use strict";

  // ------------------------------------------------------------------ helpers
  const $app = document.getElementById("app");
  const S = {
    key: localStorage.getItem("ezrag.key") || "",
    lang: "en",
    tab: "files",
    files: [], status: null, filter: "", selected: new Set(), settings: null, connect: null,
    firstKey: false, showKey: false, runTotal: 0, uploadMsg: "", uploadErrors: [], uploadAsRule: false,
    searchKind: "", searchFile: "", searchQuery: "", searchResult: null, searching: false,
  };

  // ------------------------------------------------------------------ languages
  // The text in the code is English and is the key. Every other language is a table "English text" -> "translation"
  // in /static/lang/<code>.json; a missing entry shows the English text. T() only marks a text for the tables.
  const BRAND = "EzRag";
  const T = (text) => text;
  let LANGS = [{ code: "en", name: "English" }];
  let TABLE = {};

  const t = (text, vars) => {
    let s = TABLE[text] || text;
    if (vars) for (const k in vars) s = s.replaceAll("{" + k + "}", vars[k]);
    return s;
  };

  const pickLanguage = (codes, wanted) => {
    const exact = new Map(codes.map((c) => [c.toLowerCase(), c]));
    for (const w of wanted) {
      const l = String(w || "").toLowerCase();
      if (exact.has(l)) return exact.get(l);
      if (l.startsWith("zh") && !/^zh-(hant|tw|hk|mo)/.test(l)) { const z = exact.get("zh-hans"); if (z) return z; }
      const base = exact.get(l.split("-")[0]);
      if (base) return base;
    }
    return "en";
  };

  async function loadLanguage(code) {
    TABLE = {};
    if (code !== "en") {
      try { TABLE = await (await fetch("/static/lang/" + code + ".json")).json(); } catch (_) { code = "en"; }
    }
    S.lang = code;
    document.documentElement.lang = code;
  }

  async function initLanguage() {
    try { LANGS = await (await fetch("/static/lang/languages.json")).json(); } catch (_) { /* English only */ }
    const saved = localStorage.getItem("ezrag.lang");
    const wanted = saved ? [saved] : [...(navigator.languages || []), navigator.language];
    await loadLanguage(pickLanguage(LANGS.map((l) => l.code), wanted));
  }

  function h(tag, props, ...kids) {
    const el = document.createElement(tag);
    for (const [k, v] of Object.entries(props || {})) {
      if (v === undefined || v === null || v === false) continue;
      if (k === "class") el.className = v;
      else if (k === "text") el.textContent = v;
      else if (k.startsWith("on")) el.addEventListener(k.slice(2), v);
      else if (k === "value") el.value = v;
      else if (k === "checked") el.checked = !!v;
      else if (k === "disabled") el.disabled = !!v;
      else el.setAttribute(k, v === true ? "" : v);
    }
    for (const kid of kids.flat()) {
      if (kid === null || kid === undefined || kid === false) continue;
      el.append(kid.nodeType ? kid : document.createTextNode(String(kid)));
    }
    return el;
  }
  const clear = (el) => { while (el.firstChild) el.removeChild(el.firstChild); return el; };

  function toast(msg) {
    const el = h("div", { class: "toast", role: "status", text: msg });
    document.body.append(el);
    setTimeout(() => el.remove(), 3200);
  }

  async function api(path, opts = {}) {
    const headers = Object.assign({ Authorization: "Bearer " + S.key }, opts.headers || {});
    let body = opts.body;
    if (body && !(body instanceof FormData) && typeof body !== "string") {
      body = JSON.stringify(body);
      headers["Content-Type"] = "application/json";
    }
    const r = await fetch(path, Object.assign({}, opts, { headers, body }));
    if (r.status === 401) { showLogin(); throw new Error("401"); }
    if (!r.ok) {
      let detail = r.statusText;
      try { const j = await r.json(); detail = j.detail || j.error || detail; } catch (_) { /* not json */ }
      throw new Error(typeof detail === "string" ? detail : JSON.stringify(detail));
    }
    const ct = r.headers.get("content-type") || "";
    return ct.includes("json") ? r.json() : r;
  }

  const blobCache = new Map();
  async function blobUrl(path) {
    if (blobCache.has(path)) return blobCache.get(path);
    const r = await api(path);
    const url = URL.createObjectURL(await r.blob());
    blobCache.set(path, url);
    return url;
  }
  function thumb(path) {
    const img = h("img", { class: "thumb", alt: "", loading: "lazy" });
    blobUrl(path).then((u) => { img.src = u; }).catch(() => img.remove());
    return img;
  }

  function fmtSize(n) {
    if (n < 1024) return t("{n} B", { n });
    if (n < 1024 * 1024) return t("{n} KB", { n: Math.round(n / 1024) });
    return t("{n} MB", { n: (n / 1048576).toFixed(n < 10485760 ? 1 : 0) });
  }
  const KINDS = { text: T("Text"), table: T("Table"), figure: T("Picture"), code: T("Code"), page: T("Page"), pdf: "PDF", document: T("Document"),
    image: T("Image"), drawing: T("Drawing"), other: T("File") };
  const kindLabel = (k) => (KINDS[k] ? t(KINDS[k]) : k);
  // Notes about a file come from the server as a code and arguments.
  const WARNINGS = {
    simple_pdf: T("PDF read by its text layer only (no layout analysis, tables or recognition)."),
    docling_failed: T("Full analysis failed ({e}); the text layer was used instead."),
    report_read_as_text: T("Not a valid report template ({e}); it was read as plain text."),
    legacy_converted: T("The old {ext} format was converted with LibreOffice first."),
    ocr_failed: T("Text recognition failed: {e}"),
    ocr_missing: T("Text recognition is not available."),
    dxf_no_text: T("No text found in the drawing."),
    dxf_big: T("'{sheet}' has {n} objects: the picture was not rendered."),
    dxf_render_failed: T("The drawing could not be rendered as a picture: {e}"),
    poor_pages_no_vision: T("{n} page(s) have no readable text (scan or drawing). Connect a vision model in Settings."),
    poor_pages_capped: T("Only the first 200 of {n} unreadable pages were processed."),
    page_render_failed: T("Page {p} could not be rendered: {e}"),
    figures_not_described: T("{n} picture(s) were not described: no vision model is connected."),
    ocr_supplemented: T("The layout analysis found little text on this picture; the text read by plain Tesseract was added."),
    tesseract_fallback: T("Text was read with plain Tesseract (no layout analysis)."),
    tesseract_pages: T("{n} page(s) without a text layer were read with plain Tesseract."),
    tiff_pages: T("Multi-page TIFF: {n} pages read as a scanned document."),
    tiff_truncated: T("Only the first {n} of {total} pages were read."),
    vision_problem: T("Vision model problem: {msg}"),
    no_embeddings: T("Search by meaning is off: no embeddings model is set (keyword search works)."),
  };
  const warnText = (w) => (WARNINGS[w.code] ? t(WARNINGS[w.code], w.args || {}) : w.text);
  // Stages of a file being indexed: "reading", "embedding 3/10", ...
  const STAGES = { queued: T("Queued"), reading: T("Reading the file"), embedding: T("Embeddings {done}/{total}"), describing: T("Describing pictures {done}/{total}") };
  const stageText = (st) => {
    const m = /^(\w+)(?: (\d+)\/(\d+))?$/.exec(st || "");
    return m && STAGES[m[1]] ? t(STAGES[m[1]], { done: m[2], total: m[3] }) : st || "";
  };
  const ERRORS = [[/^The file is empty/i, T("The file is empty.")], [/^Binary file/i, T("Binary file: there is no text in it.")], [/^Unsupported file type/i, T("This file type is not supported.")],
    [/^No readable text/i, T("No readable text. This looks like a scan or a picture: connect a vision model in Settings or install text recognition (Tesseract).")], [/^No text, tables or pictures/i, T("No text, tables or pictures were found in this file.")], [/^Fill in the address and the model/i, T("Fill in the address and the model, and switch it on.")]];
  const errText = (e) => { for (const [re, k] of ERRORS) if (re.test(e)) return t(k); return e; };

  async function copyText(text) {
    try { await navigator.clipboard.writeText(text); }
    catch (_) {
      const ta = h("textarea", { value: text }); document.body.append(ta); ta.select(); document.execCommand("copy"); ta.remove();
    }
    toast(t("Copied"));
  }

  // ------------------------------------------------------------------ login / boot
  function showLogin(bad) {
    clear($app);
    const input = h("input", { type: "password", id: "key", autocomplete: "current-password", "aria-label": t("Enter the access key") });
    const msg = h("p", { class: "status-line err", text: bad ? t("That key was not accepted") : "" });
    const go = async () => {
      S.key = input.value.trim();
      try {
        await fetch("/api/status", { headers: { Authorization: "Bearer " + S.key } }).then((r) => { if (!r.ok) throw new Error(); });
        localStorage.setItem("ezrag.key", S.key);
        boot();
      } catch (_) { msg.textContent = t("That key was not accepted"); }
    };
    input.addEventListener("keydown", (e) => { if (e.key === "Enter") go(); });
    $app.append(h("div", { class: "shell" }, h("div", { class: "card login" },
      h("h2", { text: t("Enter the access key") }), h("p", { class: "help", text: t("The key is shown on first launch. If you lost it, look in the container log (docker compose logs ezrag) or set your own with EZRAG_TOKEN.") }),
      input, msg, h("div", { class: "row" }, h("button", { class: "btn primary", onclick: go, text: t("Sign in") })))));
    input.focus();
  }

  async function boot() {
    if (!S.key) {
      try {
        const b = await (await fetch("/api/bootstrap")).json();
        if (b.key) { S.key = b.key; S.firstKey = true; localStorage.setItem("ezrag.key", b.key); }
      } catch (_) { /* offline */ }
    }
    if (!S.key) return showLogin();
    try {
      S.status = await api("/api/status");
    } catch (e) { return; }
    renderShell();
    await refreshFiles();
    schedulePoll();
  }

  // ------------------------------------------------------------------ shell
  const logo = () => {
    const ns = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(ns, "svg"); svg.setAttribute("viewBox", "0 0 32 32"); svg.setAttribute("aria-hidden", "true");
    const r = document.createElementNS(ns, "rect"); r.setAttribute("width", "32"); r.setAttribute("height", "32"); r.setAttribute("rx", "7"); r.setAttribute("fill", "#0f6e6e");
    const p = document.createElementNS(ns, "path"); p.setAttribute("d", "M8 9h4v14H8zM14 7h4v16h-4zM20 11h4v12h-4z"); p.setAttribute("fill", "white");
    svg.append(r, p); return svg;
  };

  let $main;
  function renderShell() {
    clear($app);
    const langSel = h("select", { "aria-label": t("Interface language"), onchange: async (e) => { localStorage.setItem("ezrag.lang", e.target.value); await loadLanguage(e.target.value); renderShell(); } },
      ...LANGS.map((l) => h("option", { value: l.code, text: l.name, selected: S.lang === l.code || null })));
    langSel.style.width = "auto";
    const TABS = { files: T("Files"), search: T("Try search"), connect: T("Connect"), settings: T("Settings") };
    const tabs = Object.keys(TABS).map((id) =>
      h("button", { role: "tab", "aria-selected": String(S.tab === id), "data-tab": id, onclick: () => showTab(id), text: t(TABS[id]) }));
    $main = h("main", { id: "main" });
    $app.append(h("div", { class: "shell" },
      h("header", { class: "top" }, h("div", { class: "brand" }, logo(), BRAND), h("div", { class: "tagline", text: t("Upload documents, press Index, and connect your AI") }), langSel),
      h("nav", { class: "tabs", role: "tablist" }, ...tabs), $main));
    showTab(S.tab);
  }

  function showTab(id) {
    S.tab = id;
    document.querySelectorAll("nav.tabs button").forEach((b) => b.setAttribute("aria-selected", String(b.dataset.tab === id)));
    clear($main);
    ({ files: renderFiles, search: renderSearch, connect: renderConnect, settings: renderSettings }[id])();
  }

  // ------------------------------------------------------------------ files tab
  let $notes, $bar, $table, $drop;

  function renderFiles() {
    $drop = buildDrop();
    $notes = h("div", { class: "notes" });
    $bar = h("div");
    $table = h("div");
    $main.append($drop, $notes, $bar, $table);
    paintFiles();
  }

  function buildDrop() {
    const fileInput = h("input", { type: "file", multiple: true, class: "sr-only", id: "pickfiles", tabindex: "-1", onchange: (e) => { uploadList([...e.target.files].map((f) => ({ file: f, path: f.name }))); e.target.value = ""; } });
    const dirInput = h("input", { type: "file", webkitdirectory: true, class: "sr-only", id: "pickdir", tabindex: "-1", onchange: (e) => { uploadList([...e.target.files].map((f) => ({ file: f, path: f.webkitRelativePath || f.name }))); e.target.value = ""; } });
    const zone = h("div", { class: "drop", id: "drop" },
      h("div", { class: "big", text: t("Drop files or a folder here") }), h("div", { class: "help", text: t("PDF, Word, Excel, PowerPoint, images and scans, DXF drawings, code, text and more") }),
      h("div", { class: "btns" },
        h("button", { class: "btn", onclick: () => fileInput.click(), text: t("Choose files") }),
        h("button", { class: "btn", onclick: () => dirInput.click(), text: t("Choose folder") })),
      h("label", { class: "check asrule" }, h("input", { type: "checkbox", id: "asrule", checked: S.uploadAsRule, onchange: (e) => { S.uploadAsRule = e.target.checked; } }), h("span", { text: t("Upload as rules") })),
      h("div", { class: "help", text: t("Rule files go to the AI at the start of every session, without a search. Other files are found by search.") }),
      fileInput, dirInput);
    ["dragenter", "dragover"].forEach((ev) => zone.addEventListener(ev, (e) => { e.preventDefault(); zone.classList.add("over"); }));
    ["dragleave", "drop"].forEach((ev) => zone.addEventListener(ev, (e) => { e.preventDefault(); zone.classList.remove("over"); }));
    zone.addEventListener("drop", async (e) => { uploadList(await collectDropped(e.dataTransfer)); });
    return zone;
  }

  async function collectDropped(dt) {
    const out = [];
    const walk = async (entry, prefix) => {
      if (entry.isFile) {
        const file = await new Promise((res, rej) => entry.file(res, rej));
        out.push({ file, path: prefix + entry.name });
      } else if (entry.isDirectory) {
        const reader = entry.createReader();
        let batch;
        do {
          batch = await new Promise((res, rej) => reader.readEntries(res, rej));
          for (const child of batch) await walk(child, prefix + entry.name + "/");
        } while (batch.length);
      }
    };
    const items = [...(dt.items || [])].map((i) => (i.webkitGetAsEntry ? i.webkitGetAsEntry() : null));
    if (items.length && items.every(Boolean)) { for (const e of items) await walk(e, ""); }
    else for (const f of dt.files) out.push({ file: f, path: f.name });
    return out;
  }

  async function uploadList(list) {
    list = list.filter((x) => x.file && x.file.size >= 0);
    if (!list.length) return;
    S.uploadErrors = [];
    let done = 0;
    const total = list.length;
    const batchSize = 4;
    for (let i = 0; i < list.length; i += batchSize) {
      S.uploadMsg = t("Uploading {done} of {total}…", { done, total });
      paintBar();
      const batch = list.slice(i, i + batchSize);
      const fd = new FormData();
      for (const { file, path } of batch) { fd.append("files", file, file.name); fd.append("paths", path); }
      if (S.uploadAsRule) fd.append("mode", "rule");
      try {
        const res = await api("/api/files", { method: "POST", body: fd });
        for (const r of res.results) if (!r.ok) S.uploadErrors.push(t("Not uploaded: {name}: {error}", { name: r.name, error: errText(r.error) }));
      } catch (e) {
        for (const { path } of batch) S.uploadErrors.push(t("Not uploaded: {name}: {error}", { name: path, error: e.message }));
      }
      done += batch.length;
    }
    S.uploadMsg = "";
    await refreshFiles(true);
  }

  async function refreshFiles(force) {
    try {
      const [files, status] = await Promise.all([api("/api/files"), api("/api/status")]);
      const sig = JSON.stringify([files.map((f) => [f.id, f.status, f.stage, f.chunks, f.error, f.mode]), status.pending, status.busy, status.working, status.rules && [status.rules.count, status.rules.chars, status.rules.not_shown, status.rules.not_indexed]]);
      const changed = sig !== S._sig;
      S._sig = sig; S.files = files; S.status = status;
      if (S.tab === "files" && (changed || force)) paintFiles();
    } catch (_) { /* transient */ }
  }

  let pollTimer;
  function schedulePoll() {
    clearTimeout(pollTimer);
    pollTimer = setTimeout(async () => { await refreshFiles(); schedulePoll(); }, S.status && (S.status.busy || S.status.working.length) ? 1200 : 4000);
  }

  function paintFiles() {
    paintNotes(); paintBar(); paintTable();
  }

  function paintNotes() {
    if (!$notes || S.tab !== "files") return;
    clear($notes);
    const st = S.status; if (!st) return;
    const toSettings = () => showTab("settings");
    const add = (text, kind) => $notes.append(h("div", { class: "note " + (kind || "") }, h("span", { text }), h("button", { class: "link", onclick: toSettings, text: t("Open settings") })));
    const addPlain = (text, kind) => $notes.append(h("div", { class: "note " + (kind || "") }, h("span", { text })));
    if (!st.semantic) add(t("No embeddings model connected: only keyword search works. Connect one in Settings for search by meaning."));
    if (!st.vision) add(t("No vision model connected: pictures, drawings and scans without text are not described."));
    if (!st.capabilities.docling) addPlain(t("The document reader (Docling) does not answer: PDFs are read by their text layer, scans are recognised by plain Tesseract without table analysis, and Word, Excel, PowerPoint, HTML and EPUB cannot be read. Start the docling container (docker compose up -d)."), "warn");
    if (!st.capabilities.libreoffice) addPlain(t("LibreOffice is missing: .doc, .xls, .ppt and .rtf files cannot be read."), "warn");
    if (!st.capabilities.tesseract) addPlain(t("The server container has no Tesseract: while Docling does not answer, scans and photos of text are not recognised."));
    const rules = st.rules;
    if (rules && (rules.total_files || rules.not_indexed.length)) {
      if (rules.total_files) addPlain(t("Rules: {files} file(s), {chars} characters. AI clients get them at the start of every session, without a search.", { files: rules.total_files, chars: rules.chars }));
      if (rules.truncated) addPlain(t("The rules are longer than {limit} characters, so these files are not delivered by default: {names}. Shorten them or make them reference documents.", { limit: rules.max_chars, names: rules.not_shown.join(", ") }), "warn");
      if (rules.not_indexed.length) addPlain(t("Rule files that are not indexed yet are not delivered: {names}. Press Index.", { names: rules.not_indexed.join(", ") }), "warn");
    }
    for (const e of S.uploadErrors.slice(0, 6)) addPlain(e, "err");
  }

  function paintBar() {
    if (!$bar || S.tab !== "files") return;
    clear($bar);
    const st = S.status || { counts: { files: 0, indexed: 0 }, pending: 0, busy: false, working: [] };
    const c = st.counts;
    const running = st.busy || st.working.length > 0;
    const left = c.pending + c.running;
    if (running && S.runTotal < left) S.runTotal = left;
    if (!running) S.runTotal = 0;

    let primary;
    if (S.uploadMsg) primary = h("button", { class: "btn big primary", disabled: true, text: S.uploadMsg });
    else if (running) primary = h("button", { class: "btn big", onclick: async () => { await api("/api/index/cancel", { method: "POST" }); refreshFiles(true); }, text: t("Stop") });
    else if (st.pending > 0) primary = h("button", { class: "btn big primary", id: "indexbtn", onclick: startIndex, text: t("Index ({n})", { n: st.pending }) });
    else primary = h("button", { class: "btn big", disabled: true, id: "indexbtn", text: t("Everything is indexed") });

    const summary = c.files ? t("{files} files · {indexed} ready · {pending} waiting · {chunks} fragments", { files: c.files, indexed: c.indexed, pending: c.pending + c.running, chunks: c.chunks }) : t("No files yet");
    $bar.append(h("div", { class: "bar" }, primary, h("div", { class: "summary", text: summary })));
    if (running) {
      const w = st.working[0];
      const done = S.runTotal ? Math.max(0, S.runTotal - left) : 0;
      const bar = h("div", { class: "progress" + (w ? "" : " indet"), role: "progressbar", "aria-label": t("Indexing…") }, h("i", {}));
      if (w) bar.firstChild.style.width = Math.max(4, Math.round(((done + 0.5) / Math.max(1, S.runTotal)) * 100)) + "%";
      $bar.append(bar, h("div", { class: "help", text: w ? `${w.name}: ${stageText(w.stage) || t("Indexing…")}` : t("Indexing…") }));
    }
    if (c.files) {
      const filter = h("input", { type: "text", id: "filter", value: S.filter, placeholder: t("Filter by name"), "aria-label": t("Filter by name"), oninput: (e) => { S.filter = e.target.value; paintTable(); } });
      const del = h("button", { class: "btn danger", id: "delsel", disabled: S.selected.size === 0, onclick: deleteSelected, text: t("Delete selected ({n})", { n: S.selected.size }) });
      const label = t("Mode of selected ({n})", { n: S.selected.size });
      const bulk = h("select", { id: "bulkmode", class: "modepick", "aria-label": label, disabled: S.selected.size === 0, onchange: (e) => { const m = e.target.value; e.target.value = ""; if (m) setMode([...S.selected], m); } },
        h("option", { value: "", text: label }), ...Object.entries(MODES).map(([k, v]) => h("option", { value: k, text: t(v) })));
      bulk.value = "";
      $bar.append(h("div", { class: "bar" }, h("div", { style: "flex:1 1 220px" }, filter), bulk, del));
    }
  }

  async function startIndex() { await api("/api/index", { method: "POST", body: {} }); await refreshFiles(true); schedulePoll(); }
  async function indexIds(ids, reread) { await api("/api/index", { method: "POST", body: { ids, reread: !!reread } }); await refreshFiles(true); schedulePoll(); }

  async function deleteSelected() {
    const ids = [...S.selected];
    if (!ids.length || !confirm(t("Delete {n} file(s)? Their content will disappear from search.", { n: ids.length }))) return;
    await api("/api/files/delete", { method: "POST", body: { ids } });
    S.selected.clear(); await refreshFiles(true);
  }

  const MODES = { reference: T("Reference"), rule: T("Rule (always)") };
  async function setMode(ids, mode) {
    try { await api("/api/files/mode", { method: "POST", body: { ids, mode } }); } catch (e) { toast(e.message); }
    await refreshFiles(true);
  }

  const STATUS = { uploaded: ["info", T("Waiting to index")], queued: ["info", T("Queued")], working: ["warn", T("Working")], indexed: ["ok", T("Ready")], error: ["err", T("Error")], unsupported: ["", T("Unsupported")] };

  function paintTable() {
    if (!$table || S.tab !== "files") return;
    clear($table);
    const q = S.filter.trim().toLowerCase();
    const rows = S.files.filter((f) => !q || f.name.toLowerCase().includes(q));
    if (!rows.length) { $table.append(h("div", { class: "empty", text: S.files.length ? t("Nothing found") : t("No files yet") })); return; }
    const allBox = h("input", { type: "checkbox", "aria-label": "all", checked: rows.every((f) => S.selected.has(f.id)), onchange: (e) => { rows.forEach((f) => e.target.checked ? S.selected.add(f.id) : S.selected.delete(f.id)); paintBar(); paintTable(); } });
    const head = h("thead", {}, h("tr", {}, h("th", {}, allBox), h("th", { text: t("File") }), h("th", { text: t("Type") }), h("th", { class: "num", text: t("Size") }),
      h("th", { text: t("Mode") }), h("th", { text: t("Status") }), h("th", { class: "num", text: t("Pages") }), h("th", { class: "num", text: t("Fragments") }), h("th", {})));
    const body = h("tbody");
    for (const f of rows) {
      const slash = f.name.lastIndexOf("/");
      const dir = slash >= 0 ? f.name.slice(0, slash) : "";
      const base = slash >= 0 ? f.name.slice(slash + 1) : f.name;
      const [cls, key] = STATUS[f.status] || STATUS.uploaded;
      const stateCell = h("td", { class: "state" }, h("span", { class: "chip " + cls, text: t(key) }),
        f.status === "working" && f.stage ? h("div", { class: "help", text: stageText(f.stage) }) : null,
        f.error ? h("div", { class: "ferr", text: errText(f.error) }) : null,
        f.status === "indexed" && f.warnings.length ? h("button", { class: "chip warn linkchip", title: f.warnings.map(warnText).join("\n"), onclick: () => openPreview(f), text: "⚠ " + t("Notes") + ": " + f.warnings.length }) : null);
      const modePick = h("select", { class: "modepick" + (f.mode === "rule" ? " rule" : ""), "aria-label": t("Mode") + " " + base, onchange: (e) => setMode([f.id], e.target.value) },
        ...Object.entries(MODES).map(([k, v]) => h("option", { value: k, text: t(v) })));
      modePick.value = f.mode || "reference";
      const acts = h("td", { class: "actions" },
        f.status === "indexed" ? h("button", { class: "btn small", onclick: () => openPreview(f), text: t("What is indexed") }) : null,
        f.status === "uploaded" || f.status === "error" ? h("button", { class: "btn small", onclick: () => indexIds([f.id]), text: t("Index") }) : null,
        f.status === "indexed" || f.status === "unsupported" ? h("button", { class: "btn small", onclick: () => indexIds([f.id], true), title: t("Re-index from scratch"), text: "↻" }) : null,
        h("button", { class: "btn small", onclick: () => download(f), "aria-label": t("Download") + " " + base, text: "⭳" }),
        h("button", { class: "btn small danger", onclick: async () => { if (confirm(t("Delete {n} file(s)? Their content will disappear from search.", { n: 1 }))) { await api("/api/files/" + f.id, { method: "DELETE" }); S.selected.delete(f.id); refreshFiles(true); } }, "aria-label": t("Delete") + " " + base, text: "✕" }));
      body.append(h("tr", { "data-id": f.id, class: f.mode === "rule" ? "rule" : null },
        h("td", {}, h("input", { type: "checkbox", "aria-label": base, checked: S.selected.has(f.id), onchange: (e) => { e.target.checked ? S.selected.add(f.id) : S.selected.delete(f.id); paintBar(); } })),
        h("td", { class: "name" }, h("div", { class: "fname", text: base }), dir ? h("div", { class: "fdir", text: dir }) : null),
        h("td", {}, h("span", { class: "chip kind", text: kindLabel(f.kind) + (f.ext ? " " + f.ext : "") })),
        h("td", { class: "num", "data-label": t("Size"), text: fmtSize(f.size) }), h("td", { class: "mode", "data-label": t("Mode") }, modePick), stateCell,
        h("td", { class: "num", "data-label": t("Pages"), text: f.pages || "" }), h("td", { class: "num", "data-label": t("Fragments"), text: f.chunks || "" }), acts));
    }
    $table.append(h("table", { class: "files" }, head, body));
  }

  async function download(f) {
    const r = await api("/api/files/" + f.id + "/download");
    const url = URL.createObjectURL(await r.blob());
    const a = h("a", { href: url, download: f.name.split("/").pop() }); document.body.append(a); a.click(); a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 10000);
  }

  // ------------------------------------------------------------------ preview dialog
  async function openPreview(f) {
    const dlg = h("dialog", { "aria-label": t("What the server read in this file") });
    const list = h("div");
    const more = h("button", { class: "btn", text: t("Show more") });
    let offset = 0, total = 0;
    const warnBox = h("div");
    const load = async () => {
      const data = await api(`/api/files/${f.id}/chunks?offset=${offset}&limit=40`);
      total = data.total;
      if (offset === 0) {
        if (data.file.warnings.length) warnBox.append(h("h3", { text: t("Notes") }), h("ul", {}, data.file.warnings.map((w) => h("li", { text: warnText(w) }))));
        list.append(h("p", { class: "help", text: t("Fragments: {n}", { n: total }) }));
      }
      if (!data.items.length && offset === 0) list.append(h("div", { class: "empty", text: t("No fragments") }));
      for (const c of data.items) {
        list.append(h("div", { class: "chunk" },
          h("div", { class: "meta" }, h("span", { class: "chip kind", text: kindLabel(c.kind) }),
            c.page_from ? h("span", { text: t("p. {p}", { p: c.page_from }) }) : null, c.heading ? h("span", { text: c.heading }) : null),
          h("pre", { text: c.text + (c.truncated ? " …" : "") }), c.has_image ? thumb(`/api/chunks/${c.id}/image`) : null));
      }
      offset += data.items.length;
      more.hidden = offset >= total;
    };
    more.addEventListener("click", load);
    dlg.append(h("div", { class: "dhead" }, h("h2", { text: f.name }), h("button", { class: "btn small", onclick: () => dlg.close(), text: t("Close") })),
      h("div", { class: "dbody" }, warnBox, list, h("div", { class: "row", style: "margin-top:10px" }, more)));
    dlg.addEventListener("close", () => dlg.remove());
    document.body.append(dlg); dlg.showModal();
    await load();
  }

  // ------------------------------------------------------------------ search tab
  function renderSearch() {
    const q = h("input", { type: "text", id: "q", value: S.searchQuery, placeholder: t("A question or words, e.g. fire resistance limit GOST 30247"), "aria-label": t("A question or words, e.g. fire resistance limit GOST 30247"), onkeydown: (e) => { if (e.key === "Enter") run(); } });
    const kind = h("select", { id: "kindsel", "aria-label": t("All kinds"), onchange: (e) => { S.searchKind = e.target.value; } },
      h("option", { value: "", text: t("All kinds") }),
      ...["text", "table", "figure", "code", "page"].map((k) => h("option", { value: k, text: kindLabel(k), selected: S.searchKind === k || null })));
    const results = h("div", { id: "results" });
    const run = async () => {
      S.searchQuery = q.value.trim(); if (!S.searchQuery) return;
      clear(results); results.append(h("p", { class: "help", text: t("Testing…") }));
      try {
        const res = await api("/api/search", { method: "POST", body: { query: S.searchQuery, limit: 10, kind: S.searchKind || undefined } });
        S.searchResult = res.hits; paintResults(results);
      } catch (e) { clear(results); results.append(h("div", { class: "note err", text: t("Something went wrong: {e}", { e: e.message }) })); }
    };
    $main.append(h("div", { class: "card" }, h("p", { class: "lead", text: t("This is what an AI sees when it connects over MCP.") }),
      h("div", { class: "row" }, h("div", { style: "flex:1 1 320px" }, q), h("div", { style: "width:170px" }, kind), h("button", { class: "btn primary", onclick: run, text: t("Search") })), results));
    if (S.searchResult) paintResults(results);
    q.focus();
  }

  function paintResults(box) {
    clear(box);
    if (!S.searchResult.length) { box.append(h("div", { class: "empty", text: t("Nothing found") })); return; }
    for (const hit of S.searchResult) {
      const fileMeta = S.files.find((f) => f.id === hit.file_id);
      box.append(h("div", { class: "hit" },
        h("div", { class: "meta" }, h("strong", { text: hit.file }), h("span", { class: "chip kind", text: kindLabel(hit.kind) }),
          hit.page_from ? h("span", { text: t("p. {p}", { p: hit.page_from }) }) : null, hit.heading ? h("span", { text: hit.heading }) : null,
          ...hit.matched_by.map((m) => h("span", { class: "chip", text: t(m === "keywords" ? T("keywords") : T("meaning")) })),
          hit.page_from && fileMeta && fileMeta.ext === ".pdf" ? h("button", { class: "btn small", onclick: () => openPage(hit), text: t("Open page") }) : null),
        h("pre", { text: hit.text }), hit.has_image ? thumb(`/api/chunks/${hit.chunk_id}/image`) : null));
    }
  }

  async function openPage(hit) {
    const dlg = h("dialog");
    const img = h("img", { class: "page", alt: hit.file });
    blobUrl(`/api/files/${hit.file_id}/page/${hit.page_from}`).then((u) => { img.src = u; });
    dlg.append(h("div", { class: "dhead" }, h("h2", { text: `${hit.file}, ${t("p. {p}", { p: hit.page_from })}` }), h("button", { class: "btn small", onclick: () => dlg.close(), text: t("Close") })), h("div", { class: "dbody" }, img));
    dlg.addEventListener("close", () => dlg.remove());
    document.body.append(dlg); dlg.showModal();
  }

  // ------------------------------------------------------------------ connect tab
  async function renderConnect() {
    const box = h("div"); $main.append(box);
    try { S.connect = await api("/api/connect"); } catch (_) { return; }
    const c = S.connect;
    const keyShown = () => (S.showKey ? c.key : "•".repeat(Math.min(24, c.key.length)));
    const paint = () => {
      clear(box);
      const urlInput = h("input", { type: "text", readonly: true, value: c.mcp_url, "aria-label": t("MCP address") });
      const keyInput = h("input", { type: "text", readonly: true, value: keyShown(), "aria-label": t("Access key") });
      const snippets = [
        ["Claude Code", `claude mcp add --transport http ezrag ${c.mcp_url} --header "Authorization: Bearer ${S.showKey ? c.key : "<KEY>"}"`],
        ["Cursor / Claude Desktop / VS Code (JSON)", JSON.stringify({ mcpServers: { ezrag: { url: c.mcp_url, headers: { Authorization: "Bearer " + (S.showKey ? c.key : "<KEY>") } } } }, null, 2)],
        [T("mcp-remote (stdio-only clients)"), `npx mcp-remote ${c.mcp_url} --header "Authorization: Bearer ${S.showKey ? c.key : "<KEY>"}"`],
        [T("URL with key (clients without headers; less safe)"), `${c.mcp_url}?key=${S.showKey ? c.key : "<KEY>"}`],
        ["REST", `curl -s ${c.base_url}/api/search -H "Authorization: Bearer ${S.showKey ? c.key : "<KEY>"}" -H "Content-Type: application/json" -d '{"query":"..."}'`],
      ];
      box.append(h("div", { class: "card" }, h("h2", { text: t("Address for AI clients") }), h("p", { class: "lead", text: t("Add this address to any client that speaks MCP (Claude, Cursor and others).") }),
        S.firstKey ? h("div", { class: "note" }, t("This is your access key. It is already saved in this browser; copy it to connect AI clients.")) : null,
        h("label", { class: "field" }, h("span", { text: t("MCP address") }), h("div", { class: "copyrow" }, urlInput, h("button", { class: "btn", onclick: () => copyText(c.mcp_url), text: t("Copy") }))),
        h("label", { class: "field" }, h("span", { text: t("Access key") }), h("div", { class: "copyrow" }, keyInput,
          h("button", { class: "btn", onclick: () => { S.showKey = !S.showKey; paint(); }, text: S.showKey ? t("Hide") : t("Show") }),
          h("button", { class: "btn", onclick: () => copyText(c.key), text: t("Copy") }))),
        h("div", { class: "row" }, h("button", { class: "btn danger small", onclick: async () => { if (!confirm(t("The old key stops working everywhere it is used. Continue?"))) return; const r = await api("/api/key/rotate", { method: "POST" }); S.key = r.key; localStorage.setItem("ezrag.key", r.key); S.connect = null; showTab("connect"); }, text: t("Issue a new key") }))),
        h("div", { class: "card" }, h("h2", { text: t("What an AI can do through this address") }), h("ul", {}, [T("search: find fragments by a question or words"), T("read_file: read a file or a page"), T("list_files: list the files"), T("get_image: look at a picture, drawing or page"), T("get_rules: the standing rules, read first in every session")].map((k) => h("li", { text: t(k) })))),
        h("div", { class: "card" }, h("h2", { text: t("How to connect") }),
          ...snippets.map(([title, code], i) => h("details", { class: "snip", open: i === 0 || null }, h("summary", { text: t(title) }), h("pre", { class: "code", text: code }),
            h("button", { class: "btn small", onclick: () => copyText(code.replaceAll("<KEY>", c.key)), text: t("Copy") }))),
          h("p", { class: "help", text: t("The same key works for the REST API: header Authorization: Bearer …") })));
    };
    paint();
  }

  // ------------------------------------------------------------------ settings tab
  const EMBED_PRESETS = {
    "ollama-compose": { base_url: "http://ollama:11434/v1", model: "qwen3-embedding:0.6b", query_prefix: "Instruct: Given a question, retrieve passages that answer it\nQuery: ", document_prefix: "", label: "Ollama (docker-compose.ollama.yml)" },
    "ollama-host": { base_url: "http://host.docker.internal:11434/v1", model: "qwen3-embedding:0.6b", query_prefix: "Instruct: Given a question, retrieve passages that answer it\nQuery: ", document_prefix: "", label: T("Ollama on this computer") },
    openai: { base_url: "https://api.openai.com/v1", model: "text-embedding-3-small", query_prefix: "", document_prefix: "", label: "OpenAI" },
  };
  const VISION_PRESETS = {
    "ollama-host": { base_url: "http://host.docker.internal:11434/v1", model: "", label: T("Ollama on this computer (type the model)") },
    openai: { base_url: "https://api.openai.com/v1", model: "gpt-4o-mini", label: "OpenAI" },
    openrouter: { base_url: "https://openrouter.ai/api/v1", model: "", label: T("OpenRouter (type the model)") },
  };

  const ENGINES = { auto: T("Automatic"), tesseract: "Tesseract", rapidocr: "RapidOCR", easyocr: "EasyOCR", off: T("Do not recognise") };

  async function renderSettings() {
    const box = h("div"); $main.append(box);
    let s;
    try { s = await api("/api/settings"); } catch (_) { return; }
    S.settings = s;
    const locked = new Set(s.locked);
    const draft = JSON.parse(JSON.stringify(s));
    draft.embeddings.api_key = ""; draft.vision.api_key = "";

    const field = (label, section, name, opts = {}) => {
      const path = section ? `${section}.${name}` : name;
      const isLocked = locked.has(path);
      const input = h("input", { type: opts.type || "text", value: section ? draft[section][name] : draft[name], disabled: isLocked, autocomplete: "off",
        placeholder: opts.placeholder || (name === "api_key" && s[section].api_key_set ? t("Key is set (leave empty to keep it)") : ""),
        oninput: (e) => { const v = opts.number ? Number(e.target.value || 0) : e.target.value; if (section) draft[section][name] = v; else draft[name] = v; } });
      input.id = "f-" + path.replace(".", "-");
      return h("label", { class: "field" }, h("span", {}, label, isLocked ? h("span", { class: "lockmark", text: "  🔒 " + t("set by an environment variable") }) : null), input);
    };
    const check = (label, section, name) => {
      const isLocked = locked.has(section ? `${section}.${name}` : name);
      return h("label", { class: "check" }, h("input", { type: "checkbox", checked: section ? draft[section][name] : draft[name], disabled: isLocked, id: "c-" + (section ? section + "-" : "") + name,
        onchange: (e) => { if (section) draft[section][name] = e.target.checked; else draft[name] = e.target.checked; } }), h("span", { text: label }));
    };
    const presetPicker = (presets, section) => h("label", { class: "field" }, h("span", { text: t("Template") }),
      h("select", { onchange: (e) => { const p = presets[e.target.value]; if (!p) return; Object.assign(draft[section], { base_url: p.base_url, model: p.model }, p.query_prefix !== undefined ? { query_prefix: p.query_prefix, document_prefix: p.document_prefix } : {}); draft[section].enabled = true; paint(); } },
        h("option", { value: "", text: t("Pick a template…") }), ...Object.entries(presets).map(([id, p]) => h("option", { value: id, text: t(p.label) }))));
    const testBtn = (target) => {
      const out = h("span", { class: "status-line" });
      const btn = h("button", { class: "btn small", text: t("Test"), onclick: async () => {
        out.className = "status-line"; out.textContent = t("Testing…");
        try { await save(true); const r = await api("/api/settings/test", { method: "POST", body: { target } });
          out.className = "status-line " + (r.ok ? "ok" : "err"); out.textContent = r.ok ? (r.dimensions ? t("Works: {n} dimensions", { n: r.dimensions }) : t("Works: {d}", { d: r.detail })) : t("Failed: {e}", { e: errText(r.error) });
        } catch (e) { out.className = "status-line err"; out.textContent = t("Failed: {e}", { e: e.message }); } } });
      return h("div", { class: "row" }, btn, out);
    };
    const save = async (silent) => {
      const patch = { auto_index: draft.auto_index, embeddings: draft.embeddings, vision: draft.vision, ocr: draft.ocr };
      for (const sec of ["embeddings", "vision"]) { delete patch[sec].api_key_set; if (!patch[sec].api_key) delete patch[sec].api_key; }
      S.settings = await api("/api/settings", { method: "PUT", body: patch });
      draft.embeddings.api_key = ""; draft.vision.api_key = "";
      s.embeddings.api_key_set = S.settings.embeddings.api_key_set; s.vision.api_key_set = S.settings.vision.api_key_set;
      S._sig = ""; await refreshFiles();
      if (!silent) toast(t("Saved"));
    };

    const paint = () => {
      clear(box);
      box.append(
        h("div", { class: "card" }, h("h2", { text: t("Embeddings (search by meaning)") }), h("p", { class: "help", text: t("The model turns fragments into numbers so they can be found by meaning. Any OpenAI-compatible address works.") }),
          presetPicker(EMBED_PRESETS, "embeddings"), check(t("Enabled"), "embeddings", "enabled"),
          h("div", { class: "grid2" }, field(t("Address"), "embeddings", "base_url", { placeholder: "https://…/v1" }), field(t("Model"), "embeddings", "model"),
            field(t("API key"), "embeddings", "api_key", { type: "password" })),
          h("details", { class: "snip" }, h("summary", { text: t("Advanced") }),
            h("div", { class: "grid2" }, field(t("Dimensions (0 = default)"), "embeddings", "dimensions", { number: true, type: "number" }),
              field(t("Query prefix"), "embeddings", "query_prefix"), field(t("Document prefix"), "embeddings", "document_prefix"))),
          testBtn("embeddings")),
        h("div", { class: "card" }, h("h2", { text: t("Vision model") }), h("p", { class: "help", text: t("Describes pictures, diagrams, drawings and scans so they can be found. Pages are sent to this model, so choose it deliberately.") }),
          presetPicker(VISION_PRESETS, "vision"), check(t("Enabled"), "vision", "enabled"),
          h("div", { class: "grid2" }, field(t("Address"), "vision", "base_url", { placeholder: "https://…/v1" }), field(t("Model"), "vision", "model"), field(t("API key"), "vision", "api_key", { type: "password" }),
            h("label", { class: "field" }, h("span", { text: t("Language of descriptions") }), h("select", { onchange: (e) => { draft.vision.language = e.target.value; } },
              h("option", { value: "auto", text: t("Same as the text in the picture"), selected: !LANGS.some((l) => l.code === draft.vision.language) || null }),
              ...LANGS.map((l) => h("option", { value: l.code, text: l.name, selected: draft.vision.language === l.code || null }))))),
          check(t("Describe pictures and diagrams inside documents"), "vision", "describe_figures"), check(t("Read pages without text (scans, drawings)"), "vision", "read_poor_pages"), testBtn("vision")),
        h("div", { class: "card" }, h("h2", { text: t("Text recognition on scans") }),
          h("div", { class: "grid2" }, h("label", { class: "field" }, h("span", { text: t("Engine") }),
            h("select", { disabled: locked.has("ocr.engine"), onchange: (e) => { draft.ocr.engine = e.target.value; } }, ...["auto", "tesseract", "rapidocr", "easyocr", "off"].map((v) => h("option", { value: v, text: ENGINES[v] ? t(ENGINES[v]) : v, selected: draft.ocr.engine === v || null })))),
            field(t("Languages (comma separated)"), "ocr", "languages"))),
        h("div", { class: "card" }, h("h2", { text: t("General") }), check(t("Index right after upload"), null, "auto_index")),
        h("div", { class: "row" }, h("button", { class: "btn primary big", id: "savebtn", onclick: () => save(false).catch((e) => toast(t("Something went wrong: {e}", { e: e.message }))), text: t("Save") })));
    };
    paint();
  }

  initLanguage().then(boot);
})();
