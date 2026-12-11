using System.Globalization;

namespace Local_AI_Chat;

/// <summary>
/// Alter der Browser-Engine (Windows: WebView2-Laufzeit) schätzen und vor veralteten Versionen warnen: Darin laufen die
/// Oberfläche und der Browser der KI, alte Versionen haben bekannte Sicherheitslücken. Anlass (belegt 11.12.2026): Auf dem
/// PC des Nutzers stand WebView2 seit Anfang 2024 auf 122, weil die Update-Aufgaben von Edge fehlten.
/// Schätzung ohne Netz: Bezug Edge 159 = 11.12.2026 (an dem Tag die aktuelle Version), etwa alle 4 Wochen eine neue Hauptversion.
/// </summary>
internal static class EngineCheck
{
    private const int ReferenceMajor = 159;
    private static readonly DateTime ReferenceDate = new(2026, 12, 11);
    private const double DaysPerMajor = 28;
    /// <summary>Ab so vielen Monaten gilt die Engine als veraltet (Entscheidung des Nutzers 11.12.2026: etwa ein Jahr).</summary>
    private const int WarnMonths = 12;

    /// <summary>Version der Engine (setzt das Fenster beim Start), z. B. „158.0.4370.61“; null = unbekannt (Linux).</summary>
    public static string? Version { get; set; }

    /// <summary>Geschätztes Alter in Monaten; null = Version unlesbar.</summary>
    public static int? AgeMonths(string version, DateTime today)
    {
        if (!int.TryParse(version.Split('.')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int major)) return null;
        double expected = ReferenceMajor + (today - ReferenceDate).TotalDays / DaysPerMajor;
        return Math.Max(0, (int)Math.Round((expected - major) * DaysPerMajor / 30.44));
    }

    /// <summary>Warntext, wenn die Engine veraltet ist; sonst null.</summary>
    public static string? Warning
    {
        get
        {
            if (Version == null || AgeMonths(Version, DateTime.Today) is not int months || months < WarnMonths) return null;
            return $"Die WebView2-Laufzeit ist veraltet (Version {Version}, etwa {months} Monate alt). Darin laufen der Chat und der Browser der KI – " +
                   "alte Versionen haben bekannte Sicherheitslücken. Aktualisieren: PowerShell als Administrator öffnen und diesen Befehl ausführen:";
        }
    }

    /// <summary>Befehl zum Aktualisieren der WebView2-Laufzeit (PowerShell als Administrator; so am 11.12.2026 auf dem PC des Nutzers gelungen).</summary>
    public const string UpdateCommand = "& \"C:\\Program Files (x86)\\Microsoft\\EdgeUpdate\\MicrosoftEdgeUpdate.exe\" /install " +
                                        "\"appguid={F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}&appname=Microsoft%20Edge%20WebView&needsadmin=true\"";
}
