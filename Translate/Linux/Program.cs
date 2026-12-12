using Avalonia;

namespace Local_AI_Translate;

internal static class Program
{
    /// <summary>Beim Start übergebene PDFs (--translate), die die App im Hintergrund übersetzt.</summary>
    internal static IReadOnlyList<string> StartFiles { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// --tray: nur das Tray-Symbol, kein Fenster (Autostart). --restart: Neustart nach dem Sprachwechsel.
    /// --translate Datei …: die PDFs im Hintergrund übersetzen (Dateimanager → „Öffnen mit“ → „Mit Local AI übersetzen“);
    /// läuft das Programm schon, bekommt die laufende Instanz die Dateien.
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        StartFiles = TranslateArguments(args);
        // --restart (nach dem Sprachwechsel): warten, bis die alte Instanz beendet ist (höchstens 15 s)
        if (args.Contains("--restart", StringComparer.OrdinalIgnoreCase))
            for (int i = 0; i < 150 && SingleInstance.IsRunning(); i++) Thread.Sleep(100);
        // Nur eine Instanz: ein zweiter Start (z. B. aus dem Startmenü) holt das Fenster der laufenden nach vorn
        if (SingleInstance.NotifyRunning(StartFiles)) return 0;

        Settings.KeyProtector = new FileKeyProtector();
        using var instance = new SingleInstance();
        instance.Listen(() => (Application.Current as App)?.ShowFromOutside(),
            files => (Application.Current as App)?.TranslateInBackground(files));
        AppLog.Start();   // Startzeile und Fänger für Abstürze
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Alle Dateien nach „--translate“ (bis zur nächsten Option), als volle Pfade.</summary>
    private static IReadOnlyList<string> TranslateArguments(string[] args)
    {
        int i = Array.FindIndex(args, a => a.Equals("--translate", StringComparison.OrdinalIgnoreCase));
        if (i < 0) return Array.Empty<string>();
        return args.Skip(i + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal))
            .Select(a => a.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(a).LocalPath : a)
            .Select(Path.GetFullPath).ToList();
    }

    /// <summary>Auch vom Avalonia-Designer benutzt.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
