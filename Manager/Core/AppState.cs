namespace Local_AI_Manager;

/// <summary>Farbe der Status-LED im Tray-Symbol.</summary>
internal enum Led { Red, Yellow, Green, Blue }

/// <summary>Momentaufnahme aller Anzeigen, wird alle 1,5 s neu erstellt.</summary>
internal sealed class AppState
{
    public bool SwapRunning;
    public bool SwapStarting;
    public bool KeyMissing;
    public List<RunningModel> Models = new();
    public bool SwapRestartPending;        // neue/geänderte Modelle: Neustart von llama-swap wartet, bis nichts mehr läuft
    public string? SwapRestartWaitingFor;  // z. B. „Bild in Arbeit“, „ComfyUI geladen“

    public double RamUsedGb, RamTotalGb;
    public double? CpuPercent;
    public GpuInfo? Gpu;
    public SensorReading Sensors = SensorReading.Empty;   // Prozessor, NPU, Grafik anderer Hersteller (z. B. Radeon 860M)
    public bool GpuMissing;

    public bool ComfyLoaded;
    public ComfyState? Comfy;
    public McpState? Mcp;

    public bool ComfyMissing;              // ComfyUI (optional) nicht installiert
    public List<string> Hidden = new();   // Modelle, die llama-swap wegen fehlender Teile nicht anbietet

    public bool McpServiceRunning;        // Bild-MCP als Dauerdienst (Port 9294)
    public bool McpServiceReady;
    public string? McpServiceError;
    /// <summary>SearXNG (Suchdienst für den Chat): Prozess läuft, antwortet, letzter Fehler.</summary>
    public bool SearchRunning, SearchReady;
    public string? SearchError;
    public bool McpMissing;               // Linux: Bild-MCP (ComfyUI-MCP) noch nicht eingerichtet

    public List<ModelEntry>? ModelList;   // Modelle für die Auswahl im Statusfenster (null = diesmal nicht abgefragt)

    public TextLive? TextLive;          // Anfrage läuft gerade
    public TextLast? TextLast;      // zuletzt abgeschlossene Anfrage
    public bool TokenUnavailable;

    public IReadOnlyList<VersionRow> Versions = Array.Empty<VersionRow>();
    public IReadOnlyList<ProgramRow> Programs = Array.Empty<ProgramRow>();   // eigene Programme mit neuer Version aus dem Release
    public string? ProgramsError;
    public Tool? UpdateRunning;
    public string? UpdateText;
    public DateTime VersionsChecked;

    public DateTime ToTime = DateTime.Now;
    public Led Led;

    public RunningModel? ComfyModel => Models.FirstOrDefault(m => m.Id == "comfyui_auto");

    public Led DetermineLed()
    {
        if (UpdateRunning != null) return Led.Yellow;
        if (!SwapRunning) return SwapStarting ? Led.Yellow : Led.Red;
        if (Models.Any(m => m.Switching)) return Led.Yellow;
        if (Comfy is { Computing: true } || Comfy is { Queued: > 0 } || Mcp is { Running: true }) return Led.Blue;
        return Led.Green;
    }

    public string ShortText()
    {
        string t;
        if (UpdateRunning != null) t = "Update: " + (UpdateText ?? "läuft …");
        else if (!SwapRunning) t = SwapStarting ? "startet …" : "aus";
        else if (Models.FirstOrDefault(m => m.Switching) is RunningModel w) t = $"{w.DisplayName} {w.StatusText}";
        else if (Comfy is { Computing: true } c)
        {
            string recipe = Mcp is { Running: true } ? Mcp.Recipe + " " : "";
            t = c.Step is int sx && c.Max is int mx ? $"Bild {recipe}{sx}/{mx}" : $"Bild {recipe}wird berechnet";
        }
        else if (Mcp is { Running: true }) t = $"Bild {Mcp.Recipe} wird vorbereitet";
        else if (TextLive is TextLive l)
            t = l.Phase == "Antwort"
                ? $"{l.Model} schreibt" + (l.TokS is double ts ? $" ({ts:0.0} Token/s)" : "")
                : $"{l.Model} liest den Prompt";
        else if (Models.Count == 0) t = "bereit, kein Modell geladen";
        else t = "bereit: " + string.Join(", ", Models.Select(m => m.DisplayName));
        t = "Local AI Manager – " + t;
        return t.Length > 120 ? t[..117] + "…" : t;
    }
}

internal static class TimeText
{
    public static string Duration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours}:{d.Minutes:00}:{d.Seconds:00}" : $"{(int)d.TotalMinutes}:{d.Seconds:00}";

    public static string Ago(DateTime t)
    {
        TimeSpan d = DateTime.Now - t;
        if (d.TotalSeconds < 60) return $"vor {Math.Max(0, (int)d.TotalSeconds)} s";
        if (d.TotalMinutes < 60) return $"vor {(int)d.TotalMinutes} min";
        if (d.TotalHours < 24) return $"vor {(int)d.TotalHours} h";
        return t.ToString("dd.MM. HH:mm");
    }
}
