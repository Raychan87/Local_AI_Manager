using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace Local_KI_Translate;

// Gemeinsame Klasse von Chat und Translate: beide haben je eine Kopie (nur Namespace, FileName und AppFolder verschieden).
// Änderungen bitte in beiden Dateien machen.

/// <summary>
/// Protokoll von Fehlern und Eckdaten in translate.log, neben manager.log im Ordner Data\Logs des LokalKI-Ordners:
/// Windows: der LokalKI-Ordner, in dem die exe liegt (nach oben gesucht, bis Manager\ und Config\ nebeneinander liegen);
/// Linux: der Datenordner des Managers (~/.config/Local_KI_Manager/settings.json, Schlüssel dataFolder).
/// Ohne LokalKI-Ordner (z. B. Translate auf einem zweiten PC): eigener Datenordner, …/Local_KI_Translate/Logs.
/// Geschrieben werden nur Fehler. Startzeile und Eckdaten (<see cref="Info"/>) bleiben im Speicher (die letzten 50 Zeilen)
/// und kommen erst mit dem nächsten Fehler als Vorgeschichte in die Datei – ohne Fehler bleibt sie unverändert.
/// Nie hinein: Chat-Inhalte, Prompts, übersetzte Texte, API-Keys. Gleiche Fehler werden höchstens alle 10 Minuten
/// geschrieben (dazwischen nur gezählt). Über 512 KB wird die Datei gekürzt (die zweite Hälfte bleibt).
/// </summary>
internal static class AppLog
{
    private const string FileName = "translate.log";
    private const string AppFolder = "Local_KI_Translate";
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(10);
    private const int BufferLines = 50;

    private static readonly object gate = new();
    private static readonly Dictionary<string, (DateTime Written, int Skipped)> recent = new();
    private static readonly Queue<string> buffer = new();   // Eckdaten bis zum nächsten Fehler
    private static string? startLine;                       // Startzeile, bis sie mit dem ersten Fehler geschrieben ist

    /// <summary>Volle Pfad der Protokolldatei.</summary>
    public static string FilePath { get; } = Path.Combine(FindFolder(), FileName);

    /// <summary>Programmstart: Version und System; dazu globale Fehlerfänger für Abstürze.</summary>
    public static void Start()
    {
        lock (gate) startLine = Stamp($"===== Start {AppInfo.Title}, {Environment.OSVersion.VersionString}, .NET {Environment.Version}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Crash("Absturz (nicht abgefangen)", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Crash("Fehler in einer Hintergrundaufgabe", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>Eckdaten, z. B. eine Modell-Anfrage (ohne Inhalt): nur im Speicher, bis ein Fehler kommt.</summary>
    public static void Info(string text)
    {
        lock (gate)
        {
            buffer.Enqueue(Stamp(text));
            while (buffer.Count > BufferLines) buffer.Dequeue();
        }
    }

    /// <summary>
    /// Abgefangener Fehler: Datei, Methode, Typ und Meldung. Abbrüche durch den Nutzer zählen nicht
    /// (OperationCanceledException ohne Zeitüberschreitung).
    /// </summary>
    public static void Error(Exception ex, [CallerMemberName] string member = "", [CallerFilePath] string file = "")
    {
        if (ex is OperationCanceledException && ex.InnerException is not TimeoutException) return;
        string where = Path.GetFileNameWithoutExtension(file) + "." + member;
        string text = Describe(ex);
        Repeated(where + "|" + text, $"Fehler in {where}: {text}");
    }

    /// <summary>Fehler mit eigenem Text (z. B. aus der Oberfläche), ebenfalls mit Wiederholungssperre.</summary>
    public static void Error(string text) => Repeated(text, "Fehler: " + text);

    /// <summary>Absturz oder Fehler ohne Fänger: mit Stack-Trace.</summary>
    public static void Crash(string what, Exception? ex) =>
        Write($"{what}: {(ex == null ? "unbekannter Fehler" : Describe(ex) + Environment.NewLine + ex.StackTrace)}");

    private static string Describe(Exception ex)
    {
        string text = $"{ex.GetType().Name}: {ex.Message}";
        if (ex.InnerException is Exception inner && inner.Message != ex.Message) text += $" ({inner.GetType().Name}: {inner.Message})";
        return text.ReplaceLineEndings(" ");
    }

    private static void Repeated(string key, string line)
    {
        lock (gate)
        {
            DateTime now = DateTime.Now;
            if (recent.TryGetValue(key, out var r) && now - r.Written < RepeatWindow)
            {
                recent[key] = (r.Written, r.Skipped + 1);
                return;
            }
            if (r.Skipped > 0) line += $" (in den 10 Minuten davor noch {r.Skipped}× aufgetreten)";
            recent[key] = (now, 0);
            if (recent.Count > 200) recent.Clear();   // nicht endlos wachsen
            Write(line);
        }
    }

    private static string Stamp(string text) => $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}";

    /// <summary>Fehler schreiben, davor Startzeile und gemerkte Eckdaten.</summary>
    private static void Write(string text)
    {
        try
        {
            lock (gate)
            {
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 512 * 1024)
                {
                    string[] lines = File.ReadAllLines(FilePath);
                    File.WriteAllLines(FilePath, lines.Skip(lines.Length / 2));
                }
                var toWrite = new List<string>();   // Vorgeschichte vor den Fehler
                if (startLine != null) toWrite.Add(startLine);
                toWrite.AddRange(buffer);
                toWrite.Add(Stamp(text));
                File.AppendAllLines(FilePath, toWrite);
                startLine = null;
                buffer.Clear();
            }
        }
        catch { }   // Protokoll darf das Programm nie stören
    }

    /// <summary>Data/Logs im LokalKI-Ordner, sonst der eigene Datenordner. Der Ordner wird angelegt.</summary>
    private static string FindFolder()
    {
        string? root = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && root == null; d = d.Parent)
                    if (Directory.Exists(Path.Combine(d.FullName, "Manager")) && Directory.Exists(Path.Combine(d.FullName, "Config")))
                        root = d.FullName;
            }
            else
            {
                string managerSettings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                                      "Local_KI_Manager", "settings.json");
                if (File.Exists(managerSettings) && JsonNode.Parse(File.ReadAllText(managerSettings))?["dataFolder"] is JsonValue v
                    && v.TryGetValue(out string? folder) && Directory.Exists(folder))
                    root = folder;
            }
        }
        catch { }
        string logs = root != null
            ? Path.Combine(root, "Data", "Logs")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolder, "Logs");
        try { Directory.CreateDirectory(logs); } catch { }
        return logs;
    }
}
