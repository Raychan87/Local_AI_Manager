namespace Local_AI_Manager;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Nur eine Instanz. Ein zweiter Start öffnet das Statusfenster der ersten.
        using var mutex = new Mutex(true, @"Local\Local_AI_Manager", out bool firstInstance);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Local_AI_Manager-Zeigen");
        // --restart (nach dem Sprachwechsel): warten, bis die alte Instanz beendet ist
        if (!firstInstance && args.Contains("--restart", StringComparer.OrdinalIgnoreCase))
        {
            try { firstInstance = mutex.WaitOne(60000); }
            catch (AbandonedMutexException) { firstInstance = true; }
        }
        if (!firstInstance)
        {
            show.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        // Erste Einrichtung: Ordner, config.yaml aus der Vorlage, API-Key (vor dem Tray, der den Key liest)
        Setup.CreateFolders();
        // Programmordner für Chat und Translate (Protokolle nach Data\Logs), auch wenn sie woanders liegen; wie dataFolder unter Linux
        try { UserSettings.SetString("dataFolder", Paths.Root); } catch { }
        Setup.RefreshPath();
        Templates.Restore();   // Vorlagen und Startskripte sind eingebaut: auch wenn nur die exe im Ordner liegt
        Setup.CreateConfig();
        try { ConfigFile.AdjustPrefixes(); } catch { }   // „[Strata] …“, „[llama.cpp] …“, „[exllamav3] …“ vor den Namen
        string? newKey = Setup.EnsureKey();
        Application.Run(new TrayApp(show, newKey));
        GC.KeepAlive(mutex);
    }
}
