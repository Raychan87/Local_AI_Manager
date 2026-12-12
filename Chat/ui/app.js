"use strict";
// Local AI Chat – Oberfläche. Netzwerk/Dateien macht C# (Windows: WebView2, Linux: Avalonia WebView), hier nur Anzeige und Bedienung.
// Namen, die vom Bild-MCP kommen (Parameter image, recipe, style …, Werkzeuge list_recipes …), sind englisch;
// angezeigt werden sie deutsch (TOOL_LABELS, AREA_LABELS, FIELD_LABELS). Die Textfelder seiner Antwort („Rezept:“ …) sind deutsch.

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

// Fehler der Oberfläche an C# melden (landen in chat.log). Nur Fehlertext und Stelle – nie Inhalte des Chats.
const reportError = (text, where) => { try { post({ type: "clientError", text: String(text).slice(0, 500), where: String(where || "").slice(0, 300) }); } catch { } };
window.addEventListener("error", (e) => reportError(e.message || "Fehler", (e.filename || "").split("/").pop() + ":" + e.lineno + ":" + e.colno));
window.addEventListener("unhandledrejection", (e) => {
  const r = e.reason;
  reportError(r && r.message ? r.message : r, r && r.stack ? r.stack.split("\n").slice(0, 3).map((s) => s.trim().replace(/[^\s(]*\//g, "")).join(" | ") : "Promise");   // Pfade → nur Dateiname
});

const state = {
  models: [], tools: [], chatId: null, busy: false, attachments: [], settings: {},
  running: [], gallery: [], imageInputs: {}, imageBusy: false, providers: [],
  locations: [], projects: [], skills: [], central: null,
  // Einstellungen des offenen Chats; hub: Bereich (work, private, anonymous), hubLocked: im Projekt oder Work/Privat nach der 1. Nachricht fest
  chat: { projectId: null, hub: "anonymous", hubLocked: false, folders: [], mode: "askChanges", commands: false, changes: [] },
  dragChat: null,                             // gerade gezogener Chat (Drag & Drop in Projekte)
};
/** Dateibereich: gewünscht offen, aufgeklappte Ordner, geöffnete Datei {source, path, editor, dirty, writable}. */
// fresh: von der KI erzeugte Dateien (im Baum markiert), scrollTo: einmal dorthin rollen
const files = { wanted: false, expanded: new Set(), open: null, pending: new Map(), fresh: new Set(), scrollTo: null };

// ------------------------------------------------------------------ Markdown

marked.setOptions({ gfm: true, breaks: true });
let mermaidLoading = null;
/** Mermaid erst laden, wenn ein Diagramm im Chat steht (5,7 MB – bremste sonst jeden Start). */
function loadMermaid() {
  mermaidLoading ??= new Promise((ok, fail) => {
    const s = document.createElement("script"); s.src = "lib/mermaid/mermaid.min.js";
    s.onload = () => ok(mermaid);
    s.onerror = () => fail(new Error("Mermaid nicht gefunden"));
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
  const fail = (x, e) => { x.className = "mermaidError"; x.innerHTML = "<pre></pre>"; x.firstChild.textContent = "Diagramm-Fehler: " + (e?.message || e); };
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
    const k = el("button", null, "Kopieren");
    k.onclick = () => { post({ type: "copyText", text: code.textContent }); k.textContent = "Kopiert"; setTimeout(() => k.textContent = "Kopieren", 1200); };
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
const number = (x, n = 1) => x == null ? null : x.toLocaleString("de-DE", { maximumFractionDigits: n, minimumFractionDigits: n });

function statsText(s) {
  if (!s) return "";
  const t = [];
  if (s.model) t.push(s.model);
  if (s.tokPerSec != null) t.push(number(s.tokPerSec) + " Token/s");
  if (s.promptTokPerSec != null) t.push("Prompt " + number(s.promptTokPerSec, 0) + " Token/s");
  if (s.tokensOut != null) t.push(s.tokensOut + " Token");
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
  const c = el("span", "fileChip deleted", "🗑 " + name + " – gelöscht");
  c.title = "Auf deinen Wunsch gelöscht – der Inhalt ist nicht mehr gespeichert";
  return c;
}

function showUser(n) {
  $("#welcome")?.remove();
  const w = el("div", "message user");
  const images = (n.attachments || []).filter((a) => a.kind === "image" && !a.deleted);
  const files = (n.attachments || []).filter((a) => a.kind !== "image" || a.deleted);
  if (images.length || files.length) {
    const l = el("div", "attachmentList");
    for (const a of images) { const i = el("img"); i.src = a.url; i.alt = a.name; i.dataset.name = a.name; setupImage(i, null); l.append(i); }
    for (const a of files) {
      if (a.deleted) { l.append(deletedChip(a.name)); continue; }
      const chip = el("span", "fileChip" + (a.url ? " open" : ""), "📄 " + a.name);
      chip.dataset.name = a.name;
      if (a.url) { chip.title = "Anhang ansehen"; chip.onclick = () => openAttachment(a); }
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
  const b = el("button", "deleteButton", "🗑 Löschen");
  b.title = "Diese Nachricht aus dem Verlauf löschen";
  b.onclick = () => {
    if (state.busy) return;
    if (b.classList.contains("confirm")) { post({ type: "deleteMessage", index }); return; }
    b.classList.add("confirm"); b.textContent = "Wirklich löschen?";
    clearTimeout(b.timer); b.timer = setTimeout(() => { b.classList.remove("confirm"); b.textContent = "🗑 Löschen"; }, 3000);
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
  const b = el("button", "editButton", "✎ Bearbeiten");
  b.title = "Nachricht ändern und neu senden – alles danach wird ersetzt";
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
  const cancel = el("button", "btn flat", "Abbrechen"), go = el("button", "btn accent", "Neu senden");
  buttons.append(el("span", "spacer"), cancel, go);
  box.append(ta, el("div", "muted small", "Antworten nach dieser Nachricht werden ersetzt. Enter = senden, Umschalt+Enter = neue Zeile, Esc = abbrechen."), buttons);
  const actions = w.querySelector(".userActions");
  if (bubble) bubble.hidden = true;
  if (actions) actions.hidden = true;
  w.querySelector(".editButton")?.remove();
  w.append(box);
  const close = () => { box.remove(); if (bubble) bubble.hidden = false; if (actions) actions.hidden = false; editButton(); };
  const submit = () => {
    const t = ta.value.trim();
    if (!t && w.dataset.attachments === "0") { toast("Die Nachricht ist leer."); return; }
    if (!state.models.some((m) => m.id === $("#modelSelect").value)) { toast("Kein Modell verfügbar – Verbindung prüfen."); return; }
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
  const s = el("summary", null, thinking ? "denkt …" : `Gedanken${seconds ? ` (${number(seconds, 0)} s)` : ""}`);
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
    const k = el("button", null, "Kopieren"); k.onclick = () => { post({ type: "copyText", text: n.text }); toast("Kopiert."); };
    footer.append(k);
  }
  if (n.index != null) { w.dataset.index = n.index; footer.append(deleteButton(n.index)); }
  if (footer.children.length) w.append(footer);
  // Rundengrenze erreicht: die KI hat ohne Werkzeuge zusammengefasst; „Weiterarbeiten“ nur bei der letzten Antwort (regenerateButton)
  if (n.limit) {
    const note = el("div", "limitNote");
    note.append(el("span", null, "⏸ Werkzeug-Grenze erreicht – die KI hat zusammengefasst, was sie bisher hat."));
    const b = el("button", "btn small accent continueButton", "▶ Weiterarbeiten"); b.hidden = true;
    b.onclick = () => { if (state.busy) return; input.value = "Mach weiter, wo du aufgehört hast."; resizeInput(); submit(); };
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
  if (!ask) k.append(el("div", "muted small", "Argumente"), el("pre", null, formatJson(a.arguments)));
  d.append(s, k);
  return d;
}

// Anzeigenamen der Werkzeuge und Bereiche des Bild-MCP (unbekannte: Name mit Leerzeichen statt _)
const TOOL_LABELS = { web_search: "🔎 Websuche", web_read: "🌐 Seite lesen",
  browser_open: "🖥 Browser: öffnen", browser_read: "🖥 Browser: lesen", browser_click: "🖥 Browser: klicken", browser_type: "🖥 Browser: eingeben",
  browser_scroll: "🖥 Browser: blättern", browser_back: "🖥 Browser: zurück", browser_screenshot: "🖥 Browser: Bildschirmfoto",
  files_list: "📁 Ordner ansehen", files_read: "📄 Datei lesen", files_search: "🔎 Dateien suchen", files_write: "✏️ Datei schreiben",
  files_create_document: "📄 Dokument erzeugen",
  files_replace: "✏️ Datei ändern", files_create_folder: "📁 Ordner anlegen", files_move: "↔️ Umbenennen/Verschieben", files_delete: "🗑 Löschen",
  run_command: "⌨️ Befehl", memory_save: "🧠 Gemerkt", memory_update: "🧠 Gedächtnis geändert", memory_delete: "🧠 Vergessen",
  delegate_task: "🧭 Helfer", wait_for_agents: "📬 Bericht vom Helfer", ask_user: "❓ Rückfrage", files_view: "👁 Ansehen", attachments_delete: "🗑 Anhänge löschen",
  skill_load: "🧩 Skill laden", skill_read_file: "🧩 Skill-Datei lesen", paint_by_numbers_from_image: "🖼 Malen nach Zahlen aus Bild",
  list_characters: "🖼 Figuren-Liste", list_recipes: "🖼 Rezepte-Liste" };
const AREA_LABELS = { anime: "Anime", scene: "Szene", background: "Hintergrund", manga: "Manga", sticker: "Sticker", photo: "Foto",
  gui_text: "GUI-Text", edit: "Bearbeiten", paint_by_numbers: "Malen nach Zahlen", nsfw: "NSFW" };
function toolLabel(n) {
  if (TOOL_LABELS[n]) return TOOL_LABELS[n];
  // animierte Werkzeuge (animation_sticker …) heißen „Animation: …“
  const anim = n.match(/^animation_(.+)$/)?.[1];
  if (anim) return "🎞 Animation: " + (AREA_LABELS[anim] || anim.replace(/_/g, " "));
  const area = n.match(/^image_(.+)$/)?.[1];
  return "🖼 " + (area ? "Bild: " + (AREA_LABELS[area] || area.replace(/_/g, " ")) : n.replace(/_/g, " "));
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
  const recipe = field("Rezept"); if (recipe) parts.push("Rezept: " + recipe);
  const model = field("Modell"); if (model) parts.push("Modell: " + model.split(",").map((m) => stripExtension(m.trim())).join(", "));
  const loras = field("LoRAs"); if (loras && loras !== "keine") parts.push("LoRA: " + loras.split(/,\s*(?![^()]*\))/).map((l) => stripExtension(l.trim())).join(", "));
  const style = field("Stil"); if (style && style !== "ohne") parts.push("Stil: " + style);
  const character = field("Figur"); if (character && character !== "keine") parts.push("Figur: " + character.split(/ per LoRA| OHNE LoRA|;/)[0]);
  const seed = field("Seed"); if (seed) parts.push("Seed: " + seed);
  return parts.length ? parts.join("  ·  ") : null;
}

function showToolResult(n) {
  const card = document.querySelector(`details.tool[data-id="${CSS.escape(n.toolCallId || "")}"]`);
  if (!card) return;
  card.querySelector(".spinner")?.remove();
  if (n.error) card.classList.add("error");
  const k = card.querySelector(".toolBody");
  k.append(el("div", "muted small", "Ergebnis"), el("pre", null, n.text));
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
    const info = el("div", "info"); info.title = f.path + " – im Dateibereich öffnen";
    info.append(el("span", "name", fileIcon(f.name) + " " + f.name), el("span", "where", folderOf(f.path) + " · " + formatSize(f.size)));
    info.onclick = () => revealFiles([f.path], true);
    const open = el("button", "btn small", "Öffnen"); open.title = "Im Dateibereich ansehen";
    open.onclick = () => revealFiles([f.path], true);
    const save = el("button", "btn small accent", "💾 Speichern unter …");
    save.onclick = () => post(fileMessage("fileSaveAs", { path: f.path }));
    const reveal = el("button", "btn flat small", "📁"); reveal.title = "Im Ordner zeigen (Explorer)";
    reveal.onclick = () => post(fileMessage("fileReveal", { path: f.path }));
    card.append(info, open, save, reveal);
    box.append(card);
  }
  return box;
}

/** Dateien im Dateibereich zeigen: Bereich auf, Reiter „Ordner“, Ordner aufklappen, Dateien markieren; open = die erste öffnen. */
function revealFiles(paths, open = false) {
  if (!paths.length) return;
  for (const path of paths) {
    files.fresh.add(path);
    const parts = path.split("/");
    for (let i = 1; i < parts.length; i++) files.expanded.add(parts.slice(0, i).join("/"));
  }
  files.scrollTo = paths[paths.length - 1];
  showFilePage("fileTree");
  if (!files.wanted || $("#filePanel").hidden) setFilePanel(true);   // lädt den Baum neu
  else loadFolder("", $("#fileTree"));
  if (open) openFolderFile(paths[0]);
}

function showChat(c) {
  if (state.chatId !== c.id) closeViewerForChatSwitch();
  state.chatId = c.id;
  const v = $("#messages"); v.innerHTML = "";
  if (!c.messages.length) {
    v.innerHTML = `<div id="welcome"><h1>Local AI Chat</h1><p class="muted">Frag etwas, häng Dateien oder Bilder an (📎, Ziehen oder Strg+V) – das Modell kann im Web suchen und Bilder erzeugen.</p></div>`;
  }
  turnFiles.length = 0; files.fresh.clear(); files.scrollTo = null;
  for (const n of c.messages) {
    if (n.role === "user") { flushFiles(); showUser(n); }
    else if (n.role === "assistant") showAi(n);
    else if (n.role === "tool") { showToolResult(n); collectFiles(n.files); }
  }
  flushFiles();
  regenerateButton();
  if (c.model && state.models.some((m) => m.id === c.model)) $("#modelSelect").value = c.model;
  // Einstellungen dieses Chats: Projekt, Ordner, Modus, Befehle
  state.chat = { projectId: c.projectId || null, hub: c.hub || "anonymous", hubLocked: !!c.hubLocked,
                 folders: c.folders || [], mode: c.mode || "askChanges", commands: !!c.commands, changes: c.changes || [] };
  showHub();
  // angewähltes Projekt folgt dem offenen Chat (Chat ohne Projekt: keine Auswahl)
  state.selectedProject = state.chat.projectId;
  if (state.chatList) showChatList(state.chatList);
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
  const b = el("button", "regenerateButton", "↻ Neu generieren");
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
    a.thoughts.querySelector("summary").textContent = `denkt … (${Math.round((Date.now() - a.start) / 1000)} s)`;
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
  const n = (x) => x.toLocaleString("de-DE");
  const share = m.total > 0 ? m.processed / m.total : 0;
  a.progress.innerHTML = "";
  const row = el("div", "progressRow"), bar = el("div", "progressBar"), fill = el("div");
  fill.style.width = Math.max(0, Math.min(100, 100 * share)) + "%"; bar.append(fill);
  // in Klammern: was danach im Kontext des Modells noch frei ist (für Antwort und weitere Runden)
  const free = m.context > 0 ? ` (${n(Math.max(0, m.context - m.total))} frei)` : "";
  row.append(el("span", "muted label", "Prompt"), bar, el("span", "value", `${n(m.processed)} / ${n(m.total)} Token${free}`));
  // Tempo nur über die neu gelesenen Token (der Cache-Anteil ist sofort da)
  const fresh = m.processed - m.cache, seconds = m.ms / 1000;
  const info = ["liest den Prompt …"];
  if (fresh > 0 && seconds > 0.3) {
    const rate = fresh / seconds;
    info.push(`${n(Math.round(rate))} Token/s`);
    const rest = (m.total - m.processed) / rate;
    if (rest >= 1) info.push(`noch ca. ${rest < 90 ? Math.round(rest) + " s" : Math.round(rest / 60) + " min"}`);
  }
  if (m.cache > 0) info.push(`${n(m.cache)} aus Cache`);
  a.progress.append(row, el("div", "muted small", info.join(" · ")));
  if (u) scrollDown(true);
}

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
           folders: state.chat.folders, mode: state.chat.mode, commands: state.chat.commands, hub: state.chat.hub };
}

function submit() {
  if (state.busy) return;
  const t = input.value.trim();
  if (!t && !state.attachments.length) return;
  const model = state.models.find((m) => m.id === $("#modelSelect").value);
  if (!model) { toast("Kein Modell verfügbar – Verbindung prüfen (Einstellungen)."); return; }
  const hasImage = state.attachments.some((a) => a.mime.startsWith("image/"));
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
  post({ type: "send", text: t, attachments: state.attachments.map(({ name, mime, data }) => ({ name, mime, data })), ...options() });
  input.value = ""; resizeInput();
  state.attachments = []; showAttachments();
}

/** Dialog: Modell sieht keine Bilder → zu einem Bild-Modell wechseln? Ergebnis: Modell-ID, "" (trotzdem) oder "cancel". */
function askVisionModel(model, others) {
  return new Promise((resolve) => {
    const m = el("div", "modal"); const box = el("div", "modalContent");
    box.append(el("h2", null, "Bild angehängt"), el("p", null, `„${model.name}“ kann keine Bilder sehen. Für diese Nachricht zu einem Modell mit Bildverständnis wechseln?`));
    const choice = el("select"); for (const a of others) { const o = el("option", null, a.name); o.value = a.id; choice.append(o); }
    box.append(choice);
    const k = el("div", "dialogButtons");
    const cancel = el("button", "btn flat", "Abbrechen"), anyway = el("button", "btn", "Trotzdem senden"), yes = el("button", "btn accent", "Wechseln");
    k.append(cancel, anyway, yes); box.append(el("p", "muted small", "„Trotzdem senden“: das Bild geht an die Bild-Werkzeuge (z. B. bearbeiten), das Modell selbst sieht es nicht."), k);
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
  b.textContent = on ? "■ Stopp" : "Senden";
  b.classList.toggle("accent", !on);
  if (!on) regenerateButton();
  else { document.querySelectorAll(".regenerateButton, .editButton").forEach((x) => x.remove()); document.querySelectorAll(".continueButton").forEach((b) => b.hidden = true); }
}
$("#sendButton").onclick = () => state.busy ? post({ type: "stop" }) : submit();
for (const s of ["#toggleWeb", "#toggleBrowser", "#toggleImages", "#toggleHelper"])
  $(s).onclick = (e) => { e.currentTarget.classList.toggle("on"); const o = options(); post({ type: "toolToggles", web: o.web, browser: o.browser, images: o.images, helper: o.helper }); };
$("#modelSelect").onchange = () => showStatus();

// ------------------------------------------------------------------ Anhänge (Datei-Auswahl, Ziehen, Strg+V)

const MAX = 25 * 1024 * 1024;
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
async function readFile(file) {
  if (file.type.startsWith("image/") && !IMAGE_OK.includes(file.type)) {
    try { file = await toPng(file); } catch { /* nicht lesbar: wie es ist anhängen */ }
  }
  return readFileRaw(file);
}
function readFileRaw(file) {
  return new Promise((ok, fail) => {
    if (file.size > MAX) { fail(new Error(`${file.name} ist zu groß (max. 25 MB).`)); return; }
    const r = new FileReader();
    r.onload = () => ok({ name: file.name || "bild.png", mime: file.type || "application/octet-stream", data: String(r.result).split(",")[1] || "", preview: file.type.startsWith("image/") ? r.result : null });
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
    if (a.preview) { const img = el("img"); img.src = a.preview; v.append(img); } else v.append(el("span", null, "📄"));
    v.append(el("span", null, a.name));
    const x = el("button", null, "✕"); x.title = "Entfernen"; x.onclick = () => { state.attachments.splice(i, 1); showAttachments(); };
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

for (const type of ["dragenter", "dragover"]) document.addEventListener(type, (e) => { e.preventDefault(); if (!state.dragChat && !$("#chatView").hidden) $("#composer").classList.add("dragOver"); });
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
      ["💾 Speichern unter …", () => post({ type: "saveImage", url: img.src, original })],
      ["📋 Bild kopieren", () => post({ type: "copyImage", url: img.src })],
      ["💬 Im Chat anhängen", () => { showTab("chatView"); post({ type: "imageAsAttachment", url: img.src, target: "chat" }); }],
      ["🖼 Als Eingabebild (Bilder)", () => { showTab("imageView"); post({ type: "imageAsAttachment", url: img.src, target: "image" }); }, !!state.imagesOff],
      ["🔍 Groß anzeigen", () => img.click()],
      ["📝 Prompt anzeigen", () => post({ type: "imageInfo", original, url: img.src })],
      ["ℹ Eigenschaften", () => post({ type: "imageProps", original, url: img.src })],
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
  if (text) showMenu(e.clientX, e.clientY, [["Kopieren", () => post({ type: "copyText", text })]]);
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
    ["Ausschneiden", () => { post({ type: "copyText", text: selected }); restore(); document.execCommand("delete"); }, !selected || !editable || secret],
    ["Kopieren", () => post({ type: "copyText", text: selected }), !selected || secret],
    ["Einfügen", () => { pasteTarget = { field, start, end }; post({ type: "pasteText" }); }, !editable],
    null,
    ["Alles markieren", () => { field.focus(); field.select(); }, !field.value],
  ]);
}

/** Antwort auf „Einfügen“: Text aus der Zwischenablage an der gemerkten Stelle einsetzen. */
function pasteText(text) {
  const t = pasteTarget; pasteTarget = null;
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
const INFO_FIELDS = [["recipe", "Rezept"], ["tool", "Werkzeug"], ["seed", "Seed"], ["prompt", "Prompt"], ["character", "Figur"],
  ["character_details", "Merkmale je Figur"], ["outfit", "Outfit"], ["negative", "Negativ-Prompt"], ["style", "Stil"],
  ["extras", "Extras"], ["crop", "Ausschnitt"], ["border", "Rand"], ["format", "Format"], ["width", "Breite"], ["height", "Höhe"],
  ["target_size", "Auflösung"], ["cm", "cm"], ["strength", "Stärke"], ["variants", "Varianten"], ["output", "Ausgabe"],
  ["size", "Bildgröße"], ["file", "Datei"]];

function showImageInfo(m) {
  const info = m.info;
  if (!info) { toast(m.error || "Zu diesem Bild sind keine Angaben gespeichert."); return; }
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
    const k = el("button", "btn flat", "Kopieren"); k.onclick = () => { post({ type: "copyText", text: String(value) }); toast("Kopiert."); };
    box.append(el("div", "key", label), v, k);
  };
  for (const [k, label] of INFO_FIELDS) {
    if (meta[k] == null || meta[k] === "") continue;
    row(body, label, k === "tool" ? toolLabel(meta[k]).replace(/^(🖼|🎞) /u, "") : meta[k], k === "prompt" || k === "negative");
  }
  if (meta.full_prompt || meta.full_negative) {
    const d = el("details"); d.append(el("summary", "muted small", "Komplett gesendet (mit den festen Tags des Rezepts)"));
    const inner = el("div"); d.append(inner);
    if (meta.full_prompt) row(inner, Array.isArray(meta.full_regions) ? "Gemeinsam" : "Prompt", meta.full_prompt, true);
    // getrennte Figuren: je Figur ein eigener Bereich mit eigenem Prompt (von links nach rechts)
    if (Array.isArray(meta.full_regions)) meta.full_regions.forEach((t, i) => row(inner, "Bereich " + (i + 1), t, true));
    if (meta.full_negative) row(inner, "Negativ", meta.full_negative, true);
    body.append(d);
  }
  const note = { comfyui: "Älteres Bild: Angaben aus dem Workflow von ComfyUI ermittelt – der Prompt ohne die festen Tags des Rezepts, Karten und Figuren nicht getrennt.",
                 gallery: "Nur die Angaben aus der Galerie (der Bild-MCP hatte zu diesem Bild nichts gespeichert).",
                 none: "Zu diesem Bild sind keine Angaben gespeichert." }[meta.source];
  $("#imageInfoNote").textContent = note || ""; $("#imageInfoNote").hidden = !note;
  $("#imageInfoTitle").textContent = "Prompt und Einstellungen" + (m.name ? " – " + m.name : "");
  $("#imageInfoApply").disabled = !!state.imagesOff || !(meta.prompt || meta.full_prompt);
  $("#imageInfoDialog").hidden = false;
}
$("#imageInfoClose").onclick = () => $("#imageInfoDialog").hidden = true;
$("#imageInfoCopy").onclick = () => {
  const m = imageInfoMeta; if (!m) return;
  const lines = INFO_FIELDS.filter(([k]) => m[k] != null && m[k] !== "").map(([k, label]) => `${label}: ${m[k]}`);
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
    : w / g <= 32 && h / g <= 32 ? `${w / g}:${h / g}` : `${r.toFixed(2).replace(".", ",")}:1`;
  return ratio + " · " + (w === h ? "quadratisch" : w > h ? "Querformat" : "Hochformat");
}

const COLOR_MODES = { RGB: "RGB", RGBA: "RGBA (Farbe mit Alphakanal)", P: "Palette (bis 256 Farben)", L: "Graustufen",
  LA: "Graustufen mit Alphakanal", PA: "Palette mit Alphakanal", CMYK: "CMYK", "1": "Schwarzweiß" };
let imagePropsLines = [];

function showImageProps(m) {
  const p = m.props;
  if (!p) { toast(m.error || "Zu diesem Bild gibt es keine Angaben."); return; }
  const body = $("#imagePropsBody"); body.innerHTML = ""; imagePropsLines = [];
  const date = (s) => new Date(s * 1000).toLocaleString("de-DE", { dateStyle: "medium", timeStyle: "short" });
  const row = (label, value) => {
    if (value == null || value === "") return;
    const k = el("button", "btn flat", "Kopieren"); k.onclick = () => { post({ type: "copyText", text: String(value) }); toast("Kopiert."); };
    body.append(el("div", "key", label), el("div", "value", String(value)), k);
    imagePropsLines.push(`${label}: ${value}`);
  };
  row("Dateiname", p.file);
  if (p.source === "pc") row("Ordner", p.folder ? p.folder + "/ (im Bilder-Ordner)" : "Bilder-Ordner");
  row("Dateiformat", p.format);
  if (p.width && p.height) {
    row("Auflösung", `${p.width} × ${p.height} px (${(p.width * p.height / 1e6).toFixed(1).replace(".", ",")} MP)`);
    row("Bildformat", aspectLabel(p.width, p.height));
  }
  if (p.size != null) row("Dateigröße", `${formatSize(p.size)} (${p.size.toLocaleString("de-DE")} Byte)`);
  if (p.mode) row("Farbmodus", COLOR_MODES[p.mode] || p.mode);
  if (p.alpha != null) row("Transparenz", p.alpha ? "ja" : "nein");
  if (p.frames || p.duration) row("Animation", [p.frames ? `${p.frames} Bilder` : "", p.fps ? `${String(p.fps).replace(".", ",")} Bilder/s` : "",
    p.duration ? `${String(p.duration).replace(".", ",")} s` : ""].filter(Boolean).join(" · "));
  if (p.created) row("Erstellt", date(p.created));
  if (p.modified && p.modified !== p.created) row("Geändert", date(p.modified));
  if (p.siblings?.length) row("Zusatzformate", p.siblings.map((s) => `${s.file} (${formatSize(s.size)})`).join(", "));
  const note = p.source === "local" ? "Angaben der Kopie im Chat (verkleinert möglich) – das Original auf dem PC war nicht abrufbar" + (m.error ? ": " + m.error : ".")
    : p.error ? "Datei nicht vollständig lesbar: " + p.error : "";
  $("#imagePropsNote").textContent = note; $("#imagePropsNote").hidden = !note;
  $("#imagePropsTitle").textContent = "Eigenschaften" + (m.name ? " – " + m.name : "");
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
  toast("Übernommen. Mit demselben Seed entsteht dasselbe Bild – Seed leeren für eine Abwandlung.", 4000);
};

document.addEventListener("keydown", (e) => {
  if (e.key === "Escape" && !$("#imageInfoDialog").hidden) { $("#imageInfoDialog").hidden = true; return; }
  if (e.key === "Escape" && !$("#imagePropsDialog").hidden) { $("#imagePropsDialog").hidden = true; return; }
  if (e.key === "Escape" && !$("#providerDialog").hidden) { $("#providerDialog").hidden = true; providerEdit = null; return; }
  if (e.key === "Escape" && !$("#skillDialog").hidden) { $("#skillDialog").hidden = true; return; }
  if (e.key === "Escape" && !$("#projectDeleteDialog").hidden) { $("#projectDeleteDialog").hidden = true; return; }
  if (e.key === "Escape" && !$("#projectDialog").hidden) { $("#projectDialog").hidden = true; return; }
  if (e.key === "Escape" && !$("#folderPanel").hidden) { $("#folderPanel").hidden = true; return; }
  if (e.key === "Escape") { $("#lightbox").hidden = true; $("#contextMenu").hidden = true; if (state.busy) post({ type: "stop" }); }
  if (e.ctrlKey && e.key.toLowerCase() === "n") { e.preventDefault(); newChat(); }
});

// ------------------------------------------------------------------ Seitenleiste

/** „＋ Neuer Chat“: im angewählten Projekt, sonst ohne Projekt (anonym). */
function newChat() { if (state.busy) return; showTab("chatView"); post({ type: "newChat", projectId: state.selectedProject }); input.focus(); }
$("#newChat").onclick = newChat;

/** Bereiche: Wert, Name in der Seitenleiste, Zeichen. Reihenfolge wie in der Seitenleiste. */
const HUBS = [["work", "Work", "💼"], ["private", "Privat", "🏠"], ["anonymous", "Anonym", "🔒"]];
const hubLabel = (hub) => { const h = HUBS.find((x) => x[0] === hub) || HUBS[2]; return `${h[2]} ${h[1]}`; };
/** Tatsächlicher Bereich eines Chats der Liste: im Projekt der des Projekts. */
function chatHub(c) { const p = c.projectId && state.projects.find((x) => x.id === c.projectId); return p ? p.hub : (c.hub || "anonymous"); }

/** Auswahl des Bereichs neben „Helfer“: vor der 1. Nachricht wählbar, Anonym auch danach (nur zu Work/Privat); im Projekt gesperrt. */
function showHub() {
  const s = $("#hubSelect");
  s.value = state.chat.hub; s.disabled = state.chat.hubLocked;
  fitLayout();   // gesperrt ohne Pfeil: andere Breite
  s.title = state.chat.projectId ? "Bereich des Projekts – im Projekt fest (Projekt bearbeiten: ⚙)."
    : state.chat.hubLocked ? "Bereich dieses Chats – nach der ersten Nachricht fest."
    : "Bereich: welche Zentrale die KI in diesem Chat sieht. Work und Privat sind nach der ersten Nachricht fest; ein anonymer Chat kann noch zu Work oder Privat werden.";
}
$("#hubSelect").onchange = () => {
  if (state.chat.hubLocked) return;
  const hub = $("#hubSelect").value;
  const saved = (state.chatList || []).some((c) => c.id === state.chatId);   // hat schon Nachrichten
  if (saved && !confirm(`Diesen Chat nach ${hubLabel(hub)} verschieben? Die KI sieht dann die Zentrale ${hubLabel(hub)}. Zurück nach Anonym oder in den anderen Bereich geht danach nicht mehr.`)) {
    showHub(); return;
  }
  state.chat.hub = hub;
  post({ type: "chatHub", id: state.chatId, hub });
  refreshFilePanel();
};

/** Auf- und zugeklappte Abschnitte (Projekte, Bereiche, einzelne Projekte) bleiben gespeichert. */
function isOpen(key, standard) { const v = stored("fold:" + key); return v === null ? standard : v === "1"; }
function fold(key, standard) { store("fold:" + key, isOpen(key, standard) ? "0" : "1"); if (state.chatList) showChatList(state.chatList); }

/** Kopfzeile eines Abschnitts: +/− links vom Namen, Klick klappt auf und zu; actions rechts. */
/** select: Klick auf die Zeile wählt aus (Projekte); ohne select klappt die ganze Zeile auf und zu. */
function sectionHead(cls, key, standard, text, actions = [], select = null) {
  const open = isOpen(key, standard);
  const h = el("div", cls);
  const b = el("button", "fold", open ? "−" : "+"); b.title = open ? "Zuklappen" : "Aufklappen";
  b.onclick = (ev) => { ev.stopPropagation(); fold(key, standard); };
  h.append(b, el("span", "title", text), ...actions);
  h.onclick = (ev) => { if (actions.includes(ev.target)) return; if (select) select(); else fold(key, standard); };
  return { head: h, open };
}

/** Chats eines Abschnitts nach Heute, Gestern, Letzte 7 Tage, Älter. */
function appendChats(z, list, empty) {
  if (!list.length) { z.append(el("div", "muted small emptyHint", empty)); return; }
  const today = new Date().toDateString(), yesterday = new Date(Date.now() - 864e5).toDateString();
  let group = null;
  for (const c of list) {
    const d = new Date(c.modified);
    const g = d.toDateString() === today ? "Heute" : d.toDateString() === yesterday ? "Gestern" : (Date.now() - d < 7 * 864e5 ? "Letzte 7 Tage" : "Älter");
    if (g !== group) { z.append(el("div", "group", g)); group = g; }
    z.append(chatEntry(c));
  }
}

function showChatList(list) {
  state.chatList = list;
  const z = $("#chatList"); z.innerHTML = "";
  // Projekte, darin je Projekt seine Chats
  const add = el("button", "btn sectionBtn", "+ Anlegen"); add.title = "Neues Projekt anlegen"; add.onclick = () => openProject(null);
  // angewähltes Projekt: „＋ Neuer Chat“ legt den Chat darin an (Nutzer 12.12.2026)
  if (state.selectedProject && !state.projects.some((p) => p.id === state.selectedProject)) state.selectedProject = null;
  const selected = state.projects.find((p) => p.id === state.selectedProject);
  $("#newChat").textContent = selected ? `＋ Neuer Chat in „${selected.name}“` : "＋ Neuer Chat";
  $("#newChat").title = (selected ? `Neuer Chat im Projekt „${selected.name}“ – Projekt erneut anklicken, um die Auswahl aufzuheben` : "Neuer Chat") + " (Strg+N)";
  const projects = sectionHead("section", "projects", true, "Projekte", [add]);
  z.append(projects.head);
  if (projects.open) {
    state.projects.forEach((p, i) => {
      if (i > 0) z.append(el("div", "projectSep"));   // kurzer Trennstrich zwischen Projekten
      const edit = el("button", "action", "⚙"); edit.title = "Projekt bearbeiten";
      edit.onclick = () => openProject(p);
      const own = list.filter((c) => c.projectId === p.id);
      // Klick auf das Projekt wählt es an (und klappt es auf), erneuter Klick hebt die Auswahl auf
      const e = sectionHead("projectEntry", "project:" + p.id, false, `📚 ${p.name}`, [edit], () => {
        state.selectedProject = state.selectedProject === p.id ? null : p.id;
        if (state.selectedProject && !isOpen("project:" + p.id, false)) store("fold:project:" + p.id, "1");
        showChatList(state.chatList);
      });
      e.head.title = `${p.path}${p.exists ? "" : " – nicht gefunden"} · Bereich: ${hubLabel(p.hub)} · anklicken, dann „＋ Neuer Chat“`;
      e.head.classList.toggle("active", state.selectedProject === p.id);
      dropTarget(e.head, (c) => c.projectId !== p.id && (chatHub(c) === p.hub || chatHub(c) === "anonymous"),
                 (c) => post({ type: "chatMove", id: c.id, projectId: p.id }));
      z.append(e.head);
      if (e.open) { const box = el("div", "projectChats"); appendChats(box, own, "Noch kein Chat – Projekt anklicken, dann oben „Neuer Chat“."); z.append(box); }
    });
    if (!state.projects.length) z.append(el("div", "muted small emptyHint", "Noch keine Projekte."));
  }
  // Bereiche: Chats ohne (bekanntes) Projekt
  for (const [hub, name, icon] of HUBS) {
    const own = list.filter((c) => !c.projectId && (c.hub || "anonymous") === hub);
    const sec = sectionHead("section", "hub:" + hub, true, `${icon} ${name}`);
    // gezogener Chat: aus einem Projekt gleichen Bereichs heraus, oder ein anonymer Chat wird Work/Privat
    dropTarget(sec.head, (c) => c.projectId ? chatHub(c) === hub : c.hub === "anonymous" && hub !== "anonymous",
               (c) => c.projectId ? post({ type: "chatMove", id: c.id, projectId: null }) : post({ type: "chatHub", id: c.id, hub }));
    z.append(sec.head);
    if (sec.open) appendChats(z, own, "Keine Chats.");
  }
  markChatList();
}

/** Ein Eintrag der Chatliste: öffnen, umbenennen, löschen, ziehen bzw. Rechtsklick zum Verschieben. */
function chatEntry(c) {
  const e = el("div", "chatEntry"); e.dataset.id = c.id;
  const t = el("span", "title", c.title); e.title = c.title;
  const rename = el("button", "action", "✎"); rename.title = "Umbenennen";
  const del = el("button", "action", "🗑"); del.title = "Löschen";
  e.append(t, rename, del);
  e.onclick = (ev) => { if (ev.target === rename || ev.target === del || ev.target.tagName === "INPUT") return; if (!state.busy) { showTab("chatView"); post({ type: "openChat", id: c.id }); } };
  // in ein Projekt gleichen Bereichs ziehen bzw. heraus; Rechtsklick: verschieben
  e.draggable = true;
  e.ondragstart = (ev) => {
    state.dragChat = c;
    ev.dataTransfer.setData("text/plain", c.title); ev.dataTransfer.effectAllowed = "move";
    document.body.classList.add("draggingChat");
  };
  e.ondragend = () => { state.dragChat = null; document.body.classList.remove("draggingChat"); for (const t of document.querySelectorAll(".dropTarget")) t.classList.remove("dropTarget"); };
  e.oncontextmenu = (ev) => {
    ev.preventDefault();
    const hub = chatHub(c);
    const entries = state.projects.filter((p) => p.id !== c.projectId && (p.hub === hub || hub === "anonymous"))
      .map((p) => [`In Projekt „${p.name}“ verschieben` + (p.hub !== hub ? ` (wird ${hubLabel(p.hub)})` : ""), () => post({ type: "chatMove", id: c.id, projectId: p.id })]);
    // anonymer Chat ohne Projekt: kann noch zu Work oder Privat werden (nur in diese Richtung)
    if (!c.projectId && hub === "anonymous")
      for (const h of ["work", "private"]) entries.push([`Nach ${hubLabel(h)} verschieben`, () => post({ type: "chatHub", id: c.id, hub: h })]);
    if (c.projectId) entries.push([`Aus dem Projekt nehmen (bleibt ${hubLabel(hub)})`, () => post({ type: "chatMove", id: c.id, projectId: null })]);
    if (!entries.length) entries.push([`Kein Projekt im Bereich ${hubLabel(hub)} – ＋ bei „Projekte“`, () => {}]);   // Work/Privat ohne passendes Projekt
    showMenu(ev.clientX, ev.clientY, entries);
  };
  rename.onclick = () => {
    const i = el("input"); i.value = c.title; t.replaceWith(i); i.focus(); i.select();
    const done = (ok) => { if (ok && i.value.trim()) post({ type: "renameChat", id: c.id, title: i.value.trim() }); else i.replaceWith(t); };
    i.onkeydown = (k) => { if (k.key === "Enter") done(true); if (k.key === "Escape") done(false); };
    i.onblur = () => done(true);
  };
  del.onclick = () => { if (confirm(`„${c.title}“ löschen?`)) post({ type: "deleteChat", id: c.id }); };
  return e;
}
function markChatList() { for (const e of document.querySelectorAll(".chatEntry")) e.classList.toggle("active", e.dataset.id === state.chatId); }

// ------------------------------------------------------------------ Reiter, Status

function showTab(target) {
  for (const r of document.querySelectorAll("#tabs .tab")) r.classList.toggle("active", r.dataset.target === target);
  for (const a of document.querySelectorAll(".view")) a.hidden = a.id !== target;
  // Dateibereich gehört zum Chat
  $("#filesButton").hidden = target !== "chatView";
  $("#filePanel").hidden = target !== "chatView" || !files.wanted;
  fitLayout();
}
for (const r of document.querySelectorAll("#tabs .tab")) r.onclick = () => showTab(r.dataset.target);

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
      const o = el("option", null, (m.vision ? "👁 " : "") + (m.label || m.name) + (m.context ? "  · " + shortContext(m.context) : ""));
      o.value = m.id;
      o.title = (m.provider ? m.provider + " · " : "") + (m.label || m.id) + (m.vision ? " – versteht Bilder" : "") + (m.context ? ` – Kontext ${m.context} Token` : "");
      parent.append(o);
    }
  }
  if (!list.length) { const o = el("option", null, "keine Modelle"); o.value = ""; s.append(o); }
  s.value = list.some((m) => m.id === previous) ? previous : list.some((m) => m.id === last) ? last : (list[0]?.id || "");
}

// Oben rechts: was llama-swap gerade geladen hat – wie im Manager unter "Modelle (llama-swap)"
const STATES = { ready: "bereit", starting: "lädt …", stopping: "wird beendet …", stopped: "gestoppt", shutdown: "heruntergefahren" };
function showStatus() {
  const z = $("#modelStatus"); z.innerHTML = "";
  if (!state.connected) return;
  if (!state.running.length) { z.append(el("span", "muted", "kein Modell geladen – Grafikkarte frei")); return; }
  for (const m of state.running) {
    const ready = m.state === "ready";
    const e = el("span", "model");
    e.append(el("span", "dot " + (ready ? "ok" : "loading")), el("span", null, m.name || modelName(m.id)),
             el("span", "state" + (ready ? "" : " loading"), STATES[m.state] || m.state));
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
  if (live.tool) { liveParts([[live.tool + " läuft …", null]]); return; }
  if (!live.first) { liveParts([["liest Prompt … ", null], [number(s, 0) + " s", "b"]]); return; }
  const t = (Date.now() - live.first) / 1000;
  liveParts([["⚡ ", null], [t > 0.4 ? number(live.tokens / t) : "…", "a"], [" Token/s", null]], [[String(live.tokens), "b"], [" Token", null]]);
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
  if (plan) bar("Gesamt", m.done || 0, `Teil ${m.part}/${m.parts} · ${Math.round(100 * (m.done || 0))} %`);
  if (steps) bar("Schritt", m.step / m.max, `${m.step} / ${m.max}` +
    (plan ? (m.tiles > 1 ? ` · Kachel ${m.tile}/${m.tiles}` : "") : (m.pass > 1 ? `  (Teil ${m.pass})` : "")));
  if (!plan && !steps) { target.append(el("div", "muted small", m.text)); return; }
  const info = []; if (!steps) info.push("rechnet …");
  if (m.queued) info.push(`Warteschlange: ${m.queued} weitere`); if (m.seconds != null) info.push(`${m.seconds} s`);
  if (info.length) target.append(el("div", "muted small", info.join(" · ")));
}

// Bild-Funktionen ausgrauen: ohne Verbindung zum Local AI Manager oder wenn ComfyUI auf dem PC fehlt
const NO_MANAGER = "Local AI Manager nicht verbunden.";
const NO_COMFY = "ComfyUI ist auf dem PC nicht installiert – im Local AI Manager unter „Versionen“ installieren.";

/** reason = Hinweistext (ausgegraut) oder null (verfügbar). Die ursprünglichen Tooltips werden gemerkt und wiederhergestellt. */
function setImagesOff(reason) {
  state.imagesOff = reason;
  const tip = (e, off) => {
    if (!e) return;
    if (e.dataset.tip === undefined) e.dataset.tip = e.title || "";
    e.title = off ? reason : e.dataset.tip;
  };
  const tab = document.querySelector('#tabs .tab[data-target="imageView"]');
  tab.disabled = !!reason; tip(tab, reason);
  if (reason && tab.classList.contains("active")) showTab("chatView");
  const page = document.querySelector('#fileTabs .tab[data-page="fileImages"]');
  page.disabled = !!reason; tip(page, reason);
  if (reason && page.classList.contains("active")) showFilePage("fileTree");
  if (reason) $("#toggleImages").disabled = true;   // wieder frei gibt ihn showConnection (je nach Bild-MCP)
  tip($("#toggleImages"), reason);
  if (reason) { $("#imageInfoApply").disabled = true; tip($("#imageInfoApply"), reason); }
  else tip($("#imageInfoApply"), null);
}

function showConnection(v) {
  state.connected = v.llm;
  const p = $("#connection .dot"); p.className = "dot " + (v.llm ? (v.mcp ? "ok" : "loading") : "error");
  const external = v.models.filter((m) => m.provider).length;
  $("#connectionText").textContent = v.llm
    ? `${v.server} · ${v.models.length} Modelle${v.mcp ? " · Bild-MCP" : " · ohne Bild-MCP"}`
    : `${v.server}: ${v.llmError || "nicht verbunden"}` + (external ? ` · ${external} Modelle externer Anbieter` : "");
  $("#toggleImages").disabled = !v.mcp;
  setImagesOff(!v.llm ? NO_MANAGER : v.comfyMissing ? NO_COMFY : null);
  if (!v.llm) { toast("Keine Verbindung zu " + v.server + " – " + (v.llmError || ""), 5000); if (!v.keySet) openSettings(); }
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
  sp.title = mp.title = qp.title = local ? "Dieser PC: Port aus den Einstellungen des Managers" : "";
}
$("#settingsServer").addEventListener("input", updatePortFields);

function openSettings() {
  const e = state.settings;
  $("#settingsServer").value = e.server || "127.0.0.1"; $("#settingsSwapPort").value = e.swapPort || 9292; $("#settingsMcpPort").value = e.mcpPort || 9294;
  $("#settingsSearchPort").value = e.searchPort || 9296;
  $("#settingsSwapPort").disabled = $("#settingsMcpPort").disabled = $("#settingsSearchPort").disabled = false;
  state.ownPorts = { swap: e.swapPort || 9292, mcp: e.mcpPort || 9294, search: e.searchPort || 9296 };
  updatePortFields(); post({ type: "localPorts" });
  $("#settingsKey").value = ""; $("#settingsKey").placeholder = e.keySet ? "gespeichert – leer lassen, um ihn zu behalten" : "Key aus der Datei config.yaml bzw. LLAMA_SWAP_KEY";
  $("#settingsDeleteKey").checked = false;
  $("#settingsAdBlock").checked = e.adBlock !== false;
  fillHelperModels(e.helperModel || "");
  $("#settingsWorkFolder").value = state.central?.work.folder || "";
  $("#settingsPrivateFolder").value = state.central?.private.folder || "";
  $("#settingsSharedSkillsFolder").value = state.central?.sharedSkillsFolder || "";
  post({ type: "centralCheck" });
  const a = state.appearance || {};
  $("#settingsTheme").value = a.theme || "system"; $("#settingsShape").value = a.shape || "round";
  state.preview = { theme: a.theme || "system", shape: a.shape || "round", accent: a.accent || "purple" };
  buildSwatches();
  showSettingsPage("settingsConnection");
  $("#settings").hidden = false; $("#settingsServer").focus();
}
/** Auswahl „Modell des Helfers“: „Wie der Chat“, dann alle Modelle (gruppiert nach Anbieter wie die Auswahl im Chat). */
function fillHelperModels(value) {
  const s = $("#settingsHelperModel"); s.innerHTML = "";
  const first = el("option", null, "Wie der Chat (Modell der Unterhaltung)"); first.value = ""; s.append(first);
  const groups = new Map();
  for (const m of (state.models || []).filter((x) => x.id !== "comfyui_auto")) { const g = m.provider || ""; if (!groups.has(g)) groups.set(g, []); groups.get(g).push(m); }
  const grouped = [...groups.keys()].some((g) => g);
  for (const [g, models] of groups) {
    let parent = s;
    if (grouped) { parent = el("optgroup"); parent.label = g || "Local AI Manager"; s.append(parent); }
    for (const m of models) {
      const o = el("option", null, (m.vision ? "👁 " : "") + (m.label || m.name) + (m.context ? "  · " + shortContext(m.context) : "")); o.value = m.id; parent.append(o);
    }
  }
  if (value && !(state.models || []).some((m) => m.id === value)) { const o = el("option", null, value + " (nicht verfügbar)"); o.value = value; s.append(o); }
  s.value = value;
}
function showSettingsPage(id) {
  for (const t of document.querySelectorAll("#settingsTabs .tab")) t.classList.toggle("active", t.dataset.page === id);
  for (const p of document.querySelectorAll(".settingsPage")) p.classList.toggle("active", p.id === id);
}
for (const t of document.querySelectorAll("#settingsTabs .tab")) t.onclick = () => showSettingsPage(t.dataset.page);
$("#settingsButton").onclick = openSettings;

// Aussehen (gemeinsam für alle Local-AI-Programme, kommt über {type:"appearance"}): Design (Hell/Dunkel/System), Form (Rund/Eckig)
// und Akzentfarbe. „system“ folgt dem Hell/Dunkel des Systems (auch bei einem Wechsel); das Fenster (Titelleiste) zieht über
// {type:"theme"} mit. Solange die Einstellungen offen sind, gilt die Vorschau (state.preview); „Abbrechen“ stellt zurück.
const systemDark = matchMedia("(prefers-color-scheme: dark)");
function currentLook() { return state.preview || state.appearance || { theme: "system", shape: "round", accent: "purple" }; }
function isDark(theme) { return theme === "dark" || (theme === "system" && systemDark.matches); }
function applyTheme() {
  const look = currentLook();
  const dark = isDark(look.theme);
  document.documentElement.dataset.theme = dark ? "dark" : "light";
  document.documentElement.dataset.shape = look.shape === "square" ? "square" : "round";
  $("#codeDark").disabled = !dark; $("#codeLight").disabled = dark;
  applyAccent(look.accent);
  // Diagramme passend zum Design neu zeichnen (nicht die Druckkopie, die bleibt hell)
  if (applyTheme.dark !== undefined && applyTheme.dark !== dark) drawMermaid([...document.querySelectorAll(".mermaid[data-src], .mermaidError[data-src]")].filter((x) => !x.closest("#printArea")), dark);
  applyTheme.dark = dark;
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
  if (a.windowsAccent) add("windows", "Wie Windows", true);
  for (const p of a.presets) add(p.id, p.name, false);
}
$("#settingsTheme").onchange = () => { state.preview.theme = $("#settingsTheme").value; applyTheme(); buildSwatches(); };
$("#settingsShape").onchange = () => { state.preview.shape = $("#settingsShape").value; applyTheme(); };
systemDark.addEventListener("change", () => { if (currentLook().theme === "system") { applyTheme(); if (state.preview) buildSwatches(); } });
$("#settingsBrowserClear").onclick = () => post({ type: "browserClear" });
$("#settingsAdBlockOpen").onclick = () => post({ type: "adBlockSettings" });   // öffnet die Seite von uBlock im Browserfenster
$("#settingsCancel").onclick = () => { $("#settings").hidden = true; state.preview = null; applyTheme(); };
$("#settingsSave").onclick = () => {
  const look = state.preview || currentLook();
  const portsLocked = $("#settingsSwapPort").disabled;   // dieser PC: eigene Ports behalten, es gelten die des Managers
  const e = { type: "saveSettings", server: $("#settingsServer").value.trim() || "127.0.0.1",
    swapPort: portsLocked ? state.ownPorts.swap : Number($("#settingsSwapPort").value) || 9292,
    mcpPort: portsLocked ? state.ownPorts.mcp : Number($("#settingsMcpPort").value) || 9294,
    searchPort: portsLocked ? state.ownPorts.search : Number($("#settingsSearchPort").value) || 9296, key: $("#settingsKey").value.trim(), deleteKey: $("#settingsDeleteKey").checked,
    workFolder: $("#settingsWorkFolder").value.trim(), privateFolder: $("#settingsPrivateFolder").value.trim(),
    sharedSkillsFolder: $("#settingsSharedSkillsFolder").value.trim(), theme: look.theme, shape: look.shape, accent: look.accent, adBlock: $("#settingsAdBlock").checked,
    helperModel: $("#settingsHelperModel").value };
  Object.assign(state.settings, { server: e.server, swapPort: e.swapPort, mcpPort: e.mcpPort, searchPort: e.searchPort, keySet: state.settings.keySet || !!e.key, adBlock: e.adBlock, helperModel: e.helperModel });
  // gleich übernehmen; die Bestätigung (und andere Programme) kommt über {type:"appearance"}
  if (state.appearance) Object.assign(state.appearance, { theme: e.theme, shape: e.shape, accent: e.accent });
  state.preview = null; applyTheme();
  post(e); $("#settings").hidden = true; $("#connectionText").textContent = "verbinde …";
};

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
    const remove = el("button", "btn flat", "Entfernen");
    remove.onclick = () => {
      if (!remove.classList.contains("confirm")) { remove.classList.add("confirm"); remove.textContent = "Wirklich entfernen?"; return; }
      post({ type: "providerDelete", id: p.id }); e.remove();
    };
    e.append(info, edit, remove);
    z.append(e);
  }
  if (!list.length) z.append(el("div", "muted small", "Noch kein Anbieter."));
}
$("#providerAdd").onclick = () => openProvider(null);

/** Bearbeiteter Anbieter: id (null = neu, bis der erste Abruf eine vergibt) und die abgerufenen Modelle (null = nicht abgerufen). */
let providerEdit = null;

function openProvider(p) {
  providerEdit = { id: p?.id || null, models: null };
  $("#providerTitle").textContent = p ? "Anbieter bearbeiten" : "Anbieter hinzufügen";
  $("#providerName").value = p?.name || ""; $("#providerUrl").value = p?.url || "";
  $("#providerKey").value = ""; $("#providerKey").placeholder = p?.keySet ? "gespeichert – leer lassen, um ihn zu behalten" : "leer = ohne Key";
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
  if (!$("#providerUrl").value.trim()) { providerStatus("Bitte die Adresse angeben.", "error"); return; }
  if (providerEdit.models) { const t = providerTableSettings(); if (t.error) { providerStatus(t.error, "error"); return; } providerEdit.pending = t.settings; }
  providerStatus("Rufe Modelle ab und erkenne Bild und Kontext …"); $("#providerFetch").disabled = true;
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
  if (m.cachedFrom) providerStatus(`${m.error} Gezeigt: letzter Stand vom ${m.cachedFrom}.`, "error");
}

/** Was die Erkennung gefunden hat, z. B. „Bild: ja (Modellliste) · Kontext: 128k (Ollama)“. */
function detectedText(x) {
  const vision = (x.detectedVision === true ? "Bild: ja" : x.detectedVision === false ? "Bild: nein" : "Bild: unbekannt (nein)") + (x.visionSource ? ` (${x.visionSource})` : "");
  const context = x.detectedContext ? `Kontext: ${shortContext(x.detectedContext)}` + (x.contextSource ? ` (${x.contextSource})` : "") : "Kontext: unbekannt";
  return (x.isNew ? "neu · " : "") + vision + " · " + context + (x.likelyChat ? "" : " · kein Chat-Modell?");
}

/** Tabelle der Modelle; previous = noch nicht gespeicherte Werte aus der Tabelle vor einem erneuten Abruf. */
function showProviderModels(previous) {
  const t = el("table", "modelTable");
  const head = el("tr");
  for (const h of ["Zeigen", "Modell", "Bild", "Kontext (Token)", "Erkannt"]) head.append(el("th", null, h));
  t.append(head);
  for (const x of providerEdit.models) {
    const s = previous?.[x.id] ?? { show: x.show, vision: x.vision, context: x.context };
    const r = el("tr"); r.dataset.id = x.id;
    if (x.isNew) r.classList.add("new");
    const show = el("input"); show.type = "checkbox"; show.checked = s.show ?? false; show.onchange = providerCount;
    const vision = el("select");
    for (const [v, txt] of [["", "Automatisch"], ["true", "Ja"], ["false", "Nein"]]) { const o = el("option", null, txt); o.value = v; vision.append(o); }
    vision.value = s.vision == null ? "" : String(s.vision); vision.onchange = providerCount;
    const context = el("input"); context.type = "text"; context.value = s.context ?? ""; context.placeholder = x.detectedContext ? shortContext(x.detectedContext) : "";
    const name = el("td", "name", x.name === x.id ? x.id : `${x.name}  (${x.id})`); name.title = name.textContent;
    const cells = [el("td"), name, el("td"), el("td"), el("td", "detected", detectedText(x))];
    cells[0].append(show); cells[2].append(vision); cells[3].append(context);
    r.append(...cells);
    t.append(r);
  }
  $("#providerModels").innerHTML = ""; $("#providerModels").append(t);
  providerCount();
}

function providerRows() {
  return [...document.querySelectorAll("#providerModels tr[data-id]")].map((r) => ({
    model: providerEdit.models.find((x) => x.id === r.dataset.id), show: r.querySelector("input[type=checkbox]"),
    vision: r.querySelector("select"), context: r.querySelector("input[type=text]"),
  }));
}

function providerCount() {
  const rows = providerRows(); if (!rows.length) return;
  const shown = rows.filter((r) => r.show.checked).length;
  const vision = rows.filter((r) => r.vision.value ? r.vision.value === "true" : r.model.detectedVision === true).length;
  providerStatus(`${rows.length} Modelle, ${shown} in der Auswahl, ${vision} bildfähig.`, "ok");
}

/** Werte der Tabelle: nur Abweichungen von der Erkennung (null = automatisch). Kontext „32k“ = 32768. */
function providerTableSettings() {
  const settings = {};
  for (const r of providerRows()) {
    const x = r.model;
    let c = r.context.value.trim().replace(/[.\s]/g, ""), context = null;
    if (/^\d+k$/i.test(c)) c = String(parseInt(c, 10) * 1024);
    if (c) {
      if (!/^\d+$/.test(c) || Number(c) < 256) { r.context.focus(); return { error: `Kontext von „${x.name}“: bitte eine Zahl (Token, z. B. 32768 oder 32k) oder leer.` }; }
      context = Number(c);
    }
    settings[x.id] = { show: r.show.checked, vision: r.vision.value ? r.vision.value === "true" : null, context };
  }
  return { settings };
}

$("#providerAll").onclick = () => { for (const r of providerRows()) r.show.checked = true; providerCount(); };
$("#providerNone").onclick = () => { for (const r of providerRows()) r.show.checked = false; providerCount(); };
$("#providerCancel").onclick = () => { $("#providerDialog").hidden = true; providerEdit = null; };
$("#providerSave").onclick = () => {
  if (!$("#providerUrl").value.trim()) { providerStatus("Bitte die Adresse angeben.", "error"); return; }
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
  if (!s.options.length) { const o = el("option", null, "Bild-MCP nicht verbunden"); o.value = ""; s.append(o); }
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

// Beschriftung der Eingabefelder (Parameternamen des Bild-MCP → deutsch)
const FIELD_LABELS = { prompt: "Prompt", image: "Bild", image2: "Bild 2", recipe: "Rezept", format: "Format", character: "Figur",
  outfit: "Outfit", style: "Stil", crop: "Ausschnitt", variants: "Varianten", output: "Ausgabe", motion: "Bewegung", duration: "Dauer (s)",
  smooth: "Bildrate", anime_style: "Anime-LoRA", image_recipe: "Rezept fürs Startbild", negative: "Negativ-Prompt", width: "Breite", height: "Höhe", seed: "Seed", target_size: "Auflösung",
  strength: "Stärke", description: "Beschreibung", extras: "Extras", cm: "cm", refine: "Nachschliff", type: "Art", colors: "Farben",
  face_fix: "Gesichter nachmalen",
  detail: "Detail", palette: "Palette", title: "Titel", area: "Bereich", paper: "Papier", orientation: "Ausrichtung", lines: "Linien" };

// Deutsche Anzeige für feste Auswahlwerte (gesendet wird der Wert selbst)
const ENUM_LABELS = {
  detail: { coarse: "grob", medium: "mittel", fine: "fein", very_fine: "sehr fein" },
  orientation: { auto: "wie das Bild", portrait: "hoch", landscape: "quer" },
  lines: { on: "mitdrucken", off: "ohne" },
  smooth: { off: "16 Bilder/s", on: "ca. 30 Bilder/s (RIFE, flüssiger)" },
  anime_style: { off: "aus", on: "an" },
  output: { png: "PNG (volle Auflösung)", webp: "WebP", webm: "WEBM (Telegram-Video)", gif: "GIF", emoji: "Telegram-Emoji (100 px)" },
};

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
    "motion", "duration", "smooth", "anime_style", "image_recipe", "variants", "output", "face_fix"];
  // Mit Prompt-Karten (cards.js) laufen Figur, Outfit, Rezept-Stil, Extras und der Bildausschnitt (Karten „Bildausschnitt“,
  // der Bild-MCP macht daraus crop) über die Szene; Stärke und Beschreibung (Nachschliff) stellt nur der Assistent ein
  const viaCards = new Set(w.schema.properties.prompt ? ["character", "character_details", "outfit", "style", "extras", "crop"] : []);
  for (const k of ["strength", "description"]) viaCards.add(k);
  const props = Object.entries(w.schema.properties).filter(([k]) => k !== "save_to")
    .sort(([a], [b]) => ((order.indexOf(a) + 1 || 99) - (order.indexOf(b) + 1 || 99)));
  // selten gebrauchte Felder zugeklappt
  const more = el("details"); more.append(el("summary", "muted small", "Weitere Einstellungen"));
  const moreFields = el("div"); moreFields.style.cssText = "display:flex;flex-direction:column;gap:10px;margin-top:8px";
  more.append(moreFields);
  for (const [k, p] of props) {
    if (viaCards.has(k)) continue;
    const target = order.includes(k) || required.has(k) ? z : moreFields;
    const l = el("label"); l.title = p.description || "";
    l.append(el("span", null, (FIELD_LABELS[k] || k) + (required.has(k) ? " *" : "")));
    let f;
    if (k === "image" || k === "image2") {
      f = el("div", "dropZone", DROP_HINT); f.dataset.field = k; f.tabIndex = 0;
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
    else if (k === "motion") { f = el("textarea"); f.rows = 3; f.placeholder = "Bewegung, englisch – z. B. She waves her hand happily and winks, then returns to the starting pose."; }
    else if (k === "recipe" && recipes.length) {
      f = el("select"); f.append(Object.assign(el("option", null, "(automatisch wählen)"), { value: "" }));
      for (const r of recipes) { const o = el("option", null, r.name + (r.isDefault ? " ★" : "")); o.value = r.name; o.title = r.text; f.append(o); }
    } else if (k === "character" && /: .+ = /.test(p.description || "")) {
      // "… (z. B. 'figur_a, figur_b'): holo = Holo, bocchi = Bocchi" → Auswahl, mehrere per Komma möglich
      const names = [...(p.description.split("): ").pop() || "").matchAll(/([\w.-]+) = ([^,]*)/g)];
      f = el("input"); f.setAttribute("list", "characterList"); f.placeholder = "Figur (mehrere mit Komma)";
      const dl = el("datalist"); dl.id = "characterList"; for (const [, n, a] of names) dl.append(Object.assign(el("option", null, a.trim()), { value: n })); l.append(dl);
    } else if (k === "style" && styles.length) {
      f = el("input"); f.setAttribute("list", "styleList"); f.placeholder = "z. B. " + styles.slice(0, 3).join(", ");
      const dl = el("datalist"); dl.id = "styleList"; for (const s of styles) dl.append(Object.assign(el("option"), { value: s })); l.append(dl);
    } else if (p.enum) {
      f = el("select"); f.append(Object.assign(el("option", null, "(Standard)"), { value: "" }));
      for (const v of p.enum) f.append(Object.assign(el("option", null, ENUM_LABELS[k]?.[v] || v), { value: v }));
    } else if (k === "format") {
      f = el("select"); f.append(Object.assign(el("option", null, "(Standard)"), { value: "" }));
      for (const [v, a] of [["square", "quadratisch"], ["portrait", "hoch"], ["landscape", "quer"], ["16:9", "16:9"], ["9:16", "9:16"], ["21:9", "21:9"]]) f.append(Object.assign(el("option", null, a), { value: v }));
    } else if (k === "target_size") {
      // Auflösung als Auswahl: lange Bildseite 1k … 8k
      f = el("select"); f.append(Object.assign(el("option", null, "(Standard)"), { value: "" }));
      for (let n = 1; n <= 8; n++) f.append(Object.assign(el("option", null, `${n}k  ·  ${n * 1024} px`), { value: String(n * 1024) }));
      l.title = "Lange Bildseite des fertigen Bildes. Gilt für Rezepte der Stufe „high“; ist ein Wert kleiner als das Rezept mindestens erzeugt, nimmt der Bild-MCP das Minimum.";
    } else if (p.type === "integer" || p.type === "number") { f = el("input"); f.type = "number"; f.step = p.type === "integer" ? "1" : "any"; f.placeholder = p.description || ""; }
    else { f = el("input"); f.placeholder = p.description || ""; }
    if (k === "seed") f.placeholder = "leer = zufällig";
    f.dataset.field = k; f.dataset.type = p.type || "string";
    if (keep[k]) f.value = keep[k];
    l.append(f); target.append(l);
  }
  if (moreFields.children.length) z.append(more);
  if (typeof cardsToolChanged === "function") cardsToolChanged();
}

function activeDropField() { return state.dropField || "image"; }
const DROP_HINT = "Bild hierher ziehen, Strg+V oder klicken";

/** Eingabebild wieder herausnehmen. */
function clearImageInput(field) {
  delete state.imageInputs[field];
  const zone = document.querySelector(`.dropZone[data-field="${field}"]`);
  if (zone) zone.textContent = DROP_HINT;
}

async function setImageInput(field, file) {
  const zone = document.querySelector(`.dropZone[data-field="${field}"]`);
  if (!zone) { toast("Dieses Werkzeug nimmt kein Eingabebild."); return; }
  try {
    const a = await readFile(file);
    state.imageInputs[field] = a;
    zone.innerHTML = ""; const img = el("img"); img.src = a.preview;
    // kein <button>: das umgebende <label> würde jeden Klick auf das Feld an ihn weiterreichen
    const x = el("span", "dropClear", "× Bild entfernen"); x.setAttribute("role", "button"); x.tabIndex = 0;
    x.onclick = (e) => { e.preventDefault(); e.stopPropagation(); clearImageInput(field); };
    x.onkeydown = (e) => { if (e.key === "Enter" || e.key === " ") x.onclick(e); };
    zone.append(img, el("span", null, a.name + " – klicken zum Ändern"), x);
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
  for (const p of w?.schema?.required || []) if (!(p in args) && !state.imageInputs[p]) { toast(p === "prompt" ? "Bitte Karten wählen oder eigenen Text schreiben." : `Bitte „${FIELD_LABELS[p] || p}“ ausfüllen.`); return; }
  const images = {}; for (const [k, a] of Object.entries(state.imageInputs)) images[k] = { name: a.name, data: a.data };
  state.imageBusy = true; $("#imageRun").textContent = "■ Abbrechen"; $("#imageStatus").textContent = "läuft … (lädt ggf. erst ComfyUI)";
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
  if (!list.length) { g.append(el("p", "muted", "Noch keine Bilder. Rechts Werkzeug wählen, Karten antippen oder Prompt schreiben, „Erzeugen“.")); return; }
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
    setupImage(img, b.original, [["🗑 Aus Galerie löschen", () => post({ type: "deleteFromGallery", url: b.url })]]);
    f.dataset.url = b.url;
    // vor den Handlern des Bildes (capture): Mehrfachauswahl wie unter „ComfyUI Bilder“
    f.addEventListener("click", (e) => clickGalleryImage(e, b.url), true);
    f.addEventListener("contextmenu", (e) => galleryMenu(e, b.url), true);
    f.append(img, el("figcaption", null, (b.prompt || b.tool || "") + (b.time ? " · " + new Date(b.time).toLocaleString("de-DE", { dateStyle: "short", timeStyle: "short" }) : "")));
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
    [`📎 ${n} Bilder an den Chat anhängen`, () => { showTab("chatView"); post({ type: "galleryAction", action: "attach", urls }); }],
    [`💾 ${n} Bilder speichern in …`, () => post({ type: "galleryAction", action: "save", urls })],
    null,
    [`🗑 ${n} Bilder aus der Galerie löschen`, () => deleteGallery(urls)],
  ]);
}

function deleteGallery(urls) {
  if (!urls.length) return;
  const what = urls.length === 1 ? "Das Bild" : `${urls.length} Bilder`;
  if (!confirm(`${what} aus der Galerie löschen? Die Originale auf dem PC kommen in den Papierkorb.`)) return;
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
    if (!b.classList.contains("confirm")) { b.classList.add("confirm"); b.textContent = "Wirklich?"; setTimeout(() => { b.classList.remove("confirm"); b.textContent = text; }, 4000); return; }
    action();
  };
  return b;
}

/** Modellauswahl füllen; empty = Text der Option mit leerem Wert (z. B. „Wie der Chat“). Unbekannte Werte bleiben sichtbar. */
function fillModelSelect(s, value, empty) {
  s.innerHTML = "";
  if (empty) { const o = el("option", null, empty); o.value = ""; s.append(o); }
  for (const m of state.models) { const o = el("option", null, m.name + (m.context ? " · " + shortContext(m.context) : "")); o.value = m.id; s.append(o); }
  if (value && !state.models.some((m) => m.id === value)) { const o = el("option", null, value + " (nicht verfügbar)"); o.value = value; s.append(o); }
  s.value = value || (empty ? "" : state.models[0]?.id || "");
  const tip = () => s.title = s.selectedOptions[0]?.textContent || ""; tip(); s.onchange = tip;   // gekürzter Name: vollständig als Tooltip
}

// ------------------------------------------------------------------ Zentrale

const HUB_FIELDS = { work: "#settingsWorkFolder", private: "#settingsPrivateFolder" };

/** Zentralen Work und Privat: Ordner, ob es ihn und die AGENTS.md gibt. */
function showCentral(m) {
  state.central = m;
  for (const b of document.querySelectorAll(".hubBlock")) {
    const h = m[b.dataset.hub];
    const z = b.querySelector(".hubStatus"); z.innerHTML = "";
    const where = h.isDefault ? `Standard im Datenordner: ${h.root}` : h.root;
    z.append(el("span", null, (h.exists ? "📂 " : "📁 ") + where + (h.exists ? "" : " – wird beim ersten Chat angelegt")), el("br"),
             el("span", null, h.hasEntry ? "✔ AGENTS.md vorhanden – sie geht jedem Chat dieses Bereichs mit." : "AGENTS.md fehlt noch – die KI bietet im nächsten Chat dieses Bereichs an, sie mit dir einzurichten."));
    b.querySelector(".hubSetup").textContent = h.hasEntry ? "AGENTS.md anpassen …" : "AGENTS.md einrichten …";
  }
  $("#settingsSharedSkillsFolder").title = m.sharedSkillsRoot;
}
for (const b of document.querySelectorAll(".hubBlock")) {
  const hub = b.dataset.hub;
  b.querySelector(".hubPick").onclick = () => post({ type: "pickFolder", purpose: hub });
  b.querySelector(".hubOpen").onclick = () => post({ type: "centralOpen", hub });
  b.querySelector(".hubSetup").onclick = () => {
    if ($(HUB_FIELDS[hub]).value.trim() !== (state.central?.[hub].folder || "")) { toast("Bitte erst „Speichern & verbinden“ – der Ordner der Zentrale wurde geändert."); return; }
    startAgentsSetup(null, hub);
  };
}
$("#sharedSkillsPick").onclick = () => post({ type: "pickFolder", purpose: "sharedSkills" });

/**
 * Knopf „AGENTS.md einrichten/anpassen“: neuer Chat (im Projekt bzw. ohne), darin die Bitte an die KI, den eingebauten
 * Skill zu nutzen. Gesendet wird, sobald der neue Chat da ist (case "chat").
 */
function startAgentsSetup(project, hub) {
  if (state.busy) { toast("Bitte warten, bis die Antwort fertig ist."); return; }
  const has = project ? project.hasEntry : state.central?.[hub].hasEntry;
  const where = project ? `des Projekts „${project.name}“ (Projekt/AGENTS.md)` : `der Zentrale ${hubLabel(hub)} (${hub}/AGENTS.md)`;
  state.pendingSend = `Ich möchte die AGENTS.md ${where} ${has ? "anpassen" : "einrichten"}. Nutze dazu den Skill „AGENTS.md einrichten“.`;
  if (!$("#settings").hidden) $("#settingsCancel").click();
  $("#projectDialog").hidden = true; projectEdit = null;
  showTab("chatView");
  post(project ? { type: "newChat", projectId: project.id } : { type: "newChat", hub });
}

// ------------------------------------------------------------------ Ordner (Einstellungen und Eingabeleiste)

const MODES = [["askChanges", "Fragt bei Erstellen, Schreiben, Löschen und Befehlen"], ["askDelete", "Fragt nur bei Löschen und Befehlen"],
               ["askCommands", "Fragt nur bei Befehlen"], ["yolo", "YOLO – fragt nie"]];

function showLocations() {
  const z = $("#locationList"); z.innerHTML = "";
  for (const l of state.locations) {
    const e = el("div", "entry");
    const info = el("div", "info");
    info.append(el("span", null, "📁 " + l.name), el("span", "small " + (l.exists ? "muted" : "missing"), l.path + (l.exists ? "" : " – nicht gefunden")));
    e.append(info, confirmButton("Entfernen", "btn flat", () => post({ type: "locationDelete", id: l.id })));
    z.append(e);
  }
  if (!state.locations.length) z.append(el("div", "muted small", "Noch kein Ordner freigegeben."));
  // Freigaben auf entfernte Orte fallen weg
  state.chat.folders = state.chat.folders.filter((f) => state.locations.some((l) => l.id === f.locationId));
  showFolderButton();
  if (!$("#folderPanel").hidden) showFolderPanel();
}
$("#locationPick").onclick = () => post({ type: "pickFolder" });
$("#locationAdd").onclick = () => {
  const path = $("#locationPath").value.trim();
  if (!path) { toast("Bitte einen Pfad angeben oder „Durchsuchen …“."); return; }
  post({ type: "locationSave", location: { name: $("#locationName").value.trim(), path } });
  $("#locationName").value = ""; $("#locationPath").value = "";
};

function showFolderButton() {
  const n = state.chat.folders.length;
  const b = $("#folderButton");
  b.textContent = n ? `📁 ${n} Ordner` : "📁 Ordner";
  b.classList.toggle("on", n > 0 || state.chat.commands);
  b.title = !n && state.chat.commands ? "Keine Ordner freigegeben · Befehle im Terminal erlaubt"
          : n ? "Freigegeben: " + state.chat.folders.map((f) => (state.locations.find((l) => l.id === f.locationId)?.name || "?") + (f.write ? " (Vollzugriff)" : " (nur lesen)")).join(", ")
              + " · " + (MODES.find((x) => x[0] === state.chat.mode)?.[1] || "") + (state.chat.commands ? " · Befehle erlaubt" : "")
              : "Ordner, auf die die KI in diesem Chat zugreifen darf";
  foldersChanged();
}

/** Auswahl je Chat: Orte anhaken (Nur lesen / Vollzugriff), Rückfrage-Modus, Befehle. */
function showFolderPanel() {
  const z = $("#folderPanel"); z.innerHTML = "";
  z.append(el("h4", null, "Ordner für diesen Chat"));
  if (!state.locations.length) {
    const b = el("button", "btn", "Ordner in den Einstellungen anlegen …");
    b.onclick = () => { z.hidden = true; openSettings(); showSettingsPage("settingsFolders"); };
    z.append(el("div", "muted small", "Noch keine Ordner freigegeben."), b);
  }
  for (const l of state.locations) {
    const grant = state.chat.folders.find((f) => f.locationId === l.id);
    const row = el("div", "folderRow");
    const check = el("input"); check.type = "checkbox"; check.checked = !!grant;
    const access = el("select");
    for (const [v, t] of [["read", "Nur lesen"], ["write", "Vollzugriff"]]) { const o = el("option", null, t); o.value = v; access.append(o); }
    access.value = grant?.write ? "write" : "read"; access.disabled = !grant;
    const name = el("span", "name", l.name); name.title = l.path;
    const update = () => {
      state.chat.folders = state.chat.folders.filter((f) => f.locationId !== l.id);
      if (check.checked) state.chat.folders.push({ locationId: l.id, write: access.value === "write" });
      access.disabled = !check.checked; showFolderButton();
    };
    check.onchange = update; access.onchange = update;
    row.append(check, name, el("span", "muted small", l.exists ? "" : "fehlt"), access);
    z.append(row);
  }
  z.append(el("h4", null, "Rückfrage"));
  const mode = el("select");
  for (const [v, t] of MODES) { const o = el("option", null, t); o.value = v; mode.append(o); }
  mode.value = state.chat.mode; mode.onchange = () => { state.chat.mode = mode.value; showFolderButton(); };
  z.append(mode);
  const label = el("label");
  const commands = el("input"); commands.type = "checkbox"; commands.checked = state.chat.commands;
  commands.onchange = () => { state.chat.commands = commands.checked; showFolderButton(); };
  label.append(commands, document.createTextNode(navigator.userAgent.includes("Windows") ? " Befehle im Terminal erlauben (PowerShell, cmd, Python …)" : " Befehle im Terminal erlauben (bash, Python …)"));
  z.append(label, el("div", "muted small", "Befehle laufen in einem Ordner mit Vollzugriff (ohne Freigabe im Benutzerordner), können aber auf den ganzen PC zugreifen – außer im YOLO-Modus fragt der Chat vor jedem Befehl. Gelöschtes kommt in den Papierkorb. Gilt ab der nächsten Nachricht und wird mit dem Chat gespeichert."));
}
$("#folderButton").onclick = (e) => { e.stopPropagation(); const z = $("#folderPanel"); if (z.hidden) { showFolderPanel(); z.hidden = false; } else z.hidden = true; };
document.addEventListener("click", (e) => { if (!$("#folderPanel").hidden && !e.target.closest("#folderPanel") && !e.target.closest("#folderButton")) $("#folderPanel").hidden = true; });

// ------------------------------------------------------------------ Rückfragen der KI (Dateien, Befehle)

function showConfirm(m) {
  $("#welcome")?.remove();
  const card = el("div", "confirmCard"); card.dataset.id = m.id;
  card.append(el("div", "title", "❓ " + m.title));
  if (m.change) card.append(changeView(m.change, true));
  else if (m.detail) card.append(el("pre", null, m.detail));
  const bar = el("div", "bar");
  if (m.change && (m.change.before != null || m.change.after != null)) {
    const big = el("button", "btn flat", "Größer anzeigen"); big.onclick = () => openChange(m.change);
    bar.append(big, el("span", "spacer"));
  }
  const no = el("button", "btn", "Ablehnen"), yes = el("button", "btn accent", "Erlauben");
  const answer = (allow) => { post({ type: "confirmAnswer", id: m.id, allow }); card.remove(); };
  no.onclick = () => answer(false); yes.onclick = () => answer(true);
  bar.append(no, yes); card.append(bar);
  $("#messages").append(card); scrollDown(true);
  yes.focus();
}

/** Hinweis auf eine veraltete WebView2-Laufzeit (einmal je Start), über der Eingabe, damit ein neuer Chat ihn nicht wegräumt. */
function showEngineWarning(m) {
  $("#engineWarning")?.remove();
  const card = el("div", "confirmCard"); card.id = "engineWarning";
  card.append(el("div", "title", "⚠️ WebView2 veraltet"), el("p", null, m.text), el("pre", null, m.command));
  const bar = el("div", "bar"), copy = el("button", "btn", "Befehl kopieren"), ok = el("button", "btn accent", "Verstanden");
  copy.onclick = () => { post({ type: "copyText", text: m.command }); toast("Befehl kopiert."); };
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
  head.append(el("span", "title", "❓ Rückfrage"));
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
    if (q.multiSelect) top.append(el("span", "askHint", "mehrere möglich"));
    box.append(top);
    const list = el("div", "askOptions");
    for (const o of q.options) {
      const b = el("button", "askOption"); b.type = "button"; b.dataset.label = o.label;
      b.setAttribute("role", q.multiSelect ? "checkbox" : "radio"); b.setAttribute("aria-checked", "false");
      const label = el("span", "askLabel", o.label);
      if (o.recommended) label.append(el("span", "askRecommended", "Empfohlen"));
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
    const other = el("input", "askOther"); other.type = "text"; other.placeholder = "Eigene Antwort …";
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
        const t = el("button", "ctl toggle askTab" + (i === page ? " on" : "") + (answered(i) ? " done" : ""), (answered(i) ? "✓ " : "") + (q.header || "Frage " + (i + 1)));
        t.type = "button"; t.title = q.question; t.onclick = () => show(i);
        tabs.append(t);
      });
      const s = el("button", "ctl toggle askTab" + (page === qs.length ? " on" : ""), "Absenden"); s.type = "button"; s.onclick = () => show(qs.length);
      tabs.append(s);
      review.innerHTML = "";
      review.append(el("div", "askText", ready() ? "Deine Antworten:" : "Noch nicht alles beantwortet:"));
      qs.forEach((q, i) => {
        const r = el("button", "askReviewRow" + (answered(i) ? "" : " missing")); r.type = "button"; r.onclick = () => show(i);
        const p = picks[i];
        const a = [...p.selected, ...(p.other.trim() ? ["„" + p.other.trim() + "“"] : [])].join(", ");
        r.append(el("span", "askReviewQ", q.question), el("span", "askReviewA", a || "– offen –"));
        review.append(r);
      });
    }
    // Leiste je Seite
    bar.innerHTML = "";
    // Knöpfe wie in der Eingabezeile: .ctl, Hauptknopf .ctl.accent
    const skip = el("button", "ctl toggle", "Überspringen"); skip.onclick = () => done({ skipped: true });
    bar.append(skip, el("span", "spacer"));
    if (many && page > 0) { const back = el("button", "ctl toggle", "← Zurück"); back.onclick = () => show(page - 1); bar.append(back); }
    if (!many || page === qs.length) {
      const send = el("button", "ctl accent", "Antworten"); send.disabled = !ready(); send.onclick = submit; bar.append(send);
    } else {
      const go = el("button", "ctl accent", "Weiter →"); go.disabled = !answered(page); go.onclick = next; bar.append(go);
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

/** Projekte stehen in der Chatliste (Abschnitt „Projekte“). */
function showProjects() { if (state.chatList) showChatList(state.chatList); }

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

let projectEdit = null;
function openProject(p) {
  projectEdit = p ? { id: p.id, folders: structuredClone(p.folders) } : { id: null, folders: [] };
  $("#projectName").value = p?.name || ""; $("#projectPath").value = p?.path || "";
  // Bereich: fest, sobald das Projekt Chats hat
  const used = !!p && (state.chatList || []).some((c) => c.projectId === p.id);
  $("#projectHub").value = p ? p.hub : "anonymous"; $("#projectHub").disabled = used;
  $("#projectHub").title = used ? "Das Projekt hat schon Chats – der Bereich bleibt fest." : "";
  fillProjectDialog();
  $("#projectDialog").hidden = false; $("#projectName").focus();
}

/** Teile des Projektdialogs, die vom gespeicherten Projekt abhängen (Ordner-Vorgaben, Zustand des Ordners). */
function fillProjectDialog() {
  const p = state.projects.find((x) => x.id === projectEdit.id);
  $("#projectTitle").textContent = projectEdit.id ? "Projekt bearbeiten" : "Neues Projekt";
  $("#projectDelete").hidden = !projectEdit.id;
  // Ordner-Vorgaben
  const f = $("#projectFolders"); f.innerHTML = "";
  for (const l of state.locations) {
    const grant = projectEdit.folders.find((x) => x.locationId === l.id);
    const e = el("div", "entry");
    const check = el("input"); check.type = "checkbox"; check.checked = !!grant;
    const access = el("select");
    for (const [v, t] of [["read", "Nur lesen"], ["write", "Vollzugriff"]]) { const o = el("option", null, t); o.value = v; access.append(o); }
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
  if (!state.locations.length) f.append(el("div", "muted small", "Keine Ordner freigegeben (Einstellungen → Ordner)."));
  $("#projectStatus").textContent = !p ? "Der Ordner bleibt deiner: Der Chat merkt sich nur den Pfad. Seine AGENTS.md geht jedem Chat im Projekt mit."
    : !p.exists ? "⚠ Ordner nicht gefunden." : p.hasEntry ? "✔ AGENTS.md vorhanden." : "AGENTS.md fehlt noch – die KI bietet im nächsten Chat an, sie mit dir einzurichten.";
  // erst für ein gespeichertes Projekt mit vorhandenem Ordner
  $("#projectSetup").hidden = !p || !p.exists;
  $("#projectSetup").textContent = p?.hasEntry ? "AGENTS.md anpassen …" : "AGENTS.md einrichten …";
}
const fileSize = (b) => b < 1024 ? b + " B" : b < 1048576 ? (b / 1024).toFixed(1) + " KB" : (b / 1048576).toFixed(1) + " MB";

$("#projectPick").onclick = () => post({ type: "pickFolder", purpose: "project" });
$("#projectSetup").onclick = () => { const p = state.projects.find((x) => x.id === projectEdit?.id); if (p) startAgentsSetup(p); };
$("#projectCancel").onclick = () => { $("#projectDialog").hidden = true; projectEdit = null; };
/** „Projekt löschen …“: Rückfrage mit Wahl – Chats behalten (wandern in den Bereich des Projekts) oder samt Chats löschen. */
$("#projectDelete").onclick = () => {
  const p = state.projects.find((x) => x.id === projectEdit?.id); if (!p) return;
  const n = (state.chatList || []).filter((c) => c.projectId === p.id).length;
  $("#projectDeleteTitle").textContent = `Projekt „${p.name}“ löschen?`;
  $("#projectDeleteText").textContent = "Der Projektordner und freigegebene Ordner bleiben unangetastet. " + (n === 0
    ? "Das Projekt hat keine Chats."
    : `Das Projekt hat ${n === 1 ? "einen Chat" : n + " Chats"}. „Chats behalten“: ${n === 1 ? "er steht" : "sie stehen"} danach unter ${hubLabel(p.hub)}. „Samt Chats löschen“: ${n === 1 ? "er wird" : "sie werden"} mit Anhängen und Ausgabe endgültig gelöscht.`);
  $("#projectDeleteKeep").hidden = n === 0;
  $("#projectDeleteAll").textContent = n === 0 ? "Projekt löschen" : n === 1 ? "Samt Chat löschen" : `Samt ${n} Chats löschen`;
  $("#projectDeleteDialog").hidden = false;
};
function projectDeleteDone(type) {
  post({ type, id: projectEdit.id });
  $("#projectDeleteDialog").hidden = true; $("#projectDialog").hidden = true; projectEdit = null;
}
$("#projectDeleteCancel").onclick = () => $("#projectDeleteDialog").hidden = true;
$("#projectDeleteKeep").onclick = () => projectDeleteDone("projectDelete");
$("#projectDeleteAll").onclick = () => projectDeleteDone("projectDeleteAll");
$("#projectSave").onclick = () => {
  if (!$("#projectPath").value.trim()) { toast("Bitte den Projektordner angeben oder „Durchsuchen …“."); $("#projectPath").focus(); return; }
  post({ type: "projectSave", project: { id: projectEdit.id, name: $("#projectName").value.trim(), path: $("#projectPath").value.trim(),
    hub: $("#projectHub").value, folders: projectEdit.folders } });
  $("#projectDialog").hidden = true; projectEdit = null;
};

// ------------------------------------------------------------------ Skills

const SKILL_ICONS = { work: "💼 ", private: "🏠 " };
function showSkills() {
  const z = $("#skillList"); z.innerHTML = "";
  for (const k of state.skills) {
    const e = el("div", "entry");
    const on = el("input"); on.type = "checkbox"; on.checked = k.enabled; on.title = "Eingeschaltet";
    on.onchange = () => post({ type: "skillToggle", id: k.id, enabled: on.checked });
    const info = el("div", "info");
    info.append(el("span", null, k.name), el("span", "muted small", (k.description || "—") + (k.files > 0 ? ` · ${k.files} weitere Datei(en)` : "") + ` · ${SKILL_ICONS[k.scope] || ""}${k.source}`));
    info.title = k.folderPath;
    const edit = el("button", "btn flat", k.editable ? "Bearbeiten …" : "Ansehen …"); edit.onclick = () => openSkill(k);
    e.append(on, info, edit);
    z.append(e);
  }
  if (!state.skills.length) z.append(el("div", "muted small", "Noch keine Skills. Lege einen an, übernimm einen Ordner mit SKILL.md oder lege Skills in .agents\\skills bzw. .claude\\skills ab."));
}

let skillEdit = null;
function openSkill(k) {
  skillEdit = k;
  // Skills aus Benutzerordner (andere Tools) und eingebaute nur ansehen; ändern lassen sich allgemeine, Work und Privat
  const readOnly = !!k && !k.editable;
  $("#skillTitle").textContent = !k ? "Skill anlegen" : readOnly ? `Skill (${k.source}, nur ansehen)` : "Skill bearbeiten";
  $("#skillName").value = k?.name || ""; $("#skillDescription").value = k?.description || ""; $("#skillBody").value = k?.body || "";
  for (const f of ["#skillName", "#skillDescription", "#skillBody"]) $(f).readOnly = readOnly;
  $("#skillFilesHint").textContent = k
    ? `Ordner: ${k.folderPath}` + (k.files > 0 ? ` – dazu ${k.files} weitere Datei(en) (Vorlagen, Beispiele), die die KI bei Bedarf liest.` : readOnly ? "" : " – weitere Dateien (Vorlagen, Beispiele) kannst du dort ablegen.")
    : `Art: ${$("#skillScope").selectedOptions[0].textContent} – kommt nach ${state.skillsFolders[$("#skillScope").value]}. Weitere Dateien (Vorlagen, Beispiele) kannst du nach dem Speichern dort ablegen.`;
  $("#skillSave").hidden = readOnly;
  $("#skillDelete").hidden = !k || readOnly; $("#skillDelete").textContent = "Löschen"; $("#skillDelete").classList.remove("confirm");
  $("#skillDialog").hidden = false; $("#skillName").focus();
}
$("#skillAdd").onclick = () => openSkill(null);
$("#skillImport").onclick = () => post({ type: "skillImport", scope: $("#skillScope").value });
$("#skillsOpenFolder").onclick = () => post({ type: "skillsOpenFolder", scope: $("#skillScope").value });
$("#skillCancel").onclick = () => $("#skillDialog").hidden = true;
$("#skillDelete").onclick = () => {
  const b = $("#skillDelete");
  if (!b.classList.contains("confirm")) { b.classList.add("confirm"); b.textContent = "Wirklich löschen (Papierkorb)?"; return; }
  post({ type: "skillDelete", id: skillEdit.id, scope: skillEdit.scope }); $("#skillDialog").hidden = true;
};
$("#skillSave").onclick = () => {
  if (!$("#skillName").value.trim()) { toast("Bitte einen Namen angeben."); $("#skillName").focus(); return; }
  if (!$("#skillDescription").value.trim()) { toast("Bitte eine Beschreibung angeben – danach wählt die KI den Skill aus."); $("#skillDescription").focus(); return; }
  post({ type: "skillSave", id: skillEdit?.id || null, scope: skillEdit?.scope || $("#skillScope").value, name: $("#skillName").value.trim(), description: $("#skillDescription").value.trim(), body: $("#skillBody").value });
  $("#skillDialog").hidden = true;
};

// ------------------------------------------------------------------ Dateibereich (rechts)

const CHANGE_KINDS = {
  create: ["➕", "angelegt"], write: ["✎", "geändert"], folder: ["📁", "Ordner angelegt"], move: ["↪", "verschoben"],
  delete: ["🗑", "gelöscht"], command: ["⌘", "Befehl"], browser: ["🖥", "Browser"],
};

function setFilePanel(show) {
  files.wanted = show;
  $("#filePanel").hidden = !show || $("#chatView").hidden;
  fitLayout();
  $("#filesButton").classList.toggle("on", show);
  $("#filePanelOpen").hidden = show;
  if (show) refreshFilePanel();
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
}

// ---------------- Größen: Seitenleiste (ein-/ausklappen, Breite), Dateibereich (Breite, Höhe der Liste); gemerkt
const CHAT_MIN = 640, SIDEBAR_MIN = 200, SIDEBAR_MAX = 420, PANEL_MIN = 300;
const stored = (key) => { try { return localStorage.getItem(key); } catch { return null; } };
const store = (key, value) => { try { localStorage.setItem(key, String(value)); } catch { } };
const sidebarWidth = () => $("#sidebar").getBoundingClientRect().width;

/**
 * Mindestbreite des Chats: alle Knöpfe der Eingabeleiste in einer Zeile (Knöpfe + Abstände + Innenabstand und Rand der
 * Eingabe + 44 px Rand), mindestens CHAT_MIN. Ohne sichtbaren Chat (Reiter „Bilder“) CHAT_MIN.
 */
function chatMin() {
  const bar = $("#composer .bar.actions");
  if ($("#chatView").hidden || !bar) return CHAT_MIN;
  const items = [...bar.children].filter((e) => !e.classList.contains("spacer") && e.getClientRects().length);
  const gap = parseFloat(getComputedStyle(bar).columnGap) || 0, c = getComputedStyle($("#composer"));
  const need = items.reduce((sum, e) => sum + e.getBoundingClientRect().width, 0) + gap * items.length
    + parseFloat(c.paddingLeft) + parseFloat(c.paddingRight) + parseFloat(c.borderLeftWidth) + parseFloat(c.borderRightWidth) + 44;
  return Math.max(CHAT_MIN, Math.ceil(need));
}

/** Dateibereich höchstens so breit, dass der Chat seine Mindestbreite (chatMin) behält. */
function fitPanel(width) {
  const max = Math.max(PANEL_MIN, innerWidth - sidebarWidth() - chatMin());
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
  const panelOpen = !$("#filePanel").hidden;
  if (panelOpen) fitPanel();
  const width = Math.ceil(sidebarWidth() + chatMin() + (panelOpen ? PANEL_MIN : 0)), scale = devicePixelRatio || 1;
  if (`${width}/${scale}` === reportedMinWidth) return;
  reportedMinWidth = `${width}/${scale}`;
  post({ type: "minWidth", width, scale });
}
function setSidebarWidth(w) { $("#sidebar").style.width = Math.max(SIDEBAR_MIN, Math.min(SIDEBAR_MAX, w)) + "px"; }
function setSidebarCollapsed(collapsed) {
  $("#sidebar").classList.toggle("collapsed", collapsed);
  $("#sidebarToggle").title = (collapsed ? "Seitenleiste ausklappen" : "Seitenleiste einklappen") + " (Strg+B)";
  $("#sidebarHandle").classList.toggle("right", collapsed); $("#sidebarHandle").classList.toggle("left", !collapsed);
  $("#sidebarHandle").title = $("#sidebarToggle").title;
  store("sidebarCollapsed", collapsed ? 1 : 0);
  fitLayout();
}
$("#sidebarToggle").onclick = () => setSidebarCollapsed(!$("#sidebar").classList.contains("collapsed"));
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
    const room = innerWidth - chatMin() - ($("#filePanel").hidden ? 0 : PANEL_MIN);
    setSidebarWidth(Math.min(ev.clientX, Math.max(sidebarWidth(), room)));
    fitLayout();
  },
  () => store("sidebarWidth", Math.round(sidebarWidth())));
$("#filePanelResize").onmousedown = (e) => drag(e, false,
  (ev) => fitPanel(innerWidth - ev.clientX),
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
}

let foldersTimer = null;
function foldersChanged() { clearTimeout(foldersTimer); foldersTimer = setTimeout(() => { if (!$("#filePanel").hidden) loadFolder("", $("#fileTree")); }, 400); }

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
  if (!m.path && !m.entries.length) { z.append(el("div", "muted small", "Für diesen Chat ist kein Ordner freigegeben – „📁 Ordner“ in der Eingabeleiste.")); return; }
  if (!m.entries.length) { z.append(el("div", "muted small", "leer")); return; }
  for (const e of m.entries) {
    const row = el("div", "treeRow"); row.dataset.path = e.path;
    const twisty = el("span", "twisty", e.folder && !e.link ? "▸" : "");
    const name = el("span", "name", (e.folder ? "📁 " : fileIcon(e.name) + " ") + e.name + (e.link ? " ↪" : ""));
    row.title = e.path + (e.link ? " (Verknüpfung)" : "");
    row.append(twisty, name);
    if (!e.folder) row.append(el("span", "size", formatSize(e.size)));
    row.oncontextmenu = (ev) => { ev.preventDefault(); treeMenu(ev, e, row); };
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
      row.classList.add("fresh"); row.title += " – von der KI erzeugt";
      if (files.scrollTo === e.path) { files.scrollTo = null; requestAnimationFrame(() => row.scrollIntoView({ block: "nearest" })); }
    }
  }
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
  if (!e.path.includes("/")) { $("#contextMenu").hidden = true; return; }   // der freigegebene Ort selbst
  const entries = [];
  if (!e.folder) {
    entries.push(
      ["📎 Als Anhang an den Chat", () => post(fileMessage("fileAttach", { path: e.path }))],
      ["💾 Speichern unter …", () => post(fileMessage("fileSaveAs", { path: e.path }))],
      ["🖨 Drucken …", () => withOpenFile(e.path, printView)],
    );
    if (CAN_CAPTURE) entries.push(
      ["📷 Screenshot kopieren", () => withOpenFile(e.path, () => captureView("copy"))],
      ["📷 Screenshot speichern unter …", () => withOpenFile(e.path, () => captureView("save"))],
    );
    entries.push(null);
  }
  entries.push(
    ["✎ Umbenennen", () => renameTreeEntry(e, row)],
    ["⧉ Duplizieren", () => post(fileMessage("fileDuplicate", { path: e.path }))],
    ["🗑 Löschen", () => {
      const q = e.folder ? `Ordner „${e.name}“ samt Inhalt in den Papierkorb verschieben?` : `„${e.name}“ in den Papierkorb verschieben?`;
      if (confirm(q)) post(fileMessage("fileDelete", { path: e.path }));
    }],
  );
  showMenu(ev.clientX, ev.clientY, entries);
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
  if (!m.error && m.action === "rename") {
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
  if (body.querySelector("iframe")) { toast("PDF: über das Drucker-Symbol in der PDF-Ansicht drucken.", 4000); return; }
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
  document.documentElement.dataset.theme = "light"; $("#codeDark").disabled = true; $("#codeLight").disabled = false;
});
addEventListener("afterprint", () => {
  $("#printArea")?.remove();
  if (!printView.theme) return;
  const dark = printView.theme === "dark"; printView.theme = null;
  document.documentElement.dataset.theme = dark ? "dark" : "light"; $("#codeDark").disabled = !dark; $("#codeLight").disabled = dark;
});

/** Bild des sichtbaren Teils der Ansicht: in die Zwischenablage (copy) oder als PNG speichern (save). Nur Windows. */
function captureView(mode) {
  if ($("#fileViewer").hidden) return;
  // erst das Menü verschwinden lassen
  requestAnimationFrame(() => requestAnimationFrame(() => {
    const b = $("#viewerBody").getBoundingClientRect();
    post({ type: "capture", mode, x: b.left, y: b.top, width: b.width, height: b.height, viewWidth: innerWidth, name: files.open?.name || "Ansicht" });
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
    s.onload = () => { try { ok(window.module$build$asciidoctor_browser.default()); } catch (e) { fail(e); } };
    s.onerror = () => fail(new Error("Asciidoctor.js nicht gefunden"));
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
      ? (await loadAsciidoctor()).convert(text, { safe: "secure", standalone: false, attributes: ASCIIDOC_ATTRIBUTES })
      : marked.parse(text, { breaks: false });   // wie GitHub: einzelne Zeilenumbrüche bleiben Fließtext
  } catch (e) { target.textContent = "Darstellung nicht möglich: " + e.message; return; }
  holdRelativeImages = true;
  // SANITIZE_NAMED_PROPS: IDs bekommen „user-content-“ davor (wie bei GitHub) und stoßen nicht mit denen der Oberfläche zusammen
  try { target.innerHTML = DOMPurify.sanitize(html, { SANITIZE_NAMED_PROPS: true }); }
  finally { holdRelativeImages = false; }
  decorateCode(target, true);
  files.images.clear();
  for (const img of target.querySelectorAll("img[data-src]")) {
    if (file.source !== "folder") { img.replaceWith(el("span", "muted small", `[Bild: ${img.dataset.src}]`)); continue; }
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
  else img.replaceWith(el("span", "muted small", `[Bild nicht gefunden: ${img.dataset.src}]`));
}

/** Umschalter „Ansicht“/„Text“ (bzw. „Tabelle“/„Text“): view zeigt render(), Text ist der Editor; Bearbeiten geht im Text. */
function switchableView(open, view, render, label, actions) {
  const wrap = el("div", "codeEditor"); wrap.append(view, open.editor.root);
  const asView = el("button", "btn flat small", label), asText = el("button", "btn flat small", "Text");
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
  return confirm(`„${files.open.name}“ hat ungespeicherte Änderungen. Verwerfen?`);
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
  if (!files.wanted) setFilePanel(true);
  $("#viewerTitle").textContent = title; $("#viewerTitle").title = title;
  $("#viewerInfo").textContent = info || "";
  const a = $("#viewerActions"); a.innerHTML = ""; a.append(...actions);
  const b = $("#viewerBody"); b.innerHTML = ""; b.append(content);
  $("#fileViewer").hidden = false; $("#filePanel").classList.add("viewing");
}

function openFolderFile(path) {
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
  const external = el("button", "btn flat small", "↗"); external.title = "Mit Standardprogramm öffnen";
  // Pfad aus files.open: nach Umbenennen im Baum ist er schon der neue
  external.onclick = () => post({ type: "fileExternal", path: files.open?.path ?? m.path, folders: state.chat.folders });
  if (m.text == null) {
    files.open = { source: m.source, path: m.path, name: m.name };
    const title = m.source === "attachment" ? m.name : m.path;
    let actions = [external];
    if (m.source === "pcImage") {
      // Bild vom PC: kein Standardprogramm (liegt ggf. auf einem anderen Rechner), dafür anhängen
      const attach = el("button", "btn flat small", "📎 Anhängen"); attach.title = "Als Anhang an den Chat";
      attach.onclick = () => post({ type: "pcImageAction", action: "attach", path: m.path });
      actions = [attach];
    }
    showViewer(title, m.size + (m.preview?.modified ? " · " + m.preview.modified : ""), previewView(m.preview || { kind: "other" }), actions);
    if (m.source === "pcImage") {
      const im = $("#viewerBody img");
      if (im) { im.style.cursor = "zoom-in"; im.title = "Groß anzeigen (← → blättern)"; im.onclick = () => openPcLightbox(m); }
      if (lightboxPc && !$("#lightbox").hidden) showPcLightbox(m);
    }
    markOpenFile();
    runAfterOpen(m);
    return;
  }
  const open = { source: m.source, path: m.path, name: m.name, writable: !!m.writable, dirty: false };
  const save = el("button", "btn accent small", "Speichern"); save.hidden = true; save.title = "Speichern (Strg+S)";
  const edit = el("button", "btn flat small", "Bearbeiten"); edit.hidden = !open.writable;
  edit.title = "Bearbeiten (Strg+F suchen, Strg+H ersetzen, Tab/Umschalt+Tab ein-/ausrücken)";
  const findButton = el("button", "btn flat small", "🔍"); findButton.title = "Suchen (Strg+F)";
  const doSave = (text) => { save.disabled = true; post({ type: "fileSave", path: open.path, text, folders: state.chat.folders }); };
  open.editor = createEditor(m.text, langFor(m.name), {
    readOnly: true, onSave: doSave,
    onDirty: (d) => { open.dirty = d; save.disabled = !d; $("#viewerInfo").textContent = m.size + (d ? " · geändert" : ""); },
  });
  // Bearbeiten und Suchen gehen im Text (bei Dokumenten und Tabellen erst dorthin umschalten)
  // Abbrechen: Bearbeiten beenden, Ungespeichertes verwerfen (nach Rückfrage) – die Datei wird neu geladen
  const cancel = el("button", "btn flat small", "Abbrechen"); cancel.hidden = true; cancel.title = "Bearbeiten beenden, Änderungen verwerfen";
  cancel.onclick = () => {
    if (open.dirty && !confirm(`Änderungen an „${open.name}“ verwerfen?`)) return;
    open.dirty = false; files.open = null; openFolderFile(open.path);
  };
  edit.onclick = () => { open.showText?.(); open.editor.setReadOnly(false); edit.hidden = true; save.hidden = false; cancel.hidden = false; save.disabled = true; open.editor.focus(); };
  save.onclick = () => doSave(open.editor.text());
  findButton.onclick = () => { open.showText?.(); open.editor.find(!open.editor.root.querySelector("textarea").readOnly); };
  files.open = open;
  const info = m.size + (m.source === "attachment" ? " · Anhang" : open.writable ? "" : " · nur lesen");
  let content = open.editor.root;
  const actions = [findButton, edit, cancel, save, external];
  // CSV/TSV: Tabelle oder Text; Markdown/AsciiDoc: fertige Ansicht oder Text
  const kind = docKind(m.name);
  if (kind) {
    const view = el("div", "docView content");
    content = switchableView(open, view, () => documentView(view, open.editor.text(), kind, open), "Ansicht", actions);
  } else if (/[.](csv|tsv)$/i.test(m.name)) {
    const table = el("div", "filePreview");
    content = switchableView(open, table, () => { table.innerHTML = ""; table.append(dataTable(parseCsv(open.editor.text()))); }, "Tabelle", actions);
  }
  showViewer(m.source === "attachment" ? m.name : m.path, info, content, actions);
  open.saveButton = save;
  markOpenFile();
  runAfterOpen(m);
}

function fileSaved(m) {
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
    if (sheets.length) show(0); else holder.append(el("div", "info", "Keine Tabellenblätter gefunden."));
  } else if (p.kind === "document") box.append(el("div", "docText", p.text || "(kein Text)"));
  else box.append(el("div", "info", "Keine Vorschau für diese Datei. Mit „↗“ öffnest du sie im Standardprogramm."));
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
  if (c.kind === "move") info(`<b>${escapeHtml(c.path)}</b> → <b>${escapeHtml(c.target || "")}</b>${c.detail ? " (" + escapeHtml(c.detail) + ")" : ""}`);
  else if (c.kind === "browser") info(`<b>${escapeHtml(c.path)}</b>${c.detail ? " · " + escapeHtml(c.detail) : ""}`);
  else if (c.kind === "command") info(`in <b>${escapeHtml(c.path)}</b> · ${{ bash: "bash", cmd: "cmd" }[c.shell] || "PowerShell"}`);
  else if (c.detail) info(escapeHtml(c.detail));
  const limit = compact ? 400 : 0;
  if (c.kind === "write" && c.before != null && c.after != null) {
    const d = renderDiff(c.before, c.after, lang);
    const whole = renderCode(c.after, lang, limit); whole.hidden = true;
    const sw = el("div", "viewSwitch");
    const stat = el("span", "small diffStat"); stat.innerHTML = `<span class="plus">+${d.added}</span> <span class="minus">−${d.removed}</span>`;
    const bDiff = el("button", "btn flat small on", "Änderungen"), bWhole = el("button", "btn flat small", "Ganze Datei");
    bDiff.onclick = () => { d.element.hidden = false; whole.hidden = true; bDiff.classList.add("on"); bWhole.classList.remove("on"); };
    bWhole.onclick = () => { d.element.hidden = true; whole.hidden = false; bWhole.classList.add("on"); bDiff.classList.remove("on"); };
    sw.append(bDiff, bWhole, stat);
    box.append(sw, d.element, whole);
  } else if ((c.kind === "create" || c.kind === "command") && c.after != null) box.append(renderCode(c.after, lang, limit));
  else if (c.kind === "browser" && c.after != null) box.append(renderCode(c.after, "plaintext", limit));
  else if (c.kind === "delete" && c.before != null) {
    if (compact) { const det = el("details"); det.append(el("summary", null, "Inhalt anzeigen"), renderCode(c.before, lang, limit)); box.append(det); }
    else box.append(renderCode(c.before, lang));
  }
  return box;
}

/** Änderung (aus „Geändert“ oder „Größer anzeigen“) im Dateibereich zeigen. */
function openChange(c) {
  if (!leaveOpenFile()) return;
  files.open = { source: "change", path: c.id };
  const [icon, label] = CHANGE_KINDS[c.kind] || ["•", c.kind];
  const actions = [];
  if ((c.kind === "write" || c.kind === "create") && state.chat.folders.length) {
    const current = el("button", "btn flat small", "Aktuelle Datei öffnen"); current.onclick = () => { files.open = null; openFolderFile(c.path); };
    actions.push(current);
  }
  const content = changeView(c, false);
  content.classList.add("changeBody");
  showViewer(`${icon} ${c.path}`, label + (c.time ? " · " + new Date(c.time).toLocaleString("de-DE", { dateStyle: "short", timeStyle: "short" }) : ""), content, actions);
  markOpenFile();
}

function showChangeList() {
  const z = $("#fileChanges"); z.innerHTML = "";
  const list = [...(state.chat.changes || [])].reverse();
  if (!list.length) { z.append(el("div", "muted small", "In diesem Chat hat die KI noch nichts geändert.")); return; }
  for (const c of list) {
    const [icon, label] = CHANGE_KINDS[c.kind] || ["•", c.kind];
    const row = el("div", "listRow"); row.title = label + ": " + c.path + (c.target ? " → " + c.target : "");
    row.append(el("span", "kind", icon), el("span", "name", c.path + (c.target ? " → " + c.target : "")),
               el("span", "time", new Date(c.time).toLocaleTimeString("de-DE", { hour: "2-digit", minute: "2-digit" })));
    row.onclick = () => post({ type: "changeGet", id: c.id });
    z.append(row);
  }
}

// ---------------- Bilder des PCs (Bilder-Ordner von ComfyUI über den Bild-MCP; klappt auch vom Notebook)

// selected: markierte Pfade (Mehrfachauswahl wie im Explorer: Strg = einzeln, Umschalt = Bereich ab anchor)
// queue/active/tries: Vorschaubilder höchstens 4 gleichzeitig anfragen, Fehlschläge bis zu zweimal wiederholen
const pcImages = { loaded: false, list: [], pending: new Map(), cache: new Map(), observer: null, counter: 0, selected: new Set(), anchor: null,
  queue: [], active: 0, tries: new Map() };

function loadPcImages() {
  pcImages.loaded = true;
  if (!pcImages.list.length) { const z = $("#fileImages"); z.innerHTML = ""; z.append(el("div", "muted small", "lädt …")); }
  post({ type: "pcImages" });
}

function dayLabel(d) {
  const today = new Date().toDateString(), yesterday = new Date(Date.now() - 864e5).toDateString();
  if (d.toDateString() === today) return "Heute";
  if (d.toDateString() === yesterday) return "Gestern";
  return d.toLocaleDateString("de-DE", { weekday: "short", day: "2-digit", month: "2-digit", year: "numeric" });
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
  if (!pcImages.list.length) { z.append(el("div", "muted small", "Noch keine fertigen Bilder auf dem PC.")); return; }
  pcImages.observer = new IntersectionObserver((entries) => {
    for (const e of entries) if (e.isIntersecting) { pcImages.observer.unobserve(e.target); requestThumb(e.target); }
  }, { root: $("#fileLists"), rootMargin: "300px" });
  let grid = null, group = null;
  for (const image of pcImages.list) {
    const d = new Date(image.modified * 1000);
    const g = dayLabel(d);
    if (g !== group) { group = g; z.append(el("div", "group", g)); grid = el("div", "imageGrid"); z.append(grid); }
    const t = el("div", "thumb"); t.dataset.path = image.path;
    t.title = `${image.path}\n${d.toLocaleString("de-DE", { dateStyle: "short", timeStyle: "short" })} · ${formatSize(image.size)}`;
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
  const question = images.length === 1 ? `„${images[0].path.split("/").pop()}“ auf dem PC in den Papierkorb verschieben?`
                                       : `${images.length} Bilder auf dem PC in den Papierkorb verschieben?`;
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
      else { t.append(el("span", "muted small", "?")); t.title += "\nVorschau nicht geladen – Liste mit ⟳ neu laden"; }
    }
  }
  pumpThumbs();
}

function openPcImage(image) {
  if (files.open?.source === "pcImage" && files.open.path === image.path) return;
  if (!leaveOpenFile()) return;
  post({ type: "pcImageOpen", path: image.path, modified: new Date(image.modified * 1000).toLocaleString("de-DE", { dateStyle: "short", timeStyle: "short" }) });
}

/** Kontextmenü für die markierten Bilder; Kopieren und Eingabebild gehen nur mit einem Bild. */
function pcImageMenu(ev, image) {
  const images = selectedPcImages(), many = images.length > 1;
  const action = (a) => many ? post({ type: "pcImageAction", action: a, paths: images.map((i) => i.path) })
                             : post({ type: "pcImageAction", action: a, path: image.path });
  showMenu(ev.clientX, ev.clientY, [
    [many ? `📎 ${images.length} Bilder an den Chat anhängen` : "📎 Als Anhang an den Chat", () => action("attach")],
    ["🎨 Als Eingabebild (Bilder)", () => { showTab("imageView"); action("input"); }, many || !!state.imagesOff],
    ["📋 Bild kopieren", () => action("copy"), many],
    [many ? `💾 ${images.length} Bilder speichern in …` : "💾 Speichern unter …", () => action("save")],
    ["📝 Prompt anzeigen", () => post({ type: "imageInfo", path: image.path }), many],
    ["ℹ Eigenschaften", () => post({ type: "imageProps", path: image.path }), many],
    null,
    [many ? `🗑 ${images.length} Bilder löschen (auf dem PC, Papierkorb)` : "🗑 Löschen (auf dem PC, Papierkorb)", () => deletePcImages(many ? images : [image])],
  ]);
}

addEventListener("keydown", (e) => {
  // Strg+S im Dateibereich auch, wenn der Fokus nicht im Editor steht
  if (!e.defaultPrevented && (e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "s" && files.open?.editor && files.open.dirty) {
    e.preventDefault(); files.open.saveButton.click();
  }
});

// ------------------------------------------------------------------ Nachrichten von C#

bridge.listen((m) => {
  switch (m.type) {
    case "init": state.settings = m.settings; applyTheme();
      $("#toggleWeb").classList.toggle("on", m.settings.webTools);
      $("#toggleBrowser").classList.toggle("on", !!m.settings.browserTools);
      $("#toggleImages").classList.toggle("on", m.settings.imageTools);
      $("#toggleHelper").classList.toggle("on", m.settings.helper !== false); break;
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
        $("#connection .dot").className = "dot error";
        $("#connectionText").textContent = `${m.server || state.settings.server}: nicht erreichbar – versuche erneut …`;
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
    case "locations": state.locations = m.list; showLocations(); break;
    case "folderPicked":   // purpose: Freigabe (Standard), Zentrale (work, private), allgemeine Skills oder Projekt
      if (HUB_FIELDS[m.purpose]) $(HUB_FIELDS[m.purpose]).value = m.path;
      else if (m.purpose === "sharedSkills") $("#settingsSharedSkillsFolder").value = m.path;
      else if (m.purpose === "project") $("#projectPath").value = m.path;
      else { $("#locationPath").value = m.path; if (!$("#locationName").value.trim()) $("#locationName").value = m.path.split(/[\\/]/).filter(Boolean).pop() || ""; }
      break;
    case "projects":
      state.projects = m.list; showProjects(); if (state.chatList) showChatList(state.chatList);
      if (projectEdit?.id && !$("#projectDialog").hidden) fillProjectDialog();
      break;
    case "projectSaved": break;
    case "confirm": showConfirm(m); break;
    case "folder": showFolder(m); break;
    case "file": showFile(m); break;
    case "fileSaved": fileSaved(m); break;
    case "change": openChange(m.change); break;
    case "fileChanged":
      state.chat.changes.push(m.change);
      if (!$("#filePanel").hidden) { showChangeList(); foldersChanged(); }
      // offene Datei hat die KI geändert: neu laden, wenn nichts Ungespeichertes drin ist
      if (files.open?.source === "folder" && files.open.path === m.change.path && !files.open.dirty) { files.open = null; openFolderFile(m.change.path); }
      break;
    case "chatProject":
      if (m.id === state.chatId) {
        state.chat.projectId = m.projectId || null; state.chat.hub = m.hub; state.chat.hubLocked = !!m.locked; showHub(); refreshFilePanel();
        state.selectedProject = state.chat.projectId; if (state.chatList) showChatList(state.chatList);
      }
      break;
    case "toast": toast(m.text, m.error ? 6000 : 2600); break;
    case "engineWarning": showEngineWarning(m); break;
    case "browserCleared": toast(m.ok ? "Browser-Daten gelöscht." : "Browser-Daten ließen sich nicht ganz löschen – bitte später noch einmal."); break;
    case "confirmDone": document.querySelector(`.confirmCard[data-id="${CSS.escape(m.id)}"]`)?.remove(); break;
    case "ask": showAsk(m); break;
    case "attachmentsDeleted":   // Anhänge dieses Chats gelöscht: Bilder und Datei-Chips durch „gelöscht“ ersetzen
      if (m.id === state.chatId) {
        for (const e of document.querySelectorAll("#messages .attachmentList img, #messages .attachmentList .fileChip:not(.deleted)"))
          e.replaceWith(deletedChip(e.dataset.name || e.alt || "Anhang"));
        refreshFilePanel();   // Ordner „Anhänge“ ist danach weg
      }
      break;
    case "askDone": document.querySelector(`.askCard[data-id="${CSS.escape(m.id)}"]`)?.remove(); break;
    case "providerModels": providerModels(m); break;
    case "chats": showChatList(m.list); break;
    case "chat":
      showChat(m);
      // Knopf „AGENTS.md einrichten/anpassen“: Bitte in den neuen, leeren Chat schreiben und senden
      if (state.pendingSend && !m.messages.length) { input.value = state.pendingSend; state.pendingSend = null; resizeInput(); submit(); }
      break;
    case "user": state.chatId = m.id; state.chat.hubLocked = state.chat.hubLocked || state.chat.hub !== "anonymous"; showHub(); showUser(m.message); scrollDown(true); break;
    case "responseStart": responseStart(); liveStart(); break;
    case "stream": stream(m.kind, m.t); liveToken(); break;
    case "promptProgress": promptProgress(m); break;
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
      if (m.message.files?.length) { collectFiles(m.message.files); revealFiles(m.message.files.map((f) => f.path)); }
      break;
    case "done":
      // Gestoppt mitten in der Antwort: kein responseEnd → Cursor weg; leere Antwort ganz entfernen, sonst als abgebrochen kennzeichnen
      if (current) {
        const a = current;
        if (!a.text.trim() && !a.thinkText.trim()) a.root.remove();
        else {
          a.content.classList.remove("cursor");
          if (a.text) markdown(a.content, a.text, true);
          if (a.thoughts) { a.thoughts.classList.remove("thinking"); a.thoughts.querySelector("summary").textContent = "Gedanken"; }
          a.root.append(el("div", "muted small", "⏹ abgebrochen – nicht im Verlauf gespeichert"));
        }
      }
      current = null;
      { const u = atBottom(); flushFiles(); if (u) scrollDown(true); }
      setBusy(false);
      document.querySelectorAll(".toolProgress").forEach((x) => x.remove());
      liveDone();
      break;
    case "notice": toast(m.text); break;
    case "error": toast("Fehler: " + m.text, 5000); break;
    case "attachment":
      if (m.target === "image" || !$("#imageView").hidden) {
        const blob = new Blob([Uint8Array.from(atob(m.data), (c) => c.charCodeAt(0))], { type: m.mime });
        setImageInput(activeDropField(), new File([blob], m.name, { type: m.mime }));
      } else {
        // wie eine abgelegte Datei (Bilder in seltenen Formaten werden zu PNG, Größe wird geprüft)
        addAttachments([new File([Uint8Array.from(atob(m.data), (c) => c.charCodeAt(0))], m.name, { type: m.mime })]);
        if (!m.mime.startsWith("image/")) toast("Angehängt: " + m.name);
      }
      break;
    case "fileAction": fileAction(m); break;
    case "pcImages": showPcImages(m); break;
    case "pcThumb": pcThumb(m); break;
    case "fileImage": fileImage(m); break;
    case "pasteText": pasteText(m.text); break;
    case "imageProgress": fillProgress($("#imageStatus"), m); break;
    case "imageResult":
      state.imageBusy = false; $("#imageRun").textContent = "Erzeugen";
      $("#imageStatus").textContent = m.error ? "Fehler – Details unten" : `fertig: ${m.images.length} Bild(er)` + (imageInfo(m.text) ? "  ·  " + imageInfo(m.text) : "");
      $("#imageDetails").hidden = false; $("#imageDetails pre").textContent = m.text; if (m.error) $("#imageDetails").open = true;
      break;
    case "gallery": state.gallery = m.list; showGallery(m.list); break;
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
