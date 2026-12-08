using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Local_AI_Manager;

/// <summary>
/// Unterschiede zwischen Windows und Linux an einer Stelle: Programmnamen (.exe), Befehle über die Shell
/// (cmd.exe bzw. /bin/sh), sichtbares Konsolen- bzw. Terminalfenster und das Beenden von Prozessen.
/// </summary>
internal static class Platform
{
    /// <summary>Dateiname eines Programms: unter Windows mit ".exe".</summary>
    public static string Exe(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    /// <summary>Startdaten für einen Befehl über die Shell (unsichtbar, ohne Fenster).</summary>
    public static ProcessStartInfo Shell(string command)
    {
        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows())
            psi = new ProcessStartInfo("cmd.exe", "/c " + command);
        else
        {
            psi = new ProcessStartInfo("/bin/sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        return psi;
    }

    /// <summary>Befehl über die Shell ausführen und höchstens waitMs warten (Fehler werden ignoriert).</summary>
    public static void RunShell(string command, int waitMs)
    {
        try
        {
            ProcessStartInfo psi = Shell(command);
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            using Process? p = Process.Start(psi);
            p?.WaitForExit(waitMs);
        }
        catch { }
    }

    /// <summary>Was Strata gerade ausführt, beenden (GPU frei).</summary>
    public static void StopStrata(int waitMs) => RunShell("strata launch --stop", waitMs);

    /// <summary>
    /// Befehl sichtbar ausführen und auf das Ende warten. Windows: Konsolenfenster mit Titel.
    /// Linux: Terminalfenster des Desktops; gibt es keins, läuft der Befehl unsichtbar und schreibt nach logFile.
    /// Gibt den Exitcode zurück.
    /// </summary>
    public static async Task<int> TerminalAsync(string command, string title, string folder, string logFile)
    {
        if (OperatingSystem.IsWindows())
        {
            using Process p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c title {title} && {command}")
            {
                UseShellExecute = true,
                WorkingDirectory = folder,
                WindowStyle = ProcessWindowStyle.Normal,
            }) ?? throw new Exception("Konsolenfenster startet nicht");
            await p.WaitForExitAsync();
            return p.ExitCode;
        }

        // Linux: Viele Terminals (z. B. gnome-terminal) kehren sofort zurück. Darum schreibt das Skript am Ende
        // seinen Exitcode in eine Datei, auf die hier gewartet wird. Der Befehl läuft in einer Subshell, damit
        // "set -e" darin nur ihn abbricht und der Exitcode trotzdem geschrieben wird.
        string work = Path.Combine(Paths.Root, "Tools", "_installation");
        Directory.CreateDirectory(work);
        string id = Guid.NewGuid().ToString("N")[..8];
        string script = Path.Combine(work, $"run-{id}.sh");
        string done = Path.Combine(work, $"run-{id}.exit");
        string? terminal = FindTerminal();
        // Wird das Fenster vorzeitig geschlossen, meldet der trap das als Abbruch (Code 130).
        string run = $"trap 'echo 130 > {Quote(done)}; exit 130' HUP INT TERM\ncd {Quote(folder)}\n(\n{command}\n)\ncode=$?\necho $code > {Quote(done)}\n";
        string body = terminal != null
            ? $"#!/bin/sh\nprintf '\\033]0;%s\\007' {Quote(title)}\n{run}echo\necho \"Fertig (Code $code). Enter schließt das Fenster.\"\nread dummy\n"
            : $"#!/bin/sh\n{run}";
        await File.WriteAllTextAsync(script, body, new UTF8Encoding(false));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            if (terminal != null)
            {
                var psi = new ProcessStartInfo(terminal) { UseShellExecute = false, WorkingDirectory = folder };
                psi.ArgumentList.Add("-e");
                psi.ArgumentList.Add(script);
                using Process? t = Process.Start(psi);
            }
            else
            {
                var psi = new ProcessStartInfo("/bin/sh")
                {
                    UseShellExecute = false, WorkingDirectory = folder,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                };
                psi.ArgumentList.Add(script);
                using var log = new StreamWriter(logFile, false, new UTF8Encoding(false)) { AutoFlush = true };
                using var p = new Process { StartInfo = psi };
                object gate = new();
                DataReceivedEventHandler write = (_, e) => { if (e.Data != null) lock (gate) log.WriteLine(e.Data); };
                p.OutputDataReceived += write;
                p.ErrorDataReceived += write;
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                await p.WaitForExitAsync();
            }
            while (!File.Exists(done)) await Task.Delay(1000);
            await Task.Delay(200);
            return int.TryParse((await File.ReadAllTextAsync(done)).Trim(), out int code) ? code : -1;
        }
        finally
        {
            try { File.Delete(script); } catch { }
            try { File.Delete(done); } catch { }
        }
    }

    /// <summary>Terminalprogramm des Desktops (Debian/Ubuntu: x-terminal-emulator), sonst null.</summary>
    private static string? FindTerminal()
    {
        foreach (string name in new[] { "x-terminal-emulator", "gnome-terminal", "konsole", "xfce4-terminal", "mate-terminal", "xterm" })
            if (Setup.FindInPath(name) is string p) return p;
        return null;
    }

    /// <summary>Text für /bin/sh in einfache Anführungszeichen setzen.</summary>
    public static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SendSignal(int pid, int signal);

    /// <summary>
    /// Prozess beenden. Windows: sofort (wie bisher). Linux: erst höflich (SIGTERM), damit llama-swap seine Modelle
    /// selbst beendet; reagiert er nicht innerhalb von waitMs, hart samt Kindprozessen.
    /// </summary>
    public static void Terminate(Process p, int waitMs = 5000)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // samt Kindprozessen (llama-server, cmd/PowerShell der Modelle) – sonst bleiben sie als Konsolen stehen
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
                return;
            }
            if (p.HasExited) return;
            SendSignal(p.Id, 15);   // SIGTERM
            if (!p.WaitForExit(waitMs)) p.Kill(true);
        }
        catch { }
    }
}
