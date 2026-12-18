using System.Diagnostics;

namespace Local_AI_Chat;

/// <summary>
/// „In VS Code öffnen“ (Rechtsklick auf ein Projekt, Nutzer 18.12.2026): nur wenn VS Code installiert ist.
/// Liegt im Projektordner eine .code-workspace, wird sie geöffnet, sonst der Ordner.
/// </summary>
internal static class VsCode
{
    private static readonly Lazy<string?> exe = new(Find);

    /// <summary>Programmdatei von VS Code oder null, wenn nicht installiert (einmal je Start gesucht).</summary>
    public static string? Exe => exe.Value;

    private static string? Find()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Standardorte (Benutzer- und Systeminstallation), dann „code.cmd“ im PATH (…\Microsoft VS Code\bin)
                foreach (var root in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
                {
                    string baseDir = Environment.GetFolderPath(root);
                    if (baseDir.Length == 0) continue;
                    string candidate = root == Environment.SpecialFolder.LocalApplicationData
                        ? Path.Combine(baseDir, "Programs", "Microsoft VS Code", "Code.exe")
                        : Path.Combine(baseDir, "Microsoft VS Code", "Code.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                foreach (string dir in PathDirs())
                    if (File.Exists(Path.Combine(dir, "code.cmd")) && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(dir)) is string parent
                        && File.Exists(Path.Combine(parent, "Code.exe")))
                        return Path.Combine(parent, "Code.exe");
                return null;
            }
            // Linux (ungetestet): „code“ im PATH, sonst übliche Orte (deb/rpm, Snap)
            foreach (string dir in PathDirs())
                if (File.Exists(Path.Combine(dir, "code"))) return Path.Combine(dir, "code");
            foreach (string candidate in new[] { "/usr/bin/code", "/snap/bin/code", "/usr/share/code/bin/code" })
                if (File.Exists(candidate)) return candidate;
        }
        catch (Exception ex) { AppLog.Error(ex); }
        return null;
    }

    private static IEnumerable<string> PathDirs() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Was geöffnet wird: .code-workspace im Ordner (bei mehreren die mit dem Projekt- bzw. Ordnernamen, sonst die erste), sonst der Ordner.</summary>
    public static string Target(string folder, string projectName)
    {
        try
        {
            var files = Directory.GetFiles(folder, "*.code-workspace").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            if (files.Count == 0) return folder;
            string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
            return files.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(projectName, StringComparison.OrdinalIgnoreCase))
                ?? files.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(folderName, StringComparison.OrdinalIgnoreCase))
                ?? files[0];
        }
        catch (Exception ex) { AppLog.Error(ex); return folder; }
    }

    /// <summary>VS Code mit Ordner oder Workspace starten; false, wenn nicht installiert oder der Start scheitert.</summary>
    public static bool Open(string target)
    {
        if (Exe is not string program) return false;
        try
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(target) ?? "" };
            start.ArgumentList.Add(target);
            Process.Start(start)?.Dispose();
            return true;
        }
        catch (Exception ex) { AppLog.Error(ex); return false; }
    }
}
