"use strict";
// Code-Anzeige für Rückfragen und Dateibereich: Hervorhebung (highlight.js), Diff (Myers, zeilenweise) und ein schlichter
// Editor (Textfeld über hervorgehobenem Text) mit Zeilennummern, Suchen/Ersetzen, Ein-/Ausrücken. Kein IDE-Ersatz.

/** Dateiendung → Sprache von highlight.js. */
const CODE_LANGS = {
  c: "c", h: "c", cpp: "cpp", cc: "cpp", cxx: "cpp", hpp: "cpp", hh: "cpp", hxx: "cpp", ino: "cpp",
  cs: "csharp", csx: "csharp", py: "python", pyw: "python", pyi: "python", sh: "bash", bash: "bash", zsh: "bash",
  java: "java", html: "xml", htm: "xml", xhtml: "xml", xml: "xml", xaml: "xml", axaml: "xml", csproj: "xml", vcxproj: "xml",
  props: "xml", targets: "xml", svg: "xml", resx: "xml", config: "xml", php: "php", phtml: "php", css: "css", scss: "scss",
  less: "less", md: "markdown", markdown: "markdown", adoc: "asciidoc", asciidoc: "asciidoc", asc: "asciidoc",
  ps1: "powershell", psm1: "powershell", psd1: "powershell", bat: "dos", cmd: "dos", js: "javascript", mjs: "javascript",
  cjs: "javascript", jsx: "javascript", ts: "typescript", tsx: "typescript", json: "json", yaml: "yaml", yml: "yaml",
  ini: "ini", toml: "ini", cfg: "ini", conf: "ini", sql: "sql", go: "go", rs: "rust", kt: "kotlin", kts: "kotlin",
  lua: "lua", rb: "ruby", pl: "perl", swift: "swift", vb: "vbnet", r: "r", diff: "diff", patch: "diff", mk: "makefile",
  // Git und Konfiguration
  gitignore: "bash", gitattributes: "bash", dockerignore: "bash", gitmodules: "ini", gitconfig: "ini", editorconfig: "ini",
  env: "bash", properties: "ini", reg: "ini", sln: "ini", jsonc: "json", json5: "json", lock: "yaml",
};
/** Reiner Text ohne Farben; alle anderen unbekannten Dateien bekommen Bash-Hervorhebung. */
const PLAIN_TEXT = new Set(["txt", "log", "text"]);
const MAX_HIGHLIGHT = 300000;   // längere Texte ohne Farben (sonst zu langsam)

/** Sprache für einen Dateinamen oder Pfad; null = ohne Hervorhebung. */
function langFor(name) {
  const base = String(name || "").split(/[\\/]/).pop().toLowerCase();
  const ext = base.includes(".") ? base.split(".").pop() : "";
  if (PLAIN_TEXT.has(ext)) return null;
  const lang = base === "makefile" ? "makefile" : CODE_LANGS[ext] || "bash";
  return window.hljs?.getLanguage(lang) ? lang : null;
}

const escapeHtml = (t) => t.replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" })[c]);
const normalizeNewlines = (t) => String(t ?? "").replace(/\r\n?/g, "\n");

function highlightHtml(text, lang) {
  if (!lang || text.length > MAX_HIGHLIGHT) return escapeHtml(text);
  try { return hljs.highlight(text, { language: lang, ignoreIllegals: true }).value; } catch { return escapeHtml(text); }
}

/** Hervorgehobenes HTML je Zeile; über Zeilen reichende <span> (z. B. Kommentare) werden je Zeile geschlossen und neu geöffnet. */
function highlightLines(text, lang) {
  const html = highlightHtml(text, lang);
  const lines = [], open = [];
  let line = "";
  const re = /(<span[^>]*>)|(<\/span>)|(\n)|([^<\n]+)/g;
  let m;
  while ((m = re.exec(html))) {
    if (m[1]) { open.push(m[1]); line += m[1]; }
    else if (m[2]) { open.pop(); line += m[2]; }
    else if (m[3]) { lines.push(line + "</span>".repeat(open.length)); line = open.join(""); }
    else line += m[4];
  }
  lines.push(line + "</span>".repeat(open.length));
  return lines;
}

// ------------------------------------------------------------------ Diff

/** Zeilen-Diff: Liste von {t:"=", a, b} / {t:"-", a} / {t:"+", b} (a/b = Zeilenindex vorher/nachher). */
function diffLines(a, b) {
  let start = 0;
  while (start < a.length && start < b.length && a[start] === b[start]) start++;
  let endA = a.length, endB = b.length;
  while (endA > start && endB > start && a[endA - 1] === b[endB - 1]) { endA--; endB--; }
  const middle = myers(a.slice(start, endA), b.slice(start, endB))
    // zu viele Unterschiede für den Vergleich: alles Alte raus, alles Neue rein
    ?? [...a.slice(start, endA).map((_, i) => ({ t: "-", a: i })), ...b.slice(start, endB).map((_, j) => ({ t: "+", b: j }))];
  const ops = [];
  for (let i = 0; i < start; i++) ops.push({ t: "=", a: i, b: i });
  for (const o of middle) ops.push({ t: o.t, a: o.a != null ? o.a + start : undefined, b: o.b != null ? o.b + start : undefined });
  for (let i = 0; i < a.length - endA; i++) ops.push({ t: "=", a: endA + i, b: endB + i });
  return ops;
}

function myers(a, b) {
  const n = a.length, m = b.length;
  if (!n) return b.map((_, j) => ({ t: "+", b: j }));
  if (!m) return a.map((_, i) => ({ t: "-", a: i }));
  const max = n + m, off = max, v = new Int32Array(2 * max + 2), trace = [];
  for (let d = 0; d <= max; d++) {
    if (d > 2500) return null;
    trace.push(v.slice(off - d, off + d + 1));
    for (let k = -d; k <= d; k += 2) {
      let x = (k === -d || (k !== d && v[off + k - 1] < v[off + k + 1])) ? v[off + k + 1] : v[off + k - 1] + 1;
      let y = x - k;
      while (x < n && y < m && a[x] === b[y]) { x++; y++; }
      v[off + k] = x;
      if (x >= n && y >= m) return backtrack(trace, n, m);
    }
  }
  return null;
}

function backtrack(trace, n, m) {
  const ops = [];
  let x = n, y = m;
  for (let d = trace.length - 1; d >= 0; d--) {
    if (d === 0) { while (x > 0 && y > 0) { ops.push({ t: "=", a: x - 1, b: y - 1 }); x--; y--; } break; }
    const vv = trace[d], get = (k) => vv[k + d], k = x - y;
    const prevK = (k === -d || (k !== d && get(k - 1) < get(k + 1))) ? k + 1 : k - 1;
    const prevX = get(prevK), prevY = prevX - prevK;
    while (x > prevX && y > prevY) { ops.push({ t: "=", a: x - 1, b: y - 1 }); x--; y--; }
    if (x === prevX) ops.push({ t: "+", b: y - 1 }); else ops.push({ t: "-", a: x - 1 });
    x = prevX; y = prevY;
  }
  return ops.reverse();
}

/** Blöcke eines Diffs a → b: {start, end, lines} = Zeilen a[start..end) werden durch lines ersetzt. */
function diffHunks(a, b) {
  const hunks = [];
  let cur = null, next = 0;   // next: nächste Zeile von a
  for (const o of diffLines(a, b)) {
    if (o.t === "=") { if (cur) { hunks.push(cur); cur = null; } next = o.a + 1; continue; }
    if (!cur) cur = { start: next, end: next, lines: [] };
    if (o.t === "-") { cur.end = o.a + 1; next = o.a + 1; } else cur.lines.push(b[o.b]);
  }
  if (cur) hunks.push(cur);
  return hunks;
}

/**
 * Einen Arbeitsschritt (before → after) aus dem heutigen Stand current herausnehmen, spätere Änderungen bleiben (wie
 * git revert). Ein Block wird nur zurückgesetzt, wenn seine Zeilen unverändert und zusammenhängend in current stehen
 * (reines Einfügen: auch die Nachbarzeilen). Ergebnis: {text, total, failed}.
 */
function revertStep(before, after, current) {
  before = normalizeNewlines(before); after = normalizeNewlines(after); current = normalizeNewlines(current);
  const B = before.split("\n"), A = after.split("\n"), C = current.split("\n");
  const hunks = diffHunks(A, B);   // after → before
  if (current === after) return { text: before, total: hunks.length, failed: 0 };
  const map = new Array(A.length + 1).fill(-1);   // Zeile von after → Zeile von current (nur unveränderte)
  for (const o of diffLines(A, C)) if (o.t === "=") map[o.a] = o.b;
  map[A.length] = C.length;   // Dateiende als Anker
  const at = (i) => (i < 0 ? -1 : map[i]);
  const edits = [];
  let failed = 0;
  for (const h of hunks) {
    let ok, from;
    if (h.start === h.end) {
      // reines Einfügen: die Nachbarzeilen müssen in current noch direkt aufeinander folgen
      from = h.start === 0 ? 0 : at(h.start - 1) + 1;
      ok = (h.start === 0 || at(h.start - 1) >= 0) && map[h.start] === from;
    } else {
      from = map[h.start];
      ok = from >= 0;
      for (let i = h.start + 1; ok && i < h.end; i++) ok = map[i] === from + (i - h.start);
    }
    if (ok) edits.push({ from, count: h.end - h.start, lines: h.lines }); else failed++;
  }
  // von hinten nach vorn, damit die Zeilennummern davor gültig bleiben
  for (const e of edits.reverse()) C.splice(e.from, e.count, ...e.lines);
  return { text: C.join("\n"), total: hunks.length, failed };
}

/** Zeile einer Code-Ansicht: Nummer(n), Zeichen, Inhalt. */
function codeRow(cls, oldNo, newNo, sign, html) {
  const r = el("div", "codeRow " + cls);
  r.append(el("span", "ln", oldNo ?? ""));
  if (newNo !== undefined) r.append(el("span", "ln", newNo ?? ""));
  if (sign !== undefined) r.append(el("span", "sign", sign));
  const c = el("code"); c.innerHTML = html || " "; r.append(c);
  return r;
}

/**
 * Diff als Element (vorher → nachher), geänderte Zeilen rot/grün mit 3 Zeilen Umgebung, dazwischen „⋯ n Zeilen“.
 * Ergebnis: {element, added, removed}.
 */
function renderDiff(before, after, lang) {
  before = normalizeNewlines(before); after = normalizeNewlines(after);
  const a = before.split("\n"), b = after.split("\n");
  const ops = diffLines(a, b);
  const ha = highlightLines(before, lang), hb = highlightLines(after, lang);
  const box = el("div", "codeView diff hljs");
  const show = new Array(ops.length).fill(false);
  ops.forEach((o, i) => { if (o.t !== "=") for (let j = Math.max(0, i - 3); j <= Math.min(ops.length - 1, i + 3); j++) show[j] = true; });
  let added = 0, removed = 0, hidden = 0;
  const gap = () => { if (hidden) { box.append(codeRow("gap", "", "", "", "⋯ " + T(hidden === 1 ? "code.unchanged.one" : "code.unchanged", hidden))); hidden = 0; } };
  ops.forEach((o, i) => {
    if (!show[i]) { hidden++; return; }
    gap();
    if (o.t === "=") box.append(codeRow("ctx", o.a + 1, o.b + 1, " ", hb[o.b]));
    else if (o.t === "-") { removed++; box.append(codeRow("del", o.a + 1, "", "−", ha[o.a])); }
    else { added++; box.append(codeRow("add", "", o.b + 1, "+", hb[o.b])); }
  });
  gap();
  if (!added && !removed) { box.innerHTML = ""; box.append(el("div", "muted small codeNote", T("code.noChange"))); }
  return { element: box, added, removed };
}

/** Text mit Zeilennummern und Hervorhebung (nur ansehen); maxLines: danach Hinweis. */
function renderCode(text, lang, maxLines) {
  const lines = highlightLines(normalizeNewlines(text), lang);
  const box = el("div", "codeView hljs");
  const count = maxLines ? Math.min(lines.length, maxLines) : lines.length;
  for (let i = 0; i < count; i++) box.append(codeRow("ctx", i + 1, undefined, undefined, lines[i]));
  if (count < lines.length) box.append(codeRow("gap", "", undefined, undefined, "⋯ " + T("code.more", lines.length - count)));
  return box;
}

// ------------------------------------------------------------------ Editor

/**
 * Schlichter Editor: Textfeld (unsichtbarer Text, sichtbarer Cursor) über dem hervorgehobenen Text, Zeilennummern links.
 * Strg+F suchen, Strg+H ersetzen, Tab/Umschalt+Tab ein-/ausrücken, Enter übernimmt die Einrückung, Strg+S speichern.
 * options: readOnly, onSave(text), onDirty(dirty). Ergebnis: {root, text(), setReadOnly(b), markClean(), focus(), find(replace)}.
 */
function createEditor(text, lang, options = {}) {
  text = normalizeNewlines(text);
  const root = el("div", "codeEditor");
  const bar = el("div", "findBar"); bar.hidden = true;
  const body = el("div", "editorBody");
  const gutter = el("div", "gutter"), gutterInner = el("div", "gutterInner");
  gutter.append(gutterInner);
  const area = el("div", "codeArea");
  const layer = el("pre", "codeLayer"), code = el("code", "hljs");
  layer.append(code);
  const marks = el("pre", "markLayer");
  const ta = el("textarea", "codeInput");
  ta.spellcheck = false; ta.wrap = "off"; ta.value = text; ta.readOnly = !!options.readOnly;
  ta.setAttribute("autocomplete", "off"); ta.setAttribute("autocapitalize", "off");
  area.append(layer, marks, ta);
  body.append(gutter, area);
  root.append(bar, body);

  let clean = text, timer = null;
  const unit = indentUnit(text);

  function render() {
    const t = ta.value;
    code.innerHTML = highlightHtml(t, lang) + "\n ";   // „\n “: letzte Leerzeile bleibt so hoch wie im Textfeld
    const lines = t.split("\n").length;
    if (gutterInner.childElementCount !== lines) gutterInner.textContent = Array.from({ length: lines }, (_, i) => i + 1).join("\n");
    gutter.style.width = (String(lines).length + 2) + "ch";
    if (!bar.hidden) find.update();
  }
  function sync() {
    const t = `translate(${-ta.scrollLeft}px, ${-ta.scrollTop}px)`;
    layer.style.transform = t; marks.style.transform = t;
    gutterInner.style.transform = `translateY(${-ta.scrollTop}px)`;
  }
  ta.addEventListener("scroll", sync);
  ta.addEventListener("input", () => {
    options.onDirty?.(ta.value !== clean);
    clearTimeout(timer); timer = setTimeout(render, ta.value.length > 50000 ? 300 : 80);
  });

  /** Text ersetzen, so dass Strg+Z funktioniert (execCommand; sonst setRangeText). */
  function insert(start, end, value) {
    ta.focus();
    ta.setSelectionRange(start, end);
    if (!document.execCommand("insertText", false, value)) {
      ta.setRangeText(value, start, end, "end");
      ta.dispatchEvent(new Event("input"));
    }
  }

  function indentLines(outdent) {
    const v = ta.value, s = ta.selectionStart, e = ta.selectionEnd;
    const ls = v.lastIndexOf("\n", s - 1) + 1;
    let le = v.indexOf("\n", e > s && v[e - 1] === "\n" ? e - 1 : e);
    if (le < 0) le = v.length;
    const block = v.slice(ls, le);
    const out = block.split("\n").map((l) => outdent ? removeIndent(l, unit) : (l.length ? unit + l : l)).join("\n");
    if (out === block) return;
    insert(ls, le, out);
    ta.setSelectionRange(ls, ls + out.length);
  }

  ta.addEventListener("keydown", (e) => {
    const ctrl = e.ctrlKey || e.metaKey;
    if (ctrl && e.key.toLowerCase() === "f") { e.preventDefault(); find.open(false); return; }
    if (ctrl && e.key.toLowerCase() === "h") { e.preventDefault(); find.open(!ta.readOnly); return; }
    if (ctrl && e.key.toLowerCase() === "s") { e.preventDefault(); if (!ta.readOnly) options.onSave?.(ta.value); return; }
    if (e.key === "Escape") { e.stopPropagation(); if (!bar.hidden) { e.preventDefault(); find.close(); } return; }   // Esc im Editor bricht keine Antwort ab
    if (ta.readOnly) return;
    if (e.key === "Tab") {
      e.preventDefault();
      const multi = ta.value.slice(ta.selectionStart, ta.selectionEnd).includes("\n");
      if (e.shiftKey || multi) indentLines(e.shiftKey);
      else insert(ta.selectionStart, ta.selectionEnd, unit);
      return;
    }
    if (e.key === "Enter" && !ctrl && !e.shiftKey && !e.altKey) {
      // Einrückung der aktuellen Zeile übernehmen
      const v = ta.value, ls = v.lastIndexOf("\n", ta.selectionStart - 1) + 1;
      const lead = /^[\t ]*/.exec(v.slice(ls, ta.selectionStart))[0];
      e.preventDefault();
      insert(ta.selectionStart, ta.selectionEnd, "\n" + lead);
    }
  });

  // ---------------- Suchen/Ersetzen
  const findInput = el("input"); findInput.placeholder = T("code.find"); findInput.spellcheck = false;
  const caseButton = el("button", "btn flat small", "Aa"); caseButton.title = T("code.matchCase");
  const prev = el("button", "btn flat small", "↑"); prev.title = T("code.prev");
  const next = el("button", "btn flat small", "↓"); next.title = T("code.next");
  const count = el("span", "muted small findCount");
  const replaceInput = el("input"); replaceInput.placeholder = T("code.replaceWith"); replaceInput.spellcheck = false;
  const replaceOne = el("button", "btn flat small", T("code.replace"));
  const replaceAll = el("button", "btn flat small", T("code.replaceAll"));
  const close = el("button", "btn flat small", "✕"); close.title = T("code.close");
  const replaceRow = el("span", "replaceRow"); replaceRow.append(replaceInput, replaceOne, replaceAll);
  bar.append(findInput, caseButton, prev, next, count, replaceRow, close);

  const find = {
    matches: [], current: -1, matchCase: false,
    open(replace) {
      bar.hidden = false; replaceRow.hidden = !replace;
      const sel = ta.value.slice(ta.selectionStart, ta.selectionEnd);
      if (sel && !sel.includes("\n")) findInput.value = sel;
      findInput.focus(); findInput.select();
      this.update(); if (this.matches.length) this.go(0, true);
    },
    close() { bar.hidden = true; marks.innerHTML = ""; this.matches = []; ta.focus(); },
    update() {
      const q = findInput.value, v = ta.value;
      this.matches = [];
      if (q) {
        const hay = this.matchCase ? v : v.toLowerCase(), needle = this.matchCase ? q : q.toLowerCase();
        for (let i = hay.indexOf(needle); i >= 0 && this.matches.length < 10000; i = hay.indexOf(needle, i + needle.length)) this.matches.push(i);
      }
      if (this.current >= this.matches.length) this.current = this.matches.length - 1;
      this.paint();
    },
    paint() {
      const v = ta.value, len = findInput.value.length;
      count.textContent = findInput.value ? (this.matches.length ? `${this.current + 1}/${this.matches.length}` : T("code.noMatches")) : "";
      if (!this.matches.length) { marks.innerHTML = ""; return; }
      let html = "", last = 0;
      this.matches.forEach((i, n) => {
        html += escapeHtml(v.slice(last, i)) + `<mark${n === this.current ? ' class="current"' : ""}>` + escapeHtml(v.slice(i, i + len)) + "</mark>";
        last = i + len;
      });
      marks.innerHTML = html + escapeHtml(v.slice(last)) + "\n ";
    },
    /** dir: +1/−1 ab der Auswahl; fromStart: ab dem Cursor einschließlich. */
    go(dir, fromStart) {
      if (!this.matches.length) { this.paint(); return; }
      const pos = fromStart ? ta.selectionStart : (dir > 0 ? ta.selectionEnd : ta.selectionStart);
      let i = dir > 0 ? this.matches.findIndex((m) => m >= pos) : this.matches.findLastIndex((m) => m < pos);
      if (i < 0) i = dir > 0 ? 0 : this.matches.length - 1;
      this.current = i;
      const start = this.matches[i];
      ta.setSelectionRange(start, start + findInput.value.length);
      scrollTo(start);
      this.paint();
    },
    replace() {
      const i = this.current, q = findInput.value;
      if (i < 0 || !q || ta.readOnly) return;
      const start = this.matches[i];
      insert(start, start + q.length, replaceInput.value);
      ta.setSelectionRange(start + replaceInput.value.length, start + replaceInput.value.length);
      render(); this.go(1, true); findInput.focus();
    },
    replaceAll() {
      const q = findInput.value;
      if (!q || ta.readOnly || !this.matches.length) return;
      const n = this.matches.length;
      const re = new RegExp(q.replace(/[.*+?^${}()|[\]\\]/g, "\\$&"), this.matchCase ? "g" : "gi");
      insert(0, ta.value.length, ta.value.replace(re, () => replaceInput.value));
      render(); findInput.focus();
      count.textContent = `${n} ersetzt`;
    },
  };
  findInput.addEventListener("input", () => { find.update(); find.go(1, true); });
  findInput.addEventListener("keydown", (e) => {
    if (e.key === "Enter") { e.preventDefault(); find.go(e.shiftKey ? -1 : 1); }
    if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); find.close(); }
  });
  replaceInput.addEventListener("keydown", (e) => {
    if (e.key === "Enter") { e.preventDefault(); find.replace(); }
    if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); find.close(); }
  });
  caseButton.onclick = () => { find.matchCase = !find.matchCase; caseButton.classList.toggle("on", find.matchCase); find.update(); };
  prev.onclick = () => find.go(-1); next.onclick = () => find.go(1);
  replaceOne.onclick = () => find.replace(); replaceAll.onclick = () => find.replaceAll();
  close.onclick = () => find.close();

  /** Stelle sichtbar machen (Zeile mittig, Spalte im Bild). */
  function scrollTo(index) {
    const before = ta.value.slice(0, index), line = before.split("\n").length - 1, col = index - before.lastIndexOf("\n") - 1;
    const lh = parseFloat(getComputedStyle(ta).lineHeight) || 18, cw = charWidth(ta);
    ta.scrollTop = Math.max(0, line * lh - ta.clientHeight / 2);
    const x = col * cw;
    if (x < ta.scrollLeft || x > ta.scrollLeft + ta.clientWidth - 40) ta.scrollLeft = Math.max(0, x - ta.clientWidth / 3);
    sync();
  }

  render();
  return {
    root,
    text: () => ta.value,
    /** Text von außen ersetzen (Bearbeiten in der fertigen Ansicht); meldet „geändert“ wie eine Eingabe. */
    setText(v) { ta.value = v; render(); options.onDirty?.(ta.value !== clean); },
    setReadOnly(b) { ta.readOnly = b; if (b) replaceRow.hidden = true; },
    markClean() { clean = ta.value; options.onDirty?.(false); },
    focus() { ta.focus(); },
    find: (replace) => find.open(replace && !ta.readOnly),
  };
}

/** Einrückung einer Datei: Tab, wenn Zeilen meist mit Tab beginnen, sonst 2 oder 4 Leerzeichen. */
function indentUnit(text) {
  let tabs = 0, two = 0, four = 0;
  for (const l of text.split("\n", 2000)) {
    if (l.startsWith("\t")) tabs++;
    else { const n = /^ */.exec(l)[0].length; if (n && n % 4 === 0) four++; else if (n === 2 || n % 4 === 2) two++; }
  }
  return tabs > two + four ? "\t" : two > four ? "  " : "    ";
}

function removeIndent(line, unit) {
  if (line.startsWith("\t")) return line.slice(1);
  const n = Math.min(/^ */.exec(line)[0].length, unit === "\t" ? 4 : unit.length);
  return line.slice(n);
}

let measuredCharWidth = 0;
function charWidth(ta) {
  if (measuredCharWidth) return measuredCharWidth;
  const s = el("span", null, "x".repeat(100));
  s.style.cssText = `position:absolute;visibility:hidden;white-space:pre;font:${getComputedStyle(ta).font}`;
  document.body.append(s);
  measuredCharWidth = s.getBoundingClientRect().width / 100 || 7.5;
  s.remove();
  return measuredCharWidth;
}
