namespace Local_AI_Manager;

/// <summary>Ein Schritt eines Rezepts, den ComfyUI für sich in den Grafikspeicher lädt (Text-Encoder, Bild erzeugen, Nachbearbeitung).</summary>
internal sealed record RecipeStage(string Title, long Weights, long Vae, long Work)
{
    public long Total => Weights + Vae + Work;
}

internal enum RecipeFit { Unknown, Fits, Tight, Offload }

/// <summary>Schätzung für ein Rezept: alle Schritte, der größte zählt.</summary>
internal sealed record RecipeEstimate(List<RecipeStage> Stages, RecipeStage Peak, RecipeFit Fit, long Budget, long Total)
{
    public string Verdict => Fit switch
    {
        RecipeFit.Fits => Lang.T("images.fitsFullyIntoVram"),
        RecipeFit.Tight => Lang.T("images.tightMayPartlyOffload"),
        RecipeFit.Offload => Lang.T("images.offloadsIntoRamSlower"),
        _ => Lang.T("images.noNvidiaCardDetected"),
    };

    public string Short => Fit switch
    {
        RecipeFit.Fits => "✓", RecipeFit.Tight => Lang.T("fit.tight"), RecipeFit.Offload => Lang.T("images.offloads"), _ => "",
    };
}

/// <summary>
/// Schätzt, ob ein Rezept ganz in den Grafikspeicher passt. ComfyUI lädt die Modelle nacheinander und entlädt, was nicht mehr
/// hineinpasst: erst den Text-Encoder, dann das Bildmodell (mit VAE und ggf. ControlNet), am Ende Hochskalieren/Freistellen.
/// Entscheidend ist deshalb der größte Schritt, nicht die Summe aller Dateien. Passt ein Schritt nicht, lädt ComfyUI das Modell
/// nur teilweise (Rest im RAM) – das Bild entsteht trotzdem, aber deutlich langsamer.
/// Ein Sprachmodell im VRAM spielt keine Rolle: comfyui_auto steht mit den Sprachmodellen in der exklusiven Gruppe gpu.
/// </summary>
internal static class RecipeMemory
{
    private const long Gb = 1L << 30;

    /// <summary>
    /// Arbeitsspeicher beim Rechnen (Aktivierungen, Latents, VAE-Dekodieren) je Bildmodell bei ca. 1 Megapixel bzw. Kachel.
    /// Erfahrungswerte, bewusst eher großzügig; die Stufe „high“ arbeitet mit Kacheln und bekommt einen Zuschlag.
    /// </summary>
    private static readonly (string Part, double Gb)[] WorkTable =
    {
        ("anima", 1.5), ("flux-2-klein", 2.0), ("krea2", 2.5), ("lustify", 2.5), ("z_image", 2.5), ("moss", 2.5), ("ernie", 2.5),
        ("wan2", 3.5), ("anisora", 3.5), ("seedvr2", 3.0),
    };

    /// <summary>Anteil des UNet an einer SDXL-Checkpoint-Datei (der Rest sind die beiden CLIP-Text-Encoder und das VAE).</summary>
    private const double CheckpointUnet = 0.74, CheckpointClip = 0.24;

    public static RecipeEstimate Estimate(CatalogData data, CatalogRecipe r, GpuInfo? gpu)
    {
        var files = data.FilesOf(r).ToList();
        bool high = r.Tier == "high";
        long Work(string name, double fallback) =>
            (long)(((WorkTable.FirstOrDefault(w => name.Contains(w.Part, StringComparison.OrdinalIgnoreCase)).Gb is var g && g > 0 ? g : fallback) + (high ? 1.0 : 0)) * Gb);

        var stages = new List<RecipeStage>();
        foreach (CatalogFile f in files.Where(f => f.Folder == "text_encoders"))
            stages.Add(new RecipeStage(Lang.T("images.textEncoder0", Short(f.Name)), f.Size, 0, (long)(0.3 * Gb)));

        // VAE: das von SeedVR2 gehört zu SeedVR2, das größte übrige zu den Bildmodellen
        var vaes = files.Where(f => f.Folder == "vae").ToList();
        long seedVae = vaes.Where(v => v.Name.Contains("seedvr2", StringComparison.OrdinalIgnoreCase)).Sum(v => v.Size);
        long vae = vaes.Where(v => !v.Name.Contains("seedvr2", StringComparison.OrdinalIgnoreCase)).Select(v => v.Size).DefaultIfEmpty(0).Max();
        long controlnet = files.Where(f => f.Folder == "controlnet").Sum(f => f.Size);

        var checkpoints = files.Where(f => f.Folder == "checkpoints").ToList();
        foreach (CatalogFile c in checkpoints)
        {
            stages.Add(new RecipeStage(Lang.T("images.textEncoderClipFrom", Short(c.Name)), (long)(c.Size * CheckpointClip), 0, (long)(0.3 * Gb)));
            stages.Add(new RecipeStage(Lang.T("images.createImage0", Short(c.Name)) + (controlnet > 0 ? " + ControlNet)" : ")"),
                                       (long)(c.Size * CheckpointUnet) + controlnet, (long)(c.Size * 0.02), Work(c.Name, 1.5)));
        }
        bool controlnetUsed = checkpoints.Count > 0;
        foreach (CatalogFile d in files.Where(f => f.Folder == "diffusion_models"))
        {
            bool seed = d.Name.Contains("seedvr2", StringComparison.OrdinalIgnoreCase);
            long cn = !controlnetUsed && !seed ? controlnet : 0;
            controlnetUsed |= cn > 0;
            stages.Add(new RecipeStage(seed ? Lang.T("images.upscaling0", Short(d.Name)) : Lang.T("images.createImage0", Short(d.Name)) + (cn > 0 ? " + ControlNet)" : ")"),
                                       d.Size + cn, seed ? seedVae : vae, Work(d.Name, 2.0)));
        }
        // Nachbearbeitung: Hochskalieren (ESRGAN), Freistellen, Zwischenbilder – klein, je ein eigener Schritt
        foreach (CatalogFile f in files.Where(f => f.Folder is "upscale_models" or "background_removal" or "frame_interpolation"))
            stages.Add(new RecipeStage(f.Folder switch
            {
                "upscale_models" => Lang.T("images.upscaling"), "background_removal" => Lang.T("images.backgroundRemoval"), _ => Lang.T("images.intermediateFrames"),
            } + $" ({Short(f.Name)})", f.Size, 0, (long)(1.0 * Gb)));

        if (stages.Count == 0) stages.Add(new RecipeStage(Lang.T("images.noModelFiles"), 0, 0, 0));
        RecipeStage peak = stages.MaxBy(s => s.Total)!;
        long budget = LlamaModels.Budget(gpu);
        long total = gpu is { VramTotalMb: > 0 } g2 ? (long)g2.VramTotalMb << 20 : 0;
        RecipeFit fit = budget <= 0 ? RecipeFit.Unknown
            : peak.Total <= budget - Gb ? RecipeFit.Fits
            : peak.Total <= total ? RecipeFit.Tight
            : RecipeFit.Offload;
        return new RecipeEstimate(stages, peak, fit, budget, total);
    }

    /// <summary>Dateiname ohne Endung und Unterordner, für die Anzeige gekürzt.</summary>
    private static string Short(string name)
    {
        string n = Path.GetFileNameWithoutExtension(name);
        return n.Length > 28 ? n[..27] + "…" : n;
    }
}
