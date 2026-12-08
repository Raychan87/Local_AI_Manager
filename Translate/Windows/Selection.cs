namespace Local_AI_Translate;

/// <summary>
/// Markierten Text aus dem Programm im Vordergrund holen (simuliertes Strg+C, danach alte Zwischenablage zurück)
/// und Übersetzungen dort einfügen (Strg+V).
/// </summary>
internal static class Selection
{
    /// <summary>Ergebnis: Text oder ein Hinweis, warum keiner kam.</summary>
    internal sealed record Result(string? Text, string? Hint);

    /// <summary>
    /// Strg+C+C: Das Programm hat selbst kopiert (zweimal sogar) – kurz warten, bis es fertig ist, dann lesen.
    /// Die Zwischenablage bleibt so, wie der Nutzer sie haben wollte.
    /// </summary>
    public static async Task<Result> FromClipboardAsync()
    {
        await Task.Delay(120);
        string? text = await ReadTextAsync();
        return string.IsNullOrWhiteSpace(text) ? new(null, "In der Zwischenablage ist kein Text.") : new(text, null);
    }

    /// <summary>Strg+C an das Fenster schicken, Text lesen, vorherige Zwischenablage wiederherstellen.</summary>
    public static async Task<Result> CopyAsync(IntPtr window)
    {
        if (Native.IsElevatedTarget(window))
            return new(null, "Das Programm läuft als Administrator – Windows lässt keinen Text herauskopieren.");

        IDataObject? backup = Backup();
        uint before = Native.GetClipboardSequenceNumber();
        ReleaseModifiers();
        Native.SendKeyStrokes(Native.VK_CONTROL, Native.VK_C, -Native.VK_C, -Native.VK_CONTROL);

        // warten, bis das Programm kopiert hat (höchstens 0,8 s)
        bool copied = false;
        for (int i = 0; i < 40 && !copied; i++)
        {
            await Task.Delay(20);
            copied = Native.GetClipboardSequenceNumber() != before;
        }
        string? text = null;
        if (copied)
        {
            await Task.Delay(30);
            text = await ReadTextAsync();
        }
        await RestoreAsync(backup);
        if (string.IsNullOrWhiteSpace(text))
            return new(null, copied ? "Die Markierung enthält keinen Text." : "Kein markierter Text gefunden.");
        return new(text, null);
    }

    /// <summary>Text im Fenster einfügen (ersetzt die Markierung). Die Zwischenablage wird danach wiederhergestellt.</summary>
    public static async Task<bool> PasteAsync(IntPtr window, string text)
    {
        IDataObject? backup = Backup();
        if (!await SetTextAsync(text)) return false;
        Native.SetForegroundWindow(window);
        await Task.Delay(120);
        ReleaseModifiers();
        Native.SendKeyStrokes(Native.VK_CONTROL, Native.VK_V, -Native.VK_V, -Native.VK_CONTROL);
        await Task.Delay(400);   // das Programm liest die Zwischenablage oft erst verzögert
        await RestoreAsync(backup);
        return true;
    }

    /// <summary>
    /// Gehaltene Zusatztasten (Alt beim Klick, Strg/Alt/Umschalt beim Kürzel) logisch loslassen, damit Strg+C nicht
    /// zu Strg+Alt+C wird. Vorher eine unbelegte Taste, damit das losgelassene Alt kein Programmmenü öffnet.
    /// </summary>
    private static void ReleaseModifiers()
    {
        var sequence = new List<int> { Native.VK_MASK, -Native.VK_MASK };
        foreach (int vk in new[] { Native.VK_MENU, Native.VK_SHIFT, Native.VK_CONTROL, Native.VK_LWIN, Native.VK_RWIN })
            if (Native.IsDown(vk)) sequence.Add(-vk);
        Native.SendKeyStrokes(sequence.ToArray());
    }

    private static async Task<string?> ReadTextAsync()
    {
        for (int i = 0; i < 5; i++)
        {
            try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
            catch { await Task.Delay(40); }   // Zwischenablage gerade von einem anderen Programm geöffnet
        }
        return null;
    }

    private static async Task<bool> SetTextAsync(string text)
    {
        for (int i = 0; i < 5; i++)
        {
            try { Clipboard.SetText(text); return true; }
            catch { await Task.Delay(40); }
        }
        return false;
    }

    /// <summary>Alle lesbaren Formate der Zwischenablage kopieren (Text, RTF, HTML, Bilder, Dateien …).</summary>
    private static IDataObject? Backup()
    {
        try
        {
            IDataObject? old = Clipboard.GetDataObject();
            if (old == null) return null;
            var copy = new DataObject();
            foreach (string f in old.GetFormats(false))
            {
                try { if (old.GetData(f, false) is object d) copy.SetData(f, false, d); }
                catch { /* manche Formate lassen sich nicht lesen – überspringen */ }
            }
            return copy.GetFormats().Length > 0 ? copy : null;
        }
        catch { return null; }
    }

    private static async Task RestoreAsync(IDataObject? backup)
    {
        for (int i = 0; i < 5; i++)
        {
            try
            {
                if (backup == null) Clipboard.Clear();
                else Clipboard.SetDataObject(backup, true);
                return;
            }
            catch { await Task.Delay(50); }
        }
    }
}
