using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace Local_AI_Translate;

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>
    /// --tray: nur das Tray-Symbol, kein Fenster (Autostart). --restart: Neustart nach dem Sprachwechsel.
    /// --translate Datei: die PDF im Hintergrund übersetzen (Explorer-Kontextmenü); läuft das Programm schon, bekommt die
    /// laufende Instanz die Datei über eine benannte Pipe.
    /// </summary>
    [STAThread]
    private static void Main(string[] args)
    {
        // Nur eine Instanz: ein zweiter Start (z. B. Knopf „Translate“ im Manager) holt das Fenster nach vorn
        const string name = @"Local\Local_AI_Translate";
        string? file = TranslateArgument(args);
        using var mutex = new Mutex(true, name, out bool first);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-Show");
        // --restart (nach dem Sprachwechsel): warten, bis die alte Instanz beendet ist
        if (!first && args.Contains("--restart", StringComparer.OrdinalIgnoreCase))
        {
            try { first = mutex.WaitOne(15000); }
            catch (AbandonedMutexException) { first = true; }
        }
        if (!first)
        {
            if (file != null) { SendFile(file); return; }
            AllowSetForegroundWindow(-1);   // ASFW_ANY: die laufende Instanz darf sich nach vorn holen
            showSignal.Set();
            return;
        }

        Settings.KeyProtector = new DpapiKeyProtector();
        AppLog.Start();
        // Fehler im Fenster-Thread: protokollieren und melden (ersetzt den Standard-Dialog von WinForms, das Programm läuft weiter)
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            AppLog.Crash("Fehler im Fenster", e.Exception);
            MessageBox.Show(e.Exception.Message + "\n\n" + Lang.T("crash.details") + "\n" + AppLog.FilePath, AppInfo.Title,
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        ApplicationConfiguration.Initialize();
        using var app = new TrayApp(trayOnly: file != null || args.Contains("--tray", StringComparer.OrdinalIgnoreCase));
        RegisteredWaitHandle wait = ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => app.ShowFromOutside(), null, Timeout.Infinite, false);
        using var stop = new CancellationTokenSource();
        _ = Task.Run(() => ReceiveFilesAsync(app, stop.Token));
        if (file != null) app.TranslateInBackground(file);
        Application.Run(app);
        stop.Cancel();
        wait.Unregister(null);
        GC.KeepAlive(mutex);
    }

    /// <summary>Pipe je Benutzersitzung (andere Sitzungen haben ihre eigene Instanz).</summary>
    private static string PipeName => $"Local_AI_Translate-Files-{System.Diagnostics.Process.GetCurrentProcess().SessionId}";

    private static string? TranslateArgument(string[] args)
    {
        int i = Array.FindIndex(args, a => a.Equals("--translate", StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? Path.GetFullPath(args[i + 1]) : null;
    }

    /// <summary>Datei an die laufende Instanz geben (die öffnet gerade evtl. selbst noch: bis 10 s warten).</summary>
    private static void SendFile(string file)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(10000);
            using var writer = new StreamWriter(client);
            writer.WriteLine(file);
        }
        catch { }
    }

    /// <summary>Dateien von weiteren Programmstarts annehmen (eine Zeile = ein Pfad).</summary>
    private static async Task ReceiveFilesAsync(TrayApp app, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(server);
                while (await reader.ReadLineAsync(ct) is string line)
                    if (File.Exists(line)) app.TranslateInBackground(line);
            }
            catch (OperationCanceledException) { return; }
            catch { await Task.Delay(500, CancellationToken.None); }
        }
    }
}
