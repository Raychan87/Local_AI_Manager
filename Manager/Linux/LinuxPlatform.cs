using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Local_AI_Manager;

/// <summary>
/// Einstellungen des Programms unter Linux: der Datenordner (Standard ~/Local_AI). Er steht wie das Design in
/// ~/.config/Local_AI_Manager/settings.json (<see cref="UserSettings"/>); alles Übrige liegt im Datenordner selbst.
/// </summary>
internal static class LinuxSettings
{
    /// <summary>Vorschlag beim ersten Start.</summary>
    public static string DefaultDataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Local_AI");

    /// <summary>Gewählter Datenordner, null = noch nicht gewählt (erster Start).</summary>
    public static string? DataFolder
    {
        get => UserSettings.GetString("dataFolder");
        set => UserSettings.SetString("dataFolder", value);
    }

    /// <summary>
    /// Vorlagen aus dem Paket (/opt/local-ai-manager/template) in den Datenordner kopieren: config.vorlage.linux.yaml,
    /// strata-serve.sh und tabby-serve.py werden immer erneuert (gehören zum Programm), config.yaml legt Setup.CreateConfig daraus an.
    /// </summary>
    public static void CopyTemplates()
    {
        string template = Path.Combine(AppContext.BaseDirectory, "template");
        if (!Directory.Exists(template)) return;   // beim Entwickeln aus bin/: keine Vorlagen
        foreach (string source in Directory.GetFiles(template, "*", SearchOption.AllDirectories))
        {
            try
            {
                string target = Path.Combine(Paths.Root, Path.GetRelativePath(template, source));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target, true);
                if (!OperatingSystem.IsWindows() && target.EndsWith(".sh", StringComparison.Ordinal))
                    File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                                 | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
            catch { }
        }
    }
}

/// <summary>Kann der Desktop ein Tray-Symbol zeigen? (StatusNotifier über D-Bus, wie es Avalonia unter Linux nutzt)</summary>
internal static class TraySupport
{
    /// <summary>
    /// Fragt den Sitzungsbus, ob ein StatusNotifierWatcher läuft (KDE, Ubuntu-GNOME mit AppIndicator, XFCE, Cinnamon …).
    /// Ohne dbus-send und gdbus oder bei einem Fehler: kein Tray (das Statusfenster bekommt dann einen Menüknopf).
    /// </summary>
    public static bool IsAvailable()
    {
        if (OperatingSystem.IsWindows()) return true;   // nur zum Ausprobieren der Oberfläche unter Windows
        string? reply =
            Shell.Output("dbus-send", "--session", "--print-reply", "--dest=org.freedesktop.DBus", "/org/freedesktop/DBus",
                "org.freedesktop.DBus.NameHasOwner", "string:org.kde.StatusNotifierWatcher")
            ?? Shell.Output("gdbus", "call", "--session", "--dest", "org.freedesktop.DBus", "--object-path", "/org/freedesktop/DBus",
                "--method", "org.freedesktop.DBus.NameHasOwner", "org.kde.StatusNotifierWatcher");
        return reply != null && reply.Contains("true", StringComparison.Ordinal);
    }
}

/// <summary>Kleine Hilfen für Programme des Systems: Ausgabe holen, Adressen und Ordner öffnen, Benachrichtigungen.</summary>
internal static class Shell
{
    /// <summary>Programm starten und die Ausgabe holen; null, wenn es fehlt, scheitert oder länger als 3 s braucht.</summary>
    public static string? Output(string file, params string[] args)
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

    /// <summary>Programm im Hintergrund starten (ohne zu warten). false = startet nicht.</summary>
    public static bool Start(string file, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = Paths.Root };
            foreach (string a in args) info.ArgumentList.Add(a);
            using Process? p = Process.Start(info);
            return p != null;
        }
        catch { return false; }
    }

    /// <summary>Adresse oder Ordner mit dem Standardprogramm öffnen (xdg-open).</summary>
    public static bool Open(string target) => Start("xdg-open", target);

    private static string? notifySend;
    private static bool notifyChecked;

    /// <summary>
    /// Benachrichtigung des Desktops über notify-send (Paket libnotify-bin). false = nicht möglich.
    /// </summary>
    public static bool Notify(string title, string text, HintKind kind)
    {
        if (!notifyChecked) { notifySend = Setup.FindInPath("notify-send"); notifyChecked = true; }
        if (notifySend == null) return false;
        string urgency = kind == HintKind.Error ? "critical" : "normal";
        string icon = kind switch { HintKind.Error => "dialog-error", HintKind.Warning => "dialog-warning", _ => "local-ai-manager" };
        return Start(notifySend, "--app-name=Local AI Manager", "-u", urgency, "-i", icon, "-t", "4000", title, text);
    }
}

/// <summary>
/// Nur eine Instanz: Die erste lauscht auf einem Unix-Socket im Laufzeitordner des Benutzers ($XDG_RUNTIME_DIR);
/// ein zweiter Start meldet sich dort und beendet sich, die erste zeigt ihr Statusfenster.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private Socket? listener;

    private static string SocketPath =>
        Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } dir ? dir : Path.GetTempPath(),
            $"local-ai-manager-{Environment.UserName}.sock");

    /// <summary>true: eine Instanz läuft schon und wurde benachrichtigt.</summary>
    public static bool NotifyRunning()
    {
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(SocketPath));
            s.Send("show"u8);
            return true;
        }
        catch { return false; }
    }

    /// <summary>true: eine Instanz lauscht noch (Nachricht „ping“ wird ignoriert, das Fenster bleibt zu).</summary>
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

    /// <summary>Auf weitere Starts lauschen; <paramref name="onShow"/> läuft in einem Fremd-Thread.</summary>
    public void Listen(Action onShow)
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
                    var buffer = new byte[16];
                    int read = await client.ReceiveAsync(buffer, SocketFlags.None);
                    if (System.Text.Encoding.ASCII.GetString(buffer, 0, read) != "ping") onShow();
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
