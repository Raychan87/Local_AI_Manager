using System.Runtime.InteropServices;

namespace Local_AI_Chat;

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [STAThread]
    private static void Main(string[] args)
    {
        // ssh fragt die Passphrase eines Git-Schlüssels ab (SSH_ASKPASS): ausgeben und sofort beenden, ohne Fenster
        if (SshPassphrase.TryAnswerAskpass()) return;

        // --data <Ordner>: eigener Datenordner (Verläufe, Einstellungen, Oberfläche) – z. B. für Tests oder Bildschirmfotos
        int i = Array.IndexOf(args, "--data");
        bool customData = i >= 0 && i + 1 < args.Length;
        if (customData)
        {
            Settings.Folder = Path.GetFullPath(args[i + 1]);
            Settings.LocalFolder = Path.Combine(Settings.Folder, "_local");
        }
        Settings.DataFolder = Settings.Folder;   // unter Windows liegen Einstellungen und Daten zusammen
        Settings.KeyProtector = new DpapiKeyProtector();

        // Nur eine Instanz je Datenordner: ein zweiter Start holt das offene Fenster nach vorn
        // (fester Hash des Ordners – string.GetHashCode ist in .NET bei jedem Programmstart anders)
        string name = @"Local\Local_AI_Chat" + (customData
            ? "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(Settings.Folder.ToLowerInvariant())))[..12].ToLowerInvariant()
            : "");
        using var mutex = new Mutex(true, name, out bool first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-Show");
        if (!first)
        {
            AllowSetForegroundWindow(-1);   // ASFW_ANY: die laufende Instanz darf sich nach vorn holen
            show.Set();
            return;
        }

        AppLog.Start();
        // Fehler im Fenster-Thread: protokollieren und melden (ersetzt den Standard-Dialog von WinForms, das Programm läuft weiter)
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            AppLog.Crash("Fehler im Fenster", e.Exception);
            MessageBox.Show(e.Exception.Message + "\n\nDetails stehen im Protokoll:\n" + AppLog.FilePath, AppInfo.Title,
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        ApplicationConfiguration.Initialize();
        var window = new MainWindow();
        RegisteredWaitHandle wait = ThreadPool.RegisterWaitForSingleObject(show, (_, _) =>
        {
            if (window.IsDisposed || !window.IsHandleCreated) return;
            window.BeginInvoke(() =>
            {
                if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
                window.Show();
                window.Activate();
                SetForegroundWindow(window.Handle);
            });
        }, null, Timeout.Infinite, false);
        Application.Run(window);
        wait.Unregister(null);
        GC.KeepAlive(mutex);
    }
}
