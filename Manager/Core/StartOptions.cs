using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Startoption von llama-server für die Auswahl „+“ bei den Startparametern. Flags = alle Schreibweisen (zum Erkennen),
/// Insert = was eingefügt wird (mit üblichem Wert), Label/Tip = Anzeige.
/// </summary>
internal sealed record StartOption(string[] Flags, string Insert, string Label, string Tip);

/// <summary>
/// Die 20 gefragtesten llama-server-Optionen (Stand Dezember 2026, geprüft an der Hilfe der installierten Version). Was
/// das Modellfenster schon als eigenes Feld hat (GPU-Schichten, MoE, Kontext, KV-Cache, Flash Attention, Threads, mmproj),
/// fehlt hier.
/// </summary>
internal static class StartOptions
{
    public static readonly StartOption[] All =
    {
        new(new[] { "-lm", "--load-mode" }, "-lm none", Lang.T("option.loadWithoutMmap"),
            Lang.T("option.readTheModelFully")),
        new(new[] { "-np", "--parallel" }, "-np 1", Lang.T("option.parallelRequests"),
            Lang.T("option.howManyRequestsRun")),
        new(new[] { "-b", "--batch-size" }, "-b 2048", Lang.T("option.batchSize"),
            Lang.T("option.logicalBlockSizeWhen")),
        new(new[] { "-ub", "--ubatch-size" }, "-ub 2048", "Micro-Batch",
            Lang.T("option.physicalBlockSizeWhen")),
        new(new[] { "--cache-reuse" }, "--cache-reuse 256", Lang.T("option.reuseCache"),
            Lang.T("option.reusePartsOfAn")),
        new(new[] { "-cram", "--cache-ram" }, "-cram 8192", Lang.T("option.promptCacheInRam"),
            Lang.T("option.thisManyMibOf")),
        new(new[] { "--swa-full" }, "--swa-full", Lang.T("option.fullSwaCache"),
            Lang.T("option.onlyForModelsWith")),
        new(new[] { "-ctxcp", "--ctx-checkpoints", "--swa-checkpoints" }, "-ctxcp 8", Lang.T("option.contextCheckpoints"),
            Lang.T("option.checkpointsOfTheContext")),
        new(new[] { "--reasoning-budget" }, "--reasoning-budget 4096", Lang.T("param.thinkingBudget"),
            Lang.T("option.atMostThisMany")),
        new(new[] { "--spec-type" }, "--spec-type draft-mtp", Lang.T("option.mtpLookahead"),
            Lang.T("option.speculativeDecodingWithThe")),
        new(new[] { "--spec-draft-n-max" }, "--spec-draft-n-max 3", Lang.T("option.lookAheadTokens"),
            Lang.T("option.howManyTokensAre")),
        new(new[] { "--spec-draft-p-min", "--draft-p-min" }, "--spec-draft-p-min 0.75", Lang.T("option.lookAheadMinimumConfidence"),
            Lang.T("option.onlyUseTokensGuessed")),
        new(new[] { "-md", "--model-draft", "--spec-draft-model" }, "-md Data/Models/DATEI.gguf", Lang.T("option.draftModel"),
            Lang.T("option.smallModelOfThe")),
        new(new[] { "--image-min-tokens" }, "--image-min-tokens 1024", Lang.T("option.imageMinTokens"),
            Lang.T("option.minimumTokensPerImage")),
        new(new[] { "--image-max-tokens" }, "--image-max-tokens 1024", Lang.T("option.imageMaxTokens"),
            Lang.T("option.maximumTokensPerImage")),
        new(new[] { "-nkvo", "--no-kv-offload" }, "-nkvo", Lang.T("option.kvCacheInRam"),
            Lang.T("option.keepTheKvCache")),
        new(new[] { "-ot", "--override-tensor" }, "-ot exps=CPU", Lang.T("option.moveTensors"),
            Lang.T("option.putCertainWeightsRegex")),
        new(new[] { "--rope-scaling" }, "--rope-scaling yarn --rope-scale 4 --yarn-orig-ctx 32768", Lang.T("option.yarnStretchContext"),
            Lang.T("option.stretchTheContextBeyond")),
        new(new[] { "-tb", "--threads-batch" }, "-tb 12", Lang.T("option.threadsForReading"),
            Lang.T("option.cpuThreadsWhenReading")),
        new(new[] { "--no-warmup" }, "--no-warmup", Lang.T("option.withoutWarmUp"),
            Lang.T("option.skipTheTrialRun")),
    };

    /// <summary>Steht die Option schon in den Startparametern?</summary>
    public static bool Contains(IReadOnlyList<string> words, StartOption o) => words.Any(w => o.Flags.Contains(w));

    private static bool IsFlag(string w) => Regex.IsMatch(w, "^--?[A-Za-z]");

    /// <summary>Option entfernen: jede Schreibweise ihrer Flags samt folgendem Wert (auch die weiteren Flags von Insert, z. B. YaRN).</summary>
    public static List<string> Remove(IReadOnlyList<string> words, StartOption o)
    {
        var flags = new HashSet<string>(o.Flags);
        foreach (string w in LlamaSettings.Words(o.Insert)) if (IsFlag(w)) flags.Add(w);
        var r = new List<string>();
        for (int i = 0; i < words.Count; i++)
        {
            if (!flags.Contains(words[i])) { r.Add(words[i]); continue; }
            if (i + 1 < words.Count && !IsFlag(words[i + 1])) i++;   // Wert überspringen
        }
        return r;
    }
}
