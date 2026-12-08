using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Chat;

/// <summary>Werkzeuge "web_search" (DuckDuckGo, ohne Konto/Key) und "web_read" (Seite als Text) für das Modell.</summary>
internal static class WebTools
{
    private static readonly HttpClient http = CreateClient();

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
        Function("web_read", "Lädt eine Webseite und gibt ihren lesbaren Text zurück (gekürzt).",
                 new JsonObject { ["url"] = new JsonObject { ["type"] = "string", ["description"] = "Vollständige Adresse (https://…)" } }, "url"),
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
        "web_read" => await ReadAsync(args["url"]?.ToString() ?? "", ct),
        _ => "Unbekanntes Werkzeug",
    };

    private static async Task<string> SearchAsync(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return "Keine Suchbegriffe angegeben.";
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["q"] = query, ["kl"] = "de-de" });
        using HttpResponseMessage r = await http.PostAsync("https://html.duckduckgo.com/html/", content, ct);
        string html = await r.Content.ReadAsStringAsync(ct);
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

    private static async Task<string> ReadAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            return "Ungültige Adresse – bitte mit https:// angeben.";
        using HttpResponseMessage r = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!r.IsSuccessStatusCode) return $"Seite nicht geladen: HTTP {(int)r.StatusCode}";
        string type = r.Content.Headers.ContentType?.MediaType ?? "";
        if (!type.Contains("html") && !type.StartsWith("text/") && !type.Contains("json") && !type.Contains("xml"))
            return $"Die Adresse liefert keinen Text ({type}).";
        var buffer = new MemoryStream();
        await using (Stream s = await r.Content.ReadAsStreamAsync(ct))
        {
            var b = new byte[81920];
            int n;
            while ((n = await s.ReadAsync(b, ct)) > 0 && buffer.Length < 3_000_000) buffer.Write(b, 0, n);
        }
        Encoding encoding = Encoding.UTF8;
        try { if (r.Content.Headers.ContentType?.CharSet is string cs && cs.Length > 0) encoding = Encoding.GetEncoding(cs.Trim('"')); } catch { }
        string raw = encoding.GetString(buffer.ToArray());
        string title = Regex.Match(raw, @"<title[^>]*>(.*?)</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase) is { Success: true } t ? PlainText(t.Groups[1].Value) : "";
        string text = type.Contains("html") ? HtmlToText(raw) : raw;
        const int max = 15000;
        if (text.Length > max) text = text[..max] + "\n… (gekürzt)";
        return $"Seite: {uri}\nTitel: {title}\n\n{text}";
    }

    private static string HtmlToText(string html)
    {
        string s = Regex.Replace(html, @"<(script|style|noscript|svg|nav|footer|header|form|iframe)[^>]*>.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<!--.*?-->", " ", RegexOptions.Singleline);
        s = Regex.Replace(s, @"<(br|/p|/div|/li|/h[1-6]|/tr|/section|/article)[^>]*>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<li[^>]*>", "\n• ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<h([1-6])[^>]*>", m => "\n" + new string('#', int.Parse(m.Groups[1].Value)) + " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", " ");
        s = WebUtility.HtmlDecode(s);
        s = Regex.Replace(s, @"[ \t ]+", " ");
        s = Regex.Replace(s, @"\s*\n\s*(\n\s*)+", "\n\n");
        return s.Trim();
    }

    private static string PlainText(string html) => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "")), @"\s+", " ").Trim();
}
