using Avalonia;

namespace Local_AI_Manager;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // --restart (nach dem Sprachwechsel): warten, bis die alte Instanz beendet ist (höchstens 60 s)
        if (args.Contains("--restart", StringComparer.OrdinalIgnoreCase))
            for (int i = 0; i < 600 && SingleInstance.IsRunning(); i++) Thread.Sleep(100);
        // Nur eine Instanz: ein zweiter Start (z. B. aus dem Startmenü) zeigt das Statusfenster der laufenden
        if (SingleInstance.NotifyRunning()) return 0;

        using var instance = new SingleInstance();
        instance.Listen(() => (Application.Current as App)?.ShowFromOutside());
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Auch vom Avalonia-Designer benutzt.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
