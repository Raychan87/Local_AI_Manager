using System.Diagnostics;

namespace Local_AI_Manager;

/// <summary>
/// Alte Version (…_alt), die ein Update hinterlassen hat, zurückspielen. Die aktuelle Version wird dabei gelöscht.
/// ComfyUI: nur Programm und Python werden getauscht, Modelle und eigene Daten der aktuellen Installation bleiben.
/// exllamav3: die Python-Umgebung (venv) wird übernommen und an den alten Quelltext angepasst.
/// </summary>
internal sealed partial class Updater
{
    /// <summary>Endung, unter der die aktuelle Version bis zum Löschen beiseiteliegt.</summary>
    private const string AsideSuffix = "_weg";

    /// <summary>Alte Version, die sich zurückspielen lässt (Datei bzw. Ordner), sonst null. ComfyUI: der jüngste ComfyUI_alt_… mit Programm.</summary>
    public static string? RollbackSource(Tool w)
    {
        try
        {
            switch (w)
            {
                case Tool.LlamaSwap:
                    string exe = SwapClient.Exe + ".alt";
                    return File.Exists(exe) ? exe : null;
                case Tool.LlamaCpp:
                    string llama = Paths.LlamaCpp + "_alt";
                    return File.Exists(Path.Combine(llama, Platform.Exe("llama-server"))) ? llama : null;
                case Tool.Ffmpeg:
                    if (!Installable(w)) return null;
                    string ffmpeg = Path.Combine(ToolsFolder, "ffmpeg_alt");
                    return File.Exists(Path.Combine(ffmpeg, "bin", "ffmpeg.exe")) ? ffmpeg : null;
                case Tool.ExLlama:
                    string tabby = Paths.TabbyApi + "_alt";
                    return File.Exists(Path.Combine(tabby, "main.py")) ? tabby : null;
                case Tool.ComfyUI:
                    return OldVersions(w).LastOrDefault(d => File.Exists(Path.Combine(d, "ComfyUI", "main.py")));
                case Tool.SearXng:
                    string searx = SearXng.Folder + "_alt";
                    return File.Exists(Path.Combine(searx, "searx", "webapp.py")) ? searx : null;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Version der alten Version (exllamav3: die Version, die der alte TabbyAPI-Quelltext vorgibt). null = unbekannt.</summary>
    private static async Task<string?> PreviousVersionAsync(Tool w, string source)
    {
        try
        {
            switch (w)
            {
                case Tool.LlamaSwap: return await SwapVersionAsync(source);
                case Tool.LlamaCpp: return await LlamaServerVersionAsync(Path.Combine(source, Platform.Exe("llama-server")));
                case Tool.Ffmpeg: return await FfmpegVersionAsync(Path.Combine(source, "bin", "ffmpeg.exe"));
                case Tool.ComfyUI: return await ComfyVersionAsync(source);
                case Tool.ExLlama:
                    string toml = Path.Combine(source, "pyproject.toml");
                    return File.Exists(toml) ? ExLlama.RequiredVersion(await File.ReadAllTextAsync(toml)) : null;
                case Tool.SearXng: return SearXng.InstalledVersion(source);
            }
        }
        catch { }
        return null;
    }

    /// <summary>Kurze Form für die Versionszeile: bei llama.cpp „v1.0.0 (b12300)“ → „b12300“.</summary>
    public static string ShortVersion(string version) =>
        System.Text.RegularExpressions.Regex.Match(version, @"\((b\d+)\)") is { Success: true } m ? m.Groups[1].Value : version;

    /// <summary>Was beim Zurückspielen von der aktuellen Version gelöscht wird (für die Rückfrage und die Größe).</summary>
    public static List<string> RollbackRemoves(Tool w)
    {
        var list = new List<string>();
        void Add(string p) { if (File.Exists(p) || Directory.Exists(p)) list.Add(p); }
        switch (w)
        {
            case Tool.LlamaSwap: Add(SwapClient.Exe); break;
            case Tool.LlamaCpp: Add(Paths.LlamaCpp); break;
            case Tool.Ffmpeg: Add(Path.Combine(ToolsFolder, "ffmpeg")); break;
            case Tool.ExLlama:   // ohne venv: die wird übernommen
                if (Directory.Exists(Paths.TabbyApi))
                    foreach (string e in Directory.EnumerateFileSystemEntries(Paths.TabbyApi))
                        if (!Path.GetFileName(e).Equals("venv", StringComparison.OrdinalIgnoreCase)) list.Add(e);
                break;
            case Tool.ComfyUI:   // nur Programm und Python, nicht models, custom_nodes, output, user
                list.AddRange(Plan(w).Program);
                break;
            case Tool.SearXng:   // ohne venv und Einstellungen: die werden übernommen
                if (Directory.Exists(SearXng.Folder))
                    foreach (string e in Directory.EnumerateFileSystemEntries(SearXng.Folder))
                        if (!SearXng.Kept.Contains(Path.GetFileName(e), StringComparer.OrdinalIgnoreCase)) list.Add(e);
                break;
        }
        return list;
    }

    /// <summary>Alte Version zurückspielen, die aktuelle danach löschen. null = erfolgreich, sonst Fehlertext.</summary>
    public async Task<string?> RollbackAsync(Tool w, SwapClient swap)
    {
        if (Running != null) return "Es läuft schon ein Update.";
        if (RollbackSource(w) is not string source) return "Es gibt keine alte Version zum Zurückspielen.";
        Running = w;
        string? aside = null;          // aktuelle Version, beiseitegelegt
        bool removeAside = false;      // erst löschen, wenn nichts mehr daraus gebraucht wird (Daten von ComfyUI!)
        bool swapStopped = false;
        string? error = null;
        try
        {
            switch (w)
            {
                case Tool.LlamaSwap:
                    ProgressInfo = "beende llama-swap …";
                    swapStopped = SwapClient.ProcessRunning();
                    await StopAllAsync(swap);
                    File.Move(source, SwapClient.Exe, true);
                    break;

                case Tool.LlamaCpp:
                    ProgressInfo = "beende llama-swap …";
                    swapStopped = SwapClient.ProcessRunning();
                    await StopAllAsync(swap);
                    foreach (Process p in Process.GetProcessesByName("llama-server")) { Platform.Terminate(p, 3000); p.Dispose(); }
                    await Task.Delay(1500);
                    aside = Exchange(Paths.LlamaCpp, source);
                    removeAside = true;
                    break;

                case Tool.Ffmpeg:
                    aside = Exchange(Path.Combine(ToolsFolder, "ffmpeg"), source);
                    removeAside = true;
                    break;

                case Tool.ExLlama:
                    string extra = await TabbyExtraAsync();   // vor dem Tausch: ohne passenden Treiber nichts anfassen
                    ProgressInfo = "entlade die Modelle …";
                    if (SwapClient.ProcessRunning()) await swap.UnloadAsync();
                    await Task.Delay(2000);
                    aside = Exchange(Paths.TabbyApi, source);
                    if (aside != null)
                    {
                        string venv = Path.Combine(Paths.TabbyApi, "venv"), currentVenv = Path.Combine(aside, "venv");
                        if (!Directory.Exists(venv) && Directory.Exists(currentVenv)) Directory.Move(currentVenv, venv);   // Umgebung behalten
                        foreach (string f in new[] { "config.yml", "api_tokens.yml" })                                     // eigene Einstellungen behalten
                            if (File.Exists(Path.Combine(aside, f))) File.Copy(Path.Combine(aside, f), Path.Combine(Paths.TabbyApi, f), true);
                    }
                    removeAside = true;
                    ProgressInfo = "exllamav3 wird zurückgesetzt"
                                   + (OperatingSystem.IsWindows() ? " (Konsolenfenster, einige Minuten) …" : " (Terminalfenster, einige Minuten) …");
                    int code = await TabbyPackagesAsync(Paths.TabbyApi, extra);
                    if (code != 0 || ExLlama.InstalledVersion() == null)
                        throw new Exception($"Der Abgleich der Python-Pakete endete mit Code {code}." +
                                            (OperatingSystem.IsWindows() ? "" : " Protokoll: Data/Logs/exllamav3-install.log, falls kein Terminal da war.") +
                                            " Abhilfe: exllamav3 neu aktualisieren.");
                    break;

                case Tool.ComfyUI:
                    ProgressInfo = "entlade ComfyUI …";
                    if (SwapClient.ProcessRunning()) await swap.UnloadAsync("comfyui_auto");
                    await Task.Delay(3000);
                    aside = Exchange(Paths.ComfyUI, source);
                    if (aside != null)
                    {
                        ProgressInfo = "übernehme Modelle und eigene Daten …";
                        string from = Path.Combine(aside, "ComfyUI"), to = Path.Combine(Paths.ComfyUI, "ComfyUI");
                        await Task.Run(() =>
                        {
                            foreach (string n in ComfyKeep.Append(ComfyModels))
                                MergeMove(Path.Combine(from, n), Path.Combine(to, n));
                        });
                    }
                    removeAside = true;
                    CustomNodes.Check();   // eigene Knoten wieder verknüpfen
                    break;

                case Tool.SearXng:
                    aside = Exchange(SearXng.Folder, source);
                    if (aside != null)
                        foreach (string keep in SearXng.Kept)   // Umgebung und Einstellungen behalten
                        {
                            string from = Path.Combine(aside, keep), to = Path.Combine(SearXng.Folder, keep);
                            if (Directory.Exists(from) && !Directory.Exists(to)) Directory.Move(from, to);
                            else if (File.Exists(from)) File.Copy(from, to, true);
                        }
                    removeAside = true;
                    ProgressInfo = "SearXNG wird zurückgesetzt" + (OperatingSystem.IsWindows() ? " (Konsolenfenster) …" : " (Terminalfenster) …");
                    int searxCode = await SearXngPackagesAsync(SearXng.Folder);
                    if (searxCode != 0 || !SearXng.Present())
                        throw new Exception($"Der Abgleich der Python-Pakete endete mit Code {searxCode}. Abhilfe: SearXNG neu aktualisieren.");
                    break;

                default:
                    throw new Exception(ToolName(w) + " lässt sich nicht zurückspielen.");
            }
        }
        catch (Exception ex) { error = ex.Message; }
        try
        {
            if (aside != null && Directory.Exists(aside))
            {
                if (removeAside)
                {
                    ProgressInfo = "lösche die aktuelle Version …";
                    if (await Task.Run(() => Delete(aside)) is string e)
                        error = (error != null ? error + "\n\n" : "")
                                + $"Die aktuelle Version ließ sich nicht ganz löschen – bitte {Rel(aside)} von Hand löschen.\n{e}";
                }
                else
                    error = (error != null ? error + "\n\n" : "") + $"Die aktuelle Version liegt noch in {Rel(aside)} (mit allen Daten).";
            }
            // llama-swap wieder starten, wenn er vorher lief (auch nach einem Fehler)
            if (swapStopped && File.Exists(SwapClient.Exe) && !SwapClient.ProcessRunning())
            {
                ProgressInfo = "starte llama-swap …";
                SwapClient.Launch();
            }
        }
        catch (Exception ex) { error = (error != null ? error + "\n" : "") + ex.Message; }
        finally
        {
            Running = null;
            ProgressInfo = null;
            CheckedAt = DateTime.MinValue;   // danach neu prüfen
        }
        return error;
    }

    /// <summary>
    /// Aktuellen Ordner beiseitelegen (…_weg) und die alte Version an seine Stelle. Klappt das nicht, bleibt alles, wie es war.
    /// Rückgabe: der beiseitegelegte Ordner (null, wenn es keinen aktuellen gab).
    /// </summary>
    private static string? Exchange(string folder, string source)
    {
        string? aside = null;
        if (Directory.Exists(folder))
        {
            aside = folder + AsideSuffix;
            if (Delete(aside) is string e) throw new IOException(e);   // Rest eines früheren Versuchs
            Directory.Move(folder, aside);
        }
        try { Directory.Move(source, folder); }
        catch
        {
            if (aside != null && !Directory.Exists(folder)) Directory.Move(aside, folder);
            throw;
        }
        return aside;
    }

    /// <summary>
    /// Ordner in einen anderen einsortieren, ohne etwas aus source zu verlieren: Dateien ersetzen gleichnamige in target,
    /// Unterordner werden zusammengeführt. Verknüpfungen werden als Ganzes verschoben, nie verfolgt.
    /// </summary>
    private static void MergeMove(string source, string target)
    {
        var src = new DirectoryInfo(source);
        if (!src.Exists) return;
        var dst = new DirectoryInfo(target);
        // Verknüpfung im alten Stand: nur sie selbst entfernen, nicht ihr Ziel
        if (dst.LinkTarget != null) { Directory.Delete(target); dst.Refresh(); }
        else if (File.Exists(target) && new FileInfo(target).LinkTarget != null) File.Delete(target);
        if (!dst.Exists)
        {
            Directory.Move(source, target);
            return;
        }
        if (src.LinkTarget != null) return;   // Verknüpfung gegen echten Ordner: der Ordner bleibt (eigene Knoten verknüpft CustomNodes.Check neu)
        foreach (FileInfo f in src.EnumerateFiles())
            f.MoveTo(Path.Combine(target, f.Name), true);
        foreach (DirectoryInfo d in src.EnumerateDirectories())
            MergeMove(d.FullName, Path.Combine(target, d.Name));
    }
}
