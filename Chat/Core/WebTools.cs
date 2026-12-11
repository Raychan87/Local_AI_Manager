using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Chat;

/// <summary>
/// Werkzeuge "web_search" (SearXNG des Managers, sonst DuckDuckGo; ohne Konto) und "web_read" (Seite als Markdown mit Links und Tabellen) für das Modell.
/// web_read liest lange Seiten in Teilen (start), PDFs und Office-Dokumente über <see cref="Documents"/>, GitHub-Dateien roh und
/// Seiten, die erst mit JavaScript Inhalt bekommen, über einen unsichtbaren Browser (Edge/Chrome bzw. Chromium).
/// Versteckter Text (display:none, hidden …) wird entfernt; die Markierung als Fremd-Inhalt übernimmt <see cref="Guard"/>.
/// </summary>
internal static class WebTools
{
    private const int PageChars = 15_000;            // Zeichen je Teil
    private const int MaxHtmlBytes = 3_000_000;
    private const int MaxDocumentBytes = 30_000_000;
    private const int BrowserBelowChars = 400;       // weniger Text: Seite braucht vermutlich JavaScript
    private static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(15);

    private static readonly HttpClient http = CreateClient();

    static WebTools() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);   // windows-1252, iso-8859-15 …

    private static HttpClient CreateClient()
    {
        var h = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = true })
        { Timeout = TimeSpan.FromSeconds(25) };
        // DuckDuckGo und viele Seiten liefern nur Browsern vernünftige Antworten
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36");
        h.DefaultRequestHeaders.AcceptLanguage.ParseAdd("de-DE,de;q=0.9,en;q=0.8");
        return h;
    }

    public static JsonArray Definitions() => new()
    {
        Function("web_search", "Sucht im Internet (DuckDuckGo) und liefert die besten Treffer mit Titel, Adresse und Kurztext. " +
                 "Für aktuelle Informationen, Fakten, Preise, Nachrichten. Danach wichtige Treffer mit web_read öffnen.",
                 new JsonObject { ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Suchbegriffe" } }, "query"),
        Function("web_read", "Lädt eine Webseite, ein PDF oder Office-Dokument und gibt den Inhalt als Markdown zurück: Überschriften, Listen, " +
                 "Tabellen und Links mit vollständiger Adresse. Folge nur Links aus Suchtreffern oder gelesenen Seiten – erfundene Adressen " +
                 $"enden meist mit HTTP 404. Lange Seiten kommen in Teilen zu {PageChars} Zeichen; am Ende steht, mit welchem start es weitergeht.",
                 new JsonObject
                 {
                     ["url"] = new JsonObject { ["type"] = "string", ["description"] = "Vollständige Adresse (https://…)" },
                     ["start"] = new JsonObject { ["type"] = "integer", ["description"] = "Ab diesem Zeichen weiterlesen (Angabe am Ende des vorigen Teils); Standard 0" },
                 }, "url"),
    };

    private static JsonObject Function(string name, string description, JsonObject properties, string required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name, ["description"] = description,
            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray(required) },
        },
    };

    public static bool Handles(string name) => name is "web_search" or "web_read";

    public static async Task<string> RunAsync(string name, JsonObject args, CancellationToken ct) => name switch
    {
        "web_search" => await SearchAsync(args["query"]?.ToString() ?? "", ct),
        "web_read" => await ReadAsync(args["url"]?.ToString() ?? "", Start(args["start"]), ct),
        _ => "Unbekanntes Werkzeug",
    };

    private static int Start(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue(out int i)) return Math.Max(0, i);
            if (v.TryGetValue(out double d)) return Math.Max(0, (int)d);
            if (v.TryGetValue(out string? s) && int.TryParse(s, out int p)) return Math.Max(0, p);
        }
        return 0;
    }

    // ------------------------------------------------------------------ Suche

    // SearXNG des Managers (Entscheidung des Nutzers 11.12.2026): zuerst dort suchen, sonst DuckDuckGo.
    // Eigener Client mit kurzer Verbindungszeit: Ist der PC mit dem Manager nicht erreichbar (Notebook unterwegs),
    // soll die Suche nicht 20 s warten.
    private static readonly HttpClient searx = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(3), AutomaticDecompression = DecompressionMethods.All })
    { Timeout = TimeSpan.FromSeconds(25) };
    private static string? searxBase, searxKey;
    private static DateTime searxDownUntil = DateTime.MinValue;

    /// <summary>Adresse von SearXNG (Server des Chats, Port des Managers) und API-Key – beim Verbinden gesetzt.</summary>
    public static void Configure(string searchBase, string key)
    {
        if (searchBase != searxBase) searxDownUntil = DateTime.MinValue;
        searxBase = searchBase.TrimEnd('/');
        searxKey = key;
    }

    private static async Task<string> SearchAsync(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return "Keine Suchbegriffe angegeben.";
        if (searxBase != null && DateTime.Now >= searxDownUntil)
        {
            string? result = await SearXngAsync(query, ct);
            if (result != null) return result;
            searxDownUntil = DateTime.Now.AddMinutes(1);   // nicht erreichbar: eine Minute lang gleich DuckDuckGo
        }
        return await DuckDuckGoAsync(query, ct);
    }

    /// <summary>Suche über SearXNG (JSON). null = nicht erreichbar oder abgelehnt (dann DuckDuckGo).</summary>
    private static async Task<string?> SearXngAsync(string query, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{searxBase}/search?format=json&language=de&safesearch=0&q={Uri.EscapeDataString(query)}");
            if (!string.IsNullOrEmpty(searxKey)) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", searxKey);
            using HttpResponseMessage r = await searx.SendAsync(request, ct);
            if (!r.IsSuccessStatusCode)
            {
                AppLog.Info($"SearXNG antwortet mit HTTP {(int)r.StatusCode} – Suche über DuckDuckGo.");
                return null;
            }
            JsonNode? doc = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));
            var hits = new StringBuilder();
            int n = 0;
            foreach (JsonNode? x in doc?["results"] as JsonArray ?? new JsonArray())
            {
                string url = x?["url"]?.ToString() ?? "";
                if (url.Length == 0) continue;
                hits.AppendLine($"{++n}. {PlainText(x?["title"]?.ToString() ?? "")}\n   {url}\n   {PlainText(x?["content"]?.ToString() ?? "")}");
                if (n >= 8) break;
            }
            if (n > 0) return $"Suchergebnisse für „{query}“:\n" + hits;
            // keine Treffer: Grund nennen, wenn alle Suchmaschinen ausgefallen sind
            var down = (doc?["unresponsive_engines"] as JsonArray)?.Select(e => (e as JsonArray)?[0]?.ToString()).Where(e => e != null).ToList();
            return down is { Count: > 0 }
                ? $"Keine Treffer – diese Suchmaschinen antworteten nicht: {string.Join(", ", down)}. Andere Suchbegriffe versuchen oder später erneut."
                : "Keine Treffer. Andere oder weniger Suchbegriffe versuchen (auch auf Englisch).";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            AppLog.Info("SearXNG nicht erreichbar (" + ex.Message + ") – Suche über DuckDuckGo.");
            return null;
        }
    }

    private static async Task<string> DuckDuckGoAsync(string query, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["q"] = query, ["kl"] = "de-de" });
        HttpResponseMessage r;
        try { r = await http.PostAsync("https://html.duckduckgo.com/html/", content, ct); }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // auch so sperrt DuckDuckGo (belegt 11.12.2026: Verbindung läuft in die Zeitüberschreitung)
            return "Suche nicht möglich: DuckDuckGo antwortet nicht (vermutlich gesperrt). Weitere Suchen bringen jetzt nichts – arbeite mit " +
                   "dem, was du hast, oder öffne bekannte Adressen mit web_read. Abhilfe für den Nutzer: SearXNG im Local AI Manager installieren.";
        }
        using HttpResponseMessage response = r;
        string html = await r.Content.ReadAsStringAsync(ct);
        // Sperre (belegt 11.12.2026): HTTP 202 mit Captcha-Seite „anomaly“ – klar melden, damit die KI nicht endlos weitersucht
        if ((int)r.StatusCode == 202 || html.Contains("anomaly", StringComparison.OrdinalIgnoreCase))
            return "Suche gesperrt: DuckDuckGo hält die Anfragen gerade für einen Bot (Captcha). Weitere Suchen bringen jetzt nichts – " +
                   "arbeite mit dem, was du hast, oder öffne bekannte Adressen mit web_read. Abhilfe für den Nutzer: SearXNG im Local AI Manager installieren.";
        var hits = new StringBuilder();
        int n = 0;
        foreach (Match m in Regex.Matches(html, @"<a[^>]+class=""result__a""[^>]+href=""([^""]+)""[^>]*>(.*?)</a>(.*?)(?=<a[^>]+class=""result__a""|$)", RegexOptions.Singleline))
        {
            string url = Target(WebUtility.HtmlDecode(m.Groups[1].Value));
            if (url.Contains("duckduckgo.com/y.js")) continue;   // Werbung
            string title = PlainText(m.Groups[2].Value);
            Match s = Regex.Match(m.Groups[3].Value, @"class=""result__snippet""[^>]*>(.*?)</a>", RegexOptions.Singleline);
            hits.AppendLine($"{++n}. {title}\n   {url}\n   {(s.Success ? PlainText(s.Groups[1].Value) : "")}");
            if (n >= 8) break;
        }
        return n == 0 ? "Keine Treffer (oder die Suche wurde blockiert)." : $"Suchergebnisse für „{query}“:\n" + hits;
    }

    // DuckDuckGo leitet über //duckduckgo.com/l/?uddg=<ziel> um
    private static string Target(string href)
    {
        Match u = Regex.Match(href, @"[?&]uddg=([^&]+)");
        if (u.Success) return Uri.UnescapeDataString(u.Groups[1].Value);
        return href.StartsWith("//") ? "https:" + href : href;
    }

    // ------------------------------------------------------------------ Seite lesen

    /// <summary>Gelesene Seite (ganzer Text; geteilt wird erst bei der Ausgabe).</summary>
    private sealed record WebPage(string Url, string Title, string Text, string? Note);

    // Zuletzt gelesene Seiten: Weiterblättern ohne erneutes Laden und mit demselben Stand
    private static readonly List<(string Key, DateTime Time, WebPage Page)> cache = new();

    private static async Task<string> ReadAsync(string url, int start, CancellationToken ct)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            return "Ungültige Adresse – bitte mit https:// angeben.";
        uri = GitHubRaw(uri);
        string key = uri.AbsoluteUri;
        WebPage? page;
        lock (cache)
        {
            cache.RemoveAll(c => DateTime.Now - c.Time > CacheTime);
            page = cache.FirstOrDefault(c => c.Key == key).Page;
        }
        if (page == null)
        {
            (page, string? error) = await LoadAsync(uri, ct);
            if (page == null) return error!;
            lock (cache)
            {
                cache.RemoveAll(c => c.Key == key);
                cache.Insert(0, (key, DateTime.Now, page));
                if (cache.Count > 8) cache.RemoveAt(cache.Count - 1);
            }
        }
        return Part(page, start);
    }

    /// <summary>Einen Teil der Seite ab <paramref name="start"/> ausgeben, mit Hinweis zum Weiterlesen.</summary>
    private static string Part(WebPage page, int start)
    {
        string text = page.Text;
        var head = new StringBuilder($"Seite: {page.Url}\nTitel: {page.Title}\n");
        if (page.Note != null) head.Append($"Hinweis: {page.Note}\n");
        if (text.Length == 0) return head + "\n(Die Seite enthält keinen lesbaren Text.)";
        if (start >= text.Length) return head + $"\nEnde erreicht: Die Seite hat nur {text.Length} Zeichen.";
        int end = Math.Min(text.Length, start + PageChars);
        if (end < text.Length)
        {
            // an einem Absatz bzw. Zeilenende teilen, nicht mitten im Wort oder Link
            int cut = text.LastIndexOf("\n\n", end - 1, end - start, StringComparison.Ordinal);
            if (cut < start + PageChars / 2) cut = text.LastIndexOf('\n', end - 1, end - start);
            if (cut > start + PageChars / 2) end = cut;
        }
        if (start > 0 || end < text.Length) head.Append($"Teil: Zeichen {start}–{end} von {text.Length}\n");
        head.Append('\n').Append(text, start, end - start);
        if (end < text.Length)
            head.Append($"\n\n… Fortsetzung: web_read mit url = {page.Url} und start = {end} (noch {text.Length - end} Zeichen).");
        return head.ToString();
    }

    /// <summary>github.com/…/blob/… → raw.githubusercontent.com (reiner Dateiinhalt statt Seite mit Bedienelementen).</summary>
    private static Uri GitHubRaw(Uri uri)
    {
        Match m = Regex.Match(uri.AbsoluteUri, @"^https://github\.com/([^/]+)/([^/]+)/blob/(.+)$");
        return m.Success && Uri.TryCreate($"https://raw.githubusercontent.com/{m.Groups[1].Value}/{m.Groups[2].Value}/{m.Groups[3].Value}", UriKind.Absolute, out Uri? raw)
            ? raw : uri;
    }

    /// <summary>GET mit kurzem Warten und bis zu zwei Wiederholungen bei 429/503 (z. B. GitHub).</summary>
    private static async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            HttpResponseMessage r = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)r.StatusCode is 429 or 503 && attempt < 2)
            {
                TimeSpan wait = r.Headers.RetryAfter?.Delta ?? (r.Headers.RetryAfter?.Date is DateTimeOffset at ? at - DateTimeOffset.Now : TimeSpan.FromSeconds(3 * (attempt + 1)));
                if (wait <= TimeSpan.FromSeconds(15))
                {
                    r.Dispose();
                    await Task.Delay(wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait, ct);
                    continue;
                }
            }
            return r;
        }
    }

    private static async Task<(WebPage? Page, string? Error)> LoadAsync(Uri uri, CancellationToken ct)
    {
        using HttpResponseMessage r = await GetAsync(uri, ct);
        if (!r.IsSuccessStatusCode)
            return (null, (int)r.StatusCode switch
            {
                404 or 410 => $"Seite nicht gefunden (HTTP {(int)r.StatusCode}). Rate keine Adressen: Nimm nur Links aus Suchtreffern oder gelesenen Seiten, sonst suche mit web_search.",
                401 or 403 => $"Zugriff verweigert (HTTP {(int)r.StatusCode}): Die Seite sperrt Programme oder braucht eine Anmeldung. Nimm eine andere Quelle.",
                429 => "Zu viele Anfragen (HTTP 429): Die Seite bremst gerade. Nimm eine andere Quelle oder versuche es später.",
                _ => $"Seite nicht geladen: HTTP {(int)r.StatusCode}",
            });
        Uri final = r.RequestMessage?.RequestUri ?? uri;
        string type = (r.Content.Headers.ContentType?.MediaType ?? "").ToLowerInvariant();
        string extension = DocumentExtension(type, final);
        if (extension.Length > 0) return await ReadDocumentAsync(r, final, extension, ct);
        bool html = type.Contains("html");
        if (!html && !type.StartsWith("text/") && !type.Contains("json") && !type.Contains("xml") && type.Length > 0)
            return (null, $"Die Adresse liefert keinen Text ({type}).");

        byte[] data = await ReadBytesAsync(r, MaxHtmlBytes, ct) ?? [];
        string raw = Decode(data, r.Content.Headers.ContentType?.CharSet, html);
        if (!html) return (new WebPage(final.AbsoluteUri, "", raw.Trim(), null), null);

        string title = Regex.Match(raw, @"<title[^>]*>(.*?)</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase) is { Success: true } t ? PlainText(t.Groups[1].Value) : "";
        string text = HtmlToMarkdown(raw, final);
        string? note = null;
        if (text.Length < BrowserBelowChars && Browser() != null)
        {
            // fast leer: Inhalt entsteht vermutlich erst per JavaScript – Seite im unsichtbaren Browser laden
            string? dom = await BrowserDomAsync(final, ct);
            if (dom != null)
            {
                string rendered = HtmlToMarkdown(dom, final);
                if (rendered.Length > text.Length)
                {
                    text = rendered;
                    note = "per Browser geladen (die Seite braucht JavaScript)";
                    if (Regex.Match(dom, @"<title[^>]*>(.*?)</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase) is { Success: true } bt) title = PlainText(bt.Groups[1].Value);
                }
            }
        }
        return (new WebPage(final.AbsoluteUri, title, text, note), null);
    }

    /// <summary>Endung für <see cref="Documents"/>, wenn die Antwort ein Dokument ist (PDF, Office, OpenDocument, RTF); sonst "".</summary>
    private static string DocumentExtension(string type, Uri final)
    {
        string fromType = type switch
        {
            "application/pdf" or "application/x-pdf" => ".pdf",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => ".xlsx",
            "application/vnd.openxmlformats-officedocument.presentationml.presentation" => ".pptx",
            "application/vnd.oasis.opendocument.text" => ".odt",
            "application/vnd.oasis.opendocument.spreadsheet" => ".ods",
            "application/vnd.oasis.opendocument.presentation" => ".odp",
            "application/rtf" or "text/rtf" => ".rtf",
            _ => "",
        };
        if (fromType.Length > 0) return fromType;
        // Server ohne passenden Typ (application/octet-stream …): nach der Endung der Adresse
        string ext = Path.GetExtension(final.AbsolutePath).ToLowerInvariant();
        bool generic = type.Length == 0 || type.Contains("octet-stream") || type == "application/download" || type == "application/force-download";
        return generic && Documents.Supports(ext) && ext is not (".html" or ".htm" or ".xhtml") ? ext : "";
    }

    /// <summary>Dokument in einen eigenen Temp-Ordner laden, lesen und gleich wieder löschen.</summary>
    private static async Task<(WebPage? Page, string? Error)> ReadDocumentAsync(HttpResponseMessage r, Uri final, string extension, CancellationToken ct)
    {
        byte[]? data = await ReadBytesAsync(r, MaxDocumentBytes, ct);
        if (data == null) return (null, $"Das Dokument ist zu groß (über {MaxDocumentBytes / 1_000_000} MB).");
        string folder = Path.Combine(Path.GetTempPath(), "Local_AI_Chat_web_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, "document" + extension);
            await File.WriteAllBytesAsync(file, data, ct);
            DocContent doc = await Task.Run(() => Documents.Read(file), ct);
            string name = Uri.UnescapeDataString(Path.GetFileName(final.AbsolutePath));
            string note = doc.Summary + (doc.PagesWithoutText.Count > 0
                ? $"; {doc.PagesWithoutText.Count} Seite(n) ohne Text (Scans/Grafiken) – über web_read nicht lesbar"
                : "");
            return (new WebPage(final.AbsoluteUri, name, doc.Text.Trim(), note), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, "Das Dokument ließ sich nicht lesen: " + ex.Message);
        }
        finally
        {
            Documents.Forget(folder);
            try { Directory.Delete(folder, true); } catch { }
        }
    }

    /// <summary>Antwort lesen, höchstens <paramref name="max"/> Bytes; null = größer (nur bei Dokumenten wichtig).</summary>
    private static async Task<byte[]?> ReadBytesAsync(HttpResponseMessage r, int max, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        await using Stream s = await r.Content.ReadAsStreamAsync(ct);
        var b = new byte[81920];
        int n;
        while ((n = await s.ReadAsync(b, ct)) > 0)
        {
            buffer.Write(b, 0, n);
            if (buffer.Length > max) return max == MaxHtmlBytes ? buffer.ToArray()[..max] : null;   // HTML: Anfang reicht
        }
        return buffer.ToArray();
    }

    /// <summary>Zeichensatz aus dem Header, sonst aus &lt;meta charset&gt;, sonst UTF-8.</summary>
    private static string Decode(byte[] data, string? headerCharset, bool html)
    {
        Encoding encoding = Encoding.UTF8;
        string? name = headerCharset?.Trim('"', ' ');
        if (string.IsNullOrEmpty(name) && html)
        {
            string head = Encoding.Latin1.GetString(data, 0, Math.Min(data.Length, 4096));
            Match m = Regex.Match(head, @"<meta[^>]+charset\s*=\s*[""']?([\w\-:]+)", RegexOptions.IgnoreCase);
            if (m.Success) name = m.Groups[1].Value;
        }
        try { if (!string.IsNullOrEmpty(name)) encoding = Encoding.GetEncoding(name); } catch { }
        return encoding.GetString(data);
    }

    // ------------------------------------------------------------------ Unsichtbarer Browser (JavaScript-Seiten)

    private static readonly Lazy<string?> browserPath = new(FindBrowser);

    /// <summary>Edge oder Chrome (Windows), Chromium/Chrome/Edge (Linux); null = keiner installiert.</summary>
    internal static string? Browser() => browserPath.Value;

    private static string? FindBrowser()
    {
        if (OperatingSystem.IsWindows())
        {
            string x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] candidates =
            {
                Path.Combine(x86, @"Microsoft\Edge\Application\msedge.exe"), Path.Combine(programs, @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(programs, @"Google\Chrome\Application\chrome.exe"), Path.Combine(x86, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(local, @"Google\Chrome\Application\chrome.exe"),
            };
            return candidates.FirstOrDefault(File.Exists);
        }
        string[] names = { "chromium", "chromium-browser", "google-chrome", "google-chrome-stable", "microsoft-edge", "microsoft-edge-stable" };
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (string n in names)
                if (File.Exists(Path.Combine(dir, n))) return Path.Combine(dir, n);
        return null;
    }

    /// <summary>
    /// Seite im Browser ohne Fenster laden (eigenes, frisches Profil, danach gelöscht) und das fertige HTML zurückgeben.
    /// null = kein Browser, Fehler oder Zeitüberschreitung.
    /// </summary>
    private static async Task<string?> BrowserDomAsync(Uri uri, CancellationToken ct)
    {
        string? exe = Browser();
        if (exe == null) return null;
        string profile = Path.Combine(Path.GetTempPath(), "Local_AI_Chat_browser_" + Guid.NewGuid().ToString("N")[..8]);
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (string a in new[]
                 {
                     "--headless", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--mute-audio",
                     "--disable-sync", "--disable-background-networking", "--user-data-dir=" + profile, "--virtual-time-budget=10000",
                     "--dump-dom", uri.AbsoluteUri,
                 })
            psi.ArgumentList.Add(a);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        Process? p = null;
        try
        {
            p = Process.Start(psi);
            if (p == null) return null;
            Task<string> output = p.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> errors = p.StandardError.ReadToEndAsync(timeout.Token);   // leeren, sonst kann der Browser hängen
            await p.WaitForExitAsync(timeout.Token);
            string dom = await output;
            try { await errors; } catch { }
            return dom.Contains('<') ? dom : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            AppLog.Info("Browser für web_read: " + ex.Message);
            return null;
        }
        finally
        {
            try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); } catch { }
            p?.Dispose();
            for (int i = 0; i < 5 && Directory.Exists(profile); i++)
            {
                try { Directory.Delete(profile, true); }
                catch { await Task.Delay(300, CancellationToken.None); }
            }
        }
    }

    // ------------------------------------------------------------------ HTML → Markdown

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };
    // Teile ohne Inhalt für den Leser: Navigation, Formulare, Bedienelemente
    private static readonly HashSet<string> SkippedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "head", "nav", "footer", "form", "iframe", "template", "button", "select", "dialog", "canvas", "object", "svg", "math", "audio", "video", "picture", "map",
    };
    private static readonly HashSet<string> OptionalEnd = new(StringComparer.OrdinalIgnoreCase) { "p", "li", "td", "th", "tr", "dt", "dd", "option" };
    private static readonly HashSet<string> Containers = new(StringComparer.OrdinalIgnoreCase)
    {
        "ul", "ol", "table", "tbody", "thead", "tfoot", "dl", "div", "section", "article", "main", "body", "select",
    };
    private static readonly HashSet<string> BlockTags =new(StringComparer.OrdinalIgnoreCase)
    {
        "div", "section", "article", "main", "header", "aside", "blockquote", "figure", "figcaption", "dl", "dt", "dd", "address", "details", "summary",
        "ul", "ol", "center", "fieldset", "caption",
    };

    private static readonly Regex TagPattern = new(@"<!--.*?-->|<![^>]*>|<\?[^>]*>|<(/?)([a-zA-Z][a-zA-Z0-9\-]*)((?:[^>""']|""[^""]*""|'[^']*')*)>",
                                                   RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex AttributePattern = new(@"([^\s=/>""']+)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+)))?", RegexOptions.Compiled);

    /// <summary>
    /// HTML als Markdown: Überschriften, Absätze, Listen, Tabellen, Code, fett, Links mit vollständiger Adresse.
    /// Gibt es &lt;main&gt; mit genug Text, zählt nur dieser Teil (ohne Menüs und Seitenleisten).
    /// </summary>
    internal static string HtmlToMarkdown(string html, Uri baseUri)
    {
        // Rohtext-Elemente vorab entfernen: Skripte können „<div“ enthalten und würden das Zählen der Tags stören
        string s = Regex.Replace(html, @"<(script|style|noscript|textarea)\b[^>]*>.*?</\1\s*>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (Regex.Match(s, @"<base\s[^>]*href\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase) is { Success: true } b
            && Uri.TryCreate(baseUri, WebUtility.HtmlDecode(b.Groups[1].Value), out Uri? declared))
            baseUri = declared;
        int mainStart = s.IndexOf("<main", StringComparison.OrdinalIgnoreCase);
        int mainEnd = s.LastIndexOf("</main", StringComparison.OrdinalIgnoreCase);
        if (mainStart >= 0 && mainEnd > mainStart)
        {
            string main = new MarkdownWriter(baseUri).Convert(s[mainStart..mainEnd]);
            if (main.Length >= 300) return main;
        }
        return new MarkdownWriter(baseUri).Convert(s);
    }

    /// <summary>Für den Nutzer unsichtbar: hidden, aria-hidden, display:none, visibility:hidden, Schriftgröße/Deckkraft 0, sr-only-Klassen.</summary>
    private static bool IsHidden(Dictionary<string, string> a)
    {
        // kein Inhalt: Navigation per role, Links auf andere Sprachfassungen (Wikipedia), Bearbeiten-Links, Cookie-Hinweise
        if (a.TryGetValue("role", out string? role) && role.Trim().ToLowerInvariant() is "navigation" or "search" or "contentinfo" or "menu" or "menubar") return true;
        if (a.ContainsKey("hreflang")) return true;
        if (a.TryGetValue("class", out string? noise)
            && Regex.IsMatch(noise, @"(^|\s)(mw-editsection|mw-jump-link|navbox|catlinks|noprint|cookie-banner|cookie-consent|cc-window)(\s|$)", RegexOptions.IgnoreCase))
            return true;
        if (a.ContainsKey("hidden")) return true;
        if (a.TryGetValue("aria-hidden", out string? ah) && ah.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (a.TryGetValue("type", out string? type) && type.Equals("hidden", StringComparison.OrdinalIgnoreCase)) return true;
        if (a.TryGetValue("style", out string? style)
            && Regex.IsMatch(style, @"display\s*:\s*none|visibility\s*:\s*hidden|font-size\s*:\s*0(\.0+)?\s*(px|pt|em|rem|%)?\s*(;|!|$)|opacity\s*:\s*0(\.0+)?\s*(;|!|$)|(^|;)\s*(width|height)\s*:\s*0(px)?\s*(;|$)",
                             RegexOptions.IgnoreCase))
            return true;
        return a.TryGetValue("class", out string? c)
               && Regex.IsMatch(c, @"(^|\s)(hidden|d-none|sr-only|visually-hidden|screen-reader-text|invisible)(\s|$)", RegexOptions.IgnoreCase);
    }

    private static Dictionary<string, string> Attributes(string text)
    {
        var a = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AttributePattern.Matches(text))
        {
            string value = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value;
            a.TryAdd(m.Groups[1].Value, WebUtility.HtmlDecode(value));
        }
        return a;
    }

    /// <summary>Wandelt den Tag-Strom in Markdown um (fehlertolerant: nicht geschlossene Zellen, Listen, Absätze).</summary>
    private sealed class MarkdownWriter(Uri baseUri)
    {
        private readonly StringBuilder root = new();
        private StringBuilder o = null!;                     // aktuelles Ziel (Seite oder Tabellenzelle)
        private string? skipTag;                             // überspringen bis zum passenden End-Tag
        private int skipDepth;
        private int pre;                                     // in <pre>: Leerraum bleibt
        private readonly Stack<(bool Ordered, int Count)> lists = new();
        private (StringBuilder Target, int Start, string? Href)? link;
        private string? linkImage;                           // Alt-Text eines Bildes im Link (Link ohne Text)
        private Table? table;
        private int innerTables;                             // Tabellen in Tabellen: nur als Text

        private sealed class Table
        {
            public readonly List<List<string>> Rows = new();
            public List<string>? Row;
            public StringBuilder? Cell;
            public StringBuilder Outer = null!;
        }

        public string Convert(string html)
        {
            o = root;
            int last = 0;
            foreach (Match m in TagPattern.Matches(html))
            {
                if (m.Index > last) Text(html[last..m.Index]);
                last = m.Index + m.Length;
                if (!m.Groups[2].Success) continue;   // Kommentar, Doctype
                Tag(m.Groups[2].Value.ToLowerInvariant(), m.Groups[1].Value == "/", m.Groups[3].Value);
            }
            if (last < html.Length) Text(html[last..]);
            CloseLink();
            if (table != null) EndTable();
            string text = Regex.Replace(root.ToString(), @"[ \t]+\n", "\n");
            text = Regex.Replace(text, @"(?m)^[ \t]*(-|\d+\.)[ \t]*\n", "");   // leere Listenpunkte (Inhalt übersprungen)
            text = Regex.Replace(text, @"\n{3,}", "\n\n");
            return Guard.RemoveInvisible(text).Trim();
        }

        private void Tag(string name, bool closing, string rest)
        {
            if (skipTag != null)
            {
                // Tags mit optionalem End-Tag (<li>, <p> …): nächstes Geschwister oder Ende des Behälters beendet das Überspringen
                bool implicitEnd = skipDepth == 1 && OptionalEnd.Contains(skipTag)
                                   && ((!closing && name == skipTag) || (closing && Containers.Contains(name)));
                if (skipTag == "head" && name == "body") implicitEnd = true;
                if (!implicitEnd)
                {
                    if (name == skipTag && !VoidTags.Contains(name)) skipDepth += closing ? -1 : 1;
                    if (skipDepth == 0) skipTag = null;
                    return;
                }
                skipTag = null;
            }
            if (closing) { End(name); return; }
            Dictionary<string, string> a = Attributes(rest);
            bool selfClosing = rest.TrimEnd().EndsWith('/');
            if (!VoidTags.Contains(name) && !selfClosing && (SkippedTags.Contains(name) || IsHidden(a)))
            {
                skipTag = name;
                skipDepth = 1;
                return;
            }
            if (VoidTags.Contains(name) && IsHidden(a)) return;
            switch (name)
            {
                case "br": o.Append(pre > 0 ? "\n" : "  \n"); break;
                case "hr": Block("\n\n---\n\n"); break;
                case "p": Block("\n\n"); break;
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6": Block("\n\n" + new string('#', name[1] - '0') + " "); break;
                case "li":
                    {
                        Block("\n");
                        string indent = new(' ', Math.Max(0, lists.Count - 1) * 2);
                        if (lists.Count > 0 && lists.Peek().Ordered)
                        {
                            var (ordered, count) = lists.Pop();
                            lists.Push((ordered, count + 1));
                            o.Append(indent).Append(count + 1).Append(". ");
                        }
                        else o.Append(indent).Append("- ");
                        break;
                    }
                case "ul" or "ol":
                    Block("\n");
                    lists.Push((name == "ol", a.TryGetValue("start", out string? st) && int.TryParse(st, out int first) ? first - 1 : 0));
                    break;
                case "pre": Block("\n\n```\n"); pre++; break;
                case "code": if (pre == 0) o.Append('`'); break;
                case "strong" or "b": if (pre == 0) o.Append("**"); break;
                case "a":
                    CloseLink();
                    link = (o, o.Length, a.TryGetValue("href", out string? href) ? href.Trim() : null);
                    linkImage = null;
                    break;
                case "img":
                    if (link != null && a.TryGetValue("alt", out string? alt) && alt.Trim().Length > 0) linkImage ??= alt.Trim();
                    break;
                case "table": StartTable(); break;
                case "tr": StartRow(); break;
                case "td" or "th": StartCell(); break;
                default: if (BlockTags.Contains(name)) Block("\n"); break;
            }
        }

        private void End(string name)
        {
            switch (name)
            {
                case "p": Block("\n\n"); break;
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6": Block("\n\n"); break;
                case "ul" or "ol": if (lists.Count > 0) lists.Pop(); Block("\n"); break;
                case "pre": if (pre > 0) { pre--; Block("\n```\n\n"); } break;
                case "code": if (pre == 0) o.Append('`'); break;
                case "strong" or "b": if (pre == 0) o.Append("**"); break;
                case "a": CloseLink(); break;
                case "td" or "th": EndCell(); break;
                case "tr": EndRow(); break;
                case "table": EndTable(); break;
                default: if (BlockTags.Contains(name)) Block("\n"); break;
            }
        }

        private void Text(string raw)
        {
            if (skipTag != null) return;
            if (table != null && innerTables == 0 && table.Cell == null) return;   // Leerraum zwischen Zellen
            string t = WebUtility.HtmlDecode(raw);
            if (pre > 0) { o.Append(t); return; }
            t = Regex.Replace(t, @"[\s ]+", " ");
            if (t == " " && (o.Length == 0 || char.IsWhiteSpace(o[^1]))) return;
            if (o.Length == 0 || o[^1] == '\n') t = t.TrimStart();
            o.Append(t);
        }

        /// <summary>Zeilenwechsel nur, wenn nicht schon genug davon da sind.</summary>
        private void Block(string text)
        {
            if (table != null && innerTables == 0 && table.Cell == null) return;
            int newlines = text.TakeWhile(c => c == '\n').Count();
            int have = 0;
            for (int i = o.Length - 1; i >= 0 && (o[i] == '\n' || o[i] == ' '); i--) if (o[i] == '\n') have++;
            if (o.Length == 0) have = newlines;
            o.Append('\n', Math.Max(0, newlines - have)).Append(text.AsSpan(newlines));
        }

        private void CloseLink()
        {
            if (link is not var (target, start, href)) return;
            link = null;
            if (start > target.Length) return;
            string label = Regex.Replace(target.ToString(start, target.Length - start), @"\s+", " ").Trim();
            if (label.Length == 0) label = linkImage ?? "";
            string? url = Resolve(href);
            if (url == null || label.Length == 0) return;
            target.Length = start;
            if (target.Length > 0 && !char.IsWhiteSpace(target[^1]) && target[^1] is not ('(' or '[' or '"')) target.Append(' ');
            target.Append('[').Append(label.Replace("]", "\\]")).Append("](").Append(url).Append(')');
        }

        /// <summary>Vollständige Adresse; null für Sprungmarken auf derselben Seite, javascript:, mailto: usw.</summary>
        private string? Resolve(string? href)
        {
            if (string.IsNullOrWhiteSpace(href) || href.StartsWith('#')) return null;
            if (!Uri.TryCreate(baseUri, href, out Uri? u) || (u.Scheme != "http" && u.Scheme != "https")) return null;
            return u.AbsoluteUri.Replace(" ", "%20").Replace(")", "%29");
        }

        // ---------------------------------------------------------- Tabellen

        private void StartTable()
        {
            if (table != null) { innerTables++; Block("\n"); return; }
            CloseLink();
            table = new Table { Outer = o };
        }

        private void StartRow()
        {
            if (table == null) return;
            if (innerTables > 0) { Block("\n"); return; }
            EndRow();
            table.Row = new List<string>();
        }

        private void StartCell()
        {
            if (table == null) return;
            if (innerTables > 0) { o.Append(' '); return; }
            EndCell();
            if (table.Row == null) table.Row = new List<string>();
            table.Cell = new StringBuilder();
            o = table.Cell;
        }

        private void EndCell()
        {
            if (table?.Cell == null || innerTables > 0) return;
            CloseLink();
            table.Row!.Add(table.Cell.ToString().Trim());
            table.Cell = null;
            o = table.Outer;
        }

        private void EndRow()
        {
            if (table == null || innerTables > 0) return;
            EndCell();
            if (table.Row is { Count: > 0 } row && row.Any(c => c.Length > 0)) table.Rows.Add(row);
            table.Row = null;
        }

        private void EndTable()
        {
            if (table == null) return;
            if (innerTables > 0) { innerTables--; Block("\n"); return; }
            EndRow();
            Table t = table;
            table = null;
            o = t.Outer;
            if (t.Rows.Count == 0) return;
            int columns = t.Rows.Max(r => r.Count);
            // Layout-Tabellen (eine Zeile/Spalte oder lange Zellen): als normaler Text
            if (t.Rows.Count < 2 || columns < 2 || t.Rows.Any(r => r.Any(c => c.Length > 400)))
            {
                foreach (string cell in t.Rows.SelectMany(r => r).Where(c => c.Length > 0)) { Block("\n\n"); o.Append(cell); }
                Block("\n\n");
                return;
            }
            Block("\n\n");
            for (int i = 0; i < t.Rows.Count; i++)
            {
                IEnumerable<string> cells = Enumerable.Range(0, columns)
                    .Select(c => c < t.Rows[i].Count ? Regex.Replace(t.Rows[i][c], @"\s+", " ").Replace("|", "\\|") : "");
                o.Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
                if (i == 0) o.Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", columns))).Append('\n');
            }
            Block("\n\n");
        }
    }

    private static string PlainText(string html) => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "")), @"\s+", " ").Trim();
}
