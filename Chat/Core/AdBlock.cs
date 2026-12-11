using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

/// <summary>
/// Werbeblocker für den Browser der KI: uBlock Origin Lite (GPL-3.0, github.com/uBlockOrigin/uBOL-home) gegen bösartige
/// Werbung (Malvertising), dazu die Malware-Liste URLhaus. Die Filterlisten stecken in der Erweiterung selbst – neue Listen
/// gibt es nur mit einer neuen Version. Deshalb lädt der Chat beim Öffnen des Browsers höchstens einmal am Tag die neueste
/// Version von GitHub; die vorige bleibt als Rückfall (Entscheidung des Nutzers 11.12.2026).
/// Belegt 11.12.2026: Mit Edge/WebView2 122 sperrte uBOL fälschlich alle Skripte von cdn.jsdelivr.net (Regeln mit
/// Bedingung auf Antwort-Kopfzeilen, die 122 nicht kennt); mit Edge 159 nicht mehr.
/// </summary>
internal static class AdBlock
{
    private const string Releases = "https://api.github.com/repos/uBlockOrigin/uBOL-home/releases/latest";
    private static readonly TimeSpan CheckEvery = TimeSpan.FromDays(1);
    private static readonly SemaphoreSlim busy = new(1, 1);

    /// <summary>Ordner mit den entpackten Versionen (je Version ein Unterordner) und current.txt.</summary>
    public static string Folder => Path.Combine(Settings.LocalFolder, "ublock");

    /// <summary>Ordner der aktuellen Version; null = noch keine geladen.</summary>
    public static string? Current()
    {
        try
        {
            string version = File.ReadAllText(Path.Combine(Folder, "current.txt")).Trim();
            string path = Path.Combine(Folder, version);
            return version.Length > 0 && File.Exists(Path.Combine(path, "manifest.json")) ? path : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Fester Ordner, aus dem der Browser die Erweiterung lädt. Die Kennung der Erweiterung hängt am Ordner (belegt 11.12.2026:
    /// gleiche Version aus zwei Ordnern = zwei Erweiterungen); nur bei festem Ordner bleiben ihre Einstellungen über Updates
    /// erhalten. Ein Update tauscht den Inhalt aus, solange der Browser zu ist; WebView2 lädt ihn beim nächsten Start neu (belegt).
    /// </summary>
    public static string ActiveFolder => Path.Combine(Folder, "active");

    /// <summary>
    /// Aktuelle Version in den festen Ordner bringen (nur bei geschlossenem Browser aufrufen). Rückgabe: der feste Ordner;
    /// null = keine Erweiterung vorhanden. Klappt das Kopieren nicht, bleibt die bisherige Version.
    /// </summary>
    public static string? Activate()
    {
        string marker = Path.Combine(Folder, "active.txt");
        bool present = File.Exists(Path.Combine(ActiveFolder, "manifest.json"));
        string? version = CurrentVersion();
        if (Current() is not string source) return present ? ActiveFolder : null;
        try
        {
            if (present && File.Exists(marker) && File.ReadAllText(marker).Trim() == version) return ActiveFolder;
            if (Directory.Exists(ActiveFolder)) Directory.Delete(ActiveFolder, true);
            foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(ActiveFolder, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, true);
            }
            File.WriteAllText(marker, version);
        }
        catch (Exception ex) { AppLog.Error("Werbeblocker: neue Version nicht übernommen: " + ex.Message); }
        return File.Exists(Path.Combine(ActiveFolder, "manifest.json")) ? ActiveFolder : null;
    }

    /// <summary>Version der aktuellen Erweiterung (Ordnername), z. B. „2026.1210.1510“; null = keine.</summary>
    public static string? CurrentVersion() => Current() is string path ? Path.GetFileName(path) : null;

    /// <summary>
    /// Aktuelle Version sicherstellen: höchstens einmal am Tag auf GitHub nachsehen und ggf. laden. Fehler (offline, GitHub
    /// nicht erreichbar) → die vorhandene Version; null = gar keine vorhanden (Browser läuft dann ohne Blocker).
    /// </summary>
    public static async Task<string?> EnsureAsync(CancellationToken ct)
    {
        await busy.WaitAsync(ct);
        try
        {
            string stamp = Path.Combine(Folder, "last-check.txt");
            bool due = Current() == null;
            try { due |= !File.Exists(stamp) || DateTime.Now - File.GetLastWriteTime(stamp) > CheckEvery; } catch { due = true; }
            if (!due) return Current();
            try
            {
                await UpdateAsync(ct);
                Directory.CreateDirectory(Folder);
                await File.WriteAllTextAsync(stamp, DateTime.Now.ToString("o"), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { AppLog.Error("Werbeblocker (uBlock Origin Lite) nicht aktualisiert: " + ex.Message); }
            return Current();
        }
        finally { busy.Release(); }
    }

    private static async Task UpdateAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Local-AI-Chat/" + AppInfo.Version);
        var release = JsonNode.Parse(await http.GetStringAsync(Releases, ct)) as JsonObject ?? throw new InvalidOperationException("Antwort von GitHub unlesbar");
        string version = release["tag_name"]?.ToString() ?? "";
        if (version.Length == 0 || version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || version.Contains(".."))
            throw new InvalidOperationException("unbekannte Version");
        if (CurrentVersion() == version) return;
        string? url = (release["assets"] as JsonArray)?
            .Select(a => a?["browser_download_url"]?.ToString())
            .FirstOrDefault(u => u != null && u.EndsWith(".chromium.zip", StringComparison.OrdinalIgnoreCase)
                                 && u.StartsWith("https://github.com/uBlockOrigin/uBOL-home/releases/download/", StringComparison.Ordinal));
        if (url == null) throw new InvalidOperationException("kein Paket für Chromium in der neuesten Version");

        Directory.CreateDirectory(Folder);
        string target = Path.Combine(Folder, version), temp = target + ".neu";
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        await using (Stream zip = await http.GetStreamAsync(url, ct))
        {
            var buffer = new MemoryStream();
            await zip.CopyToAsync(buffer, ct);
            buffer.Position = 0;
            using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
            string root = Path.GetFullPath(temp) + Path.DirectorySeparatorChar;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                // nur innerhalb des Zielordners entpacken
                string path = Path.GetFullPath(Path.Combine(temp, entry.FullName));
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("ungültiger Pfad im Paket");
                if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                entry.ExtractToFile(path, true);
            }
        }
        // Prüfen: Manifest V3 von uBlock Origin Lite
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(temp, "manifest.json"), ct));
        if (manifest?["manifest_version"]?.GetValue<int>() != 3 || manifest["declarative_net_request"] == null)
            throw new InvalidOperationException("Paket ist keine uBlock-Origin-Lite-Erweiterung (Manifest V3)");
        if (Directory.Exists(target)) Directory.Delete(target, true);
        Directory.Move(temp, target);

        string? previous = CurrentVersion();
        await File.WriteAllTextAsync(Path.Combine(Folder, "current.txt"), version, ct);
        AppLog.Info($"Werbeblocker: uBlock Origin Lite {version} geladen" + (previous != null ? $" (vorher {previous})" : ""));
        // ältere Versionen entfernen, die vorige bleibt als Rückfall
        foreach (string dir in Directory.GetDirectories(Folder))
        {
            string name = Path.GetFileName(dir);
            if (name == version || name == previous || name == "active") continue;
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
