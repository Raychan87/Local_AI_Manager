namespace Local_KI_Manager;

/// <summary>
/// Einmaliger Neuanfang (06.12.2026): alle llama.cpp-, Strata- und exllamav3-Modelle in config.yaml bekommen die Standardwerte,
/// als wären sie gerade heruntergeladen und eingetragen worden. ID, Modelldatei bzw. Preset/Ordner, Bild-Datei, Herkunft und
/// „läuft auf GPU oder CPU“ bleiben; von Hand eingetragene Extras (aliases, filters, setParams …) fallen weg.
/// Der alte Stand steht in docs/archive/legacy-config.md und in Data\Backup\config.
/// </summary>
internal static class ModelReset
{
    private const string Flag = "models_reset";
    private const string Version = "2026-12-06";

    /// <summary>Einmal ausführen (Merker in den Einstellungen). Gibt die Zahl der zurückgesetzten Modelle zurück.</summary>
    public static async Task<int> RunOnceAsync()
    {
        if (UserSettings.GetString(Flag) == Version || !File.Exists(Paths.SwapConfig)) return 0;
        long budget = LlamaModels.Budget(await SystemInfo.GpuAsync());
        if (Setup.StrataPresent()) await Strata.ReadAsync();

        var blocks = new List<(string Id, List<string> Lines, string? Group)>();
        foreach (ConfigFile.Model m in ConfigFile.Models())
        {
            if (ConfigFile.Block(m.Id) is not List<string> old || old.Count == 0) continue;
            var header = new List<string> { old[0] };
            switch (m.Kind)
            {
                case "llama.cpp":
                {
                    LlamaSettings cur = LlamaSettings.FromBlock(old);
                    string file = LlamaModels.RelOfCmd(cur.ModelPath);
                    string? mm = cur.MmprojPath is string f ? LlamaModels.RelOfCmd(f) : null;
                    bool gpu = cur.Placement != Placement.Cpu;
                    GgufInfo? info = File.Exists(cur.ModelFile) ? Gguf.Read(cur.ModelFile) : null;
                    int ctx = info?.ContextTrained is > 0 and < 32768 ? info.ContextTrained : 32768;
                    LlamaSettings e = LlamaModels.Defaults(file, mm, gpu, ctx);
                    if (cur.ModelPath != "${modelle}/" + file) e.ModelPath = cur.ModelPath;   // Datei außerhalb von Data\Models
                    if (cur.MmprojPath != null && mm != null && cur.MmprojPath != "${modelle}/" + mm) e.MmprojPath = cur.MmprojPath;
                    if (info != null && gpu) LlamaModels.Fit(e, info, mm != null && File.Exists(e.MmprojFile) ? new FileInfo(e.MmprojFile!).Length : 0, budget);
                    blocks.Add((m.Id, e.ApplyBlock(header), e.Placement == Placement.Cpu ? "cpu" : "gpu"));
                    break;
                }
                case "exllamav3":
                {
                    ExlSettings cur = ExlSettings.FromBlock(old);
                    Exl3Config? cfg = ExLlama.ReadConfig(cur.FolderPath);
                    ExlSettings e = ExLlama.Defaults(cur.Folder, cfg, 32768);
                    ExLlama.Fit(e, ExLlama.WeightBytes(cur.FolderPath), cfg, budget);
                    blocks.Add((m.Id, e.ApplyBlock(header), null));
                    break;
                }
                case "Strata" when m.StrataPreset != null:
                {
                    StrataPreset p = Strata.Find(m.StrataPreset) ?? new StrataPreset(m.StrataPreset, null, null, null, ModelBlock.ReadVision(old) ? "on" : null);
                    blocks.Add((m.Id, Strata.NewBlock(m.Id, p, old[0]), null));
                    break;
                }
            }
        }
        ConfigFile.ReplaceBlocks(blocks);
        UserSettings.SetString(Flag, Version);
        return blocks.Count;
    }

    /// <summary>
    /// Einmalig: „--jinja“ aus den Startparametern der llama.cpp-Modelle nehmen. Es war Standardwert beim Zurücksetzen, ist bei
    /// llama-server aber ohnehin eingeschaltet. Gibt die Zahl der geänderten Modelle zurück.
    /// </summary>
    public static int DropJinjaOnce()
    {
        const string flag = "jinja_dropped";
        if (UserSettings.GetString(flag) == "1" || !File.Exists(Paths.SwapConfig)) return 0;
        var blocks = new List<(string Id, List<string> Lines, string? Group)>();
        foreach (ConfigFile.Model m in ConfigFile.Models().Where(m => m.Kind == "llama.cpp"))
        {
            if (ConfigFile.Block(m.Id) is not List<string> old) continue;
            LlamaSettings e = LlamaSettings.FromBlock(old);
            if (e.More.RemoveAll(w => w == "--jinja") > 0) blocks.Add((m.Id, e.ApplyBlock(old), null));
        }
        if (blocks.Count > 0) ConfigFile.ReplaceBlocks(blocks);
        UserSettings.SetString(flag, "1");
        return blocks.Count;
    }
}
