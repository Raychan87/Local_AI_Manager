namespace Local_KI_Manager;

/// <summary>
/// Kurzes Protokoll des Managers in Data/Logs/manager.log: Startablauf und Entscheidungen rund um llama-swap
/// (gestartet, übersprungen, hängender Prozess beendet …). Hilft, wenn llama-swap.log gar nicht erst entsteht.
/// Wird über 512 KB gekürzt (die zweite Hälfte bleibt).
/// </summary>
internal static class ManagerLog
{
    private static readonly object gate = new();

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
                File.AppendAllText(file, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
