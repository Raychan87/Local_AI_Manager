using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace Local_AI_Manager;

/// <summary>
/// Autostart. Windows: über HKCU\...\Run (keine Adminrechte nötig).
/// Linux: Datei ~/.config/autostart/local-ai-manager.desktop (gilt für GNOME, KDE, XFCE, Cinnamon usw.).
/// </summary>
internal static class Autostart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "Local_AI_Manager";

    private static string Command => $"\"{Paths.ExePath}\"";

    public static bool Active
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return LinuxActive;
            try
            {
                using RegistryKey? k = Registry.CurrentUser.OpenSubKey(Key);
                return string.Equals(k?.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }

    /// <summary>Ordner umgezogen oder kopiert: Autostart-Eintrag und Desktop-Verknüpfung auf die aktuelle exe setzen.</summary>
    [SupportedOSPlatform("windows")]
    public static void Relocate()
    {
        try
        {
            using RegistryKey? k = Registry.CurrentUser.OpenSubKey(Key, true);
            if (k?.GetValue(Name) is string oldCommand && !string.Equals(oldCommand, Command, StringComparison.OrdinalIgnoreCase))
                k.SetValue(Name, Command, RegistryValueKind.String);
        }
        catch { }
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (File.Exists(Path.Combine(desktop, "Local AI Manager.lnk"))) DesktopShortcut();
        }
        catch { }
    }

    public static void Set(bool on)
    {
        if (!OperatingSystem.IsWindows()) { LinuxSet(on); return; }
        using RegistryKey k = Registry.CurrentUser.CreateSubKey(Key, true);
        if (on) k.SetValue(Name, Command, RegistryValueKind.String);
        else k.DeleteValue(Name, false);
    }

    /// <summary>Verknüpfung "Local AI Manager.lnk" auf dem Desktop.</summary>
    [SupportedOSPlatform("windows")]
    public static void DesktopShortcut()
    {
        string target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Local AI Manager.lnk");
        Type t = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException(Lang.T("settings.wscriptShellMissing"));
        dynamic shell = Activator.CreateInstance(t) ?? throw new InvalidOperationException(Lang.T("settings.wscriptShellMissing"));
        dynamic lnk = shell.CreateShortcut(target);
        lnk.TargetPath = Paths.ExePath;
        lnk.WorkingDirectory = Paths.Root;
        lnk.IconLocation = Paths.ExePath + ",0";
        lnk.Description = Lang.T("settings.localAiManagerIn");
        lnk.Save();
    }

    // ------------------------------------------------------------------ Linux

    private static string LinuxFile => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is string x && x.Length > 0
            ? x : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "autostart", "local-ai-manager.desktop");

    /// <summary>Befehl zum Starten: der Befehl aus dem Paket, sonst dieses Programm.</summary>
    private static string LinuxCommand => File.Exists("/usr/bin/local-ai-manager") ? "/usr/bin/local-ai-manager" : Paths.ExePath;

    private static bool LinuxActive
    {
        get
        {
            try
            {
                return File.Exists(LinuxFile)
                       && !File.ReadLines(LinuxFile).Any(l => l.Trim().Equals("Hidden=true", StringComparison.OrdinalIgnoreCase));
            }
            catch { return false; }
        }
    }

    private static void LinuxSet(bool on)
    {
        if (!on)
        {
            if (File.Exists(LinuxFile)) File.Delete(LinuxFile);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(LinuxFile)!);
        string exec = LinuxCommand.Contains(' ') ? $"\"{LinuxCommand}\"" : LinuxCommand;
        File.WriteAllText(LinuxFile,
            "[Desktop Entry]\n" +
            "Type=Application\n" +
            "Name=Local AI Manager\n" +
            Lang.T("settings.commentLocalAiIn") +
            $"Exec={exec}\n" +
            "Icon=local-ai-manager\n" +
            "Terminal=false\n" +
            "X-GNOME-Autostart-enabled=true\n", new UTF8Encoding(false));
    }
}
