/* DocShelf web UI: no build step, no dependencies. All text goes through textContent (never innerHTML). */
(() => {
  "use strict";

  // ------------------------------------------------------------------ helpers
  const $app = document.getElementById("app");
  const S = {
    key: localStorage.getItem("docshelf.key") || "",
    lang: localStorage.getItem("docshelf.lang") || ((navigator.language || "en").toLowerCase().startsWith("ru") ? "ru" : "en"),
    tab: "files",
    files: [], status: null, filter: "", selected: new Set(), settings: null, connect: null,
    firstKey: false, showKey: false, runTotal: 0, uploadMsg: "", uploadErrors: [],
    searchKind: "", searchFile: "", searchQuery: "", searchResult: null, searching: false,
  };

  const t = (key, vars) => {
    let s = (I18N[S.lang] && I18N[S.lang][key]) || I18N.en[key] || key;
    if (vars) for (const k in vars) s = s.replaceAll("{" + k + "}", vars[k]);
    return s;
  };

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
    if (n < 1024) return t("size_b", { n });
    if (n < 1024 * 1024) return t("size_kb", { n: Math.round(n / 1024) });
    return t("size_mb", { n: (n / 1048576).toFixed(n < 10485760 ? 1 : 0) });
  }
  const kindLabel = (k) => t("kind_" + k);
  const warnText = (w) => { const k = "w_" + w.code; return I18N[S.lang][k] ? t(k, w.args || {}) : w.text; };
  const ERRORS = [[/^The file is empty/i, "e_empty"], [/^Binary file/i, "e_binary"], [/^Unsupported file type/i, "e_type"],
    [/^No readable text/i, "e_scan"], [/^No text, tables or pictures/i, "e_nothing"]];
  const errText = (e) => { for (const [re, k] of ERRORS) if (re.test(e)) return t(k); return e; };

  async function copyText(text) {
    try { await navigator.clipboard.writeText(text); }
    catch (_) {
      const ta = h("textarea", { value: text }); document.body.append(ta); ta.select(); document.execCommand("copy"); ta.remove();
    }
    toast(t("conn_copied"));
  }

  // ------------------------------------------------------------------ login / boot
  function showLogin(bad) {
    clear($app);
    const input = h("input", { type: "password", id: "key", autocomplete: "current-password", "aria-label": t("login_title") });
    const msg = h("p", { class: "status-line err", text: bad ? t("login_bad") : "" });
    const go = async () => {
      S.key = input.value.trim();
      try {
        await fetch("/api/status", { headers: { Authorization: "Bearer " + S.key } }).then((r) => { if (!r.ok) throw new Error(); });
        localStorage.setItem("docshelf.key", S.key);
        boot();
      } catch (_) { msg.textContent = t("login_bad"); }
    };
    input.addEventListener("keydown", (e) => { if (e.key === "Enter") go(); });
    $app.append(h("div", { class: "shell" }, h("div", { class: "card login" },
      h("h2", { text: t("login_title") }), h("p", { class: "help", text: t("login_hint") }),
      input, msg, h("div", { class: "row" }, h("button", { class: "btn primary", onclick: go, text: t("login_btn") })))));
    input.focus();
  }

  async function boot() {
    if (!S.key) {
      try {
        const b = await (await fetch("/api/bootstrap")).json();
        if (b.key) { S.key = b.key; S.firstKey = true; localStorage.setItem("docshelf.key", b.key); }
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
    const langSel = h("select", { "aria-label": t("f_ui_lang"), onchange: (e) => { S.lang = e.target.value; localStorage.setItem("docshelf.lang", S.lang); renderShell(); showTab(S.tab); } },
      h("option", { value: "ru", text: "Русский", selected: S.lang === "ru" || null }), h("option", { value: "en", text: "English", selected: S.lang === "en" || null }));
    langSel.style.width = "auto";
    const tabs = ["files", "search", "connect", "settings"].map((id) =>
      h("button", { role: "tab", "aria-selected": String(S.tab === id), "data-tab": id, onclick: () => showTab(id), text: t("tab_" + id) }));
    $main = h("main", { id: "main" });
    $app.append(h("div", { class: "shell" },
      h("header", { class: "top" }, h("div", { class: "brand" }, logo(), t("app")), h("div", { class: "tagline", text: t("tagline") }), langSel),
      h("nav", { class: "tabs", role: "tablist" }, ...tabs), $main));
    document.documentElement.lang = S.lang;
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
      h("div", { class: "big", text: t("drop_title") }), h("div", { class: "help", text: t("drop_hint") }),
      h("div", { class: "btns" },
        h("button", { class: "btn", onclick: () => fileInput.click(), text: t("pick_files") }),
        h("button", { class: "btn", onclick: () => dirInput.click(), text: t("pick_folder") })),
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
      S.uploadMsg = t("uploading", { done, total });
      paintBar();
      const batch = list.slice(i, i + batchSize);
      const fd = new FormData();
      for (const { file, path } of batch) { fd.append("files", file, file.name); fd.append("paths", path); }
      try {
        const res = await api("/api/files", { method: "POST", body: fd });
        for (const r of res.results) if (!r.ok) S.uploadErrors.push(t("upload_failed", { name: r.name, error: r.error }));
      } catch (e) {
        for (const { path } of batch) S.uploadErrors.push(t("upload_failed", { name: path, error: e.message }));
      }
      done += batch.length;
    }
    S.uploadMsg = "";
    await refreshFiles(true);
  }

  async function refreshFiles(force) {
    try {
      const [files, status] = await Promise.all([api("/api/files"), api("/api/status")]);
      const sig = JSON.stringify([files.map((f) => [f.id, f.status, f.stage, f.chunks, f.error]), status.pending, status.busy, status.working]);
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
    const add = (text, kind) => $notes.append(h("div", { class: "note " + (kind || "") }, h("span", { text }), h("button", { class: "link", onclick: toSettings, text: t("note_open_settings") })));
    const addPlain = (text, kind) => $notes.append(h("div", { class: "note " + (kind || "") }, h("span", { text })));
    if (!st.semantic) add(t("note_no_embed"));
    if (!st.vision) add(t("note_no_vision"));
    if (!st.capabilities.docling) addPlain(t("note_no_docling"), "warn");
    if (!st.capabilities.libreoffice) addPlain(t("note_no_soffice"), "warn");
    if (!st.capabilities.tesseract && st.capabilities.docling) addPlain(t("note_no_tesseract"));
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
    else if (running) primary = h("button", { class: "btn big", onclick: async () => { await api("/api/index/cancel", { method: "POST" }); refreshFiles(true); }, text: t("stop") });
    else if (st.pending > 0) primary = h("button", { class: "btn big primary", id: "indexbtn", onclick: startIndex, text: t("index_btn_n", { n: st.pending }) });
    else primary = h("button", { class: "btn big", disabled: true, id: "indexbtn", text: t("index_nothing") });

    const summary = c.files ? t("summary", { files: c.files, indexed: c.indexed, pending: c.pending + c.running, chunks: c.chunks }) : t("summary_empty");
    $bar.append(h("div", { class: "bar" }, primary, h("div", { class: "summary", text: summary })));
    if (running) {
      const w = st.working[0];
      const done = S.runTotal ? Math.max(0, S.runTotal - left) : 0;
      const bar = h("div", { class: "progress" + (w ? "" : " indet"), role: "progressbar", "aria-label": t("indexing") }, h("i", {}));
      if (w) bar.firstChild.style.width = Math.max(4, Math.round(((done + 0.5) / Math.max(1, S.runTotal)) * 100)) + "%";
      $bar.append(bar, h("div", { class: "help", text: w ? `${w.name}: ${w.stage || t("indexing")}` : t("indexing") }));
    }
    if (c.files) {
      const filter = h("input", { type: "text", id: "filter", value: S.filter, placeholder: t("filter_ph"), "aria-label": t("filter_ph"), oninput: (e) => { S.filter = e.target.value; paintTable(); } });
      const del = h("button", { class: "btn danger", id: "delsel", disabled: S.selected.size === 0, onclick: deleteSelected, text: t("delete_selected", { n: S.selected.size }) });
      $bar.append(h("div", { class: "bar" }, h("div", { style: "flex:1 1 220px" }, filter), del));
    }
  }

  async function startIndex() { await api("/api/index", { method: "POST", body: {} }); await refreshFiles(true); schedulePoll(); }
  async function indexIds(ids, reread) { await api("/api/index", { method: "POST", body: { ids, reread: !!reread } }); await refreshFiles(true); schedulePoll(); }

  async function deleteSelected() {
    const ids = [...S.selected];
    if (!ids.length || !confirm(t("confirm_delete", { n: ids.length }))) return;
    await api("/api/files/delete", { method: "POST", body: { ids } });
    S.selected.clear(); await refreshFiles(true);
  }

  const STATUS = { uploaded: ["info", "st_uploaded"], queued: ["info", "st_queued"], working: ["warn", "st_working"], indexed: ["ok", "st_indexed"], error: ["err", "st_error"], unsupported: ["", "st_unsupported"] };

  function paintTable() {
    if (!$table || S.tab !== "files") return;
    clear($table);
    const q = S.filter.trim().toLowerCase();
    const rows = S.files.filter((f) => !q || f.name.toLowerCase().includes(q));
    if (!rows.length) { $table.append(h("div", { class: "empty", text: S.files.length ? t("search_none") : t("summary_empty") })); return; }
    const allBox = h("input", { type: "checkbox", "aria-label": "all", checked: rows.every((f) => S.selected.has(f.id)), onchange: (e) => { rows.forEach((f) => e.target.checked ? S.selected.add(f.id) : S.selected.delete(f.id)); paintBar(); paintTable(); } });
    const head = h("thead", {}, h("tr", {}, h("th", {}, allBox), h("th", { text: t("col_name") }), h("th", { text: t("col_type") }), h("th", { class: "num", text: t("col_size") }),
      h("th", { text: t("col_status") }), h("th", { class: "num", text: t("col_pages") }), h("th", { class: "num", text: t("col_chunks") }), h("th", {})));
    const body = h("tbody");
    for (const f of rows) {
      const slash = f.name.lastIndexOf("/");
      const dir = slash >= 0 ? f.name.slice(0, slash) : "";
      const base = slash >= 0 ? f.name.slice(slash + 1) : f.name;
      const [cls, key] = STATUS[f.status] || ["", "st_uploaded"];
      const stateCell = h("td", { class: "state" }, h("span", { class: "chip " + cls, text: t(key) }),
        f.status === "working" && f.stage ? h("div", { class: "help", text: f.stage }) : null,
        f.error ? h("div", { class: "ferr", text: errText(f.error) }) : null,
        f.status === "indexed" && f.warnings.length ? h("button", { class: "chip warn linkchip", title: f.warnings.map(warnText).join("\n"), onclick: () => openPreview(f), text: "⚠ " + t("warnings") + ": " + f.warnings.length }) : null);
      const acts = h("td", { class: "actions" },
        f.status === "indexed" ? h("button", { class: "btn small", onclick: () => openPreview(f), text: t("act_preview") }) : null,
        f.status === "uploaded" || f.status === "error" ? h("button", { class: "btn small", onclick: () => indexIds([f.id]), text: t("act_reindex") }) : null,
        f.status === "indexed" || f.status === "unsupported" ? h("button", { class: "btn small", onclick: () => indexIds([f.id], true), title: t("act_reread"), text: "↻" }) : null,
        h("button", { class: "btn small", onclick: () => download(f), "aria-label": t("act_download") + " " + base, text: "⭳" }),
        h("button", { class: "btn small danger", onclick: async () => { if (confirm(t("confirm_delete", { n: 1 }))) { await api("/api/files/" + f.id, { method: "DELETE" }); S.selected.delete(f.id); refreshFiles(true); } }, "aria-label": t("act_delete") + " " + base, text: "✕" }));
      body.append(h("tr", { "data-id": f.id },
        h("td", {}, h("input", { type: "checkbox", "aria-label": base, checked: S.selected.has(f.id), onchange: (e) => { e.target.checked ? S.selected.add(f.id) : S.selected.delete(f.id); paintBar(); } })),
        h("td", { class: "name" }, h("div", { class: "fname", text: base }), dir ? h("div", { class: "fdir", text: dir }) : null),
        h("td", {}, h("span", { class: "chip kind", text: kindLabel(f.kind) + (f.ext ? " " + f.ext : "") })),
        h("td", { class: "num", "data-label": t("col_size"), text: fmtSize(f.size) }), stateCell,
        h("td", { class: "num", "data-label": t("col_pages"), text: f.pages || "" }), h("td", { class: "num", "data-label": t("col_chunks"), text: f.chunks || "" }), acts));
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
    const dlg = h("dialog", { "aria-label": t("preview_title") });
    const list = h("div");
    const more = h("button", { class: "btn", text: t("preview_more") });
    let offset = 0, total = 0;
    const warnBox = h("div");
    const load = async () => {
      const data = await api(`/api/files/${f.id}/chunks?offset=${offset}&limit=40`);
      total = data.total;
      if (offset === 0) {
        if (data.file.warnings.length) warnBox.append(h("h3", { text: t("warnings") }), h("ul", {}, data.file.warnings.map((w) => h("li", { text: warnText(w) }))));
        list.append(h("p", { class: "help", text: t("preview_total", { n: total }) }));
      }
      if (!data.items.length && offset === 0) list.append(h("div", { class: "empty", text: t("preview_empty") }));
      for (const c of data.items) {
        list.append(h("div", { class: "chunk" },
          h("div", { class: "meta" }, h("span", { class: "chip kind", text: kindLabel(c.kind) }),
            c.page_from ? h("span", { text: t("page", { p: c.page_from }) }) : null, c.heading ? h("span", { text: c.heading }) : null),
          h("pre", { text: c.text + (c.truncated ? " …" : "") }), c.has_image ? thumb(`/api/chunks/${c.id}/image`) : null));
      }
      offset += data.items.length;
      more.hidden = offset >= total;
    };
    more.addEventListener("click", load);
    dlg.append(h("div", { class: "dhead" }, h("h2", { text: f.name }), h("button", { class: "btn small", onclick: () => dlg.close(), text: t("close") })),
      h("div", { class: "dbody" }, warnBox, list, h("div", { class: "row", style: "margin-top:10px" }, more)));
    dlg.addEventListener("close", () => dlg.remove());
    document.body.append(dlg); dlg.showModal();
    await load();
  }

  // ------------------------------------------------------------------ search tab
  function renderSearch() {
    const q = h("input", { type: "text", id: "q", value: S.searchQuery, placeholder: t("search_ph"), "aria-label": t("search_ph"), onkeydown: (e) => { if (e.key === "Enter") run(); } });
    const kind = h("select", { id: "kindsel", "aria-label": t("search_kind_all"), onchange: (e) => { S.searchKind = e.target.value; } },
      h("option", { value: "", text: t("search_kind_all") }),
      ...["text", "table", "figure", "code", "page"].map((k) => h("option", { value: k, text: kindLabel(k), selected: S.searchKind === k || null })));
    const results = h("div", { id: "results" });
    const run = async () => {
      S.searchQuery = q.value.trim(); if (!S.searchQuery) return;
      clear(results); results.append(h("p", { class: "help", text: t("testing") }));
      try {
        const res = await api("/api/search", { method: "POST", body: { query: S.searchQuery, limit: 10, kind: S.searchKind || undefined } });
        S.searchResult = res.hits; paintResults(results);
      } catch (e) { clear(results); results.append(h("div", { class: "note err", text: t("err_generic", { e: e.message }) })); }
    };
    $main.append(h("div", { class: "card" }, h("p", { class: "lead", text: t("search_hint") }),
      h("div", { class: "row" }, h("div", { style: "flex:1 1 320px" }, q), h("div", { style: "width:170px" }, kind), h("button", { class: "btn primary", onclick: run, text: t("search_btn") })), results));
    if (S.searchResult) paintResults(results);
    q.focus();
  }

  function paintResults(box) {
    clear(box);
    if (!S.searchResult.length) { box.append(h("div", { class: "empty", text: t("search_none") })); return; }
    for (const hit of S.searchResult) {
      const fileMeta = S.files.find((f) => f.id === hit.file_id);
      box.append(h("div", { class: "hit" },
        h("div", { class: "meta" }, h("strong", { text: hit.file }), h("span", { class: "chip kind", text: kindLabel(hit.kind) }),
          hit.page_from ? h("span", { text: t("page", { p: hit.page_from }) }) : null, hit.heading ? h("span", { text: hit.heading }) : null,
          ...hit.matched_by.map((m) => h("span", { class: "chip", text: t(m === "keywords" ? "by_keywords" : "by_meaning") })),
          hit.page_from && fileMeta && fileMeta.ext === ".pdf" ? h("button", { class: "btn small", onclick: () => openPage(hit), text: t("open_page") }) : null),
        h("pre", { text: hit.text }), hit.has_image ? thumb(`/api/chunks/${hit.chunk_id}/image`) : null));
    }
  }

  async function openPage(hit) {
    const dlg = h("dialog");
    const img = h("img", { class: "page", alt: hit.file });
    blobUrl(`/api/files/${hit.file_id}/page/${hit.page_from}`).then((u) => { img.src = u; });
    dlg.append(h("div", { class: "dhead" }, h("h2", { text: `${hit.file}, ${t("page", { p: hit.page_from })}` }), h("button", { class: "btn small", onclick: () => dlg.close(), text: t("close") })), h("div", { class: "dbody" }, img));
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
      const urlInput = h("input", { type: "text", readonly: true, value: c.mcp_url, "aria-label": t("conn_url") });
      const keyInput = h("input", { type: "text", readonly: true, value: keyShown(), "aria-label": t("conn_key") });
      const snippets = [
        ["Claude Code", `claude mcp add --transport http docshelf ${c.mcp_url} --header "Authorization: Bearer ${S.showKey ? c.key : "<KEY>"}"`],
        ["Cursor / Claude Desktop / VS Code (JSON)", JSON.stringify({ mcpServers: { docshelf: { url: c.mcp_url, headers: { Authorization: "Bearer " + (S.showKey ? c.key : "<KEY>") } } } }, null, 2)],
        ["mcp-remote (stdio-only clients)", `npx mcp-remote ${c.mcp_url} --header "Authorization: Bearer ${S.showKey ? c.key : "<KEY>"}"`],
        ["URL with key (clients without headers; less safe)", `${c.mcp_url}?key=${S.showKey ? c.key : "<KEY>"}`],
        ["REST", `curl -s ${c.base_url}/api/search -H "Authorization: Bearer ${S.showKey ? c.key : "<KEY>"}" -H "Content-Type: application/json" -d '{"query":"..."}'`],
      ];
      box.append(h("div", { class: "card" }, h("h2", { text: t("conn_title") }), h("p", { class: "lead", text: t("conn_lead") }),
        S.firstKey ? h("div", { class: "note" }, t("conn_first")) : null,
        h("label", { class: "field" }, h("span", { text: t("conn_url") }), h("div", { class: "copyrow" }, urlInput, h("button", { class: "btn", onclick: () => copyText(c.mcp_url), text: t("conn_copy") }))),
        h("label", { class: "field" }, h("span", { text: t("conn_key") }), h("div", { class: "copyrow" }, keyInput,
          h("button", { class: "btn", onclick: () => { S.showKey = !S.showKey; paint(); }, text: S.showKey ? t("conn_hide") : t("conn_show") }),
          h("button", { class: "btn", onclick: () => copyText(c.key), text: t("conn_copy") }))),
        h("div", { class: "row" }, h("button", { class: "btn danger small", onclick: async () => { if (!confirm(t("conn_rotate_confirm"))) return; const r = await api("/api/key/rotate", { method: "POST" }); S.key = r.key; localStorage.setItem("docshelf.key", r.key); S.connect = null; showTab("connect"); }, text: t("conn_rotate") }))),
        h("div", { class: "card" }, h("h2", { text: t("conn_tools") }), h("ul", {}, ["tool_search", "tool_read", "tool_list", "tool_image"].map((k) => h("li", { text: t(k) })))),
        h("div", { class: "card" }, h("h2", { text: t("conn_snippets") }),
          ...snippets.map(([title, code], i) => h("details", { class: "snip", open: i === 0 || null }, h("summary", { text: title }), h("pre", { class: "code", text: code }),
            h("button", { class: "btn small", onclick: () => copyText(code.replaceAll("<KEY>", c.key)), text: t("conn_copy") }))),
          h("p", { class: "help", text: t("conn_rest") })));
    };
    paint();
  }

  // ------------------------------------------------------------------ settings tab
  const EMBED_PRESETS = {
    "ollama-compose": { base_url: "http://ollama:11434/v1", model: "qwen3-embedding:0.6b", query_prefix: "Instruct: Given a question, retrieve passages that answer it\nQuery: ", document_prefix: "", label: "Ollama (docker-compose.ollama.yml)" },
    "ollama-host": { base_url: "http://host.docker.internal:11434/v1", model: "qwen3-embedding:0.6b", query_prefix: "Instruct: Given a question, retrieve passages that answer it\nQuery: ", document_prefix: "", label: "Ollama on this computer" },
    openai: { base_url: "https://api.openai.com/v1", model: "text-embedding-3-small", query_prefix: "", document_prefix: "", label: "OpenAI" },
  };
  const VISION_PRESETS = {
    "ollama-host": { base_url: "http://host.docker.internal:11434/v1", model: "", label: "Ollama on this computer (type the model)" },
    openai: { base_url: "https://api.openai.com/v1", model: "gpt-4o-mini", label: "OpenAI" },
    openrouter: { base_url: "https://openrouter.ai/api/v1", model: "", label: "OpenRouter (type the model)" },
  };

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
        placeholder: opts.placeholder || (name === "api_key" && s[section].api_key_set ? t("f_key_set") : ""),
        oninput: (e) => { const v = opts.number ? Number(e.target.value || 0) : e.target.value; if (section) draft[section][name] = v; else draft[name] = v; } });
      input.id = "f-" + path.replace(".", "-");
      return h("label", { class: "field" }, h("span", {}, label, isLocked ? h("span", { class: "lockmark", text: "  🔒 " + t("locked") }) : null), input);
    };
    const check = (label, section, name) => {
      const isLocked = locked.has(section ? `${section}.${name}` : name);
      return h("label", { class: "check" }, h("input", { type: "checkbox", checked: section ? draft[section][name] : draft[name], disabled: isLocked, id: "c-" + (section ? section + "-" : "") + name,
        onchange: (e) => { if (section) draft[section][name] = e.target.checked; else draft[name] = e.target.checked; } }), h("span", { text: label }));
    };
    const presetPicker = (presets, section) => h("label", { class: "field" }, h("span", { text: t("preset") }),
      h("select", { onchange: (e) => { const p = presets[e.target.value]; if (!p) return; Object.assign(draft[section], { base_url: p.base_url, model: p.model }, p.query_prefix !== undefined ? { query_prefix: p.query_prefix, document_prefix: p.document_prefix } : {}); draft[section].enabled = true; paint(); } },
        h("option", { value: "", text: t("preset_pick") }), ...Object.entries(presets).map(([id, p]) => h("option", { value: id, text: p.label }))));
    const testBtn = (target) => {
      const out = h("span", { class: "status-line" });
      const btn = h("button", { class: "btn small", text: t("test"), onclick: async () => {
        out.className = "status-line"; out.textContent = t("testing");
        try { await save(true); const r = await api("/api/settings/test", { method: "POST", body: { target } });
          out.className = "status-line " + (r.ok ? "ok" : "err"); out.textContent = r.ok ? t("test_ok", { d: r.detail }) : t("test_fail", { e: r.error });
        } catch (e) { out.className = "status-line err"; out.textContent = t("test_fail", { e: e.message }); } } });
      return h("div", { class: "row" }, btn, out);
    };
    const save = async (silent) => {
      const patch = { auto_index: draft.auto_index, embeddings: draft.embeddings, vision: draft.vision, ocr: draft.ocr };
      for (const sec of ["embeddings", "vision"]) { delete patch[sec].api_key_set; if (!patch[sec].api_key) delete patch[sec].api_key; }
      S.settings = await api("/api/settings", { method: "PUT", body: patch });
      draft.embeddings.api_key = ""; draft.vision.api_key = "";
      s.embeddings.api_key_set = S.settings.embeddings.api_key_set; s.vision.api_key_set = S.settings.vision.api_key_set;
      S._sig = ""; await refreshFiles();
      if (!silent) toast(t("saved"));
    };

    const paint = () => {
      clear(box);
      box.append(
        h("div", { class: "card" }, h("h2", { text: t("set_embed") }), h("p", { class: "help", text: t("set_embed_help") }),
          presetPicker(EMBED_PRESETS, "embeddings"), check(t("f_enabled"), "embeddings", "enabled"),
          h("div", { class: "grid2" }, field(t("f_url"), "embeddings", "base_url", { placeholder: "https://…/v1" }), field(t("f_model"), "embeddings", "model"),
            field(t("f_key"), "embeddings", "api_key", { type: "password" })),
          h("details", { class: "snip" }, h("summary", { text: t("advanced") }),
            h("div", { class: "grid2" }, field(t("f_dims"), "embeddings", "dimensions", { number: true, type: "number" }),
              field(t("f_qprefix"), "embeddings", "query_prefix"), field(t("f_dprefix"), "embeddings", "document_prefix"))),
          testBtn("embeddings")),
        h("div", { class: "card" }, h("h2", { text: t("set_vision") }), h("p", { class: "help", text: t("set_vision_help") }),
          presetPicker(VISION_PRESETS, "vision"), check(t("f_enabled"), "vision", "enabled"),
          h("div", { class: "grid2" }, field(t("f_url"), "vision", "base_url", { placeholder: "https://…/v1" }), field(t("f_model"), "vision", "model"), field(t("f_key"), "vision", "api_key", { type: "password" }),
            h("label", { class: "field" }, h("span", { text: t("f_lang") }), h("select", { onchange: (e) => { draft.vision.language = e.target.value; } },
              h("option", { value: "ru", text: t("lang_ru"), selected: draft.vision.language === "ru" || null }), h("option", { value: "en", text: t("lang_en"), selected: draft.vision.language === "en" || null })))),
          check(t("f_describe"), "vision", "describe_figures"), check(t("f_poor"), "vision", "read_poor_pages"), testBtn("vision")),
        h("div", { class: "card" }, h("h2", { text: t("set_ocr") }),
          h("div", { class: "grid2" }, h("label", { class: "field" }, h("span", { text: t("f_ocr_engine") }),
            h("select", { disabled: locked.has("ocr.engine"), onchange: (e) => { draft.ocr.engine = e.target.value; } }, ...["auto", "tesseract", "rapidocr", "easyocr", "off"].map((v) => h("option", { value: v, text: t("eng_" + v), selected: draft.ocr.engine === v || null })))),
            field(t("f_ocr_langs"), "ocr", "languages"))),
        h("div", { class: "card" }, h("h2", { text: t("set_general") }), check(t("f_auto"), null, "auto_index")),
        h("div", { class: "row" }, h("button", { class: "btn primary big", id: "savebtn", onclick: () => save(false).catch((e) => toast(t("err_generic", { e: e.message }))), text: t("save") })));
    };
    paint();
  }

  boot();
})();
