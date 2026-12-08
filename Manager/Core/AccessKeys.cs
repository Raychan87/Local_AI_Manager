using System.Text;
using System.Text.Json;

namespace Local_AI_Manager;

/// <summary>
/// Zugangsschlüssel (LLAMA_SWAP_KEY, CIVITAI_TOKEN, HF_TOKEN).
/// Windows: Benutzer-Umgebungsvariablen (gelten auch für andere Programme und nach einem Neustart).
/// Linux: Datei Data/keys.json im Datenordner, nur für den eigenen Benutzer lesbar (Rechte 600). Beim Start
/// übernimmt der Manager die Schlüssel in seine Umgebung; llama-swap, Bild-MCP usw. erben sie.
/// In beiden Fällen gilt ein neuer Wert sofort auch für diesen Prozess.
/// </summary>
internal static class AccessKeys
{
    public static readonly string[] Names = { "LLAMA_SWAP_KEY", "CIVITAI_TOKEN", "HF_TOKEN" };

    private static string KeyFile => Path.Combine(Paths.Root, "Data", "keys.json");
    private static readonly object fileLock = new();

    /// <summary>Schlüssel lesen: Umgebung dieses Prozesses, dann der dauerhafte Speicher. null = nicht gesetzt.</summary>
    public static string? Read(string name)
    {
        string? w = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(w)) w = Stored(name);
        return string.IsNullOrWhiteSpace(w) ? null : w.Trim();
    }

    /// <summary>Schlüssel dauerhaft setzen (leer = löschen) und sofort für diesen Prozess.</summary>
    public static void Set(string name, string? val)
    {
        val = string.IsNullOrWhiteSpace(val) ? null : val.Trim();
        if (OperatingSystem.IsWindows())
            Environment.SetEnvironmentVariable(name, val, EnvironmentVariableTarget.User);
        else
            lock (fileLock)
            {
                Dictionary<string, string> all = ReadFile();
                if (val == null) all.Remove(name); else all[name] = val;
                WriteFile(all);
            }
        Environment.SetEnvironmentVariable(name, val);
    }

    /// <summary>Linux: gespeicherte Schlüssel in die Umgebung dieses Prozesses übernehmen (beim Start).</summary>
    public static void Load()
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var (name, val) in ReadFile())
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
                Environment.SetEnvironmentVariable(name, val);
    }

    private static string? Stored(string name)
    {
        if (OperatingSystem.IsWindows()) return Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
        lock (fileLock) return ReadFile().GetValueOrDefault(name);
    }

    private static Dictionary<string, string> ReadFile()
    {
        try
        {
            if (!File.Exists(KeyFile)) return new();
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(KeyFile)) ?? new();
        }
        catch { return new(); }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void WriteFile(Dictionary<string, string> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
        string tmp = KeyFile + ".tmp";
        // Datei gleich mit Rechten 600 anlegen, damit der Inhalt nie für andere lesbar ist
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create, Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        using (var fs = new FileStream(tmp, options))
        using (var w = new StreamWriter(fs, new UTF8Encoding(false)))
            w.Write(JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
        File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, KeyFile, true);
    }
}
