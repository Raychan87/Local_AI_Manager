using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Local_AI_Manager;

/// <summary>
/// SearXNG als Suchdienst für den Local AI Chat (Entscheidung des Nutzers 11.12.2026): Quelltext von GitHub in Tools\SearXNG,
/// eigene Python-Umgebung per uv, läuft mit dem Manager auf Port <see cref="Port"/> (Standard 9296).
/// Zugriff: von diesem PC frei, von anderen Geräten (Chat auf dem Notebook) nur mit dem API-Key von llama-swap
/// (Authorization: Bearer) – ohne Key nur 127.0.0.1. Das prüft das Startskript <see cref="ServeScript"/>, das der Manager
/// bei jedem Start neu schreibt; es ersetzt unter Windows auch das Unix-Modul pwd (SearXNG läuft offiziell nur unter Linux).
/// </summary>
internal sealed class SearXng : IDisposable
{
    public static int Port => LocalPorts.Search;
    public static string Folder => Path.Combine(Paths.Root, "Tools", "SearXNG");
    public static string Python => OperatingSystem.IsWindows()
        ? Path.Combine(Folder, "venv", "Scripts", "python.exe")
        : Path.Combine(Folder, "venv", "bin", "python");
    private static string VersionFile => Path.Combine(Folder, "version.txt");
    private static string SettingsFile => Path.Combine(Folder, "settings.yml");
    private static string ServeFile => Path.Combine(Folder, "local_ai_serve.py");
    private static string LogFile => Paths.Log("searxng.log");
    /// <summary>Was ein Update behält: Python-Umgebung und Einstellungen (mit dem geheimen Schlüssel).</summary>
    public static readonly string[] Kept = { "venv", "settings.yml" };

    private readonly string key;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly object logLock = new();
    private Process? process;
    private StreamWriter? log;
    private DateTime nextAttempt = DateTime.MinValue;
    private DateTime startedAt;
    private int failedStarts;

    public SearXng(string key) => this.key = key;

    /// <summary>Installiert: Quelltext und Python-Umgebung da.</summary>
    public static bool Present() => File.Exists(Python) && File.Exists(Path.Combine(Folder, "searx", "webapp.py"));

    /// <summary>Installierter Stand, z. B. „2026.12.11-810901e“ (Datum und Commit; SearXNG hat keine Versionsnummern).</summary>
    public static string? InstalledVersion(string? folder = null)
    {
        try
        {
            string f = Path.Combine(folder ?? Folder, "version.txt");
            return File.Exists(f) ? File.ReadAllText(f).Trim() : null;
        }
        catch { return null; }
    }

    public bool Running => process is { HasExited: false };
    public bool Ready { get; private set; }
    public string? Error { get; private set; }
    /// <summary>Zeitpunkt der letzten Suchanfrage (das Startskript meldet jede mit <see cref="SearchMark"/>).</summary>
    public DateTime LastSearch { get; private set; }
    private const string SearchMark = "@local-ai-search";

    /// <summary>Jeden Takt: starten bzw. stoppen und prüfen, ob der Dienst antwortet; nach einem Absturz neu starten.</summary>
    public async Task SyncAsync(bool wanted)
    {
        if (!wanted)
        {
            if (process != null) Stop();
            Ready = false;
            Error = null;
            failedStarts = 0;
            nextAttempt = DateTime.MinValue;
            return;
        }
        if (!Running)
        {
            Ready = false;
            if (process != null)
            {
                int code = -1;
                try { code = process.ExitCode; } catch { }
                Error = Lang.T("update.stoppedCode0Details", code);
                process.Dispose();
                process = null;
            }
            if (DateTime.Now >= nextAttempt) Launch();
            return;
        }
        try
        {
            using HttpResponseMessage r = await http.GetAsync($"http://127.0.0.1:{Port}/healthz");
            Ready = r.IsSuccessStatusCode;
        }
        catch { Ready = false; }
        if (Ready)
        {
            Error = null;
            if (DateTime.Now - startedAt > TimeSpan.FromMinutes(1)) failedStarts = 0;
        }
    }

    private void Launch()
    {
        failedStarts++;
        nextAttempt = DateTime.Now.AddSeconds(Math.Min(60, 5 * failedStarts));
        if (!Present()) { Error = Lang.T("update.notInstalled"); return; }
        if (!LocalPorts.IsFree(Port)) { Error = Lang.T("manager.port0IsIn2", Port); return; }
        try
        {
            WriteFiles();
            lock (logLock)
            {
                log?.Dispose();
                var info = new FileInfo(LogFile);
                log = new StreamWriter(LogFile, info.Exists && info.Length < 1_000_000, new UTF8Encoding(false)) { AutoFlush = true };
                log.WriteLine($"===== Start {DateTime.Now:dd.MM.yyyy HH:mm:ss} (Port {Port}{(key.Length > 0 ? ", Heimnetz mit Key" : ", nur dieser PC")}) =====");
            }
            var psi = new ProcessStartInfo(Python)
            {
                WorkingDirectory = Folder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (string a in new[] { "-I", "-X", "utf8", ServeFile }) psi.ArgumentList.Add(a);
            psi.Environment["SEARXNG_SETTINGS_PATH"] = SettingsFile;
            psi.Environment["LOCAL_AI_SEARCH_PORT"] = Port.ToString();
            // ohne Key nur auf diesem PC erreichbar: SearXNG selbst hat keine Anmeldung
            psi.Environment["LOCAL_AI_SEARCH_HOST"] = key.Length > 0 ? "0.0.0.0" : "127.0.0.1";
            if (key.Length > 0) psi.Environment["SWAP_KEY"] = key;   // nur für diesen Prozess

            var p = new Process { StartInfo = psi };
            DataReceivedEventHandler write = (_, e) =>
            {
                if (e.Data == null) return;
                if (e.Data == SearchMark) { LastSearch = DateTime.Now; return; }   // nur Meldung, nicht ins Protokoll
                lock (logLock) { try { log?.WriteLine(e.Data); } catch { } }
            };
            p.OutputDataReceived += write;
            p.ErrorDataReceived += write;
            p.Start();
            Job.Record(p);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            process = p;
            startedAt = DateTime.Now;
        }
        catch (Exception ex) { Error = Lang.T("images.doesNotStart") + ex.Message; }
    }

    /// <summary>Neu starten (z. B. nach einem Portwechsel): beenden und sofort wieder erlauben.</summary>
    public void Restart()
    {
        Stop();
        failedStarts = 0;
        Error = null;
        nextAttempt = DateTime.MinValue;
    }

    public void Stop()
    {
        Ready = false;
        Process? p = process;
        process = null;
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        try { p.WaitForExit(3000); } catch { }
        p.Dispose();
        lock (logLock)
        {
            try { log?.WriteLine($"===== Ende {DateTime.Now:dd.MM.yyyy HH:mm:ss} ====="); } catch { }
            log?.Dispose();
            log = null;
        }
    }

    public void Dispose()
    {
        Stop();
        http.Dispose();
    }

    // ------------------------------------------------------------------ Dateien

    /// <summary>Startskript immer neu schreiben; Einstellungen nur, wenn sie fehlen (geheimer Schlüssel bleibt).</summary>
    private static void WriteFiles()
    {
        File.WriteAllText(ServeFile, ServeScript.Replace("{unauthorized}", JsonSerializer.Serialize(Lang.T("update.apiKeyMissingOr"))), new UTF8Encoding(false));
        string name = JsonSerializer.Serialize(Lang.T("update.localAiSearch"));
        if (File.Exists(SettingsFile))
        {
            // frühere Versionen schrieben hier Programmcode statt des Namens
            const string wrong = "instance_name: Lang.T(\"update.localAiSearch\")";
            string old = File.ReadAllText(SettingsFile);
            if (old.Contains(wrong)) File.WriteAllText(SettingsFile, old.Replace(wrong, "instance_name: " + name), new UTF8Encoding(false));
            return;
        }
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        File.WriteAllText(SettingsFile, SettingsTemplate.Replace("{secret}", secret).Replace("{name}", name), new UTF8Encoding(false));
    }

    // Einstellungen für den Chat: JSON-Ausgabe an, ohne Begrenzer (nur eigene Geräte), ohne Valkey, ohne Bild-Proxy
    private const string SettingsTemplate = """
        # Vom Local AI Manager angelegt. Änderungen bleiben bei Updates erhalten; zum Zurücksetzen die Datei löschen.
        use_default_settings: true
        general:
          instance_name: {name}
        server:
          secret_key: "{secret}"
          limiter: false
          public_instance: false
          image_proxy: false
        search:
          safe_search: 0
          formats: [html, json]
        valkey:
          url: false
        """;

    /// <summary>
    /// Startskript: Ersatz für pwd (Windows), Key-Prüfung für fremde Geräte, Webserver von Werkzeug (Flask) mit Threads –
    /// für die Suchen eines Haushalts reicht das; granian (Produktionsserver von SearXNG) braucht es dafür nicht.
    /// </summary>
    private const string ServeScript = """
        # Vom Local AI Manager geschrieben, wird bei jedem Start ersetzt.
        # Startet SearXNG für den Local AI Chat: von diesem PC frei, von anderen Geräten nur mit API-Key (Authorization: Bearer).
        import hmac
        import logging
        import os
        import sys
        import types

        if os.name == "nt" and "pwd" not in sys.modules:
            # Unix-Modul; SearXNG braucht es nur für eine Log-Zeile, wenn Valkey nicht erreichbar ist (Valkey ist aus)
            sys.modules["pwd"] = types.ModuleType("pwd")
        sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))   # -I nimmt den Skriptordner nicht auf

        from werkzeug.serving import run_simple
        from searx.webapp import app

        HOST = os.environ.get("LOCAL_AI_SEARCH_HOST", "127.0.0.1")
        PORT = int(os.environ.get("LOCAL_AI_SEARCH_PORT", "9296"))
        KEY = os.environ.get("SWAP_KEY", "").strip().encode("utf-8")
        LOCAL = {"127.0.0.1", "::1", "::ffff:127.0.0.1"}


        def guard(inner):
            def wsgi(environ, start_response):
                if environ.get("REMOTE_ADDR") not in LOCAL:
                    kind, _, value = (environ.get("HTTP_AUTHORIZATION") or "").strip().partition(" ")
                    if not KEY or kind.lower() != "bearer" or not hmac.compare_digest(value.strip().encode("utf-8"), KEY):
                        start_response("401 Unauthorized", [("Content-Type", "text/plain; charset=utf-8")])
                        return [{unauthorized}.encode("utf-8")]
                if environ.get("PATH_INFO") == "/search":
                    print("@local-ai-search", flush=True)   # nur dass gesucht wird, nicht wonach (Anzeige im Manager)
                return inner(environ, start_response)
            return wsgi


        logging.getLogger("werkzeug").setLevel(logging.ERROR)   # keine Zeile je Anfrage im Protokoll
        print(f"SearXNG für Local AI auf {HOST}:{PORT}", flush=True)
        run_simple(HOST, PORT, guard(app), threaded=True, use_reloader=False)
        """;

    // ------------------------------------------------------------------ Quelltext von GitHub

    /// <summary>
    /// Aus dem GitHub-Archiv nur das Nötige entpacken: das Paket searx, requirements.txt und LICENSE. Andere Teile enthalten
    /// Dateinamen mit „:“, die Windows nicht anlegen kann (Vorlagen für Linux-Server).
    /// </summary>
    public static void ExtractSource(string zip, string target)
    {
        Directory.CreateDirectory(target);
        string fullTarget = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        using ZipArchive archive = ZipFile.OpenRead(zip);
        foreach (ZipArchiveEntry e in archive.Entries)
        {
            int slash = e.FullName.IndexOf('/');
            if (slash < 0) continue;
            string rel = e.FullName[(slash + 1)..];   // ohne „searxng-searxng-<commit>/“
            if (rel.Length == 0 || !(rel.StartsWith("searx/", StringComparison.Ordinal) || rel is "requirements.txt" or "LICENSE")) continue;
            if (rel.Contains(':') || rel.Split('/').Any(p => p == "..")) continue;
            string path = Path.GetFullPath(Path.Combine(target, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(fullTarget, StringComparison.Ordinal)) continue;
            if (rel.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            e.ExtractToFile(path, true);
        }
        if (!File.Exists(Path.Combine(target, "searx", "webapp.py"))) throw new Exception(Lang.T("update.searxWebappPyMissing"));
    }
}
