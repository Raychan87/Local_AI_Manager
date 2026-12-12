using Microsoft.Win32;

namespace Local_AI_Translate;

/// <summary>
/// Eintrag „Mit Local AI übersetzen“ im Kontextmenü des Explorers für PDFs und Textdokumente (DOCX, DOC, ODT, TXT,
/// Markdown, AsciiDoc; HKCU, keine Adminrechte nötig).
/// Startet das Programm mit „--translate Datei“; läuft es schon, übernimmt die laufende Instanz die Datei.
/// Unter Windows 11 steht der Eintrag unter „Weitere Optionen anzeigen“ (klassisches Kontextmenü).
/// </summary>
internal static class ExplorerMenu
{
    private static string KeyFor(string extension) => $@"Software\Classes\SystemFileAssociations\{extension}\shell\LocalAITranslate";

    private static readonly string Key = KeyFor(".pdf");

    private static IEnumerable<string> Keys => TextDocument.Extensions.Prepend(".pdf").Select(KeyFor);

    private static string Command => $"\"{Environment.ProcessPath}\" --translate \"%1\"";

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using RegistryKey? k = Registry.CurrentUser.OpenSubKey(Key + @"\command");
                return k?.GetValue("") is string;
            }
            catch { return false; }
        }
    }

    public static void Set(bool on)
    {
        foreach (string key in Keys)
        {
            if (!on)
            {
                Registry.CurrentUser.DeleteSubKeyTree(key, false);
                continue;
            }
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(key, true))
            {
                k.SetValue("MUIVerb", Lang.T("explorer.verb"), RegistryValueKind.String);
                k.SetValue("Icon", $"\"{Environment.ProcessPath}\",0", RegistryValueKind.String);
                // Mehrere markierte Dateien: Explorer startet das Programm einmal je Datei
                k.SetValue("MultiSelectModel", "Player", RegistryValueKind.String);
            }
            using RegistryKey c = Registry.CurrentUser.CreateSubKey(key + @"\command", true);
            c.SetValue("", Command, RegistryValueKind.String);
        }
    }

    /// <summary>
    /// Programm verschoben/kopiert oder Sprache gewechselt: vorhandenen Eintrag auf den aktuellen Pfad und Text setzen. Ältere Fassungen trugen sich nur für
    /// PDFs ein – ist der Eintrag an, kommen die Textdokumente dazu.
    /// </summary>
    public static void UpdatePath()
    {
        try
        {
            if (!IsEnabled) return;
            bool current = Keys.All(key =>
            {
                using RegistryKey? k = Registry.CurrentUser.OpenSubKey(key + @"\command");
                using RegistryKey? v = Registry.CurrentUser.OpenSubKey(key);
                // Sprache gewechselt: Eintrag mit dem neuen Text schreiben
                return k?.GetValue("") is string command && string.Equals(command, Command, StringComparison.OrdinalIgnoreCase)
                    && v?.GetValue("MUIVerb") as string == Lang.T("explorer.verb");
            });
            if (!current) Set(true);
        }
        catch { }
    }
}
