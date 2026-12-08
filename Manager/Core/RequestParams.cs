namespace Local_AI_Manager;

/// <summary>
/// Bekannter Anfrage-Parameter für „+ Parameter“ im Modellfenster. Key = Name bei llama.cpp; je Engine der Name in der API
/// (null = versteht diese Engine nicht). Label und Tip sind die Anzeige, Example der Startwert beim Hinzufügen.
/// </summary>
internal sealed record ParamDef(string Key, string Label, string Tip, string Example, string? Llama, string? Exl, string? Strata)
{
    public string? Api(string kind) => kind switch { "exllamav3" => Exl, "Strata" => Strata, _ => Llama };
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
        new("top_p", "Top-P", "Nur die wahrscheinlichsten Wörter, bis sie zusammen diesen Anteil erreichen. 1 = aus, üblich 0.8–0.95.",
            "0.95", "top_p", "top_p", "top_p"),
        new("top_k", "Top-K", "Nur die K wahrscheinlichsten Wörter kommen in Frage. 0 = aus, üblich 20–40.",
            "20", "top_k", "top_k", "top_k"),
        new("min_p", "Min-P", "Wörter, deren Wahrscheinlichkeit unter diesem Anteil des besten Worts liegt, fallen weg. 0 = aus, üblich 0.05.",
            "0.05", "min_p", "min_p", "min_p"),
        new("presence_penalty", "Presence Penalty", "Strafe für jedes Wort, das schon vorkam – fördert neue Inhalte, hilft gegen Endlosschleifen. 0 = aus, üblich 0–1.5.",
            "1.0", "presence_penalty", "presence_penalty", "presence_penalty"),
        new("frequency_penalty", "Frequency Penalty", "Strafe, die mit der Häufigkeit eines Worts wächst – gegen Wortwiederholungen. 0 = aus.",
            "0.5", "frequency_penalty", "frequency_penalty", "frequency_penalty"),
        new("repeat_penalty", "Wiederholungsstrafe", "Klassische Strafe für Wiederholungen in den letzten Token. 1 = aus, üblich 1.05–1.1; zu hoch macht den Text holprig.",
            "1.05", "repeat_penalty", "repetition_penalty", "repeat_penalty"),
        new("repeat_last_n", "Wiederholung: Bereich", "Wie viele der letzten Token die Wiederholungsstrafe beachtet. -1 = ganzer Kontext, üblich 64.",
            "64", "repeat_last_n", "penalty_range", "repeat_last_n"),
        new("max_tokens", "Max. Antwortlänge", "Höchstzahl Token einer Antwort (Denken zählt mit). Ohne = bis das Modell fertig oder der Kontext voll ist.",
            "4096", "max_tokens", "max_tokens", "max_tokens"),
        new("reasoning_budget_tokens", "Denk-Budget", "Höchstens so viele Token zum Nachdenken, danach muss das Modell antworten.",
            "4096", null, null, "reasoning_budget_tokens"),
        new("seed", "Seed", "Startwert des Zufalls: gleiche Zahl + gleiche Anfrage = gleiche Antwort. -1 = jedes Mal zufällig.",
            "42", "seed", null, "seed"),
        new("typical_p", "Typical-P", "Bevorzugt Wörter mit „typischer“ Überraschung – wirkt natürlicher. 1 = aus.",
            "0.95", "typical_p", "typical", null),
        new("top_n_sigma", "Top-nσ", "Nur Wörter, die höchstens n Standardabweichungen hinter dem besten liegen – bleibt auch bei hoher Temperatur stabil. -1 = aus, üblich 1.",
            "1.0", "top_n_sigma", null, null),
        new("xtc_probability", "XTC-Wahrscheinlichkeit", "Exclude Top Choices: Mit dieser Wahrscheinlichkeit werden die naheliegendsten Wörter gestrichen – kreativer, weniger Floskeln. 0 = aus, üblich 0.5.",
            "0.5", "xtc_probability", "xtc_probability", null),
        new("xtc_threshold", "XTC-Schwelle", "Ab dieser Wahrscheinlichkeit gilt ein Wort für XTC als naheliegend. Üblich 0.1.",
            "0.1", "xtc_threshold", "xtc_threshold", null),
        new("dry_multiplier", "DRY-Stärke", "Don't Repeat Yourself: bestraft wiederholte Wortfolgen, gut gegen Schleifen in langen Texten. 0 = aus, üblich 0.8.",
            "0.8", "dry_multiplier", "dry_multiplier", null),
        new("dry_base", "DRY-Basis", "Wie schnell die DRY-Strafe mit der Länge der Wiederholung wächst. Üblich 1.75.",
            "1.75", "dry_base", "dry_base", null),
        new("dry_allowed_length", "DRY: erlaubte Länge", "Wortfolgen bis zu dieser Länge dürfen sich ohne Strafe wiederholen. Üblich 2.",
            "2", "dry_allowed_length", "dry_allowed_length", null),
        new("dry_penalty_last_n", "DRY: Bereich", "Wie viele der letzten Token DRY prüft. -1 = ganzer Kontext.",
            "-1", "dry_penalty_last_n", "dry_range", null),
        new("mirostat", "Mirostat", "Regelt die Überraschung des Textes selbst, statt Top-P/Top-K. 0 = aus, 2 = Mirostat 2.0.",
            "2", "mirostat", "mirostat_mode", null),
        new("mirostat_tau", "Mirostat Tau", "Ziel-Überraschung für Mirostat: niedriger = fokussierter. Üblich 5.",
            "5.0", "mirostat_tau", "mirostat_tau", null),
        new("mirostat_eta", "Mirostat Eta", "Lerngeschwindigkeit von Mirostat. Üblich 0.1.",
            "0.1", "mirostat_eta", "mirostat_eta", null),
    };

    /// <summary>Parameter, die diese Engine versteht.</summary>
    public static IEnumerable<ParamDef> For(string kind) => All.Where(d => d.Api(kind) != null);

    /// <summary>API-Name dieser Engine → Eintrag; null = unbekannt.</summary>
    public static ParamDef? ByApi(string kind, string api) => All.FirstOrDefault(d => d.Api(kind) == api);

    /// <summary>Name der Herstellerwerte (SamplingDefaults, wie llama.cpp) → Eintrag.</summary>
    public static ParamDef? ByKey(string key) => All.FirstOrDefault(d => d.Key == key);
}
