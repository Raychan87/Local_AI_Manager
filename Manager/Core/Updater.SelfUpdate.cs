using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Local_AI_Manager;

/// <summary>Eine neue exe im neuesten Release: welches Programm, welche Version, woher, mit welcher Prüfsumme.</summary>
internal sealed record ProgramAsset(string Key, string Name, string Exe, string Installed, string Version, string Url, string Sha256);

/// <summary>
/// Eigene Programme per Knopf aktualisieren (nur Windows, Entscheidung des Nutzers 12.12.2026): exe aus dem neuesten Release
/// laden, Prüfsumme (GitHub „digest“) und Versionsangabe prüfen, alte exe nach *.exe.old umbenennen (eine laufende exe lässt
/// sich umbenennen), neue einsetzen. Nur auf Klick, nie von selbst. Der Bild-MCP kommt mit der Manager-exe (Templates).
/// </summary>
internal sealed partial class Updater
{
    /// <summary>Fortschritt des Programm-Updates für das Statusfenster; null = läuft nicht.</summary>
    public string? ProgramUpdateText { get; set; }

    /// <summary>Neuestes Release abfragen: die exe der installierten Programme, die darin neuer sind.</summary>
    public async Task<List<ProgramAsset>> FindProgramUpdatesAsync()
    {
        using JsonDocument release = JsonDocument.Parse(await GitHubAsync($"https://api.github.com/repos/{OwnRepo}/releases/latest"));
        var assets = new Dictionary<string, (string Url, string? Digest)>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement a in release.RootElement.GetProperty("assets").EnumerateArray())
            assets[a.GetProperty("name").GetString()!] = (a.GetProperty("browser_download_url").GetString()!,
                a.TryGetProperty("digest", out JsonElement d) ? d.GetString() : null);
        if (!assets.TryGetValue("versions.json", out var file) || !IsGitHub(file.Url))
            throw new InvalidOperationException(Lang.T("update.latestReleaseWithoutVersions"));
        using JsonDocument versions = JsonDocument.Parse(await dl.GetStringAsync(file.Url));

        var list = new List<ProgramAsset>();
        foreach (var (key, name, exe, package) in Programs)
        {
            string? installed = await ProgramVersionAsync(exe, package);
            if (installed == null || !versions.RootElement.TryGetProperty(key, out JsonElement v)
                || v.GetString() is not string latest || !IsNewer(latest, installed)) continue;
            if (!assets.TryGetValue(exe + ".exe", out var asset) || !IsGitHub(asset.Url)
                || asset.Digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) != true)
                throw new InvalidOperationException(Lang.T("update.programAssetMissing", exe + ".exe"));
            list.Add(new ProgramAsset(key, name, exe, installed, latest, asset.Url, asset.Digest["sha256:".Length..]));
        }
        return list;
    }

    private static bool IsGitHub(string url) => url.StartsWith("https://github.com/", StringComparison.Ordinal);

    /// <summary>Alle laden und prüfen, bevor irgendetwas getauscht wird.</summary>
    public async Task DownloadProgramsAsync(IReadOnlyList<ProgramAsset> list, string folder, Action changed)
    {
        Directory.CreateDirectory(folder);
        foreach (ProgramAsset a in list)
        {
            string target = Path.Combine(folder, a.Exe + ".exe");
            using (HttpResponseMessage r = await dl.GetAsync(a.Url, HttpCompletionOption.ResponseHeadersRead))
            {
                r.EnsureSuccessStatusCode();
                long total = r.Content.Headers.ContentLength ?? 0, done = 0;
                await using Stream from = await r.Content.ReadAsStreamAsync();
                await using FileStream to = File.Create(target);
                var buffer = new byte[1 << 20];
                int n, shown = -1;
                while ((n = await from.ReadAsync(buffer)) > 0)
                {
                    await to.WriteAsync(buffer.AsMemory(0, n));
                    done += n;
                    int percent = total > 0 ? (int)(done * 100 / total) : 0;
                    if (percent == shown) continue;
                    shown = percent;
                    ProgramUpdateText = Lang.T("update.programDownloading", a.Name, percent);
                    changed();
                }
            }
            string hash;
            await using (FileStream s = File.OpenRead(target)) hash = Convert.ToHexString(await SHA256.HashDataAsync(s));
            if (!hash.Equals(a.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Lang.T("update.programChecksum", a.Exe + ".exe"));
            // passt die exe nicht zu versions.json, böte der Manager nach dem Tausch dasselbe Update wieder an
            if (!IsNewer(FileVersionInfo.GetVersionInfo(target).ProductVersion ?? "", a.Installed))
                throw new InvalidOperationException(Lang.T("update.programNotNewer", a.Exe + ".exe"));
        }
    }

    /// <summary>Alte exe nach *.exe.old, neue an ihre Stelle. Geht eine nicht, bleiben alle wie vorher.</summary>
    public static void SwapPrograms(IReadOnlyList<ProgramAsset> list, string folder)
    {
        var swapped = new List<string>();
        try
        {
            foreach (ProgramAsset a in list)
            {
                string exe = Path.Combine(Paths.Root, a.Exe + ".exe");
                File.Move(exe, exe + ".old", true);
                swapped.Add(exe);
                File.Move(Path.Combine(folder, a.Exe + ".exe"), exe);
            }
        }
        catch
        {
            foreach (string exe in swapped)
                try { File.Move(exe + ".old", exe, true); }
                catch (Exception ex) { ManagerLog.Write($"Alte {Path.GetFileName(exe)} nicht zurückgeholt: {ex.Message}"); }
            throw;
        }
    }

    /// <summary>Laufende Instanzen eines eigenen Programms aus diesem Ordner.</summary>
    public static List<Process> RunningProgram(string exe)
    {
        string path = Path.Combine(Paths.Root, exe + ".exe");
        var list = new List<Process>();
        foreach (Process p in Process.GetProcessesByName(exe))
        {
            try { if (string.Equals(p.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase)) { list.Add(p); continue; } }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            p.Dispose();
        }
        return list;
    }
}
