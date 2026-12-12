using System.Text.Json;
using System.Text.Json.Nodes;

namespace Local_AI_Translate;

// Gleicher Inhalt in Chat/Core, Translate/Core und Manager/Core (nur der Namensraum ist anders) – alle drei Programme lesen
// und schreiben dieselbe Datei appearance.json. Änderungen bitte in allen drei Dateien machen.

/// <summary>Hell, Dunkel oder wie das System.</summary>
internal enum AppTheme { System, Light, Dark }

/// <summary>Form der Bedienelemente und Flächen: rund oder eckig.</summary>
internal enum AppShape { Round, Square }

/// <summary>Farbe als RGB (Kern ohne System.Drawing/Avalonia).</summary>
internal readonly record struct Rgb(byte R, byte G, byte B)
{
    public string Hex => $"#{R:X2}{G:X2}{B:X2}";
    public static Rgb Parse(string hex) => new(Convert.ToByte(hex.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16));
    /// <summary>Mischung: t = 0 → diese Farbe, t = 1 → <paramref name="other"/>.</summary>
    public Rgb Mix(Rgb other, double t) => new(
        (byte)Math.Round(R + (other.R - R) * t), (byte)Math.Round(G + (other.G - G) * t), (byte)Math.Round(B + (other.B - B) * t));
}

/// <summary>
/// Akzentfarben für ein Design (hell oder dunkel): Accent für Rahmen, Häkchen und Fokus, AccentDark als Fläche für
/// Hervorgehobenes (Hauptknopf, aktiver Reiter, Auswahl), AccentHover beim Überfahren, AccentLine für Rahmen auf Akzentflächen,
/// Link für Verweise, Soft für leichte Tönung (Deckkraft SoftAlpha über dem Hintergrund).
/// </summary>
internal sealed record AccentColors(Rgb Accent, Rgb AccentDark, Rgb AccentHover, Rgb AccentLine, Rgb Link, double SoftAlpha);

/// <summary>Ein fester Farbsatz: Name, Ton für das dunkle und für das helle Design.</summary>
internal sealed record AccentPreset(string Id, string Name, Rgb Dark, Rgb Light);

/// <summary>
/// Gemeinsames Aussehen aller Local-AI-Programme: Design (Hell/Dunkel/System) und Form (Rund/Eckig) in
/// %APPDATA%\Local_AI\Config\appearance.json, Linux ~/.config/Local_AI/Config/appearance.json. Ändert ein Programm die Einstellung,
/// übernehmen die anderen laufenden Programme sie über <see cref="Changed"/> (Dateibeobachtung).
/// </summary>
internal static class Appearance
{
    // ------------------------------------------------------------------ Maße der Form (Design-Regeln: docs/todo/project.md)

    /// <summary>Radius der Bedienelemente (Knöpfe, Felder, Auswahl, Listeneinträge, Reiter, Chips) bei 96 dpi.</summary>
    public const int RoundControlRadius = 6;
    /// <summary>Radius von Flächen (Gruppen, Listen, Dialoge, Karten, Menüs) bei 96 dpi.</summary>
    public const int RoundSurfaceRadius = 10;

    public static int ControlRadius => Shape == AppShape.Round ? RoundControlRadius : 0;
    public static int SurfaceRadius => Shape == AppShape.Round ? RoundSurfaceRadius : 0;

    // ------------------------------------------------------------------ Einstellung

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Local_AI", "Config", "appearance.json");

    public static AppTheme Theme { get; private set; } = AppTheme.System;
    public static AppShape Shape { get; private set; } = AppShape.Round;
    /// <summary>Akzent: Id eines Farbsatzes aus <see cref="Presets"/> oder <see cref="WindowsAccent"/>.</summary>
    public static string Accent { get; private set; } = DefaultAccent;

    /// <summary>Design oder Form haben sich geändert (auch durch ein anderes Programm). Kommt aus beliebigem Thread.</summary>
    public static event Action? Changed;

    private static FileSystemWatcher? watcher;
    private static System.Threading.Timer? debounce;
    private static readonly object Gate = new();

    /// <summary>
    /// Einstellung lesen. Gibt es die Datei noch nicht, gilt <paramref name="fallbackTheme"/> (das bisherige Design des
    /// Programms) und die Form „Rund“ – geschrieben wird erst beim Speichern.
    /// </summary>
    public static void Load(AppTheme fallbackTheme)
    {
        if (!TryRead(out AppTheme theme, out AppShape shape, out string accent)) { theme = fallbackTheme; shape = AppShape.Round; accent = DefaultAccent; }
        lock (Gate) { Theme = theme; Shape = shape; Accent = accent; }
    }

    /// <summary>Speichern und sofort übernehmen; die anderen Programme folgen über die Dateibeobachtung.</summary>
    public static void Save(AppTheme theme, AppShape shape, string accent)
    {
        accent = NormalizeAccent(accent);
        bool changed;
        lock (Gate)
        {
            changed = theme != Theme || shape != Shape || accent != Accent;
            Theme = theme;
            Shape = shape;
            Accent = accent;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var o = new JsonObject { ["theme"] = ThemeText(theme), ["shape"] = ShapeText(shape), ["accent"] = accent };
            File.WriteAllText(FilePath, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
        if (changed) Changed?.Invoke();
    }

    /// <summary>Datei beobachten (einmal beim Start aufrufen). Mehrere Ereignisse kurz hintereinander werden zusammengefasst.</summary>
    public static void Watch()
    {
        if (watcher != null) return;
        try
        {
            string folder = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(folder);
            debounce = new System.Threading.Timer(_ => Reload(), null, Timeout.Infinite, Timeout.Infinite);
            watcher = new FileSystemWatcher(folder, Path.GetFileName(FilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            FileSystemEventHandler handler = (_, _) => debounce.Change(200, Timeout.Infinite);
            watcher.Changed += handler;
            watcher.Created += handler;
            watcher.Renamed += (_, _) => debounce.Change(200, Timeout.Infinite);
            watcher.EnableRaisingEvents = true;
        }
        catch { watcher = null; }
    }

    private static void Reload()
    {
        if (!TryRead(out AppTheme theme, out AppShape shape, out string accent)) return;
        bool changed;
        lock (Gate)
        {
            changed = theme != Theme || shape != Shape || accent != Accent;
            Theme = theme;
            Shape = shape;
            Accent = accent;
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>
    /// Die Windows-Akzentfarbe hat sich geändert (das Fenster meldet das, z. B. über SystemEvents.UserPreferenceChanged):
    /// bei „Wie Windows“ <see cref="Changed"/> auslösen.
    /// </summary>
    public static void SystemAccentChanged()
    {
        if (Accent == WindowsAccent) Changed?.Invoke();
    }

    private static bool TryRead(out AppTheme theme, out AppShape shape, out string accent)
    {
        theme = AppTheme.System;
        shape = AppShape.Round;
        accent = DefaultAccent;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(FilePath)) return false;
                JsonNode? o = JsonNode.Parse(File.ReadAllText(FilePath));
                theme = ParseTheme(o?["theme"]?.GetValue<string>());
                shape = ParseShape(o?["shape"]?.GetValue<string>());
                accent = NormalizeAccent(o?["accent"]?.GetValue<string>());
                return true;
            }
            catch (IOException) { Thread.Sleep(50); }   // ein anderes Programm schreibt gerade
            catch { return false; }
        }
        return false;
    }

    // ------------------------------------------------------------------ Akzentfarbe

    public const string WindowsAccent = "windows";
    public const string DefaultAccent = "purple";

    /// <summary>Die zehn festen Farbsätze; der erste (Lila) ist die Vorgabe. Dunkel: hell genug auf dunklem Grund, Hell: kräftig genug auf Weiß.</summary>
    public static readonly AccentPreset[] Presets =
    {
        new("purple", Lang.T("accent.purple"), Rgb.Parse("#A66BFF"), Rgb.Parse("#7B3FE4")),
        new("indigo", Lang.T("accent.indigo"), Rgb.Parse("#8E8CFF"), Rgb.Parse("#4F46E5")),
        new("blue", Lang.T("accent.blue"), Rgb.Parse("#5FA8FF"), Rgb.Parse("#1D66C8")),
        new("teal", Lang.T("accent.teal"), Rgb.Parse("#33C3C3"), Rgb.Parse("#0E7C84")),
        new("green", Lang.T("accent.green"), Rgb.Parse("#55C98F"), Rgb.Parse("#1B7D4D")),
        new("gold", Lang.T("accent.gold"), Rgb.Parse("#E4B440"), Rgb.Parse("#8F6000")),
        new("orange", Lang.T("accent.orange"), Rgb.Parse("#FF9550"), Rgb.Parse("#C0520A")),
        new("pink", Lang.T("accent.pink"), Rgb.Parse("#FF7DB8"), Rgb.Parse("#C02F78")),
        new("berry", Lang.T("accent.berry"), Rgb.Parse("#DC72E6"), Rgb.Parse("#9E2499")),
        new("graphite", Lang.T("accent.graphite"), Rgb.Parse("#ABA6B6"), Rgb.Parse("#57515F")),
    };

    /// <summary>„Wie Windows“ gibt es nur unter Windows; unter Linux gilt dann Lila.</summary>
    public static bool WindowsAccentAvailable => OperatingSystem.IsWindows();

    private static string NormalizeAccent(string? id) =>
        id == WindowsAccent || Presets.Any(p => p.Id == id) ? id! : DefaultAccent;

    // Hintergründe, mit denen die Flächenfarben gemischt werden (wie Background/Surface der Programme)
    private static readonly Rgb DarkBase = Rgb.Parse("#1C1A22"), LightBase = Rgb.Parse("#FFFFFF");
    private static readonly Rgb White = new(255, 255, 255), Black = new(0, 0, 0);

    /// <summary>Akzentfarben für das dunkle bzw. helle Design; <paramref name="accentId"/> = Farbsatz oder „windows“, null = Einstellung.</summary>
    public static AccentColors AccentFor(bool dark, string? accentId = null)
    {
        Rgb a = BaseAccent(dark, accentId);
        return dark
            ? new AccentColors(a, DarkBase.Mix(a, 0.33), DarkBase.Mix(a, 0.46), DarkBase.Mix(a, 0.56), a.Mix(White, 0.35), 0.12)
            : new AccentColors(a, LightBase.Mix(a, 0.17), LightBase.Mix(a, 0.27), LightBase.Mix(a, 0.55), a.Mix(Black, 0.12), 0.10);
    }

    /// <summary>Grundton des Akzents: Farbsatz oder die Windows-Akzentfarbe (dunkel: hellere Stufe, hell: dunklere Stufe).</summary>
    public static Rgb BaseAccent(bool dark, string? accentId = null)
    {
        string id = accentId ?? Accent;
        if (id == WindowsAccent && ReadWindowsAccent(dark) is Rgb w) return w;
        AccentPreset p = Presets.FirstOrDefault(x => x.Id == id) ?? Presets[0];
        return dark ? p.Dark : p.Light;
    }

    /// <summary>
    /// Windows-Akzentfarbe aus HKCU\…\Explorer\Accent\AccentPalette (8 Farben RGBA: Light3, Light2, Light1, Akzent, Dark1,
    /// Dark2, Dark3, –). Wie Windows selbst: im dunklen Design Light2, im hellen Dark1. null = nicht lesbar.
    /// </summary>
    private static Rgb? ReadWindowsAccent(bool dark)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (key?.GetValue("AccentPalette") is byte[] palette && palette.Length >= 32)
            {
                int i = (dark ? 1 : 4) * 4;
                return new Rgb(palette[i], palette[i + 1], palette[i + 2]);
            }
        }
        catch { }
        return null;
    }

    // ------------------------------------------------------------------ Text ↔ Wert (JSON und Oberfläche des Chats)

    public static string ThemeText(AppTheme t) => t switch { AppTheme.Light => "light", AppTheme.Dark => "dark", _ => "system" };
    public static string ShapeText(AppShape s) => s == AppShape.Square ? "square" : "round";
    public static AppTheme ParseTheme(string? t) => t switch { "light" => AppTheme.Light, "dark" => AppTheme.Dark, _ => AppTheme.System };
    public static AppShape ParseShape(string? s) => s == "square" ? AppShape.Square : AppShape.Round;
}
