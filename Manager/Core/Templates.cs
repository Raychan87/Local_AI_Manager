using System.Reflection;

namespace Local_AI_Manager;

/// <summary>
/// Eingebaute Vorlagen (config.vorlage*.yaml), Startskripte (strata-serve, tabby-serve.py) und den Bild-MCP (ComfyUI-MCP)
/// in den Datenordner schreiben. So reicht es, die exe zu tauschen. Fehlende Dateien werden immer angelegt; vorhandene nur
/// erneuert, wenn der Datenordner kein Git-Arbeitsordner ist (dort gehören sie zum Repo) und sich der Inhalt unterscheidet.
/// Eigene Dateien (Figuren, Extras, *.local.json) sind nicht eingebaut und bleiben unberührt; eine ersetzte Datei des
/// Bild-MCP wird vorher nach Data\Backup gesichert. config.yaml selbst wird nie angefasst.
/// </summary>
internal static class Templates
{
    private const string Prefix = "template/";

    public static void Restore()
    {
        Assembly a = typeof(Templates).Assembly;
        bool repo = Directory.Exists(Path.Combine(Paths.Root, ".git"));
        foreach (string name in a.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            string rel = name[Prefix.Length..];
            // nur, was zu diesem System gehört
            if (OperatingSystem.IsWindows() ? rel.EndsWith(".sh") || rel.Contains(".linux.")
                : rel.EndsWith(".ps1") || rel.EndsWith(".bat") || rel.EndsWith("config.vorlage.yaml"))
                continue;
            try
            {
                using Stream s = a.GetManifestResourceStream(name)!;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                byte[] content = ms.ToArray();
                string target = Path.Combine(Paths.Root, rel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(target) && (repo || File.ReadAllBytes(target).AsSpan().SequenceEqual(content))) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (rel.StartsWith("ComfyUI-MCP/", StringComparison.Ordinal) && File.Exists(target))
                {
                    string backup = Path.Combine(Paths.Root, "Data", "Backup", rel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(target, backup, true);
                }
                File.WriteAllBytes(target, content);
                if (!OperatingSystem.IsWindows() && target.EndsWith(".sh", StringComparison.Ordinal))
                    File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                                 | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                ManagerLog.Info("Eingebaute Datei angelegt bzw. erneuert: " + rel);
            }
            catch (Exception ex) { ManagerLog.Write($"Eingebaute Datei {rel} nicht geschrieben: {ex.Message}"); }
        }
    }
}
