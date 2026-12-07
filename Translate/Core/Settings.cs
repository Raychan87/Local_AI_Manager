using System.Text.Json;
using System.Text.Json.Serialization;

namespace Local_KI_Translate;

/// <summary>Wie das Prompt für das gewählte Modell gebaut wird.</summary>
internal enum PromptFormat
{
    /// <summary>An der Modell-ID erkennen (enthält „translategemma“ → TranslateGemma, sonst Chat-Modell).</summary>
    Auto,
    /// <summary>Feste Übersetzer-Vorlage von TranslateGemma (Quell- und Zielsprache im Text).</summary>
    TranslateGemma,
    /// <summary>Allgemeines Chat-Modell (Qwen, Gemma …): Systemanweisung „übersetze nur“.</summary>
    ChatModel,
}

internal enum ModifierKey { Alt, Ctrl, Shift }

internal enum ClickButton { Right, Middle }

/// <summary>
/// Schützt den API-Key in settings.json. Jedes Programm setzt seine Fassung in <see cref="Settings.KeyProtector"/>
/// (Windows: DPAPI, lesbar nur für diesen Windows-Benutzer).
/// </summary>
internal interface IKeyProtector
{
    string Protect(string key);
    string Unprotect(string stored);
}

/// <summary>
/// Einstellungen in settings.json (Windows: %APPDATA%\Local_KI_Translate, Linux: ~/.config/Local_KI_Translate).
/// Der API-Key liegt dort nur über <see cref="KeyProtector"/> geschützt; ohne gespeicherten Key gilt LLAMA_SWAP_KEY.
/// </summary>
internal sealed class Settings
{
    /// <summary>
    /// Kopie für das Mini-Fenster: <see cref="Model"/> durch das eigene Modell des Mini-Fensters ersetzt (sofern eingestellt),
    /// Sprache und Bildmodell der Texterkennung durch die des Ausschnitts. Nur zum Lesen – nicht speichern.
    /// </summary>
    public Settings ForPopup()
    {
        var copy = (Settings)MemberwiseClone();
        if (PopupModel.Length > 0) copy.Model = PopupModel;
        copy.OcrModel = SnipOcrModel ?? OcrModel;
        copy.OcrLanguage = SnipOcrLanguage ?? OcrLanguage;
        return copy;
    }

    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Local_KI_Translate");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    // Verbindung zu llama-swap (auf dem Notebook: IP des PCs)
    public string Server { get; set; } = "127.0.0.1";
    public int SwapPort { get; set; } = 9292;
    public string? EncryptedKey { get; set; }

    // Modell
    public string Model { get; set; } = "translategemma";
    /// <summary>Modell für das Mini-Fenster (Popup am Mauszeiger bzw. Ausschnitt); leer = wie <see cref="Model"/>.</summary>
    public string PopupModel { get; set; } = "";
    public PromptFormat Format { get; set; } = PromptFormat.Auto;

    // Sprachen: Zielsprache bleibt gespeichert; Haupt-/Zweitsprache für „Text ist schon in der Zielsprache“
    public string TargetLanguage { get; set; } = "de";
    public string PrimaryLanguage { get; set; } = "de";
    public string SecondaryLanguage { get; set; } = "en";

    // Auslöser: markierten Text in anderen Programmen übersetzen
    public bool CtrlCCEnabled { get; set; } = true;
    public int CtrlCCWindowMs { get; set; } = 400;
    public bool HotkeyEnabled { get; set; }
    /// <summary>Kürzel als Text, unter Windows im Format von WinForms-Keys („Control, Shift, Oem1“).</summary>
    public string Hotkey { get; set; } = "Oem1, Shift, Control";   // Strg+Umschalt+Ü (deutsche Tastatur)
    public bool ClickEnabled { get; set; } = true;
    public ModifierKey ClickModifier { get; set; } = ModifierKey.Alt;
    public ClickButton ClickButton { get; set; } = ClickButton.Right;
    /// <summary>exe-Namen, getrennt mit Komma/Leerzeichen/Zeilen, in denen kein Auslöser greift.</summary>
    public string Exclusions { get; set; } = "";
    /// <summary>Harte Zeilenumbrüche (z. B. aus PDF-Viewern) innerhalb von Absätzen zusammenfügen.</summary>
    public bool JoinLines { get; set; } = true;

    // Texterkennung (OCR): Bildschirmausschnitt (nur Windows) und Bilder im Hauptfenster
    public bool SnipHotkeyEnabled { get; set; } = true;
    /// <summary>Kürzel „Ausschnitt übersetzen“, Format wie <see cref="Hotkey"/>.</summary>
    public string SnipHotkey { get; set; } = "O, Alt, Control";   // Strg+Alt+O
    /// <summary>Verfahren für den Ausschnitt (Ergebnis als Text im Popup).</summary>
    public OcrMethod SnipOcr { get; set; } = OcrMethod.System;
    /// <summary>Verfahren für Bilder im Hauptfenster (Übersetzung im Bild, braucht die Lage des Textes).</summary>
    public OcrMethod ImageOcr { get; set; } = OcrMethod.System;
    /// <summary>Bildfähiges Modell für <see cref="OcrMethod.SystemAndModel"/> und <see cref="OcrMethod.Model"/>; leer = das erste bildfähige der Liste.</summary>
    public string OcrModel { get; set; } = "";
    /// <summary>Sprache der System-Texterkennung (Windows: z. B. „de-DE“, Tesseract: z. B. „jpn“); leer = automatisch.</summary>
    public string OcrLanguage { get; set; } = "";
    /// <summary>
    /// Bildmodell für den Ausschnitt (eigene Einstellung, unabhängig vom Hauptfenster); leer = das erste bildfähige der Liste,
    /// null = nie eingestellt, dann wie <see cref="OcrModel"/>.
    /// </summary>
    public string? SnipOcrModel { get; set; }
    /// <summary>Sprache der System-Texterkennung für den Ausschnitt; leer = automatisch, null = nie eingestellt (wie <see cref="OcrLanguage"/>).</summary>
    public string? SnipOcrLanguage { get; set; }
    /// <summary>Veraltet (bis 05.12.2026: Bildmodell des Ausschnitts, leer = wie Hauptfenster) – wird beim Laden nach <see cref="SnipOcrModel"/> übernommen.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PopupOcrModel { get; set; }
    /// <summary>Gefundene Textstellen im Original umranden (grün übersetzt, grau unverändert, rot fehlgeschlagen).</summary>
    public bool ShowRegionFrames { get; set; } = true;

    // Dokumente
    /// <summary>Neben der übersetzten PDF auch den übersetzten Text als „Name.de.txt“ speichern.</summary>
    public bool DocumentTextFile { get; set; }

    // Allgemein
    public bool TranslateWhileTyping { get; set; } = true;
    public bool TrayHintShown { get; set; }
    public int WindowWidth { get; set; } = 1000;
    public int WindowHeight { get; set; } = 620;
    /// <summary>Bisheriges Design; gilt nur noch als Vorgabe, solange es die gemeinsame appearance.json (<see cref="Appearance"/>) nicht gibt.</summary>
    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>Schutz für den API-Key; vom Programm vor dem ersten Zugriff auf <see cref="Key"/> gesetzt.</summary>
    public static IKeyProtector? KeyProtector { get; set; }

    [JsonIgnore]
    public string Key
    {
        get
        {
            if (EncryptedKey != null && KeyProtector != null)
            {
                try { return KeyProtector.Unprotect(EncryptedKey); }
                catch { }
            }
            return (Environment.GetEnvironmentVariable("LLAMA_SWAP_KEY")
                    ?? Environment.GetEnvironmentVariable("LLAMA_SWAP_KEY", EnvironmentVariableTarget.User) ?? "").Trim();
        }
        set
        {
            EncryptedKey = string.IsNullOrWhiteSpace(value) ? null
                : (KeyProtector ?? throw new InvalidOperationException("Settings.KeyProtector fehlt")).Protect(value.Trim());
        }
    }

    // Server ist dieser PC: Port aus dem Manager (ports.json), sonst der eigene
    [JsonIgnore] public int ActiveSwapPort => LocalPorts.IsLocal(Server) ? LocalPorts.Swap : SwapPort;
    [JsonIgnore] public string SwapBase => $"http://{Server}:{ActiveSwapPort}";

    [JsonIgnore]
    public HashSet<string> ExclusionList => Exclusions
        .Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(n => n.Trim().ToLowerInvariant())
        .Select(n => n.EndsWith(".exe", StringComparison.Ordinal) ? n : n + ".exe")
        .ToHashSet();

    /// <summary>Einstellungen wurden gespeichert (Fenster/Tray übernehmen Verbindung, Auslöser, Modell).</summary>
    public event Action? Changed;

    /// <summary>Zielsprache wurde geändert (Hauptfenster und Popup gleichen ihre Auswahl ab).</summary>
    public event Action? TargetChanged;

    public void NotifyChanged() => Changed?.Invoke();

    public void SetTarget(string code)
    {
        if (TargetLanguage == code) return;
        TargetLanguage = code;
        Save();
        TargetChanged?.Invoke();
    }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                Settings s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Options) ?? new();
                // Alte Einstellung übernehmen: eigenes Bildmodell des Ausschnitts (leer hieß „wie Hauptfenster“)
                if (s.SnipOcrModel == null && !string.IsNullOrEmpty(s.PopupOcrModel)) s.SnipOcrModel = s.PopupOcrModel;
                s.PopupOcrModel = null;
                return s;
            }
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(this, Options);
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(FilePath, json);
                return;
            }
            // Linux: Ordner und Datei nur für den eigenen Benutzer (der API-Key steht darin)
            Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var options = new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            };
            using (var writer = new StreamWriter(FilePath, new System.Text.UTF8Encoding(false), options)) writer.Write(json);
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);   // falls die Datei schon da war
        }
        catch { }
    }
}
