namespace Local_KI_Manager;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Nur eine Instanz. Ein zweiter Start öffnet das Statusfenster der ersten.
        using var mutex = new Mutex(true, @"Local\Local_KI_Manager", out bool firstInstance);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Local_KI_Manager-Zeigen");
        if (!firstInstance)
        {
            show.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        // Erste Einrichtung: Ordner, config.yaml aus der Vorlage, API-Key (vor dem Tray, der den Key liest)
        Setup.CreateFolders();
        Setup.RefreshPath();
        Templates.Restore();   // Vorlagen und Startskripte sind eingebaut: auch wenn nur die exe im Ordner liegt
        Setup.CreateConfig();
        try { ConfigFile.AdjustPrefixes(); } catch { }   // „[Strata] …“, „[llama.cpp] …“, „[exllamav3] …“ vor den Namen
        string? newKey = Setup.EnsureKey();
        Application.Run(new TrayApp(show, newKey));
        GC.KeepAlive(mutex);
    }
}
