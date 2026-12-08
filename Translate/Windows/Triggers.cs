using System.Diagnostics;

namespace Local_AI_Translate;

internal enum TriggerKind { CtrlCC, Hotkey, Click }

/// <summary>
/// Globale Auslöser für „markierten Text übersetzen“:
/// <list type="bullet">
/// <item>Strg+C+C – Tastatur-Hook: Strg halten, C zweimal innerhalb des Zeitfensters (das Programm kopiert selbst).</item>
/// <item>Tastenkürzel – RegisterHotKey.</item>
/// <item>Taste + Rechts-/Mittelklick – Maus-Hook: der Klick wird geschluckt, das Kontextmenü des Programms erscheint nicht.</item>
/// <item>Nächste Markierung / Live (Knöpfe im Popup) – Maus-Hook, nur solange gewartet wird: Loslassen nach Ziehen oder Doppelklick.</item>
/// </list>
/// Die Hooks laufen in einem eigenen Thread mit eigener Nachrichtenschleife: So entscheiden sie jeden Tastendruck und
/// Klick sofort, auch wenn die Oberfläche gerade beschäftigt ist (z. B. mit der Zwischenablage). Liefe der Hook im
/// UI-Thread, würde Windows bei Wartezeit den Klick ungefiltert weitergeben (das Kontextmenü des Programms erschiene
/// doch) und den Hook nach mehreren Zeitüberschreitungen stillschweigend entfernen. Die eigentliche Arbeit wird per
/// <see cref="SynchronizationContext.Post"/> an den UI-Thread übergeben.
/// </summary>
internal sealed class Triggers : NativeWindow, IDisposable
{
    private const int HotkeyId = 0x5A17;
    private const int SnipHotkeyId = 0x5A18;
    private const uint WM_RECONFIGURE = Native.WM_APP + 1;

    /// <summary>Hat das letzte Einrichten das Tastenkürzel registrieren können?</summary>
    public static bool HotkeyOk { get; private set; } = true;

    /// <summary>Hat das letzte Einrichten das Kürzel „Ausschnitt übersetzen“ registrieren können?</summary>
    public static bool SnipHotkeyOk { get; private set; } = true;

    /// <summary>Kürzel „Ausschnitt übersetzen“ gedrückt. Wird im UI-Thread ausgelöst.</summary>
    public event Action? SnipFired;

    /// <summary>
    /// „Nächste Markierung“ / „Live“: in einem anderen Programm wurde mit der Maus markiert (gezogen oder doppelgeklickt).
    /// Mausposition und Vordergrundfenster; wird im UI-Thread ausgelöst. Bei „einmal“ endet das Warten damit.
    /// </summary>
    public event Action<Point, IntPtr>? SelectionMade;

    /// <summary>Auslöser, Mausposition, Vordergrundfenster beim Auslösen. Wird im UI-Thread ausgelöst.</summary>
    public event Action<TriggerKind, Point, IntPtr>? Fired;

    /// <summary>Momentaufnahme der Einstellungen für den Hook-Thread (wird als Ganzes ersetzt, nie verändert).</summary>
    private sealed record HookConfig(bool CtrlCC, int CtrlCCWindowMs, bool Click, ClickButton Button, ModifierKey Modifier, HashSet<string> Exclusions);

    private readonly SynchronizationContext ui;
    private volatile HookConfig config = new(false, 400, false, ClickButton.Right, ModifierKey.Alt, new());
    private bool hotkeyActive, snipHotkeyActive;
    private volatile bool watchSelection;   // auf Markierungen mit der Maus warten …
    private volatile bool watchOnce;        // … nur auf die nächste („Nächste Markierung“), sonst auf alle („Live“)

    // Hook-Thread
    private readonly Thread hookThread;
    private readonly ManualResetEventSlim hookThreadReady = new();
    private uint hookThreadId;

    // Nur im Hook-Thread benutzt
    private readonly Native.HookProc keyboardProc, mouseProc;   // als Felder halten, sonst räumt der GC sie weg
    private IntPtr keyboardHook, mouseHook;
    private long lastC;                 // Strg+C+C: Zeitpunkt des ersten C
    private bool cReleased = true;
    private int swallowUp;              // Taste + Klick: der zugehörige „Loslassen“-Klick wird auch geschluckt
    private Point leftDown, lastLeftDown;  // Nächste Markierung: wo die linke Taste gedrückt wurde (jetzt und davor)
    private uint lastLeftDownTime;
    private bool doubleClick;

    public Triggers()
    {
        ui = SynchronizationContext.Current ?? throw new InvalidOperationException("Triggers im UI-Thread anlegen.");
        keyboardProc = OnKeyboard;
        mouseProc = OnMouse;
        CreateHandle(new CreateParams { Caption = "Local_AI_Translate_Triggers" });

        hookThread = new Thread(HookLoop) { IsBackground = true, Name = "Local_AI_Translate_Hooks" };
        hookThread.Start();
        hookThreadReady.Wait();
    }

    /// <summary>Hooks und Kürzel nach den Einstellungen (neu) einrichten. Aufruf im UI-Thread.</summary>
    public void Configure(Settings s)
    {
        config = new HookConfig(s.CtrlCCEnabled, s.CtrlCCWindowMs, s.ClickEnabled, s.ClickButton, s.ClickModifier, s.ExclusionList);
        Native.PostThreadMessage(hookThreadId, WM_RECONFIGURE, IntPtr.Zero, IntPtr.Zero);

        if (hotkeyActive) { Native.UnregisterHotKey(Handle, HotkeyId); hotkeyActive = false; }
        if (snipHotkeyActive) { Native.UnregisterHotKey(Handle, SnipHotkeyId); snipHotkeyActive = false; }
        hotkeyActive = Register(HotkeyId, s.HotkeyEnabled, s.HotkeyKeys);
        HotkeyOk = !s.HotkeyEnabled || hotkeyActive;
        snipHotkeyActive = Register(SnipHotkeyId, s.SnipHotkeyEnabled, s.SnipHotkeyKeys);
        SnipHotkeyOk = !s.SnipHotkeyEnabled || snipHotkeyActive;
    }

    /// <summary>
    /// Auf Markierungen mit der Maus warten (an) oder nicht mehr (aus); <paramref name="once"/>: nur auf die nächste.
    /// Aufruf im UI-Thread.
    /// </summary>
    public void WatchSelections(bool on, bool once)
    {
        watchOnce = once;
        if (watchSelection == on) return;
        watchSelection = on;
        Native.PostThreadMessage(hookThreadId, WM_RECONFIGURE, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Tastenkürzel anmelden; false = aus, leer oder schon belegt.</summary>
    private bool Register(int id, bool enabled, Keys hotkey)
    {
        if (!enabled || (hotkey & Keys.KeyCode) == Keys.None) return false;
        uint mods = Native.MOD_NOREPEAT;
        if (hotkey.HasFlag(Keys.Control)) mods |= Native.MOD_CONTROL;
        if (hotkey.HasFlag(Keys.Alt)) mods |= Native.MOD_ALT;
        if (hotkey.HasFlag(Keys.Shift)) mods |= Native.MOD_SHIFT;
        return Native.RegisterHotKey(Handle, id, mods, (uint)(hotkey & Keys.KeyCode));
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_HOTKEY && (int)m.WParam == HotkeyId)
        {
            IntPtr window = Native.GetForegroundWindow();
            if (Allowed(window)) Fired?.Invoke(TriggerKind.Hotkey, Cursor.Position, window);
            return;
        }
        if (m.Msg == Native.WM_HOTKEY && (int)m.WParam == SnipHotkeyId)
        {
            SnipFired?.Invoke();
            return;
        }
        base.WndProc(ref m);
    }

    /// <summary>Nicht im eigenen Programm und nicht in Programmen aus der Ausnahmeliste.</summary>
    private bool Allowed(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        if (Native.ProcessId(window) == Environment.ProcessId) return false;
        HashSet<string> exclusions = config.Exclusions;
        return exclusions.Count == 0 || !exclusions.Contains(Native.ProcessName(window));
    }

    // ================================================================ Hook-Thread

    private void HookLoop()
    {
        Native.PeekMessage(out _, IntPtr.Zero, 0, 0, 0);   // Nachrichtenschlange anlegen, damit PostThreadMessage ankommt
        hookThreadId = Native.GetCurrentThreadId();
        hookThreadReady.Set();
        // Die Hooks werden während GetMessage aufgerufen; eigene Nachrichten: nur „neu einrichten“
        while (Native.GetMessage(out Native.MSG msg, IntPtr.Zero, 0, 0) > 0)
            if (msg.message == WM_RECONFIGURE) ApplyHooks();
        RemoveHooks();
    }

    private void ApplyHooks()
    {
        HookConfig c = config;
        IntPtr module = Native.GetModuleHandle(null);

        if (c.CtrlCC && keyboardHook == IntPtr.Zero) keyboardHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, keyboardProc, module, 0);
        if (!c.CtrlCC && keyboardHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(keyboardHook); keyboardHook = IntPtr.Zero; }

        bool mouse = c.Click || watchSelection;   // der Maus-Hook läuft nur, solange er gebraucht wird
        if (mouse && mouseHook == IntPtr.Zero) mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, module, 0);
        if (!mouse && mouseHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
    }

    private void RemoveHooks()
    {
        if (keyboardHook != IntPtr.Zero) Native.UnhookWindowsHookEx(keyboardHook);
        if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook);
        keyboardHook = mouseHook = IntPtr.Zero;
    }

    private IntPtr OnKeyboard(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var k = System.Runtime.InteropServices.Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            int msg = (int)wParam;
            bool injected = (k.flags & Native.LLKHF_INJECTED) != 0;
            if (!injected)
            {
                if (k.vkCode == Native.VK_C && msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN)
                {
                    bool ctrlOnly = Native.IsDown(Native.VK_CONTROL) && !Native.IsDown(Native.VK_MENU)
                                    && !Native.IsDown(Native.VK_SHIFT) && !Native.IsDown(Native.VK_LWIN) && !Native.IsDown(Native.VK_RWIN);
                    if (ctrlOnly && cReleased)
                    {
                        long now = Stopwatch.GetTimestamp();
                        if (lastC != 0 && Stopwatch.GetElapsedTime(lastC, now).TotalMilliseconds <= config.CtrlCCWindowMs)
                        {
                            lastC = 0;
                            Point mouse = Cursor.Position;
                            ui.Post(_ =>
                            {
                                IntPtr window = Native.GetForegroundWindow();
                                if (Allowed(window)) Fired?.Invoke(TriggerKind.CtrlCC, mouse, window);
                            }, null);
                        }
                        else lastC = now;
                    }
                    else if (!ctrlOnly) lastC = 0;
                    cReleased = false;
                }
                else if (k.vkCode == Native.VK_C && msg is Native.WM_KEYUP or Native.WM_SYSKEYUP)
                {
                    cReleased = true;
                }
                else if (msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN && k.vkCode is not (0xA2 or 0xA3 or Native.VK_CONTROL))
                {
                    lastC = 0;   // andere Taste dazwischen (außer Strg selbst) → kein Strg+C+C
                }
                else if (msg is Native.WM_KEYUP or Native.WM_SYSKEYUP && k.vkCode is 0xA2 or 0xA3 or Native.VK_CONTROL)
                {
                    lastC = 0;   // Strg losgelassen
                }
            }
        }
        return Native.CallNextHookEx(keyboardHook, code, wParam, lParam);
    }

    private IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            int msg = (int)wParam;
            var m = System.Runtime.InteropServices.Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
            bool injected = (m.flags & Native.LLMHF_INJECTED) != 0;
            if (swallowUp != 0 && msg == swallowUp)
            {
                swallowUp = 0;
                return 1;
            }
            if (watchSelection && !injected) WatchLeftButton(msg, m);
            HookConfig c = config;
            int down = c.Button == ClickButton.Middle ? Native.WM_MBUTTONDOWN : Native.WM_RBUTTONDOWN;
            if (!injected && msg == down && ModifierDown(c.Modifier))
            {
                IntPtr window = Native.GetForegroundWindow();
                if (Allowed(window))
                {
                    swallowUp = c.Button == ClickButton.Middle ? Native.WM_MBUTTONUP : Native.WM_RBUTTONUP;
                    Point point = m.pt;
                    ui.Post(_ => Fired?.Invoke(TriggerKind.Click, point, window), null);
                    return 1;   // Klick schlucken: kein Kontextmenü des Programms
                }
            }
        }
        return Native.CallNextHookEx(mouseHook, code, wParam, lParam);
    }

    /// <summary>
    /// Nächste Markierung / Live (Hook-Thread): Linke Taste losgelassen nach Ziehen oder nach einem Doppelklick = markiert.
    /// Das Fenster im Vordergrund ist dann das Programm, in dem markiert wurde (Klicks ins eigene Popup zählen nicht).
    /// </summary>
    private void WatchLeftButton(int msg, Native.MSLLHOOKSTRUCT m)
    {
        if (msg == Native.WM_LBUTTONDOWN)
        {
            doubleClick = m.time - lastLeftDownTime <= Native.GetDoubleClickTime()
                          && Math.Abs(m.pt.X - lastLeftDown.X) <= Native.GetSystemMetrics(Native.SM_CXDOUBLECLK)
                          && Math.Abs(m.pt.Y - lastLeftDown.Y) <= Native.GetSystemMetrics(Native.SM_CYDOUBLECLK);
            lastLeftDownTime = m.time;
            lastLeftDown = leftDown = m.pt;
        }
        else if (msg == Native.WM_LBUTTONUP)
        {
            bool dragged = Math.Abs(m.pt.X - leftDown.X) > Native.GetSystemMetrics(Native.SM_CXDRAG)
                           || Math.Abs(m.pt.Y - leftDown.Y) > Native.GetSystemMetrics(Native.SM_CYDRAG);
            if (!dragged && !doubleClick) return;
            doubleClick = false;
            IntPtr window = Native.GetForegroundWindow();
            if (!Allowed(window)) return;
            if (watchOnce)
            {
                watchSelection = false;   // nur einmal; der Hook wird beim nächsten Einrichten entfernt
                Native.PostThreadMessage(hookThreadId, WM_RECONFIGURE, IntPtr.Zero, IntPtr.Zero);
            }
            Point point = m.pt;
            ui.Post(_ => SelectionMade?.Invoke(point, window), null);
        }
    }

    private static bool ModifierDown(ModifierKey modifier)
    {
        bool alt = Native.IsDown(Native.VK_MENU), ctrl = Native.IsDown(Native.VK_CONTROL), shift = Native.IsDown(Native.VK_SHIFT);
        return modifier switch
        {
            ModifierKey.Alt => alt && !ctrl && !shift,
            ModifierKey.Ctrl => ctrl && !alt && !shift,
            _ => shift && !alt && !ctrl,
        };
    }

    public void Dispose()
    {
        Native.PostThreadMessage(hookThreadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        hookThread.Join(1000);
        if (hotkeyActive) Native.UnregisterHotKey(Handle, HotkeyId);
        if (snipHotkeyActive) Native.UnregisterHotKey(Handle, SnipHotkeyId);
        hotkeyActive = snipHotkeyActive = false;
        DestroyHandle();
    }
}
