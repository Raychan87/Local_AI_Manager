"use strict";
// Code-Ansicht (Chat Stufe 2, Entscheidungen des Nutzers 19.12.2026): Monaco-Editor mit Reitern in der Mitte, Terminal
// darunter; rechts oben der Dateibereich, darunter der Chat (Trenner ziehbar, gemerkt). Monaco liegt offline in lib/monaco
// und wird erst beim ersten Öffnen geladen. Gemerkt je Projekt (Chats ohne Projekt teilen sich einen Stand): an/aus und
// die offenen Dateien. Ungespeicherte Reiter bleiben beim Wechsel des Chats im Speicher.

// Mindestbreite der rechten Spalte: Chat mit Eingabe in drei Zeilen (Wunsch des Nutzers 19.12.2026); Mindesthöhe Dateibereich
const CODE_EDITOR_MIN = 420, CODE_SIDE_MIN = 440, CODE_SPLIT = 6, CODE_FILES_MIN = 160;
const code = {
  key: null,              // Projekt des angezeigten Chats ("p:<id>") bzw. "free"
  sessions: new Map(),    // key → {on, tabs: [{path, name, model, saved, saving, writable, view}], active}
  pending: new Set(),     // Pfade, deren Antwort auf fileOpen in den Editor gehört
  editor: null,
  started: false,
  diff: null,                 // Monaco-Diff-Editor (Teil C)
  pendingChanges: new Map(),  // Änderungs-ID → "merge" (neue KI-Änderung) | "fresh" (Klick in „Geändert“)
  acknowledged: new Set(),    // Pfade, deren Vorschlag der Nutzer eben erlaubt hat: kein zweiter Diff nach dem Schreiben
  filesFolded: stored("codeFilesFolded") === "1",  // Dateibereich hochgeklappt: nur die Reiter
};
let monacoLoading = null;

/** Skript einbinden; Ergebnis: Promise bis geladen. */
const codeScript = (src) => new Promise((ok, fail) => {
  const s = document.createElement("script"); s.src = src;
  s.onload = ok; s.onerror = () => fail(new Error(src));
  document.head.append(s);
});

/**
 * Monaco laden (AMD-Lader aus lib/monaco). Deutsche Texte: nls/lang/de.js vorher als normales Skript (setzt nur globale
 * Texte; über die Einstellung „vs/nls“ des Laders bliebe das Laden hängen, getestet 19.12.2026).
 */
function loadMonaco() {
  monacoLoading ??= (async () => {
    if (locale === "de-DE") await codeScript("lib/monaco/vs/nls/lang/de.js");
    await codeScript("lib/monaco/vs/loader.js");
    window.require.config({ paths: { vs: "lib/monaco/vs" } });
    return await new Promise((ok, fail) => window.require(["vs/editor/editor.main"], () => ok(window.monaco), fail));
  })();
  return monacoLoading;
}

/**
 * Mermaid und Asciidoctor (UMD) würden sich beim geladenen Monaco-Lader als AMD-Modul anmelden statt als globale
 * Variable: während sie laden, define.amd verstecken. Ergebnis: Funktion zum Zurückstellen.
 */
function hideAmd() {
  const d = window.define, amd = d?.amd;
  if (!amd) return () => {};
  d.amd = undefined;
  return () => { d.amd = amd; };
}

// ---------------- Stand je Projekt

const codeKey = () => state.chat?.projectId ? "p:" + state.chat.projectId : "free";
function codeMemory() { try { return JSON.parse(stored("codeView") || "{}"); } catch { return {}; } }
function codeSession(key = code.key) {
  if (!key) return null;
  let s = code.sessions.get(key);
  if (!s) {
    const m = codeMemory()[key] || {};
    const tabs = (m.tabs || []).map((path) => ({ path, name: path.split("/").pop(), model: null, preview: path === m.preview }));
    s = { on: !!m.on, tabs, active: tabs.find((t) => t.path === m.active) || tabs[0] || null };
    code.sessions.set(key, s);
  }
  return s;
}
function codeRemember() {
  const s = codeSession(); if (!s) return;
  const all = codeMemory();
  const files = s.tabs.filter((t) => !t.untitled && !t.temp);   // leere Seiten und Vorschläge werden nicht gemerkt
  all[code.key] = { on: s.on, tabs: files.map((t) => t.path), active: s.active?.untitled || s.active?.temp ? undefined : s.active?.path, preview: files.find((t) => t.preview)?.path };
  store("codeView", JSON.stringify(all));
}
const codeDirty = (t) => !!t.model && t.model.getAlternativeVersionId() !== t.saved;
function codeActive() { return !!codeSession()?.on && !$("#chatView").hidden; }

// ---------------- Aufbau

/** Code-Ansicht ein- oder ausschalten (für den Stand des angezeigten Chats). */
function setCodeMode(on) {
  if (!code.key) code.key = codeKey();
  const s = codeSession();
  s.on = on;
  codeRemember();
  codeLayout();
  if (on) {
    if (files.open?.source === "git") closeViewer();   // Commit-Details gibt es in der Code-Ansicht nur als Reiter
    renderCodeTabs(); if (s.active) codeActivate(s.active); else codeNewPage(true);
  }
  if (typeof renderGit === "function") renderGit();   // Markierung des Commits nur in der Code-Ansicht
}

/** Raster an/aus, Terminal unter den Editor bzw. zurück in den Chat, Dateibereich im Code-Modus immer sichtbar. */
function codeLayout() {
  const on = codeActive(), was = document.body.classList.contains("codeMode");
  document.body.classList.toggle("codeMode", on);
  // rechte Spalte auf/zu = derselbe Stand wie der Dateibereich im Chat (files.wanted), Wunsch des Nutzers 19.12.2026
  document.body.classList.toggle("codeSideClosed", on && !files.wanted);
  document.body.classList.toggle("codeFilesFolded", on && code.filesFolded);
  $("#codeSideOpen").hidden = !on || files.wanted;
  $("#codeFold").className = "btn flat small foldButton " + (code.filesFolded ? "down" : "up");
  $("#codeFold").title = T(code.filesFolded ? "codeView.unfold" : "codeView.fold");
  $("#codeView").hidden = !on;
  const home = on ? $("#codeView") : $("#chatView");
  if ($("#termPanel").parentElement !== home) home.append($("#termOpen"), $("#termPanel"));
  if (on) { $("#filePanel").hidden = false; if (!was) refreshFilePanel(); }
  else if (was) $("#filePanel").hidden = !files.wanted || $("#chatView").hidden;
  $("#panelCode").classList.toggle("on", on); $("#codeButton").classList.toggle("on", on);
  if (on !== was) { fitLayout(); dispatchEvent(new Event("resize")); }   // Terminal (xterm) passt sich an
}

/** Breiten im Code-Modus: rechte Spalte einpassen, Mindestbreite des Fensters melden (wie fitLayout). */
function codeFit() {
  const row = $("#mainRow");
  // Editor mindestens so breit, dass seine Kopfzeile passt (Knöpfe + ein Reiter + „… weitere“), Wunsch des Nutzers 19.12.2026
  const editorMin = Math.max(CODE_EDITOR_MIN, code.headMin || 0);
  const max = Math.max(CODE_SIDE_MIN, innerWidth - sidebarWidth() - SIDE_GAP - editorMin - CODE_SPLIT);
  // Breite wie der Dateibereich im Chat (gemeinsam gemerkt), hier aber mindestens CODE_SIDE_MIN
  const want = Number(row.style.getPropertyValue("--codeSide").replace("px", "")) || Number(stored("filePanelWidth")) || 520;
  row.style.setProperty("--codeSide", Math.max(CODE_SIDE_MIN, Math.min(max, want)) + "px");
  const width = Math.ceil(sidebarWidth() + SIDE_GAP + editorMin + (files.wanted ? CODE_SPLIT + CODE_SIDE_MIN : SIDE_GAP)), scale = devicePixelRatio || 1;
  if (`${width}/${scale}` === reportedMinWidth) return;
  reportedMinWidth = `${width}/${scale}`;
  post({ type: "minWidth", width, scale });
}

$("#codeSideResize").onmousedown = (e) => {
  if (e.target !== $("#codeSideResize")) return;   // Lasche zum Einklappen
  let w = 0;
  drag(e, false, (ev) => { w = innerWidth - ev.clientX - SIDE_GAP; $("#mainRow").style.setProperty("--codeSide", w + "px"); codeFit(); },
    () => {
      if (!w) return;
      const width = Math.round($("#filePanel").getBoundingClientRect().width);
      store("filePanelWidth", width); $("#filePanel").style.width = width + "px";   // gilt auch für den Chat ohne Editor
    });
};
$("#codeSplit").onmousedown = (e) => {
  const row = $("#mainRow"), top = row.getBoundingClientRect().top, total = row.getBoundingClientRect().height;
  let h = 0;
  if (code.filesFolded || e.target !== $("#codeSplit")) return;   // Lasche zum Klappen nicht als Ziehen werten
  drag(e, true, (ev) => { h = Math.max(CODE_FILES_MIN, Math.min(total - 220, ev.clientY - top)); row.style.setProperty("--codeFiles", h + "px"); },
    () => { if (h) store("codeFilesHeight", Math.round(h)); });
};
if (Number(stored("codeFilesHeight")) >= CODE_FILES_MIN) $("#mainRow").style.setProperty("--codeFiles", stored("codeFilesHeight") + "px");

/** Rechte Spalte (Dateibereich + Chat) ein-/ausklappen. */
function codeSetSide(open) {
  setFilePanel(open);   // ruft codeLayout auf
  dispatchEvent(new Event("resize"));
}
/** Dateibereich hoch- bzw. aufklappen (hochgeklappt: nur die Reiter Ordner, Geändert …). */
function codeSetFolded(folded) {
  code.filesFolded = folded; store("codeFilesFolded", folded ? 1 : 0);
  codeLayout(); dispatchEvent(new Event("resize"));
}
$("#codeSideOpen").onclick = () => codeSetSide(true);
$("#codeSideClose").onclick = () => codeSetSide(false);
$("#codeFold").onclick = () => codeSetFolded(!code.filesFolded);
// Klick auf einen Reiter des Dateibereichs klappt ihn wieder auf
$("#fileTabs").addEventListener("click", () => { if (codeActive() && code.filesFolded) codeSetFolded(false); });
$("#codeClose").onclick = () => setCodeMode(false);
$("#codeSave").onclick = () => codeSave();
/** Befehl von Monaco ausführen (Suchen/Ersetzen, Gehe zu Zeile). */
function codeRun(action) { const e = codeCurrentEditor(); if (!e?.getModel()) return; e.focus(); e.getAction(action)?.run(); }
$("#codeFind").onclick = () => codeRun("editor.action.startFindReplaceAction");
$("#codeGoto").onclick = () => codeRun("editor.action.gotoLine");
$("#panelCode").onclick = $("#codeButton").onclick = () => setCodeMode(!codeActive());   // Knopf im Projekt und unten neben „Terminal“

/** Neuer Chat angezeigt: Stand seines Projekts übernehmen (anderes Projekt → dessen Reiter, ggf. Code-Ansicht aus). */
function codeChatShown() {
  // beim Start: gemerkten Dateibereich (offen) einmal laden
  if (!code.started) { code.started = true; if (files.wanted) setFilePanel(true); }
  const key = codeKey();
  if (key !== code.key) {
    const old = codeSession();
    if (old?.active?.model && code.editor) old.active.view = code.editor.saveViewState();
    code.key = key; code.pending.clear();
    const s = codeSession();
    codeLayout();
    if (s.on) { renderCodeTabs(); if (s.active) codeActivate(s.active); else codeNewPage(true); }
    return;
  }
  codeLayout();
}

// ---------------- Reiter

function renderCodeTabs() {
  const s = codeSession(), nav = $("#codeTabs"); nav.innerHTML = "";
  if (!s) return;
  for (const t of s.tabs) {
    const b = el("div", "codeTab" + (t === s.active ? " active" : "") + (codeDirty(t) ? " dirty" : "") + (t.preview ? " preview" : ""));
    b.title = (t.filePath || t.path) + (t.writable === false ? " · " + T("codeView.readOnly") : "") + (t.preview ? " · " + T("codeView.tab.preview") : "");
    const x = el("button", "close", "✕"); x.title = T("codeView.tab.close");
    x.onclick = (ev) => { ev.stopPropagation(); codeCloseTab(t); };
    // zeigt gerade Vorher/Nachher: der KI, seit dem letzten Commit (Git) bzw. eines Commits (Kurz-Hash)
    if (t.diff) b.append(el("span", "aiBadge", t.diff.kind === "git" ? T("codeView.git") : t.diff.kind === "commit" ? t.commitShort : T("codeView.ai")));
    else if (t.commit) b.append(el("span", "aiBadge", t.commitShort));
    b.append(el("span", "name", t.name), el("span", "unsaved", "*"), x);   // * = ungespeichert (wie in anderen Programmen)
    b.onclick = () => codeActivate(t);
    b.ondblclick = () => codePin(t);   // Vorschau-Reiter festhalten (wie VS Code)
    b.onauxclick = (ev) => { if (ev.button === 1) { ev.preventDefault(); codeCloseTab(t); } };
    nav.append(b);
  }
  const a = s.active;
  $("#codeSave").disabled = !a || !a.model || a.writable === false || !codeDirty(a);
  $("#codeFind").disabled = $("#codeGoto").disabled = !a || !a.model || !!a.rendered;
  // Markdown/AsciiDoc: zwischen Text und fertiger Seite umschalten (Wunsch des Nutzers 19.12.2026)
  const r = $("#codeRender");
  r.hidden = !a?.model || !!a.diff || !docKind(a.name);
  r.textContent = T(a?.rendered ? "codeView.source" : "codeView.render");
  r.title = T(a?.rendered ? "codeView.source.title" : "codeView.render.title");
  codeDiffBar(a);
  codeFitTabs();
}

/**
 * Zu viele Reiter (Wunsch des Nutzers 19.12.2026): was nicht mehr passt, steckt hinter „… weitere (n)“; Klick darauf zeigt
 * ein Menü mit diesen Reitern. Der aktive Reiter bleibt immer sichtbar.
 */
const CODE_TAB_MIN = 112;   // Mindestbreite eines Reiters (110 px) + Abstand
function codeFitTabs() {
  const s = codeSession(), nav = $("#codeTabs"), head = $("#codeHead");
  if (!s || head.offsetParent === null) return;
  $("#codeMore")?.remove();
  const items = [...nav.children];
  for (const b of items) b.hidden = false;
  const style = getComputedStyle(head), gap = parseFloat(style.columnGap) || 4;
  let avail = head.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
  for (const c of head.children)   // Platzhalter (spacer) füllt nur den Rest: nicht abziehen
    if (c !== nav && !c.hidden && c.offsetParent !== null && !c.classList.contains("spacer")) avail -= Math.max(c.offsetWidth, c.scrollWidth) + gap;
  // Platz der übrigen Kopfzeile + ein Reiter + „… weitere“ = Mindestbreite des Editors (Rand des Editors: 8 px)
  const need = Math.ceil(head.clientWidth - avail + CODE_TAB_MIN + 100 + 8);
  if (need !== code.headMin) { code.headMin = need; codeFit(); }
  if (items.length * CODE_TAB_MIN <= avail) return;
  const more = el("button", "btn flat small", "");
  more.id = "codeMore";
  const fit = Math.max(1, Math.floor((avail - 100) / CODE_TAB_MIN));   // Platz für den Knopf „… weitere“
  const shown = new Set(s.tabs.slice(0, fit));
  if (s.active && !shown.has(s.active)) { shown.delete(s.tabs[fit - 1]); shown.add(s.active); }
  const hidden = s.tabs.filter((t) => !shown.has(t));
  s.tabs.forEach((t, i) => { if (items[i]) items[i].hidden = !shown.has(t); });
  more.textContent = T("codeView.more", hidden.length);
  more.title = hidden.map((t) => t.filePath || t.path).join("\n");
  more.onclick = (e) => {
    e.stopPropagation();
    const r = more.getBoundingClientRect();
    showMenu(r.left, r.bottom + 2, hidden.map((t) => [(t.commitShort ? t.commitShort + " · " : "") + t.name + (codeDirty(t) ? " *" : ""), () => codeActivate(t)]));
  };
  nav.after(more);
}
new ResizeObserver(() => requestAnimationFrame(() => { if (codeActive()) codeFitTabs(); })).observe($("#codeHead"));   // nächstes Bild: keine Schleife

/**
 * Datei als Reiter öffnen (oder zu ihm wechseln). Wie in VS Code (Wunsch des Nutzers 19.12.2026): neue Dateien kommen in
 * den Vorschau-Reiter (Name kursiv), der beim nächsten Öffnen ersetzt wird; fest wird er, sobald man darin etwas ändert
 * oder ihn doppelt anklickt.
 */
function codeOpen(path, newTab) {
  const s = codeSession();
  codeRemoveCommitTabs();   // Datei aus Ordner oder Git öffnen → Reiter des Commits schließen (Wunsch des Nutzers 19.12.2026)
  let t = s.tabs.find((x) => x.path === path);
  if (!t) {
    t = { path, name: path.split("/").pop(), model: null, preview: !newTab };   // „Als neuen Reiter öffnen“: gleich fest
    // nur der aktive Reiter wird ersetzt, wenn er eine unveränderte Vorschau ist (Wunsch des Nutzers 19.12.2026); sonst neuer Reiter
    // leere Seite ohne * (auch über ＋ angelegt) wird ebenfalls ersetzt
    const old = !newTab && (s.active?.preview || s.active?.untitled) && !codeDirty(s.active) && s.active.saving == null && !s.active.temp ? s.active : null;
    if (old) {
      s.tabs[s.tabs.indexOf(old)] = t;
      code.pending.delete(old.path);
      if (s.active === old) s.active = null;
      codeForget(old);
    } else s.tabs.push(t);
  } else if (newTab) t.preview = false;
  codeActivate(t);
}

/**
 * Leere Seite („Unbenannt-1“), Wunsch des Nutzers 19.12.2026: ohne offene Datei immer eine (auto = als Vorschau, die die
 * nächste geöffnete Datei ersetzt), sonst über ＋. Speichern fragt nach Ort und Namen (Start im Projektordner).
 */
let codeUntitledCount = 0;
function codeNewPage(auto) {
  const s = codeSession(); if (!s) return;
  const n = ++codeUntitledCount;
  const t = { path: "untitled:" + n, name: T("codeView.untitled", n), untitled: true, writable: true, preview: !!auto, model: null };
  s.tabs.push(t);
  codeActivate(t);
  codeEditorReady().then((monaco) => {
    t.model = monaco.editor.createModel("", "plaintext");
    t.saved = t.model.getAlternativeVersionId();
    if (codeSession()?.active === t) codeShowModel(t); else renderCodeTabs();
  }, () => {});
}
$("#codeNew").onclick = () => codeNewPage(false);

function codePin(t) {
  if (!t.preview) return;
  t.preview = false;
  renderCodeTabs(); codeRemember();
}

function codeActivate(t) {
  const s = codeSession();
  if (s.active && s.active !== t && s.active.model && !s.active.diff && !s.active.rendered && code.editor) s.active.view = code.editor.saveViewState();
  s.active = t;
  renderCodeTabs(); codeRemember();
  if (t.file) { codeShowFile(t); return; }
  if (!t.model) { if (!t.untitled) codeRequest(t.path); codeShowEmpty(T("codeView.loading")); return; }
  codeShowModel(t);
}

function codeRequest(path) {
  code.pending.add(path);
  post({ type: "fileOpen", path, folders: state.chat.folders });
}

/** Reiter schließen; mit Ungespeichertem erst fragen: Speichern und schließen, Ohne Speichern schließen, Abbrechen. */
function codeCloseTab(t) {
  if (!codeDirty(t)) { codeDropTab(t); return; }
  const box = el("div", "modal"), card = el("div", "modalContent");
  const save = el("button", "btn accent", T("codeView.close.save")), discard = el("button", "btn flat", T("codeView.close.discard"));
  const cancel = el("button", "btn flat", T("common.cancel")), bar = el("div", "dialogButtons");
  save.disabled = t.writable === false;
  bar.append(cancel, discard, save);
  card.append(el("h2", null, T("codeView.close.title2", t.name)), el("p", null, T("codeView.unsaved", t.name)), bar);
  box.append(card); document.body.append(box);
  const close = () => { box.remove(); removeEventListener("keydown", keys, true); };
  const keys = (e) => { if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); close(); } };
  addEventListener("keydown", keys, true);
  box.onmousedown = (e) => { if (e.target === box) close(); };
  cancel.onclick = close;
  discard.onclick = () => { close(); codeDropTab(t); };
  save.onclick = () => { close(); t.closeAfterSave = true; codeSave(t); };   // schließt erst, wenn C# das Speichern bestätigt
  (save.disabled ? cancel : save).focus();
}

function codeDropTab(t) {
  const s = codeSession(), i = s.tabs.indexOf(t);
  if (i < 0) return;
  s.tabs.splice(i, 1);
  if (s.active === t) {
    s.active = s.tabs[Math.min(i, s.tabs.length - 1)] || null;
    if (s.active) codeActivate(s.active); else codeNewPage(true);
  }
  codeForget(t);
  renderCodeTabs(); codeRemember();
}

/** Modelle eines geschlossenen Reiters freigeben (vorher vom Diff-Editor lösen). */
function codeForget(t) {
  codeDiffRelease(t);
  t.model?.dispose();
}

function codeShowEmpty(text) {
  $("#codeEmpty").textContent = text || T("codeView.empty");
  $("#codeEmpty").hidden = false; $("#codeHost").hidden = true; $("#codeDiffHost").hidden = true; $("#codeFileHost").hidden = true;
}

// ---------------- Editor

const codeTheme = () => isDark(currentLook().theme) ? "vs-dark" : "vs";
/** Nach applyTheme: Farben des Editors mitziehen. */
function codeApplyTheme() { if (code.editor || code.diff) window.monaco.editor.setTheme(codeTheme()); }

async function codeEditorReady() {
  let monaco;
  try { monaco = await loadMonaco(); }
  catch (e) { codeShowEmpty(T("codeView.loadFailed", e?.message || String(e))); throw e; }
  if (!code.editor) {
    code.editor = monaco.editor.create($("#codeHost"), {
      automaticLayout: true, theme: codeTheme(), fontSize: 13, scrollBeyondLastLine: false, minimap: { enabled: true },
      readOnlyMessage: { value: T("codeView.readOnly") },
    });
    code.editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, () => codeSave());
    code.editor.onDidChangeModelContent(codeContentChanged);
  }
  return monaco;
}

/** Stern „ungespeichert“ am Reiter: nur bei Wechsel sauber ↔ geändert neu zeichnen; geänderte Vorschau wird fest. */
function codeContentChanged() {
  const a = codeSession()?.active, tab = [...$("#codeTabs").children][codeSession().tabs.indexOf(a)];
  if (a?.preview && codeDirty(a)) { codePin(a); return; }
  if (tab && tab.classList.contains("dirty") !== codeDirty(a)) renderCodeTabs();
}

/** Sprache für Monaco aus Dateiname bzw. Endung (Liste von Monaco); sonst reiner Text. */
function codeLanguage(monaco, name) {
  const lower = name.toLowerCase(), ext = lower.includes(".") ? lower.slice(lower.lastIndexOf(".")) : "";
  const hit = monaco.languages.getLanguages().find((l) =>
    (l.filenames || []).some((f) => f.toLowerCase() === lower) || (ext && (l.extensions || []).some((e) => e.toLowerCase() === ext)));
  return hit?.id || "plaintext";
}

async function codeShowModel(t) {
  await codeEditorReady();
  if (codeSession()?.active !== t || !t.model) return;   // inzwischen anderer Reiter
  if (t.diff) { await codeShowDiff(t); return; }
  if (t.rendered) { codeShowRendered(t); return; }
  $("#codeEmpty").hidden = true; $("#codeDiffHost").hidden = true; $("#codeFileHost").hidden = true; $("#codeHost").hidden = false;
  code.editor.setModel(t.model);
  code.editor.updateOptions({ readOnly: t.writable === false });
  if (t.view) code.editor.restoreViewState(t.view);
  code.editor.focus();
  renderCodeTabs();
}

/**
 * Antwort auf fileOpen: gehört sie in den Editor? Text → Reiter füllen bzw. neu laden (rückgängig machbar); keine
 * Textdatei (Bild, PDF, Dokument …) → derselbe Reiter zeigt die Vorschau statt Monaco (Wunsch des Nutzers 19.12.2026).
 */
function codeTakesFile(m) {
  if (!code.pending.has(m.path)) return false;
  code.pending.delete(m.path);
  const s = codeSession(), t = s?.tabs.find((x) => x.path === m.path);
  if (!t) return true;
  if (m.text == null) {
    t.file = m;
    if (s.active === t) codeShowFile(t); else renderCodeTabs();
    return true;
  }
  t.file = null;
  codeFill(t, m);
  return true;
}

$("#codeRender").onclick = () => {
  const t = codeSession()?.active; if (!t?.model) return;
  if (!t.rendered && code.editor) t.view = code.editor.saveViewState();
  t.rendered = !t.rendered;
  codeShowModel(t);
};

/**
 * Fertige Seite (Markdown, AsciiDoc) aus dem Text des Editors, wie in der Dateiansicht. Haken und Doppelklick auf einen
 * Block (Markdown) ändern den Text im Editor: Reiter bekommt *, gespeichert wird wie sonst.
 */
async function codeShowRendered(t) {
  const host = $("#codeFileHost"), view = el("div", "docView content");
  host.innerHTML = ""; host.append(view);
  $("#codeEmpty").hidden = true; $("#codeHost").hidden = true; $("#codeDiffHost").hidden = true; host.hidden = false;
  renderCodeTabs();
  const kind = docKind(t.name);
  const file = { source: t.untitled ? "untitled" : "folder", path: t.path, name: t.name, editor: { text: () => t.model?.getValue() ?? "" } };
  if (t.writable !== false && kind === "markdown") file.applyEdit = async (text) => {
    if (!t.model) return;
    t.model.pushEditOperations([], [{ range: t.model.getFullModelRange(), text }], () => null);
    codeContentChanged(); renderCodeTabs();
    const top = view.scrollTop;
    await documentView(view, text, kind, file);
    view.scrollTop = top;
  };
  await documentView(view, t.model.getValue(), kind, file);
}

/** Reiter einer Datei ohne Text: Vorschau (wie im Dateibereich) über die ganze Fläche, unten Größe und ↗. */
function codeShowFile(t) {
  const m = t.file, host = $("#codeFileHost");
  host.innerHTML = "";
  const view = previewView(m.preview || { kind: "other" });
  if (m.preview?.kind === "image") view.classList.add("codeImage");
  const external = el("button", "btn flat small", "↗"); external.title = T("files.external");
  external.onclick = () => post({ type: "fileExternal", path: t.path, folders: state.chat.folders });
  const info = el("div", "codeFileInfo");
  info.append(el("span", "muted small", m.size + (m.preview?.modified ? " · " + m.preview.modified : "")), el("span", "spacer"), external);
  host.append(view, info);
  $("#codeEmpty").hidden = true; $("#codeHost").hidden = true; $("#codeDiffHost").hidden = true; host.hidden = false;
  renderCodeTabs();
}

async function codeFill(t, m) {
  const monaco = await codeEditorReady();
  if (t.model) t.model.pushEditOperations([], [{ range: t.model.getFullModelRange(), text: m.text }], () => null);
  else t.model = monaco.editor.createModel(m.text, codeLanguage(monaco, m.name || t.name));
  t.saved = t.model.getAlternativeVersionId();
  t.writable = !!m.writable;
  if (codeSession()?.active === t) codeShowModel(t); else renderCodeTabs();
}

function codeSave(t = codeSession()?.active) {
  if (!t?.model || t.writable === false || t.saving != null) return;
  t.saving = t.model.getAlternativeVersionId();
  if (t.untitled) {
    const name = t.name.includes(".") ? t.name : t.name + ".txt";
    post({ type: "codeSaveAs", tab: t.path, name, text: t.model.getValue(), folders: state.chat.folders });
    return;
  }
  post({ type: "fileSave", path: t.path, text: t.model.getValue(), folders: state.chat.folders });
}

/** Antwort auf fileSave: gehört sie zu einem Reiter? */
function codeFileSaved(m) {
  const t = codeSession()?.tabs.find((x) => x.path === m.path && x.saving != null);
  if (!t) return false;
  if (m.error) toast(T("codeView.notSaved", m.error), 5000);
  else { t.saved = t.saving; toast(T("codeView.saved")); }
  t.saving = null;
  const drop = t.closeAfterSave && !m.error;
  t.closeAfterSave = false;
  if (drop && !codeDirty(t)) codeDropTab(t); else renderCodeTabs();
  return true;
}

/** Antwort auf „Speichern unter“ einer leeren Seite: in einem Ort des Chats → wird ein normaler Reiter dieser Datei. */
async function codeSavedAs(m) {
  const t = codeSession()?.tabs.find((x) => x.path === m.tab);
  if (!t) return;
  const close = t.closeAfterSave && !m.error && !m.cancelled;
  t.closeAfterSave = false;
  if (m.cancelled || m.error) { t.saving = null; if (m.error) toast(T("codeView.notSaved", m.error), 5000); renderCodeTabs(); return; }
  t.saved = t.saving; t.saving = null; t.preview = false; t.name = m.name;
  const monaco = await codeEditorReady();
  if (t.model) monaco.editor.setModelLanguage(t.model, codeLanguage(monaco, m.name));
  if (m.path) { t.path = m.path; t.untitled = false; t.writable = true; foldersChanged(); toast(T("codeView.saved")); }
  else toast(T("codeView.savedOutside", m.full), 6000);   // außerhalb der Ordner des Chats: nächstes Speichern fragt wieder
  if (close && !codeDirty(t)) codeDropTab(t); else { renderCodeTabs(); codeRemember(); }
}

/**
 * Datei wurde außerhalb geändert (KI, Rückgängig): offenen Reiter neu laden, außer er hat Ungespeichertes. change: neue
 * Änderung der KI (fileChanged) → in der Code-Ansicht Vorher/Nachher zeigen (nicht, wenn der Nutzer sie eben erlaubt hat).
 */
function codeFileChanged(path, change) {
  const t = codeSession()?.tabs.find((x) => x.path === path && (x.model || x.file));
  const dirty = t && codeDirty(t);
  if (t) { if (dirty) toast(T("codeView.changedOutside", t.name), 6000); else codeRequest(path); }
  if (!change || !codeActive() || dirty || (change.kind !== "write" && change.kind !== "create")) return;
  if (code.acknowledged.delete(path)) return;
  code.pendingChanges.set(change.id, "merge");
  post({ type: "changeGet", id: change.id });
}

/** Umbenennen, Verschieben, Löschen im Baum: Reiter mitziehen bzw. schließen (Ungespeichertes bleibt offen). */
function codeFileAction(m) {
  const s = codeSession();
  if (!s || m.error) return;
  if (m.action === "rename" || (m.action === "move" && m.newPath && m.newPath !== m.path)) {
    for (const t of s.tabs)
      if (t.path === m.path || t.path.startsWith(m.path + "/")) { t.path = m.newPath + t.path.slice(m.path.length); t.name = t.path.split("/").pop(); }
  } else if (m.action === "delete") {
    for (const t of [...s.tabs]) if ((t.path === m.path || t.path.startsWith(m.path + "/")) && !codeDirty(t)) codeDropTab(t);
  } else return;
  renderCodeTabs(); codeRemember();
}

// ---------------- Vorher/Nachher der KI im Editor (Teil C, Entscheidungen des Nutzers 19.12.2026)
// Vorschlag: Rückfrage der KI vor dem Schreiben → eigener Reiter mit Diff, „Ablehnen“/„Erlauben“ wirken wie die Karte im Chat.
// Prüfen: die KI hat geschrieben → der Reiter der Datei zeigt den Diff gegen vorher; Rückgängig je Block über die Pfeile am
// Rand (Monaco), „Alle zurück“ nimmt nur die Blöcke der KI heraus (wie „Geändert“). Beides ändert nur den Editor: speichern.

async function codeDiffReady() {
  const monaco = await codeEditorReady();
  if (!code.diff) {
    code.diff = monaco.editor.createDiffEditor($("#codeDiffHost"), {
      automaticLayout: true, theme: codeTheme(), fontSize: 13, scrollBeyondLastLine: false,
      renderSideBySide: true, useInlineViewWhenSpaceIsLimited: true,   // schmal: eine Spalte
      renderMarginRevertIcon: true, renderGutterMenu: true, originalEditable: false, readOnlyMessage: { value: T("codeView.readOnly") },
    });
    const modified = code.diff.getModifiedEditor();
    modified.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, () => codeSave());
    modified.onDidChangeModelContent(codeContentChanged);
  }
  return monaco;
}

async function codeShowDiff(t) {
  await codeDiffReady();
  if (codeSession()?.active !== t || !t.diff) return;
  $("#codeEmpty").hidden = true; $("#codeHost").hidden = true; $("#codeFileHost").hidden = true; $("#codeDiffHost").hidden = false;
  code.diff.setModel({ original: t.diff.original, modified: t.model });
  code.diff.getModifiedEditor().updateOptions({ readOnly: t.writable === false });
  code.diff.getModifiedEditor().focus();
  renderCodeTabs();
}

/** Editor, in dem gerade getippt wird (bei Diff: die rechte Seite). */
const codeCurrentEditor = () => codeSession()?.active?.diff && code.diff ? code.diff.getModifiedEditor() : code.editor;

/** Diff eines Reiters beenden: Diff-Editor lösen, Vorher-Modell freigeben. */
function codeDiffRelease(t) {
  if (!t.diff) return;
  if (code.diff && code.diff.getModel()?.modified === t.model) code.diff.setModel(null);
  t.diff.original.dispose();
  t.diff = null;
}

/** Leiste über dem Editor: Vorschlag (Ablehnen/Erlauben) bzw. Änderung der KI (Alle zurück/Fertig). */
function codeDiffBar(t) {
  const bar = $("#codeDiffBar"); bar.innerHTML = "";
  bar.hidden = !t?.diff && !t?.commit;
  if (bar.hidden) return;
  const button = (text, title, cls, run) => { const b = el("button", "btn small " + cls, text); if (title) b.title = title; b.onclick = run; return b; };
  if (t.diff?.kind === "proposal") {
    bar.append(el("span", "muted small", T("codeView.proposal")),
      button(T("confirm.deny"), null, "", () => codeAnswer(t, false)),
      button(T("confirm.allow"), null, "accent", () => codeAnswer(t, true)));
  } else if (t.commit) {
    codeCommitBar(t, bar, button);
  } else {
    bar.append(el("span", "muted small", T(t.diff.kind === "git" ? "codeView.git.changes" : "codeView.review")),
      button(T("codeView.review.revertAll"), T("codeView.review.revertAll.title"), "flat", () => codeRevertAll(t)),
      button(T("codeView.review.done"), T("codeView.review.done.title"), "accent", () => { codeDiffRelease(t); codeShowModel(t); renderCodeTabs(); }));
  }
}

/** Rückfrage der KI mit Datei-Inhalt: in der Code-Ansicht zusätzlich als Reiter „Vorschlag“. */
async function codeProposal(m) {
  const c = m.change;
  if (!codeActive() || !c || (c.kind !== "write" && c.kind !== "create") || c.after == null) return;
  const monaco = await codeEditorReady();
  const s = codeSession(); if (!s || !confirmAnswers.has(m.id)) return;
  const name = c.path.split("/").pop(), lang = codeLanguage(monaco, name);
  const t = { path: "proposal:" + m.id, name, temp: true, writable: false, preview: false, confirmId: m.id, filePath: c.path,
    model: monaco.editor.createModel(c.after, lang) };
  t.diff = { kind: "proposal", original: monaco.editor.createModel(c.before ?? "", lang) };
  t.saved = t.model.getAlternativeVersionId();
  s.tabs.push(t);
  codeActivate(t);
}

function codeAnswer(t, allow) { confirmAnswers.get(t.confirmId)?.(allow); }

/** Rückfrage beantwortet (Karte, Reiter) oder erledigt: Vorschlags-Reiter weg; erlaubt → die Datei öffnen (ohne zweiten Diff). */
function codeConfirmClosed(id, allow) {
  const s = codeSession(), t = s?.tabs.find((x) => x.path === "proposal:" + id);
  if (!t) return;
  if (allow) code.acknowledged.add(t.filePath);
  codeDropTab(t);
  if (allow) codeOpen(t.filePath);
}

/** Antwort auf changeGet: gehört sie zur Code-Ansicht? Dann den Reiter der Datei mit Vorher/Nachher zeigen. */
function codeTakesChange(c) {
  const mode = code.pendingChanges.get(c.id);
  if (!mode) return false;
  code.pendingChanges.delete(c.id);
  codeReview(c, mode === "fresh");
  return true;
}

async function codeReview(c, fresh, kind = "review", newTab = false) {
  const monaco = await codeEditorReady();
  if (!codeSession()) return;
  codeOpen(c.path, newTab);
  const t = codeSession().tabs.find((x) => x.path === c.path);
  if (!t) return;
  if (t.diff?.kind === kind && !fresh) t.diff.after = c.after;   // weitere Änderung: „vorher“ bleibt der erste Stand
  else {
    codeDiffRelease(t);
    t.diff = { kind, original: monaco.editor.createModel(c.before ?? "", codeLanguage(monaco, t.name)), before: c.before ?? "", after: c.after };
  }
  renderCodeTabs();
  if (codeSession().active === t && t.model) codeShowModel(t);
}

/** „Alle zurück“: nur die Blöcke der KI herausnehmen (spätere eigene Änderungen bleiben), danach speichern. */
function codeRevertAll(t) {
  if (!t.model || t.diff?.after == null) return;
  const r = revertStep(t.diff.before, t.diff.after, t.model.getValue());
  if (r.failed) toast(T("change.revert.failedBlocks", r.failed, r.total), 6000);
  t.model.pushEditOperations([], [{ range: t.model.getFullModelRange(), text: r.text }], () => null);
  renderCodeTabs();
}

// ---------------- Git in der Code-Ansicht (Wunsch des Nutzers 19.12.2026): alles im Editor statt im Detailfeld des Dateibereichs.
// Geänderte Datei → ihr Reiter zeigt letzten Commit ↔ jetzt (rechts bearbeitbar, „Alle zurück“ = Stand des Commits).
// Commit im Verlauf → alle Reiter ohne Ungespeichertes schließen, dann je Datei des Commits ein Reiter mit Vorher/Nachher.

/** Rechtsklick „Als neuen Reiter öffnen“ bei einer geänderten Git-Datei: die nächste Antwort dazu kommt in einen neuen Reiter. */
function codeNextGitNewTab(path) { code.gitNewTab = path; }

/** Antwort auf gitFileDiff: in der Code-Ansicht übernehmen (Ergebnis true), sonst zeigt sie der Dateibereich. */
function codeGitFile(c) {
  if (!codeActive() || !c) return false;
  const newTab = code.gitNewTab === c.path; code.gitNewTab = null;   // Rechtsklick „Als neuen Reiter öffnen“
  if (c.kind !== "delete" && c.after != null) { codeReview(c, true, "git", newTab); return true; }
  if (c.kind !== "delete") { codeOpen(c.path, newTab); return true; }   // zu groß für Vorher/Nachher: nur öffnen
  codeEditorReady().then((monaco) => {   // gelöscht: Vorher gegen leer, nur lesen
    const s = codeSession(); if (!s) return;
    codeRemoveCommitTabs();
    const path = "gitdeleted:" + c.path, old = s.tabs.find((x) => x.path === path);
    if (old) codeDropTab(old);
    const lang = codeLanguage(monaco, c.path.split("/").pop());
    const t = { path, filePath: c.path, name: c.path.split("/").pop(), temp: true, writable: false, preview: false, model: monaco.editor.createModel("", lang) };
    t.diff = { kind: "git", original: monaco.editor.createModel(c.before ?? "", lang) };
    t.saved = t.model.getAlternativeVersionId();
    s.tabs.push(t); codeActivate(t);
  }, () => {});
  return true;
}

/** Antwort auf gitCommitFiles: Reiter des Commits zeigen. */
async function codeCommitFiles(m) {
  if (!codeActive()) return;
  if (m.error) { toast(m.error, 6000); return; }
  if (!m.files?.length) { toast(T("codeView.commit.empty")); return; }
  const monaco = await codeEditorReady();
  const s = codeSession(); if (!s) return;
  // stehen bleiben nur Reiter mit Ungespeichertem und offene Vorschläge der KI
  const keep = s.tabs.filter((t) => codeDirty(t) || t.saving != null || t.confirmId);
  for (const t of s.tabs) if (!keep.includes(t)) { code.pending.delete(t.path); codeForget(t); }
  s.tabs = keep; s.active = null;
  const short = m.hash.slice(0, 7), repo = m.repo || "";
  for (const f of m.files) {
    const name = f.path.split("/").pop(), lang = codeLanguage(monaco, name);
    const t = { path: "commit:" + m.hash + ":" + f.path, filePath: repo + "/" + f.path, name, temp: true, writable: false, preview: false,
      commit: m.hash, commitShort: short, subject: m.subject || "", status: f.status, oldPath: f.oldPath };
    if (f.binary) t.model = monaco.editor.createModel(T("codeView.commit.binary"), "plaintext");
    else {
      t.model = monaco.editor.createModel(f.after ?? "", lang);
      t.diff = { kind: "commit", original: monaco.editor.createModel(f.before ?? "", lang) };
    }
    t.saved = t.model.getAlternativeVersionId();
    s.tabs.push(t);
  }
  code.commit = m.hash;
  if (m.total > m.files.length) toast(T("codeView.commit.more", m.files.length, m.total), 6000);
  codeActivate(s.tabs.find((t) => t.commit === m.hash));
  if (typeof renderGit === "function") renderGit();   // gewählten Commit im Verlauf markieren
}

/** Leiste eines Commit-Reiters: Hash und Betreff, Status der Datei, Datei öffnen, Commit schließen. */
function codeCommitBar(t, bar, button) {
  // ohne Hash/Betreff: der Kurz-Hash steht schon am Reiter (Wunsch des Nutzers 19.12.2026); beides im Tooltip des Knopfs
  const st = { A: "codeView.commit.added", D: "codeView.commit.deleted", R: "codeView.commit.renamed" }[t.status];
  if (st) bar.append(el("span", "muted small", T(st) + (t.oldPath ? " ← " + t.oldPath : "")));
  // nur Symbole, Text im Tooltip (Platz sparen, Wunsch des Nutzers 19.12.2026)
  const open = button("📄", T("codeView.commit.open") + "\n" + t.filePath, "flat", () => codeOpen(t.filePath));
  open.disabled = t.status === "D";
  bar.append(open, button("✕", T("codeView.commit.close.title") + "\n" + t.commit + " " + t.subject, "flat", () => codeCloseCommit()));
}

/** Reiter des Commits still entfernen (ohne Umschalten dazwischen); danach öffnet der Aufrufer seinen Reiter. */
function codeRemoveCommitTabs() {
  const s = codeSession();
  if (!s?.tabs.some((t) => t.commit)) return;
  for (const t of s.tabs.filter((x) => x.commit)) codeForget(t);
  if (s.active?.commit) s.active = null;
  s.tabs = s.tabs.filter((t) => !t.commit);
  code.commit = null;
  if (typeof renderGit === "function") renderGit();
}

/** Alle Reiter des gezeigten Commits schließen. */
function codeCloseCommit() {
  const s = codeSession(); if (!s) return;
  for (const t of s.tabs.filter((x) => x.commit)) codeDropTab(t);
  code.commit = null;
  if (typeof renderGit === "function") renderGit();
}
