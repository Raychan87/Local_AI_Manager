namespace Local_AI_Manager;

/// <summary>
/// Kurzes Protokoll des Managers in Data/Logs/manager.log: nur Warnungen und Fehler rund um llama-swap, Vorlagen,
/// Updates (llama-swap startet nicht, hängender Prozess, Port belegt …). Hilft, wenn llama-swap.log gar nicht erst entsteht.
/// Normale Abläufe (<see cref="Info"/>) bleiben nur im Speicher: die Startzeile und die letzten 50 Zeilen. Erst eine
/// Warnung oder ein Fehler (<see cref="Write"/>) schreibt sie als Vorgeschichte vor die Meldung. Dazu kommen Änderungen,
/// die sich sonst nicht nachvollziehen lassen (<see cref="Event"/>: Modell eingetragen/entfernt, Dateien in den Papierkorb).
/// Ohne Probleme und Änderungen bleibt die Datei unverändert. Wird über 512 KB gekürzt (die zweite Hälfte bleibt).
/// </summary>
internal static class ManagerLog
{
    private const int BufferLines = 50;
    private static readonly object gate = new();
    private static readonly Queue<string> buffer = new();
    private static string? startLine;   // Startzeile, bis sie mit der ersten Meldung geschrieben ist

    /// <summary>Startzeile (Version, Ordner, Hardware): kommt vor die erste Meldung dieses Laufs.</summary>
    public static void Start(string text)
    {
        lock (gate) { startLine = Stamp(text); buffer.Clear(); }
    }

    /// <summary>Normaler Ablauf: nur im Speicher, bis eine Warnung oder ein Fehler kommt.</summary>
    public static void Info(string text)
    {
        lock (gate)
        {
            buffer.Enqueue(Stamp(text));
            while (buffer.Count > BufferLines) buffer.Dequeue();
        }
    }

    /// <summary>Änderung, die belegbar bleiben soll (z. B. Eintrag in config.yaml entfernt): sofort schreiben wie <see cref="Write"/>.</summary>
    public static void Event(string text) => Write(text);

    /// <summary>Warnung oder Fehler: sofort schreiben, davor die Startzeile und die gemerkten Abläufe.</summary>
    public static void Write(string text)
    {
        try
        {
            lock (gate)
            {
                string file = Paths.Log("manager.log");
                var info = new FileInfo(file);
                if (info.Exists && info.Length > 512 * 1024)
                {
                    string[] lines = File.ReadAllLines(file);
                    File.WriteAllLines(file, lines.Skip(lines.Length / 2));
                }
                var toWrite = new List<string>();
                if (startLine != null) toWrite.Add(startLine);
                toWrite.AddRange(buffer);
                toWrite.Add(Stamp(text));
                File.AppendAllLines(file, toWrite);
                startLine = null;
                buffer.Clear();
            }
        }
        catch { }
    }

    private static string Stamp(string text) => $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}";
}
