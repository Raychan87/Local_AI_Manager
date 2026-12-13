using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

// Gemeinsame Klasse von Chat und Translate: beide haben je eine Kopie (nur Namespace, FileName und AppFolder verschieden).
// Änderungen bitte in beiden Dateien machen.

/// <summary>
/// Protokoll von Fehlern und Eckdaten in chat.log, neben manager.log im Ordner Data\Logs des Local_AI-Ordners:
/// Windows: der Local_AI-Ordner, in dem die exe liegt (nach oben gesucht, bis Config\ und daneben Manager\ oder
/// Local_AI_Manager.exe liegen), sonst wie unter Linux der Ordner aus der settings.json des Managers
/// (%APPDATA%\Local_AI\Manager bzw. ~/.config/Local_AI/Manager, Schlüssel dataFolder).
/// Ohne Local_AI-Ordner (z. B. Chat auf einem zweiten PC): eigener Ordner %APPDATA%\Local_AI\Chat\Logs (Linux ~/.config/Local_AI/Chat/Logs).
/// Geschrieben werden nur Fehler. Startzeile und Eckdaten (<see cref="Info"/>) bleiben im Speicher (die letzten 50 Zeilen)
/// und kommen erst mit dem nächsten Fehler als Vorgeschichte in die Datei – ohne Fehler bleibt sie unverändert.
/// Nie hinein: Chat-Inhalte, Prompts, übersetzte Texte, API-Keys. Gleiche Fehler werden höchstens alle 10 Minuten
/// geschrieben (dazwischen nur gezählt). Über 512 KB wird die Datei gekürzt (die zweite Hälfte bleibt).
/// </summary>
internal static class AppLog
{
    private const string FileName = "chat.log";
    private const string AppFolder = "Chat";   // in %APPDATA%\Local_AI (Linux ~/.config/Local_AI)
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
        lock (gate) startLine = Stamp($"===== Start {AppInfo.Title}, {Environment.OSVersion.VersionString}, .NET {Environment.Version}, exe in {AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)}, Protokoll {FilePath}");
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

    /// <summary>Kein Fehler, aber ein Problem (z. B. langsamer Start): wird wie ein Fehler geschrieben, samt Vorgeschichte.</summary>
    public static void Slow(string text) => Write("Langsam: " + text);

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

    /// <summary>Data/Logs im Local_AI-Ordner, sonst der eigene Datenordner. Der Ordner wird angelegt.</summary>
    private static string FindFolder()
    {
        string? root = FindRoot();
        string logs = root != null
            ? Path.Combine(root, "Data", "Logs")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Local_AI", AppFolder, "Logs");
        try { Directory.CreateDirectory(logs); } catch { }
        return logs;
    }

    /// <summary>Local-AI-Ordner (mit Config, Tools, Data) auf diesem Rechner; null = keiner (z. B. Notebook nur mit der exe).</summary>
    public static string? FindRoot()
    {
        string? root = null;
        try
        {
            // Windows: Ordner Config und daneben Ordner Manager (Quellcode) oder Local_AI_Manager.exe (nur die exe kopiert)
            if (OperatingSystem.IsWindows())
                for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && root == null; d = d.Parent)
                    if (Directory.Exists(Path.Combine(d.FullName, "Config"))
                        && (Directory.Exists(Path.Combine(d.FullName, "Manager")) || File.Exists(Path.Combine(d.FullName, "Local_AI_Manager.exe"))))
                        root = d.FullName;
            // sonst (und unter Linux immer): Ordner, den der Manager in seine settings.json schreibt
            if (root == null)
            {
                string managerSettings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                                      "Local_AI", "Manager", "settings.json");
                if (File.Exists(managerSettings) && JsonNode.Parse(File.ReadAllText(managerSettings))?["dataFolder"] is JsonValue v
                    && v.TryGetValue(out string? folder) && Directory.Exists(folder))
                    root = folder;
            }
        }
        catch { }
        return root;
    }
}
