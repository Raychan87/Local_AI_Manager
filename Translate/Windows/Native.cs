using System.Runtime.InteropServices;
using System.Text;

namespace Local_AI_Translate;

/// <summary>Windows-API für Hooks, Tastatureingaben, Fenster und Prozesse.</summary>
internal static class Native
{
    // ---------------------------------------------------------------- Hooks
    public const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
    public const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    public const int WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
    public const int WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205, WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208;
    public const int WM_HOTKEY = 0x0312;
    public const uint LLKHF_INJECTED = 0x10, LLMHF_INJECTED = 0x01;

    public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    /// <summary>Höchster Abstand zweier Klicks in ms, damit sie als Doppelklick gelten.</summary>
    [DllImport("user32.dll")]
    public static extern uint GetDoubleClickTime();

    public const int SM_CXDOUBLECLK = 36, SM_CYDOUBLECLK = 37, SM_CXDRAG = 68, SM_CYDRAG = 69;

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT { public Point pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr hMod, uint threadId);

    [DllImport("user32.dll")]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    public const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

    // ---------------------------------------------------------------- Nachrichtenschleife (Hook-Thread)
    public const uint WM_QUIT = 0x0012, WM_APP = 0x8000;

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public Point pt; public uint lPrivate; }

    [DllImport("user32.dll")]
    public static extern int GetMessage(out MSG msg, IntPtr hwnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    public static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint filterMin, uint filterMax, uint remove);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    // ---------------------------------------------------------------- Tastatur
    public const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_C = 0x43, VK_V = 0x56;
    /// <summary>Unbelegte Taste: verhindert, dass ein losgelassenes Alt das Menü des Programms öffnet (wie AutoHotkey).</summary>
    public const ushort VK_MASK = 0xE8;

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vk);

    public static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion u; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint n, INPUT[] inputs, int size);

    private const uint KEYEVENTF_KEYUP = 0x2;

    /// <summary>Tasten senden: positive Zahl = drücken, negative = loslassen (z. B. VK_CONTROL, VK_C, -VK_C, -VK_CONTROL).</summary>
    public static bool SendKeyStrokes(params int[] sequence)
    {
        var inputs = sequence.Select(v => new INPUT
        {
            type = 1,
            u = new InputUnion { ki = new KEYBDINPUT { wVk = (ushort)Math.Abs(v), dwFlags = v < 0 ? KEYEVENTF_KEYUP : 0 } },
        }).ToArray();
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetKeyNameText(int lParam, StringBuilder text, int size);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    /// <summary>Name einer Taste im aktuellen Tastaturlayout (z. B. Oem1 → „Ü“ auf deutscher Tastatur).</summary>
    public static string KeyName(Keys key)
    {
        uint scan = MapVirtualKey((uint)key, 0);
        if (scan != 0)
        {
            var sb = new StringBuilder(64);
            int extended = key is Keys.Insert or Keys.Delete or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown
                or Keys.Left or Keys.Right or Keys.Up or Keys.Down ? 1 << 24 : 0;
            if (GetKeyNameText((int)(scan << 16) | extended, sb, sb.Capacity) > 0)
            {
                string n = sb.ToString();
                return n.Length == 1 ? n.ToUpperInvariant() : char.ToUpperInvariant(n[0]) + n[1..].ToLowerInvariant();
            }
        }
        return key.ToString();
    }

    // ---------------------------------------------------------------- Fenster und Prozesse
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr h, uint flags, StringBuilder name, ref uint size);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returnLength);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x8;

    /// <summary>exe-Name (klein, ohne Pfad, mit .exe) des Prozesses hinter einem Fenster; "" wenn unbekannt.</summary>
    public static string ProcessName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        GetWindowThreadProcessId(hwnd, out uint pid);
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(1024);
            uint n = (uint)sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref n) ? Path.GetFileName(sb.ToString()).ToLowerInvariant() : "";
        }
        finally { CloseHandle(h); }
    }

    public static uint ProcessId(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid;
    }

    /// <summary>
    /// Läuft das Programm hinter dem Fenster mit Administratorrechten (und wir nicht)? Dann blockiert Windows
    /// simulierte Tastendrücke dorthin. Kein Zugriff auf das Token gilt ebenfalls als „erhöht“.
    /// </summary>
    public static bool IsElevatedTarget(IntPtr hwnd)
    {
        if (IsElevated(Environment.ProcessId)) return false;
        return IsElevated((int)ProcessId(hwnd));
    }

    private static bool IsElevated(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == IntPtr.Zero) return true;
        try
        {
            if (!OpenProcessToken(h, TOKEN_QUERY, out IntPtr token)) return true;
            try { return GetTokenInformation(token, 20 /* TokenElevation */, out int value, 4, out _) && value != 0; }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(h); }
    }

    // ---------------------------------------------------------------- Textfelder
    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct SCROLLINFO { public uint cbSize, fMask; public int nMin, nMax; public uint nPage; public int nPos, nTrackPos; }

    [DllImport("user32.dll")]
    public static extern bool GetScrollInfo(IntPtr hwnd, int bar, ref SCROLLINFO info);

    // ---------------------------------------------------------------- Bildlaufleisten des Fensters
    public const int SB_HORZ = 0, SB_VERT = 1;
    public const int WM_HSCROLL = 0x0114, WM_VSCROLL = 0x0115;
    public const int WS_HSCROLL = 0x00100000, WS_VSCROLL = 0x00200000;
    public const uint SIF_RANGE = 0x1, SIF_PAGE = 0x2, SIF_POS = 0x4, SIF_DISABLENOSCROLL = 0x8, SIF_TRACKPOS = 0x10;

    [DllImport("user32.dll")]
    public static extern int SetScrollInfo(IntPtr hwnd, int bar, ref SCROLLINFO info, bool redraw);

    [DllImport("user32.dll")]
    public static extern bool ShowScrollBar(IntPtr hwnd, int bar, bool show);
}
