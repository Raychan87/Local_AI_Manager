// ------------------------------------------------------------------ Terminal unten im Chat
// xterm.js zeigt die Konsole; die Shells laufen in C# in einer echten Konsole (Core/Terminal.cs: ConPTY bzw. PTY).
// Nachrichten: termShells, termOpen, termInput, termResize, termClose → C#; termShells, termOpened, termOutput, termExit,
// termAi ← C#. Reiter „KI“: die Befehle der KI (run_command) laufen dort live mit (nur ansehen).
const term = { list: [], active: null, shells: null, next: 1, wantNew: false };

// ANSI-Farben wie in VS Code (Dunkel / Hell); Hintergrund, Schrift und Cursor kommen aus dem Design
const TERM_ANSI = {
  dark: { black: "#000000", red: "#cd3131", green: "#0dbc79", yellow: "#e5e510", blue: "#2472c8", magenta: "#bc3fbc", cyan: "#11a8cd", white: "#e5e5e5",
    brightBlack: "#666666", brightRed: "#f14c4c", brightGreen: "#23d18b", brightYellow: "#f5f543", brightBlue: "#3b8eea", brightMagenta: "#d670d6", brightCyan: "#29b8db", brightWhite: "#ffffff" },
  light: { black: "#000000", red: "#cd3131", green: "#107c10", yellow: "#949800", blue: "#0451a5", magenta: "#bc05bc", cyan: "#0598bc", white: "#555555",
    brightBlack: "#666666", brightRed: "#cd3131", brightGreen: "#14ce14", brightYellow: "#b5ba00", brightBlue: "#0451a5", brightMagenta: "#bc05bc", brightCyan: "#0598bc", brightWhite: "#a5a5a5" },
};

function termTheme() {
  const css = getComputedStyle(document.documentElement), v = (n) => css.getPropertyValue(n).trim();
  const dark = document.documentElement.dataset.theme !== "light";
  return { ...TERM_ANSI[dark ? "dark" : "light"], background: v("--sidebar"), foreground: v("--text"), cursor: v("--accent"), cursorAccent: v("--sidebar"),
    selectionBackground: dark ? "rgba(166,107,255,.38)" : "rgba(123,63,228,.25)" };
}
/** Nach einem Wechsel von Design oder Akzent (applyTheme). */
function termApplyTheme() { const t = termTheme(); for (const x of term.list) x.xt.options.theme = t; }

const termById = (id) => term.list.find((t) => t.id === id);
const termActive = () => termById(term.active);
const termVisible = () => !$("#termPanel").hidden && !$("#chatView").hidden;

/** Leiste ein- oder ausblenden; beim ersten Einblenden ohne Terminal eins mit der gewählten Shell starten. */
function setTermPanel(show) {
  $("#termPanel").hidden = !show;
  $("#termOpen").hidden = show;
  $("#termButton").classList.toggle("on", show);
  store("termOpen", show ? 1 : 0);
  if (!show) { $("#messageInput")?.focus(); return; }
  if (!term.list.some((t) => t.kind === "shell")) termNew();
  termFit(true);
}

/** Neues Terminal mit der Shell aus der Auswahl (Shells erst von C# holen). */
function termNew() {
  if (!term.shells) { term.wantNew = true; post({ type: "termShells" }); return; }
  termCreate("shell", $("#termShell").value || term.shells[0]?.id || "");
}

function termShellsArrived(shells) {
  term.shells = shells;
  const s = $("#termShell"), saved = stored("termShell");
  s.innerHTML = "";
  for (const x of shells) s.append(Object.assign(el("option", null, x.name), { value: x.id }));
  if (shells.some((x) => x.id === saved)) s.value = saved;
  if (term.wantNew) { term.wantNew = false; termNew(); }
}

function termCreate(kind, shellId) {
  const id = kind === "ai" ? "ai" : "t" + term.next++;
  const box = el("div", "termView");
  $("#termBody").append(box);
  const xt = new Terminal({
    fontFamily: 'Consolas, "Cascadia Mono", "DejaVu Sans Mono", monospace', fontSize: 13, lineHeight: 1.15, scrollback: 5000,
    cursorBlink: kind !== "ai", cursorStyle: kind === "ai" ? "underline" : "block", disableStdin: kind === "ai", theme: termTheme(),
  });
  const fit = new FitAddon.FitAddon();
  xt.loadAddon(fit);
  xt.open(box);
  // Shells nummeriert: „PowerShell [1]“, „PowerShell [2]“ … (kleinste freie Nummer je Shell; erscheint auch im Dateinamen)
  const base = term.shells?.find((s) => s.id === shellId)?.name || shellId;
  let num = 1;
  while (kind === "shell" && term.list.some((x) => x.kind === "shell" && x.base === base && x.num === num)) num++;
  const name = kind === "ai" ? T("ui.terminal.ai") : `${base} [${num}]`;
  const t = { id, kind, xt, fit, box, name, base, num, alive: kind !== "ai", folder: "", marks: [] };
  term.list.push(t);
  if (kind === "shell") {
    xt.onData((data) => {
      if (!t.alive) return;
      // Enter nach einer Eingabe (Tippen, Einfügen, Pfeil hoch): hier beginnt ein Befehl (für „Letzte 2 Befehle“)
      if (data.replace(/\r/g, "").length) t.typed = true;
      if (data.includes("\r")) { if (t.typed) termMark(t); t.typed = false; }
      post({ type: "termInput", id, data });
    });
    xt.onResize(({ cols, rows }) => { if (t.alive) post({ type: "termResize", id, cols, rows }); });
  }
  xt.attachCustomKeyEventHandler((e) => termKey(t, e));
  box.addEventListener("contextmenu", (e) => termMenu(e, t));
  termSelect(id, kind === "shell");
  // Startordner: im Projekt der Projektordner (C# entscheidet, siehe TerminalFolder)
  if (kind === "shell") post({ type: "termOpen", id, shell: shellId, cols: xt.cols, rows: xt.rows, projectId: state.selectedProject || state.chat?.projectId || null });
  return t;
}

/** Tasten im Terminal: Strg+C kopiert bei Markierung (sonst ^C an die Shell), Strg+Ö/` blendet aus, Strg+V fügt ein. */
function termKey(t, e) {
  if (e.type !== "keydown") return true;
  const ctrl = e.ctrlKey || e.metaKey;
  if (ctrl && !e.altKey && e.keyCode === 192) { e.preventDefault(); setTermPanel(false); return false; }
  if (ctrl && !e.altKey && e.key.toLowerCase() === "c" && t.xt.hasSelection()) {
    post({ type: "copyText", text: t.xt.getSelection() }); t.xt.clearSelection(); e.preventDefault(); return false;
  }
  if (ctrl && !e.altKey && e.key.toLowerCase() === "v") {   // über C# (Zwischenablage), wie „Einfügen“ im Menü
    e.preventDefault(); termPaste(t); return false;
  }
  return true;
}

function termPaste(t) {
  if (t.kind !== "shell" || !t.alive) return;
  term.pasteTo = t;
  post({ type: "pasteText" });
}
/** Antwort auf pasteText, wenn sie dem Terminal galt; false = nicht für das Terminal. */
function termPasted(text) {
  const t = term.pasteTo; term.pasteTo = null;
  if (!t) return false;
  if (text && t.alive) { t.xt.paste(text); t.xt.focus(); }
  return true;
}

function termMenu(e, t) {
  e.preventDefault();
  const sel = t.xt.getSelection();
  showMenu(e.clientX, e.clientY, [
    [T("common.copy"), () => post({ type: "copyText", text: sel }), !sel],
    [T("common.paste"), () => termPaste(t), t.kind !== "shell" || !t.alive],
    [T("ui.terminal.toAi.selection"), () => termToAi(t, "selection"), !sel],
    null,
    [T("common.selectAll"), () => t.xt.selectAll()],
    [T("ui.terminal.clear"), () => t.xt.clear()],
  ]);
}

function termSelect(id, focus = true) {
  term.active = id;
  for (const t of term.list) t.box.hidden = t.id !== id;
  termTabs();
  termFit(focus);
}

/** Größe an den Platz anpassen (C# bekommt die neue Größe über onResize). */
function termFit(focus) {
  const t = termActive();
  if (!t || !termVisible()) return;
  requestAnimationFrame(() => {
    try { t.fit.fit(); } catch { }
    if (focus) t.xt.focus();
  });
}

function termTabs() {
  const nav = $("#termTabs"); nav.innerHTML = "";
  for (const t of term.list) {
    const tab = el("button", "tab" + (t.id === term.active ? " active" : "") + (t.kind === "shell" && !t.alive ? " ended" : ""));
    tab.append(el("span", "ico", t.kind === "ai" ? "🤖" : "›_"), el("span", "lbl", t.name));
    tab.title = t.kind === "ai" ? T("ui.terminal.ai.title") : t.name + (t.folder ? " – " + t.folder : "");
    const x = el("span", "x", "✕"); x.title = T("ui.terminal.closeTab");
    x.onclick = (e) => { e.stopPropagation(); termClose(t.id); };
    tab.append(x);
    tab.onclick = () => termSelect(t.id);
    nav.append(tab);
  }
}

/** Terminal beenden und Reiter schließen; war es das letzte, Leiste ausblenden (wie VS Code). */
function termClose(id) {
  const t = termById(id);
  if (!t) return;
  if (t.kind === "shell" && t.alive) post({ type: "termClose", id });
  t.alive = false;
  t.xt.dispose(); t.box.remove();
  const i = term.list.indexOf(t);
  term.list.splice(i, 1);
  if (!term.list.length) { term.active = null; termTabs(); setTermPanel(false); return; }
  if (term.active === id) termSelect(term.list[Math.max(0, i - 1)].id);
  else termTabs();
}

function termOpened(m) {
  const t = termById(m.id); if (!t) return;
  t.base = m.shell; t.name = `${m.shell} [${t.num}]`; t.folder = m.folder; termTabs();
}
function termOutput(m) { termById(m.id)?.xt.write(m.data); }
function termExit(m) {
  const t = termById(m.id); if (!t) return;
  t.alive = false;
  if (!m.error && m.code === 0) { termClose(t.id); return; }   // mit „exit“ beendet: Reiter schließen wie VS Code
  t.xt.write("\r\n\x1b[90m" + (m.error || T("ui.terminal.exited", m.code)) + "\x1b[0m\r\n");
  termTabs();
}

// ---------------- Reiter „KI“: Befehle der KI mit Hervorhebung, Ausgabe zeilenweise
const TERM_HL = { cmd: "\x1b[1;94m", flag: "\x1b[36m", str: "\x1b[32m", var: "\x1b[35m", op: "\x1b[91m", dim: "\x1b[90m", off: "\x1b[0m" };

/** Befehlszeile einfärben: Programm, Schalter, Zeichenketten, Variablen, Verkettung (| ; && > <). */
function termHighlight(command) {
  const re = /("(?:[^"\\`]|\\.|`.)*"?|'[^']*'?)|(\$\{?[\w:]+\}?|%\w+%)|(\|\||&&|[|;&<>]+)|(\s+)|([^\s|;&<>"'$]+)/g;
  let out = "", first = true, m;
  while ((m = re.exec(command))) {
    const [all, str, v, op, ws, word] = m;
    if (str) out += TERM_HL.str + str + TERM_HL.off;
    else if (v) out += TERM_HL.var + v + TERM_HL.off;
    else if (op) { out += TERM_HL.op + op + TERM_HL.off; first = true; }
    else if (ws) out += ws.replace(/\r?\n/g, "\r\n  ");
    else if (word && first) { out += TERM_HL.cmd + word + TERM_HL.off; first = false; }
    else if (word && /^--?[A-Za-z]/.test(word)) out += TERM_HL.flag + word + TERM_HL.off;
    else out += all;
  }
  return out;
}

function termAi(m) {
  let t = termById("ai");
  if (!t) {
    if ($("#termPanel").hidden) { $("#termPanel").hidden = false; $("#termOpen").hidden = true; $("#termButton").classList.add("on"); }
    t = termCreate("ai");
  }
  if (m.event === "start") {
    termMark(t);
    if ($("#termPanel").hidden) { $("#termPanel").hidden = false; $("#termOpen").hidden = true; $("#termButton").classList.add("on"); }
    if (term.active !== "ai") termSelect("ai", false); else termFit(false);
    t.xt.write(`${TERM_HL.dim}── ${m.shell} · ${m.folder}${TERM_HL.off}\r\n\x1b[1;35m❯${TERM_HL.off} ${termHighlight(m.command)}\r\n`);
  } else if (m.event === "output") t.xt.write(m.text.replace(/\r?\n/g, "\r\n") + "\r\n");
  else if (m.event === "end") t.xt.write(`${TERM_HL.dim}${m.text}${TERM_HL.off}\r\n\r\n`);
}

// ---------------- Terminal an die KI: letzte 2 Befehle oder ganzer Verlauf als Textanhang
/** Zeile, in der gerade Enter gedrückt wurde (Marker wandert beim Scrollen mit). */
function termMark(t) {
  const marker = t.xt.registerMarker(0);
  if (marker) { t.marks.push(marker); marker.onDispose(() => { t.marks = t.marks.filter((x) => x !== marker); }); }
}

/** Text des Puffers ab Zeile from (umgebrochene Zeilen wieder zusammen, Leerzeilen am Ende weg). */
function termText(t, from = 0) {
  const b = t.xt.buffer.active, lines = [];
  for (let i = Math.max(0, from); i < b.length; i++) {
    const l = b.getLine(i); if (!l) continue;
    const s = l.translateToString(true);
    if (l.isWrapped && lines.length) lines[lines.length - 1] += s; else lines.push(s);
  }
  while (lines.length && !lines[lines.length - 1].trim()) lines.pop();
  return lines.join("\n");
}

/** mode: "last" (letzte 2 Befehle), "all" (ganzer Verlauf), "selection" (markierter Text). */
function termToAi(t, mode) {
  let text;
  if (mode === "selection") text = t.xt.getSelection().replace(/\s+$/, "");
  else {
    const marks = t.marks.filter((m) => !m.isDisposed && m.line >= 0);
    text = termText(t, mode === "last" && marks.length ? marks[Math.max(0, marks.length - 2)].line : 0);
  }
  if (!text.trim()) { toast(T("ui.terminal.toAi.empty")); return; }
  // Dateiname: Datum_Uhrzeit_Terminal_Shell, z. B. 2026-12-18_20-33-09_Terminal_Git-Bash.txt
  const d = new Date(), p = (n) => String(n).padStart(2, "0");
  const stamp = `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}_${p(d.getHours())}-${p(d.getMinutes())}-${p(d.getSeconds())}`;
  const shell = (t.name || "Shell").replace(/[^\p{L}\p{N}]+/gu, "-").replace(/^-|-$/g, "");
  const head = `${t.name}${t.folder ? " – " + t.folder : ""}\n${T("ui.terminal.toAi." + mode)}\n\n`;
  addAttachments([new File([head + text + "\n"], `${stamp}_Terminal_${shell}.txt`, { type: "text/plain" })]);
}

// ---------------- Bedienung
$("#termButton").onclick = () => setTermPanel($("#termPanel").hidden);
$("#termOpen").onclick = () => setTermPanel(true);
$("#termHandle").onclick = () => setTermPanel(false);
$("#termHide").onclick = () => setTermPanel(false);
$("#termNew").onclick = () => termNew();
$("#termToAi").onclick = (e) => {
  const t = termActive(); if (!t) return;
  const r = e.currentTarget.getBoundingClientRect();
  showMenu(r.left, r.bottom + 4, [
    [T("ui.terminal.toAi.selection"), () => termToAi(t, "selection"), !t.xt.hasSelection()],
    [T("ui.terminal.toAi.last"), () => termToAi(t, "last")],
    [T("ui.terminal.toAi.all"), () => termToAi(t, "all")],
  ]);
  e.stopPropagation();
};
$("#termClear").onclick = () => { const t = termActive(); if (t) { t.xt.clear(); t.xt.focus(); } };
$("#termShell").onchange = () => store("termShell", $("#termShell").value);
// Strg+Ö (deutsche Tastatur) bzw. Strg+` (US): gleiche Taste, keyCode 192 – wie in VS Code
addEventListener("keydown", (e) => {
  if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey && e.keyCode === 192 && !$("#chatView").hidden) {
    e.preventDefault(); setTermPanel($("#termPanel").hidden);
  }
});
// Höhe ziehen (oberer Rand), gemerkt; der Chat behält mindestens 240 px
$("#termSplit").onmousedown = (e) => {
  const panel = $("#termPanel"), bottom = panel.getBoundingClientRect().bottom, room = $("#chatView").getBoundingClientRect().height - 240;
  let h = 0;
  drag(e, true, (ev) => { h = Math.max(100, Math.min(room, bottom - ev.clientY)); panel.style.setProperty("--termHeight", h + "px"); },
    () => { if (h) store("termHeight", Math.round(h)); termFit(false); });
};
if (Number(stored("termHeight")) >= 100) $("#termPanel").style.setProperty("--termHeight", stored("termHeight") + "px");
new ResizeObserver(() => termFit(false)).observe($("#termBody"));
if (stored("termOpen") === "1") setTermPanel(true);
