// ------------------------------------------------------------------ Prompt-Karten im Bilder-Reiter
// Links Kategorien, Suche und Kartenraster, rechts die Szene: Karten antippen → Tags landen (mit Gewicht) im Prompt.
// Katalog mit deutschen Namen: cards/catalog.json (eigene Liste). Bilder: Paket von „danbooru_tag_mochi“ (bosen12,
// CC BY 4.0), lädt der Chat auf Wunsch nach <Datenordner>\cards\ (CardArt.cs). Farben und Muster sind keine eigenen
// Karten je Kleidungsstück: Sie werden auf eine Karte der Szene gelegt und stehen dann vor deren Tag („striped red
// skirt“). Figuren kommen vom Bild-MCP (GET /characters).

const cards = {
  catalog: null,              // { categories: [{ id, name, icon, groups: [{ name, nsfw?, cards: [[tag, deutsch], …] }] }] }
  known: new Map(),           // Tag → { de, cat, nsfw } aus dem Katalog
  order: new Map(),           // Kategorie-Id → Position (Reihenfolge im Prompt)
  art: { state: "unknown", base: "", files: null, credit: "" },
  colors: [], patterns: [],   // [[tag, deutsch, Farbwert?], …] aus dem Katalog
  colorable: new Set(),       // Tags, die Farbe und Muster annehmen (Gruppen mit "color": true)
  dual: new Set(),            // Tags mit Haupt- und Sekundärfarbe (Gruppen mit "dual": true)
  mark: null,                 // Karte der Szene, auf die Farbe und Muster gehen: { key, tag }
  exclusive: new Map(),       // Tag → [Set] Ausschluss-Gruppen: je Bereich höchstens eine Karte einer Gruppe
  // Szene: Figuren mit eigenen Karten, Allgemein, Ausschließen (Negativ), Rezept-Stile, Extras
  scene: { figures: [], general: [], negative: [], styles: [], extras: [] },   // Karten: { tag, weight, cat, color?, pattern? }
  target: null,               // Figur, zu der Karten-Klicks gehen (null = Allgemein)
  figures: null,              // Figuren vom Bild-MCP; null = noch nicht geladen, undefined = lädt
  figuresError: "",
  extrasList: null,           // Extras vom Bild-MCP (wie figures)
  extrasError: "",
  images: { characters: new Map(), extras: new Map() },   // Name → { src, nsfwLevel }
  recipeFamilies: null,       // Rezept → Modellfamilie (vom Bild-MCP)
  tab: "all",                 // Kategorie-Id, "all", "figures", "extras" oder "gallery"
};

/** Begriffe, die auf Minderjährige hindeuten: solche Karten gibt es nur in Gruppen mit "minor": true der eingebetteten
 *  (jugendfreien) Liste – nie bei NSFW (siehe nsfwContext), nie aus Zusatzkarten. */
const MINOR_TERMS = /\b(loli|lolis|lolicon|shota|shotas|shotacon|child|children|kid|kids|toddler|toddlers|infant|preteen|teen|teens|teenage|teenager|underage|aged down|young girl|young boy|little girl|little boy|elementary school|kindergarten|kinder|minderjährig)\b/i;
/** Zusätzlich gesperrt, sobald die Szene NSFW ist (NSFW nur mit Erwachsenen). */
const NSFW_MINOR_TERMS = /\b(school uniform|schoolgirl|schoolboy|serafuku|randoseru|school swimsuit|gym uniform|kindergarten uniform|flat chest|petite)\b/i;

// ---------------- Laden

// Katalog = eingebettete Liste (jugendfrei) + private Zusatzkarten vom Bild-MCP (cards.local.json, z. B. NSFW).
// NSFW-Karten stehen bewusst nicht im Repo und nicht in der exe.
let baseCategories = null, baseExclusive = [], localCategories = [], localState = null;   // localState: null | "loading" | "done"

fetch("cards/catalog.json").then((r) => r.json()).then((c) => {
  baseCategories = c.categories;
  cards.colors = c.colors || [];
  cards.patterns = c.patterns || [];
  baseExclusive = c.exclusive || [];
  buildCatalog();
}).catch((e) => console.warn("Kartenkatalog nicht geladen", e));
post({ type: "cardArt" });

/** Liste und Zusatzkarten zusammenführen (gleiche Kategorie-Id = Gruppen anhängen), Sperrliste anwenden. */
function buildCatalog() {
  if (!baseCategories) return;
  // Karten für Minderjährige (Kind, jugendlich …) nur aus der eingebetteten Liste, Gruppe "minor" und nie in NSFW-Gruppen
  const clean = (g, nsfw, base) => {
    const minor = base && !!g.minor && !g.nsfw && !nsfw;
    return { ...g, nsfw: !!g.nsfw || nsfw, minor, cards: (g.cards || []).filter(([t, de]) => t && (minor || (!MINOR_TERMS.test(t) && !MINOR_TERMS.test(de || "")))) };
  };
  const categories = baseCategories.map((k) => ({ ...k, groups: k.groups.map((g) => clean(g, false, true)) }));
  for (const k of localCategories) {
    if (!k?.id || !Array.isArray(k.groups)) continue;
    const groups = k.groups.map((g) => clean(g, k.id === "nsfw", false));
    const same = categories.find((x) => x.id === k.id);
    if (same) same.groups.push(...groups); else categories.push({ id: k.id, name: k.name || k.id, icon: k.icon || "🃏", groups });
  }
  cards.catalog = { categories };
  cards.known.clear(); cards.order.clear(); cards.colorable.clear(); cards.dual.clear();
  categories.forEach((k, i) => {
    cards.order.set(k.id, i);
    for (const g of k.groups) for (const [t, de] of g.cards) {
      if (!cards.known.has(t)) cards.known.set(t, { de: de || t, cat: k.id, group: g.name, nsfw: g.nsfw, minor: g.minor, figure: !!g.figure });
      if (g.color) cards.colorable.add(t);
      if (g.dual) cards.dual.add(t);
    }
  });
  cards.exclusive.clear();
  for (const list of [...baseExclusive, ...localCategories.flatMap((k) => k?.exclusive || [])]) {
    const set = new Set(list);
    for (const t of list) { if (!cards.exclusive.has(t)) cards.exclusive.set(t, []); cards.exclusive.get(t).push(set); }
  }
  showImageLeft();
}

/** Antwort des Chats mit den Zusatzkarten des Bild-MCP. */
function cardLocal(m) {
  localCategories = m.categories || [];
  localState = m.error ? null : "done";   // bei Fehler beim nächsten Werkzeugwechsel noch einmal
  buildCatalog();
}

/** Kategorie zeigen? Reine NSFW-Kategorien nur mit Haken „NSFW zeigen“; Reiter ohne Kategorie (Figuren, Galerie) immer. */
const categoryShown = (k) => !k || nsfwShown() || k.groups.some((g) => !g.nsfw);
const hasNsfwCards = () => [...cards.known.values()].some((c) => c.nsfw);

/** Alle Karten der Szene (Allgemein und Figuren). */
const sceneItems = () => [...cards.scene.general, ...cards.scene.figures.flatMap((f) => f.items)];
const isMinorCard = (tag) => !!cards.known.get(tag)?.minor;
/** NSFW im Spiel: NSFW-Werkzeug, Haken „NSFW zeigen“ oder NSFW-Karten in der Szene – dann keine Karten für Minderjährige. */
const nsfwContext = () => /nsfw/i.test($("#imageTool")?.value || "") || nsfwShown() || sceneItems().some((s) => cards.known.get(s.tag)?.nsfw);

/** Karten für Minderjährige aus der Szene nehmen (beim Wechsel zu NSFW). */
function dropMinorCards() {
  let n = 0;
  for (const key of allKeys()) {
    const list = listOf(key);
    for (let i = list.length - 1; i >= 0; i--) if (isMinorCard(list[i].tag)) { list.splice(i, 1); n++; }
  }
  if (n) toast(`${n} Alters-Karte(n) für Kinder/Jugendliche entfernt – NSFW nur mit Erwachsenen.`, 4000);
  return n;
}

/** Freie Person ohne LoRA (Karten „+ Mädchen“/„+ Junge“): girl_1, boy_2 … – der Bild-MCP kennt sie ohne Ordner;
 *  Merkmale (Haare, Augen, Kleidung, Alter …) kommen über die Karten an ihrem Block. */
const FREE_FIGURE = /^(girl|boy)_(\d{1,2})$/;
const isFree = (name) => FREE_FIGURE.test(name);
const freeLabel = (name) => { const m = FREE_FIGURE.exec(name); return `Person ${m[2]} (${m[1] === "girl" ? "Mädchen" : "Junge"})`; };

function addFreeFigure(kind) {
  const used = cards.scene.figures.map((f) => FREE_FIGURE.exec(f.name)).filter(Boolean).map((m) => +m[2]);
  let n = 1; while (used.includes(n)) n++;
  const name = `${kind}_${n}`;
  cards.scene.figures.push({ name, outfit: "default", items: [] });
  cards.target = name;
  sceneChanged();
}

/** Antwort des Chats zum Bildpaket: missing | loading (progress, text) | ready (base, files, credit). */
function cardArt(m) {
  if (m.state === "loading") { cards.art.state = "loading"; cards.art.progress = m.progress || 0; cards.art.text = m.text || "Kartenbilder werden geladen …"; showCardNote(); return; }
  cards.art = { state: m.state, base: m.base || cards.art.base, files: m.files || null, credit: m.credit || cards.art.credit, error: m.error || "" };
  showImageLeft();
}

/** Figuren vom Bild-MCP (ohne Bilder; die kommen einzeln als cardImage) und Rezept → Modellfamilie. */
function cardCharacters(m) {
  cards.figures = m.characters || [];
  cards.figuresError = m.error || "";
  if (m.recipeFamilies) cards.recipeFamilies = m.recipeFamilies;
  if (["figures", "extras"].includes(cards.tab)) showCardGrid();
  showScene();
}

/** Extras (Zusatz-LoRAs) vom Bild-MCP. */
function cardExtras(m) {
  cards.extrasList = m.extras || [];
  cards.extrasError = m.error || "";
  if (cards.tab === "extras") showCardGrid();
}

/** Bild einer Figur oder eines Extras (reference.png bzw. Vorschau von Civitai) ist da. */
function cardImage(m) {
  cards.images[m.kind]?.set(m.name, { src: m.src, nsfwLevel: m.nsfwLevel || 1 });
  for (const img of document.querySelectorAll(`#cardGrid .card[data-kind="${m.kind}"][data-name="${CSS.escape(m.name)}"] .cardPic`)) fillPic(img, m.kind, m.name);
}

// ---------------- Werkzeug, Rezept, Figuren und Extras des Werkzeugs

const currentImageTool = () => state.tools.find((x) => x.name === $("#imageTool").value);
const toolHasPrompt = () => !!currentImageTool()?.schema?.properties?.prompt;
const toolHas = (p) => !!currentImageTool()?.schema?.properties?.[p];
const promptField = () => $('#imageFields [data-field="prompt"]');
const negativeField = () => $('#imageFields [data-field="negative"]');
const nsfwShown = () => $("#cardNsfw").checked;

/** Figuren, die das gewählte Werkzeug kennt (aus der Beschreibung des Parameters character); null = keine Figuren. */
function toolFigures() {
  const d = currentImageTool()?.schema?.properties?.character?.description;
  if (!d) return null;
  return new Map([...(d.split("): ").pop() || "").matchAll(/([\w.-]+) = ([^,]*)/g)].map(([, n, a]) => [n, a.trim()]));
}

/** Extras, die das gewählte Werkzeug kennt (Namen aus der Beschreibung des Parameters extras). */
function toolExtras() {
  const d = currentImageTool()?.schema?.properties?.extras?.description;
  if (!d) return null;
  return new Set([...(d.split("Familie X: ").pop() || "").matchAll(/(?:^|; )([\w.-]+) \(/g)].map((m) => m[1]));
}

/** Rezept-Stile (mit LoRA) des Werkzeugs, aus der Werkzeugbeschreibung. */
const toolStyles = () => (toolHas("style") ? choicesFrom(currentImageTool().description).styles : []);

/** Modellfamilie des gewählten Rezepts (bei „automatisch“ des Standard-Rezepts); null = unbekannt (alles zeigen). */
function currentFamily() {
  const w = currentImageTool(); if (!w || !cards.recipeFamilies) return null;
  // Animation: die Karten beschreiben das Startbild – maßgeblich ist dessen Sticker-Rezept (Feld image_recipe)
  const start = $('#imageFields [data-field="image_recipe"]');
  let recipe = start ? start.value || currentImageTool()?.schema?.properties?.image_recipe?.description?.match(/Standard: ([\w.-]+)/)?.[1]
    : $('#imageFields [data-field="recipe"]')?.value;
  if (!recipe) recipe = choicesFrom(w.description).recipes.find((r) => r.isDefault)?.name;
  return (recipe && cards.recipeFamilies[recipe]) || null;
}
const fitsModel = (x) => { const f = currentFamily(); return !f || x.tags_only || !x.families || x.families.includes(f); };

// ---------------- Linke Seite: Reiter, Hinweis, Raster

/** Ansicht links: der gewählte Reiter; ohne Karten (Werkzeug ohne Prompt, Katalog fehlt) die Galerie. */
const cardsAvailable = () => toolHasPrompt() && !!cards.catalog;
const leftView = () => (cardsAvailable() ? cards.tab : "gallery");

function showImageLeft() {
  // NSFW-Schalter nur, wenn es NSFW-Karten gibt (private Zusatzkarten des Bild-MCP)
  $("#cardNsfw").parentElement.hidden = !hasNsfwCards();
  if (!categoryShown(cards.catalog?.categories.find((k) => k.id === cards.tab))) cards.tab = "all";
  if (cards.tab === "figures" && !toolFigures()) cards.tab = "all";
  if (cards.tab === "extras" && !toolExtras()) cards.tab = "all";
  const view = leftView();
  $("#cardTabs").hidden = !cardsAvailable();
  $("#cardTools").hidden = view === "gallery";
  $("#gallery").hidden = view !== "gallery";
  $("#cardGrid").hidden = view === "gallery";
  sceneBox.hidden = !toolHasPrompt();
  showCardTabs();
  showCardNote();
  if (view !== "gallery") showCardGrid();
  showScene();
}

function showCardTabs() {
  const bar = $("#cardTabs"); bar.innerHTML = "";
  if (!cards.catalog) return;
  const tab = (id, icon, name, title) => {
    const b = el("button", "cardTab" + (cards.tab === id && !$("#cardSearch").value.trim() ? " on" : ""));
    b.append(el("span", "icon", icon), el("span", null, name)); b.title = title || name;
    b.onclick = () => { $("#cardSearch").value = ""; cards.tab = id; showImageLeft(); if (id !== "gallery") $("#cardGrid").scrollTop = 0; };
    bar.append(b);
  };
  tab("all", "🗂", "Alle", "Alle Karten auf einen Blick");
  for (const k of cards.catalog.categories) if (categoryShown(k)) tab(k.id, k.icon, k.name);
  if (toolFigures()) tab("figures", "👤", "Figuren", "Figuren aus dem Figuren-Ordner des Bild-MCP");
  if (toolExtras()) tab("extras", "🧩", "Extras", "Zusatz-LoRAs (Kleidung, Pose, Stil …) aus dem Extras-Ordner des Bild-MCP");
  bar.append(el("span", "spacer"));
  tab("gallery", "🖼", "Galerie", "Bisher erzeugte Bilder");
}

/** Hinweis über dem Raster: Bildpaket fehlt (mit Knopf), lädt (mit Balken) oder Fehler. */
function showCardNote() {
  const n = $("#cardArtNote"); n.innerHTML = "";
  const a = cards.art;
  n.hidden = leftView() === "gallery" || ["figures", "extras"].includes(cards.tab) || (a.state !== "missing" && a.state !== "loading");
  if (n.hidden) return;
  if (a.state === "loading") {
    n.append(el("div", null, a.text));
    const bar = el("div", "cardProgress"); const fill = el("div"); fill.style.width = Math.round((a.progress || 0) * 100) + "%"; bar.append(fill); n.append(bar);
    return;
  }
  n.append(el("div", null, "Die Karten haben noch keine Bilder. Das Bildpaket (96 MB) kommt von GitHub aus dem Projekt „danbooru_tag_mochi“; die Bilder stehen unter CC BY 4.0."));
  if (a.error) n.append(el("div", "error", a.error));
  const b = el("button", "btn accent small", "Kartenbilder laden");
  b.onclick = () => { cards.art.state = "loading"; cards.art.progress = 0; cards.art.text = "Kartenbilder werden geladen …"; showCardNote(); post({ type: "cardArtDownload" }); };
  n.append(b);
}

function showCardGrid() {
  const g = $("#cardGrid"); g.innerHTML = "";
  if (!cards.catalog) return;
  const q = $("#cardSearch").value.trim().toLowerCase();
  if (q) { showSearch(g, q); return; }
  if (cards.tab === "figures") { showFigures(g); return; }
  if (cards.tab === "extras") { showExtras(g); return; }
  if (cards.tab === "all") {
    showPalette(g, cards.catalog.categories.filter(categoryShown));
    for (const k of cards.catalog.categories) {
      if (!categoryShown(k)) continue;
      g.append(el("h3", "cardCatHead", k.icon + " " + k.name));
      showGroups(g, k);
    }
    showCredit(g);
    return;
  }
  const k = cards.catalog.categories.find((c) => c.id === cards.tab);
  if (!k) return;
  showPalette(g, [k]);
  showGroups(g, k);
  showCredit(g);
}

/** Farb- und Musterkarten, oben im Raster stehend, sobald darunter Karten liegen, die sie annehmen. */
function showPalette(g, categories) {
  if (!categories.some((k) => k.groups.some((x) => x.color && (!x.nsfw || nsfwShown())))) return;
  const box = el("div", "cardPalette");
  for (const [kind, title, list] of [["color", "Farbe", cards.colors], ["pattern", "Muster", cards.patterns]]) {
    if (!list.length) continue;
    const row = el("div", "modRow"); row.append(el("span", "modTitle", title));
    for (const [value, de, paint] of list) {
      const b = el("button", "modCard"); b.dataset.kind = kind; b.dataset.value = value;
      b.title = `${de} (${value})\nKlick: auf die markierte Karte der Szene · Ziehen: auf eine Karte der Szene`;
      if (paint) { const dot = el("span", "modDot"); dot.style.background = paint; b.append(dot); }
      b.append(el("span", "modName", de));
      b.onclick = () => applyMod(kind, value);
      b.draggable = true;
      b.ondragstart = (e) => { e.dataTransfer.setData("text/x-mod", JSON.stringify({ kind, value })); e.dataTransfer.effectAllowed = "copy"; };
      row.append(b);
    }
    box.append(row);
  }
  box.append(el("div", "modTarget muted small"));
  g.append(box);
  showMark();
}

/** Die markierte Karte der Szene; null, wenn keine (mehr) markiert ist. */
function markedItem() {
  const m = cards.mark;
  return (m && listOf(m.key)?.find((s) => s.tag === m.tag)) || null;
}

/** Farbpalette auf den Stand bringen: Ziel nennen, dessen Farbe und Muster hervorheben. */
function showMark() {
  const s = markedItem();
  for (const t of document.querySelectorAll("#cardGrid .modTarget"))
    t.textContent = s ? `Gilt für: ${labelOf(s.tag)} – nochmal auf dieselbe Farbe entfernt sie` : "Erst eine Kleidungs-, Accessoire- oder Gegenstandskarte wählen, dann Farbe und Muster.";
  for (const b of document.querySelectorAll("#cardGrid .modCard")) b.classList.toggle("on", s?.[b.dataset.kind] === b.dataset.value);
}

/** Farbe oder Muster auf eine Karte der Szene legen (ohne Angabe: die markierte); dieselbe noch einmal nimmt sie weg. */
function applyMod(kind, value, key, tag, slot = "color") {
  if (tag) cards.mark = { key, tag };
  const s = markedItem();
  if (!s) { toast("Erst eine Karte in die Szene legen, die Farbe oder Muster haben kann (z. B. Kleidung).", 3500); return; }
  const field = kind === "color" && cards.dual.has(s.tag) ? slot : kind;
  if (s[field] === value) delete s[field]; else s[field] = value;
  if (!s.color) delete s.color2;   // Sekundärfarbe nur mit Hauptfarbe
  sceneChanged();
}

function showGroups(g, k) {
  // Rezept-Stile (mit LoRA) im Reiter Stil vorn
  if (k.id === "style" && toolStyles().length) {
    g.append(el("h4", "cardGroupHead", "Stile mit LoRA (je nach Rezept)"));
    const list = el("div", "cardList");
    for (const s of toolStyles()) {
      const b = el("button", "card styleLora" + (cards.scene.styles.includes(s) ? " on" : ""));
      b.title = `Rezept-Stil „${s}“: lädt zusätzlich eine Stil-LoRA`;
      const pic = el("div", "cardPic"); pic.append(el("span", "cardNoPic big", "🎨"));
      b.append(pic, el("span", "cardName", s), el("span", "cardTag", "Stil mit LoRA"));
      b.onclick = () => { toggleIn(cards.scene.styles, s); sceneChanged(); };
      list.append(b);
    }
    g.append(list);
  }
  for (const grp of k.groups) {
    if (grp.nsfw && !nsfwShown()) continue;
    if (grp.minor && nsfwContext()) continue;   // Kinder/Jugendliche nie zusammen mit NSFW
    if (!grp.cards.length) continue;
    g.append(el("h4", "cardGroupHead", grp.name));
    const list = el("div", "cardList");
    for (const [t, de] of grp.cards) list.append(cardEl(t, de, grp.nsfw));
    g.append(list);
  }
}

function showSearch(g, q) {
  const hits = [];
  const noMinor = nsfwContext();
  for (const [t, c] of cards.known) {
    if (c.nsfw && !nsfwShown()) continue;
    if (c.minor && noMinor) continue;
    if (t.includes(q) || c.de.toLowerCase().includes(q)) hits.push([t, c.de, c.nsfw]);
  }
  const shown = hits.slice(0, 400);
  g.append(el("h4", "cardGroupHead", hits.length ? `${hits.length} Treffer` + (hits.length > shown.length ? ` – die ersten ${shown.length}` : "") : "Keine Karte gefunden. Der Begriff lässt sich trotzdem rechts als eigener Text schreiben."));
  if (shown.some(([t]) => cards.colorable.has(t))) showPalette(g, cards.catalog.categories);
  const list = el("div", "cardList");
  for (const [t, de, nsfw] of shown) list.append(cardEl(t, de, nsfw));
  g.append(list);
  showCredit(g);
}

function showCredit(g) {
  if (cards.art.state === "ready" && cards.art.credit) g.append(el("p", "cardCredit muted small", "Kartenbilder: " + cards.art.credit + " (CC BY 4.0)"));
  g.append(el("p", "muted small", "Klick: in die Szene (zur markierten Figur bzw. „Allgemein“) · Rechtsklick: ausschließen ⛔ · Ziehen: auf eine Figur, „Allgemein“ oder „Ausschließen“"));
}

/** Zustand einer Tag-Karte: on (im Ziel), elsewhere (anderswo in der Szene), neg (ausgeschlossen). */
function cardState(b) {
  const tag = b.dataset.tag;
  const where = sceneWhere(tag);
  b.classList.toggle("on", where.includes(targetFor(tag)));
  b.classList.toggle("elsewhere", where.length > 0 && !where.includes(targetFor(tag)) && !where.includes("negative"));
  b.classList.toggle("neg", where.includes("negative"));
}

/** Dateiname eines Kartenbildes aus dem Tag (wie der Bild-MCP beim Erzeugen: Buchstaben und Ziffern, Rest „_“). */
function cardFileName(tag) {
  const n = [...tag].map((ch) => (/[\p{L}\p{N}]/u.test(ch) ? ch : "_")).join("").replace(/^_+|_+$/g, "").slice(0, 80);
  return (n || "card") + ".webp";
}

function cardEl(tag, de, nsfw) {
  const b = el("button", "card"); b.dataset.tag = tag;
  b.title = (de ? `${de}\n${tag}` : tag) + "\nKlick: in die Szene · Rechtsklick: ausschließen";
  const pic = el("div", "cardPic");
  // eigene Bilder zuerst (jugendfrei im Programm, NSFW im Datenordner); sonst das Mochi-Paket
  const own = (nsfw ? "https://nsfw.example/" : "cards/img/") + encodeURIComponent(cardFileName(tag));
  const file = cards.art.state === "ready" && cards.art.files?.[tag];
  const pack = file ? cards.art.base + encodeURIComponent(file) : "";
  if (own || pack) {
    const img = el("img"); img.loading = "lazy"; img.alt = ""; img.src = own;
    img.onerror = () => {
      if (pack && img.src !== pack) img.src = pack;
      else img.replaceWith(nsfw && !pack ? el("span", "cardNoPic big", "🔞") : el("span", "cardNoPic", tag));
    };
    pic.append(img);
  } else pic.append(nsfw ? el("span", "cardNoPic big", "🔞") : el("span", "cardNoPic", tag));
  b.append(pic, el("span", "cardName", de || tag));
  if (de) b.append(el("span", "cardTag", tag));
  b.onclick = () => clickCard(tag);
  b.oncontextmenu = (e) => { e.preventDefault(); e.stopPropagation(); toggleNegative(tag); };
  b.draggable = true;
  b.ondragstart = (e) => { e.dataTransfer.setData("text/x-card", JSON.stringify({ tag })); e.dataTransfer.effectAllowed = "copyMove"; };
  cardState(b);
  return b;
}

/** Bild einer Figur/eines Extras einsetzen; freizügige Civitai-Vorschauen nur mit „NSFW zeigen“, sonst verschwommen. */
function fillPic(pic, kind, name) {
  pic.innerHTML = "";
  const im = cards.images[kind].get(name);
  if (!im) { pic.append(el("span", "cardNoPic big", kind === "characters" ? "👤" : "🧩")); return; }
  const img = el("img"); img.alt = ""; img.src = im.src;
  if (im.nsfwLevel >= 4 && !nsfwShown()) { img.classList.add("veiled"); pic.title = "Freizügige Vorschau – mit „NSFW zeigen“ sichtbar"; }
  pic.append(img);
}

function loadingNote(g, what, kind) {
  const head = el("div", "bar"); head.append(el("h4", "cardGroupHead", what), el("span", "spacer"));
  const reload = el("button", "btn flat small", "⟳ neu laden"); reload.title = "Liste und Bilder neu vom Bild-MCP holen";
  reload.onclick = () => { if (kind === "characters") cards.figures = null; else cards.extrasList = null; cards.images[kind].clear(); showCardGrid(); };
  head.append(reload); g.append(head);
  const fam = currentFamily();
  if (fam) g.append(el("p", "muted small", `Nur mit LoRA für das Modell „${fam}“ (Rezept rechts). Bilder: reference.png im Ordner oder Vorschau von Civitai (Link in der Figur/im Extra).`));
}

/** Figuren-Reiter: nur Figuren, die Werkzeug und Modell kennen (beim NSFW-Werkzeug nur volljährige). */
function showFigures(g) {
  if (cards.figures === null) { cards.figures = undefined; post({ type: "cardCharacters" }); }
  if (cards.figures === undefined) { g.append(el("p", "muted", "Figuren werden geladen …")); return; }
  loadingNote(g, "Figuren", "characters");
  if (cards.figuresError) g.append(el("p", "error small", "Figuren nicht geladen: " + cards.figuresError));
  const allowed = toolFigures() || new Map();
  const byName = new Map(cards.figures.map((f) => [f.name, f]));
  const list = el("div", "cardList");
  // freie Personen ohne LoRA: jeder Klick legt eine neue an
  for (const [kind, label, icon] of [["girl", "Mädchen", "👧"], ["boy", "Junge", "👦"]]) {
    const b = el("button", "card figure free");
    b.title = `Neue Person ohne LoRA (${label}) – Haare, Augen, Kleidung, Alter … per Karten an ihrem Block in der Szene`;
    const pic = el("div", "cardPic"); pic.append(el("span", "cardNoPic big", icon));
    b.append(pic, el("span", "cardName", "+ " + label), el("span", "cardTag", "ohne LoRA"));
    b.onclick = () => addFreeFigure(kind);
    list.append(b);
  }
  let hidden = 0;
  for (const [name, display] of allowed) {
    const f = byName.get(name) || { name, display_name: display };
    if (!fitsModel(f)) { hidden++; continue; }
    const b = el("button", "card figure" + (figureIndex(name) >= 0 ? " on" : "")); b.dataset.kind = "characters"; b.dataset.name = name;
    b.title = name;
    const pic = el("div", "cardPic"); fillPic(pic, "characters", name);
    b.append(pic, el("span", "cardName", f.display_name || display || name));
    if (f.outfits?.length) b.append(el("span", "cardTag", "Outfits: " + f.outfits.join(", ")));
    b.onclick = () => toggleFigure(name);
    list.append(b);
  }
  g.append(list);
  if (list.children.length <= 2) g.append(el("p", "muted", "Keine Figuren mit LoRA für dieses Werkzeug und Modell."));
  if (hidden) g.append(el("p", "muted small", `${hidden} weitere Figur(en) ohne LoRA für dieses Modell ausgeblendet.`));
  g.append(el("p", "muted small", "Neue Figuren legt „setup-character.bat“ im Ordner ComfyUI-MCP an."));
}

/** Extras-Reiter: Zusatz-LoRAs, die Werkzeug und Modell kennen. */
function showExtras(g) {
  if (cards.extrasList === null) { cards.extrasList = undefined; post({ type: "cardExtras" }); if (cards.figures === null) { cards.figures = undefined; post({ type: "cardCharacters" }); } }
  if (cards.extrasList === undefined) { g.append(el("p", "muted", "Extras werden geladen …")); return; }
  loadingNote(g, "Extras", "extras");
  if (cards.extrasError) g.append(el("p", "error small", "Extras nicht geladen: " + cards.extrasError));
  const allowed = toolExtras() || new Set();
  const list = el("div", "cardList");
  let hidden = 0;
  for (const x of cards.extrasList) {
    if (!allowed.has(x.name)) continue;
    if (!fitsModel(x)) { hidden++; continue; }
    const b = el("button", "card extra" + (cards.scene.extras.includes(x.name) ? " on" : "")); b.dataset.kind = "extras"; b.dataset.name = x.name;
    b.title = [x.display_name, x.kind, x.description].filter(Boolean).join("\n");
    const pic = el("div", "cardPic"); fillPic(pic, "extras", x.name);
    b.append(pic, el("span", "cardName", x.display_name || x.name), el("span", "cardTag", x.kind || ""));
    b.onclick = () => { toggleIn(cards.scene.extras, x.name); sceneChanged(); };
    list.append(b);
  }
  g.append(list);
  if (!list.children.length) g.append(el("p", "muted", "Keine Extras für dieses Werkzeug und Modell."));
  if (hidden) g.append(el("p", "muted small", `${hidden} weitere(s) Extra(s) ohne LoRA für dieses Modell ausgeblendet.`));
}

// ---------------- Szene (rechts): Figuren-Blöcke, Allgemein, Ausschließen

/** Kategorien, deren Karten zu einer Figur gehören (Haare, Gesicht, Körper, Kleidung, Schuhe, Accessoires, Pose, NSFW). */
const FIGURE_CATS = new Set(["hair", "face", "body", "clothes", "legs", "accessories", "pose", "nsfw"]);
const CLOTHING_CATS = new Set(["clothes", "legs"]);
const catOf = (tag) => cards.known.get(tag)?.cat || "things";
const labelOf = (tag) => cards.known.get(tag)?.de || tag;
const figureIndex = (name) => cards.scene.figures.findIndex((f) => f.name === name);
const toggleIn = (list, v) => { const i = list.indexOf(v); if (i >= 0) list.splice(i, 1); else list.push(v); };

/** Liste eines Bereichs: "general", "negative" oder "fig:<name>". */
function listOf(key) {
  if (key === "general") return cards.scene.general;
  if (key === "negative") return cards.scene.negative;
  return cards.scene.figures.find((f) => "fig:" + f.name === key)?.items || null;
}
const allKeys = () => ["general", "negative", ...cards.scene.figures.map((f) => "fig:" + f.name)];
const sceneWhere = (tag) => allKeys().filter((k) => listOf(k).some((s) => s.tag === tag));

/** Wohin ein Klick eine Karte legt: Figuren-Merkmale zur markierten Figur, alles andere nach „Allgemein“. */
function targetFor(tag) {
  const t = cards.target && figureIndex(cards.target) >= 0 ? "fig:" + cards.target : null;
  return t && (FIGURE_CATS.has(catOf(tag)) || cards.known.get(tag)?.figure) ? t : "general";
}

/** Karte in einen Bereich legen; Karten derselben Ausschluss-Gruppe (z. B. zweite Haarfarbe) fliegen dort raus. */
function addTo(key, tag, weight = 1, mods = {}) {
  const list = listOf(key); if (!list) return;
  if (key !== "negative") {
    for (const set of cards.exclusive.get(tag) || [])
      for (let i = list.length - 1; i >= 0; i--) if (list[i].tag !== tag && set.has(list[i].tag)) list.splice(i, 1);
    removeFrom("negative", tag);
    // Kleidung an einer Figur: deren Standard-Outfit weglassen
    const fig = cards.scene.figures.find((f) => "fig:" + f.name === key);
    if (fig && CLOTHING_CATS.has(catOf(tag))) fig.outfit = "none";
  } else for (const k of allKeys()) if (k !== "negative") removeFrom(k, tag);
  let item = list.find((s) => s.tag === tag);
  if (!item) list.push(item = { tag, weight, cat: catOf(tag) });
  if (mods.color) item.color = mods.color;
  if (mods.color2 && item.color) item.color2 = mods.color2;
  if (mods.pattern) item.pattern = mods.pattern;
  // die zuletzt gewählte färbbare Karte ist das Ziel für Farbe und Muster
  if (cards.colorable.has(tag) && key !== "negative") cards.mark = { key, tag };
}
function removeFrom(key, tag) {
  const list = listOf(key); if (!list) return;
  const i = list.findIndex((s) => s.tag === tag); if (i >= 0) list.splice(i, 1);
}

function clickCard(tag) {
  if (isMinorCard(tag) && nsfwContext()) { toast("NSFW nur mit Erwachsenen.", 3000); return; }
  const key = targetFor(tag);
  if (listOf(key).some((s) => s.tag === tag)) removeFrom(key, tag); else addTo(key, tag);
  sceneChanged();
}

function toggleNegative(tag) {
  if (cards.scene.negative.some((s) => s.tag === tag)) removeFrom("negative", tag); else addTo("negative", tag);
  sceneChanged();
}

function toggleFigure(name) {
  const i = figureIndex(name);
  if (i >= 0) { cards.scene.figures.splice(i, 1); if (cards.target === name) cards.target = null; }
  else { cards.scene.figures.push({ name, outfit: "default", items: [] }); cards.target = name; }
  sceneChanged();
}

function sceneChanged() {
  showScene();
  showMark();
  for (const b of document.querySelectorAll("#cardGrid .card[data-tag]")) cardState(b);
  for (const b of document.querySelectorAll("#cardGrid .card.figure")) b.classList.toggle("on", figureIndex(b.dataset.name) >= 0);
  for (const b of document.querySelectorAll("#cardGrid .card.extra")) b.classList.toggle("on", cards.scene.extras.includes(b.dataset.name));
  for (const b of document.querySelectorAll("#cardGrid .card.styleLora")) b.classList.toggle("on", cards.scene.styles.includes(b.querySelector(".cardName").textContent));
}

/** Tag samt Muster und Farbe, z. B. „striped red skirt“. */
const fullTag = (s) => cards.dual.has(s.tag)
  ? [s.tag, s.color && `${s.color} hair`, s.color2 && `${s.color2} hair`].filter(Boolean).join(", ")
  : [s.pattern, s.color, s.tag].filter(Boolean).join(" ");

/** Tag für den Prompt: Klammern maskieren, Gewicht ≠ 1 als (tag:1.2). */
function sceneToken(s) {
  const t = fullTag(s).replace(/([()])/g, "\\$1");
  return s.weight === 1 ? t : `(${t}:${s.weight.toFixed(1)})`;
}
const sorted = (list) => [...list].sort((a, b) => (cards.order.get(a.cat) ?? 99) - (cards.order.get(b.cat) ?? 99));

/** Prompt an Kommas teilen, aber nicht innerhalb von Klammern. */
function splitPrompt(v) {
  const out = []; let depth = 0, cur = "";
  for (let i = 0; i < v.length; i++) {
    const c = v[i];
    if (c === "\\") { cur += c + (v[i + 1] || ""); i++; continue; }
    if (c === "(" || c === "[") depth++;
    if ((c === ")" || c === "]") && depth > 0) depth--;
    if (c === "," && depth === 0) { out.push(cur.trim()); cur = ""; continue; }
    cur += c;
  }
  out.push(cur.trim());
  return out.filter(Boolean);
}

/** Was an den Bild-MCP geht: Prompt (Allgemein + eigener Text), Figuren mit Merkmalen und Outfit, Negativ, Stile, Extras. */
function composeArgs() {
  const own = (promptField()?.value || "").trim();
  const figs = toolHas("character") ? cards.scene.figures : [];
  const out = { prompt: [...sorted(cards.scene.general).map(sceneToken), own].filter(Boolean).join(", ") };
  if (figs.length) {
    out.character = figs.map((f) => f.name).join(", ");
    const details = figs.filter((f) => f.items.length).map((f) => f.name + ": " + sorted(f.items).map(sceneToken).join(", "));
    if (details.length) out.character_details = details.join("; ");
    const outfits = figs.filter((f) => f.outfit !== "default");
    if (outfits.length) out.outfit = figs.length === 1 ? figs[0].outfit : outfits.map((f) => f.name + "=" + f.outfit).join(", ");
  }
  const neg = [...sorted(cards.scene.negative).map(sceneToken), (negativeField()?.value || "").trim()].filter(Boolean);
  if (neg.length) out.negative = neg.join(", ");
  if (cards.scene.styles.length && toolHas("style")) out.style = cards.scene.styles.join("+");
  if (cards.scene.extras.length && toolHas("extras")) out.extras = cards.scene.extras.join(", ");
  return out;
}

/** Begriff aus einem Prompt: „(tag:1.2)“ → Gewicht, maskierte Klammern zurück. */
function parseToken(t) {
  const m = t.match(/^\((.+):([0-9.]+)\)$/);
  const tag = (m ? m[1] : t).replace(/\\([()])/g, "$1").trim();
  const weight = m ? Math.min(1.5, Math.max(0.5, Math.round(parseFloat(m[2]) * 10) / 10)) : 1;
  return { tag, weight };
}

/** „striped red skirt“ → Karte „skirt“ mit Muster und Farbe. Eigene Karten („red hair“) bleiben, wie sie sind;
 *  null = keine Karte. */
function parseCard(t) {
  const p = parseToken(t);
  if (cards.known.has(p.tag)) return p;
  let rest = p.tag;
  const mods = {};
  for (let found = true; found;) {
    found = false;
    for (const [kind, list] of [["color", cards.colors], ["pattern", cards.patterns]]) {
      const m = !mods[kind] && list.find(([v]) => rest.startsWith(v + " "));
      if (m) { mods[kind] = m[0]; rest = rest.slice(m[0].length + 1); found = true; }
    }
    if (found && cards.colorable.has(rest)) return { tag: rest, weight: p.weight, ...mods };
  }
  return null;
}

/** Szene aus den Angaben eines fertigen Bildes („Prompt anzeigen“ → „In Bilder übernehmen“). Bekannte Begriffe werden
 *  wieder Karten, der Rest eigener Text bzw. freier Negativ-Prompt. Gibt {own, ownNegative} für die Textfelder zurück. */
function cardsLoad(meta) {
  cards.scene = { figures: [], general: [], negative: [], styles: [], extras: [] };
  cards.target = null;
  cards.mark = null;
  const own = [], ownNegative = [];
  for (const t of splitPrompt(meta.prompt || "")) {
    const p = parseCard(t);
    if (p) addTo("general", p.tag, p.weight, p); else own.push(t);
  }
  const names = String(meta.character || "").split(",").map((s) => s.trim()).filter(Boolean);
  for (const n of names) cards.scene.figures.push({ name: n, outfit: "default", items: [] });
  // Merkmale je Figur: „figur_a: red hair, skirt; figur_b: black hair“ – auch unbekannte Begriffe bleiben am Chip
  for (const part of String(meta.character_details || "").split(";")) {
    const i = part.indexOf(":"); if (i < 0) continue;
    const key = "fig:" + part.slice(0, i).trim();
    if (!listOf(key)) continue;
    for (const t of splitPrompt(part.slice(i + 1))) { const p = parseCard(t) || parseToken(t); if (p.tag) addTo(key, p.tag, p.weight, p); }
  }
  // Outfit nach den Merkmalen setzen (Kleidungskarten stellen es sonst auf „Keins“): ein Wert oder „figur=wert, …“
  const outfit = String(meta.outfit || "").trim();
  if (outfit.includes("=")) {
    for (const part of outfit.split(",")) {
      const [n, v] = part.split("=").map((s) => s.trim());
      const f = cards.scene.figures.find((x) => x.name === n); if (f && v) f.outfit = v;
    }
  } else if (outfit) for (const f of cards.scene.figures) f.outfit = outfit;
  if (cards.scene.figures.length) cards.target = cards.scene.figures[0].name;
  for (const t of splitPrompt(meta.negative || "")) {
    const p = parseCard(t);
    if (p) addTo("negative", p.tag, p.weight, p); else ownNegative.push(t);
  }
  cards.scene.styles = String(meta.style || "").split("+").map((s) => s.trim()).filter(Boolean);
  cards.scene.extras = String(meta.extras || "").split(",").map((s) => s.trim()).filter(Boolean);
  return { own: own.join(", "), ownNegative: ownNegative.join(", ") };
}

// Szene-Bereich (aus index.html) und „Fertiger Prompt“ – werden beim Werkzeugwechsel neu in die Felder gesetzt
const sceneBox = $("#scene");
const finalBox = el("details", "finalPrompt");
finalBox.append(el("summary", "muted small", "Fertiger Prompt (zum Nachsehen und Bearbeiten)"));
const finalText = el("textarea"); finalText.rows = 4;
finalText.title = "Was als Prompt gesendet wird. Änderungen hier: gelöschte Karten-Begriffe verlassen die Szene, neue Begriffe werden eigener Text.";
const finalInfo = el("div", "muted small finalInfo");
finalBox.append(finalText, finalInfo);

/** Bearbeiteter fertiger Prompt → Szene und eigener Text. */
finalText.onchange = () => {
  const tokens = splitPrompt(finalText.value);
  const now = new Set(tokens);
  const general = new Set(cards.scene.general.map(sceneToken));
  for (const s of [...cards.scene.general]) if (!now.has(sceneToken(s))) removeFrom("general", s.tag);
  const own = tokens.filter((t) => !general.has(t));
  if (promptField()) promptField().value = own.join(", ");
  sceneChanged();
};

function showFinal() {
  const a = composeArgs();
  if (document.activeElement !== finalText) finalText.value = a.prompt;
  const lines = [];
  if (a.character) lines.push("Figuren: " + (a.character_details || a.character) + (a.outfit ? "  ·  Outfit: " + a.outfit : ""));
  if (a.negative) lines.push("Negativ: " + a.negative);
  if (a.style) lines.push("Stile: " + a.style);
  if (a.extras) lines.push("Extras: " + a.extras);
  finalInfo.textContent = lines.join("\n");
}

/** Chip einer Karte mit Gewicht; ziehbar zwischen den Bereichen. */
function chipEl(s, key) {
  const c = el("span", "chip" + (cards.known.get(s.tag)?.nsfw ? " nsfw" : "") + (key === "negative" ? " neg" : "")); c.title = s.tag;
  const k = cards.catalog?.categories.find((x) => x.id === s.cat), group = cards.known.get(s.tag)?.group;
  const name = el("span", "chipName", key === "negative" ? "⛔ " : (k ? k.icon + " " : ""));
  if (group) name.append(el("span", "chipGroup", group + ": "));
  name.append(labelOf(s.tag));
  c.title = fullTag(s);
  const color = cards.colors.find(([v]) => v === s.color), pattern = cards.patterns.find(([v]) => v === s.pattern);
  if (color || pattern) {
    const mod = el("span", "chipMod");
    if (color) { const dot = el("span", "modDot"); dot.style.background = color[2]; mod.append(dot); }
    mod.append([color?.[1], pattern?.[1]].filter(Boolean).join(", "));
    name.append(mod);
  }
  if (cards.dual.has(s.tag)) {
    const dots = el("span", "slotDots");
    for (const slot of ["color", "color2"]) {
      const v = s[slot], cc = cards.colors.find(([x]) => x === v);
      const dot = el("span", "slotDot" + (slot === "color2" ? " second" : ""));
      dot.dataset.slot = slot;
      dot.title = (slot === "color" ? "Hauptfarbe" : "Sekundärfarbe") + (cc ? `: ${cc[1]}` : " (leer)") + "\nFarbe hierher ziehen";
      dot.style.background = cc ? cc[2] : "transparent";
      dot.addEventListener("dragover", (e) => { if (e.dataTransfer.types.includes("text/x-mod")) { e.preventDefault(); e.stopPropagation(); dot.classList.add("dropTarget"); } });
      dot.addEventListener("dragleave", () => dot.classList.remove("dropTarget"));
      dot.addEventListener("drop", (e) => {
        const raw = e.dataTransfer.getData("text/x-mod"); if (!raw) return;
        e.preventDefault(); e.stopPropagation(); dot.classList.remove("dropTarget");
        const d = JSON.parse(raw);
        if (d.kind !== "color") { toast("Auf die Punkte nur Farben ziehen, Muster auf den Namen.", 3000); return; }
        const s2 = listOf(key).find((x) => x.tag === s.tag); if (!s2) return;
        if (slot === "color2" && !s2.color) { toast("Erst die Hauptfarbe setzen.", 3000); return; }
        s2[slot] = d.value;
        sceneChanged();
      });
      dots.append(dot);
    }
    name.append(dots);
  }
  c.append(name);
  if (cards.colorable.has(s.tag)) {
    // Farbe und Muster: Klick auf den Namen markiert die Karte, eine Farbkarte lässt sich auch direkt darauf ziehen
    c.classList.add("colorable");
    if (cards.mark?.key === key && cards.mark.tag === s.tag) c.classList.add("marked");
    c.title += "\nKlick: für Farbe und Muster markieren";
    name.onclick = () => { cards.mark = { key, tag: s.tag }; sceneChanged(); };
    c.addEventListener("dragover", (e) => { if (e.dataTransfer.types.includes("text/x-mod")) { e.preventDefault(); c.classList.add("dropTarget"); } });
    c.addEventListener("dragleave", () => c.classList.remove("dropTarget"));
    c.addEventListener("drop", (e) => {
      const raw = e.dataTransfer.getData("text/x-mod"); if (!raw) return;
      e.preventDefault(); e.stopPropagation();
      const d = JSON.parse(raw);
      const s2 = listOf(key).find((x) => x.tag === s.tag);
      if (s2?.[d.kind] === d.value) delete s2[d.kind];   // Ziehen setzt immer, nimmt nie weg
      applyMod(d.kind, d.value, key, s.tag);
    });
  }
  if (key !== "negative") {
    const step = (d) => { s.weight = Math.round(Math.min(1.5, Math.max(0.5, s.weight + d)) * 10) / 10; sceneChanged(); };
    const minus = el("button", "chipStep", "−"); minus.title = "Weniger Gewicht"; minus.onclick = () => step(-0.1);
    const w = el("span", "chipWeight" + (s.weight !== 1 ? " set" : ""), s.weight.toFixed(1)); w.title = "Gewicht – Klick setzt auf 1.0 zurück";
    w.onclick = () => { s.weight = 1; sceneChanged(); };
    const plus = el("button", "chipStep", "+"); plus.title = "Mehr Gewicht"; plus.onclick = () => step(0.1);
    c.append(minus, w, plus);
  }
  const x = el("button", "chipX", "×"); x.title = "Aus der Szene nehmen"; x.onclick = () => { removeFrom(key, s.tag); sceneChanged(); };
  c.append(x);
  c.draggable = true;
  c.ondragstart = (e) => { e.dataTransfer.setData("text/x-card", JSON.stringify({ tag: s.tag, from: key, weight: s.weight, color: s.color, color2: s.color2, pattern: s.pattern })); e.dataTransfer.effectAllowed = "move"; };
  c.oncontextmenu = (e) => { e.preventDefault(); toggleNegative(s.tag); };
  return c;
}

/** Bereich als Ablageziel für gezogene Karten und Chips. */
function dropZone(box, key) {
  box.addEventListener("dragover", (e) => {
    if (!e.dataTransfer.types.includes("text/x-card")) return;
    e.preventDefault(); e.stopPropagation(); box.classList.add("dropTarget");
  });
  box.addEventListener("dragleave", (e) => { if (!box.contains(e.relatedTarget)) box.classList.remove("dropTarget"); });
  box.addEventListener("drop", (e) => {
    const raw = e.dataTransfer.getData("text/x-card"); if (!raw) return;
    e.preventDefault(); e.stopPropagation(); box.classList.remove("dropTarget");
    const d = JSON.parse(raw);
    if (key !== "negative" && isMinorCard(d.tag) && nsfwContext()) { toast("NSFW nur mit Erwachsenen.", 3000); return; }
    if (d.from && d.from !== key) removeFrom(d.from, d.tag);
    addTo(key, d.tag, d.weight || 1, d);
    sceneChanged();
  });
}

function sceneBlock(title, key, cls) {
  const box = el("div", "sceneBlock " + cls); box.dataset.key = key;
  const head = el("div", "sceneBlockHead"); head.append(...[title].flat());
  box.append(head);
  const chips = el("div", "sceneChips");
  for (const s of sorted(listOf(key))) chips.append(chipEl(s, key));
  box.append(chips);
  dropZone(box, key);
  return { box, head, chips };
}

function showScene() {
  const z = $("#sceneChips"); z.innerHTML = "";
  const figs = toolHas("character") ? cards.scene.figures : [];
  const names = toolFigures() || new Map();
  for (const f of figs) {
    const info = (cards.figures || []).find((x) => x.name === f.name);
    const free = isFree(f.name);
    const title = el("span", "sceneFigName", "👤 " + (free ? freeLabel(f.name) : info?.display_name || names.get(f.name) || f.name));
    const { box, head, chips } = sceneBlock(title, "fig:" + f.name, "figureBlock" + (cards.target === f.name ? " target" : ""));
    if (info && !fitsModel(info)) { const w = el("span", "warn small", "⚠ keine LoRA für dieses Modell"); head.append(w); }
    if (free) head.append(el("span", "muted small", "ohne LoRA"));
    head.append(el("span", "spacer"));
    // Outfit: Standard, weitere Outfits der Figur, Keins (= Kleidung aus den Karten)
    const sel = el("select", "outfitSelect"); sel.title = "Outfit der Figur – Kleidungskarten an der Figur stellen auf „Keins“";
    for (const [v, t] of [["default", "Standard-Outfit"], ...(info?.outfits || []).map((o) => [o, "Outfit: " + o]), ["none", "Keins"]])
      sel.append(Object.assign(el("option", null, t), { value: v }));
    sel.value = f.outfit; if (sel.value !== f.outfit) sel.value = "default";
    sel.onchange = () => { f.outfit = sel.value; showFinal(); };
    sel.onclick = (e) => e.stopPropagation();
    const x = el("button", "chipX", "×"); x.title = "Figur aus der Szene nehmen"; x.onclick = (e) => { e.stopPropagation(); toggleFigure(f.name); };
    if (!free) head.append(sel);   // freie Person: kein Outfit, Kleidung kommt aus den Karten
    head.append(x);
    head.title = "Klick: Karten-Klicks landen bei dieser Figur";
    head.onclick = () => { cards.target = cards.target === f.name ? null : f.name; sceneChanged(); };
    if (!chips.children.length) chips.append(el("span", "muted small", cards.target === f.name ? "Haare, Kleidung, Pose … antippen oder hierher ziehen" : "Kopf anklicken oder Karten hierher ziehen"));
    z.append(box);
  }
  // Allgemein: Personenzahl, Ort, Licht, Bildausschnitt, Stil, Dinge – plus Rezept-Stile und Extras
  const general = sceneBlock(el("span", null, "Allgemein"), "general", "generalBlock" + (!cards.target ? " target" : ""));
  general.head.title = "Klick: Karten-Klicks landen hier";
  general.head.onclick = () => { cards.target = null; sceneChanged(); };
  for (const s of cards.scene.styles) {
    const c = el("span", "chip lora"); c.append(el("span", "chipName", "🎨 Stil mit LoRA: " + s));
    const x = el("button", "chipX", "×"); x.onclick = () => { toggleIn(cards.scene.styles, s); sceneChanged(); }; c.append(x); general.chips.append(c);
  }
  for (const n of cards.scene.extras) {
    const x0 = (cards.extrasList || []).find((x) => x.name === n);
    const c = el("span", "chip lora"); c.append(el("span", "chipName", "🧩 " + (x0?.display_name || n)));
    const x = el("button", "chipX", "×"); x.onclick = () => { toggleIn(cards.scene.extras, n); sceneChanged(); }; c.append(x); general.chips.append(c);
  }
  if (!general.chips.children.length) general.chips.append(el("span", "muted small", figs.length ? "Ort, Licht, Bildausschnitt, Stil …" : "Links Karten antippen – Figuren im Reiter 👤 Figuren."));
  z.append(general.box);
  // Ausschließen: Rechtsklick auf eine Karte
  if (cards.scene.negative.length) {
    const neg = sceneBlock(el("span", null, "Ausschließen"), "negative", "negativeBlock");
    z.append(neg.box);
  } else {
    const neg = sceneBlock(el("span", "muted", "Ausschließen – Rechtsklick auf eine Karte oder hierher ziehen"), "negative", "negativeBlock empty");
    z.append(neg.box);
  }
  const any = figs.length || cards.scene.general.length || cards.scene.negative.length || cards.scene.styles.length || cards.scene.extras.length;
  $("#sceneClear").hidden = !any;
  showFinal();
}

$("#sceneClear").onclick = () => {
  cards.scene = { figures: [], general: [], negative: [], styles: [], extras: [] };
  cards.target = null;
  cards.mark = null;
  sceneChanged();
  if (["figures", "extras"].includes(cards.tab)) showCardGrid();
};

$("#cardSearch").oninput = () => { showCardTabs(); showCardGrid(); $("#cardGrid").scrollTop = 0; };
$("#cardNsfw").checked = stored("cardNsfw") === "1";
$("#cardNsfw").onchange = () => {
  store("cardNsfw", $("#cardNsfw").checked ? "1" : "0");
  if ($("#cardNsfw").checked && dropMinorCards()) sceneChanged();
  showImageLeft();
};

/** Nach dem Neuaufbau der Felder (anderes Werkzeug): Szene und fertigen Prompt einsetzen, Rezept beobachten. */
function cardsToolChanged() {
  if (localState === null && state.tools.length) { localState = "loading"; post({ type: "cardLocal" }); }
  // Familien der Rezepte kommen mit der Figurenliste – früh holen, damit Figuren/Extras passend gefiltert sind
  if (cards.figures === null && toolHas("character")) { cards.figures = undefined; post({ type: "cardCharacters" }); }
  const p = promptField(), label = p?.closest("label");
  if (label) {
    label.before(sceneBox);
    label.after(finalBox);
    label.firstChild.textContent = "Eigener Text";
    p.placeholder = "Was die Karten nicht abdecken – englisch, z. B. holding an umbrella";
    p.rows = 2;
    p.addEventListener("input", showFinal);
  }
  negativeField()?.addEventListener("input", showFinal);
  const negLabel = negativeField()?.closest("label");
  if (negLabel) negLabel.firstChild.textContent = "Negativ-Prompt (frei, zusätzlich zu „Ausschließen“)";
  $('#imageFields [data-field="recipe"]')?.addEventListener("change", () => { showImageLeft(); });
  $('#imageFields [data-field="image_recipe"]')?.addEventListener("change", () => { showImageLeft(); });
  // Figuren, die das neue Werkzeug nicht kennt (z. B. NSFW-Werkzeug), fallen weg
  const allowed = toolFigures();
  cards.scene.figures = allowed ? cards.scene.figures.filter((f) => allowed.has(f.name) || isFree(f.name)) : cards.scene.figures;
  if (nsfwContext()) dropMinorCards();
  if (cards.target && figureIndex(cards.target) < 0) cards.target = null;
  const ex = toolExtras();
  cards.scene.extras = ex ? cards.scene.extras.filter((n) => ex.has(n)) : [];
  const st = toolStyles();
  cards.scene.styles = cards.scene.styles.filter((s) => st.includes(s));
  showImageLeft();
}

/** Beim Erzeugen: Werte aus der Szene einsetzen, NSFW nur mit Erwachsenen. false = nicht senden. */
function cardsArgs(args, tool) {
  if (!toolHasPrompt()) return true;
  Object.assign(args, composeArgs());
  for (const k of ["prompt", "negative"]) if (!args[k]) delete args[k];
  const text = [args.prompt, args.style, args.character_details].join(" ");
  const nsfw = /nsfw/i.test(tool) || [...cards.scene.general, ...cards.scene.figures.flatMap((f) => f.items)].some((s) => cards.known.get(s.tag)?.nsfw);
  const bad = nsfw && (MINOR_TERMS.exec(text) || NSFW_MINOR_TERMS.exec(text));
  if (bad) { toast(`NSFW nur mit Erwachsenen: „${bad[0]}“ passt nicht dazu.`, 4000); return false; }
  return true;
}

/** Nach dem Start die Galerie zeigen. */
function cardsStarted() {
  if (toolHasPrompt()) { cards.tab = "gallery"; showImageLeft(); }
}
