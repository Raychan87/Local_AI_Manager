using Avalonia;

namespace Local_AI_Chat;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // ssh fragt die Passphrase eines Git-Schlüssels ab (SSH_ASKPASS): ausgeben und sofort beenden, ohne Fenster
        if (SshPassphrase.TryAnswerAskpass()) return Environment.ExitCode;

        // Alles in ~/.config/Local_AI/Chat (Einstellungen, Verläufe, Bilder, Oberfläche, Browser-Cache) – Standardwerte aus Settings

        // --data <Ordner>: eigener Ordner für alles (Verläufe, Einstellungen, Oberfläche) – z. B. für Tests oder Bildschirmfotos
        int i = Array.IndexOf(args, "--data");
        bool customData = i >= 0 && i + 1 < args.Length;
        if (customData)
        {
            Settings.Folder = Path.GetFullPath(args[i + 1]);
            Settings.DataFolder = Settings.Folder;
            Settings.LocalFolder = Path.Combine(Settings.Folder, "_local");
        }
        Settings.KeyProtector = new FileKeyProtector();

        // Nur eine Instanz je Datenordner: ein zweiter Start holt das offene Fenster nach vorn
        // (fester Hash des Ordners – string.GetHashCode ist je Prozess verschieden)
        string name = "local-ai-chat-" + Environment.UserName + (customData
            ? "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Settings.Folder)))[..12].ToLowerInvariant()
            : "");
        using var instance = new SingleInstance(name);
        if (instance.NotifyRunning()) return 0;
        instance.Listen(() => (Application.Current as App)?.ShowFromOutside());
        AppLog.Start();   // Startzeile und Fänger für Abstürze
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Auch vom Avalonia-Designer benutzt.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
