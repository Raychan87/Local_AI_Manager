using System.Diagnostics;

namespace Local_AI_Chat;

/// <summary>
/// Dauer der Startschritte (Diagnose „Chat startet langsam“, 08.12.2026): Zeitpunkte seit dem Prozessstart sammeln und,
/// wenn der Start länger als <see cref="Threshold"/> dauert, als eine Zeile in chat.log schreiben. Schnelle Starts
/// schreiben nichts (Protokoll nur bei Problemen).
/// </summary>
internal static class StartupTimes
{
    private static readonly TimeSpan Threshold = TimeSpan.FromSeconds(3);
    private static readonly object gate = new();
    private static readonly List<(string Step, TimeSpan At)> marks = new();
    private static bool done;

    private static TimeSpan SinceStart()
    {
        try { return DateTime.Now - Process.GetCurrentProcess().StartTime; }
        catch { return TimeSpan.Zero; }
    }

    /// <summary>Schritt fertig (Zeitpunkt seit dem Prozessstart merken).</summary>
    public static void Mark(string step)
    {
        lock (gate) if (!done) marks.Add((step, SinceStart()));
    }

    private static string? detail;

    /// <summary>Zusatzangabe (z. B. Zeiten der Seite selbst), kommt hinten an die Zeile.</summary>
    public static void Detail(string text)
    {
        lock (gate) if (!done) detail = text;
    }

    /// <summary>Start fertig (Modelle in der Oberfläche): bei langsamem Start eine Zeile ins Protokoll.</summary>
    public static void Finish()
    {
        string line;
        lock (gate)
        {
            if (done) return;
            done = true;
            TimeSpan total = SinceStart();
            if (total < Threshold) return;
            var parts = new List<string>();
            TimeSpan previous = TimeSpan.Zero;
            foreach (var (step, at) in marks)
            {
                parts.Add($"{step} {(at - previous).TotalSeconds:0.0} s");
                previous = at;
            }
            parts.Add($"Rest {(total - previous).TotalSeconds:0.0} s");
            line = $"Start dauerte {total.TotalSeconds:0.0} s: " + string.Join(", ", parts) + (detail != null ? " | " + detail : "");
        }
        AppLog.Slow(line);
    }
}
