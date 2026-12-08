using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Local_AI_Chat;

/// <summary>
/// Kleiner Webserver nur auf 127.0.0.1 für die Webansicht unter Linux: …/app/ = Oberfläche (entpacktes ui),
/// …/data/ = Datenordner (Chat-Bilder, Anhänge). Ein zufälliger Schlüssel im Pfad sorgt dafür, dass andere Programme
/// und Webseiten nichts abrufen können. Nur GET, kein Ausbruch aus den Ordnern, settings.json wird nie ausgeliefert.
/// </summary>
internal sealed class LocalServer : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly string uiFolder;
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>Adresse der Oberfläche, endet mit /.</summary>
    public string AppBase { get; }

    /// <summary>Adresse des Datenordners, endet mit / (ersetzt https://data.local/).</summary>
    public string DataBase { get; }

    public LocalServer(string uiFolder)
    {
        this.uiFolder = Path.GetFullPath(uiFolder);
        int port = FreePort();
        string root = $"http://127.0.0.1:{port}/{token}/";
        AppBase = root + "app/";
        DataBase = root + "data/";
        listener.Prefixes.Add(root);
        listener.Start();
        _ = Task.Run(LoopAsync);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private async Task LoopAsync()
    {
        while (listener.IsListening)
        {
            HttpListenerContext c;
            try { c = await listener.GetContextAsync(); }
            catch { return; }   // beendet
            _ = Task.Run(() => Serve(c));
        }
    }

    private void Serve(HttpListenerContext c)
    {
        try
        {
            string path = c.Request.Url?.AbsolutePath ?? "";
            string app = $"/{token}/app/", data = $"/{token}/data/";
            string? file = c.Request.HttpMethod != "GET" ? null
                : path.StartsWith(app, StringComparison.Ordinal) ? Resolve(uiFolder, path[app.Length..])
                : path.StartsWith(data, StringComparison.Ordinal) ? Resolve(Path.GetFullPath(Settings.DataFolder), path[data.Length..])
                : null;
            if (file == null)
            {
                c.Response.StatusCode = 404;
                c.Response.Close();
                return;
            }
            c.Response.ContentType = Mime(file);
            c.Response.Headers["Cache-Control"] = "no-store";
            using FileStream f = File.OpenRead(file);
            c.Response.ContentLength64 = f.Length;
            f.CopyTo(c.Response.OutputStream);
            c.Response.Close();
        }
        catch
        {
            try { c.Response.Abort(); } catch { }
        }
    }

    /// <summary>Datei unterhalb von <paramref name="root"/>; null bei Ausbruch, fehlender Datei oder settings.json.</summary>
    private static string? Resolve(string root, string relativeUrl)
    {
        string rel = Uri.UnescapeDataString(relativeUrl).Replace('/', Path.DirectorySeparatorChar);
        string full = Path.GetFullPath(Path.Combine(root, rel));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        if (Path.GetFileName(full).Equals("settings.json", StringComparison.OrdinalIgnoreCase)) return null;
        return File.Exists(full) ? full : null;
    }

    private static string Mime(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".txt" or ".md" => "text/plain; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };

    public void Dispose()
    {
        try { listener.Stop(); listener.Close(); } catch { }
    }
}
