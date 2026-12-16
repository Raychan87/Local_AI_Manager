namespace Local_AI_Manager;

/// <summary>
/// Bekannter Anfrage-Parameter für „+ Parameter“ im Modellfenster. Key = Name bei llama.cpp; je Engine der Name in der API
/// (null = versteht diese Engine nicht). Label und Tip sind die Anzeige, Example der Startwert beim Hinzufügen.
/// </summary>
internal sealed record ParamDef(string Key, string Label, string Tip, string Example, string? Llama, string? Exl, string? Strata)
{
    public string? Api(string kind) => kind switch { "exllamav3" => Exl, "Strata" => Strata, "Basalt" => Basalt, _ => Llama };

    /// <summary>
    /// Name bei Basalt (serve/config.py, SAMPLING_KEYS). typical, XTC u. a. lehnt Basalt ohne „--more-samplers on“ ab – nicht angeboten.
    /// </summary>
    private string? Basalt => Key switch
    {
        "top_p" or "top_k" or "min_p" or "presence_penalty" or "frequency_penalty" or "max_tokens" or "seed" => Key,
        "repeat_penalty" => "repetition_penalty",
        "repeat_last_n" => "penalty_last_n",
        _ => null,
    };
}

/// <summary>
/// Katalog der Anfrage-Parameter (filters.setParams). Temperatur und Denken sind feste Felder; alles hier kommt per Liste dazu.
/// Namen geprüft an llama-server, TabbyAPI (common/sampling.py) und Strata (serve/server.py).
/// </summary>
internal static class RequestParams
{
    public const string Temperature = "temperature";
    public const string Effort = "reasoning_effort";
    public const string Thinking = "chat_template_kwargs.enable_thinking";

    public static readonly ParamDef[] All =
    {
        new("top_p", "Top-P", Lang.T("param.onlyTheMostLikely"),
            "0.95", "top_p", "top_p", "top_p"),
        new("top_k", "Top-K", Lang.T("param.onlyTheKMost"),
            "20", "top_k", "top_k", "top_k"),
        new("min_p", "Min-P", Lang.T("param.wordsWhoseProbabilityIs"),
            "0.05", "min_p", "min_p", "min_p"),
        new("presence_penalty", "Presence Penalty", Lang.T("param.penaltyForEveryWord"),
            "1.0", "presence_penalty", "presence_penalty", "presence_penalty"),
        new("frequency_penalty", "Frequency Penalty", Lang.T("param.penaltyThatGrowsWith"),
            "0.5", "frequency_penalty", "frequency_penalty", "frequency_penalty"),
        new("repeat_penalty", Lang.T("param.repeatPenalty"), Lang.T("param.classicPenaltyForRepetitions"),
            "1.05", "repeat_penalty", "repetition_penalty", "repeat_penalty"),
        new("repeat_last_n", Lang.T("param.repetitionRange"), Lang.T("param.howManyOfThe"),
            "64", "repeat_last_n", "penalty_range", "repeat_last_n"),
        new("max_tokens", Lang.T("param.maxAnswerLength"), Lang.T("param.maximumTokensOfAn"),
            "4096", "max_tokens", "max_tokens", "max_tokens"),
        new("reasoning_budget_tokens", Lang.T("param.thinkingBudget"), Lang.T("param.atMostThisMany"),
            "4096", null, null, "reasoning_budget_tokens"),
        new("seed", "Seed", Lang.T("param.randomStartValueSame"),
            "42", "seed", null, "seed"),
        new("typical_p", "Typical-P", Lang.T("param.prefersWordsWithTypical"),
            "0.95", "typical_p", "typical", null),
        new("top_n_sigma", "Top-nσ", Lang.T("param.onlyWordsAtMost"),
            "1.0", "top_n_sigma", null, null),
        new("xtc_probability", Lang.T("param.xtcProbability"), Lang.T("param.excludeTopChoicesWith"),
            "0.5", "xtc_probability", "xtc_probability", null),
        new("xtc_threshold", "XTC-Schwelle", Lang.T("param.fromThisProbabilityOn"),
            "0.1", "xtc_threshold", "xtc_threshold", null),
        new("dry_multiplier", Lang.T("param.dryStrength"), Lang.T("param.donTRepeatYourself"),
            "0.8", "dry_multiplier", "dry_multiplier", null),
        new("dry_base", Lang.T("param.dryBase"), Lang.T("param.howFastTheDry"),
            "1.75", "dry_base", "dry_base", null),
        new("dry_allowed_length", Lang.T("param.dryAllowedLength"), Lang.T("param.wordSequencesUpTo"),
            "2", "dry_allowed_length", "dry_allowed_length", null),
        new("dry_penalty_last_n", Lang.T("param.dryRange"), Lang.T("param.howManyOfThe2"),
            "-1", "dry_penalty_last_n", "dry_range", null),
        new("mirostat", "Mirostat", Lang.T("param.controlsTheSurpriseOf"),
            "2", "mirostat", "mirostat_mode", null),
        new("mirostat_tau", "Mirostat Tau", Lang.T("param.targetSurpriseForMirostat"),
            "5.0", "mirostat_tau", "mirostat_tau", null),
        new("mirostat_eta", "Mirostat Eta", Lang.T("param.learningRateOfMirostat"),
            "0.1", "mirostat_eta", "mirostat_eta", null),
    };

    /// <summary>Parameter, die diese Engine versteht.</summary>
    public static IEnumerable<ParamDef> For(string kind) => All.Where(d => d.Api(kind) != null);

    /// <summary>API-Name dieser Engine → Eintrag; null = unbekannt.</summary>
    public static ParamDef? ByApi(string kind, string api) => All.FirstOrDefault(d => d.Api(kind) == api);

    /// <summary>Name der Herstellerwerte (SamplingDefaults, wie llama.cpp) → Eintrag.</summary>
    public static ParamDef? ByKey(string key) => All.FirstOrDefault(d => d.Key == key);
}
