using Microsoft.Win32;

namespace Local_AI_Translate;

/// <summary>Autostart über HKCU\...\Run (keine Adminrechte nötig); startet nur im Tray (--tray).</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "Local_AI_Translate";

    private static string Command => $"\"{Environment.ProcessPath}\" --tray";

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using RegistryKey? k = Registry.CurrentUser.OpenSubKey(RunKey);
                return k?.GetValue(Name) is string;
            }
            catch { return false; }
        }
    }

    public static void Set(bool on)
    {
        using RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey, true);
        if (on) k.SetValue(Name, Command, RegistryValueKind.String);
        else k.DeleteValue(Name, false);
    }

    /// <summary>Programm verschoben/kopiert: vorhandenen Eintrag auf den aktuellen Pfad setzen.</summary>
    public static void UpdatePath()
    {
        try
        {
            using RegistryKey? k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k?.GetValue(Name) is string old && !string.Equals(old, Command, StringComparison.OrdinalIgnoreCase))
                k.SetValue(Name, Command, RegistryValueKind.String);
        }
        catch { }
    }
}
