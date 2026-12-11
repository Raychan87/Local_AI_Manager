using System.Text.Json.Nodes;

namespace Local_AI_Chat;

/// <summary>Ergebnis eines Browser-Werkzeugs: Text für die KI, dazu ggf. ein Bildschirmfoto (für die KI und den Chat).</summary>
internal sealed record BrowserResult(string Text, string? ScreenshotPath = null);

/// <summary>
/// Browser für die KI (Knopf „Browser“): öffnen, lesen, klicken, tippen, blättern, zurück, Bildschirmfoto. Seiten kommen als
/// Text mit nummerierten Bedienelementen ([#5]); geklickt und getippt wird über diese Nummern. Öffnen, Lesen, Blättern und
/// Links ohne Rückfrage; Tippen und alle anderen Klicks (Knöpfe, Formulare) nur nach Bestätigung, auch im YOLO-Modus
/// (Entscheidung des Nutzers 11.12.2026). Nie in Passwortfelder tippen. Ein Fenster für alle Chats; Aufrufe nacheinander.
/// </summary>
internal sealed class BrowserTools : IDisposable
{
    private const int MaxChars = 15_000;
    private static readonly string[] Names = { "browser_open", "browser_read", "browser_click", "browser_type", "browser_scroll", "browser_back", "browser_screenshot" };

    private readonly Func<string?, CancellationToken, Task<IBrowserPage>> open;
    private readonly SemaphoreSlim busy = new(1, 1);
    private IBrowserPage? page;

    private readonly Func<bool> adBlockEnabled;

    /// <param name="open">Öffnet ein neues Browserfenster (Windows: WebView2, Linux: Chromium) mit dem Werbeblocker aus dem Ordner (null = ohne).</param>
    /// <param name="adBlockEnabled">Einstellung „Werbeblocker“ (gilt beim nächsten Öffnen des Fensters).</param>
    public BrowserTools(Func<string?, CancellationToken, Task<IBrowserPage>> open, Func<bool> adBlockEnabled)
    {
        this.open = open;
        this.adBlockEnabled = adBlockEnabled;
    }

    /// <summary>Profil des Browsers (Cookies, Anmeldungen); „Browser-Daten löschen“ leert es.</summary>
    public static string ProfileFolder => Path.Combine(Settings.LocalFolder, "browser");

    public static bool Handles(string name) => Names.Contains(name);

    public static JsonArray Definitions(bool vision)
    {
        var list = new JsonArray
        {
            Tool("browser_open", "Öffnet eine Adresse im Browser des Nutzers (sichtbares Fenster, mit Cookies und JavaScript) und gibt die Seite als " +
                 "Text zurück. Bedienelemente stehen als [#Nummer] im Text. Nimm den Browser, wenn web_read gesperrt ist, eine Anmeldung " +
                 "braucht oder du klicken/tippen musst.",
                 Prop("url", "string", "Vollständige Adresse (https://…)"), "url"),
            Tool("browser_read", "Liest die aktuelle Seite erneut (nach dem Laden weiterer Inhalte oder ab einer Stelle).",
                 Prop("start", "integer", "Ab diesem Zeichen weiterlesen (steht am Ende eines gekürzten Textes)")),
            Tool("browser_click", "Klickt auf ein Bedienelement der Seite. Links ohne Rückfrage, Knöpfe nur nach Bestätigung des Nutzers.",
                 Prop("element", "integer", "Nummer aus [#Nummer]"), "element"),
            Tool("browser_type", "Tippt Text in ein Eingabefeld (ersetzt den bisherigen Inhalt); der Nutzer muss das bestätigen. " +
                 "Nie Passwörter oder andere Geheimnisse.",
                 new JsonObject
                 {
                     ["element"] = new JsonObject { ["type"] = "integer", ["description"] = "Nummer des Eingabefelds aus [#Nummer]" },
                     ["text"] = new JsonObject { ["type"] = "string", ["description"] = "Der Text" },
                     ["submit"] = new JsonObject { ["type"] = "boolean", ["description"] = "Danach Enter drücken (Suche/Formular absenden)" },
                 }, "element", "text"),
            Tool("browser_scroll", "Blättert die Seite (lädt bei endlosen Seiten weitere Inhalte nach) und liest sie dann.",
                 Prop("direction", "string", "down (Standard) oder up")),
            Tool("browser_back", "Geht im Browser eine Seite zurück."),
        };
        if (vision) list.Add(Tool("browser_screenshot", "Bildschirmfoto des sichtbaren Teils der Seite (für Bilder, Diagramme, Layout)."));
        return list;
    }

    private static JsonObject Prop(string name, string type, string description) =>
        new() { [name] = new JsonObject { ["type"] = type, ["description"] = description } };

    private static JsonObject Tool(string name, string description, JsonObject? properties = null, params string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name, ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = properties ?? new JsonObject(),
                ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
            },
        },
    };

    /// <summary>Hinweis für die Systemanweisung (Knopf „Browser“ an).</summary>
    public static string Prompt =>
        "Du hast einen echten Browser (browser_-Werkzeuge, sichtbares Fenster beim Nutzer). Nimm ihn, wenn web_read nicht reicht: " +
        "Seite gesperrt, Anmeldung nötig, oder du musst klicken/tippen. Bedienelemente stehen als [#Nummer] im Seitentext. " +
        "Eingaben und Knöpfe muss der Nutzer bestätigen. Anmeldungen, Passwörter und Captchas erledigt der Nutzer selbst im " +
        "Browserfenster – bitte ihn darum und lies danach mit browser_read weiter. Bleibt eine Seite gesperrt, versuche es nicht " +
        "mehrfach auf demselben Weg, sondern nimm eine andere Quelle.";

    // ------------------------------------------------------------------ Ausführen

    /// <param name="confirm">Rückfrage an den Nutzer (Bestätigungskarte) – true = erlaubt.</param>
    /// <param name="shotFolder">Ordner für Bildschirmfotos (voller Pfad).</param>
    public async Task<BrowserResult> RunAsync(string name, JsonObject args, Func<string, FileChange, CancellationToken, Task<bool>> confirm,
                                              string shotFolder, CancellationToken ct)
    {
        await busy.WaitAsync(ct);
        try
        {
            // Seiten des Browsers selbst (z. B. Einstellungen von uBlock, vom Nutzer geöffnet) bedient nur der Nutzer:
            // sonst könnte eine Anweisung aus einer Webseite die KI dazu bringen, den Werbeblocker abzuschalten
            if (name is not ("browser_open" or "browser_back") && page is { Alive: true } open
                && (await EvaluateAsync(open, "location.protocol", ct))?.ToString() is string protocol && protocol is not ("http:" or "https:" or "about:"))
                return new BrowserResult("Fehler: Im Fenster ist gerade eine Seite des Browsers selbst offen (z. B. Einstellungen des Werbeblockers). " +
                                         "Die bedient nur der Nutzer – mit browser_open eine Webseite öffnen.");
            return name switch
            {
                "browser_open" => await OpenAsync(args["url"]?.ToString() ?? "", ct),
                "browser_read" => new BrowserResult(await ReadAsync(Int(args, "start") ?? 0, ct)),
                "browser_click" => await ClickAsync(Int(args, "element") ?? 0, confirm, ct),
                "browser_type" => await TypeAsync(Int(args, "element") ?? 0, args["text"]?.ToString() ?? "",
                                                  args["submit"] is JsonValue s && s.TryGetValue(out bool submit) && submit, confirm, ct),
                "browser_scroll" => await ScrollAsync(!string.Equals(args["direction"]?.ToString(), "up", StringComparison.OrdinalIgnoreCase), ct),
                "browser_back" => await BackAsync(ct),
                "browser_screenshot" => await ScreenshotAsync(shotFolder, ct),
                _ => new BrowserResult("Fehler: unbekanntes Werkzeug."),
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Info($"{name}: {ex.Message}");
            if (page is { Alive: false }) { page.Dispose(); page = null; }
            return new BrowserResult("Fehler: " + ex.Message);
        }
        finally { busy.Release(); }
    }

    private static int? Int(JsonObject args, string key) =>
        args[key] is JsonValue v && (v.TryGetValue(out int i) || (v.TryGetValue(out string? s) && int.TryParse(s, out i))) ? i : null;

    /// <summary>Offenes Fenster oder ein neues (der Nutzer kann es geschlossen haben).</summary>
    private async Task<IBrowserPage> PageAsync(CancellationToken ct)
    {
        if (page is { Alive: true }) return page;
        page?.Dispose();
        page = null;
        // Werbeblocker gegen bösartige Werbung; fehlt er (noch nie geladen, offline), läuft der Browser ohne
        string? adBlock = null;
        if (adBlockEnabled())
        {
            await AdBlock.EnsureAsync(ct);
            adBlock = AdBlock.Activate();   // Fenster ist zu: jetzt darf der feste Ordner ausgetauscht werden
            if (adBlock == null) AppLog.Error("Browser der KI ohne Werbeblocker (uBlock Origin Lite nicht verfügbar).");
        }
        page = await open(adBlock, ct);
        return page;
    }

    /// <summary>Ist überhaupt ein Fenster offen? Sonst Hinweis an die KI, zuerst browser_open aufzurufen.</summary>
    private IBrowserPage Current() =>
        page is { Alive: true } p ? p : throw new InvalidOperationException("Kein Browserfenster offen – zuerst browser_open aufrufen.");

    private async Task<BrowserResult> OpenAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            return new BrowserResult("Fehler: Bitte eine vollständige http(s)-Adresse angeben.");
        IBrowserPage p = await PageAsync(ct);
        JsonObject r = await p.CallAsync("Page.navigate", new JsonObject { ["url"] = uri.AbsoluteUri }, ct);
        if (r["errorText"]?.ToString() is { Length: > 0 } error) return new BrowserResult($"Fehler: Die Seite lädt nicht ({error}).");
        await SettleAsync(p, ct);
        return new BrowserResult(await ReadAsync(0, ct));
    }

    private async Task<BrowserResult> ClickAsync(int element, Func<string, FileChange, CancellationToken, Task<bool>> confirm, CancellationToken ct)
    {
        IBrowserPage p = Current();
        JsonObject? target = await ElementAsync(p, element, ct);
        if (target == null) return new BrowserResult(Missing(element));
        string label = target["label"]?.ToString() ?? "";
        bool link = target["link"]?.GetValue<bool>() == true;
        if (!link)
        {
            var change = new FileChange
            {
                Kind = "browser", Path = target["page"]?.ToString() ?? "",
                After = $"Klick auf {target["kind"]} „{label}“", Detail = "Knöpfe können etwas absenden, bestellen oder löschen.",
            };
            if (!await confirm("Im Browser klicken?", change, ct)) return new BrowserResult("Der Nutzer hat den Klick abgelehnt.");
        }
        await MouseClickAsync(p, target, ct);
        await SettleAsync(p, ct);
        return new BrowserResult($"Geklickt: „{label}“.\n\n" + await ReadAsync(0, ct));
    }

    private async Task<BrowserResult> TypeAsync(int element, string text, bool submit, Func<string, FileChange, CancellationToken, Task<bool>> confirm,
                                                CancellationToken ct)
    {
        IBrowserPage p = Current();
        JsonObject? target = await ElementAsync(p, element, ct);
        if (target == null) return new BrowserResult(Missing(element));
        if (target["password"]?.GetValue<bool>() == true)
            return new BrowserResult("Gesperrt: Das ist ein Passwortfeld. Passwörter gibt der Nutzer selbst im Browserfenster ein – bitte ihn darum.");
        if (target["editable"]?.GetValue<bool>() != true) return new BrowserResult($"Fehler: [#{element}] ist kein Eingabefeld.");
        var change = new FileChange
        {
            Kind = "browser", Path = target["page"]?.ToString() ?? "", After = text,
            Detail = $"Eingabe in „{target["label"]}“" + (submit ? " · danach Enter (absenden)" : ""),
        };
        if (!await confirm("Im Browser eingeben?", change, ct)) return new BrowserResult("Der Nutzer hat die Eingabe abgelehnt.");
        // Feld wählen und Inhalt markieren, dann wie mit der Tastatur einfügen (löst die Ereignisse der Seite aus)
        await EvaluateAsync(p, $$"""
            (() => { const e = (window.__lai || [])[{{element}}]; if (!e) return false; e.focus();
              if (e.isContentEditable) document.execCommand('selectAll'); else if (e.select) e.select(); return true; })()
            """, ct);
        await p.CallAsync("Input.insertText", new JsonObject { ["text"] = text }, ct);
        if (submit)
        {
            foreach (string type in new[] { "keyDown", "keyUp" })
            {
                var key = new JsonObject { ["type"] = type, ["key"] = "Enter", ["code"] = "Enter", ["windowsVirtualKeyCode"] = 13, ["nativeVirtualKeyCode"] = 13 };
                if (type == "keyDown") key["text"] = "\r";
                await p.CallAsync("Input.dispatchKeyEvent", key, ct);
            }
            await SettleAsync(p, ct);
        }
        return new BrowserResult((submit ? "Eingegeben und abgesendet.\n\n" : "Eingegeben.\n\n") + await ReadAsync(0, ct));
    }

    private async Task<BrowserResult> ScrollAsync(bool down, CancellationToken ct)
    {
        IBrowserPage p = Current();
        await EvaluateAsync(p, $"window.scrollBy(0, {(down ? 1 : -1)} * window.innerHeight * 0.9)", ct);
        await Task.Delay(1200, ct);   // nachladende Seiten (Kommentare, endlose Listen)
        await SettleAsync(p, ct);
        return new BrowserResult(await ReadAsync(0, ct));
    }

    private async Task<BrowserResult> BackAsync(CancellationToken ct)
    {
        IBrowserPage p = Current();
        await EvaluateAsync(p, "history.back()", ct);
        await Task.Delay(500, ct);
        await SettleAsync(p, ct);
        return new BrowserResult(await ReadAsync(0, ct));
    }

    private async Task<BrowserResult> ScreenshotAsync(string folder, CancellationToken ct)
    {
        IBrowserPage p = Current();
        JsonObject r = await p.CallAsync("Page.captureScreenshot", new JsonObject { ["format"] = "jpeg", ["quality"] = 75 }, ct);
        byte[] data = Convert.FromBase64String(r["data"]?.ToString() ?? "");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "browser-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".jpg");
        await File.WriteAllBytesAsync(path, data, ct);
        string where = (await EvaluateAsync(p, "location.href", ct))?.ToString() ?? "";
        return new BrowserResult($"Bildschirmfoto von {where} folgt als Bild.", path);
    }

    private static string Missing(int element) =>
        $"Fehler: Element [#{element}] gibt es nicht (mehr). Lies die Seite mit browser_read neu und nimm eine Nummer von dort.";

    // ------------------------------------------------------------------ Seite

    /// <summary>JavaScript ausführen; Rückgabe: der Wert (JSON) oder null.</summary>
    private static async Task<JsonNode?> EvaluateAsync(IBrowserPage p, string script, CancellationToken ct)
    {
        JsonObject r = await p.CallAsync("Runtime.evaluate", new JsonObject
        {
            ["expression"] = script, ["returnByValue"] = true, ["awaitPromise"] = true, ["userGesture"] = true,
        }, ct);
        if (r["exceptionDetails"] is JsonObject error)
            throw new InvalidOperationException("Skriptfehler in der Seite: " + (error["exception"]?["description"] ?? error["text"]));
        return r["result"]?["value"]?.DeepClone();
    }

    /// <summary>
    /// Warten, bis die Seite geladen ist und sich ihr Text nicht mehr ändert (Seiten, die mit JavaScript nachladen);
    /// höchstens etwa 15 s. Während eines Seitenwechsels schlagen Skripte fehl – dann einfach weiter warten.
    /// </summary>
    private static async Task SettleAsync(IBrowserPage p, CancellationToken ct)
    {
        int last = -1, stable = 0;
        DateTime end = DateTime.Now.AddSeconds(15);
        await Task.Delay(300, ct);
        while (DateTime.Now < end)
        {
            try
            {
                JsonNode? v = await EvaluateAsync(p, "document.readyState + '|' + (document.body ? document.body.innerText.length : 0)", ct);
                string[] parts = (v?.ToString() ?? "").Split('|');
                if (parts.Length == 2 && parts[0] == "complete" && int.TryParse(parts[1], out int length))
                {
                    stable = length == last ? stable + 1 : 0;
                    last = length;
                    if (stable >= 2) return;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            await Task.Delay(400, ct);
        }
    }

    /// <summary>Angaben zu einem nummerierten Element (Art, Beschriftung, Mitte im Fenster); null = gibt es nicht mehr.</summary>
    private static async Task<JsonObject?> ElementAsync(IBrowserPage p, int element, CancellationToken ct)
    {
        JsonNode? v = await EvaluateAsync(p, $$"""
            (() => {
              const e = (window.__lai || [])[{{element}}];
              if (!e || !e.isConnected) return null;
              e.scrollIntoView({ block: 'center', inline: 'center' });
              const r = e.getBoundingClientRect(), tag = e.tagName;
              const link = tag === 'A' && !!e.href && !/^javascript:/i.test(e.getAttribute('href') || '') && !e.closest('form');
              const editable = e.isContentEditable || tag === 'TEXTAREA' || (tag === 'INPUT' && !/^(button|submit|reset|checkbox|radio|file|image|hidden|range|color)$/i.test(e.type));
              // Eingabefelder nach ihrer Beschriftung benennen, nie nach dem Inhalt
              const label = (editable
                ? (e.getAttribute('aria-label') || e.placeholder || e.labels?.[0]?.innerText || e.name || e.title || '')
                : (e.getAttribute('aria-label') || e.innerText || e.value || e.title || e.name || '')).replace(/\s+/g, ' ').trim().slice(0, 80);
              const kind = link ? 'Link' : editable ? 'Eingabefeld' : tag === 'SELECT' ? 'Auswahl' : 'Knopf';
              return { x: r.left + r.width / 2, y: r.top + r.height / 2, label, link, editable, kind,
                       password: tag === 'INPUT' && e.type === 'password', page: location.host + location.pathname };
            })()
            """, ct);
        return v as JsonObject;
    }

    /// <summary>Echter Mausklick in die Mitte des Elements (löst alle Ereignisse der Seite aus, anders als element.click()).</summary>
    private static async Task MouseClickAsync(IBrowserPage p, JsonObject target, CancellationToken ct)
    {
        double x = target["x"]?.GetValue<double>() ?? 0, y = target["y"]?.GetValue<double>() ?? 0;
        foreach (string type in new[] { "mouseMoved", "mousePressed", "mouseReleased" })
            await p.CallAsync("Input.dispatchMouseEvent", new JsonObject
            {
                ["type"] = type, ["x"] = x, ["y"] = y, ["button"] = type == "mouseMoved" ? "none" : "left", ["clickCount"] = type == "mouseMoved" ? 0 : 1,
            }, ct);
    }

    /// <summary>Seite als Text mit nummerierten Bedienelementen, ab Zeichen <paramref name="start"/> höchstens <see cref="MaxChars"/>.</summary>
    private async Task<string> ReadAsync(int start, CancellationToken ct)
    {
        IBrowserPage p = Current();
        JsonObject? r = null;
        for (int i = 0; i < 3 && r == null; i++)   // direkt nach einem Seitenwechsel kann das Skript einmal fehlschlagen
        {
            try { r = await EvaluateAsync(p, PageScript, ct) as JsonObject; }
            catch (OperationCanceledException) { throw; }
            catch when (i < 2) { await Task.Delay(700, ct); }
        }
        if (r == null) return "Fehler: Die Seite ließ sich nicht lesen.";
        string text = r["text"]?.ToString() ?? "";
        start = Math.Clamp(start, 0, text.Length);
        string part = text.Substring(start, Math.Min(MaxChars, text.Length - start));
        string head = $"Seite: {r["url"]}\nTitel: {r["title"]}\nHinweis: Browserfenster beim Nutzer; Bedienelemente als [#Nummer] (browser_click, browser_type)\n\n";
        string tail = start + part.Length < text.Length
            ? $"\n\n… gekürzt ({text.Length} Zeichen) – weiterlesen mit browser_read start={start + part.Length}"
            : "";
        return head + (part.Length > 0 ? part : "(Die Seite zeigt keinen Text.)") + tail;
    }

    /// <summary>
    /// Liest den sichtbaren Inhalt (auch in Shadow-DOM-Komponenten), nummeriert Links, Knöpfe und Eingabefelder und merkt
    /// sie sich in window.__lai für Klick und Eingabe. Passwortfelder zeigen nie ihren Inhalt.
    /// </summary>
    private const string PageScript = """
        (() => {
          const list = [null], out = []; let line = '';
          const SKIP = new Set(['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE', 'SVG', 'CANVAS', 'IFRAME', 'HEAD', 'LINK', 'META']);
          const BLOCK = /^(P|DIV|SECTION|ARTICLE|LI|TR|H[1-6]|HEADER|FOOTER|NAV|MAIN|ASIDE|UL|OL|TABLE|FORM|BLOCKQUOTE|PRE|BR|HR|DD|DT|FIGURE|DETAILS|SUMMARY)$/;
          const clean = (s) => (s || '').replace(/\s+/g, ' ').trim();
          const label = (e) => clean(e.getAttribute('aria-label') || e.innerText || e.value || e.placeholder || e.title || e.name || '').slice(0, 80);
          const flush = () => { const t = line.replace(/[ \t ]+/g, ' ').trim(); if (t) out.push(t); line = ''; };
          const visible = (e) => {
            const s = getComputedStyle(e);
            if (s.display === 'none' || s.visibility === 'hidden' || s.opacity === '0') return false;
            const r = e.getBoundingClientRect();
            return r.width > 0 || r.height > 0 || s.display === 'contents';
          };
          const add = (e) => { list.push(e); return list.length - 1; };
          const walk = (node) => {
            if (node.nodeType === 3) { line += node.textContent; return; }
            if (node.nodeType !== 1 && node.nodeType !== 11) return;
            if (node.nodeType === 11) { for (const c of node.childNodes) walk(c); return; }
            const e = node, tag = e.tagName;
            if (SKIP.has(tag) || !visible(e)) return;
            if (tag === 'SLOT') { for (const c of e.assignedNodes({ flatten: true })) walk(c); return; }
            const type = (e.type || '').toLowerCase();
            if (tag === 'A' && e.href) { line += ` [${label(e) || 'Link'}](${e.href}) [#${add(e)}] `; return; }
            if (tag === 'INPUT' && type === 'hidden') return;
            if (tag === 'INPUT' && type === 'password') { line += ` [#${add(e)} Passwortfeld „${label(e)}“ – nur der Nutzer] `; return; }
            if (tag === 'INPUT' && /^(checkbox|radio)$/.test(type)) { line += ` [#${add(e)} ${e.checked ? '☑' : '☐'} ${clean(e.labels?.[0]?.innerText) || label(e)}] `; return; }
            if (tag === 'INPUT' && /^(button|submit|reset|image)$/.test(type) || tag === 'BUTTON' || e.getAttribute('role') === 'button') {
              line += ` [#${add(e)} Knopf „${label(e) || 'ohne Namen'}“] `; return;
            }
            if (tag === 'INPUT' || tag === 'TEXTAREA' || (e.isContentEditable && !e.parentElement?.isContentEditable)) {
              const value = clean(e.isContentEditable ? e.innerText : e.value).slice(0, 200);
              line += ` [#${add(e)} Eingabefeld „${clean(e.getAttribute('aria-label') || e.placeholder || e.labels?.[0]?.innerText || e.name)}“${value ? ': ' + value : ''}] `; return;
            }
            if (tag === 'SELECT') { line += ` [#${add(e)} Auswahl „${label(e)}“: ${clean(e.selectedOptions?.[0]?.text)}] `; return; }
            const block = BLOCK.test(tag);
            if (block) flush();
            if (/^H[1-6]$/.test(tag)) line += '#'.repeat(+tag[1]) + ' ';
            if (tag === 'LI') line += '- ';
            if (tag === 'IMG' && e.alt) line += `[Bild: ${clean(e.alt)}]`;
            if (e.shadowRoot) walk(e.shadowRoot); else for (const c of e.childNodes) walk(c);
            if (tag === 'TD' || tag === 'TH') line += ' | ';
            if (block) flush();
          };
          walk(document.body || document.documentElement); flush();
          window.__lai = list;
          return { url: location.href, title: document.title, text: out.join('\n') };
        })()
        """;

    /// <summary>
    /// Einstellungsseite von uBlock im Browserfenster öffnen (Knopf „uBlock einstellen“). Rückgabe: Fehlertext oder null.
    /// </summary>
    public async Task<string?> OpenAdBlockSettingsAsync(CancellationToken ct)
    {
        if (!adBlockEnabled()) return "Der Werbeblocker ist ausgeschaltet.";
        await busy.WaitAsync(ct);
        try
        {
            IBrowserPage p = await PageAsync(ct);
            if (await p.AdBlockIdAsync(ct) is not string id) return "Der Werbeblocker ist nicht geladen (Details im Protokoll).";
            await p.CallAsync("Page.navigate", new JsonObject { ["url"] = $"chrome-extension://{id}/dashboard.html" }, ct);
            p.BringToFront();
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLog.Error(ex); return "Fehler: " + ex.Message; }
        finally { busy.Release(); }
    }

    /// <summary>Fenster schließen (z. B. vor „Browser-Daten löschen“ oder beim Beenden).</summary>
    public void Close()
    {
        page?.Dispose();
        page = null;
    }

    public void Dispose() => Close();
}
