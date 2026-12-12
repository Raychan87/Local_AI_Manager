using System.Diagnostics;
using System.Net.Sockets;

namespace Local_AI_Translate;

/// <summary>
/// API-Key unter Linux: steht unverändert in settings.json. Die Datei ist nur für den eigenen Benutzer lesbar
/// (Rechte 600, Ordner 700 – siehe <see cref="Settings.Save"/>), wie z. B. die Schlüssel in ~/.ssh.
/// </summary>
internal sealed class FileKeyProtector : IKeyProtector
{
    public string Protect(string key) => key;
    public string Unprotect(string stored) => stored;
}

/// <summary>Dateien und Ordner mit dem Standardprogramm des Desktops öffnen (xdg-open).</summary>
internal static class Desktop
{
    public static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { path }, UseShellExecute = false }); }
        catch { }
    }
}

/// <summary>
/// Systemmeldungen über notify-send (libnotify). Mit Datei bekommt die Meldung einen Knopf „Öffnen“, wo der Desktop
/// das kann (notify-send ab 0.7.9: -A … --wait); sonst bleibt es eine einfache Meldung.
/// </summary>
internal static class Notifications
{
    public static void Show(string title, string message, string? openFile = null) => _ = Task.Run(() =>
    {
        try
        {
            if (openFile != null)
            {
                // Wartet, bis die Meldung geschlossen oder der Knopf gedrückt wird; gibt dann den Namen der Aktion aus
                var info = Info(title, message);
                info.ArgumentList.Insert(0, "--wait");
                info.ArgumentList.Insert(0, "open=" + Lang.T("common.open"));
                info.ArgumentList.Insert(0, "-A");
                using Process? p = Process.Start(info);
                if (p != null)
                {
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit();
                    if (p.ExitCode == 0)
                    {
                        if (output.Trim() == "open") Desktop.Open(openFile);
                        return;
                    }
                }
            }
            using Process? plain = Process.Start(Info(title, message));
            plain?.WaitForExit(5000);
        }
        catch { }   // ohne notify-send: keine Meldung (das Statusfenster zeigt das Ergebnis)
    });

    private static ProcessStartInfo Info(string title, string message)
    {
        var info = new ProcessStartInfo("notify-send") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string a in new[] { "--app-name=Local AI Translate", "--icon=local-ai-translate", title, message }) info.ArgumentList.Add(a);
        return info;
    }
}

/// <summary>
/// Eintrag „Mit Local AI übersetzen“ für PDFs und Textdokumente (DOCX, DOC, ODT, TXT, Markdown, AsciiDoc) unter „Öffnen mit“ in allen Dateimanagern (Nautilus, Dolphin, Thunar, Nemo):
/// eine .desktop-Datei im Benutzerordner (~/.local/share/applications), nicht im Startmenü sichtbar. Startet das Programm
/// mit „--translate Datei …“; läuft es schon, übernimmt die laufende Instanz die Dateien.
/// </summary>
internal static class FileManagerMenu
{
    private const string FileName = "local-ai-translate-background.desktop";

    private static string Folder => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } data ? data
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
        "applications");

    private static string FilePath => Path.Combine(Folder, FileName);

    /// <summary>Befehl des Pakets (/usr/bin/local-ai-translate), sonst die laufende Programmdatei.</summary>
    private static string Command => File.Exists("/usr/bin/local-ai-translate") ? "/usr/bin/local-ai-translate" : Environment.ProcessPath ?? "local-ai-translate";

    private static string Content =>
        "[Desktop Entry]\n" +
        "Type=Application\n" +
        "Name=" + Lang.T("explorer.verb") + "\n" +
        "Comment=" + Lang.T("desktop.comment") + "\n" +
        $"Exec=\"{Command.Replace("\"", "\\\"")}\" --translate %F\n" +
        "Icon=local-ai-translate\n" +
        "MimeType=application/pdf;application/vnd.openxmlformats-officedocument.wordprocessingml.document;application/msword;" +
        "application/vnd.oasis.opendocument.text;text/plain;text/markdown;text/x-markdown;text/asciidoc;text/x-asciidoc;\n" +
        "NoDisplay=true\n" +
        "Terminal=false\n";

    public static bool IsEnabled => File.Exists(FilePath);

    public static void Set(bool on)
    {
        if (on)
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, Content);
        }
        else if (File.Exists(FilePath)) File.Delete(FilePath);
        Refresh();
    }

    /// <summary>Programm verschoben: vorhandenen Eintrag auf den aktuellen Befehl setzen.</summary>
    public static void UpdatePath()
    {
        try
        {
            if (File.Exists(FilePath) && File.ReadAllText(FilePath) != Content)
            {
                File.WriteAllText(FilePath, Content);
                Refresh();
            }
        }
        catch { }
    }

    /// <summary>Zuordnung der Dateitypen neu einlesen lassen (update-desktop-database, falls vorhanden).</summary>
    private static void Refresh()
    {
        try
        {
            var info = new ProcessStartInfo("update-desktop-database") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            info.ArgumentList.Add(Folder);
            using Process? p = Process.Start(info);
            p?.WaitForExit(5000);
        }
        catch { }
    }
}

/// <summary>Kann der Desktop ein Tray-Symbol zeigen? (StatusNotifier über D-Bus, wie es Avalonia unter Linux nutzt)</summary>
internal static class TraySupport
{
    /// <summary>
    /// Fragt den Sitzungsbus, ob ein StatusNotifierWatcher läuft (KDE, Ubuntu-GNOME mit AppIndicator, XFCE, Cinnamon …).
    /// Ohne dbus-send und gdbus oder bei einem Fehler: kein Tray (Schließen beendet dann das Programm).
    /// </summary>
    public static bool IsAvailable()
    {
        if (OperatingSystem.IsWindows()) return true;   // nur zum Ausprobieren der Oberfläche unter Windows
        string? reply =
            Run("dbus-send", "--session", "--print-reply", "--dest=org.freedesktop.DBus", "/org/freedesktop/DBus",
                "org.freedesktop.DBus.NameHasOwner", "string:org.kde.StatusNotifierWatcher")
            ?? Run("gdbus", "call", "--session", "--dest", "org.freedesktop.DBus", "--object-path", "/org/freedesktop/DBus",
                "--method", "org.freedesktop.DBus.NameHasOwner", "org.kde.StatusNotifierWatcher");
        return reply != null && reply.Contains("true", StringComparison.Ordinal);
    }

    /// <summary>Programm starten und die Ausgabe holen; null, wenn es fehlt, scheitert oder länger als 3 s braucht.</summary>
    private static string? Run(string file, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (string a in args) info.ArgumentList.Add(a);
            using Process? p = Process.Start(info);
            if (p == null) return null;
            Task<string> output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return null; }
            return p.ExitCode == 0 ? output.Result : null;
        }
        catch { return null; }
    }
}

/// <summary>
/// Nur eine Instanz: Die erste lauscht auf einem Unix-Socket im Laufzeitordner des Benutzers ($XDG_RUNTIME_DIR);
/// ein zweiter Start meldet sich dort und beendet sich. Nachricht „show“: die erste holt ihr Fenster nach vorn;
/// „translate“ mit einem Pfad je Zeile: die Dateien im Hintergrund übersetzen (Dateimanager → „Öffnen mit“).
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private Socket? listener;

    private static string SocketPath =>
        Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } dir ? dir : Path.GetTempPath(),
            $"local-ai-translate-{Environment.UserName}.sock");

    /// <summary>true: eine Instanz läuft schon und hat die Nachricht bekommen (Fenster zeigen bzw. Dateien übersetzen).</summary>
    public static bool NotifyRunning(IReadOnlyList<string> files)
    {
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(SocketPath));
            string message = files.Count == 0 ? "show" : "translate\n" + string.Join("\n", files);
            s.Send(System.Text.Encoding.UTF8.GetBytes(message));
            s.Shutdown(SocketShutdown.Send);
            return true;
        }
        catch { return false; }
    }

    /// <summary>true: eine Instanz lauscht noch (Nachricht „ping“ wird ignoriert).</summary>
    public static bool IsRunning()
    {
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(SocketPath));
            s.Send("ping"u8.ToArray());
            s.Shutdown(SocketShutdown.Send);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Auf weitere Starts lauschen; die Rückrufe laufen in einem Fremd-Thread.</summary>
    public void Listen(Action onShow, Action<IReadOnlyList<string>> onTranslate)
    {
        try
        {
            File.Delete(SocketPath);   // Rest eines abgestürzten Laufs
            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
            listener.Listen(4);
        }
        catch { listener = null; return; }   // ohne Socket läuft das Programm trotzdem, nur ohne „nach vorn holen“

        Socket l = listener;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using Socket client = await l.AcceptAsync();
                    // Nachricht bis zum Ende lesen (der Absender schließt die Sendeseite); höchstens 3 s warten
                    using var stream = new NetworkStream(client, ownsSocket: false);
                    using var timeout = new CancellationTokenSource(3000);
                    using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
                    string message = "";
                    try { message = await reader.ReadToEndAsync(timeout.Token); } catch { }
                    string[] lines = message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (lines.Length > 1 && lines[0] == "translate") onTranslate(lines.Skip(1).ToList());
                    else if (lines is ["ping"]) { }
                    else onShow();
                }
                catch (ObjectDisposedException) { return; }
                catch { }
            }
        });
    }

    public void Dispose()
    {
        if (listener == null) return;
        listener.Dispose();
        try { File.Delete(SocketPath); } catch { }
    }
}
