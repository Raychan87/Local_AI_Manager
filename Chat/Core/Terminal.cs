using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Local_AI_Chat;

/// <summary>Eine echte Konsole mit Shell darin: Eingabe als Text, Ausgabe als Text mit Steuerzeichen (für xterm.js).</summary>
internal interface IPseudoTerminal : IDisposable
{
    void Write(string text);
    void Resize(int cols, int rows);
    /// <summary>Endet mit dem Beendigungscode der Shell.</summary>
    Task<int> Exited { get; }
}

/// <summary>Eine Shell zur Auswahl im Terminal: Kennung, Anzeigename, Programm und Argumente.</summary>
internal sealed record ShellChoice(string Id, string Name, string File, string[] Args);

/// <summary>
/// Terminals unten im Chat: Shells in einer echten Konsole (Windows: ConPTY, Linux: PTY) – wie in VS Code mit Farben,
/// Tab-Vervollständigung und interaktiven Programmen. Dazu der Reiter „KI“, in dem die Befehle der KI (run_command) live
/// mitlaufen (<see cref="ICommandMirror"/>). Nachrichten an die Oberfläche: term… (siehe app.js).
/// </summary>
internal sealed class TerminalManager : ICommandMirror, IDisposable
{
    private readonly Action<JsonObject> post;
    private readonly Dictionary<string, Session> sessions = new();
    private int aiRuns;

    private sealed class Session
    {
        public IPseudoTerminal Pty = null!;
        public readonly StringBuilder Pending = new();
        public bool Scheduled;
    }

    public TerminalManager(Action<JsonObject> post) => this.post = post;

    /// <summary>Shells dieses Rechners: Windows PowerShell (ggf. PowerShell 7), cmd, Git Bash; Linux die Login-Shell und bash.</summary>
    public static List<ShellChoice> Shells()
    {
        var list = new List<ShellChoice>();
        if (OperatingSystem.IsWindows())
        {
            list.Add(new("powershell", "PowerShell", "powershell.exe", new[] { "-NoLogo" }));
            if (FindOnPath("pwsh.exe") is string pwsh) list.Add(new("pwsh", "PowerShell 7", pwsh, new[] { "-NoLogo" }));
            list.Add(new("cmd", "cmd", "cmd.exe", Array.Empty<string>()));
            if (GitBash() is string bash) list.Add(new("gitbash", "Git Bash", bash, new[] { "--login", "-i" }));
        }
        else
        {
            string login = Environment.GetEnvironmentVariable("SHELL") ?? "";
            if (login.Length > 0 && File.Exists(login)) list.Add(new("login", Path.GetFileName(login), login, Array.Empty<string>()));
            foreach (string s in new[] { "/bin/bash", "/usr/bin/zsh", "/usr/bin/fish", "/bin/sh" })
                if (File.Exists(s) && !list.Any(x => x.File == s)) list.Add(new(Path.GetFileName(s), Path.GetFileName(s), s, Array.Empty<string>()));
        }
        return list;
    }

    private static string? FindOnPath(string file)
    {
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try { string full = Path.Combine(dir.Trim(), file); if (dir.Trim().Length > 0 && File.Exists(full)) return full; } catch { }
        }
        return null;
    }

    /// <summary>bash.exe von Git für Windows: üblicher Ort, sonst neben git.exe auf dem PATH (…\Git\cmd\git.exe → …\Git\bin\bash.exe).</summary>
    private static string? GitBash()
    {
        foreach (string root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                                         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs") })
        {
            string bash = Path.Combine(root, "Git", "bin", "bash.exe");
            if (root.Length > 0 && File.Exists(bash)) return bash;
        }
        if (FindOnPath("git.exe") is string git && Path.GetDirectoryName(Path.GetDirectoryName(git)) is string gitRoot)
        {
            string bash = Path.Combine(gitRoot, "bin", "bash.exe");
            if (File.Exists(bash)) return bash;
        }
        return null;
    }

    public JsonObject ShellsMessage()
    {
        var shells = new JsonArray();
        foreach (ShellChoice s in Shells()) shells.Add(new JsonObject { ["id"] = s.Id, ["name"] = s.Name });
        return new JsonObject { ["type"] = "termShells", ["shells"] = shells };
    }

    /// <summary>Neues Terminal mit der Shell <paramref name="shellId"/> im Ordner <paramref name="folder"/>.</summary>
    public void Open(string id, string shellId, string folder, int cols, int rows)
    {
        if (sessions.ContainsKey(id)) return;
        List<ShellChoice> shells = Shells();
        ShellChoice? shell = shells.FirstOrDefault(s => s.Id == shellId) ?? shells.FirstOrDefault();
        if (shell == null) { Fail(id, Lang.T("terminal.noShell")); return; }
        if (!Directory.Exists(folder)) folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        cols = Math.Clamp(cols, 20, 500); rows = Math.Clamp(rows, 5, 200);
        var session = new Session();
        Action<string?> output = text => { if (text != null) Queue(id, session, text); };
        IPseudoTerminal pty;
        try
        {
            pty = OperatingSystem.IsWindows() ? new WindowsPseudoTerminal(shell, folder, cols, rows, output)
                                              : new LinuxPseudoTerminal(shell, folder, cols, rows, output);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            Fail(id, Lang.T("terminal.startFailed", shell.Name, ex.Message));
            return;
        }
        session.Pty = pty;
        lock (sessions) sessions[id] = session;
        _ = pty.Exited.ContinueWith(t =>
        {
            Flush(id, session);
            lock (sessions) sessions.Remove(id);
            pty.Dispose();
            post(new JsonObject { ["type"] = "termExit", ["id"] = id, ["code"] = t.IsCompletedSuccessfully ? t.Result : -1 });
        });
        post(new JsonObject { ["type"] = "termOpened", ["id"] = id, ["shell"] = shell.Name, ["folder"] = folder });
    }

    private void Fail(string id, string text) => post(new JsonObject { ["type"] = "termExit", ["id"] = id, ["code"] = -1, ["error"] = text });

    /// <summary>Ausgabe sammeln und höchstens alle 15 ms als eine Nachricht schicken (sonst je Zeichen ein Wechsel in den UI-Thread).</summary>
    private void Queue(string id, Session s, string text)
    {
        lock (s.Pending)
        {
            s.Pending.Append(text);
            if (s.Scheduled) return;
            s.Scheduled = true;
        }
        _ = Task.Delay(15).ContinueWith(_ => Flush(id, s));
    }

    private void Flush(string id, Session s)
    {
        string text;
        lock (s.Pending) { text = s.Pending.ToString(); s.Pending.Clear(); s.Scheduled = false; }
        if (text.Length > 0) post(new JsonObject { ["type"] = "termOutput", ["id"] = id, ["data"] = text });
    }

    private Session? Get(string id) { lock (sessions) return sessions.GetValueOrDefault(id); }

    public void Input(string id, string data) { try { Get(id)?.Pty.Write(data); } catch (Exception ex) { AppLog.Error(ex); } }

    public void Resize(string id, int cols, int rows) { try { Get(id)?.Pty.Resize(Math.Clamp(cols, 20, 500), Math.Clamp(rows, 2, 200)); } catch { } }

    public void Close(string id)
    {
        Session? s;
        lock (sessions) { s = sessions.GetValueOrDefault(id); sessions.Remove(id); }
        s?.Pty.Dispose();
    }

    /// <summary>Alle Terminals beenden (Fenster zu, Oberfläche neu geladen).</summary>
    public void CloseAll()
    {
        List<Session> all;
        lock (sessions) { all = sessions.Values.ToList(); sessions.Clear(); }
        foreach (Session s in all) s.Pty.Dispose();
    }

    public void Dispose() => CloseAll();

    // ------------------------------------------------------------------ Befehle der KI (Reiter „KI“)

    public string Start(string command, string shell, string folder)
    {
        string id = "ai" + Interlocked.Increment(ref aiRuns);
        post(new JsonObject { ["type"] = "termAi", ["event"] = "start", ["run"] = id, ["command"] = command, ["shell"] = shell, ["folder"] = folder });
        return id;
    }

    public void Output(string run, string line) => post(new JsonObject { ["type"] = "termAi", ["event"] = "output", ["run"] = run, ["text"] = line });

    public void End(string run, string result) => post(new JsonObject { ["type"] = "termAi", ["event"] = "end", ["run"] = run, ["text"] = result });
}

/// <summary>Befehle der KI sichtbar mitlaufen lassen: Beginn, jede Ausgabezeile, Ergebnis.</summary>
internal interface ICommandMirror
{
    string Start(string command, string shell, string folder);
    void Output(string run, string line);
    void End(string run, string result);
}

/// <summary>Liest die Ausgabe einer Konsole in einem eigenen Thread und macht UTF-8 zu Text (Zeichen über Blockgrenzen bleiben ganz).</summary>
internal abstract class PseudoTerminalBase : IPseudoTerminal
{
    public abstract Task<int> Exited { get; }
    public abstract void Write(string text);
    public abstract void Resize(int cols, int rows);
    public abstract void Dispose();

    /// <summary>read: Bytes lesen, 0 = Ende; output bekommt den Text, am Ende null.</summary>
    protected static void StartReader(Func<byte[], int> read, Action<string?> output)
    {
        var thread = new Thread(() =>
        {
            Decoder decoder = new UTF8Encoding(false).GetDecoder();
            var buffer = new byte[16384];
            var chars = new char[16384 + 8];
            try
            {
                while (true)
                {
                    int n = read(buffer);
                    if (n <= 0) break;
                    int c = decoder.GetChars(buffer, 0, n, chars, 0, flush: false);
                    if (c > 0) output(new string(chars, 0, c));
                }
            }
            catch { }
            output(null);
        }) { IsBackground = true, Name = "Terminal" };
        thread.Start();
    }
}

/// <summary>Windows: Pseudo-Konsole (ConPTY, ab Windows 10 1809) mit der Shell darin.</summary>
internal sealed class WindowsPseudoTerminal : PseudoTerminalBase
{
    private IntPtr console;
    private readonly SafeFileHandle input;     // wir schreiben → Konsole liest
    private readonly FileStream inputStream;
    private readonly SafeFileHandle process;
    private readonly Task<int> exited;
    private int disposed;

    public override Task<int> Exited => exited;

    public WindowsPseudoTerminal(ShellChoice shell, string folder, int cols, int rows, Action<string?> output)
    {
        if (!CreatePipe(out SafeFileHandle consoleIn, out input, IntPtr.Zero, 0) ||
            !CreatePipe(out SafeFileHandle outputRead, out SafeFileHandle consoleOut, IntPtr.Zero, 0))
            throw new IOException("CreatePipe " + Marshal.GetLastWin32Error());
        int hr = CreatePseudoConsole(new Coord((short)cols, (short)rows), consoleIn, consoleOut, 0, out console);
        consoleIn.Dispose(); consoleOut.Dispose();   // gehören jetzt der Konsole
        if (hr != 0) throw new IOException("CreatePseudoConsole 0x" + hr.ToString("X8"));

        IntPtr size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        IntPtr attributes = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size) ||
                !UpdateProcThreadAttribute(attributes, 0, (IntPtr)PseudoConsoleAttribute, console, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new IOException("ProcThreadAttribute " + Marshal.GetLastWin32Error());
            var start = new StartupInfoEx { lpAttributeList = attributes };
            start.StartupInfo.cb = Marshal.SizeOf<StartupInfoEx>();
            // Leere Standard-Handles: sonst erbt die Shell die (umgeleiteten) Handles dieses Programms statt der Konsole
            start.StartupInfo.dwFlags = UseStdHandles;
            string commandLine = Quote(shell.File) + string.Concat(shell.Args.Select(a => " " + Quote(a)));
            if (!CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false, ExtendedStartupInfoPresent,
                                IntPtr.Zero, folder, ref start, out ProcessInformation info))
                throw new IOException(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message);
            CloseHandle(info.hThread);
            process = new SafeFileHandle(info.hProcess, true);
        }
        finally
        {
            DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
        }

        inputStream = new FileStream(input, FileAccess.Write, 1, false);
        var outputStream = new FileStream(outputRead, FileAccess.Read, 1, false);
        StartReader(b => outputStream.Read(b, 0, b.Length), output);
        exited = Task.Run(() =>
        {
            using var wait = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), false) };
            wait.WaitOne();
            int code = GetExitCodeProcess(process, out int c) ? c : -1;
            process.Dispose();
            return code;
        });
        // Shell beendet: Konsole schließen, damit das Lesen endet
        _ = exited.ContinueWith(_ => Dispose());
    }

    private static string Quote(string s) => s.Contains(' ') && !s.StartsWith('"') ? "\"" + s + "\"" : s;

    public override void Write(string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text);
        lock (inputStream) { inputStream.Write(data, 0, data.Length); inputStream.Flush(); }
    }

    public override void Resize(int cols, int rows)
    {
        if (Volatile.Read(ref disposed) == 0) ResizePseudoConsole(console, new Coord((short)cols, (short)rows));
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        // ClosePseudoConsole beendet die Shell samt Programmen in dieser Konsole; kann bis zum Leeren der Ausgabe warten
        IntPtr c = console;
        Task.Run(() => { ClosePseudoConsole(c); try { inputStream.Dispose(); } catch { } });
    }

    private const int PseudoConsoleAttribute = 0x00020016, UseStdHandles = 0x100;
    private const uint ExtendedStartupInfoPresent = 0x00080000;

    [StructLayout(LayoutKind.Sequential)] private readonly record struct Coord(short X, short Y);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb; public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)] private struct StartupInfoEx { public StartupInfo StartupInfo; public IntPtr lpAttributeList; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, int size);
    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr console);
    [DllImport("kernel32.dll")] private static extern int ResizePseudoConsole(IntPtr console, Coord size);
    [DllImport("kernel32.dll")] private static extern void ClosePseudoConsole(IntPtr console);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref StartupInfoEx startup, out ProcessInformation info);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(SafeFileHandle process, out int code);
}

/// <summary>
/// Linux: PTY (/dev/ptmx) mit posix_spawn – ohne fork im .NET-Prozess. Die Shell bekommt eine eigene Sitzung (setsid) und das
/// Terminal als steuerndes Terminal (Strg+C, Größe, Jobsteuerung).
/// </summary>
internal sealed class LinuxPseudoTerminal : PseudoTerminalBase
{
    private readonly int master;
    private readonly int pid;
    private readonly Task<int> exited;
    private int disposed;

    public override Task<int> Exited => exited;

    public LinuxPseudoTerminal(ShellChoice shell, string folder, int cols, int rows, Action<string?> output)
    {
        master = posix_openpt(ORdWr | ONoCtty | OCloExec);
        if (master < 0 || grantpt(master) != 0 || unlockpt(master) != 0) throw new IOException("posix_openpt " + Marshal.GetLastWin32Error());
        var name = new byte[256];
        if (ptsname_r(master, name, name.Length) != 0) throw new IOException("ptsname " + Marshal.GetLastWin32Error());
        string slave = Encoding.UTF8.GetString(name, 0, Array.IndexOf(name, (byte)0));
        Resize(cols, rows);

        // Platz für posix_spawn_file_actions_t (glibc 80 Byte) und posix_spawnattr_t (336 Byte), großzügig
        IntPtr actions = Marshal.AllocHGlobal(1024), attr = Marshal.AllocHGlobal(1024), mask = Marshal.AllocHGlobal(128), defaults = Marshal.AllocHGlobal(128);
        var strings = new List<IntPtr>();
        try
        {
            posix_spawn_file_actions_init(actions);
            posix_spawnattr_init(attr);
            // Neue Sitzung; danach macht das Öffnen des Slaves ihn zum steuernden Terminal
            posix_spawn_file_actions_addopen(actions, 0, slave, ORdWr, 0);
            posix_spawn_file_actions_adddup2(actions, 0, 1);
            posix_spawn_file_actions_adddup2(actions, 0, 2);
            posix_spawn_file_actions_addchdir_np(actions, folder);
            // Signale: keine gesperrt, alle auf Standard (.NET ignoriert z. B. SIGPIPE – das soll die Shell nicht erben)
            for (int i = 0; i < 128; i++) { Marshal.WriteByte(mask, i, 0); Marshal.WriteByte(defaults, i, 0); }
            Marshal.WriteInt64(defaults, 0x7FFFFFFFL & ~(1L << 8) & ~(1L << 18));   // 1–31 außer SIGKILL (9) und SIGSTOP (19)
            posix_spawnattr_setsigmask(attr, mask);
            posix_spawnattr_setsigdefault(attr, defaults);
            posix_spawnattr_setflags(attr, (short)(SpawnSetSid | SpawnSetSigMask | SpawnSetSigDef));

            IntPtr Str(string s) { IntPtr p = Marshal.StringToCoTaskMemUTF8(s); strings.Add(p); return p; }
            var argv = new List<IntPtr> { Str(Path.GetFileName(shell.File)) };
            argv.AddRange(shell.Args.Select(Str));
            argv.Add(IntPtr.Zero);
            var env = new List<IntPtr>();
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            {
                string key = e.Key.ToString() ?? "";
                if (key is "TERM" or "COLORTERM" || key.Length == 0) continue;
                env.Add(Str(key + "=" + e.Value));
            }
            env.Add(Str("TERM=xterm-256color"));
            env.Add(Str("COLORTERM=truecolor"));
            env.Add(IntPtr.Zero);
            int rc = posix_spawn(out pid, shell.File, actions, attr, argv.ToArray(), env.ToArray());
            if (rc != 0) throw new IOException(shell.File + ": errno " + rc);
        }
        finally
        {
            posix_spawn_file_actions_destroy(actions);
            posix_spawnattr_destroy(attr);
            foreach (IntPtr p in strings) Marshal.FreeCoTaskMem(p);
            Marshal.FreeHGlobal(actions); Marshal.FreeHGlobal(attr); Marshal.FreeHGlobal(mask); Marshal.FreeHGlobal(defaults);
        }

        // Lesen bis EIO (Shell beendet, Slave zu)
        StartReader(b => { nint n; do n = read(master, b, b.Length); while (n < 0 && Marshal.GetLastWin32Error() == EIntr); return (int)Math.Max(n, 0); }, output);
        exited = Task.Run(() =>
        {
            int status;
            while (waitpid(pid, out status, 0) < 0 && Marshal.GetLastWin32Error() == EIntr) { }
            return (status & 0x7f) == 0 ? (status >> 8) & 0xff : 128 + (status & 0x7f);
        });
        _ = exited.ContinueWith(_ => CloseMaster());
    }

    public override void Write(string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text);
        lock (this)
        {
            int done = 0;
            while (done < data.Length && Volatile.Read(ref disposed) == 0)
            {
                nint n = write(master, data[done..], data.Length - done);
                if (n < 0) { if (Marshal.GetLastWin32Error() == EIntr) continue; break; }
                done += (int)n;
            }
        }
    }

    public override void Resize(int cols, int rows)
    {
        var size = new WinSize { Rows = (ushort)rows, Cols = (ushort)cols };
        ioctl(master, TiocSWinSz, ref size);
    }

    /// <summary>Shell beenden (SIGHUP wie beim Schließen eines Terminalfensters); den Master schließt erst das Ende der Shell.</summary>
    public override void Dispose()
    {
        if (exited.IsCompleted) CloseMaster(); else kill(pid, 1);
    }

    private void CloseMaster()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) close(master);
    }

    private const int ORdWr = 2, ONoCtty = 0x100, OCloExec = 0x80000, EIntr = 4;
    private const int SpawnSetSigDef = 0x04, SpawnSetSigMask = 0x08, SpawnSetSid = 0x80;
    private const ulong TiocSWinSz = 0x5414;

    [StructLayout(LayoutKind.Sequential)] private struct WinSize { public ushort Rows, Cols, X, Y; }

    [DllImport("libc", SetLastError = true)] private static extern int posix_openpt(int flags);
    [DllImport("libc", SetLastError = true)] private static extern int grantpt(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int unlockpt(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int ptsname_r(int fd, byte[] buffer, nint length);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, ulong request, ref WinSize size);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, byte[] buffer, nint count);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] buffer, nint count);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int signal);
    [DllImport("libc", SetLastError = true)] private static extern int waitpid(int pid, out int status, int options);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_init(IntPtr actions);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_destroy(IntPtr actions);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_addopen(IntPtr actions, int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_adddup2(IntPtr actions, int fd, int newFd);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_addchdir_np(IntPtr actions, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport("libc")] private static extern int posix_spawnattr_init(IntPtr attr);
    [DllImport("libc")] private static extern int posix_spawnattr_destroy(IntPtr attr);
    [DllImport("libc")] private static extern int posix_spawnattr_setflags(IntPtr attr, short flags);
    [DllImport("libc")] private static extern int posix_spawnattr_setsigmask(IntPtr attr, IntPtr mask);
    [DllImport("libc")] private static extern int posix_spawnattr_setsigdefault(IntPtr attr, IntPtr signals);
    [DllImport("libc")]
    private static extern int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr actions, IntPtr attr, IntPtr[] argv, IntPtr[] envp);
}
