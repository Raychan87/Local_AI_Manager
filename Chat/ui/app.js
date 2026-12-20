"use strict";
// Local AI Chat – Oberfläche. Netzwerk/Dateien macht C# (Windows: WebView2, Linux: Avalonia WebView), hier nur Anzeige und Bedienung.
// Namen, die vom Bild-MCP kommen (Parameter image, recipe, style …, Werkzeuge list_recipes …), sind englisch;
// angezeigt werden sie in der Sprache der Oberfläche (toolLabel, areaLabel, fieldLabel). Die Textfelder seiner Antwort („Rezept:“ …) sind deutsch.

const $ = (s, w = document) => w.querySelector(s);
const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
// Brücke zu C#. Windows (WebView2): chrome.webview. Linux (Avalonia WebView mit WebKitGTK, Adresse mit ?host=avalonia):
// invokeCSharpAction schickt Text an C#, Antworten kommen über window.lkReceive(…). invokeCSharpAction steht erst nach
// dem Laden bereit – bis dahin warten die Nachrichten in einer Schlange.
const bridge = (() => {
  if (new URLSearchParams(location.search).get("host") !== "avalonia") return {
    post: (o) => window.chrome.webview.postMessage(o),
    listen: (f) => window.chrome.webview.addEventListener("message", (e) => f(e.data)),
  };
  const queue = [];
  const flush = () => {
    if (typeof window.invokeCSharpAction !== "function") { setTimeout(flush, 50); return; }
    while (queue.length) window.invokeCSharpAction(JSON.stringify(queue.shift()));
  };
  return {
    post: (o) => { queue.push(o); if (queue.length === 1) flush(); },
    listen: (f) => { window.lkReceive = f; },
  };
})();
const post = (o) => bridge.post(o);

// ------------------------------------------------------------------ Sprache
// Texte kommen von C# ({type:"lang"}, aus Core/Lang/de.json bzw. en.json). Bis dahin gilt der deutsche Text im HTML.
let texts = {};
let locale = "de-DE";   // Zahlen und Datum; "en-GB" bei Englisch (Datum Tag/Monat/Jahr)
/** Dezimalzahl als Text: Komma bei Deutsch, Punkt bei Englisch. */
const decimal = (x) => locale === "de-DE" ? String(x).replace(".", ",") : String(x);
/** Text zum Schlüssel; {0}, {1} … werden durch args ersetzt. Fehlt der Schlüssel, steht er selbst da. */
function T(key, ...args) {
  const s = texts[key] ?? key;
  return args.length ? s.replace(/\{(\d+)\}/g, (all, n) => (args[n] ?? all)) : s;
}
/** Feste Texte im HTML übersetzen: data-t (Text), data-t-html, data-t-title, data-t-placeholder, data-t-aria-label. */
function applyI18n(root = document) {
  for (const e of root.querySelectorAll("[data-t]")) e.textContent = T(e.dataset.t);
  for (const e of root.querySelectorAll("[data-t-html]")) e.innerHTML = T(e.dataset.tHtml);
  for (const e of root.querySelectorAll("[data-t-title]")) e.title = T(e.dataset.tTitle);
  for (const e of root.querySelectorAll("[data-t-placeholder]")) e.placeholder = T(e.dataset.tPlaceholder);
  for (const e of root.querySelectorAll("[data-t-aria-label]")) e.setAttribute("aria-label", T(e.dataset.tAriaLabel));
}

// Fehler der Oberfläche an C# melden (landen in chat.log). Nur Fehlertext und Stelle – nie Inhalte des Chats.
const reportError = (text, where) => { try { post({ type: "clientError", text: String(text).slice(0, 500), where: String(where || "").slice(0, 300) }); } catch { } };
window.addEventListener("error", (e) => reportError(e.message || "Fehler", (e.filename || "").split("/").pop() + ":" + e.lineno + ":" + e.colno));
window.addEventListener("unhandledrejection", (e) => {
  const r = e.reason;
  reportError(r && r.message ? r.message : r, r && r.stack ? r.stack.split("\n").slice(0, 3).map((s) => s.trim().replace(/[^\s(]*\//g, "")).join(" | ") : "Promise");   // Pfade → nur Dateiname
});

// Git-Rechte der KI je Chat (Standard: Lesen an, Commit fragen, Push aus – Entscheidung des Nutzers 17.12.2026)
const GIT_DEFAULT = { read: true, commit: "ask", push: "off" };
const state = {
  models: [], tools: [], chatId: null, busy: false, attachments: [], settings: {},
  running: [], gallery: [], imageInputs: {}, imageBusy: false, providers: [],
  locations: [], projects: [], skills: [], central: null,
  // Einstellungen des offenen Chats; hub: ID des Bereichs oder anonymous (Frei), hubLocked: im Projekt (legt das Projekt fest)
  chat: { projectId: null, hub: "anonymous", hubLocked: false, folders: [], mode: "askChanges", commands: false, git: { ...GIT_DEFAULT }, changes: [] },
  dragChat: null,                             // gerade gezogener Chat (Drag & Drop in Projekte)
};
/** Dateibereich: gewünscht offen, aufgeklappte Ordner, geöffnete Datei {source, path, editor, dirty, writable}. */
// fresh: von der KI erzeugte Dateien (im Baum markiert), scrollTo: einmal dorthin rollen
const files = { wanted: (() => { try { return localStorage.getItem("filePanelOpen") === "1"; } catch { return false; } })(), expanded: new Set(), open: null, pending: new Map(), fresh: new Set(), scrollTo: null, create: null, drag: null };

// ------------------------------------------------------------------ Markdown

marked.setOptions({ gfm: true, breaks: true });
let mermaidLoading = null;
/** Mermaid erst laden, wenn ein Diagramm im Chat steht (5,7 MB – bremste sonst jeden Start). */
function loadMermaid() {
  mermaidLoading ??= new Promise((ok, fail) => {
    const s = document.createElement("script"); s.src = "lib/mermaid/mermaid.min.js";
    const restore = hideAmd();   // sonst meldet sich Mermaid beim Monaco-Lader an statt als globale Variable
    s.onload = () => { restore(); ok(mermaid); };
    s.onerror = () => { restore(); fail(new Error(T("diagram.notFound"))); };
    document.head.append(s);
  });
  return mermaidLoading;
}
// Linien-/Balkendiagramme (xychart): Die Standardpalette von „default“ beginnt mit fast Weiß (#ECECFF) – auf dem weißen
// Diagrammgrund kaum lesbar. Feste, gut unterscheidbare Farben: hell = kräftige, dunkle Töne (kein Gelb, Hellblau oder
// Hellbraun; weiße Schrift darauf), dunkel = kräftige, helle Töne (dunkle Schrift darauf). Jede Farbe mindestens 3:1
// Kontrast zu ihrem Diagrammgrund. Vom Nutzer an einer Farbtafel ausgesucht (11.12.2026); hell kein Rot (neben Orange
// nicht zu unterscheiden).
const MERMAID_LIGHT = "#1F5FAD,#C2410C,#237A36,#C026D3,#0B7285,#495057,#B07800,#364FC7,#7A3E00,#862E9C,#323234";
const MERMAID_DARK = "#6FA8DC,#FFA552,#2EB862,#FF5C5C,#76D7C4,#F7DC6F,#D5D8DC,#A9CCE3,#C5E17A,#B39DDB,#F062B8";
const MERMAID_DARK_BG = "#2e2a38"; // = --surface2 im dunklen Design
function mermaidConfig(dark) {
  const palette = dark ? MERMAID_DARK : MERMAID_LIGHT, colors = palette.split(",");
  const text = dark ? "#1c1a22" : "#ffffff"; // Schrift auf den farbigen Flächen
  const pie = Object.fromEntries(colors.map((c, i) => ["pie" + (i + 1), c]));
  // Mindmap und Zeitstrahl: je Ast eine Farbe (cScale); die Mitte der Mindmap nutzt git0
  const scale = Object.fromEntries(colors.flatMap((c, i) => [["cScale" + i, c], ["cScaleLabel" + i, text]]));
  const vars = { ...pie, ...scale, git0: colors[0], gitBranchLabel0: text, pieSectionTextColor: text, pieOpacity: "1", xyChart: { plotColorPalette: palette } };
  if (dark) Object.assign(vars, { darkMode: true, background: MERMAID_DARK_BG, pieStrokeColor: MERMAID_DARK_BG, xyChart: { backgroundColor: MERMAID_DARK_BG, plotColorPalette: palette } });
  else Object.assign(vars, { pieStrokeColor: "#ffffff" });
  return { startOnLoad: false, securityLevel: "strict", theme: dark ? "dark" : "default", themeVariables: vars };
}
/** Diagramme aus ihrer Quelle (data-src) zeichnen, dunkel oder hell. Nacheinander, weil Mermaid eine gemeinsame Einstellung hat. */
let mermaidQueue = Promise.resolve(), mermaidId = 0;
function drawMermaid(nodes, dark = document.documentElement.dataset.theme === "dark") {
  nodes = [...nodes].filter((x) => x.dataset.src != null);
  if (!nodes.length) return Promise.resolve();
  const fail = (x, e) => { x.className = "mermaidError"; x.innerHTML = "<pre></pre>"; x.firstChild.textContent = T("diagram.error", e?.message || e); };
  mermaidQueue = mermaidQueue.then(() => loadMermaid()).then(async (m) => {
    m.initialize(mermaidConfig(dark));
    // jedes Diagramm einzeln mit eigener Kennung: gleiche Kennungen ließen Diagramme ineinander zeichnen
    for (const x of nodes) {
      try { const r = await m.render("mmd" + (++mermaidId), x.dataset.src); x.className = "mermaid"; x.innerHTML = r.svg; r.bindFunctions?.(x); }
      catch (e) { fail(x, e); }
    }
  }).catch((e) => { for (const x of nodes) if (!x.querySelector("svg")) fail(x, e); });
  return mermaidQueue;
}

/** Fertige Ansicht von Dokumenten: relative Bilder lädt C# aus dem Ordner (data-src statt src, siehe documentView). */
let holdRelativeImages = false;
DOMPurify.addHook("afterSanitizeAttributes", (n) => {
  if (n.tagName === "A") { n.setAttribute("target", "_blank"); n.setAttribute("rel", "noopener"); }
  if (holdRelativeImages && n.tagName === "IMG") {
    const src = n.getAttribute("src") || "";
    if (src && !/^(data:|blob:|[a-z][a-z0-9+.-]*:)/i.test(src)) { n.setAttribute("data-src", src); n.removeAttribute("src"); }
  }
});

function markdown(target, text, finished) {
  target.innerHTML = DOMPurify.sanitize(marked.parse(text || ""));
  decorateCode(target, finished);
  for (const img of target.querySelectorAll("img")) setupImage(img, null);
}

/** Codeblöcke einfärben und mit Kopf (Sprache, Kopieren) versehen; Mermaid-Diagramme zeichnen (finished). */
function decorateCode(target, finished) {
  for (const code of target.querySelectorAll("pre > code")) {
    const language = (code.className.match(/language-([\w-]+)/) || [])[1] || "";
    if (language === "mermaid" && finished) {
      const d = el("div", "mermaid"); d.dataset.src = d.textContent = code.textContent;
      code.parentElement.replaceWith(d);
      continue;
    }
    try { hljs.highlightElement(code); } catch { }
    const header = el("div", "codeHeader");
    if (language) header.append(el("span", null, language));
    const k = el("button", null, T("common.copy"));
    k.onclick = () => { post({ type: "copyText", text: code.textContent }); k.textContent = T("common.copied"); setTimeout(() => k.textContent = T("common.copy"), 1200); };
    header.append(k);
    code.parentElement.append(header);
  }
  if (finished) drawMermaid(target.querySelectorAll(".mermaid"));
}

// ------------------------------------------------------------------ Hilfen

function toast(text, ms = 2600) {
  const t = $("#toast"); t.textContent = text; t.hidden = false;
  clearTimeout(toast.timer); toast.timer = setTimeout(() => t.hidden = true, ms);
}
const atBottom = () => { const v = $("#messages"); return v.scrollHeight - v.scrollTop - v.clientHeight < 80; };
const scrollDown = (always) => { const v = $("#messages"); if (always || atBottom()) v.scrollTop = v.scrollHeight; };
const number = (x, n = 1) => x == null ? null : x.toLocaleString(locale, { maximumFractionDigits: n, minimumFractionDigits: n });

function statsText(s) {
  if (!s) return "";
  const t = [];
  if (s.model) t.push(s.model);
  if (s.tokPerSec != null) t.push(T("stats.tokPerSec", number(s.tokPerSec)));
  if (s.promptTokPerSec != null) t.push(T("stats.promptTokPerSec", number(s.promptTokPerSec, 0)));
  if (s.tokensOut != null) t.push(T("stats.tokens", s.tokensOut));
  if (s.seconds != null) t.push(number(s.seconds) + " s");
  return t.join(" · ");
}

function argSummary(json) {
  try { const a = JSON.parse(json || "{}"); const w = a.query || a.url || a.prompt || (a.element != null ? `[#${a.element}]` + (a.text != null ? " " + a.text : "") : Object.values(a)[0]); return w == null ? "" : String(w); }
  catch { return json; }
}

// ------------------------------------------------------------------ Verlauf anzeigen

let current = null;   // laufende KI-Antwort {root, content, thoughts, text, thinkText, start}

/** Anhang, den die KI auf Wunsch gelöscht hat (personenbezogene Daten): nur noch der Name. */
function deletedChip(name) {
  const c = el("span", "fileChip deleted", T("chat.deletedAttachment", name));
  c.title = T("chat.deletedAttachment.title");
  return c;
}

function showUser(n) {
  $("#welcome")?.remove();
  const w = el("div", "message user");
  const images = (n.attachments || []).filter((a) => a.kind === "image" && !a.deleted);
  const videos = (n.attachments || []).filter((a) => a.kind === "video" && !a.deleted);
  const files = (n.attachments || []).filter((a) => (a.kind !== "image" && a.kind !== "video") || a.deleted);
  if (images.length || videos.length || files.length) {
    const l = el("div", "attachmentList");
    for (const a of images) { const i = el("img"); i.src = a.url; i.alt = a.name; i.dataset.name = a.name; setupImage(i, null); l.append(i); }
    for (const a of videos) {   // stumm in Endlosschleife, wie Sticker
      const v = el("video"); v.muted = true; v.autoplay = true; v.loop = true; v.controls = true; v.src = a.url; v.title = a.name; v.dataset.name = a.name;
      l.append(v);
    }
    for (const a of files) {
      if (a.deleted) { l.append(deletedChip(a.name)); continue; }
      const chip = el("span", "fileChip" + (a.url ? " open" : ""), "📄 " + a.name);
      chip.dataset.name = a.name;
      if (a.url) { chip.title = T("attach.view"); chip.onclick = () => openAttachment(a); }
      l.append(chip);
    }
    w.append(l);
  }
  w.dataset.text = n.text || "";
  w.dataset.attachments = String((n.attachments || []).length);
  if (n.index != null) w.dataset.index = n.index;
  if (n.text) w.append(el("div", "bubble", n.text));
  const actions = el("div", "userActions");
  if (n.index != null) actions.append(deleteButton(n.index));
  w.append(actions);
  $("#messages").append(w);
  return w;
}

/** "🗑 Löschen" mit Sicherheitsabfrage: erster Klick fragt, zweiter (innerhalb 3 s) löscht. */
function deleteButton(index) {
  const b = el("button", "deleteButton", T("chat.delete"));
  b.title = T("chat.delete.title");
  b.onclick = () => {
    if (state.busy) return;
    if (b.classList.contains("confirm")) { post({ type: "deleteMessage", index }); return; }
    b.classList.add("confirm"); b.textContent = T("common.reallyDelete");
    clearTimeout(b.timer); b.timer = setTimeout(() => { b.classList.remove("confirm"); b.textContent = T("chat.delete"); }, 3000);
  };
  return b;
}

/** "✎ Bearbeiten" an der letzten eigenen Nachricht (nur wenn gerade nichts läuft). */
function editButton() {
  document.querySelectorAll(".editButton").forEach((b) => b.remove());
  if (state.busy) return;
  const all = document.querySelectorAll(".message.user");
  const last = all[all.length - 1];
  if (!last || last.querySelector(".editBox")) return;
  const b = el("button", "editButton", T("chat.edit"));
  b.title = T("chat.edit.title");
  b.onclick = () => startEdit(last);
  (last.querySelector(".userActions") || last).prepend(b);
}

function startEdit(w) {
  if (state.busy) return;
  const bubble = w.querySelector(".bubble");
  const box = el("div", "editBox");
  const ta = el("textarea"); ta.value = w.dataset.text || ""; ta.rows = 2;
  const resize = () => { ta.style.height = "auto"; ta.style.height = Math.min(ta.scrollHeight, 320) + "px"; };
  const buttons = el("div", "bar");
  const cancel = el("button", "btn flat", T("common.cancel")), go = el("button", "btn accent", T("chat.edit.resend"));
  buttons.append(el("span", "spacer"), cancel, go);
  box.append(ta, el("div", "muted small", T("chat.edit.hint")), buttons);
  const actions = w.querySelector(".userActions");
  if (bubble) bubble.hidden = true;
  if (actions) actions.hidden = true;
  w.querySelector(".editButton")?.remove();
  w.append(box);
  const close = () => { box.remove(); if (bubble) bubble.hidden = false; if (actions) actions.hidden = false; editButton(); };
  const submit = () => {
    const t = ta.value.trim();
    if (!t && w.dataset.attachments === "0") { toast(T("chat.empty")); return; }
    if (!state.models.some((m) => m.id === $("#modelSelect").value)) { toast(T("chat.noModel")); return; }
    setBusy(true);
    post({ type: "edit", text: t, ...options() });   // C# zeigt den Chat danach neu an
  };
  cancel.onclick = close;
  go.onclick = submit;
  ta.addEventListener("input", resize);
  ta.addEventListener("keydown", (e) => {
    if (e.key === "Enter" && !e.shiftKey && !e.isComposing) { e.preventDefault(); submit(); }
    if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); close(); }
  });
  resize(); ta.focus(); ta.setSelectionRange(ta.value.length, ta.value.length);
  w.scrollIntoView({ block: "nearest" });
}

function aiRoot() {
  $("#welcome")?.remove();
  const w = el("div", "message ai");
  $("#messages").append(w);
  return w;
}

function thoughtsBlock(text, seconds, thinking) {
  const d = el("details", "thoughts" + (thinking ? " thinking" : ""));
  const s = el("summary", null, thinking ? T("chat.thinking") : seconds ? T("chat.thoughts.seconds", number(seconds, 0)) : T("chat.thoughts"));
  const t = el("div", "text", text || "");
  d.append(s, t);
  return d;
}

function showAi(n, root) {
  const w = root || aiRoot();
  w.innerHTML = "";
  if (n.error) w.classList.add("error");
  if (n.thinking) w.append(thoughtsBlock(n.thinking, n.thinkingSeconds, false));
  const content = el("div", "content");
  markdown(content, n.text, true);
  if (n.text) w.append(content);
  for (const a of n.toolCalls || []) w.append(toolCard(a));
  const footer = el("div", "footer");
  const st = statsText(n.stats);
  if (st) footer.append(el("span", null, st));
  if (n.text) {
    const k = el("button", null, T("common.copy")); k.onclick = () => { post({ type: "copyText", text: n.text }); toast(T("common.copied.toast")); };
    footer.append(k);
  }
  if (n.index != null) { w.dataset.index = n.index; footer.append(deleteButton(n.index)); }
  if (footer.children.length) w.append(footer);
  // Rundengrenze erreicht: die KI hat ohne Werkzeuge zusammengefasst; „Weiterarbeiten“ nur bei der letzten Antwort (regenerateButton)
  if (n.limit) {
    const note = el("div", "limitNote");
    note.append(el("span", null, T("chat.limit")));
    const b = el("button", "btn small accent continueButton", T("chat.limit.continue")); b.hidden = true;
    b.onclick = () => { if (state.busy) return; input.value = T("chat.limit.prompt"); resizeInput(); submit(); };
    note.append(b);
    w.append(note);
  }
  return w;
}

function toolCard(a) {
  const d = el("details", "tool"); d.dataset.id = a.id;
  const s = el("summary");
  const ask = a.name === "ask_user" ? askQuestions(a.arguments) : null;
  s.append(el("span", "spinner"), el("span", "name", toolLabel(a.name)),
           el("span", "arg", ask ? ask.map((q) => q.header || q.question).join(" · ") : argSummary(a.arguments)));
  const k = el("div", "toolBody");
  // Rückfrage: Fragen lesbar statt JSON (die Antworten stehen im Ergebnis)
  if (!ask) k.append(el("div", "muted small", T("tool.arguments")), el("pre", null, formatJson(a.arguments)));
  d.append(s, k);
  return d;
}

// Anzeigenamen der Werkzeuge und Bereiche des Bild-MCP (unbekannte: Name mit Leerzeichen statt _)
// Beschriftungen der Werkzeuge: Schlüssel tool.<name> bzw. area.<bereich> in Core/Lang/*.json
const TOOL_NAMES = new Set(["web_search", "web_read", "browser_open", "browser_read", "browser_click", "browser_type", "browser_scroll", "browser_back", "browser_screenshot", "files_list", "files_read", "files_search", "files_write", "files_create_document", "files_replace", "files_create_folder", "files_move", "files_delete", "run_command", "memory_save", "memory_update", "memory_delete", "delegate_task", "wait_for_agents", "ask_user", "files_view", "attachments_delete", "skill_load", "skill_read_file", "paint_by_numbers_from_image", "list_characters", "list_recipes"]);
const AREA_NAMES = new Set(["anime", "scene", "background", "manga", "sticker", "photo", "gui_text", "edit", "paint_by_numbers", "nsfw"]);
const areaLabel = (a) => AREA_NAMES.has(a) ? T("area." + a) : a.replace(/_/g, " ");
function toolLabel(n) {
  if (TOOL_NAMES.has(n)) return T("tool." + n);
  // animierte Werkzeuge (animation_sticker …) heißen „Animation: …“
  const anim = n.match(/^animation_(.+)$/)?.[1];
  if (anim) return T("tool.animation", areaLabel(anim));
  const area = n.match(/^image_(.+)$/)?.[1];
  return "🖼 " + (area ? T("tool.image", areaLabel(area)) : n.replace(/_/g, " "));
}
function formatJson(j) { try { return JSON.stringify(JSON.parse(j), null, 2); } catch { return j; } }

/** Fragen aus den Argumenten von ask_user (auch als Zeichenkette geschickt); null, wenn nicht lesbar. */
function askQuestions(json) {
  try {
    let q = JSON.parse(json || "{}").questions;
    if (typeof q === "string") q = JSON.parse(q);
    if (q && !Array.isArray(q)) q = [q];
    return Array.isArray(q) && q.length ? q : null;
  } catch { return null; }
}

/** Kurzinfo unter einem erzeugten Bild aus der Antwort des Bild-MCP: Rezept · Modell · LoRA · Stil · Figur · Seed. */
function imageInfo(text) {
  if (!text) return null;
  const field = (name) => (text.match(new RegExp("^" + name + ": (.*)$", "m")) || [])[1]?.trim();
  const stripExtension = (s) => s.split(/[\\/]/).pop().replace(/\.(safetensors|ckpt|pth|pt|gguf|bin)\b/gi, "");
  const parts = [];
  const recipe = field("Rezept"); if (recipe) parts.push(T("imageInfo.recipe", recipe));
  const model = field("Modell"); if (model) parts.push(T("imageInfo.model", "") + model.split(",").map((m) => stripExtension(m.trim())).join(", "));
  const loras = field("LoRAs"); if (loras && loras !== "keine") parts.push("LoRA: " + loras.split(/,\s*(?![^()]*\))/).map((l) => stripExtension(l.trim())).join(", "));
  const style = field("Stil"); if (style && style !== "ohne") parts.push(T("imageInfo.style", style));
  const character = field("Figur"); if (character && character !== "keine") parts.push(T("imageInfo.character", "") + character.split(/ per LoRA| OHNE LoRA|;/)[0]);
  const seed = field("Seed"); if (seed) parts.push("Seed: " + seed);
  return parts.length ? parts.join("  ·  ") : null;
}

function showToolResult(n) {
  const card = document.querySelector(`details.tool[data-id="${CSS.escape(n.toolCallId || "")}"]`);
  if (!card) return;
  card.querySelector(".spinner")?.remove();
  if (n.error) card.classList.add("error");
  const k = card.querySelector(".toolBody");
  k.append(el("div", "muted small", T("tool.result")), el("pre", null, n.text));
  if (n.images?.length) {
    const b = el("div", "resultImages");
    for (const x of n.images) { const i = el("img"); i.src = x.url; setupImage(i, x.original); b.append(i); }
    card.after(b);   // Bilder groß unter der (zugeklappten) Karte
    const info = imageInfo(n.text);
    if (info) b.after(el("div", "imageInfo", info));
  }
}

// ------------------------------------------------------------------ Erzeugte Dateien: Karten unter der Antwort

/** Dateien der laufenden Runde (aus Werkzeug-Ergebnissen); die Karten kommen ans Ende der Runde, unter die Antwort. */
const turnFiles = [];
function collectFiles(list) {
  for (const f of list || []) {
    const i = turnFiles.findIndex((x) => x.path === f.path);   // zweimal geschrieben: eine Karte, neueste Größe
    if (i >= 0) turnFiles.splice(i, 1);
    turnFiles.push(f);
  }
}
function flushFiles() { if (turnFiles.length) $("#messages").append(outputCards(turnFiles.splice(0))); }

function outputCards(list) {
  const box = el("div", "outputFiles");
  for (const f of list) {
    const card = el("div", "outputFile"); card.dataset.path = f.path;
    const info = el("div", "info"); info.title = T("files.openInPanel", f.path);
    info.append(el("span", "name", fileIcon(f.name) + " " + f.name), el("span", "where", folderOf(f.path) + " · " + formatSize(f.size)));
    info.onclick = () => revealFiles([f.path], true);
    const open = el("button", "btn small", T("common.open")); open.title = T("files.viewInPanel");
    open.onclick = () => revealFiles([f.path], true);
    const save = el("button", "btn small accent", T("files.saveAs"));
    save.onclick = () => post(fileMessage("fileSaveAs", { path: f.path }));
    const reveal = el("button", "btn flat small", "📁"); reveal.title = T("files.reveal");
    reveal.onclick = () => post(fileMessage("fileReveal", { path: f.path }));
    card.append(info, open, save, reveal);
    box.append(card);
  }
  return box;
}

/** Dateien im Dateibereich zeigen: Bereich auf, Reiter „Ordner“, Ordner aufklappen, Dateien markieren; open = die erste öffnen.
 *  auto = von der KI ausgelöst: ein ausgeblendeter Bereich bleibt zu, die Dateien sind beim nächsten Öffnen markiert. */
function revealFiles(paths, open = false, auto = false) {
  if (!paths.length) return;
  for (const path of paths) {
    files.fresh.add(path);
    const parts = path.split("/");
    for (let i = 1; i < parts.length; i++) files.expanded.add(parts.slice(0, i).join("/"));
  }
  files.scrollTo = paths[paths.length - 1];
  if (auto && !files.wanted) return;
  showFilePage("fileTree");
  if (!files.wanted || $("#filePanel").hidden) setFilePanel(true);   // lädt den Baum neu
  else loadFolder("", $("#fileTree"));
  if (open) openFolderFile(paths[0]);
}

function showChat(c) {
  const switched = state.chatId !== c.id;
  if (switched) closeViewerForChatSwitch();
  state.chatId = c.id;
  const v = $("#messages"); v.innerHTML = "";
  if (!c.messages.length) {
    v.innerHTML = `<div id="welcome"><h1>Local AI Chat</h1><p class="muted" data-t="ui.welcome"></p></div>`; applyI18n(v);
  }
  turnFiles.length = 0; files.fresh.clear(); files.scrollTo = null;
  for (const n of c.messages) {
    if (n.role === "user") { flushFiles(); showUser(n); }
    else if (n.role === "assistant") showAi(n);
    else if (n.role === "tool") { showToolResult(n); collectFiles(n.files); }
    else if (n.role === "summary") v.append(el("div", "compactLine", T("chat.compacted")));
    if (n.compacted) {
      const k = (x) => x >= 1024 ? Math.round(x / 1024) + "k" : String(x);
      v.append(el("div", "compactLine", T("chat.compactedHere", k(n.compacted[0]), k(n.compacted[1]))));
    }
  }
  flushFiles();
  regenerateButton();
  // Modell des Chats nur beim Öffnen übernehmen; beim Neuzeichnen (Löschen, Bearbeiten, Komprimieren) bleibt die Auswahl des Nutzers
  if (switched && c.model && state.models.some((m) => m.id === c.model)) $("#modelSelect").value = c.model;
  post({ type: "contextFor", model: $("#modelSelect").value || c.model || null });   // Füllstand und Maximum zum angezeigten Modell
  // Einstellungen dieses Chats: Projekt, Ordner, Modus, Befehle
  state.chat = { projectId: c.projectId || null, hub: c.hub || "anonymous", hubLocked: !!c.hubLocked,
                 folders: c.folders || [], mode: c.mode || "askChanges", commands: !!c.commands, git: { ...GIT_DEFAULT, ...(c.git || {}) }, changes: c.changes || [] };
  showHub();
  // Seitenleiste folgt dem offenen Chat (Projekt, Bereich bzw. Frei); beim allerersten Chat gilt der gemerkte Ort
  followChat(!!c.messages?.length);
  refreshFilePanel();
  showFolderButton(); $("#folderPanel").hidden = true;
  markChatList();
  scrollDown(true);
}

function regenerateButton() {
  editButton();
  document.querySelectorAll(".continueButton").forEach((b) => b.hidden = true);
  document.querySelectorAll(".regenerateButton").forEach((b) => b.remove());
  const all = document.querySelectorAll(".message.ai");
  const last = all[all.length - 1];
  if (!last || state.busy) return;
  let footer = last.querySelector(".footer");
  if (!footer) { footer = el("div", "footer"); last.append(footer); }
  const b = el("button", "regenerateButton", T("chat.regenerate"));
  b.onclick = () => { if (!state.busy) { setBusy(true); post({ type: "regenerate", ...options() }); } };
  footer.append(b);
  const go = last.querySelector(".continueButton"); if (go) go.hidden = false;
}

// ------------------------------------------------------------------ Streaming

function responseStart() {
  const w = aiRoot();
  const content = el("div", "content cursor");
  w.append(content);
  current = { root: w, content, thoughts: null, text: "", thinkText: "", start: Date.now() };
  scrollDown(true);
}

function stream(kind, t) {
  if (!current) responseStart();
  const a = current;
  if (a.progress) { a.progress.remove(); a.progress = null; }   // erstes Wort: Prompt ist gelesen
  if (kind === "thinking") {
    a.thinkText += t;
    if (!a.thoughts) { a.thoughts = thoughtsBlock("", 0, true); a.root.insertBefore(a.thoughts, a.content); }
    a.thoughts.querySelector(".text").textContent = a.thinkText;
    a.thoughts.querySelector("summary").textContent = T("chat.thinking.seconds", Math.round((Date.now() - a.start) / 1000));
  } else {
    if (a.thoughts && a.thoughts.classList.contains("thinking")) {
      a.thoughts.classList.remove("thinking");
      a.thoughts.querySelector("summary").textContent = `Gedanken (${Math.round((Date.now() - a.start) / 1000)} s)`;
    }
    a.text += t;
    if (!a.scheduled) {
      a.scheduled = true;
      requestAnimationFrame(() => { a.scheduled = false; const u = atBottom(); markdown(a.content, a.text, false); if (u) scrollDown(true); });
    }
  }
  if (kind === "thinking") scrollDown();
}

function responseEnd(n) {
  const w = current?.root;
  current = null;
  showAi(n, w);
  scrollDown();
}

/** Fortschritt beim Lesen des Prompts (llama.cpp/Strata, wie im Manager): Balken an der Stelle der wartenden Antwort. */
function promptProgress(m) {
  if (!current) responseStart();
  const a = current;
  if (!a.progress) { a.progress = el("div", "promptProgress"); a.root.insertBefore(a.progress, a.thoughts || a.content); }
  const u = atBottom();
  const n = (x) => x.toLocaleString(locale);
  const share = m.total > 0 ? m.processed / m.total : 0;
  a.progress.innerHTML = "";
  const row = el("div", "progressRow"), bar = el("div", "progressBar"), fill = el("div");
  fill.style.width = Math.max(0, Math.min(100, 100 * share)) + "%"; bar.append(fill);
  // in Klammern: was danach im Kontext des Modells noch frei ist (für Antwort und weitere Runden)
  const free = m.context > 0 ? " " + T("chat.prompt.free", n(Math.max(0, m.context - m.total))) : "";
  row.append(el("span", "muted label", "Prompt"), bar, el("span", "value", T("stats.tokens", `${n(m.processed)} / ${n(m.total)}`) + free));
  // Tempo nur über die neu gelesenen Token (der Cache-Anteil ist sofort da)
  const fresh = m.processed - m.cache, seconds = m.ms / 1000;
  const info = [T("chat.prompt.reading")];
  if (fresh > 0 && seconds > 0.3) {
    const rate = fresh / seconds;
    info.push(T("stats.tokPerSec", n(Math.round(rate))));
    const rest = (m.total - m.processed) / rate;
    if (rest >= 1) info.push(T("chat.prompt.remaining", rest < 90 ? Math.round(rest) + " s" : Math.round(rest / 60) + " min"));
  }
  if (m.cache > 0) info.push(T("chat.prompt.cache", n(m.cache)));
  a.progress.append(row, el("div", "muted small", info.join(" · ")));
  if (u) scrollDown(true);
}

// ------------------------------------------------------------------ Kontext und Komprimieren

/** Füllstand „45k / 128k“ neben dem Senden-Knopf; ab 70 % bzw. 80 % farbig. */
function showContext(m) {
  const info = $("#contextInfo");
  const k = (x) => x >= 1024 ? Math.round(x / 1024) + "k" : String(x);
  info.hidden = !m.used;
  if (m.size) state.contextSize = m.size;
  const button = $("#compactButton"), ring = button.querySelector(".ring");
  // Kreis im Knopf: Füllstand, grün, ab 70 % orange, ab 80 % rot; ohne bekanntes Maximum leer
  const filled = m.used && m.size ? Math.min(1, m.used / m.size) : 0;
  ring.style.setProperty("--p", Math.round(100 * filled));
  ring.className = "ring" + (filled >= 0.8 ? " full" : filled >= 0.7 ? " warn" : "");
  if (m.used) {
    // oben der Stand, darunter das Maximum
    info.replaceChildren(el("div", null, k(m.used)));
    if (m.size) info.append(el("div", "max", T("ui.context.max", k(m.size))));
    info.title = T("ui.context.title", m.used.toLocaleString(locale), m.size ? m.size.toLocaleString(locale) : "?");
    const share = m.size ? m.used / m.size : 0;
    info.classList.toggle("warn", share >= 0.7 && share < 0.8);
    info.classList.toggle("full", share >= 0.8);
  }
  button.hidden = !m.used;
  button.disabled = !m.canCompact;
}
/** Regler „wörtlich behalten“: Wert und ein Beispiel mit der Kontextgröße des aktuellen Modells (sonst 128k). */
function showCompactKeep() {
  const percent = Number($("#settingsCompactKeep").value), size = state.contextSize || 131072;
  const k = (x) => Math.round(x / 1024) + "k";
  $("#settingsCompactValue").textContent = percent + " %";
  $("#settingsCompactExample").textContent = T("settings.compactKeep.example", k(size), k(size * percent / 100));
}
$("#settingsCompactKeep").oninput = showCompactKeep;
/** Zeile im Verlauf, solange die Zusammenfassung entsteht. */
function compacting(on) {
  document.querySelectorAll(".compactLine.running, .compactProgress").forEach((x) => x.remove());
  if (on) { $("#messages").append(el("div", "compactLine running", T("chat.compacting")), el("div", "compactProgress")); compactProgress({}); scrollDown(true); }
  // der Verlauf wurde evtl. neu gezeichnet: Knöpfe wieder ausblenden, solange gearbeitet wird
  else if (state.busy) setBusy(true);
}
/** Balken unter der Trennlinie: Anteil beim Lesen des Verlaufs; beim Schreiben (Ende offen) läuft er durch. */
function compactProgress(m) {
  const box = document.querySelector(".compactProgress");
  if (!box) return;
  const known = m.total > 0 && m.processed < m.total;
  const bar = el("div", "progressBar" + (known ? "" : " endless")), fill = el("div");
  if (known) fill.style.width = (100 * m.processed / m.total) + "%";
  bar.append(fill);
  const text = known ? T("chat.compact.reading", Math.round(100 * m.processed / m.total))
    : m.written ? T("chat.compact.writing", m.written.toLocaleString(locale)) : "";
  // den laufenden Balken nicht bei jeder Meldung neu aufbauen, sonst beginnt die Bewegung immer von vorn
  const old = box.querySelector(".progressBar.endless");
  if (old && !known) box.querySelector(".small").textContent = text;
  else box.replaceChildren(bar, el("div", "muted small", text));
}
$("#compactButton").onclick = () => { if (!state.busy) { setBusy(true); post({ type: "compact", ...options() }); } };

// ------------------------------------------------------------------ Eingabe

const input = $("#messageInput");
function resizeInput() { input.style.height = "auto"; input.style.height = Math.min(input.scrollHeight, 260) + "px"; }
input.addEventListener("input", resizeInput);
input.addEventListener("keydown", (e) => {
  if (e.key === "Enter" && !e.shiftKey && !e.isComposing) { e.preventDefault(); submit(); }
});

function options() {
  return { model: $("#modelSelect").value, web: $("#toggleWeb").classList.contains("on"), browser: $("#toggleBrowser").classList.contains("on"), images: $("#toggleImages").classList.contains("on"),
           helper: $("#toggleHelper").classList.contains("on"),
           folders: state.chat.folders, mode: state.chat.mode, commands: state.chat.commands, git: state.chat.git, hub: state.chat.hub };
}

function submit() {
  if (state.busy) return;
  const t = input.value.trim();
  if (!t && !state.attachments.length) return;
  const model = state.models.find((m) => m.id === $("#modelSelect").value);
  if (!model) { toast(T("chat.noModel.settings")); return; }
  const hasImage = state.attachments.some((a) => a.mime.startsWith("image/") || a.video);
  if (hasImage && !model.vision) {
    const others = state.models.filter((m) => m.vision);
    if (others.length) {
      askVisionModel(model, others).then((choice) => { if (choice === "cancel") return; if (choice) $("#modelSelect").value = choice; send(t); });
      return;
    }
  }
  send(t);
}

function send(t) {
  setBusy(true);
  // große Dateien (Windows): ohne Inhalt, C# liest sie über den mitgeschickten Pfad („file“ = Nummer in der Liste)
  const disk = [];
  const attachments = state.attachments.map(({ name, mime, data, frames, duration, webm, file, ref }) =>
    ({ name, mime, data, frames, duration, webm, ref, file: file ? disk.push(file) - 1 : undefined }));
  const msg = { type: "send", text: t, attachments, ...options() };
  if (disk.length) window.chrome.webview.postMessageWithAdditionalObjects(msg, disk); else post(msg);
  input.value = ""; resizeInput();
  state.attachments = []; showAttachments();
}

/** Dialog: Modell sieht keine Bilder → zu einem Bild-Modell wechseln? Ergebnis: Modell-ID, "" (trotzdem) oder "cancel". */
function askVisionModel(model, others) {
  return new Promise((resolve) => {
    const m = el("div", "modal"); const box = el("div", "modalContent");
    box.append(el("h2", null, T("vision.title")), el("p", null, T("vision.question", model.name)));
    const choice = el("select"); for (const a of others) { const o = el("option", null, a.name); o.value = a.id; choice.append(o); }
    box.append(choice);
    const k = el("div", "dialogButtons");
    const cancel = el("button", "btn flat", T("common.cancel")), anyway = el("button", "btn", T("vision.anyway")), yes = el("button", "btn accent", T("vision.switch"));
    k.append(cancel, anyway, yes); box.append(el("p", "muted small", T("vision.hint")), k);
    m.append(box); document.body.append(m);
    const close = (w) => { m.remove(); resolve(w); };
    cancel.onclick = () => close("cancel"); anyway.onclick = () => close(""); yes.onclick = () => close(choice.value);
    yes.focus();
  });
}

function setBusy(on) {
  state.busy = on;
  document.body.classList.toggle("busy", on);   // Löschen-Knöpfe ausblenden, solange eine Antwort läuft
  const b = $("#sendButton");
  b.textContent = on ? T("ui.stop") : T("ui.send");
  b.classList.toggle("accent", !on);
  if (!on) regenerateButton();
  else { document.querySelectorAll(".regenerateButton, .editButton").forEach((x) => x.remove()); document.querySelectorAll(".continueButton").forEach((b) => b.hidden = true); }
}
$("#sendButton").onclick = () => state.busy ? post({ type: "stop" }) : submit();
for (const s of ["#toggleWeb", "#toggleBrowser", "#toggleImages", "#toggleHelper"])
  $(s).onclick = (e) => { e.currentTarget.classList.toggle("on"); const o = options(); post({ type: "toolToggles", web: o.web, browser: o.browser, images: o.images, helper: o.helper }); };
$("#modelSelect").onchange = () => { showStatus(); post({ type: "contextFor", model: $("#modelSelect").value }); };

// ------------------------------------------------------------------ Anhänge (Datei-Auswahl, Ziehen, Strg+V)

// Größe der Anhänge (wie ChatRunner.MaxAttachmentBytes): Bilder 50 MB, Videos 200 MB, sonst 1 GB – über 25 MB liest C#
// die Datei selbst vom Datenträger (nur Windows: WebView2 schickt den Pfad mit); sonst geht alles als Base64, dann 50 MB.
const MB = 1024 * 1024, BRIDGE_MAX = 25 * MB;
const viaPath = () => IS_WINDOWS && !!window.chrome?.webview?.postMessageWithAdditionalObjects;
function attachLimit(file, mime, fromDisk) {
  const video = !!videoType(file) || VIDEO_TYPES.includes(mime);
  if ((mime || file.type || "").startsWith("image/") && !video) return 50 * MB;
  if (!fromDisk) return 50 * MB;
  return video ? 200 * MB : 1024 * MB;
}
// llama.cpp liest nur PNG, JPEG, GIF und BMP – andere Bildformate (WebP, AVIF, …) vorher in PNG umwandeln
const IMAGE_OK = ["image/png", "image/jpeg", "image/gif", "image/bmp"];
async function toPng(file) {
  const bmp = await createImageBitmap(file);
  const c = document.createElement("canvas");
  c.width = bmp.width; c.height = bmp.height;
  c.getContext("2d").drawImage(bmp, 0, 0);
  bmp.close();
  const blob = await new Promise((ok) => c.toBlob(ok, "image/png"));
  const name = (file.name || "bild").replace(/\.[^.]+$/, "") + ".png";
  return new File([blob], name, { type: "image/png" });
}
// Animationen (GIF, WebP, MP4, WebM): Datei bleibt, wie sie ist (Modelle mit Video bekommen sie so); dazu 12 Einzelbilder
// für Modelle ohne Video. Kann der eingebaute Browser nicht zerlegen (z. B. Linux), zerlegt der Bild-Server (ffmpeg).
const FRAME_COUNT = 12, FRAME_SIZE = 768;
const VIDEO_TYPES = ["video/mp4", "video/webm"];
function videoType(file) {
  if (VIDEO_TYPES.includes(file.type)) return file.type;
  const ext = (file.name || "").toLowerCase().split(".").pop();
  return ext === "mp4" ? "video/mp4" : ext === "webm" ? "video/webm" : null;
}
/** Bild (ImageBitmap, VideoFrame oder <video>) verkleinert als PNG (Base64 ohne Kopf). */
async function framePng(source, w, h) {
  const scale = Math.min(1, FRAME_SIZE / Math.max(w, h));
  const c = document.createElement("canvas");
  c.width = Math.max(1, Math.round(w * scale)); c.height = Math.max(1, Math.round(h * scale));
  c.getContext("2d").drawImage(source, 0, 0, c.width, c.height);
  return c.toDataURL("image/png").split(",")[1];
}
/** Bis zu FRAME_COUNT gleichmäßig verteilte Nummern aus n Bildern. */
function spread(n) {
  const k = Math.min(n, FRAME_COUNT), list = [];
  for (let i = 0; i < k; i++) { const x = k === 1 ? 0 : Math.round(i * (n - 1) / (k - 1)); if (!list.includes(x)) list.push(x); }
  return list;
}
/** GIF/WebP: Einzelbilder per ImageDecoder; null = nicht animiert oder nicht zerlegbar. */
async function imageFrames(file) {
  if (typeof ImageDecoder === "undefined") return null;
  const dec = new ImageDecoder({ data: await file.arrayBuffer(), type: file.type });
  try {
    await dec.tracks.ready;
    const track = dec.tracks.selectedTrack;
    if (!track || !track.animated) return null;
    await dec.completed;
    if (track.frameCount < 2) return null;
    const frames = [];
    let duration = 0;
    for (const i of spread(track.frameCount)) {
      const { image } = await dec.decode({ frameIndex: i });
      frames.push({ data: await framePng(image, image.displayWidth, image.displayHeight), t: (image.timestamp || 0) / 1e6 });
      duration = Math.max(duration, ((image.timestamp || 0) + (image.duration || 0)) / 1e6);
      image.close();
    }
    return { frames, duration: duration || null };
  } finally { dec.close(); }
}
/** MP4/WebM: Einzelbilder über <video> (Spulen und Abzeichnen); null = nicht abspielbar. */
async function videoFrames(file) {
  const url = URL.createObjectURL(file);
  const v = document.createElement("video");
  v.muted = true; v.preload = "auto"; v.playsInline = true;
  const wait = (event) => new Promise((ok, fail) => {
    const timer = setTimeout(() => fail(new Error("timeout")), 10000);
    v.addEventListener(event, () => { clearTimeout(timer); ok(); }, { once: true });
    v.addEventListener("error", () => { clearTimeout(timer); fail(new Error("video")); }, { once: true });
  });
  try {
    const loaded = wait("loadeddata"); v.src = url; await loaded;
    const d = v.duration;
    if (!isFinite(d) || d <= 0 || !v.videoWidth) return null;
    const frames = [];
    for (let i = 0; i < FRAME_COUNT; i++) {
      const t = d * (i + 0.5) / FRAME_COUNT;
      const seeked = wait("seeked"); v.currentTime = t; await seeked;
      frames.push({ data: await framePng(v, v.videoWidth, v.videoHeight), t });
    }
    return { frames, duration: d };
  } catch { return null; }
  finally { v.removeAttribute("src"); v.load(); URL.revokeObjectURL(url); }
}
/**
 * GIF/WebP als WebM aufnehmen, für Modelle mit Video (llama.cpp liest GIF/WebP nur als Standbild). Nur wenn es auf diesem
 * Rechner kein ffmpeg gibt (sonst wandelt der Chat selbst um). Läuft in Echtzeit; null = nicht möglich oder zu lang.
 */
const WEBM_MAX_SECONDS = 30;
async function recordWebm(file) {
  if (state.settings?.ffmpeg !== false || typeof ImageDecoder === "undefined" || typeof MediaRecorder === "undefined") return null;
  const type = ["video/webm;codecs=vp9", "video/webm;codecs=vp8", "video/webm"].find((t) => MediaRecorder.isTypeSupported(t));
  if (!type) return null;
  const dec = new ImageDecoder({ data: await file.arrayBuffer(), type: file.type });
  try {
    await dec.tracks.ready; await dec.completed;
    const n = dec.tracks.selectedTrack?.frameCount || 0;
    if (n < 2) return null;
    const first = (await dec.decode({ frameIndex: 0 })).image;
    const scale = Math.min(1, FRAME_SIZE / Math.max(first.displayWidth, first.displayHeight));
    const c = document.createElement("canvas");
    c.width = Math.max(2, Math.round(first.displayWidth * scale / 2) * 2); c.height = Math.max(2, Math.round(first.displayHeight * scale / 2) * 2);
    first.close();
    const g = c.getContext("2d");
    const chunks = [], rec = new MediaRecorder(c.captureStream(30), { mimeType: type });
    rec.ondataavailable = (e) => { if (e.data.size) chunks.push(e.data); };
    const stopped = new Promise((ok) => { rec.onstop = ok; });
    let total = 0;
    rec.start();
    for (let i = 0; i < n; i++) {
      const { image } = await dec.decode({ frameIndex: i });
      const ms = Math.max(20, (image.duration || 100000) / 1000);
      total += ms;
      g.fillStyle = "#000"; g.fillRect(0, 0, c.width, c.height);
      g.drawImage(image, 0, 0, c.width, c.height);
      image.close();
      if (total > WEBM_MAX_SECONDS * 1000) { rec.stop(); await stopped; return null; }
      await new Promise((ok) => setTimeout(ok, ms));
    }
    rec.stop(); await stopped;
    const blob = new Blob(chunks, { type: "video/webm" });
    if (!blob.size) return null;
    const url = await new Promise((ok, fail) => { const r = new FileReader(); r.onload = () => ok(r.result); r.onerror = () => fail(r.error); r.readAsDataURL(blob); });
    return String(url).split(",")[1] || null;
  } catch { return null; }
  finally { dec.close(); }
}
/** Erstes Einzelbild als Vorschau (Data-URL). */
const framePreview = (f) => f ? "data:image/png;base64," + f.data : null;
/** WebP mit Animations-Bit (VP8X, Bit 1) – auch ohne ImageDecoder erkennbar. */
async function animatedWebp(file) {
  const b = new Uint8Array(await file.slice(0, 32).arrayBuffer());
  const s = (i, n) => String.fromCharCode(...b.slice(i, i + n));
  return b.length > 21 && s(0, 4) === "RIFF" && s(8, 4) === "WEBP" && s(12, 4) === "VP8X" && (b[20] & 2) !== 0;
}
/** still = nur ein Bild gebraucht (Eingaben im Bild-Reiter): keine Animation, WebP wie bisher als PNG. */
async function readFile(file, still) {
  const original = file;
  const vtype = still ? null : videoType(file);
  if (vtype) {
    const r = await readFileRaw(file, vtype, true);
    const split = await videoFrames(file);
    return { ...r, frames: split?.frames, duration: split?.duration, preview: framePreview(split?.frames?.[0]), video: true };
  }
  if (!still && (file.type === "image/gif" || file.type === "image/webp")) {
    let split = null;
    try { split = await imageFrames(file); } catch { /* nicht zerlegbar: der Bild-Server versucht es */ }
    if (split || (file.type === "image/webp" && await animatedWebp(file))) {
      const r = await readFileRaw(file, null, true);
      const webm = split ? await recordWebm(file) : null;
      return { ...r, frames: split?.frames, duration: split?.duration, webm };
    }
  }
  if (file.type.startsWith("image/") && !IMAGE_OK.includes(file.type)) {
    try { file = await toPng(file); } catch { /* nicht lesbar: wie es ist anhängen */ }
  }
  return readFileRaw(file, null, file === original);
}
/** fromDisk: die Datei selbst (nicht umgewandelt) – über 25 MB schickt Windows dann nur den Pfad. */
function readFileRaw(file, mime, fromDisk) {
  return new Promise((ok, fail) => {
    const byPath = fromDisk && viaPath() && file.size > BRIDGE_MAX;
    const max = attachLimit(file, mime, byPath);
    if (file.size > max) { fail(new Error(T("attach.tooLarge", file.name || "", Math.round(max / MB)))); return; }
    if (byPath) {
      ok({ name: file.name || "datei", mime: mime || file.type || "application/octet-stream", file, preview: file.type.startsWith("image/") ? URL.createObjectURL(file) : null });
      return;
    }
    const r = new FileReader();
    r.onload = () => ok({ name: file.name || "bild.png", mime: mime || file.type || "application/octet-stream", data: String(r.result).split(",")[1] || "", preview: file.type.startsWith("image/") ? r.result : null });
    r.onerror = () => fail(r.error);
    r.readAsDataURL(file);
  });
}
async function addAttachments(list) {
  for (const d of list) { try { state.attachments.push(await readFile(d)); } catch (e) { toast(e.message); } }
  showAttachments(); input.focus();
}
function showAttachments() {
  const z = $("#attachments"); z.innerHTML = "";
  state.attachments.forEach((a, i) => {
    const v = el("div", "attachmentPreview");
    if (a.preview) { const img = el("img"); img.src = a.preview; v.append(img); } else v.append(el("span", null, a.video ? "🎞" : "📄"));
    v.append(el("span", null, a.name));
    const x = el("button", null, "✕"); x.title = T("common.remove"); x.onclick = () => { state.attachments.splice(i, 1); showAttachments(); };
    v.append(x); z.append(v);
  });
}
$("#fileInput").onchange = (e) => { addAttachments([...e.target.files]); e.target.value = ""; };

document.addEventListener("paste", (e) => {
  const files = [...(e.clipboardData?.items || [])].filter((i) => i.kind === "file").map((i) => i.getAsFile()).filter(Boolean);
  const target = e.target;
  if (!files.length) {
    // Text: wenn nicht schon in einem Eingabefeld, in die Chat-Eingabe
    if (!(target instanceof HTMLTextAreaElement || target instanceof HTMLInputElement) && !$("#chatView").hidden) { input.focus(); }
    return;
  }
  e.preventDefault();
  if (!$("#imageView").hidden) { setImageInput(activeDropField(), files[0]); return; }
  addAttachments(files);
});

for (const type of ["dragenter", "dragover"]) document.addEventListener(type, (e) => { e.preventDefault(); if (!state.dragChat && !files.drag && !$("#chatView").hidden) $("#composer").classList.add("dragOver"); });
document.addEventListener("dragleave", (e) => { if (!e.relatedTarget) $("#composer").classList.remove("dragOver"); });
document.addEventListener("drop", (e) => {
  e.preventDefault(); $("#composer").classList.remove("dragOver");
  const files = [...(e.dataTransfer?.files || [])];
  if (!files.length) return;
  if (!$("#imageView").hidden) { const zone = e.target.closest?.(".dropZone"); setImageInput(zone?.dataset.field || activeDropField(), files[0]); return; }
  addAttachments(files);
});

// ------------------------------------------------------------------ Bilder: Rechtsklick, Großansicht

function setupImage(img, original, extra) {
  img.dataset.zoom = "1";
  img.addEventListener("click", () => openLightbox(img));
  img.addEventListener("contextmenu", (e) => {
    e.preventDefault();
    const entries = [
      [T("image.menu.saveAs"), () => post({ type: "saveImage", url: img.src, original })],
      [T("image.menu.copy"), () => post({ type: "copyImage", url: img.src })],
      [T("image.menu.attach"), () => { showTab("chatView"); post({ type: "imageAsAttachment", url: img.src, target: "chat" }); }],
      [T("image.menu.input"), () => { showTab("imageView"); post({ type: "imageAsAttachment", url: img.src, target: "image" }); }, !!state.imagesOff],
      [T("image.menu.large"), () => img.click()],
      [T("image.menu.prompt"), () => post({ type: "imageInfo", original, url: img.src })],
      [T("image.menu.props"), () => post({ type: "imageProps", original, url: img.src })],
      ...(extra || []),
    ];
    showMenu(e.clientX, e.clientY, entries);
  });
}
/** Eigenes Kontextmenü. entries: [Text, Aktion, ausgegraut?] oder null (Trennlinie). Fokus und Auswahl bleiben, wo sie sind. */
function showMenu(x, y, entries) {
  const m = $("#contextMenu"); m.innerHTML = "";
  for (const entry of entries) {
    if (!entry) { if (m.lastChild && m.lastChild.tagName !== "HR") m.append(el("hr")); continue; }
    const [t, f, disabled] = entry;
    const b = el("button", null, t); b.disabled = !!disabled;
    b.onmousedown = (e) => e.preventDefault();
    b.onclick = () => { m.hidden = true; f(); };
    m.append(b);
  }
  if (m.lastChild?.tagName === "HR") m.lastChild.remove();
  m.hidden = false;
  m.style.left = Math.min(x, innerWidth - m.offsetWidth - 8) + "px";
  m.style.top = Math.min(y, innerHeight - m.offsetHeight - 8) + "px";
}
document.addEventListener("click", (e) => { if (!e.target.closest("#contextMenu")) $("#contextMenu").hidden = true; });

// Rechtsklick überall: das eingebaute Menü der Webansicht (Zurück, Aktualisieren, Teilen …) ist aus. Bilder, Chats und
// Dateien haben eigene Menüs (preventDefault dort); sonst Textfelder bzw. markierter Text.
const TEXT_INPUTS = ["text", "search", "url", "email", "number", "password", "tel", ""];
let pasteTarget = null;
document.addEventListener("contextmenu", (e) => {
  if (e.defaultPrevented) return;
  e.preventDefault();
  const field = e.target.closest?.("textarea, input");
  if (field && (field.tagName === "TEXTAREA" || TEXT_INPUTS.includes(field.getAttribute("type") || ""))) { fieldMenu(e, field); return; }
  const text = String(getSelection() || "");
  if (text) showMenu(e.clientX, e.clientY, [[T("common.copy"), () => post({ type: "copyText", text })]]);
  else $("#contextMenu").hidden = true;
});

/** Menü für Eingabefelder: Ausschneiden, Kopieren, Einfügen, Alles markieren (Änderungen über execCommand: Strg+Z geht). */
function fieldMenu(e, field) {
  const start = field.selectionStart ?? 0, end = field.selectionEnd ?? 0;
  const selected = field.value.slice(start, end);
  const secret = field.type === "password";
  const editable = !field.readOnly && !field.disabled;
  const restore = () => { field.focus(); try { field.setSelectionRange(start, end); } catch { } };
  showMenu(e.clientX, e.clientY, [
    [T("common.cut"), () => { post({ type: "copyText", text: selected }); restore(); document.execCommand("delete"); }, !selected || !editable || secret],
    [T("common.copy"), () => post({ type: "copyText", text: selected }), !selected || secret],
    [T("common.paste"), () => { pasteTarget = { field, start, end }; post({ type: "pasteText" }); }, !editable],
    null,
    [T("common.selectAll"), () => { field.focus(); field.select(); }, !field.value],
  ]);
}

/** Antwort auf „Einfügen“: Text aus der Zwischenablage an der gemerkten Stelle einsetzen; ein Bild wie bei Strg+V übernehmen. */
function pasteText(text, image) {
  const t = pasteTarget; pasteTarget = null;
  if (text == null && image && t) {
    const bytes = Uint8Array.from(atob(image), (c) => c.charCodeAt(0));
    const file = new File([bytes], "clipboard.png", { type: "image/png" });
    if (!$("#imageView").hidden) setImageInput(activeDropField(), file);
    else if (t.field === input) addAttachments([file]);
    return;
  }
  if (!t || text == null || !t.field.isConnected) return;
  t.field.focus();
  try { t.field.setSelectionRange(t.start, t.end); } catch { }
  if (t.field.tagName !== "TEXTAREA") text = text.replace(/\r?\n/g, " ");
  document.execCommand("insertText", false, text);
}
// ------------------------------------------------------------------ Aufklapplisten
// Die eingebaute Liste von <select> zeichnet Windows: immer rund und mit eigener Markierung. Darum öffnet ein Klick (oder
// Alt+↓, F4, Leertaste, Enter) eine eigene Liste im Stil des Kontextmenüs – sie folgt Design, Form und Akzentfarbe.
// Gewählt wird wie gewohnt: Maus, Pfeiltasten, Pos1/Ende, Bild↑/↓, Anfangsbuchstabe, Enter; Esc oder Tab schließt.
const selectList = el("div"); selectList.id = "selectList"; selectList.hidden = true; document.body.append(selectList);
let openSelect = null, selectActive = -1;

const isDropdown = (t) => t instanceof HTMLSelectElement && !t.multiple && t.size <= 1;

function openSelectList(s) {
  if (s.disabled) return;
  closeSelectList();
  selectList.innerHTML = "";
  for (const child of s.children) {
    if (child.tagName === "OPTGROUP") {
      selectList.append(el("div", "optGroup", child.label));
      for (const o of child.children) addSelectOption(o);
    } else if (child.tagName === "OPTION") addSelectOption(child);
  }
  openSelect = s;
  s.classList.add("open");
  s.focus();
  selectList.hidden = false;
  // Unter dem Feld, mindestens so breit; passt sie unten nicht, nach oben aufklappen
  const r = s.getBoundingClientRect(), gap = 4, edge = 8;
  selectList.style.minWidth = r.width + "px";
  selectList.style.maxHeight = "none";
  const below = innerHeight - r.bottom - gap - edge, above = r.top - gap - edge;
  const up = selectList.offsetHeight > below && above > below;
  selectList.style.maxHeight = Math.max(80, Math.min(up ? above : below, 420)) + "px";
  selectList.style.left = Math.max(edge, Math.min(r.left, innerWidth - selectList.offsetWidth - edge)) + "px";
  selectList.style.top = (up ? r.top - gap - selectList.offsetHeight : r.bottom + gap) + "px";
  setSelectActive(s.selectedIndex);
}

function addSelectOption(o) {
  const d = el("div", "option" + (o.selected ? " selected" : "") + (o.disabled ? " disabled" : ""), o.textContent);
  d.dataset.index = o.index;
  if (o.title) d.title = o.title;
  selectList.append(d);
}

function closeSelectList() {
  if (!openSelect) return;
  openSelect.classList.remove("open");
  openSelect = null;
  selectList.hidden = true;
}

function setSelectActive(i) {
  selectActive = i;
  for (const d of selectList.querySelectorAll(".option")) {
    const on = +d.dataset.index === i;
    d.classList.toggle("active", on);
    if (on) d.scrollIntoView({ block: "nearest" });
  }
}

function chooseSelect(i) {
  const s = openSelect;
  closeSelectList();
  if (!s || i < 0 || s.options[i]?.disabled) return;
  if (s.selectedIndex !== i) {
    s.selectedIndex = i;
    s.dispatchEvent(new Event("input", { bubbles: true }));
    s.dispatchEvent(new Event("change", { bubbles: true }));
  }
}

/** Nächste wählbare Zeile ab i in Richtung step (überspringt ausgegraute). */
function nextSelectable(i, step) {
  const o = openSelect.options;
  for (let k = i + step; k >= 0 && k < o.length; k += step) if (!o[k].disabled) return k;
  return i;
}

selectList.addEventListener("mousedown", (e) => e.preventDefault());   // Fokus bleibt auf dem Feld
selectList.addEventListener("mousemove", (e) => {
  const d = e.target.closest(".option:not(.disabled)");
  if (d && +d.dataset.index !== selectActive) setSelectActive(+d.dataset.index);
});
selectList.addEventListener("click", (e) => {
  const d = e.target.closest(".option:not(.disabled)");
  if (d) chooseSelect(+d.dataset.index);
});
document.addEventListener("mousedown", (e) => {
  if (e.target.closest?.("#selectList")) return;
  if (isDropdown(e.target) && e.button === 0) {
    e.preventDefault();
    if (openSelect === e.target) closeSelectList(); else openSelectList(e.target);
    return;
  }
  closeSelectList();
}, true);
document.addEventListener("keydown", (e) => {
  if (!openSelect) {
    if (isDropdown(e.target) && (e.key === "F4" || e.key === " " || e.key === "Enter" || (e.altKey && (e.key === "ArrowDown" || e.key === "ArrowUp")))) {
      e.preventDefault();
      openSelectList(e.target);
    }
    return;
  }
  const n = openSelect.options.length, page = 8;
  let i = selectActive;
  switch (e.key) {
    case "ArrowDown": i = nextSelectable(i, 1); break;
    case "ArrowUp": i = nextSelectable(i, -1); break;
    case "Home": i = nextSelectable(-1, 1); break;
    case "End": i = nextSelectable(n, -1); break;
    case "PageDown": i = nextSelectable(Math.min(n - 1, i + page) - 1, 1); break;
    case "PageUp": i = nextSelectable(Math.max(0, i - page) + 1, -1); break;
    case "Enter": case " ": e.preventDefault(); e.stopImmediatePropagation(); chooseSelect(selectActive); return;
    case "Escape": case "F4": e.preventDefault(); e.stopImmediatePropagation(); closeSelectList(); return;
    case "Tab": closeSelectList(); return;
    default:
      if (e.key.length === 1 && !e.ctrlKey && !e.altKey) {
        // Anfangsbuchstabe: nächster Eintrag, der damit beginnt (Sinnbilder wie 👁 am Anfang zählen nicht)
        const key = e.key.toLowerCase(), o = openSelect.options;
        for (let k = 1; k <= n; k++) {
          const j = (selectActive + k) % n;
          if (!o[j].disabled && o[j].textContent.replace(/^[^\p{L}\p{N}]+/u, "").toLowerCase().startsWith(key)) { i = j; break; }
        }
        break;
      }
      return;
  }
  e.preventDefault();
  e.stopImmediatePropagation();
  setSelectActive(i);
}, true);
// Seite rollt (nicht die Liste selbst), Fenstergröße ändert sich oder das Fenster verliert den Fokus: Liste zu
document.addEventListener("scroll", (e) => { if (openSelect && e.target !== selectList) closeSelectList(); }, true);
addEventListener("resize", closeSelectList);
addEventListener("blur", closeSelectList);

$("#lightbox").onclick = () => { $("#lightbox").hidden = true; lightboxPc = false; };

/** Großansicht; ← → blättern durch die Bilder derselben Liste (Galerie bzw. Chat). */
let lightboxList = [], lightboxIndex = 0;
function openLightbox(img) {
  lightboxPc = false;
  const scope = img.closest("#gallery, #messages") || img.parentElement;
  lightboxList = [...scope.querySelectorAll("img[data-zoom]")];
  lightboxIndex = Math.max(0, lightboxList.indexOf(img));
  showLightbox();
}
function showLightbox() {
  const l = $("#lightbox"), img = lightboxList[lightboxIndex];
  if (!img) return;
  l.querySelector("img").src = img.src;
  $("#lightboxPrev").hidden = $("#lightboxNext").hidden = lightboxList.length < 2;
  $("#lightboxCount").textContent = lightboxList.length > 1 ? `${lightboxIndex + 1} / ${lightboxList.length}` : "";
  l.hidden = false;
}
// Großansicht der „ComfyUI Bilder“: blättert über die Vorschau rechts (die Bilder kommen einzeln über den Bild-MCP)
let lightboxPc = false;
function openPcLightbox(m) { lightboxPc = true; lightboxList = []; showPcLightbox(m); }
function showPcLightbox(m) {
  const l = $("#lightbox"), n = pcImages.list.length;
  if (m.preview?.kind === "video") { l.hidden = true; return; }   // Videos laufen nur in der Ansicht rechts
  l.querySelector("img").src = m.preview?.data || "";
  const i = pcImages.list.findIndex((x) => x.path === m.path);
  $("#lightboxPrev").hidden = $("#lightboxNext").hidden = n < 2;
  $("#lightboxCount").textContent = n > 1 ? `${i + 1} / ${n}` : "";
  l.hidden = false;
}
function stepLightbox(d) {
  if (lightboxPc) { stepPcImage(d, 0); return; }
  if (lightboxList.length < 2) return;
  lightboxIndex = (lightboxIndex + d + lightboxList.length) % lightboxList.length;
  showLightbox();
}
$("#lightboxPrev").onclick = (e) => { e.stopPropagation(); stepLightbox(-1); };
$("#lightboxNext").onclick = (e) => { e.stopPropagation(); stepLightbox(1); };
document.addEventListener("keydown", (e) => {
  if ($("#lightbox").hidden) return;
  if (e.key === "ArrowLeft") { e.preventDefault(); stepLightbox(-1); }
  if (e.key === "ArrowRight") { e.preventDefault(); stepLightbox(1); }
});
// ------------------------------------------------------------------ „Prompt anzeigen“ (Rechtsklick auf fertige Bilder)

let imageInfoMeta = null;
// Angaben, die der Bild-MCP im PNG speichert (Text-Block „lokalki“), in der Reihenfolge der Anzeige
// Beschriftung: Schlüssel imageInfo.field.<name>
const INFO_FIELDS = ["recipe", "tool", "seed", "prompt", "character", "character_details", "outfit", "negative", "style", "extras", "crop", "border", "format", "width", "height", "target_size", "cm", "strength", "variants", "output", "size", "file"];

function showImageInfo(m) {
  const info = m.info;
  if (!info) { toast(m.error || T("imageInfo.none")); return; }
  const meta = { ...info };
  // Rückfall Galerie: Rezept und Seed stehen im Ausgabetext des Bild-MCP
  for (const [k, re] of [["recipe", /^Rezept: (\S+)/m], ["seed", /^Seed: (\d+)/m]]) {
    const x = (info.text || "").match(re); if (x && !meta[k]) meta[k] = x[1];
  }
  if (meta.image_width && meta.image_height) meta.size = `${meta.image_width} × ${meta.image_height} px`;
  imageInfoMeta = meta;
  const body = $("#imageInfoBody"); body.innerHTML = "";
  const row = (box, label, value, long) => {
    const v = el("div", "value" + (long ? " long" : ""), String(value));
    const k = el("button", "btn flat", T("common.copy")); k.onclick = () => { post({ type: "copyText", text: String(value) }); toast(T("common.copied.toast")); };
    box.append(el("div", "key", label), v, k);
  };
  for (const k of INFO_FIELDS) {
    const label = T("imageInfo.field." + k);
    if (meta[k] == null || meta[k] === "") continue;
    row(body, label, k === "tool" ? toolLabel(meta[k]).replace(/^(🖼|🎞) /u, "") : meta[k], k === "prompt" || k === "negative");
  }
  if (meta.full_prompt || meta.full_negative) {
    const d = el("details"); d.append(el("summary", "muted small", T("imageInfo.fullPrompt")));
    const inner = el("div"); d.append(inner);
    if (meta.full_prompt) row(inner, Array.isArray(meta.full_regions) ? T("imageInfo.shared") : T("imageInfo.field.prompt"), meta.full_prompt, true);
    // getrennte Figuren: je Figur ein eigener Bereich mit eigenem Prompt (von links nach rechts)
    if (Array.isArray(meta.full_regions)) meta.full_regions.forEach((t, i) => row(inner, "Bereich " + (i + 1), t, true));
    if (meta.full_negative) row(inner, T("imageInfo.negative"), meta.full_negative, true);
    body.append(d);
  }
  const note = { comfyui: T("imageInfo.source.comfyui"),
                 gallery: T("imageInfo.source.gallery"),
                 none: T("imageInfo.none") }[meta.source];
  $("#imageInfoNote").textContent = note || ""; $("#imageInfoNote").hidden = !note;
  $("#imageInfoTitle").textContent = T("imageInfo.title") + (m.name ? " – " + m.name : "");
  $("#imageInfoApply").disabled = !!state.imagesOff || !(meta.prompt || meta.full_prompt);
  $("#imageInfoDialog").hidden = false;
}
$("#imageInfoClose").onclick = () => $("#imageInfoDialog").hidden = true;
$("#imageInfoCopy").onclick = () => {
  const m = imageInfoMeta; if (!m) return;
  const lines = INFO_FIELDS.filter((k) => m[k] != null && m[k] !== "").map((k) => `${T("imageInfo.field." + k)}: ${m[k]}`);
  post({ type: "copyText", text: lines.join("\n") }); toast("Kopiert.");
};
// ------------------------------------------------------------------ Eigenschaften eines Bildes (Datei-Angaben)

/** Seitenverhältnis als Text: gängiges Format (16:9, 3:2 …), bei kleiner Abweichung mit „≈“, dazu Quer-/Hochformat. */
function aspectLabel(w, h) {
  const r = w / h;
  let best = null;
  for (const [a, b] of [[1, 1], [5, 4], [4, 3], [3, 2], [16, 10], [16, 9], [2, 1], [21, 9]])
    for (const [x, y] of a === b ? [[a, b]] : [[a, b], [b, a]]) {
      const d = Math.abs(r - x / y) / (x / y);
      if (!best || d < best.d) best = { x, y, d };
    }
  const gcd = (a, b) => (b ? gcd(b, a % b) : a), g = gcd(w, h);
  const ratio = best.d < 0.005 ? `${best.x}:${best.y}` : best.d < 0.03 ? `≈ ${best.x}:${best.y}`
    : w / g <= 32 && h / g <= 32 ? `${w / g}:${h / g}` : `${decimal(r.toFixed(2))}:1`;
  return ratio + " · " + (w === h ? T("imageProps.square") : w > h ? T("imageProps.landscape") : T("imageProps.portrait"));
}

const COLOR_MODES = new Set(["RGBA", "P", "L", "LA", "PA", "1"]);   // Schlüssel imageProps.mode.<modus>; RGB, CMYK … bleiben
let imagePropsLines = [];

function showImageProps(m) {
  const p = m.props;
  if (!p) { toast(m.error || T("imageProps.none")); return; }
  const body = $("#imagePropsBody"); body.innerHTML = ""; imagePropsLines = [];
  const date = (s) => new Date(s * 1000).toLocaleString(locale, { dateStyle: "medium", timeStyle: "short" });
  const row = (label, value) => {
    if (value == null || value === "") return;
    const k = el("button", "btn flat", T("common.copy")); k.onclick = () => { post({ type: "copyText", text: String(value) }); toast(T("common.copied.toast")); };
    body.append(el("div", "key", label), el("div", "value", String(value)), k);
    imagePropsLines.push(`${label}: ${value}`);
  };
  row(T("imageProps.file"), p.file);
  if (p.source === "pc") row(T("imageProps.folder"), p.folder ? T("imageProps.folder.sub", p.folder) : T("imageProps.folder.pictures"));
  row(T("imageProps.format"), p.format);
  if (p.width && p.height) {
    row(T("imageProps.resolution"), `${p.width} × ${p.height} px (${decimal((p.width * p.height / 1e6).toFixed(1))} MP)`);
    row(T("imageProps.aspect"), aspectLabel(p.width, p.height));
  }
  if (p.size != null) row(T("imageProps.size"), T("imageProps.size.bytes", formatSize(p.size), p.size.toLocaleString(locale)));
  if (p.mode) row(T("imageProps.colorMode"), COLOR_MODES.has(p.mode) ? T("imageProps.mode." + p.mode) : p.mode);
  if (p.alpha != null) row(T("imageProps.alpha"), p.alpha ? T("common.yes") : T("common.no"));
  if (p.frames || p.duration) row(T("imageProps.animation"), [p.frames ? T("imageProps.frames", p.frames) : "", p.fps ? T("imageProps.fps", decimal(p.fps)) : "",
    p.duration ? `${decimal(p.duration)} s` : ""].filter(Boolean).join(" · "));
  if (p.created) row(T("imageProps.created"), date(p.created));
  if (p.modified && p.modified !== p.created) row(T("imageProps.modified"), date(p.modified));
  if (p.siblings?.length) row(T("imageProps.siblings"), p.siblings.map((s) => `${s.file} (${formatSize(s.size)})`).join(", "));
  const note = p.source === "local" ? (m.error ? T("imageProps.localCopy.error", m.error) : T("imageProps.localCopy"))
    : p.error ? T("imageProps.readError", p.error) : "";
  $("#imagePropsNote").textContent = note; $("#imagePropsNote").hidden = !note;
  $("#imagePropsTitle").textContent = T("imageProps.title") + (m.name ? " – " + m.name : "");
  $("#imagePropsDialog").hidden = false;
}
$("#imagePropsClose").onclick = () => $("#imagePropsDialog").hidden = true;
$("#imagePropsCopy").onclick = () => { post({ type: "copyText", text: imagePropsLines.join("\n") }); toast("Kopiert."); };

/** Werkzeug, Rezept, Seed, Prompt (Karten werden wieder Karten) und übrige Felder in den Reiter „Bilder“. */
$("#imageInfoApply").onclick = () => {
  const meta = imageInfoMeta; if (!meta) return;
  showTab("imageView");
  const s = $("#imageTool");
  if (meta.tool && [...s.options].some((o) => o.value === meta.tool)) s.value = meta.tool;
  showImageFields();
  const set = (k, v) => {
    const f = $(`#imageFields [data-field="${k}"]`);
    if (!f || v == null || v === "") return;
    if (f.type === "checkbox") { f.checked = v === true || /^(true|1|on|ja)$/i.test(String(v)); return; }
    if (f.tagName === "SELECT" && ![...f.options].some((o) => o.value === String(v))) f.append(Object.assign(el("option", null, String(v)), { value: String(v) }));
    f.value = String(v);
  };
  set("recipe", meta.recipe);   // zuerst: die Karten richten sich nach der Modellfamilie des Rezepts
  const withCards = typeof cardsLoad === "function" && toolHasPrompt() && cards.catalog;
  let own = meta.prompt || meta.full_prompt || "", ownNegative = meta.negative || "";
  // Ausschnitt aus dem Feld (ältere Bilder) → Karte „Bildausschnitt“, sofern im Prompt keine steht
  const cropTag = { full_body: "full body", upper_body: "upper body", shoulders: "portrait", head: "close-up" }[meta.crop];
  if (withCards && cropTag && !/\b(full body|upper body|cowboy shot|portrait|close-up|lower body|out of frame)\b/i.test(own))
    own = [cropTag, own].filter(Boolean).join(", ");
  if (withCards) ({ own, ownNegative } = cardsLoad({ ...meta, prompt: own }));
  else for (const k of ["character", "character_details", "outfit", "style", "extras"]) set(k, meta[k]);
  set("prompt", own); set("negative", ownNegative);
  for (const k of ["format", "target_size", "crop", "border", "seed", "width", "height", "cm", "output", "variants", "strength", "face_fix"]) set(k, meta[k]);
  if (withCards) { showImageLeft(); sceneChanged(); }
  $("#imageInfoDialog").hidden = true;
  toast(T("imageInfo.applied"), 4000);
};

document.addEventListener("keydown", (e) => {
  if (e.key === "Escape" && !$("#imageInfoDialog").hidden) { $("#imageInfoDialog").hidden = true; return; }
  if (e.key === "Escape" && !$("#imagePropsDialog").hidden) { $("#imagePropsDialog").hidden = true; return; }
  if (e.key === "Escape" && !$("#providerDialog").hidden) { $("#providerDialog").hidden = true; providerEdit = null; return; }
  if (e.key === "Escape" && !$("#skillDialog").hidden) { $("#skillDialog").hidden = true; return; }
  if (e.key === "Escape" && !$("#deleteDialog").hidden) { $("#deleteDialog").hidden = true; return; }
  if (e.key === "Escape" && !$("#folderPanel").hidden) { $("#folderPanel").hidden = true; return; }
  // Formulare im Mittelbereich (Einstellungen, Bereich, Projekt): Escape = Abbrechen
  if (e.key === "Escape" && ["settingsView", "areaView", "projectView"].some((id) => !$("#" + id).hidden)) { showTab("chatView"); return; }
  if (e.key === "Escape") { $("#lightbox").hidden = true; $("#contextMenu").hidden = true; if (state.busy) post({ type: "stop" }); }
  if (e.ctrlKey && e.key.toLowerCase() === "n") { e.preventDefault(); newChat(); }
});

// ------------------------------------------------------------------ Seitenleiste

/*
 * Aufbau (Entscheidungen des Nutzers 18.12.2026, Vorlage docs/archive/2026-12-18/sidebar-mockup.html): eine Karte mit
 * Symbolspalte links (☰, Frei, ComfyUI, Projekte ohne Bereich, Bereiche, ＋ Neu) und der Liste des gewählten Ortes rechts.
 * state.nav = { kind: "free" | "area" | "project", id }: was die Liste zeigt und wo „＋ Neuer Chat“ den Chat anlegt.
 */
// Symbole für Bereiche und Projekte: Linien-Symbole (Lucide, „lucide:<name>“, Wunsch des Nutzers 19.12.2026); ältere Emojis bleiben gültig
const LINE_ICONS = ["house", "briefcase", "building-2", "user", "users", "folder", "folder-code", "folder-git-2", "code-xml", "braces",
  "file-code", "terminal", "git-branch", "git-pull-request", "bug", "flask-conical", "package", "container", "layers", "puzzle", "wrench",
  "settings", "workflow", "database", "server", "cloud", "network", "globe", "monitor", "smartphone", "cpu", "rocket", "book-open",
  "file-text", "scroll-text", "notebook-pen", "library", "graduation-cap", "brain", "bot", "sparkles", "shield", "lock", "chart-line",
  "calculator", "shopping-cart", "gamepad-2", "image", "camera", "palette", "pen-tool", "music", "film", "heart", "star", "leaf"].map((n) => "lucide:" + n);
const AREA_ICONS = ["lucide:house", ...LINE_ICONS.filter((x) => x !== "lucide:house")], PROJECT_ICONS = ["lucide:folder", ...LINE_ICONS.filter((x) => x !== "lucide:folder")];
const lineIcon = (icon) => typeof icon === "string" && icon.startsWith("lucide:") && typeof LUCIDE !== "undefined" ? LUCIDE[icon.slice(7)] : null;
/** Symbol als Element: Linien-Symbol (SVG in Textfarbe) oder Emoji/Zeichen. */
function iconEl(icon) {
  const svg = lineIcon(icon);
  if (!svg) return el("span", "textIcon", icon || "");
  const s = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  s.setAttribute("viewBox", "0 0 24 24"); s.setAttribute("class", "lineIcon"); s.setAttribute("aria-hidden", "true");
  s.innerHTML = svg;
  return s;
}
/** Für reinen Text (Auswahllisten, Menüs, Überschriften): Emoji mit Leerzeichen davor; Linien-Symbole entfallen. */
const iconText = (icon) => lineIcon(icon) ? "" : icon ? icon + " " : "";
state.nav = { kind: "free", id: null };

/** Bereiche (areas.json, Reihenfolge wie gespeichert), dazu „Frei“ (Wert anonymous) am Ende. */
const areaList = () => state.central?.areas || [];
const findArea = (hub) => areaList().find((a) => a.id === hub);
const findProject = (id) => state.projects.find((p) => p.id === id);
const hubIds = () => [...areaList().map((a) => a.id), "anonymous"];
const knownHub = (hub) => (findArea(hub) ? hub : "anonymous");
const hubLabel = (hub) => { const a = findArea(hub); return a ? `${iconText(a.icon)}${a.name}` : "💬 " + T("hub.anonymous"); };
/** Nur lokale KI im Bereich (Frei: alle Modelle). */
const localOnly = (hub) => { const a = findArea(hub); return !!a && !a.external; };
/**
 * Verschieben von einem Bereich in einen anderen: Rückfrage nur, wenn Inhalte aus „Nur lokale KI“ zu externen Anbietern
 * gelangen könnten (Entscheidung des Nutzers 18.12.2026). true = verschieben.
 */
const moveAllowed = (from, to) => !(localOnly(from) && !localOnly(to)) || confirm(T("area.leak.confirm", hubLabel(from), hubLabel(to)));
/** Tatsächlicher Bereich eines Chats der Liste: im Projekt der des Projekts. */
function chatHub(c) { const p = c.projectId && findProject(c.projectId); return p ? p.hub : knownHub(c.hub); }
/** Ort eines Chats für die Seitenleiste: Projekt, sonst Bereich, sonst Frei. */
function navOf(projectId, hub) {
  if (projectId && findProject(projectId)) return { kind: "project", id: projectId };
  return findArea(hub) ? { kind: "area", id: hub } : { kind: "free", id: null };
}
/** Gilt der Ort noch (Bereich/Projekt gelöscht → Frei)? */
function validNav(n) {
  if (n?.kind === "area" && findArea(n.id)) return n;
  if (n?.kind === "project" && findProject(n.id)) return n;
  return { kind: "free", id: null };
}
/** Bereich und Projekt, in denen ein neuer Chat am Ort landet. */
function navTarget(n = state.nav) {
  if (n.kind === "project") return { projectId: n.id, hub: findProject(n.id)?.hub || "anonymous" };
  return { projectId: null, hub: n.kind === "area" ? n.id : "anonymous" };
}

/** Auswahllisten der Bereiche (Eingabeleiste, Projekt, Skill-Art) neu füllen. */
function fillHubSelects() {
  const fill = (sel, ids, label) => {
    const v = sel.value; sel.innerHTML = "";
    for (const id of ids) { const o = el("option", null, label(id)); o.value = id; sel.append(o); }
    sel.value = ids.includes(v) ? v : ids[0];
  };
  fill($("#hubSelect"), hubIds(), hubLabel);
  fill($("#projectHub"), hubIds(), (id) => id === "anonymous" ? T("project.hub.none") : hubLabel(id));
  fill($("#skillScope"), ["shared", ...areaList().map((a) => a.id)], (id) => id === "shared" ? T("settings.skills.scope.shared") : hubLabel(id));
  showHub();
}

/** Auswahl des Bereichs neben „Helfer“: jederzeit wählbar, im Projekt gesperrt (legt das Projekt fest). */
function showHub() {
  const s = $("#hubSelect");
  s.value = knownHub(state.chat.hub); s.disabled = state.chat.hubLocked;
  fitLayout();   // gesperrt ohne Pfeil: andere Breite
  s.title = state.chat.projectId ? T("hub.title.project") : T("hub.title.free");
}
$("#hubSelect").onchange = () => {
  if (state.chat.hubLocked) return;
  const hub = $("#hubSelect").value;
  const saved = (state.chatList || []).some((c) => c.id === state.chatId);   // hat schon Nachrichten
  if (saved && !moveAllowed(state.chat.hub, hub)) {
    showHub(); return;
  }
  state.chat.hub = hub;
  post({ type: "chatHub", id: state.chatId, hub });
  refreshFilePanel();
};

/** „＋ Neuer Chat“ (auch Strg+N): am gewählten Ort der Seitenleiste. */
function newChat() {
  if (state.busy) return;
  showTab("chatView");
  post({ type: "newChat", ...navTarget() });
  input.focus();
}
$("#newChat").onclick = newChat;

/**
 * Ort wählen (Klick in der Symbolspalte oder auf ein Projekt): Liste zeigt ihn, und gehört der offene Chat nicht dorthin,
 * beginnt ein neuer leerer Chat an diesem Ort (wie in der Vorlage). So zeigen Dateibereich („Wissen“) und Eingabeleiste
 * immer den gewählten Ort, und die nächste Nachricht geht dorthin, wo der Nutzer gerade ist (Nutzer 18.12.2026).
 */
function goNav(n) {
  state.nav = validNav(n);
  store("nav", JSON.stringify(state.nav));
  const want = navTarget(), now = { projectId: state.chat.projectId || null, hub: knownHub(state.chat.hub) };
  if (!state.busy && (want.projectId !== now.projectId || want.hub !== now.hub)) post({ type: "newChat", ...want });
  if ($("#chatView").hidden) showTab("chatView");
  renderSidebar();
}

/** Ein Knopf der Symbolspalte: Zeichen, Name klein darunter. */
function railButton(icon, name, on, click) {
  const b = el("button", "r" + (on ? " on" : "")); b.title = name;
  b.append(iconEl(icon), el("small", null, name));
  b.onclick = click;
  return b;
}

/** Symbolspalte und Liste neu zeichnen. */
function renderSidebar() {
  state.nav = validNav(state.nav);
  renderRail();
  showChatList(state.chatList || []);
}

function renderRail() {
  const z = $("#railItems"); z.innerHTML = "";
  const comfy = !$("#imageView").hidden, n = state.nav;
  const areaOfNav = n.kind === "area" ? n.id : n.kind === "project" ? findProject(n.id)?.hub : null;
  const coding = !comfy && !!window.codeActive?.();
  const free = railButton("lucide:message-square", T("hub.anonymous"), !comfy && !coding && n.kind === "free", () => {
    if (window.codeActive?.()) setCodeMode(false);
    goNav({ kind: "free" });
  });
  dropTarget(free, (c) => !!c.projectId || chatHub(c) !== "anonymous", (c) => moveChatToHub(c, "anonymous"));
  z.append(free);
  // ComfyUI nur, wenn es den Bild-MCP gibt: heutige Bilder-Ansicht, Liste ausgeblendet
  // Code: Code-Ansicht des offenen Chats (wie „</> Code“), Wunsch des Nutzers 19.12.2026
  z.append(railButton("lucide:code-xml", T("rail.code"), coding, () => {
    if ($("#chatView").hidden) showTab("chatView");
    if (!window.codeActive?.()) setCodeMode(true);
  }));
  if (!state.imagesOff) z.append(railButton("lucide:palette", "ComfyUI", comfy, () => showTab("imageView")));
  const loose = state.projects.filter((p) => !findArea(p.hub));
  if (loose.length || areaList().length) z.append(el("hr"));
  for (const p of loose) {
    const b = railButton(p.icon || "📁", p.name, !comfy && n.kind === "project" && n.id === p.id, () => goNav({ kind: "project", id: p.id }));
    b.title = p.name + " · " + p.path;
    b.oncontextmenu = (ev) => projectMenu(ev, p);
    dropTarget(b, (c) => c.projectId !== p.id, (c) => moveChatToProject(c, p));
    z.append(b);
  }
  for (const a of areaList()) {
    const b = railButton(a.icon, a.name, !comfy && areaOfNav === a.id, () => goNav({ kind: "area", id: a.id }));
    b.oncontextmenu = (ev) => areaMenu(ev, a);
    dropTarget(b, (c) => !!c.projectId || chatHub(c) !== a.id, (c) => moveChatToHub(c, a.id));
    z.append(b);
  }
  const plus = railButton("＋", T("rail.new"), false, (ev) => {
    ev.stopPropagation();   // sonst schließt der Klick-Handler am Dokument das Menü sofort wieder
    const r = ev.currentTarget.getBoundingClientRect();
    showMenu(r.right + 4, r.top, [[T("rail.newArea"), () => openArea(null)], [T("rail.newProject"), () => openProject(null, "anonymous")]]);
  });
  plus.title = T("rail.new.title");
  z.append(plus);
  renderRailTitle();
}

/** Name des gewählten Ortes (Überschrift der Liste). */
function navName(n = state.nav) {
  if (n.kind === "project") { const p = findProject(n.id); return p ? `${iconText(p.icon || "📁")}${p.name}` : ""; }
  return hubLabel(n.kind === "area" ? n.id : "anonymous");
}

/** Überschrift eines Abschnitts der Liste (PROJEKTE, CHATS, WISSEN), rechts optional Knöpfe. */
function listSection(text, ...actions) {
  const h = el("div", "section"); h.append(el("span", "title", text), ...actions);
  return h;
}

/** Chats eines Abschnitts nach Heute, Gestern, Letzte 7 Tage, Älter. */
function appendChats(z, list, empty) {
  if (!list.length) { z.append(el("div", "muted small emptyHint", empty)); return; }
  const today = new Date().toDateString(), yesterday = new Date(Date.now() - 864e5).toDateString();
  let group = null;
  for (const c of list) {
    const d = new Date(c.modified);
    const g = d.toDateString() === today ? T("chats.today") : d.toDateString() === yesterday ? T("chats.yesterday") : (Date.now() - d < 7 * 864e5 ? T("chats.week") : T("chats.older"));
    if (g !== group) { z.append(el("div", "group", g)); group = g; }
    z.append(chatEntry(c));
  }
}

/** Liste des gewählten Ortes: Überschrift, ggf. zurück zum Bereich, Projekte des Bereichs, Chats, Wissen. */
function showChatList(list) {
  state.chatList = list;
  const n = state.nav = validNav(state.nav), z = $("#chatList"); z.innerHTML = "";
  const project = n.kind === "project" ? findProject(n.id) : null;
  const area = n.kind === "area" ? findArea(n.id) : project ? findArea(project.hub) : null;
  $("#panelTitle").textContent = navName(); $("#panelTitle").title = project ? project.path : area ? area.root : "";
  // ⚙ neben der Überschrift: Bereich bzw. Projekt einstellen
  $("#panelEdit").hidden = n.kind === "free";
  $("#panelEdit").title = project ? T("project.edit") : T("area.edit");
  $("#panelEdit").onclick = () => project ? openProject(project) : openArea(area);
  $("#panelCode").hidden = !project;   // „</> Code“: Code-Ansicht des Projekts (editor.js)
  const back = $("#panelBack");
  back.hidden = !(project && area);
  if (project && area) { back.textContent = "← " + area.name; back.onclick = () => goNav({ kind: "area", id: area.id }); }
  let own;
  if (project) own = list.filter((c) => c.projectId === project.id);
  else {
    const hub = area ? area.id : "anonymous";
    own = list.filter((c) => !(c.projectId && findProject(c.projectId)) && knownHub(c.hub) === hub);
    if (area) {
      const add = el("button", "action", "＋"); add.title = T("rail.newProject.in", area.name); add.onclick = () => openProject(null, area.id);
      z.append(listSection(T("sidebar.projects"), add));
      const projects = state.projects.filter((p) => p.hub === area.id);
      for (const p of projects) {
        const e = el("div", "projectEntry"), title = el("span", "title"); title.append(iconEl(p.icon || "📁"), " " + p.name); e.append(title);
        e.title = p.exists ? p.path : T("project.status.missing") + " " + p.path;
        e.onclick = () => goNav({ kind: "project", id: p.id });
        e.oncontextmenu = (ev) => projectMenu(ev, p);
        dropTarget(e, (c) => c.projectId !== p.id, (c) => moveChatToProject(c, p));
        z.append(e);
      }
      if (!projects.length) z.append(el("div", "muted small emptyHint", T("projects.none")));
    }
  }
  z.append(listSection(T("sidebar.chats")));
  appendChats(z, own, T("chats.none"));
  if (area && !project) {
    z.append(listSection(T("sidebar.knowledge")));
    const k = el("div", "panelItem", T("sidebar.knowledge.open")); k.title = area.root;
    k.onclick = () => openKnowledge(area);
    z.append(k);
  }
  markChatList();
  renderRailTitle();
}
/** Eingeklappt: Name des offenen Chats senkrecht (neuer Chat: Name des Ortes). */
function renderRailTitle() {
  const comfy = !$("#imageView").hidden, open = (state.chatList || []).find((c) => c.id === state.chatId);
  $("#railTitle").textContent = comfy ? "ComfyUI" : (open ? open.title : navName());
  $("#railTitle").title = $("#railTitle").textContent;
}

/** „Dateien und Gedächtnis“: Dateibereich rechts auf dem Wissensordner (AGENTS.md, wenn vorhanden). */
function openKnowledge(area) {
  showTab("chatView");
  setFilePanel(true); showFilePage("fileTree");
  if (area.hasEntry && knownHub(state.chat.hub) === area.id) openFolderFile(T("location.knowledge") + "/AGENTS.md");
}

/** Chat in einen Bereich verschieben (aus einem Projekt heraus: erst heraus, dann den Bereich setzen). */
function moveChatToHub(c, hub) {
  if (!moveAllowed(chatHub(c), hub)) return;
  if (c.projectId) post({ type: "chatMove", id: c.id, projectId: null });
  post({ type: "chatHub", id: c.id, hub });
}
function moveChatToProject(c, p) {
  if (moveAllowed(chatHub(c), p.hub)) post({ type: "chatMove", id: c.id, projectId: p.id });
}

/** Ziele für „Verschieben nach“: Frei, je Bereich der Bereich und seine Projekte, Projekte ohne Bereich. */
function moveTargets(c) {
  const hub = chatHub(c), entries = [[T("menu.moveTo"), null, true]];
  const here = (projectId, h) => (c.projectId && findProject(c.projectId) ? c.projectId : null) === projectId && (projectId || hub === h);
  if (!here(null, "anonymous")) entries.push([hubLabel("anonymous"), () => moveChatToHub(c, "anonymous")]);
  for (const a of areaList()) {
    if (!here(null, a.id)) entries.push([hubLabel(a.id), () => moveChatToHub(c, a.id)]);
    for (const p of state.projects.filter((x) => x.hub === a.id))
      if (!here(p.id)) entries.push(["      " + iconText(p.icon || "📁") + p.name, () => moveChatToProject(c, p)]);
  }
  for (const p of state.projects.filter((x) => !findArea(x.hub)))
    if (!here(p.id)) entries.push([iconText(p.icon || "📁") + p.name, () => moveChatToProject(c, p)]);
  return entries;
}

/** Ein Eintrag der Chatliste: öffnen, umbenennen, löschen, ziehen bzw. Rechtsklick (Umbenennen, Löschen, Verschieben). */
function chatEntry(c) {
  const e = el("div", "chatEntry"); e.dataset.id = c.id;
  const t = el("span", "title", c.title); e.title = c.title;
  const rename = el("button", "action", "✎"); rename.title = T("common.rename");
  const del = el("button", "action", "🗑"); del.title = T("common.delete");
  e.append(t, rename, del);
  e.onclick = (ev) => { if (ev.target === rename || ev.target === del || ev.target.tagName === "INPUT") return; if (!state.busy) { showTab("chatView"); post({ type: "openChat", id: c.id }); } };
  e.draggable = true;
  e.ondragstart = (ev) => {
    state.dragChat = c;
    ev.dataTransfer.setData("text/plain", c.title); ev.dataTransfer.effectAllowed = "move";
    document.body.classList.add("draggingChat");
  };
  e.ondragend = () => { state.dragChat = null; document.body.classList.remove("draggingChat"); for (const t of document.querySelectorAll(".dropTarget")) t.classList.remove("dropTarget"); };
  const doRename = () => {
    const i = el("input"); i.value = c.title; t.replaceWith(i); i.focus(); i.select();
    const done = (ok) => { if (ok && i.value.trim()) post({ type: "renameChat", id: c.id, title: i.value.trim() }); else i.replaceWith(t); };
    i.onkeydown = (k) => { if (k.key === "Enter") done(true); if (k.key === "Escape") done(false); };
    i.onblur = () => done(true);
  };
  const doDelete = () => { if (confirm(T("chats.delete.confirm", c.title))) post({ type: "deleteChat", id: c.id }); };
  e.oncontextmenu = (ev) => {
    ev.preventDefault();
    showMenu(ev.clientX, ev.clientY, [[T("common.rename"), doRename], [T("common.delete"), doDelete], null, ...moveTargets(c)]);
  };
  rename.onclick = doRename;
  del.onclick = doDelete;
  return e;
}
function markChatList() { for (const e of document.querySelectorAll(".chatEntry")) e.classList.toggle("active", e.dataset.id === state.chatId); }

/** Rechtsklick auf ein Projekt: bearbeiten, verschieben (anderer Bereich bzw. ohne), löschen. */
function projectMenu(ev, p) {
  ev.preventDefault(); ev.stopPropagation();
  const entries = [[T("project.edit"), () => openProject(p)]];
  // nur wenn VS Code installiert ist (meldet der Server mit der Projektliste)
  if (state.vscode && p.exists) entries.push([T("project.vscode"), () => post({ type: "projectVsCode", id: p.id })]);
  entries.push(null, [T("menu.moveTo"), null, true]);
  for (const h of hubIds()) if (h !== knownHub(p.hub))
    entries.push([h === "anonymous" ? T("project.hub.none") : hubLabel(h), () => moveProject(p, h)]);
  entries.push(null, [T("project.delete"), () => deleteProject(p)]);
  showMenu(ev.clientX, ev.clientY, entries);
}
/** Projekt in einen anderen Bereich: seine Chats wechseln mit (Rückfrage bei „Nur lokale KI“ → extern). */
function moveProject(p, hub) {
  const used = (state.chatList || []).some((c) => c.projectId === p.id);
  if (used && !moveAllowed(p.hub, hub)) return;
  post({ type: "projectSave", project: { id: p.id, name: p.name, path: p.path, icon: p.icon, hub, folders: p.folders } });
}
/** Rechtsklick auf einen Bereich: einstellen, löschen. */
function areaMenu(ev, a) {
  ev.preventDefault(); ev.stopPropagation();
  showMenu(ev.clientX, ev.clientY, [[T("area.edit"), () => openArea(a)], null, [T("area.delete"), () => deleteArea(a)]]);
}

/**
 * Löschen mit Bestätigung durch Eintippen des Namens (Nutzer 18.12.2026). Gelöscht werden nur Verläufe und Einträge im
 * Datenordner, nie der Wissens- oder Projektordner.
 */
function askDelete(title, text, name, done) {
  $("#deleteTitle").textContent = title; $("#deleteText").textContent = text;
  $("#deleteLabel").textContent = T("delete.typeName", name);
  const input = $("#deleteName"), ok = $("#deleteConfirm");
  input.value = ""; ok.disabled = true;
  input.oninput = () => ok.disabled = input.value.trim() !== name;
  input.onkeydown = (k) => { if (k.key === "Enter" && !ok.disabled) ok.click(); };
  ok.onclick = () => { $("#deleteDialog").hidden = true; done(); };
  $("#deleteDialog").hidden = false; input.focus();
}
$("#deleteCancel").onclick = () => $("#deleteDialog").hidden = true;

// ---------------- Passphrase eines SSH-Schlüssels (Git-Konto) – C# fragt vor fetch/pull/push
const sshAsk = { queue: [], current: null };
function askSshPassphrase(m) {
  sshAsk.queue.push(m);
  if (!sshAsk.current) nextSshPassphrase();
}
function nextSshPassphrase() {
  sshAsk.current = sshAsk.queue.shift() || null;
  if (!sshAsk.current) { $("#sshDialog").hidden = true; return; }
  $("#sshText").textContent = T("git.ssh.text", sshAsk.current.key.split(/[\\/]/).pop());
  $("#sshPassphrase").value = "";
  $("#sshDialog").hidden = false; $("#sshPassphrase").focus();
}
function answerSshPassphrase(passphrase) {
  if (!sshAsk.current) return;
  post({ type: "sshPassphraseAnswer", id: sshAsk.current.id, passphrase });
  $("#sshPassphrase").value = "";
  nextSshPassphrase();
}
$("#sshOk").onclick = () => answerSshPassphrase($("#sshPassphrase").value || null);
$("#sshCancel").onclick = () => answerSshPassphrase(null);
$("#sshPassphrase").onkeydown = (e) => {
  if (e.key === "Enter") { e.preventDefault(); answerSshPassphrase($("#sshPassphrase").value || null); }
  else if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); answerSshPassphrase(null); }
};
function deleteProject(p) {
  const n = (state.chatList || []).filter((c) => c.projectId === p.id).length;
  askDelete(T("project.delete.title", p.name), T("project.delete.text", n, p.path), p.name, () => {
    post({ type: "projectDeleteAll", id: p.id });
    if (state.nav.kind === "project" && state.nav.id === p.id) goNav(navOf(null, p.hub));
    if (!$("#projectView").hidden) showTab("chatView");
  });
}
function deleteArea(a) {
  const projects = state.projects.filter((p) => p.hub === a.id);
  const chats = (state.chatList || []).filter((c) => projects.some((p) => p.id === c.projectId) || (!findProject(c.projectId) && c.hub === a.id)).length;
  askDelete(T("area.delete.title", a.name), T("area.delete.text", chats, projects.length, a.root), a.name, () => {
    post({ type: "areaDelete", id: a.id });
    if (!$("#areaView").hidden) showTab("chatView");
  });
}

/** Auswahl eines Symbols (Bereich, Projekt). */
function iconPicker(box, icons, current) {
  box.innerHTML = "";
  const list = icons.includes(current) ? icons : [current, ...icons];
  for (const x of list) {
    const b = el("button", x === current ? "on" : ""); b.type = "button"; b.append(iconEl(x));
    if (lineIcon(x)) b.title = x.slice(7);
    b.onclick = () => { for (const o of box.children) o.classList.toggle("on", o === b); box.dataset.value = x; };
    box.append(b);
  }
  box.dataset.value = current;
}

/** Zustand eines Ordners in einem Formular (vom C#-Teil, „folderInfo“): vorhanden, Git-Repo, AGENTS.md. */
const folderInfoFor = {};
function askFolderInfo(path, show) { folderInfoFor[path.trim()] = show; post({ type: "folderInfo", path: path.trim() }); }
function gitText(info) { return !info.exists ? T("form.folder.new") : info.git ? T("form.git.repo", info.git) : T("form.git.none"); }

// ---------------- Bereich anlegen/einstellen (Mittelbereich)

let areaEdit = null;
function openArea(a) {
  areaEdit = a ? { id: a.id } : { id: null };
  $("#areaTitle").textContent = a ? T("area.edit.title", a.name) : T("area.new");
  $("#areaName").value = a?.name || ""; $("#areaPath").value = a?.folder || "";
  iconPicker($("#areaIcons"), AREA_ICONS, a?.icon || AREA_ICONS[0]);
  $("#areaExternal").value = a?.external ? "1" : "0"; $("#areaMemory").value = a?.memoryAuto ? "1" : "0";
  $("#areaDelete").hidden = !a; $("#areaSetup").hidden = !a;
  if (a) $("#areaSetup").textContent = a.hasEntry ? T("settings.agentsAdjust") : T("settings.agentsSetup");
  showAreaStatus();
  showTab("areaView"); $("#areaName").focus();
}
function showAreaStatus() {
  const path = $("#areaPath").value.trim(), a = findArea(areaEdit?.id);
  if (!path) {
    $("#areaStatus").textContent = T("area.folder.default", a ? a.root : T("area.folder.defaultNew"));
    return;
  }
  askFolderInfo(path, (info) => {
    $("#areaStatus").textContent = gitText(info) + " · " + (info.hasEntry ? T("form.entry.yes") : T("form.entry.no"));
  });
}
$("#areaPath").onchange = showAreaStatus;
$("#areaPick").onclick = () => post({ type: "pickFolder", purpose: "areaForm" });
$("#areaCancel").onclick = () => { areaEdit = null; showTab("chatView"); };
$("#areaDelete").onclick = () => { const a = findArea(areaEdit?.id); if (a) deleteArea(a); };
$("#areaSetup").onclick = () => {
  const a = findArea(areaEdit?.id); if (!a) return;
  if ($("#areaPath").value.trim() !== a.folder) { toast(T("hub.saveFirst")); return; }
  startAgentsSetup(null, a.id);
};
$("#areaSave").onclick = () => {
  const name = $("#areaName").value.trim();
  if (!name) { toast(T("area.needName")); $("#areaName").focus(); return; }
  const old = findArea(areaEdit.id), external = $("#areaExternal").value === "1";
  // Bestehender Bereich wird von „Nur lokale KI“ auf extern umgestellt: seine Inhalte könnten dann zu externen Anbietern gehen
  const used = old && (state.chatList || []).some((c) => chatHub(c) === old.id);
  if (used && !old.external && external && !confirm(T("area.external.confirm", old.name))) return;
  post({ type: "areaSave", area: { id: areaEdit.id, name, icon: $("#areaIcons").dataset.value, path: $("#areaPath").value.trim(),
                                    external, memoryAuto: $("#areaMemory").value === "1" } });
};

// ---------------- Projekt anlegen/bearbeiten (Mittelbereich)

let projectEdit = null;
/** p: vorhandenes Projekt; sonst neu, hub = Bereich, in dem es angelegt wird (anonymous = ohne Bereich). */
function openProject(p, hub = "anonymous") {
  projectEdit = p ? { id: p.id, folders: structuredClone(p.folders) } : { id: null, folders: [] };
  $("#projectName").value = p?.name || ""; $("#projectPath").value = p?.path || "";
  fillHubSelects();
  $("#projectHub").value = p ? knownHub(p.hub) : knownHub(hub);
  iconPicker($("#projectIcons"), PROJECT_ICONS, p?.icon || PROJECT_ICONS[0]);
  fillProjectDialog();
  showProjectGit();
  showTab("projectView"); $("#projectPath").focus();
}
function showProjectGit() {
  const path = $("#projectPath").value.trim();
  if (!path) { $("#projectGit").textContent = ""; return; }
  askFolderInfo(path, (info) => $("#projectGit").textContent = gitText(info));
}
$("#projectPath").onchange = showProjectGit;

// ------------------------------------------------------------------ Reiter, Status

/**
 * Ansicht in der Mitte: Chat, ComfyUI (Bilder), Formular Bereich bzw. Projekt. Bei ComfyUI ist die Liste der Seitenleiste
 * ausgeblendet (nur die Symbolspalte), danach gilt wieder der gemerkte Zustand.
 */
function showTab(target) {
  // Einstellungen ohne „Speichern“ verlassen (Abbrechen, anderer Ort, anderer Knopf) = verwerfen, Vorschau des Aussehens zurück
  if (!$("#settingsView").hidden && target !== "settingsView" && state.preview) { state.preview = null; applyTheme(); }
  for (const a of document.querySelectorAll(".view")) a.hidden = a.id !== target;
  $("#railSettings").classList.toggle("on", target === "settingsView"); $("#settingsButton").classList.toggle("on", target === "settingsView");
  $("#sidebar").classList.toggle("comfy", target === "imageView");
  applySidebarCollapsed();
  renderRail();
  // Dateibereich gehört zum Chat
  $("#filesButton").hidden = $("#codeButton").hidden = target !== "chatView";
  $("#filePanel").hidden = target !== "chatView" || !files.wanted;
  if (target === "settingsView") settingsMinWidth();
  window.codeLayout?.();   // Code-Ansicht nur bei sichtbarem Chat
  fitLayout();
}
/** Mindestbreite der Einstellungen: alle Reiter in einer Zeile (hängt von Sprache und Schrift ab), mindestens 760 px. */
function settingsMinWidth() {
  const card = $("#settingsView .formCard"), tabs = $("#settingsTabs");
  card.style.minWidth = "";
  const gap = parseFloat(getComputedStyle(tabs).columnGap) || 0, c = getComputedStyle(card);
  const need = [...tabs.children].reduce((w, t) => w + t.getBoundingClientRect().width + gap, -gap)
    + parseFloat(c.paddingLeft) + parseFloat(c.paddingRight) + parseFloat(c.borderLeftWidth) + parseFloat(c.borderRightWidth);
  card.style.minWidth = Math.max(760, Math.ceil(need) + 2) + "px";
}

/**
 * Seitenleiste folgt dem offenen Chat. saved: Chat mit Nachrichten – die Liste zeigt seinen Ort. Ein neuer leerer Chat
 * beim Start kommt ohne Ort (Frei): dann gilt der zuletzt gewählte Ort (goNav legt dort den neuen Chat an).
 */
function followChat(saved) {
  if (!state.navRestored) {
    state.navRestored = true;
    let last = null; try { last = JSON.parse(stored("nav") || "null"); } catch { }
    if (!saved && last) { goNav(last); return; }
  }
  state.nav = navOf(state.chat.projectId, state.chat.hub);
  renderSidebar();
}

/** Kontextgröße kurz: 8192 → „8k“, 131072 → „128k“, 1048576 → „1M“ (wie Providers.ShortContext in C#). */
function shortContext(t) {
  return t >= 1048576 && t % 1048576 === 0 ? t / 1048576 + "M" : t >= 1000 ? Math.round(t / 1024) + "k" : String(t);
}

/** Modellauswahl: zuerst llama-swap, dann je externem Anbieter eine Gruppe (nur wenn es externe Modelle gibt). */
function showModels(list, last) {
  const s = $("#modelSelect"); const previous = s.value; s.innerHTML = "";
  const groups = new Map();
  for (const m of list) { const g = m.provider || ""; if (!groups.has(g)) groups.set(g, []); groups.get(g).push(m); }
  const grouped = [...groups.keys()].some((g) => g);
  for (const [g, models] of groups) {
    let parent = s;
    if (grouped) { parent = el("optgroup"); parent.label = g || "Local AI Manager"; s.append(parent); }
    for (const m of models) {
      const o = el("option", null, modelIcon(m) + (m.label || m.name) + (m.context ? "  · " + shortContext(m.context) : ""));
      o.value = m.id;
      o.title = (m.provider ? m.provider + " · " : "") + (m.label || m.id) + (m.video ? T("model.video") : m.vision ? T("model.vision") : "") + (m.context ? T("model.context", m.context) : "");
      parent.append(o);
    }
  }
  if (!list.length) { const o = el("option", null, T("model.none")); o.value = ""; s.append(o); }
  s.value = list.some((m) => m.id === previous) ? previous : list.some((m) => m.id === last) ? last : (list[0]?.id || "");
}

// Oben rechts: was llama-swap gerade geladen hat – wie im Manager unter "Modelle (llama-swap)"
const STATES = new Set(["ready", "starting", "stopping", "stopped", "shutdown"]);   // Schlüssel model.state.<zustand>
function showStatus() {
  const z = $("#modelStatus"); z.innerHTML = "";
  if (!state.connected) return;
  if (!state.running.length) { z.append(el("span", "muted", T("model.noneLoaded"))); return; }
  for (const m of state.running) {
    const ready = m.state === "ready";
    const e = el("span", "model");
    e.append(el("span", "dot " + (ready ? "ok" : "loading")), el("span", null, m.name || modelName(m.id)),
             el("span", "state" + (ready ? "" : " loading"), STATES.has(m.state) ? T("model.state." + m.state) : m.state));
    z.append(e);
  }
}
const modelName = (id) => id === "comfyui_auto" ? "ComfyUI" : (state.models.find((m) => m.id === id)?.name || id);

// ------------------------------------------------------------------ Live-Anzeige (rechts neben den Reitern)

const live = { on: false };
function liveStart() {
  Object.assign(live, { on: true, start: Date.now(), first: null, tokens: 0, tool: null });
  clearInterval(live.timer); live.timer = setInterval(liveShow, 250); liveShow();
}
function liveToken() { if (!live.on) return; if (!live.first) live.first = Date.now(); live.tokens++; }
function liveTool(n) { live.on = true; live.tool = toolLabel(n); clearInterval(live.timer); live.timer = setInterval(liveShow, 500); liveShow(); }
function liveParts(...parts) {
  const z = $("#live"); z.innerHTML = "";
  for (const t of parts) { if (!t) continue; const s = el("span"); for (const [txt, kind] of t) s.append(kind ? el(kind === "a" ? "span" : "b", kind === "a" ? "accent" : null, txt) : document.createTextNode(txt)); z.append(s); }
}
function liveShow() {
  if (!live.on) return;
  const s = (Date.now() - live.start) / 1000;
  if (live.tool) { liveParts([[T("live.tool", live.tool), null]]); return; }
  if (!live.first) { liveParts([[T("live.readingPrompt") + " ", null], [number(s, 0) + " s", "b"]]); return; }
  const t = (Date.now() - live.first) / 1000;
  liveParts([["⚡ ", null], [t > 0.4 ? number(live.tokens / t) : "…", "a"], [" " + T("stats.tokPerSec.unit"), null]], [[String(live.tokens), "b"], [" " + T("stats.tokens.unit"), null]]);
}
/** Nach der Antwort: Live-Anzeige leeren – die Werte stehen unter jeder Nachricht. */
function liveDone() {
  clearInterval(live.timer); live.on = false; live.tool = null;
  $("#live").innerHTML = "";
}

// ------------------------------------------------------------------ Fortschrittsbalken (Bildaufträge)

// Mit Plan des Bild-MCP (parts > 0): oben der ganze Auftrag (Teil x/N, 100 % erst wenn fertig), darunter der laufende Teil.
function fillProgress(target, m) {
  target.innerHTML = "";
  const bar = (label, share, value) => {
    const row = el("div", "progressRow"); const b = el("div", "progressBar"); const f = el("div");
    f.style.width = Math.max(0, Math.min(100, 100 * share)) + "%"; b.append(f);
    row.append(el("span", "muted label", label), b, el("span", "value", value));
    target.append(row);
  };
  const plan = m.parts > 0, steps = m.step != null && m.max > 0;
  if (plan) bar(T("progress.total"), m.done || 0, T("progress.part", m.part, m.parts) + ` · ${Math.round(100 * (m.done || 0))} %`);
  if (steps) bar(T("progress.step"), m.step / m.max, `${m.step} / ${m.max}` +
    (plan ? (m.tiles > 1 ? " · " + T("progress.tile", m.tile, m.tiles) : "") : (m.pass > 1 ? "  (" + T("progress.pass", m.pass) + ")" : "")));
  if (!plan && !steps) { target.append(el("div", "muted small", m.text)); return; }
  const info = []; if (!steps) info.push(T("progress.working"));
  if (m.queued) info.push(T("progress.queued", m.queued)); if (m.seconds != null) info.push(`${m.seconds} s`);
  if (info.length) target.append(el("div", "muted small", info.join(" · ")));
}

// Bild-Funktionen ausgrauen: ohne Verbindung zum Local AI Manager oder wenn ComfyUI auf dem PC fehlt
// Gründe als Schlüssel (setImagesOff übersetzt sie)
const NO_MANAGER = "images.off.manager";
const NO_COMFY = "images.off.comfy";

/** reason = Hinweistext (ausgegraut) oder null (verfügbar). Die ursprünglichen Tooltips werden gemerkt und wiederhergestellt. */
function setImagesOff(reason) {
  state.imagesOff = reason;
  const tip = (e, off) => {
    if (!e) return;
    if (e.dataset.tip === undefined) e.dataset.tip = e.title || "";
    e.title = off ? T(reason) : e.dataset.tip;
  };
  // ComfyUI in der Symbolspalte nur, wenn es den Bild-MCP gibt
  if (reason && !$("#imageView").hidden) showTab("chatView"); else renderRail();
  const page = document.querySelector('#fileTabs .tab[data-page="fileImages"]');
  page.disabled = !!reason; tip(page, reason);
  if (reason && page.classList.contains("active")) showFilePage("fileTree");
  if (reason) $("#toggleImages").disabled = true;   // wieder frei gibt ihn showConnection (je nach Bild-MCP)
  tip($("#toggleImages"), reason);
  if (reason) { $("#imageInfoApply").disabled = true; tip($("#imageInfoApply"), reason); }
  else tip($("#imageInfoApply"), null);
}

/** Text neben dem Punkt oben: Server, Modelle, Bild-MCP. */
function connectionText(v) {
  const external = v.models.filter((m) => m.provider).length;
  return v.llm
    ? T(v.mcp ? "connection.ok" : "connection.ok.noMcp", v.server, v.models.length)
    : `${v.server}: ${v.llmError || T("connection.notConnected")}` + (external ? T("connection.external", external) : "");
}
function showConnection(v) {
  state.connected = v.llm; state.connection = v;
  const p = $("#connection .dot"); p.className = "dot " + (v.llm ? (v.mcp ? "ok" : "loading") : "error");
  $("#railDot").className = p.className; $("#railDot").title = connectionText(v);
  $("#connectionText").textContent = connectionText(v);
  $("#toggleImages").disabled = !v.mcp;
  setImagesOff(!v.llm ? NO_MANAGER : v.comfyMissing ? NO_COMFY : null);
  if (!v.llm) { toast(T("connection.failed", v.server, v.llmError || ""), 5000); if (!v.keySet) openSettings(); }
}

// ------------------------------------------------------------------ Einstellungen

// Server ist dieser PC: die Ports kommen aus dem Manager (ports.json), Felder ausgegraut; die eigenen bleiben für einen anderen PC
function isLocalServer(s) { return ["", "127.0.0.1", "localhost", "::1", "[::1]"].includes(s.trim().toLowerCase()); }
function updatePortFields() {
  const sp = $("#settingsSwapPort"), mp = $("#settingsMcpPort"), qp = $("#settingsSearchPort"), local = isLocalServer($("#settingsServer").value);
  const lp = state.localPorts || { swap: 9292, mcp: 9294, search: 9296 };
  if (local && !sp.disabled) state.ownPorts = { swap: Number(sp.value) || 9292, mcp: Number(mp.value) || 9294, search: Number(qp.value) || 9296 };
  if (local) { sp.value = lp.swap; mp.value = lp.mcp; qp.value = lp.search; }
  else if (sp.disabled) { sp.value = state.ownPorts.swap; mp.value = state.ownPorts.mcp; qp.value = state.ownPorts.search; }
  sp.disabled = mp.disabled = qp.disabled = local;
  sp.title = mp.title = qp.title = local ? T("settings.port.local") : "";
}
$("#settingsServer").addEventListener("input", updatePortFields);

function openSettings() {
  const e = state.settings;
  $("#settingsServer").value = e.server || "127.0.0.1"; $("#settingsSwapPort").value = e.swapPort || 9292; $("#settingsMcpPort").value = e.mcpPort || 9294;
  $("#settingsSearchPort").value = e.searchPort || 9296;
  $("#settingsSwapPort").disabled = $("#settingsMcpPort").disabled = $("#settingsSearchPort").disabled = false;
  state.ownPorts = { swap: e.swapPort || 9292, mcp: e.mcpPort || 9294, search: e.searchPort || 9296 };
  updatePortFields(); post({ type: "localPorts" });
  $("#settingsKey").value = ""; $("#settingsKey").placeholder = e.keySet ? T("settings.key.saved") : T("settings.key.placeholder");
  $("#settingsDeleteKey").checked = false;
  $("#settingsAdBlock").checked = e.adBlock !== false;
  $("#settingsSendThinking").checked = e.sendThinking !== false;
  $("#settingsQwen4EmptyTurn").checked = e.qwen4EmptyTurn !== false;
  fillHelperModels(e.helperModel || "");
  $("#settingsCompactKeep").value = e.compactKeep || 20;
  showCompactKeep();
  $("#settingsSharedSkillsFolder").value = state.central?.sharedSkillsFolder || "";
  post({ type: "centralCheck" });
  resetGuard();
  const a = state.appearance || {};
  $("#settingsLanguage").value = state.language?.setting || "system";
  $("#settingsTheme").value = a.theme || "system"; $("#settingsShape").value = a.shape || "round";
  state.preview = { theme: a.theme || "system", shape: a.shape || "round", accent: a.accent || "purple" };
  buildSwatches();
  showSettingsPage("settingsConnection");
  showTab("settingsView"); $("#settingsServer").focus();
}
/** Auswahl „Modell des Helfers“: „Wie der Chat“, dann alle Modelle (gruppiert nach Anbieter wie die Auswahl im Chat). */
function fillHelperModels(value) {
  const s = $("#settingsHelperModel"); s.innerHTML = "";
  const first = el("option", null, T("settings.helper.sameAsChat")); first.value = ""; s.append(first);
  const groups = new Map();
  for (const m of (state.models || []).filter((x) => x.id !== "comfyui_auto")) { const g = m.provider || ""; if (!groups.has(g)) groups.set(g, []); groups.get(g).push(m); }
  const grouped = [...groups.keys()].some((g) => g);
  for (const [g, models] of groups) {
    let parent = s;
    if (grouped) { parent = el("optgroup"); parent.label = g || "Local AI Manager"; s.append(parent); }
    for (const m of models) {
      const o = el("option", null, modelIcon(m) + (m.label || m.name) + (m.context ? "  · " + shortContext(m.context) : "")); o.value = m.id; parent.append(o);
    }
  }
  if (value && !(state.models || []).some((m) => m.id === value)) { const o = el("option", null, T("model.unavailable", value)); o.value = value; s.append(o); }
  s.value = value;
}
function showSettingsPage(id) {
  for (const t of document.querySelectorAll("#settingsTabs .tab")) t.classList.toggle("active", t.dataset.page === id);
  for (const p of document.querySelectorAll(".settingsPage")) p.classList.toggle("active", p.id === id);
}
for (const t of document.querySelectorAll("#settingsTabs .tab")) t.onclick = () => showSettingsPage(t.dataset.page);
$("#settingsButton").onclick = () => { if ($("#settingsView").hidden) openSettings(); else $("#settingsCancel").click(); };

// Aussehen (gemeinsam für alle Local-AI-Programme, kommt über {type:"appearance"}): Design (Hell/Dunkel/System), Form (Rund/Eckig)
// und Akzentfarbe. „system“ folgt dem Hell/Dunkel des Systems (auch bei einem Wechsel); das Fenster (Titelleiste) zieht über
// {type:"theme"} mit. Solange die Einstellungen offen sind, gilt die Vorschau (state.preview); „Abbrechen“ stellt zurück.
const systemDark = matchMedia("(prefers-color-scheme: dark)");
function currentLook() { return state.preview || state.appearance || { theme: "system", shape: "round", accent: "purple" }; }
function isDark(theme) { return theme === "dark" || (theme === "system" && systemDark.matches); }
/** Code-Farben hell oder dunkel. Über „media“ statt „disabled“: „disabled“ greift nicht, solange das Stylesheet noch lädt
 *  (beim Start erst „Wie System“ = hell, gleich danach Dunkel → helle Code-Farben blieben aktiv). */
function setCodeTheme(dark) {
  $("#codeDark").media = dark ? "all" : "not all";
  $("#codeLight").media = dark ? "not all" : "all";
}
function applyTheme() {
  const look = currentLook();
  const dark = isDark(look.theme);
  document.documentElement.dataset.theme = dark ? "dark" : "light";
  document.documentElement.dataset.shape = look.shape === "square" ? "square" : "round";
  setCodeTheme(dark);
  applyAccent(look.accent);
  window.codeApplyTheme?.();
  // Diagramme passend zum Design neu zeichnen (nicht die Druckkopie, die bleibt hell)
  if (applyTheme.dark !== undefined && applyTheme.dark !== dark) drawMermaid([...document.querySelectorAll(".mermaid[data-src], .mermaidError[data-src]")].filter((x) => !x.closest("#printArea")), dark);
  applyTheme.dark = dark;
  if (typeof termApplyTheme === "function") termApplyTheme();   // Terminal unten (terminal.js)
  post({ type: "theme", dark });
}
/** Akzentfarben als eigene Regeln für Dunkel und Hell – so stimmen sie auch beim Druck (immer hell) und beim Systemwechsel. */
function applyAccent(id) {
  const set = state.appearance?.accents?.[id] || state.appearance?.accents?.purple;
  if (!set) return;
  const vars = (c, dark) => `--accent:${c.accent};--accentDark:${c.accentDark};--accentHover:${c.accentHover};--accentLine:${c.accentLine};` +
    `--accentSoft:${c.accentSoft};--link:${c.link};--quote:${dark ? c.accentDark : c.accentLine};--dragOver:${c.accentSoft};`;
  let style = $("#accentStyle");
  if (!style) { style = document.createElement("style"); style.id = "accentStyle"; document.head.append(style); }
  style.textContent = `:root{${vars(set.dark, true)}}:root[data-theme="light"]{${vars(set.light, false)}}`;
}
/** Farbfelder: „Wie Windows“ (nur Windows) und die zehn Farbsätze, jeweils im Ton des gerade gezeigten Designs. */
function buildSwatches() {
  const box = $("#settingsAccent"); box.innerHTML = "";
  const a = state.appearance; if (!a) return;
  const mode = isDark(currentLook().theme) ? "dark" : "light";
  const add = (id, name, isWindows) => {
    const colors = a.accents[id]; if (!colors) return;
    const b = el("button", "swatch" + (isWindows ? " windows" : ""), isWindows ? name : "");
    b.type = "button"; b.title = name; b.setAttribute("role", "radio");
    if (isWindows) b.style.borderLeft = `6px solid ${colors[mode].accent}`; else b.style.background = colors[mode].accent;
    const on = state.preview.accent === id;
    b.classList.toggle("on", on); b.setAttribute("aria-checked", on);
    b.onclick = () => { state.preview.accent = id; applyTheme(); buildSwatches(); };
    box.append(b);
  };
  if (a.windowsAccent) add("windows", T("settings.accent.windows"), true);
  for (const p of a.presets) add(p.id, T("accent." + p.id), false);
}
$("#settingsTheme").onchange = () => { state.preview.theme = $("#settingsTheme").value; applyTheme(); buildSwatches(); };
$("#settingsShape").onchange = () => { state.preview.shape = $("#settingsShape").value; applyTheme(); };
systemDark.addEventListener("change", () => { if (currentLook().theme === "system") { applyTheme(); if (state.preview) buildSwatches(); } });
$("#settingsBrowserClear").onclick = () => post({ type: "browserClear" });
$("#settingsAdBlockOpen").onclick = () => post({ type: "adBlockSettings" });   // öffnet die Seite von uBlock im Browserfenster
$("#settingsCancel").onclick = () => showTab("chatView");   // showTab verwirft die Vorschau des Aussehens
$("#settingsSave").onclick = () => {
  const look = state.preview || currentLook();
  const portsLocked = $("#settingsSwapPort").disabled;   // dieser PC: eigene Ports behalten, es gelten die des Managers
  const e = { type: "saveSettings", server: $("#settingsServer").value.trim() || "127.0.0.1",
    swapPort: portsLocked ? state.ownPorts.swap : Number($("#settingsSwapPort").value) || 9292,
    mcpPort: portsLocked ? state.ownPorts.mcp : Number($("#settingsMcpPort").value) || 9294,
    searchPort: portsLocked ? state.ownPorts.search : Number($("#settingsSearchPort").value) || 9296, key: $("#settingsKey").value.trim(), deleteKey: $("#settingsDeleteKey").checked,
    sharedSkillsFolder: $("#settingsSharedSkillsFolder").value.trim(), theme: look.theme, shape: look.shape, accent: look.accent, adBlock: $("#settingsAdBlock").checked,
    sendThinking: $("#settingsSendThinking").checked, qwen4EmptyTurn: $("#settingsQwen4EmptyTurn").checked,
    helperModel: $("#settingsHelperModel").value, compactKeep: Number($("#settingsCompactKeep").value), language: $("#settingsLanguage").value };
  Object.assign(e, guardRules());
  Object.assign(state.settings, { server: e.server, swapPort: e.swapPort, mcpPort: e.mcpPort, searchPort: e.searchPort, keySet: state.settings.keySet || !!e.key, adBlock: e.adBlock, helperModel: e.helperModel, compactKeep: e.compactKeep, sendThinking: e.sendThinking, qwen4EmptyTurn: e.qwen4EmptyTurn });
  // gleich übernehmen; die Bestätigung (und andere Programme) kommt über {type:"appearance"}
  if (state.appearance) Object.assign(state.appearance, { theme: e.theme, shape: e.shape, accent: e.accent });
  state.preview = null; applyTheme();
  post(e); showTab("chatView"); $("#connectionText").textContent = "verbinde …";
};

// ------------------------------------------------------------------ Sicherheit: verbotene Befehle (in den Einstellungen)

/** Formularstand: mitgelieferte Regeln (an/aus) und eigene Regeln; gespeichert wird erst mit „Speichern“. */
let guardForm = { builtIn: [], custom: [] };
const guardOpen = new Set();   // aufgeklappte Gruppen (nur für diese Sitzung)
let guardPatterns = false;     // Muster (reguläre Ausdrücke) unter den Regeln zeigen
function resetGuard() {
  const g = state.guard || { builtIn: [], custom: [] };
  guardForm = { builtIn: g.builtIn.map(r => ({ ...r })), custom: g.custom.map(r => ({ ...r })) };
  renderGuard(); $("#guardTestInput").value = ""; $("#guardTestResult").textContent = "";
}
function guardRules() {
  return { disabledCommandRules: guardForm.builtIn.filter(r => !r.enabled).map(r => r.id),
           customCommandRules: guardForm.custom.filter(r => r.pattern.trim()).map(r => ({ pattern: r.pattern.trim(), enabled: r.enabled })) };
}
/** Eigene Regel prüfen (nur Form): re: mit gültigem regulärem Ausdruck; Platzhalter-Muster sind immer gültig. */
function guardValid(pattern) {
  const p = pattern.trim();
  if (!/^re:/i.test(p)) return true;
  try { new RegExp(p.slice(3).trim()); return true; } catch { return false; }
}
function renderGuard() {
  const z = $("#guardBuiltIn"); z.innerHTML = "";
  for (const group of ["system", "delete", "power", "security"]) {
    const rules = guardForm.builtIn.filter(r => r.group === group);
    if (!rules.length) continue;
    const open = guardOpen.has(group);
    const head = el("div", "guardGroup");
    const all = el("input"); all.type = "checkbox";
    const count = el("span", "count");
    const sync = () => {
      const on = rules.filter(r => r.enabled).length;
      all.checked = on === rules.length; all.indeterminate = on > 0 && on < rules.length;
      count.textContent = T("settings.security.count", on, rules.length);
    };
    all.onclick = (ev) => ev.stopPropagation();
    all.onchange = () => { for (const r of rules) r.enabled = all.checked; renderGuard(); testGuard(); };
    head.onclick = () => { if (open) guardOpen.delete(group); else guardOpen.add(group); renderGuard(); };
    head.append(el("span", "arrow", open ? "▾" : "▸"), all, el("span", null, T("guard.group." + group)), count);
    z.append(head);
    if (open)
      for (const r of rules) {
        const row = el("label", "guardRule" + (r.enabled ? "" : " off")); row.title = r.pattern;
        const on = el("input"); on.type = "checkbox"; on.checked = r.enabled;
        on.onchange = () => { r.enabled = on.checked; row.classList.toggle("off", !on.checked); sync(); testGuard(); };
        row.append(on, el("span", null, T("guard.rule." + r.id)));   // in der aktuellen Sprache (C# schickt nur beim Start)
        z.append(row);
        // außerhalb des Labels, damit Markieren das Kästchen nicht umschaltet
        if (guardPatterns) z.append(el("code", "guardPattern", r.pattern));
      }
    sync();
  }
  const c = $("#guardCustom"); c.innerHTML = "";
  guardForm.custom.forEach((r, i) => {
    const e = el("div", "entry");
    const on = el("input"); on.type = "checkbox"; on.checked = r.enabled; on.title = T("settings.security.enabled");
    on.onchange = () => { r.enabled = on.checked; testGuard(); };
    const input = el("input"); input.type = "text"; input.value = r.pattern; input.spellcheck = false;
    input.placeholder = T("settings.security.patternPlaceholder");
    const mark = () => { input.classList.toggle("invalid", !guardValid(input.value)); input.title = guardValid(input.value) ? "" : T("settings.security.invalid"); };
    input.oninput = () => { r.pattern = input.value; mark(); testGuard(); };
    mark();
    const remove = el("button", "btn flat", T("common.remove"));
    remove.onclick = () => { guardForm.custom.splice(i, 1); renderGuard(); testGuard(); };
    e.append(on, input, remove);
    c.append(e);
  });
}
$("#guardPatterns").onclick = () => {
  guardPatterns = !guardPatterns;
  $("#guardPatterns").textContent = T(guardPatterns ? "settings.security.hidePatterns" : "settings.security.showPatterns");
  renderGuard();
};
$("#guardAdd").onclick = () => {
  guardForm.custom.push({ pattern: "", enabled: true }); renderGuard();
  const inputs = $("#guardCustom").querySelectorAll("input[type=text]"); inputs[inputs.length - 1]?.focus();
};
/** Prüffeld: fragt den Server mit den Regeln aus dem Formular (noch nicht gespeichert). */
function testGuard() {
  const command = $("#guardTestInput").value;
  if (!command.trim()) { $("#guardTestResult").textContent = ""; return; }
  post({ type: "guardCheck", command, ...guardRules() });
}
$("#guardTestInput").oninput = testGuard;
function showGuardCheck(m) {
  if (m.command !== $("#guardTestInput").value) return;   // veraltete Antwort
  const r = $("#guardTestResult");
  r.textContent = m.blocked ? T("settings.security.blocked", m.builtIn ? T("guard.rule." + m.id) : m.text) : T("settings.security.allowed");
  r.className = "small " + (m.blocked ? "error" : "ok");
}

// ------------------------------------------------------------------ Externe Anbieter (in den Einstellungen)

/** Liste in den Einstellungen: Name, Adresse, Stand; Bearbeiten und Entfernen (mit Rückfrage per zweitem Klick). */
function showProviders(list) {
  state.providers = list;
  const z = $("#providerList"); z.innerHTML = "";
  for (const p of list) {
    const e = el("div", "providerEntry");
    e.append(el("span", "dot " + (!p.enabled ? "" : p.error ? "error" : "ok")));
    const info = el("div", "info");
    info.append(el("span", null, p.name), el("span", "muted small", p.url), el("span", "small " + (p.error ? "error" : p.newModels ? "new" : "muted"), p.state));
    const edit = el("button", "btn flat", "Bearbeiten …"); edit.onclick = () => openProvider(p);
    const remove = el("button", "btn flat", T("common.remove"));
    remove.onclick = () => {
      if (!remove.classList.contains("confirm")) { remove.classList.add("confirm"); remove.textContent = T("common.reallyRemove"); return; }
      post({ type: "providerDelete", id: p.id }); e.remove();
    };
    e.append(info, edit, remove);
    z.append(e);
  }
  if (!list.length) z.append(el("div", "muted small", T("providers.none")));
}
$("#providerAdd").onclick = () => openProvider(null);

/** Bearbeiteter Anbieter: id (null = neu, bis der erste Abruf eine vergibt) und die abgerufenen Modelle (null = nicht abgerufen). */
let providerEdit = null;

function openProvider(p) {
  providerEdit = { id: p?.id || null, models: null };
  $("#providerTitle").textContent = p ? T("provider.edit") : T("provider.add");
  $("#providerName").value = p?.name || ""; $("#providerUrl").value = p?.url || "";
  $("#providerKey").value = ""; $("#providerKey").placeholder = p?.keySet ? T("settings.key.saved") : T("provider.key.placeholder");
  $("#providerDeleteKey").checked = false; $("#providerDeleteKeyRow").hidden = !p?.keySet;
  $("#providerEnabled").checked = p ? p.enabled : true;
  $("#providerModels").innerHTML = ""; providerStatus("");
  $("#providerDialog").hidden = false;
  if (p?.url) fetchProviderModels(true); else $("#providerName").focus();
}

function providerStatus(text, kind) { const z = $("#providerStatus"); z.textContent = text; z.className = "small " + (kind || "muted"); }

function providerFields() {
  return { id: providerEdit.id, name: $("#providerName").value.trim(), url: $("#providerUrl").value.trim(), key: $("#providerKey").value.trim(),
           deleteKey: $("#providerDeleteKey").checked, enabled: $("#providerEnabled").checked };
}

/** useCache (beim Öffnen): einen Abruf der letzten 10 Minuten zeigen; „Modelle abrufen“ ruft immer neu ab. */
function fetchProviderModels(useCache) {
  if (!$("#providerUrl").value.trim()) { providerStatus(T("provider.needUrl"), "error"); return; }
  if (providerEdit.models) { const t = providerTableSettings(); if (t.error) { providerStatus(t.error, "error"); return; } providerEdit.pending = t.settings; }
  providerStatus(T("provider.fetching")); $("#providerFetch").disabled = true;
  post({ type: "providerDetect", provider: providerFields(), useCache: useCache === true });
}
$("#providerFetch").onclick = fetchProviderModels;

function providerModels(m) {
  if (!providerEdit || $("#providerDialog").hidden) return;
  $("#providerFetch").disabled = false;
  providerEdit.id = m.id; $("#providerUrl").value = m.url;   // Adresse evtl. um „/v1“ ergänzt
  if (m.error && !m.cachedFrom) { providerStatus(m.error, "error"); return; }
  providerEdit.models = m.models;
  showProviderModels(providerEdit.pending); providerEdit.pending = null;
  if (m.cachedFrom) providerStatus(T("provider.cached", m.error, m.cachedFrom), "error");
}

/** Zeichen vor dem Modellnamen: 🎞 versteht Videos, 👁 nur Bilder. */
const modelIcon = (m) => m.video ? "🎞 " : m.vision ? "👁 " : "";

/** Was die Erkennung gefunden hat, z. B. „Bild: ja (Modellliste) · Video: nein · Kontext: 128k (Ollama)“. */
function detectedText(x) {
  const vision = (x.detectedVision === true ? T("provider.vision.yes") : x.detectedVision === false ? T("provider.vision.no") : T("provider.vision.unknown")) + (x.visionSource ? ` (${x.visionSource})` : "")
    + " · " + (x.detectedVideo === true ? T("provider.video.yes") : x.detectedVideo === false ? T("provider.video.no") : T("provider.video.unknown")) + (x.videoSource ? ` (${x.videoSource})` : "");
  const context = x.detectedContext ? T("provider.context", shortContext(x.detectedContext)) + (x.contextSource ? ` (${x.contextSource})` : "") : T("provider.context.unknown");
  return (x.isNew ? T("provider.new") + " · " : "") + vision + " · " + context + (x.likelyChat ? "" : " · " + T("provider.notChat"));
}

/** Tabelle der Modelle; previous = noch nicht gespeicherte Werte aus der Tabelle vor einem erneuten Abruf. */
function showProviderModels(previous) {
  const t = el("table", "modelTable");
  const head = el("tr");
  for (const h of ["show", "model", "image", "video", "context", "detected"]) head.append(el("th", null, T("provider.col." + h)));
  t.append(head);
  const choice = (value) => {
    const c = el("select");
    for (const [v, txt] of [["", T("common.auto")], ["true", T("common.yes.cap")], ["false", T("common.no.cap")]]) { const o = el("option", null, txt); o.value = v; c.append(o); }
    c.value = value == null ? "" : String(value); c.onchange = providerCount;
    return c;
  };
  for (const x of providerEdit.models) {
    const s = previous?.[x.id] ?? { show: x.show, vision: x.vision, video: x.video, context: x.context };
    const r = el("tr"); r.dataset.id = x.id;
    if (x.isNew) r.classList.add("new");
    const show = el("input"); show.type = "checkbox"; show.checked = s.show ?? false; show.onchange = providerCount;
    const vision = choice(s.vision); vision.classList.add("vision");
    const video = choice(s.video); video.classList.add("video");
    const context = el("input"); context.type = "text"; context.value = s.context ?? ""; context.placeholder = x.detectedContext ? shortContext(x.detectedContext) : "";
    const name = el("td", "name", x.name === x.id ? x.id : `${x.name}  (${x.id})`); name.title = name.textContent;
    const cells = [el("td"), name, el("td"), el("td"), el("td"), el("td", "detected", detectedText(x))];
    cells[0].append(show); cells[2].append(vision); cells[3].append(video); cells[4].append(context);
    r.append(...cells);
    t.append(r);
  }
  $("#providerModels").innerHTML = ""; $("#providerModels").append(t);
  providerCount();
}

function providerRows() {
  return [...document.querySelectorAll("#providerModels tr[data-id]")].map((r) => ({
    model: providerEdit.models.find((x) => x.id === r.dataset.id), show: r.querySelector("input[type=checkbox]"),
    vision: r.querySelector("select.vision"), video: r.querySelector("select.video"), context: r.querySelector("input[type=text]"),
  }));
}

function providerCount() {
  const rows = providerRows(); if (!rows.length) return;
  const shown = rows.filter((r) => r.show.checked).length;
  const vision = rows.filter((r) => r.vision.value ? r.vision.value === "true" : r.model.detectedVision === true).length;
  providerStatus(T("provider.count", rows.length, shown, vision), "ok");
}

/** Werte der Tabelle: nur Abweichungen von der Erkennung (null = automatisch). Kontext „32k“ = 32768. */
function providerTableSettings() {
  const settings = {};
  for (const r of providerRows()) {
    const x = r.model;
    let c = r.context.value.trim().replace(/[.\s]/g, ""), context = null;
    if (/^\d+k$/i.test(c)) c = String(parseInt(c, 10) * 1024);
    if (c) {
      if (!/^\d+$/.test(c) || Number(c) < 256) { r.context.focus(); return { error: T("provider.contextInvalid", x.name) }; }
      context = Number(c);
    }
    settings[x.id] = { show: r.show.checked, vision: r.vision.value ? r.vision.value === "true" : null, video: r.video.value ? r.video.value === "true" : null, context };
  }
  return { settings };
}

$("#providerAll").onclick = () => { for (const r of providerRows()) r.show.checked = true; providerCount(); };
$("#providerNone").onclick = () => { for (const r of providerRows()) r.show.checked = false; providerCount(); };
$("#providerCancel").onclick = () => { $("#providerDialog").hidden = true; providerEdit = null; };
$("#providerSave").onclick = () => {
  if (!$("#providerUrl").value.trim()) { providerStatus(T("provider.needUrl"), "error"); return; }
  const provider = providerFields();
  if (providerEdit.models) {
    const t = providerTableSettings();
    if (t.error) { providerStatus(t.error, "error"); return; }
    provider.models = t.settings;
  }
  post({ type: "providerSave", provider });
  $("#providerDialog").hidden = true; providerEdit = null;
};

// ------------------------------------------------------------------ Reiter "Bilder" (Bild-MCP direkt)

function showImageTools() {
  const s = $("#imageTool"); const previous = s.value; s.innerHTML = "";
  for (const w of state.tools.filter((w) => w.schema?.properties && !["list_recipes", "list_characters"].includes(w.name))) {
    const o = el("option", null, toolLabel(w.name).replace(/^(🖼|🎞) /u, "")); o.value = w.name; s.append(o);
  }
  if (!s.options.length) { const o = el("option", null, T("images.mcpNotConnected")); o.value = ""; s.append(o); }
  if ([...s.options].some((o) => o.value === previous)) s.value = previous;
  showImageFields();
}
$("#imageTool").onchange = showImageFields;

/** Aus der Werkzeugbeschreibung: Rezepte ("- name*: wofür"), Stile ("Stile (Parameter style): a, b"). */
function choicesFrom(description) {
  // nur der Block „Rezepte (…):“ bis zur nächsten Leerzeile bzw. Überschrift – „Prompt-Regeln“ sehen gleich aus
  const block = (description.match(/^Rezepte \(.*\n((?:- .*\n?)+)/m) || [])[1] || "";
  const recipes = [...block.matchAll(/^- ([\w.-]+)(\*?): (.*)$/gm)].map((m) => ({ name: m[1], isDefault: !!m[2], text: m[3] }));
  const styles = (description.match(/^Stile \(Parameter style\): (.*)$/m)?.[1] || "").split(",").map((s) => s.trim()).filter(Boolean);
  return { recipes, styles };
}

// Beschriftung der Eingabefelder (Parameternamen des Bild-MCP): Schlüssel field.<name>
const FIELD_NAMES = new Set(["prompt", "image", "image2", "recipe", "format", "character", "outfit", "style", "crop", "variants", "output", "motion", "duration", "smooth", "anime_style", "mouth_closed", "image_recipe", "negative", "width", "height", "seed", "target_size", "strength", "description", "extras", "cm", "refine", "type", "colors", "face_fix", "detail", "palette", "title", "area", "paper", "orientation", "lines"]);
const fieldLabel = (k) => FIELD_NAMES.has(k) ? T("field." + k) : k;
// Anzeige für feste Auswahlwerte (gesendet wird der Wert selbst): Schlüssel field.<name>.<wert>
const ENUM_FIELDS = new Set(["detail", "orientation", "lines", "smooth", "anime_style", "mouth_closed", "output"]);
const enumLabel = (k, v) => ENUM_FIELDS.has(k) && ("field." + k + "." + v) in texts ? T("field." + k + "." + v) : v;

function showImageFields() {
  const w = state.tools.find((x) => x.name === $("#imageTool").value);
  // Prompt und Figuren beim Werkzeugwechsel behalten
  const keep = { prompt: $('#imageFields [data-field="prompt"]')?.value || "" };
  const z = $("#imageFields"); z.innerHTML = ""; state.imageInputs = {};
  $("#imageToolDescription").textContent = w ? (w.description.split("\n")[0] || "") : "";
  if (!w) { if (typeof cardsToolChanged === "function") cardsToolChanged(); return; }
  const { recipes, styles } = choicesFrom(w.description);
  const required = new Set(w.schema.required || []);
  // Parameternamen des Bild-MCP (englisch, siehe oben)
  const order = ["recipe", "format", "target_size", "seed", "image", "image2", "prompt", "character", "outfit", "style", "crop",
    "motion", "duration", "smooth", "anime_style", "mouth_closed", "image_recipe", "variants", "output", "face_fix"];
  // Mit Prompt-Karten (cards.js) laufen Figur, Outfit, Rezept-Stil, Extras und der Bildausschnitt (Karten „Bildausschnitt“,
  // der Bild-MCP macht daraus crop) über die Szene; Stärke und Beschreibung (Nachschliff) stellt nur der Assistent ein
  const viaCards = new Set(w.schema.properties.prompt ? ["character", "character_details", "outfit", "style", "extras", "crop"] : []);
  for (const k of ["strength", "description"]) viaCards.add(k);
  const props = Object.entries(w.schema.properties).filter(([k]) => k !== "save_to")
    .sort(([a], [b]) => ((order.indexOf(a) + 1 || 99) - (order.indexOf(b) + 1 || 99)));
  // selten gebrauchte Felder zugeklappt
  const more = el("details"); more.append(el("summary", "muted small", T("image.moreSettings")));
  const moreFields = el("div"); moreFields.style.cssText = "display:flex;flex-direction:column;gap:10px;margin-top:8px";
  more.append(moreFields);
  for (const [k, p] of props) {
    if (viaCards.has(k)) continue;
    const target = order.includes(k) || required.has(k) ? z : moreFields;
    const l = el("label"); l.title = p.description || "";
    l.append(el("span", null, fieldLabel(k) + (required.has(k) ? " *" : "")));
    let f;
    if (k === "image" || k === "image2") {
      f = el("div", "dropZone", T(DROP_HINT)); f.dataset.field = k; f.tabIndex = 0;
      f.onkeydown = (e) => { if (e.key === "Delete" || e.key === "Backspace") { e.preventDefault(); clearImageInput(k); } };
      f.onclick = () => { const i = el("input"); i.type = "file"; i.accept = "image/*"; i.onchange = () => i.files[0] && setImageInput(k, i.files[0]); i.click(); };
      f.onfocus = () => state.dropField = k;
      l.append(f); target.append(l); continue;
    }
    if (p.type === "boolean") {   // Häkchen (z. B. Gesichter nachmalen), Standard an
      f = el("input"); f.type = "checkbox"; f.checked = true; f.dataset.field = k; f.dataset.type = "boolean";
      l.classList.add("checkField"); l.prepend(f); target.append(l); continue;
    }
    if (k === "prompt") { f = el("textarea"); f.rows = 4; f.placeholder = p.description || ""; }
    else if (k === "motion") { f = el("textarea"); f.rows = 3; f.placeholder = T("field.motion.placeholder"); }
    else if (k === "recipe" && recipes.length) {
      f = el("select"); f.append(Object.assign(el("option", null, T("field.recipe.auto")), { value: "" }));
      for (const r of recipes) { const o = el("option", null, r.name + (r.isDefault ? " ★" : "")); o.value = r.name; o.title = r.text; f.append(o); }
    } else if (k === "character" && /: .+ = /.test(p.description || "")) {
      // "… (z. B. 'figur_a, figur_b'): holo = Holo, bocchi = Bocchi" → Auswahl, mehrere per Komma möglich
      const names = [...(p.description.split("): ").pop() || "").matchAll(/([\w.-]+) = ([^,]*)/g)];
      f = el("input"); f.setAttribute("list", "characterList"); f.placeholder = T("field.character.placeholder");
      const dl = el("datalist"); dl.id = "characterList"; for (const [, n, a] of names) dl.append(Object.assign(el("option", null, a.trim()), { value: n })); l.append(dl);
    } else if (k === "style" && styles.length) {
      f = el("input"); f.setAttribute("list", "styleList"); f.placeholder = T("common.example", styles.slice(0, 3).join(", "));
      const dl = el("datalist"); dl.id = "styleList"; for (const s of styles) dl.append(Object.assign(el("option"), { value: s })); l.append(dl);
    } else if (p.enum) {
      f = el("select"); f.append(Object.assign(el("option", null, T("field.default")), { value: "" }));
      for (const v of p.enum) f.append(Object.assign(el("option", null, enumLabel(k, v)), { value: v }));
    } else if (k === "format") {
      f = el("select"); f.append(Object.assign(el("option", null, T("field.default")), { value: "" }));
      for (const [v, a] of [["square", T("field.format.square")], ["portrait", T("field.format.portrait")], ["landscape", T("field.format.landscape")], ["16:9", "16:9"], ["9:16", "9:16"], ["21:9", "21:9"]]) f.append(Object.assign(el("option", null, a), { value: v }));
    } else if (k === "target_size") {
      // Auflösung als Auswahl: lange Bildseite 1k … 8k
      f = el("select"); f.append(Object.assign(el("option", null, T("field.default")), { value: "" }));
      for (let n = 1; n <= 8; n++) f.append(Object.assign(el("option", null, `${n}k  ·  ${n * 1024} px`), { value: String(n * 1024) }));
      l.title = T("field.target_size.title");
    } else if (p.type === "integer" || p.type === "number") { f = el("input"); f.type = "number"; f.step = p.type === "integer" ? "1" : "any"; f.placeholder = p.description || ""; }
    else { f = el("input"); f.placeholder = p.description || ""; }
    if (k === "seed") f.placeholder = T("field.seed.placeholder");
    f.dataset.field = k; f.dataset.type = p.type || "string";
    if (keep[k]) f.value = keep[k];
    l.append(f); target.append(l);
  }
  if (moreFields.children.length) z.append(more);
  if (typeof cardsToolChanged === "function") cardsToolChanged();
}

function activeDropField() { return state.dropField || "image"; }
const DROP_HINT = "image.drop";   // Schlüssel des Hinweistexts

/** Eingabebild wieder herausnehmen. */
function clearImageInput(field) {
  delete state.imageInputs[field];
  const zone = document.querySelector(`.dropZone[data-field="${field}"]`);
  if (zone) zone.textContent = T(DROP_HINT);
}

async function setImageInput(field, file) {
  const zone = document.querySelector(`.dropZone[data-field="${field}"]`);
  if (!zone) { toast(T("image.noInput")); return; }
  try {
    const a = await readFile(file, true);
    state.imageInputs[field] = a;
    zone.innerHTML = ""; const img = el("img"); img.src = a.preview;
    // kein <button>: das umgebende <label> würde jeden Klick auf das Feld an ihn weiterreichen
    const x = el("span", "dropClear", T("image.remove")); x.setAttribute("role", "button"); x.tabIndex = 0;
    x.onclick = (e) => { e.preventDefault(); e.stopPropagation(); clearImageInput(field); };
    x.onkeydown = (e) => { if (e.key === "Enter" || e.key === " ") x.onclick(e); };
    zone.append(img, el("span", null, T("image.clickToChange", a.name)), x);
  } catch (e) { toast(e.message); }
}

$("#imageRun").onclick = () => {
  if (state.imageBusy) { post({ type: "imageStop" }); return; }
  const tool = $("#imageTool").value; if (!tool) return;
  const args = {};
  for (const f of $("#imageFields").querySelectorAll("[data-field]")) {
    if (f.classList.contains("dropZone")) continue;
    if (f.type === "checkbox") { args[f.dataset.field] = f.checked; continue; }
    const v = f.value.trim(); if (!v) continue;
    args[f.dataset.field] = f.dataset.type === "integer" ? parseInt(v, 10) : f.dataset.type === "number" ? parseFloat(v) : v;
  }
  const w = state.tools.find((x) => x.name === tool);
  // Szene der Prompt-Karten einsetzen (Prompt, Figuren, Negativ, Stile, Extras) und prüfen
  if (typeof cardsArgs === "function" && !cardsArgs(args, tool)) return;
  for (const p of w?.schema?.required || []) if (!(p in args) && !state.imageInputs[p]) { toast(p === "prompt" ? T("image.needPrompt") : T("image.needField", fieldLabel(p))); return; }
  const images = {}; for (const [k, a] of Object.entries(state.imageInputs)) images[k] = { name: a.name, data: a.data };
  state.imageBusy = true; $("#imageRun").textContent = T("image.cancel"); $("#imageStatus").textContent = T("image.running");
  post({ type: "imageTool", tool, arguments: args, images });
  if (typeof cardsStarted === "function") cardsStarted();
};

/** Seitenverhältnis je Bild-URL: Die Zeilen der Galerie springen beim Neuzeichnen nicht. */
const galleryRatios = new Map();
const GALLERY_ROW = 200;   // Zielhöhe einer Galeriezeile in px

/** Bündige Zeilen (wie Google Fotos): So viele Bilder je Zeile, dass die Zeilenhöhe möglichst nah an GALLERY_ROW liegt;
 *  die Zeile füllt die Breite ganz, jedes Bild bleibt vollständig. Die letzte Zeile behält die Zielhöhe. */
function layoutGallery() {
  const g = $("#gallery");
  const figs = [...g.querySelectorAll(":scope > figure")];
  const cs = getComputedStyle(g);
  const width = g.clientWidth - parseFloat(cs.paddingLeft) - parseFloat(cs.paddingRight) - 0.5;
  if (!figs.length || width <= 0) return;
  const gap = parseFloat(cs.columnGap) || 0;
  const fs = getComputedStyle(figs[0]);
  const border = parseFloat(fs.borderLeftWidth) + parseFloat(fs.borderRightWidth) || 0;   // Rahmen zählt nicht zum Bild
  const ratio = (f) => +f.style.getPropertyValue("--r") || 1;
  const heightOf = (row) => (width - (gap + border) * row.length + gap) / row.reduce((s, f) => s + ratio(f), 0);
  // Breiten mit Nachkommastellen: Die Zeile schließt rechts bündig ab, alle Bilder einer Zeile sind gleich hoch
  const place = (row, h) => row.forEach((f) => { f.style.width = (ratio(f) * h + border).toFixed(2) + "px"; });
  let row = [];
  for (const f of figs) {
    const before = row.length ? heightOf(row) : Infinity;
    row.push(f);
    const h = heightOf(row);
    if (h > GALLERY_ROW) continue;
    if (row.length > 1 && before - GALLERY_ROW < GALLERY_ROW - h) {
      // ohne das neue Bild liegt die Zeile näher an der Zielhöhe: Zeile davor abschließen
      row.pop(); place(row, before); row = [f];
      continue;
    }
    place(row, h); row = [];
  }
  if (row.length) {
    place(row, Math.min(heightOf(row), GALLERY_ROW));
  }
}
let galleryLayoutPending = false;
function queueGalleryLayout() {
  if (galleryLayoutPending) return;
  galleryLayoutPending = true;
  requestAnimationFrame(() => { galleryLayoutPending = false; layoutGallery(); });
}
new ResizeObserver(queueGalleryLayout).observe($("#gallery"));

function showGallery(list) {
  const g = $("#gallery"); g.innerHTML = "";
  if (!list.length) { g.append(el("p", "muted", T("gallery.empty"))); return; }
  for (const b of list) {
    const f = el("figure"); const img = el("img");
    const setRatio = (r) => f.style.setProperty("--r", r.toFixed(4));
    if (b.w > 0 && b.h > 0) galleryRatios.set(b.url, b.w / b.h);   // Größe aus der Galerie-Liste (Dateikopf)
    if (galleryRatios.has(b.url)) setRatio(galleryRatios.get(b.url));
    img.addEventListener("load", () => {
      if (!img.naturalHeight) return;
      const r = img.naturalWidth / img.naturalHeight;
      if (galleryRatios.get(b.url) === r && f.style.getPropertyValue("--r")) return;
      galleryRatios.set(b.url, r); setRatio(r); queueGalleryLayout();
    });
    img.src = b.url; img.loading = "lazy";
    setupImage(img, b.original, [[T("gallery.delete"), () => post({ type: "deleteFromGallery", url: b.url })]]);
    f.dataset.url = b.url;
    // vor den Handlern des Bildes (capture): Mehrfachauswahl wie unter „ComfyUI Bilder“
    f.addEventListener("click", (e) => clickGalleryImage(e, b.url), true);
    f.addEventListener("contextmenu", (e) => galleryMenu(e, b.url), true);
    f.append(img, el("figcaption", null, (b.prompt || b.tool || "") + (b.time ? " · " + new Date(b.time).toLocaleString(locale, { dateStyle: "short", timeStyle: "short" }) : "")));
    const info = imageInfo(b.info);
    if (info) { const d = el("div", "imageInfo", info); d.title = info; f.append(d); }
    f.title = b.prompt || "";
    g.append(f);
  }
  const urls = new Set(list.map((b) => b.url));
  for (const u of [...gallerySel.urls]) if (!urls.has(u)) gallerySel.urls.delete(u);
  if (!urls.has(gallerySel.anchor)) gallerySel.anchor = null;
  markGallerySelection();
  queueGalleryLayout();
}

// Mehrfachauswahl der Galerie: Strg+Klick dazu/weg, Umschalt+Klick Bereich, Strg+A alle, Entf löschen, Esc aufheben
const gallerySel = { urls: new Set(), anchor: null };
const galleryUrls = () => [...document.querySelectorAll("#gallery figure")].map((f) => f.dataset.url);
const selectedGallery = () => galleryUrls().filter((u) => gallerySel.urls.has(u));

function selectGallery(urls, anchor) {
  gallerySel.urls = new Set(urls);
  gallerySel.anchor = anchor;
  markGallerySelection();
}
function markGallerySelection() {
  for (const f of document.querySelectorAll("#gallery figure")) f.classList.toggle("selected", gallerySel.urls.has(f.dataset.url));
}

function clickGalleryImage(ev, url) {
  const ctrl = ev.ctrlKey || ev.metaKey;
  $("#gallery").focus({ preventScroll: true });
  if (!ctrl && !ev.shiftKey) { selectGallery([], url); return; }   // normaler Klick: Großansicht wie bisher
  ev.preventDefault(); ev.stopPropagation(); $("#contextMenu").hidden = true;
  if (ev.shiftKey && gallerySel.anchor) {
    const order = galleryUrls();
    const a = order.indexOf(gallerySel.anchor), b = order.indexOf(url);
    const range = order.slice(Math.min(a, b), Math.max(a, b) + 1);
    selectGallery(ctrl ? [...gallerySel.urls, ...range] : range, gallerySel.anchor);
    return;
  }
  const next = new Set(gallerySel.urls);
  if (next.has(url)) next.delete(url); else next.add(url);
  selectGallery([...next], url);
}

/** Rechtsklick auf eines von mehreren markierten Bildern: gemeinsames Menü; sonst das Menü des einzelnen Bildes. */
function galleryMenu(ev, url) {
  if (!gallerySel.urls.has(url) || gallerySel.urls.size < 2) { selectGallery([], url); return; }
  ev.preventDefault(); ev.stopPropagation();
  const urls = selectedGallery(), n = urls.length;
  showMenu(ev.clientX, ev.clientY, [
    [T("gallery.attach", n), () => { showTab("chatView"); post({ type: "galleryAction", action: "attach", urls }); }],
    [T("gallery.save", n), () => post({ type: "galleryAction", action: "save", urls })],
    null,
    [T("gallery.deleteMany", n), () => deleteGallery(urls)],
  ]);
}

function deleteGallery(urls) {
  if (!urls.length) return;
  const question = urls.length === 1 ? T("gallery.delete.one") : T("gallery.delete.many", urls.length);
  if (!confirm(question)) return;
  post({ type: "galleryAction", action: "delete", urls });
}

$("#gallery").tabIndex = -1;
$("#gallery").addEventListener("keydown", (e) => {
  if (!$("#lightbox").hidden) return;
  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "a") { e.preventDefault(); selectGallery(galleryUrls(), gallerySel.anchor); }
  else if (e.key === "Delete" && gallerySel.urls.size) { e.preventDefault(); deleteGallery(selectedGallery()); }
  else if (e.key === "Escape" && gallerySel.urls.size) { e.preventDefault(); selectGallery([], null); }
});

// ------------------------------------------------------------------ Hilfen für Einstellungen und Dialoge

/** Knopf mit Rückfrage per zweitem Klick (wie „Löschen“ an Nachrichten). */
function confirmButton(text, cls, action) {
  const b = el("button", cls, text);
  b.onclick = (e) => {
    e.stopPropagation();
    if (!b.classList.contains("confirm")) { b.classList.add("confirm"); b.textContent = T("common.really"); setTimeout(() => { b.classList.remove("confirm"); b.textContent = text; }, 4000); return; }
    action();
  };
  return b;
}

/** Modellauswahl füllen; empty = Text der Option mit leerem Wert (z. B. „Wie der Chat“). Unbekannte Werte bleiben sichtbar. */
function fillModelSelect(s, value, empty) {
  s.innerHTML = "";
  if (empty) { const o = el("option", null, empty); o.value = ""; s.append(o); }
  for (const m of state.models) { const o = el("option", null, m.name + (m.context ? " · " + shortContext(m.context) : "")); o.value = m.id; s.append(o); }
  if (value && !state.models.some((m) => m.id === value)) { const o = el("option", null, T("model.unavailable", value)); o.value = value; s.append(o); }
  s.value = value || (empty ? "" : state.models[0]?.id || "");
  const tip = () => s.title = s.selectedOptions[0]?.textContent || ""; tip(); s.onchange = tip;   // gekürzter Name: vollständig als Tooltip
}

// ------------------------------------------------------------------ Zentrale

/** Bereiche vom C#-Teil („central“): Auswahllisten und Seitenleiste neu (eingestellt werden sie in der Seitenleiste). */
function showCentral(m) {
  state.central = m;
  $("#settingsSharedSkillsFolder").title = m.sharedSkillsRoot;
  fillHubSelects();
  renderSidebar();
}
$("#sharedSkillsPick").onclick = () => post({ type: "pickFolder", purpose: "sharedSkills" });

/**
 * Knopf „AGENTS.md einrichten/anpassen“: neuer Chat (im Projekt bzw. ohne), darin die Bitte an die KI, den eingebauten
 * Skill zu nutzen. Gesendet wird, sobald der neue Chat da ist (case "chat").
 */
function startAgentsSetup(project, hub) {
  if (state.busy) { toast(T("chat.waitForAnswer")); return; }
  const has = project ? project.hasEntry : findArea(hub)?.hasEntry;
  const where = project ? T("agents.where.project", project.name) : T("agents.where.hub", hubLabel(hub), hub);
  state.pendingSend = T(has ? "agents.request.adjust" : "agents.request.setup", where, T("skill.agentsSetup.name"));
  if (!$("#settingsView").hidden) $("#settingsCancel").click();
  projectEdit = null;
  showTab("chatView");
  post(project ? { type: "newChat", projectId: project.id } : { type: "newChat", hub });
}

// ------------------------------------------------------------------ Ordner (Einstellungen und Eingabeleiste)

const MODES = ["askChanges", "askDelete", "askCommands", "yolo"];   // Text: Schlüssel folder.mode.<modus>

function showLocations() {
  const z = $("#locationList"); z.innerHTML = "";
  for (const l of state.locations) {
    const e = el("div", "entry");
    const info = el("div", "info");
    info.append(el("span", null, "📁 " + l.name), el("span", "small " + (l.exists ? "muted" : "missing"), l.path + (l.exists ? "" : T("common.notFound.suffix"))));
    e.append(info, confirmButton(T("common.remove"), "btn flat", () => post({ type: "locationDelete", id: l.id })));
    z.append(e);
  }
  if (!state.locations.length) z.append(el("div", "muted small", T("folders.none")));
  // Freigaben auf entfernte Orte fallen weg
  state.chat.folders = state.chat.folders.filter((f) => state.locations.some((l) => l.id === f.locationId));
  showFolderButton();
  if (!$("#folderPanel").hidden) showFolderPanel();
}
// ---------------- Einstellungen „Git“: Konten (Token geht nur in den Anmeldespeicher von Git und wird nie zurückgeschickt)

const GIT_FIELDS = { name: "#gitAccName", host: "#gitAccHost", owner: "#gitAccOwner", userName: "#gitAccUser", authorName: "#gitAccAuthor", email: "#gitAccEmail", sshKey: "#gitAccKey" };
let gitAccountId = null;
function gitAccountForm(a) {
  gitAccountId = a?.id || null;
  for (const [k, s] of Object.entries(GIT_FIELDS)) $(s).value = a?.[k] || "";
  $("#gitAccToken").value = "";
  $("#gitAccSave").textContent = T(a ? "settings.git.update" : "settings.git.save");
  for (const e of document.querySelectorAll("#gitAccountList .entry")) e.classList.toggle("active", e.dataset.id === gitAccountId);
}
function gitAccounts(m) {
  $("#gitMissing").hidden = m.available !== false;
  const z = $("#gitAccountList"); z.innerHTML = "";
  for (const a of m.list) {
    const e = el("div", "entry"); e.dataset.id = a.id; e.style.cursor = "pointer";
    const info = el("div", "info");
    const auth = [a.sshKey ? "SSH" : "", a.userName ? a.userName : ""].filter(Boolean).join(" · ");
    info.append(el("span", null, "⎇ " + a.name), el("span", "small muted", a.host + (a.owner ? "/" + a.owner : "") + (auth ? " · " + auth : "") + (a.email ? " · " + a.email : "")));
    e.onclick = (ev) => { if (!ev.target.closest("button")) gitAccountForm(a); };
    e.append(info, confirmButton(T("common.remove"), "btn flat", () => { post({ type: "gitAccountDelete", id: a.id }); if (gitAccountId === a.id) gitAccountForm(null); }));
    z.append(e);
  }
  if (!m.list.length) z.append(el("div", "muted small", T("settings.git.none")));
  if (gitAccountId && !m.list.some((a) => a.id === gitAccountId)) gitAccountForm(null);
  else for (const e of z.querySelectorAll(".entry")) e.classList.toggle("active", e.dataset.id === gitAccountId);
}
$("#gitAccNew").onclick = () => gitAccountForm(null);
$("#gitAccKeyPick").onclick = () => post({ type: "pickFile", purpose: "sshKey" });
$("#gitAccSave").onclick = () => {
  const account = { id: gitAccountId };
  for (const [k, s] of Object.entries(GIT_FIELDS)) account[k] = $(s).value.trim();
  if (!account.host) { toast(T("git.account.hostNeeded")); return; }
  post({ type: "gitAccountSave", account, token: $("#gitAccToken").value });
  $("#gitAccToken").value = "";
  if (!gitAccountId) gitAccountForm(null);
};

$("#locationPick").onclick = () => post({ type: "pickFolder" });
$("#locationAdd").onclick = () => {
  const path = $("#locationPath").value.trim();
  if (!path) { toast(T("folders.needPath")); return; }
  post({ type: "locationSave", location: { name: $("#locationName").value.trim(), path } });
  $("#locationName").value = ""; $("#locationPath").value = "";
};

function showFolderButton() {
  const n = state.chat.folders.length;
  const b = $("#folderButton");
  const g = state.chat.git || GIT_DEFAULT;
  b.textContent = n ? T("rights.button.count", n) : T("ui.folders");
  b.classList.toggle("on", n > 0 || state.chat.commands);
  const gitText = T("rights.git.summary", T("rights.level." + (g.read ? "on" : "off")), T("rights.level." + g.commit), T("rights.level." + g.push));
  b.title = (!n && state.chat.commands ? T("folders.button.commandsOnly")
          : n ? T("folders.button.shared") + " " + state.chat.folders.map((f) => (state.locations.find((l) => l.id === f.locationId)?.name || "?") + " (" + (f.write ? T("folders.access.write") : T("folders.access.read")) + ")").join(", ")
              + " · " + (MODES.includes(state.chat.mode) ? T("folder.mode." + state.chat.mode) : "") + (state.chat.commands ? " · " + T("folders.commandsAllowed") : "")
              : T("ui.folders.title")) + "\n" + gitText;
  foldersChanged();
}

/** Auswahl je Chat: Orte anhaken (Nur lesen / Vollzugriff), Rückfrage-Modus, Befehle. */
function showFolderPanel() {
  const z = $("#folderPanel"); z.innerHTML = "";
  z.append(el("h4", null, T("folders.panel.title")));   // Panel „Rechte“: Ordner, Rückfrage, Terminal, Git
  if (!state.locations.length) {
    const b = el("button", "btn", T("folders.panel.add"));
    b.onclick = () => { z.hidden = true; openSettings(); showSettingsPage("settingsFolders"); };
    z.append(el("div", "muted small", T("folders.none.plural")), b);
  }
  for (const l of state.locations) {
    const grant = state.chat.folders.find((f) => f.locationId === l.id);
    const row = el("div", "folderRow");
    const check = el("input"); check.type = "checkbox"; check.checked = !!grant;
    const access = el("select");
    for (const [v, t] of [["read", T("folders.access.read.cap")], ["write", T("folders.access.write.cap")]]) { const o = el("option", null, t); o.value = v; access.append(o); }
    access.value = grant?.write ? "write" : "read"; access.disabled = !grant;
    const name = el("span", "name", l.name); name.title = l.path;
    const update = () => {
      state.chat.folders = state.chat.folders.filter((f) => f.locationId !== l.id);
      if (check.checked) state.chat.folders.push({ locationId: l.id, write: access.value === "write" });
      access.disabled = !check.checked; showFolderButton();
    };
    check.onchange = update; access.onchange = update;
    row.append(check, name, el("span", "muted small", l.exists ? "" : T("common.missing")), access);
    z.append(row);
  }
  // Ordner direkt hier hinzufügen: kommt in die Liste der Einstellungen und ist für diesen Chat freigegeben (Nur lesen)
  const add = el("button", "btn flat small", T("folders.panel.addHere"));
  add.title = T("folders.panel.addHere.title");
  add.onclick = () => post({ type: "pickFolder", purpose: "chatFolder" });
  z.append(add);
  z.append(el("h4", null, T("folders.panel.ask")));
  const mode = el("select");
  for (const v of MODES) { const o = el("option", null, T("folder.mode." + v)); o.value = v; mode.append(o); }
  mode.value = state.chat.mode; mode.onchange = () => { state.chat.mode = mode.value; showFolderButton(); };
  z.append(mode);
  const label = el("label");
  const commands = el("input"); commands.type = "checkbox"; commands.checked = state.chat.commands;
  commands.onchange = () => { state.chat.commands = commands.checked; showFolderButton(); };
  label.append(commands, document.createTextNode(" " + T(navigator.userAgent.includes("Windows") ? "folders.commands.windows" : "folders.commands.linux")));
  z.append(el("h4", null, T("rights.terminal")), label, el("div", "muted small", T("folders.commands.hint")));
  // Git: drei Gruppen mit Aus/Fragen/Erlaubt (Lesen nur Aus/Erlaubt)
  z.append(el("h4", null, T("rights.git")));
  state.chat.git ??= { ...GIT_DEFAULT };
  for (const [key, levels] of [["read", ["off", "on"]], ["commit", ["off", "ask", "on"]], ["push", ["off", "ask", "on"]]]) {
    const row = el("div", "folderRow");
    const sel = el("select");
    for (const v of levels) { const o = el("option", null, T("rights.level." + v)); o.value = v; sel.append(o); }
    sel.value = key === "read" ? (state.chat.git.read ? "on" : "off") : state.chat.git[key];
    sel.onchange = () => { state.chat.git[key] = key === "read" ? sel.value === "on" : sel.value; showFolderButton(); };
    const name = el("span", "name", T("rights.git." + key)); name.title = T("rights.git." + key + ".title");
    row.append(name, sel);
    z.append(row);
  }
  z.append(el("div", "muted small", T("rights.git.hint")));
}
// ---------------- Ordner aus dem Rechte-Panel hinzufügen (Entscheidung des Nutzers 17.12.2026: Start mit „Nur lesen“)
let pendingChatFolder = null;
const samePath = (a, b) => a.replace(/[\\/]+$/, "").toLowerCase() === b.replace(/[\\/]+$/, "").toLowerCase();
function addChatFolder(path) {
  const l = state.locations.find((x) => samePath(x.path, path));
  if (l) { grantChatFolder(l.id); return; }
  pendingChatFolder = path;
  post({ type: "locationSave", location: { name: "", path } });   // Name = Ordnername (C# macht ihn eindeutig)
}
function grantChatFolder(id) {
  if (!state.chat.folders.some((f) => f.locationId === id)) state.chat.folders.push({ locationId: id, write: false });
  showFolderButton();
  if (!$("#folderPanel").hidden) showFolderPanel();
}
$("#folderButton").onclick = (e) => { e.stopPropagation(); const z = $("#folderPanel"); if (z.hidden) { showFolderPanel(); z.hidden = false; } else z.hidden = true; };
// Die Auswahllisten der Dropdowns (#selectList) liegen außerhalb des Panels: ein Klick darauf gehört noch zum Panel
document.addEventListener("click", (e) => { if (!$("#folderPanel").hidden && !e.target.closest("#folderPanel, #folderButton, #selectList")) $("#folderPanel").hidden = true; });

// ------------------------------------------------------------------ Rückfragen der KI (Dateien, Befehle)

/** Offene Rückfragen: ID → Antwort-Funktion (für die Karte und den Reiter „Vorschlag“ der Code-Ansicht). */
const confirmAnswers = new Map();
function showConfirm(m) {
  $("#welcome")?.remove();
  const card = el("div", "confirmCard"); card.dataset.id = m.id;
  card.append(el("div", "title", "❓ " + m.title));
  if (m.change) card.append(changeView(m.change, true));
  else if (m.detail) card.append(el("pre", null, m.detail));
  const bar = el("div", "bar");
  if (m.change && (m.change.before != null || m.change.after != null)) {
    const big = el("button", "btn flat", T("confirm.larger")); big.onclick = () => openChange(m.change);
    bar.append(big, el("span", "spacer"));
  }
  const no = el("button", "btn", T("confirm.deny")), yes = el("button", "btn accent", T("confirm.allow"));
  const answer = (allow) => {
    if (!confirmAnswers.delete(m.id)) return;   // schon beantwortet (Karte oder Reiter „Vorschlag“)
    post({ type: "confirmAnswer", id: m.id, allow }); card.remove(); codeConfirmClosed(m.id, allow);
  };
  confirmAnswers.set(m.id, answer);
  no.onclick = () => answer(false); yes.onclick = () => answer(true);
  bar.append(no, yes); card.append(bar);
  $("#messages").append(card); scrollDown(true);
  yes.focus();
  codeProposal(m);   // Code-Ansicht: zusätzlich als Reiter mit Diff (editor.js)
}

/** Hinweis auf eine veraltete WebView2-Laufzeit (einmal je Start), über der Eingabe, damit ein neuer Chat ihn nicht wegräumt. */
function showEngineWarning(m) {
  $("#engineWarning")?.remove();
  const card = el("div", "confirmCard"); card.id = "engineWarning";
  card.append(el("div", "title", T("engine.title")), el("p", null, m.text), el("pre", null, m.command));
  const bar = el("div", "bar"), copy = el("button", "btn", T("engine.copy")), ok = el("button", "btn accent", T("engine.ok"));
  copy.onclick = () => { post({ type: "copyText", text: m.command }); toast(T("engine.copied")); };
  ok.onclick = () => card.remove();
  bar.append(copy, ok); card.append(bar);
  $("#composer").before(card);
}

// ------------------------------------------------------------------ Rückfrage mit Auswahl (ask_user, wie bei Claude/Copilot)

/**
 * Karte über der Eingabe, wie bei Claude: je Frage ein Reiter (✓, sobald beantwortet), dazu bei mehreren Fragen der Reiter
 * „Absenden“ mit allen Antworten. Ein Klick wählt nur (erneuter Klick hebt auf); weiter geht es mit „Weiter →“ bzw. Enter
 * im Feld „Eigene Antwort“. ←/→ wechseln die Reiter. „Überspringen“ geht jederzeit.
 */
function showAsk(m) {
  $("#welcome")?.remove();
  const qs = m.questions, many = qs.length > 1;
  const card = el("div", "confirmCard askCard"); card.dataset.id = m.id; card.tabIndex = -1;
  const picks = qs.map(() => ({ selected: new Set(), other: "" }));
  const answered = (i) => picks[i].selected.size > 0 || picks[i].other.trim() !== "";
  const ready = () => picks.every((_, i) => answered(i));
  let page = 0;   // Reiter: 0 … n-1 Fragen, n = Absenden

  const head = el("div", "askTop");
  head.append(el("span", "title", T("ask.title")));
  const tabs = el("div", "askTabs");
  if (many) head.append(tabs);
  card.append(head);
  const pages = el("div", "askPages");
  card.append(pages);
  const bar = el("div", "bar");
  card.append(bar);

  const done = (answer) => { post({ type: "askAnswer", id: m.id, ...answer }); card.remove(); };
  const submit = () => { if (ready()) done({ answers: picks.map((p) => ({ selected: [...p.selected], other: p.other.trim() })) }); };
  /** Nach einer Antwort: nächste offene Frage, sonst „Absenden“ (bei einer Frage: gleich absenden). */
  const next = () => {
    if (!many) { submit(); return; }
    const open = qs.findIndex((_, i) => i > page && !answered(i));
    const before = qs.findIndex((_, i) => !answered(i));
    show(open >= 0 ? open : before >= 0 && before !== page ? before : qs.length);
  };

  // eine Seite je Frage
  const questionPages = qs.map((q, i) => {
    const box = el("div", "askQuestion");
    const top = el("div", "askHead");
    top.append(el("span", "askText", q.question));
    if (q.multiSelect) top.append(el("span", "askHint", T("ask.multi")));
    box.append(top);
    const list = el("div", "askOptions");
    for (const o of q.options) {
      const b = el("button", "askOption"); b.type = "button"; b.dataset.label = o.label;
      b.setAttribute("role", q.multiSelect ? "checkbox" : "radio"); b.setAttribute("aria-checked", "false");
      const label = el("span", "askLabel", o.label);
      if (o.recommended) label.append(el("span", "askRecommended", T("ask.recommended")));
      const body = el("span", "askBody"); body.append(label);
      if (o.description) body.append(el("span", "askDescription", o.description));
      b.append(el("span", "askMark" + (q.multiSelect ? " multi" : "")), body);   // Kästchen bzw. Kreis per CSS
      b.onclick = () => {
        const p = picks[i];
        // erneuter Klick auf die gewählte Antwort hebt sie auf (auch bei Einfachauswahl); dann kein Sprung weiter
        const wasOn = p.selected.has(o.label);
        if (!q.multiSelect) p.selected.clear();
        if (wasOn) p.selected.delete(o.label); else p.selected.add(o.label);
        for (const x of list.children) {
          const on = p.selected.has(x.dataset.label);
          x.classList.toggle("on", on); x.setAttribute("aria-checked", String(on));
        }
        refresh();   // kein Sprung: weiter geht es nur mit „Weiter →“ (Wunsch des Nutzers 11.12.2026)
      };
      list.append(b);
    }
    box.append(list);
    const other = el("input", "askOther"); other.type = "text"; other.placeholder = T("ask.other");
    other.oninput = () => { picks[i].other = other.value; refresh(); };
    other.onkeydown = (e) => { if (e.key === "Enter" && answered(i)) { e.preventDefault(); next(); } };
    box.append(other);
    pages.append(box);
    return box;
  });
  // Seite „Absenden“: alle Antworten, offene Fragen anklickbar
  const review = el("div", "askReview");
  if (many) pages.append(review);

  function refresh() {
    if (many) {
      tabs.innerHTML = "";
      qs.forEach((q, i) => {
        // Reiter im Stil der Schalter der Eingabezeile (.ctl.toggle, aktiv = .on)
        const t = el("button", "ctl toggle askTab" + (i === page ? " on" : "") + (answered(i) ? " done" : ""), (answered(i) ? "✓ " : "") + (q.header || T("ask.question", i + 1)));
        t.type = "button"; t.title = q.question; t.onclick = () => show(i);
        tabs.append(t);
      });
      const s = el("button", "ctl toggle askTab" + (page === qs.length ? " on" : ""), T("ask.submitTab")); s.type = "button"; s.onclick = () => show(qs.length);
      tabs.append(s);
      review.innerHTML = "";
      review.append(el("div", "askText", ready() ? T("ask.review.ready") : T("ask.review.missing")));
      qs.forEach((q, i) => {
        const r = el("button", "askReviewRow" + (answered(i) ? "" : " missing")); r.type = "button"; r.onclick = () => show(i);
        const p = picks[i];
        const a = [...p.selected, ...(p.other.trim() ? ["„" + p.other.trim() + "“"] : [])].join(", ");
        r.append(el("span", "askReviewQ", q.question), el("span", "askReviewA", a || T("ask.open")));
        review.append(r);
      });
    }
    // Leiste je Seite
    bar.innerHTML = "";
    // Knöpfe wie in der Eingabezeile: .ctl, Hauptknopf .ctl.accent
    const skip = el("button", "ctl toggle", T("ask.skip")); skip.onclick = () => done({ skipped: true });
    bar.append(skip, el("span", "spacer"));
    if (many && page > 0) { const back = el("button", "ctl toggle", T("ask.back")); back.onclick = () => show(page - 1); bar.append(back); }
    if (!many || page === qs.length) {
      const send = el("button", "ctl accent", T("ask.send")); send.disabled = !ready(); send.onclick = submit; bar.append(send);
    } else {
      const go = el("button", "ctl accent", T("ask.next")); go.disabled = !answered(page); go.onclick = next; bar.append(go);
    }
  }

  function show(i) {
    page = i;
    questionPages.forEach((b, k) => b.hidden = k !== i);
    review.hidden = i !== qs.length;
    refresh();
    // Fokus auf die Karte (für ←/→ und Tab), nicht auf eine Antwort – deren Fokusrahmen sähe wie eine Auswahl aus
    card.focus({ preventScroll: true });
  }

  card.addEventListener("keydown", (e) => {
    if (!many || e.target.tagName === "INPUT") return;
    if (e.key === "ArrowRight" && page < qs.length) { e.preventDefault(); show(page + 1); }
    if (e.key === "ArrowLeft" && page > 0) { e.preventDefault(); show(page - 1); }
  });
  $("#messages").append(card);
  show(0);
  scrollDown(true);
}

// ------------------------------------------------------------------ Projekte

/** Ziel für gezogene Chats: allowed(chat) prüft, ob der Bereich passt; act(chat) verschiebt. */
function dropTarget(e, allowed, act) {
  e.addEventListener("dragover", (ev) => { if (!state.dragChat || !allowed(state.dragChat)) return; ev.preventDefault(); ev.dataTransfer.dropEffect = "move"; e.classList.add("dropTarget"); });
  e.addEventListener("dragleave", () => e.classList.remove("dropTarget"));
  e.addEventListener("drop", (ev) => {
    e.classList.remove("dropTarget");
    const c = state.dragChat; if (!c || !allowed(c)) return;
    ev.preventDefault(); ev.stopPropagation();
    act(c);
  });
}

/** Teile des Projektdialogs, die vom gespeicherten Projekt abhängen (Ordner-Vorgaben, Zustand des Ordners). */
function fillProjectDialog() {
  const p = state.projects.find((x) => x.id === projectEdit.id);
  $("#projectTitle").textContent = projectEdit.id ? T("project.edit") : T("project.new");
  $("#projectDelete").hidden = !projectEdit.id;
  // Ordner-Vorgaben
  const f = $("#projectFolders"); f.innerHTML = "";
  for (const l of state.locations) {
    const grant = projectEdit.folders.find((x) => x.locationId === l.id);
    const e = el("div", "entry");
    const check = el("input"); check.type = "checkbox"; check.checked = !!grant;
    const access = el("select");
    for (const [v, t] of [["read", T("folders.access.read.cap")], ["write", T("folders.access.write.cap")]]) { const o = el("option", null, t); o.value = v; access.append(o); }
    access.value = grant?.write ? "write" : "read"; access.disabled = !grant;
    const update = () => {
      projectEdit.folders = projectEdit.folders.filter((x) => x.locationId !== l.id);
      if (check.checked) projectEdit.folders.push({ locationId: l.id, write: access.value === "write" });
      access.disabled = !check.checked;
    };
    check.onchange = update; access.onchange = update;
    e.append(check, el("span", "text", "📁 " + l.name), access);
    f.append(e);
  }
  if (!state.locations.length) f.append(el("div", "muted small", T("project.noFolders")));
  $("#projectStatus").textContent = !p ? T("project.status.new")
    : !p.exists ? T("project.status.missing") : p.hasEntry ? T("project.status.entry") : T("project.status.noEntry");
  // erst für ein gespeichertes Projekt mit vorhandenem Ordner
  $("#projectSetup").hidden = !p || !p.exists;
  $("#projectSetup").textContent = p?.hasEntry ? T("settings.agentsAdjust") : T("settings.agentsSetup");
}
const fileSize = (b) => b < 1024 ? b + " B" : b < 1048576 ? (b / 1024).toFixed(1) + " KB" : (b / 1048576).toFixed(1) + " MB";

$("#projectPick").onclick = () => post({ type: "pickFolder", purpose: "project" });
$("#projectSetup").onclick = () => { const p = state.projects.find((x) => x.id === projectEdit?.id); if (p) startAgentsSetup(p); };
$("#projectCancel").onclick = () => { projectEdit = null; showTab("chatView"); };
$("#projectDelete").onclick = () => { const p = findProject(projectEdit?.id); if (p) deleteProject(p); };
$("#projectSave").onclick = () => {
  if (!$("#projectPath").value.trim()) { toast(T("project.needPath")); $("#projectPath").focus(); return; }
  // Bereich gewechselt und das Projekt hat schon Chats: Rückfrage nur bei „Nur lokale KI“ → extern
  const old = state.projects.find((x) => x.id === projectEdit.id);
  if (old && (state.chatList || []).some((c) => c.projectId === old.id) && !moveAllowed(old.hub, $("#projectHub").value)) return;
  post({ type: "projectSave", project: { id: projectEdit.id, name: $("#projectName").value.trim(), path: $("#projectPath").value.trim(),
    hub: $("#projectHub").value, icon: $("#projectIcons").dataset.value, folders: projectEdit.folders } });
};

// ------------------------------------------------------------------ Skills

const SKILL_ICONS = { work: "💼 ", private: "🏠 " };
function showSkills() {
  const z = $("#skillList"); z.innerHTML = "";
  for (const k of state.skills) {
    const e = el("div", "entry");
    const on = el("input"); on.type = "checkbox"; on.checked = k.enabled; on.title = T("skills.enabled");
    on.onchange = () => post({ type: "skillToggle", id: k.id, enabled: on.checked });
    const info = el("div", "info");
    info.append(el("span", null, k.name), el("span", "muted small", (k.description || "—") + (k.files > 0 ? " · " + T("skills.files", k.files) : "") + ` · ${SKILL_ICONS[k.scope] || ""}${k.source}`));
    info.title = k.folderPath;
    const edit = el("button", "btn flat", k.editable ? T("skills.edit") : T("skills.view")); edit.onclick = () => openSkill(k);
    e.append(on, info, edit);
    z.append(e);
  }
  if (!state.skills.length) z.append(el("div", "muted small", T("skills.none")));
}

let skillEdit = null;
function openSkill(k) {
  skillEdit = k;
  // Skills aus Benutzerordner (andere Tools) und eingebaute nur ansehen; ändern lassen sich allgemeine, Work und Privat
  const readOnly = !!k && !k.editable;
  $("#skillTitle").textContent = !k ? T("skill.new") : readOnly ? T("skill.readOnly", k.source) : T("skill.edit");
  $("#skillName").value = k?.name || ""; $("#skillDescription").value = k?.description || ""; $("#skillBody").value = k?.body || "";
  for (const f of ["#skillName", "#skillDescription", "#skillBody"]) $(f).readOnly = readOnly;
  $("#skillFilesHint").textContent = k
    ? T("skill.folder", k.folderPath) + (k.files > 0 ? T("skill.folder.files", k.files) : readOnly ? "" : T("skill.folder.more"))
    : T("skill.newIn", $("#skillScope").selectedOptions[0].textContent, state.skillsFolders[$("#skillScope").value]);
  $("#skillSave").hidden = readOnly;
  $("#skillDelete").hidden = !k || readOnly; $("#skillDelete").textContent = T("common.delete"); $("#skillDelete").classList.remove("confirm");
  $("#skillDialog").hidden = false; $("#skillName").focus();
}
$("#skillAdd").onclick = () => openSkill(null);
$("#skillImport").onclick = () => post({ type: "skillImport", scope: $("#skillScope").value });
$("#skillsOpenFolder").onclick = () => post({ type: "skillsOpenFolder", scope: $("#skillScope").value });
$("#skillCancel").onclick = () => $("#skillDialog").hidden = true;
$("#skillDelete").onclick = () => {
  const b = $("#skillDelete");
  if (!b.classList.contains("confirm")) { b.classList.add("confirm"); b.textContent = T("skill.reallyDelete"); return; }
  post({ type: "skillDelete", id: skillEdit.id, scope: skillEdit.scope }); $("#skillDialog").hidden = true;
};
$("#skillSave").onclick = () => {
  if (!$("#skillName").value.trim()) { toast(T("skill.needName")); $("#skillName").focus(); return; }
  if (!$("#skillDescription").value.trim()) { toast(T("skill.needDescription")); $("#skillDescription").focus(); return; }
  post({ type: "skillSave", id: skillEdit?.id || null, scope: skillEdit?.scope || $("#skillScope").value, name: $("#skillName").value.trim(), description: $("#skillDescription").value.trim(), body: $("#skillBody").value });
  $("#skillDialog").hidden = true;
};

// ------------------------------------------------------------------ Dateibereich (rechts)

// Art der Änderung: Zeichen; Text über den Schlüssel change.<art>
const CHANGE_ICONS = { create: "➕", write: "✎", folder: "📁", move: "↪", delete: "🗑", command: "⌘", browser: "🖥", copy: "⧉", zip: "🗜", unzip: "📦", download: "⬇" };
const changeKind = (kind) => CHANGE_ICONS[kind] ? [CHANGE_ICONS[kind], T("change." + kind)] : ["•", kind];

function setFilePanel(show) {
  files.wanted = show;
  store("filePanelOpen", show ? 1 : 0);   // gemerkt, gilt für Chat und Code-Ansicht
  $("#filePanel").hidden = (!show && !window.codeActive?.()) || $("#chatView").hidden;
  fitLayout();
  $("#filesButton").classList.toggle("on", show);
  $("#filePanelOpen").hidden = show;
  if (show) refreshFilePanel();
  window.codeLayout?.();
}
$("#filePanelOpen").onclick = () => setFilePanel(true);
$("#filePanelHandle").onclick = () => setFilePanel(false);
$("#filesButton").onclick = () => setFilePanel(!files.wanted);
$("#filePanelClose").onclick = () => setFilePanel(false);
$("#fileRefresh").onclick = () => refreshFilePanel();
for (const t of document.querySelectorAll("#fileTabs .tab")) t.onclick = () => showFilePage(t.dataset.page);
function showFilePage(id) {
  for (const t of document.querySelectorAll("#fileTabs .tab")) t.classList.toggle("active", t.dataset.page === id);
  for (const p of document.querySelectorAll(".filePage")) p.classList.toggle("active", p.id === id);
  if (id === "fileImages" && !pcImages.loaded) loadPcImages();
  if (id === "fileGit") loadGitRepos();
}

// ---------------- Größen: Seitenleiste (ein-/ausklappen, Breite), Dateibereich (Breite, Höhe der Liste); gemerkt
const CHAT_MIN = 640, SIDEBAR_MIN = 270, SIDEBAR_MAX = 490, PANEL_MIN = 300;
const stored = (key) => { try { return localStorage.getItem(key); } catch { return null; } };
const store = (key, value) => { try { localStorage.setItem(key, String(value)); } catch { } };
const sidebarWidth = () => $("#sidebar").getBoundingClientRect().width;
/** Abstand der schwebenden Seitenleisten zum Fensterrand (margin in app.css). */
const SIDE_GAP = 8;

/**
 * Mindestbreite des Chats: alle Knöpfe der Eingabeleiste in einer Zeile (Knöpfe + Abstände + Innenabstand und Rand der
 * Eingabe + 44 px Rand), mindestens CHAT_MIN. Ohne sichtbaren Chat (Reiter „Bilder“) CHAT_MIN.
 */
function chatMin() {
  const bar = $("#composer .bar.actions");
  // Formular in der Mitte (Einstellungen, Bereich, Projekt): seine Mindestbreite (CSS) plus Innenabstand der Ansicht
  const form = document.querySelector(".formView:not([hidden])");
  if (form) {
    const card = form.querySelector(".formCard"), v = getComputedStyle(form);
    return Math.max(CHAT_MIN, Math.ceil(parseFloat(getComputedStyle(card).minWidth) + parseFloat(v.paddingLeft) + parseFloat(v.paddingRight)));
  }
  if ($("#chatView").hidden || !bar) return CHAT_MIN;
  const items = [...bar.children].filter((e) => !e.classList.contains("spacer") && e.getClientRects().length);
  const gap = parseFloat(getComputedStyle(bar).columnGap) || 0, c = getComputedStyle($("#composer"));
  const need = items.reduce((sum, e) => sum + e.getBoundingClientRect().width, 0) + gap * items.length
    + parseFloat(c.paddingLeft) + parseFloat(c.paddingRight) + parseFloat(c.borderLeftWidth) + parseFloat(c.borderRightWidth) + 44;
  return Math.max(CHAT_MIN, Math.ceil(need));
}

/** Dateibereich höchstens so breit, dass der Chat seine Mindestbreite (chatMin) behält. */
function fitPanel(width) {
  const max = Math.max(PANEL_MIN, innerWidth - sidebarWidth() - chatMin() - 2 * SIDE_GAP);
  const w = Math.max(PANEL_MIN, Math.min(max, width ?? $("#filePanel").getBoundingClientRect().width));
  $("#filePanel").style.width = w + "px";
  return w;
}
/**
 * Nach jeder Größenänderung: Dateibereich einpassen und dem Fenster die Mindestbreite melden
 * (Seitenleiste + Chat + ggf. Dateibereich), damit rechts nichts abgeschnitten wird. scale = Gerätepixel je CSS-Pixel (inkl. Zoom).
 */
let reportedMinWidth = "";
function fitLayout() {
  if (window.codeActive?.()) { codeFit(); return; }
  const panelOpen = !$("#filePanel").hidden;
  if (panelOpen) fitPanel();
  const width = Math.ceil(sidebarWidth() + SIDE_GAP + chatMin() + (panelOpen ? PANEL_MIN + SIDE_GAP : 0)), scale = devicePixelRatio || 1;
  if (`${width}/${scale}` === reportedMinWidth) return;
  reportedMinWidth = `${width}/${scale}`;
  post({ type: "minWidth", width, scale });
}
function setSidebarWidth(w) { $("#sidebar").style.width = Math.max(SIDEBAR_MIN, Math.min(SIDEBAR_MAX, w)) + "px"; }
let sidebarCollapsed = false;
function setSidebarCollapsed(collapsed) {
  sidebarCollapsed = collapsed;
  store("sidebarCollapsed", collapsed ? 1 : 0);
  applySidebarCollapsed();
}
/** Eingeklappt, wenn gewünscht oder bei ComfyUI (Liste ausgeblendet, Griff weg). */
function applySidebarCollapsed() {
  // ComfyUI: Symbolspalte mit Namen, ohne Chatliste (CSS #sidebar.comfy); ☰ klappt sie wie sonst ein
  const collapsed = sidebarCollapsed;
  $("#sidebar").classList.toggle("collapsed", collapsed);
  $("#sidebarToggle").title = collapsed ? T("ui.sidebar.expand") : T("ui.sidebar.collapse");
  $("#sidebarHandle").classList.toggle("right", collapsed); $("#sidebarHandle").classList.toggle("left", !collapsed);
  $("#sidebarHandle").title = $("#sidebarToggle").title;
  fitLayout();
}
$("#sidebarToggle").onclick = () => setSidebarCollapsed(!sidebarCollapsed);
$("#railSettings").onclick = () => $("#settingsButton").click();
$("#sidebarHandle").onclick = () => $("#sidebarToggle").click();
addEventListener("keydown", (e) => {
  if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey && e.key.toLowerCase() === "b") { e.preventDefault(); $("#sidebarToggle").click(); }
});
if (Number(stored("sidebarWidth")) >= SIDEBAR_MIN) setSidebarWidth(Number(stored("sidebarWidth")));
if (stored("sidebarCollapsed") === "1") setSidebarCollapsed(true);
if (Number(stored("filePanelWidth")) >= PANEL_MIN) $("#filePanel").style.width = stored("filePanelWidth") + "px";
if (stored("fileListHeight")) $("#filePanel").style.setProperty("--listHeight", stored("fileListHeight") + "px");
addEventListener("resize", fitLayout);
fitLayout();
document.fonts?.ready.then(fitLayout);   // Knopfbreiten stehen erst mit geladener Schrift fest (chatMin)

/** Ziehen mit der Maus: move(ev) bei Bewegung, done() am Ende. */
function drag(e, rows, move, done) {
  e.preventDefault();
  document.body.classList.add("resizing"); document.body.classList.toggle("rows", rows);
  const up = () => {
    document.removeEventListener("mousemove", move); document.removeEventListener("mouseup", up);
    document.body.classList.remove("resizing", "rows"); done();
  };
  document.addEventListener("mousemove", move); document.addEventListener("mouseup", up);
}
$("#sidebarResize").onmousedown = (e) => drag(e, false,
  (ev) => {
    // nur so breit, dass Chat und Dateibereich ihr Minimum behalten (sonst würde das Fenster breiter)
    const room = innerWidth - SIDE_GAP - chatMin() - ($("#filePanel").hidden ? 0 : PANEL_MIN + SIDE_GAP);
    setSidebarWidth(Math.min(ev.clientX - SIDE_GAP, Math.max(sidebarWidth(), room)));
    fitLayout();
  },
  () => store("sidebarWidth", Math.round(sidebarWidth())));
$("#filePanelResize").onmousedown = (e) => drag(e, false,
  (ev) => fitPanel(innerWidth - ev.clientX - SIDE_GAP),
  () => store("filePanelWidth", Math.round($("#filePanel").getBoundingClientRect().width)));
$("#fileSplit").onmousedown = (e) => {
  const panel = $("#filePanel"), top = $("#fileLists").getBoundingClientRect().top, total = panel.getBoundingClientRect().bottom - top;
  let h = 0;
  drag(e, true, (ev) => { h = Math.max(60, Math.min(total - 160, ev.clientY - top)); panel.style.setProperty("--listHeight", h + "px"); },
    () => { if (h) store("fileListHeight", Math.round(h)); });
};

function refreshFilePanel() {
  if ($("#filePanel").hidden) return;
  loadFolder("", $("#fileTree"));
  showChangeList();
  if ($("#fileImages").classList.contains("active")) loadPcImages();
  if ($("#fileGit").classList.contains("active")) loadGitRepos();
}

let foldersTimer = null;
function foldersChanged() {
  clearTimeout(foldersTimer);
  foldersTimer = setTimeout(() => {
    if ($("#filePanel").hidden) return;
    loadFolder("", $("#fileTree"));
    if ($("#fileGit").classList.contains("active")) loadGitRepos();
  }, 400);
}

// ---------------- Reiter „Git“: Repos in den Ordnern des Chats; Änderungen (je Datei stagen), Commit, Fetch/Pull/Push, Historie

const git = { repos: [], repo: null, state: null, busy: false, message: "", error: null };

function loadGitRepos() { post(fileMessage("gitRepos", {})); }
function loadGitState() { if (git.repo) post(fileMessage("gitState", { repo: git.repo })); }

function gitRepos(m) {
  git.repos = m.list || []; git.error = m.error || null;
  if (!git.repos.includes(git.repo)) {
    // Vorauswahl: Repo der offenen Datei, sonst das zuletzt gewählte, sonst das erste
    const open = files.open?.source === "folder" ? files.open.path : "";
    git.repo = git.repos.filter((r) => open.startsWith(r + "/")).sort((a, b) => b.length - a.length)[0]
            || git.repos.find((r) => r === stored("gitRepo")) || git.repos[0] || null;
  }
  if (git.state?.repo !== git.repo) git.state = null;
  renderGit();
  loadGitState();
}

function gitState(m) { if (m.repo !== git.repo) return; git.state = m; renderGit(); }

const gitAction = (type, extra) => post(fileMessage(type, { repo: git.repo, ...extra }));

/** Buchstabe und Farbe je Datei: U neu, A hinzugefügt, M geändert, D gelöscht, R umbenannt. */
function gitCode(f) {
  const c = f.untracked ? "U" : f.index !== " " ? f.index : f.work;
  return { code: c, cls: { U: "add", A: "add", M: "mod", D: "del", R: "mod", C: "add" }[c] || "mod" };
}

function renderGit() {
  const z = $("#fileGit"); if (!z) return;
  const keepScroll = z.scrollTop;
  z.innerHTML = "";
  if (git.error) { z.append(el("div", "muted small", git.error)); return; }
  if (!git.repos.length) { z.append(el("div", "muted small", T("git.ui.noRepos"))); return; }
  const head = el("div", "bar gitHead");
  const sel = el("select");
  for (const r of git.repos) { const o = el("option", null, r); o.value = r; sel.append(o); }
  sel.value = git.repo; sel.onchange = () => { git.repo = sel.value; store("gitRepo", git.repo); git.state = null; renderGit(); loadGitState(); };
  head.append(sel);
  z.append(head);
  const s = git.state;
  if (!s) { z.append(el("div", "muted small", T("git.ui.loading"))); return; }
  if (s.untrusted) {   // fremder Besitzer (z. B. Netzlaufwerk): einmal je Repo freigeben
    const b = el("button", "btn small", T("git.ui.trust")); b.title = T("git.ui.trust.title");
    b.onclick = () => { b.disabled = true; post(fileMessage("gitTrust", { repo: git.repo })); };
    z.append(el("div", "muted small", T("git.ui.untrusted")), b);
    return;
  }
  if (s.error) { z.append(el("div", "muted small", s.error)); return; }
  // Branch, Upstream, Konto
  const info = el("div", "gitInfo small");
  info.append(el("b", null, "⎇ " + (s.branch || "?")));
  if (s.upstream) info.append(el("span", "muted", " → " + s.upstream), el("span", null, ` ↑${s.ahead} ↓${s.behind}`));
  else info.append(el("span", "muted", " · " + T("git.ui.noUpstream")));
  const acc = el("div", "muted small", s.account ? T("git.ui.account", s.account) : s.remote ? T("git.ui.noAccount") : T("git.noRemote"));
  acc.title = s.remote || "";
  // Fetch / Pull / Push
  const bar = el("div", "bar");
  const btn = (label, title, action, disabled) => {
    const b = el("button", "btn flat small", label); b.title = title; b.disabled = git.busy || disabled;
    b.onclick = () => gitAction("gitRemote", { action }); return b;
  };
  bar.append(btn(T("git.ui.fetch"), T("git.ui.fetch.title"), "fetch", !s.remote), btn(T("git.ui.pull") + (s.behind ? " ↓" + s.behind : ""), T("git.ui.pull.title"), "pull", !s.upstream),
             btn(T("git.ui.push") + (s.ahead ? " ↑" + s.ahead : ""), T("git.ui.push.title"), "push", !s.remote || s.noCommits));
  if (git.busy) bar.append(el("span", "muted small", T("git.ui.busy")));
  z.append(info, acc, bar);
  // Änderungen mit Haken (= gestagt)
  const changes = s.files || [];
  const stagedCount = changes.filter((f) => f.staged).length;
  const ch = el("div", "gitSection");
  const all = el("input"); all.type = "checkbox"; all.title = T("git.ui.stageAll");
  all.checked = changes.length > 0 && stagedCount === changes.length; all.indeterminate = stagedCount > 0 && stagedCount < changes.length;
  all.disabled = git.busy || !changes.length;
  all.onchange = () => gitAction("gitStage", { paths: changes.map((f) => f.path), stage: all.checked });
  const h = el("div", "gitTitle"); h.append(all, el("span", null, T("git.ui.changes", changes.length)));
  ch.append(h);
  if (!changes.length) ch.append(el("div", "muted small", T("git.clean")));
  for (const f of changes) {
    const row = el("div", "listRow gitFile");
    const box = el("input"); box.type = "checkbox"; box.checked = f.staged; box.disabled = git.busy;
    box.indeterminate = f.staged && f.changed && !f.untracked;   // teilweise gestagt
    box.title = T(f.staged ? "git.ui.unstage" : "git.ui.stage");
    box.onclick = (ev) => ev.stopPropagation();
    box.onchange = () => gitAction("gitStage", { paths: [f.path], stage: box.checked });
    const { code, cls } = gitCode(f);
    const name = el("span", "name", f.path.split("/").pop()); 
    const dir = f.path.includes("/") ? f.path.slice(0, f.path.lastIndexOf("/")) : "";
    row.title = f.path + (f.oldPath ? " ← " + f.oldPath : "");
    row.append(box, el("span", "gitCode " + cls, code), name, el("span", "muted small gitDir", dir));
    // Code-Ansicht: Vorher/Nachher im Editor, nicht im Detailfeld (Wunsch des Nutzers 19.12.2026)
    row.onclick = () => { if (codeActive() || leaveOpenFile()) gitAction("gitFileDiff", { path: f.path, oldPath: f.oldPath }); };
    row.oncontextmenu = (ev) => {
      ev.preventDefault();
      showMenu(ev.clientX, ev.clientY, [
        [T("git.ui.showDiff"), () => gitAction("gitFileDiff", { path: f.path, oldPath: f.oldPath })],
        ...(codeActive() ? [[T("codeView.openNewTab"), () => { codeNextGitNewTab(git.repo + "/" + f.path); gitAction("gitFileDiff", { path: f.path, oldPath: f.oldPath }); }]] : []),
        [T("git.ui.openFile"), () => openFolderFile(git.repo + "/" + f.path), f.work === "D" || f.index === "D"],
        null,
        [T("git.ui.discard"), () => { if (confirm(T(f.untracked ? "git.ui.discard.new" : "git.ui.discard.confirm", f.path))) gitAction("gitDiscard", { path: f.path }); }, git.busy],
      ]);
    };
    ch.append(row);
  }
  // Commit
  const msg = el("textarea", "gitMessage"); msg.rows = 3; msg.placeholder = T("git.ui.message"); msg.value = git.message;
  const commit = el("button", "btn accent small", T("git.ui.commit", stagedCount));
  const canCommit = () => !git.busy && stagedCount > 0 && msg.value.trim().length > 0;
  commit.disabled = !canCommit();
  commit.title = stagedCount ? T("git.ui.commit.title") : T("git.ui.commit.none");
  msg.oninput = () => { git.message = msg.value; commit.disabled = !canCommit(); };
  const doCommit = () => { if (canCommit()) gitAction("gitCommit", { message: msg.value }); };
  msg.onkeydown = (k) => { if (k.key === "Enter" && (k.ctrlKey || k.metaKey)) { k.preventDefault(); doCommit(); } };
  commit.onclick = doCommit;
  const cbar = el("div", "bar"); cbar.append(el("span", "muted small", T("git.ui.commitHint")), el("span", "spacer"), commit);
  ch.append(msg, cbar);
  z.append(ch);
  // Historie
  const hist = el("div", "gitSection");
  hist.append(el("div", "gitTitle", T("git.ui.history")));
  if (!s.log?.length) hist.append(el("div", "muted small", T("git.noCommits")));
  for (const c of s.log || []) {
    const row = el("div", "listRow gitCommit" + (c.unpushed ? " unpushed" : "") + (codeActive() && code.commit === c.hash ? " active" : ""));
    const when = new Date(c.date);
    row.append(el("span", "gitHash", c.short), el("span", "name", c.subject),
               el("span", "time", isNaN(when) ? "" : when.toLocaleDateString(locale, { day: "2-digit", month: "2-digit", year: "2-digit" })));
    row.title = `${c.hash}\n${c.author} · ${isNaN(when) ? c.date : when.toLocaleString(locale)}${c.unpushed ? "\n" + T("git.ui.unpushed") : ""}`;
    // Code-Ansicht: je Datei des Commits ein Reiter mit Vorher/Nachher
    row.onclick = () => { if (codeActive()) gitAction("gitCommitFiles", { hash: c.hash, subject: c.subject }); else if (leaveOpenFile()) gitAction("gitShow", { hash: c.hash, subject: c.subject }); };
    hist.append(row);
  }
  z.append(hist);
  z.scrollTop = keepScroll;
}

/** Commit im Dateibereich: Kopf, Dateiliste und Diff. */
function showGitCommit(m) {
  if (!leaveOpenFile()) return;
  files.open = { source: "git", path: m.hash };
  const view = renderCode(m.text, "diff");
  view.classList.add("changeBody");
  showViewer("⎇ " + m.hash.slice(0, 8) + " " + (m.subject || ""), git.repo || "", view, []);
  markOpenFile();
}

// ---------------- Ordner-Baum (Ordner des Chats; Pfade wie bei der KI: „Ort/relativ“)

function loadFolder(path, container) {
  files.pending.set(path, container);
  post({ type: "folderList", path, folders: state.chat.folders });
}

function showFolder(m) {
  const z = files.pending.get(m.path); files.pending.delete(m.path);
  if (!z) return;
  z.innerHTML = "";
  if (m.error) { z.append(el("div", "muted small", m.error)); return; }
  if (!m.path && !m.entries.length) { z.append(el("div", "muted small", T("files.noFolder"))); return; }
  if (!m.entries.length) {
    z.append(el("div", "muted small", T("files.empty")));
    if (files.create?.parent === m.path) { const c = files.create; files.create = null; createRow(z, c.parent, c.folder); }
    return;
  }
  for (const e of m.entries) {
    const row = el("div", "treeRow"); row.dataset.path = e.path;
    const twisty = el("span", "twisty", e.folder && !e.link ? "▸" : "");
    const name = el("span", "name", (e.folder ? "📁 " : fileIcon(e.name) + " ") + e.name + (e.link ? " ↪" : ""));
    row.title = e.path + (e.link ? T("files.link") : "");
    row.append(twisty, name);
    if (!e.folder) row.append(el("span", "size", formatSize(e.size)));
    row.oncontextmenu = (ev) => { ev.preventDefault(); treeMenu(ev, e, row); };
    treeDrag(row, e);
    z.append(row);
    if (e.folder) {
      if (e.link) continue;
      const children = el("div", "treeChildren"); children.hidden = true;
      z.append(children);
      const toggle = () => {
        children.hidden = !children.hidden; twisty.textContent = children.hidden ? "▸" : "▾";
        if (children.hidden) files.expanded.delete(e.path); else { files.expanded.add(e.path); loadFolder(e.path, children); }
      };
      row.onclick = toggle;
      if (files.expanded.has(e.path)) { children.hidden = false; twisty.textContent = "▾"; loadFolder(e.path, children); }
    } else row.onclick = () => openFolderFile(e.path);
    if (files.fresh.has(e.path)) {
      row.classList.add("fresh"); row.title += T("files.fresh");
      if (files.scrollTo === e.path) { files.scrollTo = null; requestAnimationFrame(() => row.scrollIntoView({ block: "nearest" })); }
    }
  }
  if (files.create?.parent === m.path) { const c = files.create; files.create = null; createRow(z, c.parent, c.folder); }
  markOpenFile();
}

function fileIcon(name) {
  const ext = name.includes(".") ? name.split(".").pop().toLowerCase() : "";
  if (["png", "jpg", "jpeg", "gif", "webp", "bmp", "ico", "svg"].includes(ext)) return "🖼";
  if (ext === "pdf") return "📕";
  if (["xlsx", "xlsm", "xls", "csv", "tsv", "ods"].includes(ext)) return "📊";
  if (["docx", "docm", "doc", "odt", "rtf"].includes(ext)) return "📃";
  return CODE_LANGS[ext] ? "📝" : "📄";
}
function formatSize(b) { return b < 1024 ? b + " B" : b < 1048576 ? (b / 1024).toFixed(b < 10240 ? 1 : 0) + " KB" : (b / 1048576).toFixed(1) + " MB"; }

function markOpenFile() {
  for (const r of document.querySelectorAll("#fileTree .treeRow")) r.classList.toggle("active", files.open?.source === "folder" && r.dataset.path === files.open.path);
  for (const t of document.querySelectorAll("#fileImages .thumb")) t.classList.toggle("active", files.open?.source === "pcImage" && t.dataset.path === files.open.path);
}

// ---------------- Kontextmenü im Ordner-Baum: Aktionen des Nutzers (auch bei „Nur lesen“ – das gilt nur für die KI;
// sie stehen nicht unter „Geändert“, das ist nur für die KI)

const CAN_CAPTURE = new URLSearchParams(location.search).get("host") !== "avalonia";   // Linux: WebKitGTK bietet kein Bild der Ansicht
const folderOf = (path) => path.includes("/") ? path.slice(0, path.lastIndexOf("/")) : "";
const fileMessage = (type, extra) => ({ type, folders: state.chat.folders, ...extra });

function treeMenu(ev, e, row) {
  if (ev.target.tagName === "INPUT") { fieldMenu(ev, ev.target); return; }   // gerade beim Umbenennen
  const entries = [];
  if (e.folder && !e.link) entries.push(
    [T("files.menu.newFolder"), () => startCreate(e.path, true)],
    [T("files.menu.newFile"), () => startCreate(e.path, false)],
    [T(IS_WINDOWS ? "files.menu.openExplorer" : "files.menu.openFileManager"), () => post(fileMessage("folderReveal", { path: e.path }))],
  );
  if (!e.path.includes("/")) { showMenu(ev.clientX, ev.clientY, entries); return; }   // der freigegebene Ort selbst: nur Anlegen und Öffnen
  if (e.folder && !e.link) entries.push(null);
  if (!e.folder) {
    // Code-Ansicht: Datei neben den offenen Reitern öffnen, ohne die Vorschau zu ersetzen (Wunsch des Nutzers 19.12.2026)
    if (codeActive()) entries.push([T("codeView.openNewTab"), () => codeOpen(e.path, true)], null);
    entries.push(
      [T("files.menu.attach"), () => post(fileMessage("fileAttach", { path: e.path }))],
      [T("files.saveAs"), () => post(fileMessage("fileSaveAs", { path: e.path }))],
      [T("files.menu.print"), () => withOpenFile(e.path, printView)],
    );
    if (CAN_CAPTURE) entries.push(
      [T("files.menu.screenshotCopy"), () => withOpenFile(e.path, () => captureView("copy"))],
      [T("files.menu.screenshotSave"), () => withOpenFile(e.path, () => captureView("save"))],
    );
    entries.push([T(IS_WINDOWS ? "files.menu.showExplorer" : "files.menu.openFileManager"), () => post(fileMessage("fileReveal", { path: e.path }))], null);
  }
  entries.push(
    [T("files.menu.rename"), () => renameTreeEntry(e, row)],
    [T("files.menu.duplicate"), () => post(fileMessage("fileDuplicate", { path: e.path }))],
    [T("chat.delete"), () => {
      const q = T(e.folder ? "files.delete.folder" : "files.delete.file", e.name);
      if (confirm(q)) post(fileMessage("fileDelete", { path: e.path }));
    }],
  );
  showMenu(ev.clientX, ev.clientY, entries);
}

const IS_WINDOWS = CAN_CAPTURE;   // Linux-Host ist Avalonia (?host=avalonia)

/** „Neuer Ordner“/„Neue Datei“: Ordner aufklappen (neu laden), dann oben eine Zeile mit Namensfeld (siehe showFolder). */
function startCreate(parent, folder) {
  const row = document.querySelector(`#fileTree .treeRow[data-path="${CSS.escape(parent)}"]`);
  const children = row?.nextElementSibling;
  if (!children?.classList.contains("treeChildren")) return;
  children.hidden = false; row.querySelector(".twisty").textContent = "▾"; files.expanded.add(parent);
  files.create = { parent, folder };
  loadFolder(parent, children);
}

/** Zeile mit Namensfeld zum Anlegen; Enter legt an, Esc bricht ab. Neue Datei wird danach geöffnet. */
function createRow(container, parent, folder) {
  const row = el("div", "treeRow creating");
  const i = el("input", "treeRename"); i.value = T(folder ? "files.newFolder.name" : "files.newFile.name");
  row.append(el("span", "twisty", ""), el("span", null, folder ? "📁" : "📄"), i);
  container.prepend(row);
  i.focus();
  const dot = folder ? -1 : i.value.lastIndexOf(".");
  i.setSelectionRange(0, dot > 0 ? dot : i.value.length);
  let finished = false;
  const finish = (ok) => {
    if (finished) return; finished = true;
    const v = i.value.trim();
    row.remove();
    if (ok && v) post(fileMessage("fileCreate", { parent, name: v, folder }));
  };
  i.onclick = (k) => k.stopPropagation();
  i.onkeydown = (k) => { k.stopPropagation(); if (k.key === "Enter") finish(true); if (k.key === "Escape") finish(false); };
  i.onblur = () => finish(true);
}

/** Ziel einer Zeile beim Ziehen: der Ordner selbst bzw. bei Dateien ihr Ordner. */
const dropFolderOf = (e) => e.folder && !e.link ? e.path : folderOf(e.path);
/** Darf das Gezogene (Baum) nach target? Nicht in sich selbst, nicht in den eigenen Ordner (außer Kopie). */
const canTreeDrop = (target, copy) => {
  const d = files.drag; if (!d || !target) return false;
  if (target === d.path || target.startsWith(d.path + "/")) return false;
  return copy || folderOf(d.path) !== target;
};

/** Ziehen im Baum (verschieben, mit Strg kopieren) und aus dem Explorer (kopieren). */
function treeDrag(row, e) {
  if (e.path.includes("/")) {
    row.draggable = true;
    row.ondragstart = (ev) => {
      if (ev.target.tagName === "INPUT") { ev.preventDefault(); return; }
      files.drag = { path: e.path, folder: e.folder };
      ev.dataTransfer.effectAllowed = "copyMove"; ev.dataTransfer.setData("text/plain", e.name);
    };
    row.ondragend = () => { files.drag = null; clearTreeDrop(); };
  }
  const target = dropFolderOf(e);
  if (!target) return;
  const external = (ev) => !files.drag && ev.dataTransfer?.types?.includes("Files");
  row.ondragover = (ev) => {
    const copy = ev.ctrlKey;
    if (!external(ev) && !canTreeDrop(target, copy)) return;
    ev.preventDefault(); ev.stopPropagation();
    ev.dataTransfer.dropEffect = external(ev) || copy ? "copy" : "move";
    clearTreeDrop();
    (e.folder ? row : row.parentElement?.previousElementSibling)?.classList.add("dropTarget");
  };
  row.ondrop = (ev) => {
    ev.preventDefault(); ev.stopPropagation(); clearTreeDrop();
    if (files.drag) { if (canTreeDrop(target, ev.ctrlKey)) post(fileMessage("fileMove", { path: files.drag.path, target, copy: ev.ctrlKey })); files.drag = null; return; }
    importDropped(ev.dataTransfer, target);
  };
}
function clearTreeDrop() { for (const r of document.querySelectorAll("#fileTree .dropTarget")) r.classList.remove("dropTarget"); }
// Ziehen im Baum soll weder die Eingabe markieren noch als Anhang landen
for (const type of ["dragenter", "dragover"]) $("#fileTree").addEventListener(type, (ev) => { ev.stopPropagation(); if (type === "dragover") { ev.preventDefault(); ev.dataTransfer.dropEffect = "none"; } });
$("#fileTree").addEventListener("dragleave", (ev) => { if (!ev.relatedTarget || !$("#fileTree").contains(ev.relatedTarget)) clearTreeDrop(); });
$("#fileTree").addEventListener("drop", (ev) => { ev.preventDefault(); ev.stopPropagation(); clearTreeDrop(); files.drag = null; });

/** Von außen gezogen: Windows schickt die Dateien selbst (C# bekommt die Pfade, auch Ordner), Linux den Inhalt (nur Dateien). */
function importDropped(dt, target) {
  const list = [...(dt?.files || [])];
  if (!list.length) return;
  if (IS_WINDOWS && window.chrome?.webview?.postMessageWithAdditionalObjects) {
    window.chrome.webview.postMessageWithAdditionalObjects(fileMessage("fileImport", { target }), list);
    return;
  }
  const items = [...(dt.items || [])];
  list.forEach((f, n) => {
    if (items[n]?.webkitGetAsEntry?.()?.isDirectory) { toast(T("files.import.noFolders"), 5000); return; }
    const r = new FileReader();
    r.onload = () => post(fileMessage("fileImport", { target, name: f.name, data: String(r.result).split(",")[1] || "" }));
    r.readAsDataURL(f);
  });
}

/** Umbenennen direkt in der Zeile; markiert ist der Name ohne Endung (wie im Explorer). */
function renameTreeEntry(e, row) {
  const name = row.querySelector(".name");
  const i = el("input", "treeRename"); i.value = e.name;
  name.replaceWith(i); i.focus();
  const dot = e.folder ? -1 : e.name.lastIndexOf(".");
  i.setSelectionRange(0, dot > 0 ? dot : e.name.length);
  let finished = false;
  const finish = (ok) => {
    if (finished) return; finished = true;
    const v = i.value.trim();
    if (ok && v && v !== e.name) post(fileMessage("fileRename", { path: e.path, name: v }));
    i.replaceWith(name);   // nach der Antwort lädt der Ordner neu
  };
  i.onclick = (k) => k.stopPropagation();
  i.onkeydown = (k) => { k.stopPropagation(); if (k.key === "Enter") finish(true); if (k.key === "Escape") finish(false); };
  i.onblur = () => finish(true);
}

/** Antwort auf Umbenennen, Duplizieren, Löschen: Ordner neu laden; offene Datei und aufgeklappte Ordner ziehen mit. */
function fileAction(m) {
  codeFileAction(m);
  if (!m.error && (m.action === "move" && m.newPath !== m.path || m.action === "rename")) {
    const moved = (p) => p === m.path ? m.newPath : p.startsWith(m.path + "/") ? m.newPath + p.slice(m.path.length) : p;
    files.expanded = new Set([...files.expanded].map(moved));
    const o = files.open;
    if (o?.source === "folder" && moved(o.path) !== o.path) {
      o.path = moved(o.path); o.name = o.path.split("/").pop();
      $("#viewerTitle").textContent = o.path; $("#viewerTitle").title = o.path;
    }
  }
  if (!m.error && m.action === "delete" && files.open?.source === "folder" && (files.open.path === m.path || files.open.path.startsWith(m.path + "/"))) {
    files.open.dirty = false; closeViewer();
  }
  if (!m.error && m.action === "duplicate") toast("Kopie angelegt: " + m.newPath.split("/").pop());
  if (m.action === "create" || m.action === "import" || m.action === "move") {
    for (const p of m.newPaths || []) files.fresh.add(p);
    if (m.newPaths?.length) files.scrollTo = m.newPaths[0];
    reloadFolder(m.target);
    if (m.action === "move" && folderOf(m.path) !== m.target) reloadFolder(folderOf(m.path));
    if (!m.error && m.action === "create" && !m.folder && m.newPath) openFolderFile(m.newPath);   // neue Datei gleich öffnen
    return;
  }
  reloadFolder(folderOf(m.path));
}
function reloadFolder(path) {
  if ($("#filePanel").hidden) return;
  if (!path) { loadFolder("", $("#fileTree")); return; }
  const children = document.querySelector(`#fileTree .treeRow[data-path="${CSS.escape(path)}"]`)?.nextElementSibling;
  if (children?.classList.contains("treeChildren")) loadFolder(path, children);
}

/** Aktion mit geöffneter Datei (Drucken, Screenshot): erst öffnen, dann – nach dem Zeichnen – ausführen. */
function withOpenFile(path, action) {
  if (files.open?.source === "folder" && files.open.path === path) { action(); return; }
  if (!leaveOpenFile()) return;
  files.after = { path, action };
  post(fileMessage("fileOpen", { path }));
}
function runAfterOpen(m) {
  const a = files.after; files.after = null;
  if (a && m.source === "folder" && a.path === m.path) setTimeout(a.action, 400);   // Bilder und Diagramme brauchen einen Moment
}

// ---------------- Drucken und Screenshot der Ansicht

/** Druckt, was die Ansicht zeigt: fertiges Dokument, Code (ganz, mit Farben und Zeilennummern), Bild, Tabelle, Änderung. */
async function printView() {
  const o = files.open, body = $("#viewerBody");
  if (!o || $("#fileViewer").hidden) return;
  if (body.querySelector("iframe")) { toast(T("files.printPdf"), 4000); return; }
  $("#printArea")?.remove();
  const area = el("div"); area.id = "printArea";
  area.append(el("div", "printTitle", $("#viewerTitle").textContent));
  if (o.editor && !o.rendered) area.append(renderCode(o.editor.text(), langFor(o.name)));
  else {
    const copy = (o.rendered ? o.view : body.firstElementChild)?.cloneNode(true);
    if (copy) { copy.removeAttribute("hidden"); copy.querySelectorAll(".codeHeader").forEach((x) => x.remove()); area.append(copy); }
  }
  document.body.append(area);
  await drawMermaid(area.querySelectorAll(".mermaid[data-src]"), false); // Diagramme hell drucken
  window.print();
}
// Gedruckt wird immer hell (Farben und Code-Farben); danach wieder wie eingestellt
addEventListener("beforeprint", () => {
  if (!$("#printArea")) return;
  printView.theme = document.documentElement.dataset.theme;
  document.documentElement.dataset.theme = "light"; setCodeTheme(false);
});
addEventListener("afterprint", () => {
  $("#printArea")?.remove();
  if (!printView.theme) return;
  const dark = printView.theme === "dark"; printView.theme = null;
  document.documentElement.dataset.theme = dark ? "dark" : "light"; setCodeTheme(dark);
});

/** Bild des sichtbaren Teils der Ansicht: in die Zwischenablage (copy) oder als PNG speichern (save). Nur Windows. */
function captureView(mode) {
  if ($("#fileViewer").hidden) return;
  // erst das Menü verschwinden lassen
  requestAnimationFrame(() => requestAnimationFrame(() => {
    const b = $("#viewerBody").getBoundingClientRect();
    post({ type: "capture", mode, x: b.left, y: b.top, width: b.width, height: b.height, viewWidth: innerWidth, name: files.open?.name || T("files.view.rendered") });
  }));
}

// ---------------- Markdown und AsciiDoc fertig dargestellt (wie auf GitHub); „Text“ bzw. „Bearbeiten“ zeigt den Quelltext

const DOC_TYPES = { md: "markdown", markdown: "markdown", mdown: "markdown", mkd: "markdown", adoc: "asciidoc", asciidoc: "asciidoc", asc: "asciidoc" };
const docKind = (name) => DOC_TYPES[name.includes(".") ? name.split(".").pop().toLowerCase() : ""];
const ASCIIDOC_ATTRIBUTES = {
  showtitle: true, "toc-title": "Inhalt", "note-caption": "Hinweis", "tip-caption": "Tipp", "important-caption": "Wichtig",
  "warning-caption": "Warnung", "caution-caption": "Achtung", "example-caption": "Beispiel", "figure-caption": "Abbildung",
  "table-caption": "Tabelle", "appendix-caption": "Anhang", "chapter-signifier": "Kapitel", "part-signifier": "Teil",
  "untitled-label": "Ohne Titel", "version-label": "Version", "last-update-label": "Zuletzt geändert",
};
let asciidoctorLoading = null;
/** Asciidoctor.js erst bei Bedarf laden (750 KB). */
function loadAsciidoctor() {
  asciidoctorLoading ??= new Promise((ok, fail) => {
    const s = document.createElement("script"); s.src = "lib/asciidoctor/asciidoctor.min.js";
    const restore = hideAmd();   // wie bei Mermaid (editor.js)
    s.onload = () => { restore(); try { ok(window.module$build$asciidoctor_browser.default()); } catch (e) { fail(e); } };
    s.onerror = () => { restore(); fail(new Error(T("files.asciidocMissing"))); };
    document.head.append(s);
  });
  return asciidoctorLoading;
}
let imageCounter = 0;
files.images = new Map();   // ID → <img>, das auf seine Daten von C# wartet

/** Dokument fertig darstellen. Relative Bilder und Links beziehen sich auf den Ordner der Datei (nur bei Dateien aus dem Ordner). */
async function documentView(target, text, kind, file) {
  await null;   // erst, wenn die Ansicht im Fenster steht (Mermaid misst die Schrift)
  let html;
  try {
    html = kind === "asciidoc"
      ? (await loadAsciidoctor()).convert(text, { safe: "secure", standalone: false, attributes: locale === "de-DE" ? ASCIIDOC_ATTRIBUTES : { showtitle: true } })
      : file.applyEdit ? markdownBlocks(text) : marked.parse(text, { breaks: false });   // wie GitHub: einzelne Zeilenumbrüche bleiben Fließtext
  } catch (e) { target.textContent = T("files.renderError", e.message); return; }
  holdRelativeImages = true;
  // SANITIZE_NAMED_PROPS: IDs bekommen „user-content-“ davor (wie bei GitHub) und stoßen nicht mit denen der Oberfläche zusammen
  try { target.innerHTML = DOMPurify.sanitize(html, { SANITIZE_NAMED_PROPS: true }); }
  finally { holdRelativeImages = false; }
  decorateCode(target, true);
  if (file.applyEdit && kind === "markdown") editableBlocks(target, text, file);
  files.images.clear();
  for (const img of target.querySelectorAll("img[data-src]")) {
    if (file.source !== "folder") { img.replaceWith(el("span", "muted small", `[${T("files.image", img.dataset.src)}]`)); continue; }
    const id = "img" + (++imageCounter);
    files.images.set(id, img);
    post(fileMessage("fileImage", { id, path: resolvePath(folderOf(file.path), img.dataset.src) }));
  }
  if (!target.dataset.links) {
    target.dataset.links = "1";
    target.addEventListener("click", (ev) => {
      const a = ev.target.closest("a"); if (!a) return;
      const href = a.getAttribute("href") || "";
      if (href.startsWith("#")) {
        // Sprung im Dokument (Inhaltsverzeichnis, Querverweise)
        ev.preventDefault();
        let id = href.slice(1); try { id = decodeURIComponent(id); } catch { }
        target.querySelector(`[id="${CSS.escape("user-content-" + id)}"], [id="${CSS.escape(id)}"]`)?.scrollIntoView({ block: "start" });
      } else if (!/^[a-z][a-z0-9+.-]*:/i.test(href)) {
        // relativer Link: Datei im Dateibereich öffnen
        ev.preventDefault();
        if (file.source === "folder" && !href.startsWith("//")) openFolderFile(resolvePath(folderOf(file.path), href));
      }
    });
  }
}

// ---------------- Bearbeiten in der fertigen Ansicht (Markdown): Haken anklicken, Doppelklick bearbeitet einen Block als Text.
// Jeder Block der obersten Ebene kennt seine Stelle im Quelltext (data-s/data-e); geändert wird nur genau dieser Ausschnitt.

/** Markdown blockweise darstellen; jeder Block in <div class="mdBlock" data-s data-e>. */
function markdownBlocks(text) {
  const options = { ...marked.defaults, breaks: false };   // lexer/parser ersetzen die Voreinstellungen, statt sie zu ergänzen
  const tokens = marked.lexer(text, options);
  let pos = 0, html = "";
  for (const t of tokens) {
    const start = t.raw ? text.indexOf(t.raw, pos) : -1;
    if (start >= 0) pos = start + t.raw.length;
    if (t.type === "space" || t.type === "def") continue;
    const one = [t]; one.links = tokens.links;
    const inner = marked.parser(one, options);
    html += start >= 0 ? `<div class="mdBlock" data-s="${start}" data-e="${start + t.raw.length}">${inner}</div>` : inner;
  }
  return html;
}

// Aufgaben-Marker in Listen: „- [ ]“, „* [x]“, „1. [X]“ – Reihenfolge wie die Haken in der Darstellung
const TASK_MARK = /^([ \t>]*(?:[-*+]|\d+[.)])[ \t]+)\[([ xX])\]/gm;

function editableBlocks(target, text, file) {
  for (const b of target.querySelectorAll(".mdBlock")) {
    const s = +b.dataset.s, e = +b.dataset.e, raw = text.slice(s, e);
    // Ausschnitt noch gleich? (sonst wurde inzwischen im Text geändert: neu darstellen)
    const stillSame = () => { if (file.editor.text().slice(s, e) === raw) return true; documentView(target, file.editor.text(), "markdown", file); return false; };
    const marks = [...raw.matchAll(TASK_MARK)];
    const boxes = b.querySelectorAll('input[type="checkbox"]');
    if (marks.length && marks.length === boxes.length) boxes.forEach((box, n) => {
      box.disabled = false; box.title = T("files.doc.toggleTask");
      box.onclick = (ev) => {
        ev.stopPropagation();
        if (!stillSame()) { ev.preventDefault(); return; }
        const at = s + marks[n].index + marks[n][1].length + 1;
        const t = file.editor.text();
        file.applyEdit(t.slice(0, at) + (t[at] === " " ? "x" : " ") + t.slice(at + 1));
      };
    });
    b.title = T("files.doc.editBlock");
    b.ondblclick = (ev) => {
      if (ev.target.closest("a, input, button, textarea, .mdBlockEdit") || target.querySelector(".mdBlockEdit") || !stillSame()) return;
      getSelection()?.removeAllRanges();
      editBlock(b, s, e, raw, file);
    };
  }
}

/** Block als Textfeld an Ort und Stelle; Strg+Enter/„Übernehmen“ ersetzt den Ausschnitt, Esc bricht ab. */
function editBlock(b, s, e, raw, file) {
  const tail = raw.match(/\n*$/)[0], body = raw.slice(0, raw.length - tail.length);
  const box = el("div", "mdBlockEdit");
  const ta = el("textarea"); ta.value = body; ta.spellcheck = false;
  const fit = () => { ta.style.height = "auto"; ta.style.height = ta.scrollHeight + 2 + "px"; };
  ta.oninput = fit;
  const bar = el("div", "bar"), cancel = el("button", "btn flat small", T("common.cancel")), ok = el("button", "btn accent small", T("files.doc.apply"));
  bar.append(el("span", "muted small", T("files.doc.editHint")), el("span", "spacer"), cancel, ok);
  box.append(ta, bar);
  b.hidden = true; b.after(box);
  const close = () => { box.remove(); b.hidden = false; };
  const apply = () => {
    const t = file.editor.text();
    if (t.slice(s, e) !== raw) { close(); toast(T("files.doc.changedMeanwhile"), 5000); return; }
    const v = ta.value.replace(/\r\n?/g, "\n").replace(/\n+$/, "");
    if (v === body) { close(); return; }
    box.remove();
    file.applyEdit(t.slice(0, s) + (v ? v + (tail || "\n") : "") + t.slice(e));
  };
  cancel.onclick = close; ok.onclick = apply;
  ta.onkeydown = (k) => {
    k.stopPropagation();
    if (k.key === "Escape") close();
    if (k.key === "Enter" && (k.ctrlKey || k.metaKey)) { k.preventDefault(); apply(); }
  };
  requestAnimationFrame(() => { fit(); ta.focus(); });
}

/** Relativen Pfad (aus einem Dokument) auflösen: „Ort/ordner“ + „../bild.png“ → „Ort/bild.png“; „/x“ = vom Ort aus. */
function resolvePath(base, rel) {
  rel = rel.split(/[?#]/)[0];
  try { rel = decodeURIComponent(rel); } catch { }
  const parts = (rel.startsWith("/") ? [base.split("/")[0]] : base.split("/")).filter(Boolean);
  for (const p of rel.split(/[\\/]/)) {
    if (!p || p === ".") continue;
    if (p === "..") { if (parts.length > 1) parts.pop(); } else parts.push(p);
  }
  return parts.join("/");
}

/** Bild für die Dokument-Ansicht ist da (oder nicht gefunden). */
function fileImage(m) {
  const img = files.images.get(m.id); files.images.delete(m.id);
  if (!img) return;
  if (m.data) img.src = m.data;
  else img.replaceWith(el("span", "muted small", `[${T("files.imageMissing", img.dataset.src)}]`));
}

/** Umschalter „Ansicht“/„Text“ (bzw. „Tabelle“/„Text“): view zeigt render(), Text ist der Editor; Bearbeiten geht im Text. */
function switchableView(open, view, render, label, actions) {
  const wrap = el("div", "codeEditor"); wrap.append(view, open.editor.root);
  const asView = el("button", "btn flat small", label), asText = el("button", "btn flat small", T("files.view.text"));
  const show = (rendered) => {
    if (rendered) render();
    view.hidden = !rendered; open.editor.root.hidden = rendered;
    asView.classList.toggle("on", rendered); asText.classList.toggle("on", !rendered);
    open.rendered = rendered;
  };
  asView.onclick = () => show(true);
  asText.onclick = () => show(false);
  open.view = view;
  open.showText = () => show(false);
  actions.unshift(asView, asText);
  show(true);
  return wrap;
}

// ---------------- Geöffnete Datei bzw. Änderung

/** Ungespeicherte Änderungen? Dann erst fragen. true = darf weiter. */
function leaveOpenFile() {
  if (!files.open?.dirty) return true;
  return confirm(T("files.unsaved", files.open.name));
}

function closeViewer() {
  if (!leaveOpenFile()) return false;
  files.open = null;
  $("#fileViewer").hidden = true; $("#filePanel").classList.remove("viewing"); $("#viewerBody").innerHTML = "";
  markOpenFile();
  return true;
}
$("#viewerClose").onclick = closeViewer;
function closeViewerForChatSwitch() { if (files.open && !files.open.dirty) closeViewer(); }

/** Ansicht füllen: Titel, Info, Knöpfe, Inhalt. */
function showViewer(title, info, content, actions = []) {
  // quiet: Neuladen nach einer Änderung der KI – ein ausgeblendeter Bereich bleibt zu
  if (!files.wanted && !files.quiet) setFilePanel(true);
  files.quiet = false;
  $("#viewerTitle").textContent = title; $("#viewerTitle").title = title;
  $("#viewerInfo").textContent = info || "";
  const a = $("#viewerActions"); a.innerHTML = ""; a.append(...actions);
  const b = $("#viewerBody"); b.innerHTML = ""; b.append(content);
  $("#fileViewer").hidden = false; $("#filePanel").classList.add("viewing");
}

function openFolderFile(path) {
  if (codeActive()) { codeOpen(path); return; }   // Code-Ansicht: Datei als Reiter im Editor
  if (files.open?.source === "folder" && files.open.path === path) return;
  if (!leaveOpenFile()) return;
  post({ type: "fileOpen", path, folders: state.chat.folders });
}

function openAttachment(a) {
  if (a.kind === "image") { const i = el("img"); i.src = a.url; lightboxList = [i]; lightboxIndex = 0; showLightbox(); return; }
  if (!leaveOpenFile()) return;
  post({ type: "attachmentOpen", url: a.url, name: a.name });
}

/** Datei aus dem Ordner oder Anhang: ansehen, bei Vollzugriff bearbeiten (Strg+S speichert). */
function showFile(m) {
  if (codeTakesFile(m)) return;   // Antwort für die Code-Ansicht (editor.js)
  const external = el("button", "btn flat small", "↗"); external.title = T("files.external");
  // Pfad aus files.open: nach Umbenennen im Baum ist er schon der neue
  external.onclick = () => post({ type: "fileExternal", path: files.open?.path ?? m.path, folders: state.chat.folders });
  if (m.text == null) {
    files.open = { source: m.source, path: m.path, name: m.name };
    const title = m.source === "attachment" ? m.name : m.path;
    let actions = [external];
    if (m.source === "pcImage") {
      // Bild vom PC: kein Standardprogramm (liegt ggf. auf einem anderen Rechner), dafür anhängen
      const attach = el("button", "btn flat small", T("files.attach")); attach.title = T("files.attach.title");
      attach.onclick = () => post({ type: "pcImageAction", action: "attach", path: m.path });
      actions = [attach];
    }
    showViewer(title, m.size + (m.preview?.modified ? " · " + m.preview.modified : ""), previewView(m.preview || { kind: "other" }), actions);
    if (m.source === "pcImage") {
      const im = $("#viewerBody img");
      if (im) { im.style.cursor = "zoom-in"; im.title = T("files.zoom"); im.onclick = () => openPcLightbox(m); }
      if (lightboxPc && !$("#lightbox").hidden) showPcLightbox(m);
    }
    markOpenFile();
    runAfterOpen(m);
    return;
  }
  const open = { source: m.source, path: m.path, name: m.name, writable: !!m.writable, dirty: false };
  const save = el("button", "btn accent small", T("common.save")); save.hidden = true; save.title = T("files.save.title");
  const edit = el("button", "btn flat small", T("common.edit")); edit.hidden = !open.writable;
  edit.title = T("files.edit.title");
  const findButton = el("button", "btn flat small", "🔍"); findButton.title = T("files.find.title");
  const doSave = (text) => { save.disabled = true; post({ type: "fileSave", path: open.path, text, folders: state.chat.folders }); };
  open.editor = createEditor(m.text, langFor(m.name), {
    readOnly: true, onSave: doSave,
    onDirty: (d) => { open.dirty = d; save.disabled = !d; $("#viewerInfo").textContent = m.size + (d ? " · " + T("files.changed") : ""); },
  });
  // Bearbeiten und Suchen gehen im Text (bei Dokumenten und Tabellen erst dorthin umschalten)
  // Abbrechen: Bearbeiten beenden, Ungespeichertes verwerfen (nach Rückfrage) – die Datei wird neu geladen
  const cancel = el("button", "btn flat small", T("common.cancel")); cancel.hidden = true; cancel.title = T("files.cancel.title");
  cancel.onclick = () => {
    if (open.dirty && !confirm(T("files.discard", open.name))) return;
    open.dirty = false; files.open = null; openFolderFile(open.path);
  };
  edit.onclick = () => { open.showText?.(); open.editor.setReadOnly(false); edit.hidden = true; save.hidden = false; cancel.hidden = false; save.disabled = true; open.editor.focus(); };
  save.onclick = () => doSave(open.editor.text());
  findButton.onclick = () => { open.showText?.(); open.editor.find(!open.editor.root.querySelector("textarea").readOnly); };
  files.open = open;
  const info = m.size + (m.source === "attachment" ? " · " + T("files.attachment") : open.writable ? "" : " · " + T("folders.access.read"));
  let content = open.editor.root;
  const actions = [findButton, edit, cancel, save, external];
  if (m.source === "folder") {
    // „</> Code“: dieselbe Datei im Monaco-Editor (Code-Ansicht), Entscheidung des Nutzers 19.12.2026
    const codeButton = el("button", "btn flat small", T("codeView.open")); codeButton.title = T("codeView.open.title");
    codeButton.onclick = () => { if (!leaveOpenFile()) return; open.dirty = false; closeViewer(); setCodeMode(true); codeOpen(open.path); };
    actions.splice(2, 0, codeButton);
  }
  // CSV/TSV: Tabelle oder Text; Markdown/AsciiDoc: fertige Ansicht oder Text
  const kind = docKind(m.name);
  if (kind) {
    const view = el("div", "docView content");
    if (kind === "markdown" && open.writable && open.source === "folder") {
      // Bearbeiten in der Ansicht: gleich speichern (Entscheidung des Nutzers 17.12.2026) – außer es gibt schon ungespeicherte
      // Änderungen im Text, dann nur übernehmen
      open.applyEdit = async (t) => {
        const wasDirty = open.dirty;
        open.editor.setText(t);
        if (!wasDirty) doSave(t);
        let sc = view; while (sc && sc.scrollHeight <= sc.clientHeight) sc = sc.parentElement;
        const top = sc?.scrollTop;
        await documentView(view, t, kind, open);
        if (sc) sc.scrollTop = top;
      };
    }
    content = switchableView(open, view, () => documentView(view, open.editor.text(), kind, open), T("files.view.rendered"), actions);
  } else if (/[.](csv|tsv)$/i.test(m.name)) {
    const table = el("div", "filePreview");
    content = switchableView(open, table, () => { table.innerHTML = ""; table.append(dataTable(parseCsv(open.editor.text()))); }, T("files.view.table"), actions);
  }
  showViewer(m.source === "attachment" ? m.name : m.path, info, content, actions);
  open.saveButton = save;
  markOpenFile();
  runAfterOpen(m);
}

function fileSaved(m) {
  if (codeFileSaved(m)) return;
  const o = files.open;
  if (!o || o.path !== m.path) { if (m.error) toast("Nicht gespeichert: " + m.error, 5000); return; }
  o.saveButton.disabled = !!m.error ? false : true;
  if (m.error) { toast("Nicht gespeichert: " + m.error, 5000); return; }
  o.editor.markClean(); toast("Gespeichert.");
}

/** Vorschau einer Datei, die kein Text ist: Bild, PDF (Windows), Tabelle (XLSX), Dokument (DOCX) oder Hinweis. */
function previewView(p) {
  const box = el("div", "filePreview");
  if (p.kind === "image") { const i = el("img"); i.src = p.data; i.alt = ""; box.append(i); }
  else if (p.kind === "video") {   // WEBM-Sticker: stumm in Endlosschleife
    const v = el("video"); v.muted = true; v.autoplay = true; v.loop = true; v.controls = true; v.src = p.data;
    v.style.maxWidth = "100%"; box.append(v);
  }
  else if (p.kind === "pdf") {
    const bytes = Uint8Array.from(atob(p.data), (c) => c.charCodeAt(0));
    const f = el("iframe"); f.src = URL.createObjectURL(new Blob([bytes], { type: "application/pdf" }));
    box.append(f);
  } else if (p.kind === "table") {
    const sheets = p.sheets || [];
    const tabs = el("div", "sheetTabs"), holder = el("div");
    const show = (i) => {
      holder.innerHTML = ""; holder.append(dataTable(sheets[i].rows));
      tabs.querySelectorAll("button").forEach((b, j) => b.classList.toggle("on", i === j));
    };
    sheets.forEach((s, i) => { const b = el("button", "btn flat small", s.name); b.onclick = () => show(i); tabs.append(b); });
    if (sheets.length > 1) box.append(tabs);
    box.append(holder);
    if (sheets.length) show(0); else holder.append(el("div", "info", T("files.noSheets")));
  } else if (p.kind === "document") box.append(el("div", "docText", p.text || T("files.noText")));
  else box.append(el("div", "info", T("files.noPreview")));
  if (p.note) box.append(el("div", "info", p.note));
  return box;
}

/** Tabelle aus Zeilen (Array von Arrays); Spaltenköpfe A, B, C …, Zeilennummern links. */
function dataTable(rows) {
  const t = el("table", "dataTable");
  const width = Math.max(0, ...rows.map((r) => r.length));
  const head = el("tr"); head.append(el("th", null, ""));
  for (let c = 0; c < width; c++) head.append(el("th", null, columnName(c)));
  t.append(head);
  rows.slice(0, 2000).forEach((r, i) => {
    const tr = el("tr"); tr.append(el("th", null, String(i + 1)));
    for (let c = 0; c < width; c++) { const td = el("td", null, r[c] ?? ""); td.title = r[c] ?? ""; tr.append(td); }
    t.append(tr);
  });
  return t;
}
function columnName(i) { let s = ""; for (i++; i > 0; i = Math.floor((i - 1) / 26)) s = String.fromCharCode(65 + (i - 1) % 26) + s; return s; }

/** CSV/TSV lesen: Trennzeichen aus der ersten Zeile (Semikolon, Komma, Tab), Anführungszeichen mit "" als Escape. */
function parseCsv(text) {
  const first = text.split(String.fromCharCode(10), 1)[0];
  const TAB = String.fromCharCode(9), NL = String.fromCharCode(10), CR = String.fromCharCode(13);
  const counts = [[";", first.split(";").length], [",", first.split(",").length], [TAB, first.split(TAB).length]];
  const sep = counts.sort((a, b) => b[1] - a[1])[0][0];
  const rows = []; let row = [], cell = "", quoted = false;
  for (let i = 0; i < text.length; i++) {
    const ch = text[i];
    if (quoted) {
      if (ch === '"') { if (text[i + 1] === '"') { cell += '"'; i++; } else quoted = false; }
      else cell += ch;
    } else if (ch === '"' && cell === "") quoted = true;
    else if (ch === sep) { row.push(cell); cell = ""; }
    else if (ch === NL) { row.push(cell); rows.push(row); row = []; cell = ""; if (rows.length >= 5000) break; }
    else if (ch !== CR) cell += ch;
  }
  if (cell !== "" || row.length) { row.push(cell); rows.push(row); }
  return rows;
}

/** Inhalt einer Datei-Aktion: Diff, Datei, Befehl oder Hinweis. compact = in der Rückfrage-Karte (gekürzt). */
function changeView(c, compact) {
  const box = el("div");
  const lang = c.kind === "command" ? ({ bash: "bash", cmd: "dos" }[c.shell] || "powershell") : langFor(c.path);
  const info = (html) => { const d = el("div", "changeInfo"); d.innerHTML = html; box.append(d); };
  if (c.kind === "copy" || c.kind === "zip" || c.kind === "unzip") info(`<b>${escapeHtml(c.path)}</b> → <b>${escapeHtml(c.target || "")}</b>${c.detail ? " (" + escapeHtml(c.detail) + ")" : ""}`);
  else if (c.kind === "download") info(`⬇ <b>${escapeHtml(c.after || "")}</b> · ${escapeHtml(c.detail || "")}<br><span class="muted small">${escapeHtml(c.path)}</span>`);
  else if (c.kind === "move") info(`<b>${escapeHtml(c.path)}</b> → <b>${escapeHtml(c.target || "")}</b>${c.detail ? " (" + escapeHtml(c.detail) + ")" : ""}`);
  else if (c.kind === "browser") info(`<b>${escapeHtml(c.path)}</b>${c.detail ? " · " + escapeHtml(c.detail) : ""}`);
  else if (c.kind === "command") info(`in <b>${escapeHtml(c.path)}</b> · ${{ bash: "bash", cmd: "cmd" }[c.shell] || "PowerShell"}`);
  else if (c.kind === "git") info(`Git · <b>${escapeHtml(c.path)}</b>${c.detail ? " · " + escapeHtml(c.detail) : ""}`);
  else if (c.detail) info(escapeHtml(c.detail));
  const limit = compact ? 400 : 0;
  if (c.kind === "write" && c.before != null && c.after != null) {
    const d = renderDiff(c.before, c.after, lang);
    const whole = renderCode(c.after, lang, limit); whole.hidden = true;
    const sw = el("div", "viewSwitch");
    const stat = el("span", "small diffStat"); stat.innerHTML = `<span class="plus">+${d.added}</span> <span class="minus">−${d.removed}</span>`;
    const bDiff = el("button", "btn flat small on", T("change.diff")), bWhole = el("button", "btn flat small", T("change.whole"));
    bDiff.onclick = () => { d.element.hidden = false; whole.hidden = true; bDiff.classList.add("on"); bWhole.classList.remove("on"); };
    bWhole.onclick = () => { d.element.hidden = true; whole.hidden = false; bWhole.classList.add("on"); bDiff.classList.remove("on"); };
    sw.append(bDiff, bWhole, stat);
    box.append(sw, d.element, whole);
  } else if ((c.kind === "create" || c.kind === "command") && c.after != null) box.append(renderCode(c.after, lang, limit));
  else if ((c.kind === "browser" || c.kind === "git" || c.kind === "unzip") && c.after != null) box.append(renderCode(c.after, "plaintext", limit));
  else if (c.kind === "delete" && c.before != null) {
    if (compact) { const det = el("details"); det.append(el("summary", null, T("change.showContent")), renderCode(c.before, lang, limit)); box.append(det); }
    else box.append(renderCode(c.before, lang));
  }
  return box;
}

/** Änderung (aus „Geändert“ oder „Größer anzeigen“) im Dateibereich zeigen. */
function openChange(c) {
  if (!leaveOpenFile()) return;
  files.open = { source: "change", path: c.id };
  const [icon, label] = changeKind(c.kind);
  const actions = [];
  if ((c.kind === "write" || c.kind === "create") && state.chat.folders.length) {
    const current = el("button", "btn flat small", T("change.openCurrent")); current.onclick = () => { files.open = null; openFolderFile(c.path); };
    actions.push(current);
  }
  if (revertible(c)) actions.push(revertButton(c));
  const content = changeView(c, false);
  content.classList.add("changeBody");
  showViewer(`${icon} ${c.path}`, label + (c.reverted ? " · " + T("change.reverted") : "")
    + (c.time ? " · " + new Date(c.time).toLocaleString(locale, { dateStyle: "short", timeStyle: "short" }) : ""), content, actions);
  markOpenFile();
}

// ---------------- Rückgängig eines Arbeitsschritts der KI (Entscheidung des Nutzers 19.12.2026): nur dieser Schritt,
// spätere Änderungen bleiben; erst Vorschau (C# schickt den heutigen Stand), dann ausführen.

const REVERTIBLE = new Set(["write", "create", "delete", "move", "folder"]);
const revertible = (c) => !c.reverted && REVERTIBLE.has(c.kind);

function revertButton(c, small) {
  const b = el("button", "btn flat small", small ? "↶" : T("change.revert")); b.title = T("change.revert.title");
  b.onclick = (ev) => { ev.stopPropagation(); post({ type: "changeRevert", id: c.id, folders: state.chat.folders }); };
  return b;
}

/** Vorschau im Dateibereich: was „Rückgängig machen“ tun würde, und ob es geht. */
function showRevertPreview(m) {
  const c = m.change;
  if (!leaveOpenFile()) return;
  files.open = { source: "change", path: c.id };
  const box = el("div", "changeBody"), lang = langFor(c.path);
  const note = (key, ...args) => box.append(el("div", "changeInfo", T(key, ...args)));
  let send = null;   // Zusatz für „Rückgängig machen“; null = geht nicht
  if (c.kind === "write") {
    if (!m.exists) note("change.revert.missing");
    else if (c.before == null || c.after == null || m.current == null) note("change.revert.noText");
    else {
      const r = revertStep(c.before, c.after, m.current);
      if (r.failed) note("change.revert.failedBlocks", r.failed, r.total);
      if (r.text === normalizeNewlines(m.current)) note("change.revert.nothing");
      else { note("change.revert.preview"); box.append(renderDiff(m.current, r.text, lang).element); send = { text: r.text }; }
    }
  } else if (c.kind === "create") {
    if (!m.exists) note("change.revert.missing");
    else {
      const same = m.current != null && c.after != null && normalizeNewlines(m.current) === normalizeNewlines(c.after);
      note(same ? "change.revert.create" : "change.revert.createChanged"); send = {};
    }
  } else if (c.kind === "delete") {
    if (c.before == null) note("change.revert.unsupported");
    else if (m.exists) note("change.revert.exists");
    else { note("change.revert.delete"); box.append(renderCode(c.before, lang)); send = {}; }
  } else if (c.kind === "move") {
    if (!m.targetExists || m.exists) note("change.revert.moveBlocked", c.target || "", c.path);
    else { note("change.revert.move", c.target, c.path); send = {}; }
  } else if (c.kind === "folder") {
    if (!m.exists) note("change.revert.missing"); else { note("change.revert.folder"); send = {}; }
  } else note("change.revert.unsupported");
  const back = el("button", "btn flat small", T("common.cancel"));
  back.onclick = () => post({ type: "changeGet", id: c.id });
  const actions = [back];
  if (send) {
    const go = el("button", "btn accent small", T("change.revert.apply")); go.title = T("change.revert.title");
    go.onclick = () => { go.disabled = true; post({ type: "changeRevert", id: c.id, apply: true, ...send, folders: state.chat.folders }); };
    actions.push(go);
  }
  showViewer("↶ " + c.path, T("change.revert.title"), box, actions);
  markOpenFile();
}

function showChangeList() {
  const z = $("#fileChanges"); z.innerHTML = "";
  const list = [...(state.chat.changes || [])].reverse();
  if (!list.length) { z.append(el("div", "muted small", T("change.none"))); return; }
  for (const c of list) {
    const [icon, label] = changeKind(c.kind);
    const row = el("div", "listRow"); row.title = label + ": " + c.path + (c.target ? " → " + c.target : "");
    row.append(el("span", "kind", icon), el("span", "name", c.path + (c.target ? " → " + c.target : "")),
               el("span", "time", new Date(c.time).toLocaleTimeString(locale, { hour: "2-digit", minute: "2-digit" })));
    if (c.reverted) { row.classList.add("reverted"); row.title += " · " + T("change.reverted"); }
    else if (revertible(c)) row.append(revertButton(c, true));
    row.onclick = () => {
      // Code-Ansicht: Vorher/Nachher im Reiter der Datei (Teil C)
      if (window.codeActive?.() && (c.kind === "write" || c.kind === "create") && !c.reverted) code.pendingChanges.set(c.id, "fresh");
      post({ type: "changeGet", id: c.id });
    };
    z.append(row);
  }
}

// ---------------- Bilder des PCs (Bilder-Ordner von ComfyUI über den Bild-MCP; klappt auch vom Notebook)

// selected: markierte Pfade (Mehrfachauswahl wie im Explorer: Strg = einzeln, Umschalt = Bereich ab anchor)
// queue/active/tries: Vorschaubilder höchstens 4 gleichzeitig anfragen, Fehlschläge bis zu zweimal wiederholen
const pcImages = { loaded: false, list: [], pending: new Map(), cache: new Map(), observer: null, counter: 0, selected: new Set(), anchor: null,
  queue: [], active: 0, tries: new Map() };

/** Neue Bilder auf dem PC: Liste beim nächsten Öffnen neu laden, offenen Reiter sofort. */
function pcImagesChanged() {
  pcImages.loaded = false;
  if (!$("#filePanel").hidden && $("#fileImages").classList.contains("active")) loadPcImages();
}

function loadPcImages() {
  pcImages.loaded = true;
  if (!pcImages.list.length) { const z = $("#fileImages"); z.innerHTML = ""; z.append(el("div", "muted small", T("common.loading"))); }
  post({ type: "pcImages" });
}

function dayLabel(d) {
  const today = new Date().toDateString(), yesterday = new Date(Date.now() - 864e5).toDateString();
  if (d.toDateString() === today) return T("chats.today");
  if (d.toDateString() === yesterday) return T("chats.yesterday");
  return d.toLocaleDateString(locale, { weekday: "short", day: "2-digit", month: "2-digit", year: "numeric" });
}

/** Raster der Vorschaubilder, neueste zuerst, je Tag eine Gruppe; Vorschaubilder erst laden, wenn sie sichtbar werden. */
function showPcImages(m) {
  const z = $("#fileImages"); z.innerHTML = "";
  pcImages.list = m.images || [];
  // Auswahl behalten, soweit die Bilder noch da sind
  const paths = new Set(pcImages.list.map((i) => i.path));
  for (const p of [...pcImages.selected]) if (!paths.has(p)) pcImages.selected.delete(p);
  if (!paths.has(pcImages.anchor)) pcImages.anchor = null;
  pcImages.observer?.disconnect();
  pcImages.queue = []; pcImages.tries.clear();
  if (m.error) { z.append(el("div", "muted small", m.error)); pcImages.loaded = false; return; }
  if (!pcImages.list.length) { z.append(el("div", "muted small", T("pcImages.none"))); return; }
  pcImages.observer = new IntersectionObserver((entries) => {
    for (const e of entries) if (e.isIntersecting) { pcImages.observer.unobserve(e.target); requestThumb(e.target); }
  }, { root: $("#fileLists"), rootMargin: "300px" });
  let grid = null, group = null;
  for (const image of pcImages.list) {
    const d = new Date(image.modified * 1000);
    const g = dayLabel(d);
    if (g !== group) { group = g; z.append(el("div", "group", g)); grid = el("div", "imageGrid"); z.append(grid); }
    const t = el("div", "thumb"); t.dataset.path = image.path;
    t.title = `${image.path}\n${d.toLocaleString(locale, { dateStyle: "short", timeStyle: "short" })} · ${formatSize(image.size)}`;
    t.onclick = (ev) => clickPcImage(ev, image);
    t.oncontextmenu = (ev) => {
      ev.preventDefault();
      // Rechtsklick außerhalb der Auswahl: nur dieses Bild markieren (wie im Explorer)
      if (!pcImages.selected.has(image.path)) selectPcImages([image.path], image.path);
      pcImageMenu(ev, image);
    };
    grid.append(t);
    if (pcImages.cache.has(image.path)) setThumb(t, pcImages.cache.get(image.path));
    else pcImages.observer.observe(t);
  }
  markOpenFile();
  markPcSelection();
}

/** Klick: allein markieren und öffnen; Strg: dazu/weg; Umschalt: Bereich ab dem letzten Klick (mit Strg: zur Auswahl dazu). */
function clickPcImage(ev, image) {
  const ctrl = ev.ctrlKey || ev.metaKey;
  if (ev.shiftKey && pcImages.anchor) {
    const order = pcImages.list.map((i) => i.path);
    const a = order.indexOf(pcImages.anchor), b = order.indexOf(image.path);
    const range = order.slice(Math.min(a, b), Math.max(a, b) + 1);
    selectPcImages(ctrl ? [...pcImages.selected, ...range] : range, pcImages.anchor);
    return;
  }
  if (ctrl) {
    const next = new Set(pcImages.selected);
    if (next.has(image.path)) next.delete(image.path); else next.add(image.path);
    selectPcImages([...next], image.path);
    return;
  }
  selectPcImages([image.path], image.path);
  openPcImage(image);
}

function selectPcImages(paths, anchor) {
  pcImages.selected = new Set(paths);
  pcImages.anchor = anchor;
  markPcSelection();
}
function markPcSelection() {
  for (const t of document.querySelectorAll("#fileImages .thumb")) t.classList.toggle("selected", pcImages.selected.has(t.dataset.path));
}

// Tastatur, wenn die Bilder den Fokus haben: Strg+A alle, Entf löschen, Esc Auswahl aufheben
$("#fileImages").tabIndex = -1;
$("#fileImages").addEventListener("keydown", (e) => {
  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "a") { e.preventDefault(); selectPcImages(pcImages.list.map((i) => i.path), pcImages.anchor); }
  else if (e.key === "Delete" && pcImages.selected.size) { e.preventDefault(); deletePcImages(selectedPcImages()); }
  else if (e.key === "Escape" && pcImages.selected.size) { e.preventDefault(); selectPcImages([], null); }
  else if (PC_ARROWS[e.key] && !e.ctrlKey && !e.altKey && !e.shiftKey) { e.preventDefault(); stepPcImage(...PC_ARROWS[e.key]); }
});
// ← → auch, wenn ein PC-Bild rechts offen ist und der Fokus nicht in einem Eingabefeld steht
const PC_ARROWS = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] };
addEventListener("keydown", (e) => {
  if (e.defaultPrevented || files.open?.source !== "pcImage" || !$("#lightbox").hidden) return;
  if (e.key !== "ArrowLeft" && e.key !== "ArrowRight") return;
  const t = document.activeElement;
  if (t?.closest("#fileImages") || t?.matches?.("input, textarea, select, [contenteditable]") || document.querySelector(".modal:not([hidden])")) return;
  e.preventDefault(); stepPcImage(PC_ARROWS[e.key][0], 0);
});

/** Nächstes PC-Bild markieren und rechts zeigen; dy = eine Zeile im Raster hoch/runter. */
function stepPcImage(dx, dy) {
  const list = pcImages.list; if (!list.length) return;
  const current = files.open?.source === "pcImage" ? files.open.path : pcImages.anchor;
  let i = list.findIndex((x) => x.path === current);
  let step = dx;
  if (dy) {
    const thumbs = [...document.querySelectorAll("#fileImages .thumb")];
    const top = thumbs[0]?.offsetTop;
    step = dy * Math.max(1, thumbs.filter((t) => t.offsetTop === top).length);
  }
  i = i < 0 ? 0 : Math.min(list.length - 1, Math.max(0, i + step));
  const image = list[i];
  selectPcImages([image.path], image.path);
  document.querySelector(`#fileImages .thumb[data-path="${CSS.escape(image.path)}"]`)?.scrollIntoView({ block: "nearest" });
  openPcImage(image);
}

const selectedPcImages = () => pcImages.list.filter((i) => pcImages.selected.has(i.path));

function deletePcImages(images) {
  if (!images.length) return;
  const question = images.length === 1 ? T("pcImages.delete.one", images[0].path.split("/").pop())
                                       : T("pcImages.delete.many", images.length);
  if (!confirm(question)) return;
  if (files.open?.source === "pcImage" && images.some((i) => i.path === files.open.path)) closeViewer();
  if (images.length === 1) post({ type: "pcImageAction", action: "delete", path: images[0].path });
  else post({ type: "pcImageAction", action: "delete", paths: images.map((i) => i.path) });
}

/** Vorschaubild anfragen – über eine Warteschlange: viele gleichzeitige Anfragen ließ der Bild-MCP teils scheitern („?“). */
function requestThumb(t) { pcImages.queue.push(t); pumpThumbs(); }
function pumpThumbs() {
  while (pcImages.active < 4 && pcImages.queue.length) {
    const t = pcImages.queue.shift();
    if (!t.isConnected) continue;   // Liste wurde inzwischen neu aufgebaut
    const id = "t" + (++pcImages.counter);
    pcImages.pending.set(id, t);
    pcImages.active++;
    post({ type: "pcThumb", id, path: t.dataset.path });
  }
}
function setThumb(t, data) { const i = el("img"); i.src = data; i.alt = ""; i.draggable = false; t.append(i); }
function pcThumb(m) {
  const t = pcImages.pending.get(m.id); pcImages.pending.delete(m.id);
  if (t) pcImages.active = Math.max(0, pcImages.active - 1);
  if (t?.isConnected) {
    if (m.data) { pcImages.cache.set(t.dataset.path, m.data); setThumb(t, m.data); }
    else {
      // Fehlgeschlagen: nach kurzer Pause noch zweimal versuchen, erst dann „?“
      const n = (pcImages.tries.get(t.dataset.path) || 0) + 1;
      pcImages.tries.set(t.dataset.path, n);
      if (n < 3) setTimeout(() => { if (t.isConnected) requestThumb(t); }, 1000 * n);
      else { t.append(el("span", "muted small", "?")); t.title += "\n" + T("pcImages.noThumb"); }
    }
  }
  pumpThumbs();
}

function openPcImage(image) {
  if (files.open?.source === "pcImage" && files.open.path === image.path) return;
  if (!leaveOpenFile()) return;
  post({ type: "pcImageOpen", path: image.path, modified: new Date(image.modified * 1000).toLocaleString(locale, { dateStyle: "short", timeStyle: "short" }) });
}

/** Kontextmenü für die markierten Bilder; Kopieren und Eingabebild gehen nur mit einem Bild. */
function pcImageMenu(ev, image) {
  const images = selectedPcImages(), many = images.length > 1;
  const action = (a) => many ? post({ type: "pcImageAction", action: a, paths: images.map((i) => i.path) })
                             : post({ type: "pcImageAction", action: a, path: image.path });
  showMenu(ev.clientX, ev.clientY, [
    [many ? T("gallery.attach", images.length) : T("files.menu.attach"), () => action("attach")],
    [T("pcImages.menu.input"), () => { showTab("imageView"); action("input"); }, many || !!state.imagesOff],
    [T("image.menu.copy"), () => action("copy"), many],
    [many ? T("gallery.save", images.length) : T("files.saveAs"), () => action("save")],
    [T("image.menu.prompt"), () => post({ type: "imageInfo", path: image.path }), many],
    [T("pcImages.menu.props"), () => post({ type: "imageProps", path: image.path }), many],
    null,
    [many ? T("pcImages.menu.deleteMany", images.length) : T("pcImages.menu.delete"), () => deletePcImages(many ? images : [image])],
  ]);
}

addEventListener("keydown", (e) => {
  // Strg+S im Dateibereich auch, wenn der Fokus nicht im Editor steht
  if (!e.defaultPrevented && (e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "s" && files.open?.editor && files.open.dirty) {
    e.preventDefault(); files.open.saveButton.click();
  }
});

// ------------------------------------------------------------------ Nachrichten von C#

/** Sprache von C# (beim Start als erste Nachricht und nach jeder Änderung): Texte übernehmen, festes HTML übersetzen,
 *  danach neu zeichnen, was schon angezeigt wird. */
function onLanguage(m) {
  const first = !state.language;
  state.language = { lang: m.lang, setting: m.setting };
  texts = m.texts || {};
  locale = m.lang === "en" ? "en-GB" : "de-DE";
  document.documentElement.lang = m.lang;
  const s = $("#settingsLanguage"); s.innerHTML = "";
  for (const c of m.choices || []) { const o = el("option", null, c.text); o.value = c.value; s.append(o); }
  s.value = m.setting;
  for (const e of document.querySelectorAll("[data-tip]")) delete e.dataset.tip;   // gemerkte Tooltips (setImagesOff) sind in der alten Sprache
  applyI18n();
  applyI18n(finalBox);   // „Fertiger Prompt“ (cards.js) hängt nicht immer im Dokument
  if (typeof termTabs === "function") { for (const t of term.list) if (t.kind === "ai") t.name = T("ui.terminal.ai"); termTabs(); }   // Terminal-Reiter
  buildCatalog();        // Kartennamen; der Katalog kann schon vor der Sprache geladen sein
  if (first) return;     // beim Start zeichnen die folgenden Nachrichten alles
  setImagesOff(state.imagesOff || null);
  applySidebarCollapsed();
  setBusy(state.busy);
  showHub(); showFolderButton();
  if (state.connection) $("#connectionText").textContent = connectionText(state.connection);
  showModels(state.models, state.lastModel); showStatus();
  renderSidebar();
  showLocations(); showSkills();
  if (state.central) showCentral(state.central);
  if (state.providers) showProviders(state.providers);
  if (state.settings) fillHelperModels(state.settings.helperModel || "");
  showGallery(state.gallery);
  // Bild-Felder neu beschriften (Eingaben bleiben); nicht, solange ein Eingabebild drin ist oder ein Bild entsteht
  if (!state.imageBusy && !Object.keys(state.imageInputs).length) {
    const values = {}; for (const f of $("#imageFields").querySelectorAll("[data-field]")) if (!f.classList.contains("dropZone")) values[f.dataset.field] = f.type === "checkbox" ? f.checked : f.value;
    showImageTools();
    for (const f of $("#imageFields").querySelectorAll("[data-field]")) if (f.dataset.field in values) { if (f.type === "checkbox") f.checked = values[f.dataset.field]; else f.value = values[f.dataset.field]; }
    if (typeof showFinal === "function") showFinal();
  }
  // offenen Chat neu laden: Werkzeug-Karten, Knöpfe und Hinweise in der neuen Sprache
  if (state.chatId && !state.busy) post({ type: "openChat", id: state.chatId });
}

bridge.listen((m) => {
  switch (m.type) {
    case "lang":   // Sprache der Oberfläche (beim Start und nach jeder Änderung, auch aus Manager oder Übersetzer)
      onLanguage(m);
      if (!$("#settingsView").hidden) { settingsMinWidth(); fitLayout(); }   // Reiter sind in anderer Sprache anders breit
      $("#guardPatterns").textContent = T(guardPatterns ? "settings.security.hidePatterns" : "settings.security.showPatterns");
      break;
    case "init": state.settings = m.settings; applyTheme();
      $("#toggleWeb").classList.toggle("on", m.settings.webTools);
      $("#toggleBrowser").classList.toggle("on", !!m.settings.browserTools);
      $("#toggleImages").classList.toggle("on", m.settings.imageTools);
      $("#toggleHelper").classList.toggle("on", m.settings.helper !== false);
      completeLabel(); break;
    case "localPorts":   // Ports des Managers auf diesem PC (für die ausgegrauten Felder)
      state.localPorts = { swap: m.swap, mcp: m.mcp, search: m.search };
      if ($("#settingsSwapPort").disabled) { $("#settingsSwapPort").value = m.swap; $("#settingsMcpPort").value = m.mcp; $("#settingsSearchPort").value = m.search; }
      break;
    case "appearance":   // auch, wenn ein anderes Local-AI-Programm das Aussehen ändert
      state.appearance = m; applyTheme(); if (state.preview) buildSwatches(); break;
    case "connection":
      state.models = m.models; state.tools = m.tools; state.lastModel = m.lastModel;
      state.settings.keySet = m.keySet;
      showModels(m.models, m.lastModel); showImageTools(); showConnection(m); showStatus(); break;
    case "status":
      state.running = m.ok ? m.running : [];
      if (!m.ok) {
        // nicht erreichbar: der Chat versucht es alle 3 s selbst erneut (C# verbindet neu, sobald der Server antwortet)
        $("#connection .dot").className = $("#railDot").className = "dot error";
        $("#connectionText").textContent = T("connection.retry", m.server || state.settings.server);
        state.connected = false;
        if (state.imagesOff !== NO_MANAGER) setImagesOff(NO_MANAGER);
      }
      // Ohne zuletzt benutztes Modell einmalig das gerade geladene wählen (spart einen Modellwechsel)
      if (!state.modelPreselected && state.models.length) {
        state.modelPreselected = true;
        const loaded = state.running.find((x) => x.state === "ready" && state.models.some((mm) => mm.id === x.id));
        if (!state.lastModel && loaded) $("#modelSelect").value = loaded.id;
      }
      showStatus(); break;
    case "providers": showProviders(m.list); break;
    case "central": showCentral(m); break;
    case "skills": state.skills = m.list; state.skillsFolders = m.folders; showSkills(); break;
    case "locations":
      state.locations = m.list; showLocations();
      if (pendingChatFolder) { const l = state.locations.find((x) => samePath(x.path, pendingChatFolder)); pendingChatFolder = null; if (l) grantChatFolder(l.id); }
      break;
    case "filePicked":   // purpose: sshKey
      if (m.purpose === "sshKey") $("#gitAccKey").value = m.path;
      break;
    case "folderPicked":   // purpose: Freigabe (Standard), allgemeine Skills, Projekt- bzw. Bereichsformular, Chat-Ordner
      if (m.purpose === "sharedSkills") $("#settingsSharedSkillsFolder").value = m.path;
      else if (m.purpose === "project") { $("#projectPath").value = m.path; showProjectGit(); }
      else if (m.purpose === "areaForm") { $("#areaPath").value = m.path; showAreaStatus(); }
      else if (m.purpose === "chatFolder") addChatFolder(m.path);
      else { $("#locationPath").value = m.path; if (!$("#locationName").value.trim()) $("#locationName").value = m.path.split(/[\\/]/).filter(Boolean).pop() || ""; }
      break;
    case "projects":
      state.projects = m.list; state.vscode = !!m.vscode; renderSidebar();
      if (projectEdit?.id && !$("#projectView").hidden) fillProjectDialog();
      break;
    case "projectSaved":
      // neues bzw. bearbeitetes Projekt: Formular zu, Liste zeigt das Projekt
      if (!$("#projectView").hidden) { projectEdit = null; goNav({ kind: "project", id: m.id }); showTab("chatView"); }
      break;
    case "areaSaved": if (!$("#areaView").hidden) { areaEdit = null; showTab("chatView"); goNav({ kind: "area", id: m.id }); } break;
    case "folderInfo": { const f = folderInfoFor[m.path]; delete folderInfoFor[m.path]; if (f) f(m); break; }
    case "confirm": showConfirm(m); break;
    case "folder": showFolder(m); break;
    case "file": showFile(m); break;
    case "fileSaved": fileSaved(m); break;
    case "codeSavedAs": codeSavedAs(m); break;
    case "codeCompletion": completeAnswer(m); break;
    case "change": if (!codeTakesChange(m.change)) openChange(m.change); break;
    case "fileChanged":
      state.chat.changes.push(m.change);
      if (!$("#filePanel").hidden) { showChangeList(); foldersChanged(); }
      // offene Datei hat die KI geändert: neu laden, wenn nichts Ungespeichertes drin ist
      if (files.open?.source === "folder" && files.open.path === m.change.path && !files.open.dirty) { files.open = null; files.quiet = true; openFolderFile(m.change.path); }
      codeFileChanged(m.change.path, m.change);
      break;
    case "changeRevertPreview": showRevertPreview(m); break;
    case "changeReverted": {
      const s = state.chat.changes.find((x) => x.id === m.change.id);
      if (s) s.reverted = true;
      if (!$("#filePanel").hidden) { showChangeList(); foldersChanged(); }
      if (files.open?.source === "change" && files.open.path === m.change.id) { files.open = null; post({ type: "changeGet", id: m.change.id }); }
      else if (files.open?.source === "folder" && files.open.path === m.change.path && !files.open.dirty) { files.open = null; openFolderFile(m.change.path); }
      codeFileChanged(m.change.path);
      break;
    }
    case "chatProject":
      if (m.id === state.chatId) {
        state.chat.projectId = m.projectId || null; state.chat.hub = m.hub; state.chat.hubLocked = !!m.locked; showHub(); refreshFilePanel();
        followChat(true);
      }
      break;
    case "toast": toast(m.text, m.error ? 6000 : 2600); break;
    case "sshPassphrase": askSshPassphrase(m); break;
    case "gitRepos": gitRepos(m); break;
    case "gitState": gitState(m); break;
    case "gitBusy": git.busy = m.busy; renderGit(); break;
    case "gitCommitted": git.message = ""; break;
    case "gitFileDiff": if (!codeGitFile(m.change)) openChange(m.change); break;
    case "gitCommitFiles": codeCommitFiles(m); break;
    case "gitShow": showGitCommit(m); break;
    case "gitAccounts": gitAccounts(m); break;
    case "guardRules": state.guard = { builtIn: m.builtIn, custom: m.custom }; if ($("#settingsView").hidden) resetGuard(); break;
    case "guardCheck": showGuardCheck(m); break;
    case "engineWarning": showEngineWarning(m); break;
    case "browserCleared": toast(m.ok ? T("browser.cleared") : T("browser.clearFailed")); break;
    case "confirmDone": document.querySelector(`.confirmCard[data-id="${CSS.escape(m.id)}"]`)?.remove(); confirmAnswers.delete(m.id); codeConfirmClosed(m.id); break;
    case "ask": showAsk(m); break;
    case "attachmentsDeleted":   // Anhänge dieses Chats gelöscht: Bilder und Datei-Chips durch „gelöscht“ ersetzen
      if (m.id === state.chatId) {
        for (const e of document.querySelectorAll("#messages .attachmentList img, #messages .attachmentList .fileChip:not(.deleted)"))
          e.replaceWith(deletedChip(e.dataset.name || e.alt || T("files.attachment")));
        refreshFilePanel();   // Ordner „Anhänge“ ist danach weg
      }
      break;
    case "askDone": document.querySelector(`.askCard[data-id="${CSS.escape(m.id)}"]`)?.remove(); break;
    case "providerModels": providerModels(m); break;
    case "chats": showChatList(m.list); break;
    case "chat":
      showChat(m);
      codeChatShown();
      // Knopf „AGENTS.md einrichten/anpassen“: Bitte in den neuen, leeren Chat schreiben und senden
      if (state.pendingSend && !m.messages.length) { input.value = state.pendingSend; state.pendingSend = null; resizeInput(); submit(); }
      break;
    case "user": state.chatId = m.id; showUser(m.message); scrollDown(true); break;
    case "responseStart": responseStart(); liveStart(); break;
    case "stream": stream(m.kind, m.t); liveToken(); break;
    case "promptProgress": promptProgress(m); break;
    case "context": showContext(m); break;
    case "compacting": compacting(m.on); break;
    case "compactProgress": compactProgress(m); break;
    case "responseEnd": responseEnd(m.message); liveDone(); break;
    case "toolStart": liveTool(m.name); break;   // Karte entsteht mit responseEnd (enthält die Aufrufe)
    case "toolProgress": {
      // Balken unter der (zugeklappten) Karte, wie im Manager
      const card = document.querySelector(`details.tool[data-id="${CSS.escape(m.id)}"]`);
      if (card) {
        let f = document.querySelector(`.toolProgress[data-id="${CSS.escape(m.id)}"]`);
        if (!f) { f = el("div", "toolProgress"); f.dataset.id = m.id; card.after(f); }
        const u = atBottom(); fillProgress(f, m); if (u) scrollDown(true);
      }
      break;
    }
    case "toolEnd":
      document.querySelector(`.toolProgress[data-id="${CSS.escape(m.message.toolCallId || "")}"]`)?.remove();
      showToolResult(m.message); scrollDown();
      // erzeugte Datei: Karte kommt ans Ende der Runde, der Dateibereich zeigt sie sofort
      if (m.message.files?.length) { collectFiles(m.message.files); revealFiles(m.message.files.map((f) => f.path), false, true); }
      if (m.message.images?.length) pcImagesChanged();   // neues Bild liegt auch im Bilder-Ordner von ComfyUI
      break;
    case "done":
      // Gestoppt mitten in der Antwort: kein responseEnd → Cursor weg; leere Antwort ganz entfernen, sonst als abgebrochen kennzeichnen
      if (current) {
        const a = current;
        if (!a.text.trim() && !a.thinkText.trim()) a.root.remove();
        else {
          a.content.classList.remove("cursor");
          if (a.text) markdown(a.content, a.text, true);
          if (a.thoughts) { a.thoughts.classList.remove("thinking"); a.thoughts.querySelector("summary").textContent = T("chat.thoughts"); }
          // nicht im Verlauf gespeichert: „Löschen“ entfernt sie nur aus der Anzeige (ohne Rückfrage, es geht nichts verloren)
          const footer = el("div", "footer"), del = el("button", "deleteButton", T("chat.delete"));
          del.title = T("chat.delete.title");
          del.onclick = () => a.root.remove();
          footer.append(el("span", null, T("chat.stopped")), del);
          a.root.append(footer);
        }
      }
      current = null;
      { const u = atBottom(); flushFiles(); if (u) scrollDown(true); }
      setBusy(false);
      document.querySelectorAll(".toolProgress").forEach((x) => x.remove());
      liveDone();
      break;
    case "notice": toast(m.text); break;
    case "error": toast(T("common.error", m.text), 5000); break;
    case "attachment":
      if ((m.target === "image" || !$("#imageView").hidden) && !m.ref) {
        const blob = new Blob([Uint8Array.from(atob(m.data), (c) => c.charCodeAt(0))], { type: m.mime });
        setImageInput(activeDropField(), new File([blob], m.name, { type: m.mime }));
      } else {
        // große Datei aus dem Dateibaum: nur die Kennung, C# liest sie beim Senden selbst
        if (m.ref) {
          state.attachments.push({ name: m.name, mime: m.mime, ref: m.ref, preview: null, video: !!videoType({ name: m.name, type: m.mime }) });
          showAttachments(); toast(T("attach.done", m.name)); break;
        }
        // wie eine abgelegte Datei (Bilder in seltenen Formaten werden zu PNG, Größe wird geprüft)
        addAttachments([new File([Uint8Array.from(atob(m.data), (c) => c.charCodeAt(0))], m.name, { type: m.mime })]);
        if (!m.mime.startsWith("image/")) toast(T("attach.done", m.name));
      }
      break;
    case "fileAction": fileAction(m); break;
    case "pcImages": showPcImages(m); break;
    case "pcThumb": pcThumb(m); break;
    case "fileImage": fileImage(m); break;
    case "pasteText": if (!termPasted(m.text)) pasteText(m.text, m.image); break;
    // Terminal unten (terminal.js)
    case "termShells": termShellsArrived(m.shells); break;
    case "termOpened": termOpened(m); break;
    case "termOutput": termOutput(m); break;
    case "termExit": termExit(m); break;
    case "termAi": termAi(m); break;
    case "imageProgress": fillProgress($("#imageStatus"), m); break;
    case "imageResult":
      state.imageBusy = false; $("#imageRun").textContent = T("ui.image.run");
      $("#imageStatus").textContent = m.error ? T("image.failed") : T("image.done", m.images.length) + (imageInfo(m.text) ? "  ·  " + imageInfo(m.text) : "");
      $("#imageDetails").hidden = false; $("#imageDetails pre").textContent = m.text; if (m.error) $("#imageDetails").open = true;
      break;
    case "gallery": state.gallery = m.list; showGallery(m.list); pcImagesChanged(); break;   // auch nach Bildern aus dem Reiter „Bilder“
    case "imageInfo": showImageInfo(m); break;
    case "imageProps": showImageProps(m); break;
    case "cardArt": cardArt(m); break;
    case "cardCharacters": cardCharacters(m); break;
    case "cardLocal": cardLocal(m); break;
    case "cardExtras": cardExtras(m); break;
    case "cardImage": cardImage(m); break;
  }
});

// Diagnose langsamer Start (08.12.2026): wie lange die Seite selbst gebraucht hat – landet nur bei langsamem Start in chat.log
function startTiming() {
  try {
    const n = performance.getEntriesByType("navigation")[0];
    const ms = (v) => Math.round(v) + " ms";
    const slow = performance.getEntriesByType("resource").sort((a, b) => b.duration - a.duration).slice(0, 4)
      .map((x) => x.name.split("/").pop() + " " + ms(x.duration));
    return "Seite: Anfrage " + ms(n.requestStart) + ", HTML da " + ms(n.responseEnd) + ", DOM " + ms(n.domInteractive)
      + ", bereit " + ms(performance.now()) + "; langsamste Dateien: " + slow.join(", ");
  } catch { return ""; }
}
post({ type: "ready", timing: startTiming() });
input.focus();
