using System.Reflection;

namespace Local_KI_Manager;

/// <summary>
/// Eingebaute Vorlagen (config.vorlage*.yaml) und Startskripte (strata-serve, tabby-serve.py) in den Datenordner schreiben.
/// Ohne sie kann der Manager keine config.yaml anlegen – llama-swap startet dann nicht (z. B. wenn neben der exe nur
/// die exe liegt und nicht der Inhalt des Repos). Fehlende Dateien werden immer angelegt; vorhandene nur erneuert,
/// wenn der Datenordner kein Git-Arbeitsordner ist (dort gehören sie zum Repo) und sich der Inhalt unterscheidet.
/// config.yaml selbst wird nie angefasst.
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
            if (OperatingSystem.IsWindows() ? rel.EndsWith(".sh") || rel.Contains(".linux.") : rel.EndsWith(".ps1") || rel.EndsWith("config.vorlage.yaml"))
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
                File.WriteAllBytes(target, content);
                if (!OperatingSystem.IsWindows() && target.EndsWith(".sh", StringComparison.Ordinal))
                    File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                                 | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                ManagerLog.Write("Vorlage angelegt bzw. erneuert: " + rel);
            }
            catch (Exception ex) { ManagerLog.Write($"Vorlage {rel} nicht geschrieben: {ex.Message}"); }
        }
    }
}
