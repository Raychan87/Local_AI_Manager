using System.Diagnostics;

namespace Local_AI_Manager;

/// <summary>
/// Eigene ComfyUI-Knoten: die Dateien liegen in ComfyUI-MCP\custom_nodes (im Repo), in
/// Tools\ComfyUI\ComfyUI\custom_nodes steht nur eine Verknüpfung (Windows: Junction, keine Adminrechte nötig;
/// Linux: symbolischer Link).
/// Wird bei jedem Start geprüft – so stimmt die Verknüpfung auch nach dem Verschieben oder Kopieren des Local_AI-Ordners.
/// Ein echter Ordner gleichen Namens (Kopie) wird nicht angefasst, nur gemeldet.
/// </summary>
internal static class CustomNodes
{
    /// <summary>Gibt Hinweise zurück (leer = alles in Ordnung).</summary>
    public static List<string> Check()
    {
        var hints = new List<string>();
        string source = Path.Combine(Paths.Mcp, "custom_nodes");
        string target = Path.Combine(Paths.ComfyUI, "ComfyUI", "custom_nodes");
        if (!Directory.Exists(source) || !Directory.Exists(target)) return hints;

        foreach (string nodes in Directory.GetDirectories(source))
        {
            string name = Path.GetFileName(nodes);
            if (name.StartsWith("__", StringComparison.Ordinal)) continue;
            string link = Path.Combine(target, name);
            try
            {
                var info = new DirectoryInfo(link);
                if (info.Exists && info.LinkTarget != null)
                {
                    if (string.Equals(Path.GetFullPath(info.LinkTarget, target).TrimEnd('\\', '/'), nodes.TrimEnd('\\', '/'),
                                      OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        continue;   // stimmt
                    // zeigt auf den alten Ort: nur die Verknüpfung entfernen
                    if (OperatingSystem.IsWindows()) Run($"rmdir \"{link}\"");
                    else info.Delete();
                }
                else if (info.Exists)
                {
                    hints.Add($"{name}: in ComfyUI liegt eine Kopie statt einer Verknüpfung – Änderungen in ComfyUI-MCP kommen dort nicht an.");
                    continue;
                }
                if (OperatingSystem.IsWindows()) Run($"mklink /J \"{link}\" \"{nodes}\"");
                else Directory.CreateSymbolicLink(link, nodes);
                if (!Directory.Exists(link)) hints.Add($"{name}: Verknüpfung nach ComfyUI konnte nicht angelegt werden.");
            }
            catch (Exception ex)
            {
                hints.Add($"{name}: {ex.Message}");
            }
        }
        return hints;
    }

    private static void Run(string command)
    {
        using Process? p = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        p?.WaitForExit(10000);
    }
}
