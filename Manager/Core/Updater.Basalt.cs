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
        // FFmpeg nur für Video: ein Fehler hier bricht die Installation nicht ab (Modelle-Fenster bietet „FFmpeg laden“)
        try { await BasaltFfmpegAsync(Path.Combine(old, "bin")); }
        catch (Exception ex) { ManagerLog.Info("Basalt: FFmpeg nicht geladen: " + ex.Message); }

        if (!File.Exists(Path.Combine(Paths.Uv, Platform.Exe("uv")))) await UvAsync();
        ProgressInfo = Lang.T("basalt.installingPython") + (OperatingSystem.IsWindows() ? Lang.T("update.consoleWindowAFew") : Lang.T("update.terminalWindowAFew"));
        int code = await BasaltSyncAsync(folder);
        if (code != 0) throw new Exception(Lang.T("update.theInstallationEndedWith", code) + (Directory.Exists(old) ? Lang.T("update.theOldStateIs") : ""));

        ProgressInfo = Lang.T("basalt.checking");
        (int doctor, string text) = await Basalt.DoctorAsync();
        ManagerLog.Info("basalt doctor: " + Regex.Replace(text, @"\s*\n\s*", " | "));
        if (doctor != 0) throw new Exception(Lang.T("basalt.doctorFailed", Basalt.DoctorErrors(text) is { Length: > 0 } e ? e : text));
        Directory.CreateDirectory(Basalt.ModelFolder);
        try { Basalt.SyncVideo(); } catch (Exception ex) { ManagerLog.Info("Basalt: metadata.video: " + ex.Message); }   // FFmpeg neu → Chat darf Videos schicken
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

    /// <summary>Repo der FFmpeg-Builds (Linux ohne FFmpeg im System: „lgpl-shared“ mit Bibliotheken).</summary>
    private const string FfmpegBuildsRepo = "FFmpeg-Builds/FFmpeg-Builds";

    /// <summary>Ordner mit den DLLs des ffmpeg-Werkzeugs (Tools\ffmpeg\bin, „full_build-shared“).</summary>
    private static string FfmpegToolBin => Path.Combine(Paths.Root, "Tools", "ffmpeg", "bin");

    private static bool HasAvformat(string dir) => Enumerable.Range(60, 4).Any(v => File.Exists(Path.Combine(dir,
        OperatingSystem.IsWindows() ? $"avformat-{v}.dll" : $"libavformat.so.{v}")));

    /// <summary>DLLs des ffmpeg-Werkzeugs nach Tools\basalt\bin (Basalt sucht neben basalt.exe, nicht in Tools\ffmpeg).</summary>
    private static void CopyFfmpegToBasalt()
    {
        if (!HasAvformat(FfmpegToolBin)) return;
        foreach (string f in Directory.GetFiles(FfmpegToolBin).Where(f => Basalt.IsFfmpegFile(Path.GetFileName(f))))
            File.Copy(f, Path.Combine(Basalt.Bin, Path.GetFileName(f)), true);
    }

    /// <summary>
    /// FFmpeg für Video neben basalt:
    /// <list type="bullet">
    /// <item>aus oldBin (alte Basalt-Version), sonst</item>
    /// <item>Windows: DLLs aus dem ffmpeg-Werkzeug; hat das keine (alte „essentials“-Fassung) oder fehlt es, wird das Werkzeug
    /// als „full_build-shared“ (neu) geladen – ein FFmpeg für Sticker und Basalt.</item>
    /// <item>Linux: FFmpeg aus dem System genügt (Basalt findet es selbst); sonst „lgpl-shared“ von FFmpeg-Builds nach Tools/basalt/bin.</item>
    /// </list>
    /// </summary>
    public async Task BasaltFfmpegAsync(string? oldBin = null)
    {
        string bin = Basalt.Bin;
        if (oldBin != null && Directory.Exists(oldBin))
            foreach (string f in Directory.GetFiles(oldBin).Where(f => Basalt.IsFfmpegFile(Path.GetFileName(f))))
                File.Copy(f, Path.Combine(bin, Path.GetFileName(f)), true);
        if (HasAvformat(bin)) return;

        if (OperatingSystem.IsWindows())
        {
            if (!HasAvformat(FfmpegToolBin))
            {
                ProgressInfo = Lang.T("basalt.loadingFfmpeg");
                await FfmpegAsync();   // kopiert selbst nach Tools\basalt\bin
            }
            ProgressInfo = Lang.T("basalt.installingFfmpeg");
            CopyFfmpegToBasalt();
            if (!HasAvformat(bin)) throw new Exception(Lang.T("basalt.ffmpegMissing"));
            return;
        }

        if (Basalt.FfmpegFolder() != null) return;   // Systempaket
        ProgressInfo = Lang.T("basalt.loadingFfmpeg");
        Release rel = await ReleaseAsync(FfmpegBuildsRepo) ?? throw new Exception(Lang.T("update.noReleaseFound"));
        const string pattern = @"^ffmpeg-n(\d+)\.(\d+)-latest-linux64-lgpl-shared-[\d.]+\.tar\.xz$";
        var file = rel.Files.Select(d => (d, m: Regex.Match(d.Name, pattern)))
                       .Where(x => x.m.Success && int.Parse(x.m.Groups[1].Value) is >= 6 and <= 9)
                       .OrderByDescending(x => int.Parse(x.m.Groups[1].Value)).ThenByDescending(x => int.Parse(x.m.Groups[2].Value))
                       .Select(x => x.d).FirstOrDefault();
        if (file.Url == null) throw new Exception(Lang.T("updater.noFileInRelease", "Linux", rel.Tag));
        string archive = await LoadAsync(file.Url, file.Name, file.Size);
        // .tar.xz kann .NET nicht selbst entpacken: tar des Systems
        string tmp = Path.Combine(WorkFolder, "ffmpeg-shared");
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        Directory.CreateDirectory(tmp);
        try
        {
            int code = await ProcessAsync("tar", $"-xJf {Platform.Quote(archive)} -C {Platform.Quote(tmp)}");
            File.Delete(archive);
            if (code != 0) throw new Exception("tar: " + code);
            ProgressInfo = Lang.T("basalt.installingFfmpeg");
            // File.Copy folgt symbolischen Links: libavformat.so.62 → Inhalt von libavformat.so.62.x.y
            foreach (string f in Directory.GetFiles(tmp, "*", SearchOption.AllDirectories).Where(f => Basalt.IsFfmpegFile(Path.GetFileName(f))))
                File.Copy(f, Path.Combine(bin, Path.GetFileName(f)), true);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        if (!HasAvformat(bin)) throw new Exception(Lang.T("basalt.ffmpegMissing"));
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
