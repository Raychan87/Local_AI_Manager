using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>Eigenes Programm (Manager, Chat, Translate): installierte und neueste Version; Newer = neuere Version im Release, sonst null.</summary>
internal sealed record ProgramRow(string Key, string Name, string? Installed, string? Newer);

/// <summary>
/// Neue Versionen der eigenen Programme (Entscheidung des Nutzers 11.12.2026): Der Manager prüft für alle drei, zusammen mit den
/// Werkzeugen. Quelle ist die Datei versions.json im neuesten Release auf GitHub (legt build-all.bat an, der Nutzer lädt sie mit
/// den exe hoch), z. B. {"manager":"1.6.5","chat":"1.8.1","translate":"1.3.0"}. Angezeigt im Statusfenster unter „Versionen“,
/// ein Klick öffnet die Release-Seite; heruntergeladen wird nichts.
/// </summary>
internal sealed partial class Updater
{
    private static readonly (string Key, string Name, string Exe, string Package)[] Programs =
    {
        ("manager", "Local AI Manager", "Local_AI_Manager", "local-ai-manager"),
        ("chat", "Local AI Chat", "Local_AI_Chat", "local-ai-chat"),
        ("translate", "Local AI Translate", "Local_AI_Translate", "local-ai-translate"),
    };

    /// <summary>Zeilen der eigenen Programme (nur installierte); leer, solange nicht geprüft.</summary>
    public IReadOnlyList<ProgramRow> ProgramLines { get; private set; } = Array.Empty<ProgramRow>();

    /// <summary>Fehler beim Abgleich (z. B. GitHub nicht erreichbar, Release ohne versions.json); null = ok.</summary>
    public string? ProgramError { get; private set; }

    /// <summary>Seite des neuesten Releases (Klick auf eine Programmzeile).</summary>
    public static string ReleaseUrl { get; private set; } = AppInfo.RepoUrl + "/releases/latest";

    /// <summary>„owner/name“ aus der Projektseite (GitHub leitet umbenannte Projekte weiter, HttpClient folgt).</summary>
    private static string OwnRepo => new Uri(AppInfo.RepoUrl).AbsolutePath.Trim('/');

    /// <summary>fromCache: gemerkte Versionen nutzen statt GitHub. false = GitHub-Limit erreicht (gemerkte Versionen bleiben stehen).</summary>
    private async Task<bool> CheckProgramsAsync(bool fromCache)
    {
        Dictionary<string, string>? latest = null;
        string? error = null;
        bool limited = false;
        if (fromCache)
        {
            latest = cache.Programs;
            if (cache.ReleaseUrl != null) ReleaseUrl = cache.ReleaseUrl;
        }
        else try
        {
            using JsonDocument release = JsonDocument.Parse(await GitHubAsync($"https://api.github.com/repos/{OwnRepo}/releases/latest"));
            JsonElement root = release.RootElement;
            if (root.TryGetProperty("html_url", out JsonElement page) && page.GetString() is string url
                && url.StartsWith("https://github.com/", StringComparison.Ordinal)) ReleaseUrl = url;
            string? file = null;
            if (root.TryGetProperty("assets", out JsonElement assets))
                foreach (JsonElement a in assets.EnumerateArray())
                    if (a.GetProperty("name").GetString() == "versions.json") file = a.GetProperty("browser_download_url").GetString();
            if (file == null || !file.StartsWith("https://github.com/", StringComparison.Ordinal))
                error = Lang.T("update.latestReleaseWithoutVersions");
            else
            {
                using JsonDocument v = JsonDocument.Parse(await dl.GetStringAsync(file));
                latest = v.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)
                          .ToDictionary(p => p.Name.ToLowerInvariant(), p => p.Value.GetString()!);
            }
        }
        catch (GitHubLimitException) { limited = true; latest = cache.Programs; }   // zuletzt bekannte Versionen bleiben, ohne Meldung
        catch (Exception ex) { error = "GitHub: " + ex.Message; }
        if (!fromCache && !limited && latest != null) { cache.Programs = latest; cache.ReleaseUrl = ReleaseUrl; }

        var rows = new List<ProgramRow>();
        foreach (var (key, name, exe, package) in Programs)
        {
            string? installed = key == "manager" ? AppInfo.Version : await ProgramVersionAsync(exe, package);
            if (installed == null) continue;   // Programm nicht installiert
            string? newer = latest != null && latest.TryGetValue(key, out string? l) && IsNewer(l, installed) ? l : null;
            rows.Add(new ProgramRow(key, name, installed, newer));
            ManagerLog.Info($"Versionen: {name} installiert {installed}, Release {(latest != null && latest.TryGetValue(key, out string? r) ? r : "–")}");
        }
        ProgramLines = rows;
        ProgramError = error;
        if (error != null) ManagerLog.Write("Versionen (eigene Programme): " + error);
        return !limited;
    }

    /// <summary>Version eines installierten Programms. Windows: Versionsangabe der exe neben dem Manager; Linux: das .deb-Paket.</summary>
    private static async Task<string?> ProgramVersionAsync(string exe, string package)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                string file = Path.Combine(Paths.Root, exe + ".exe");
                return File.Exists(file) ? CleanVersion(FileVersionInfo.GetVersionInfo(file).ProductVersion) : null;
            }
            string output = await OutputAsync(new ProcessStartInfo("dpkg-query", $"-W -f=${{Version}} {package}"));
            return CleanVersion(output);
        }
        catch { return null; }
    }

    /// <summary>„1.8.1+d26280b…“ → „1.8.1“; nur Zahlen mit Punkten, sonst null.</summary>
    private static string? CleanVersion(string? v)
    {
        Match m = Regex.Match(v ?? "", @"^\s*(\d+(?:\.\d+){1,3})");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static bool IsNewer(string latest, string installed) =>
        Version.TryParse(CleanVersion(latest), out Version? l) && Version.TryParse(installed, out Version? i) && l > i;
}
