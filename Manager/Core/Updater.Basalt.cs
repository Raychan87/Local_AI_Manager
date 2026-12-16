using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>Basalt installieren bzw. aktualisieren (nur NVIDIA Blackwell).</summary>
internal sealed partial class Updater
{
    /// <summary>
    /// Basalt aus dem GitHub-Release nach Tools\basalt. Danach:
    /// <list type="number">
    /// <item>cuBLAS 13 neben basalt.exe: aus der alten Version, sonst aus Tools\llama.cpp, sonst aus dem CUDA-Laufzeitpaket
    /// („cudart-…-cuda-13-x64“) des llama.cpp-Releases – so geht es auch ohne installiertes llama.cpp.</item>
    /// <item>Python-Umgebung .venv mit „uv sync“ (uv aus Tools\uv, Python von uv) im sichtbaren Fenster.</item>
    /// <item>„basalt doctor“ prüft alles; Fehler brechen ab.</item>
    /// </list>
    /// Bei einem Update bleibt .venv erhalten, die alte Version liegt danach in basalt_alt.
    /// </summary>
    private async Task BasaltAsync(SwapClient swap, bool install)
    {
        Release rel = await ReleaseAsync(Basalt.Repo) ?? throw new Exception(Lang.T("update.noReleaseFound"));
        string pattern = OperatingSystem.IsWindows() ? @"^basalt-.*-windows-x64\.zip$" : @"^basalt-.*-linux-x64\.tar\.gz$";
        var file = rel.Files.FirstOrDefault(d => Regex.IsMatch(d.Name, pattern));
        if (file.Url == null) throw new Exception(Lang.T("updater.noFileInRelease", OperatingSystem.IsWindows() ? "Windows" : "Linux", rel.Tag));
        string tmp = Extract(await LoadAsync(file.Url, file.Name, file.Size));
        string exeName = Platform.Exe("basalt");
        string? exe = Directory.GetFiles(tmp, exeName, SearchOption.AllDirectories)
                               .FirstOrDefault(f => Path.GetFileName(Path.GetDirectoryName(f)) == "bin");
        if (exe == null) throw new Exception(exeName + Lang.T("update.notInTheArchive"));
        string source = Path.GetDirectoryName(Path.GetDirectoryName(exe)!)!;   // Ordner über bin\

        if (!install)
        {
            ProgressInfo = Lang.T("update.unloadingTheModels");
            if (SwapClient.ProcessRunning()) await swap.UnloadAsync();
            await Task.Delay(2000);
        }
        string folder = Basalt.Folder, old = folder + "_alt";
        if (Directory.Exists(folder))
        {
            if (Directory.Exists(old)) Directory.Delete(old, true);
            Directory.Move(folder, old);
        }
        Directory.Move(source, folder);
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        if (Directory.Exists(Path.Combine(old, ".venv")))
            Directory.Move(Path.Combine(old, ".venv"), Path.Combine(folder, ".venv"));   // Umgebung behalten, uv sync gleicht sie an

        await BasaltCublasAsync(Path.Combine(old, "bin"));

        if (!File.Exists(Path.Combine(Paths.Uv, Platform.Exe("uv")))) await UvAsync();
        ProgressInfo = Lang.T("basalt.installingPython") + (OperatingSystem.IsWindows() ? Lang.T("update.consoleWindowAFew") : Lang.T("update.terminalWindowAFew"));
        int code = await BasaltSyncAsync(folder);
        if (code != 0) throw new Exception(Lang.T("update.theInstallationEndedWith", code) + (Directory.Exists(old) ? Lang.T("update.theOldStateIs") : ""));

        ProgressInfo = Lang.T("basalt.checking");
        (int doctor, string text) = await Basalt.DoctorAsync();
        ManagerLog.Info("basalt doctor: " + Regex.Replace(text, @"\s*\n\s*", " | "));
        if (doctor != 0) throw new Exception(Lang.T("basalt.doctorFailed", Basalt.DoctorErrors(text) is { Length: > 0 } e ? e : text));
        Directory.CreateDirectory(Basalt.ModelFolder);
    }

    /// <summary>cuBLAS 13 nach Tools\basalt\bin: aus oldBin, sonst aus Tools\llama.cpp, sonst aus dem llama.cpp-Release laden.</summary>
    private async Task BasaltCublasAsync(string oldBin)
    {
        string bin = Basalt.Bin;
        void CopyFrom(string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (string f in Directory.GetFiles(dir).Where(f => Basalt.IsCublasFile(Path.GetFileName(f))))
                File.Copy(f, Path.Combine(bin, Path.GetFileName(f)), true);
        }
        CopyFrom(oldBin);
        if (Basalt.CublasPresent()) return;
        CopyFrom(Paths.LlamaCpp);
        if (Basalt.CublasPresent()) return;

        // ohne llama.cpp: nur das CUDA-Laufzeitpaket des llama.cpp-Releases (enthält cuBLAS 13)
        ProgressInfo = Lang.T("basalt.loadingCublas");
        Release rel = await ReleaseAsync("ggml-org/llama.cpp") ?? throw new Exception(Lang.T("update.noReleaseFound"));
        string pattern = OperatingSystem.IsWindows() ? @"^cudart-.*win-cuda-13[\d.]*-x64\.zip$" : @"^cudart-.*ubuntu-cuda-13[\d.]*-x64\.tar\.gz$";
        if (!rel.Files.Any(d => Regex.IsMatch(d.Name, pattern)) && Regex.Match(rel.Text, @"\bb(\d{4,6})\b") is { Success: true } b
            && await ReleaseAsync("ggml-org/llama.cpp", "b" + b.Groups[1].Value) is Release build)
            rel = build;   // stabile Releases verweisen oft nur auf den Build mit den Dateien
        var cudart = rel.Files.Where(d => Regex.IsMatch(d.Name, pattern)).OrderByDescending(d => d.Name).FirstOrDefault();
        if (cudart.Url == null) throw new Exception(Lang.T("basalt.cublasMissing"));
        string tmp = Extract(await LoadAsync(cudart.Url, cudart.Name, cudart.Size));
        foreach (string f in Directory.GetFiles(tmp, "*", SearchOption.AllDirectories).Where(f => Basalt.IsCublasFile(Path.GetFileName(f))))
            File.Copy(f, Path.Combine(bin, Path.GetFileName(f)), true);
        Directory.Delete(tmp, true);
        if (!Basalt.CublasPresent()) throw new Exception(Lang.T("basalt.cublasMissing"));
    }

    /// <summary>„uv sync“ in Tools\basalt (Pakete laut uv.lock in .venv), bis zu drei Versuche, sichtbares Fenster.</summary>
    private static async Task<int> BasaltSyncAsync(string folder)
    {
        string python = Path.Combine(Paths.Uv, "python"), cache = Path.Combine(Paths.Uv, "cache");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(WorkFolder);
            string script = Path.Combine(WorkFolder, "basalt-install.cmd");
            string uv = Path.Combine(Paths.Uv, "uv.exe");
            await File.WriteAllTextAsync(script,
                "@echo off\r\nchcp 65001 >nul\r\n" +
                $"set \"UV_PYTHON_INSTALL_DIR={python}\"\r\n" +
                $"set \"UV_CACHE_DIR={cache}\"\r\n" +
                "set \"UV_PYTHON_PREFERENCE=only-managed\"\r\n" +
                $"cd /d \"{folder}\"\r\n" +
                "set tries=0\r\n:install\r\nset /a tries+=1\r\n" +
                $"\"{uv}\" sync && goto installed\r\n" +
                "if %tries% geq 3 goto error\r\n" +
                Lang.T("update.echoRNechoError") +
                "ping -n 6 127.0.0.1 >nul\r\ngoto install\r\n:installed\r\n" +
                "exit /b 0\r\n" +
                Lang.T("update.errorRNechoR"),
                new UTF8Encoding(false));
            int code = await Platform.TerminalAsync($"\"{script}\"", "Basalt-Installation", folder, Paths.Log("basalt-install.log"));
            try { File.Delete(script); } catch { }
            return code;
        }
        string uvLinux = Platform.Quote(Path.Combine(Paths.Uv, "uv"));
        return await Platform.TerminalAsync(
            "set -e\n" +
            $"export UV_PYTHON_INSTALL_DIR={Platform.Quote(python)}\n" +
            $"export UV_CACHE_DIR={Platform.Quote(cache)}\n" +
            "export UV_PYTHON_PREFERENCE=only-managed\n" +
            "for i in 1 2 3; do\n" +
            $"  {uvLinux} sync && break\n" +
            "  [ \"$i\" = 3 ] && exit 1\n" +
            Lang.T("update.echoEchoErrorWhile") +
            "done\n",
            "Basalt-Installation", folder, Paths.Log("basalt-install.log"));
    }
}
