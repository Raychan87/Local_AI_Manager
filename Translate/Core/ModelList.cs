namespace Local_KI_Translate;

/// <summary>
/// Modellliste (gemeinsam für Hauptfenster, Einstellungen und Popup): zuerst die Modelle von llama-swap, dann je externem
/// Anbieter dessen Modelle (nur die angezeigten, siehe Einstellungen → Anbieter).
/// </summary>
internal static class ModelList
{
    public static List<ModelInfo> Items { get; private set; } = new();
    /// <summary>Fehler von llama-swap; null = verbunden.</summary>
    public static string? Error { get; private set; }
    /// <summary>Abruf je externem Anbieter (alle Modelle samt Erkennung, Fehler) – für die Einstellungen.</summary>
    public static List<ProviderResult> ProviderResults { get; private set; } = new();

    public static event Action? Changed;

    /// <summary>Kontextgröße eines Modells, falls bekannt (nur externe Anbieter).</summary>
    public static int? ContextOf(string id) => Items.FirstOrDefault(m => m.Id == id)?.Context;

    /// <summary>Liste holen. Fehlt das eingestellte Modell, wird das passende TranslateGemma gewählt.</summary>
    /// <param name="providerMaxAge">Abrufe externer Anbieter, die jünger sind, werden übernommen; null = alle neu abrufen.</param>
    public static async Task LoadAsync(LlmClient llm, Settings settings, TimeSpan? providerMaxAge = null)
    {
        Task<List<ProviderResult>> external = LoadProvidersAsync(providerMaxAge);
        List<ModelInfo> local = new();
        try
        {
            local = await llm.ModelsAsync();
            Error = null;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            Error = ex is HttpRequestException or TaskCanceledException
                ? "llama-swap nicht erreichbar – läuft der Local KI Manager? Adresse prüfen."
                : ex.Message;
        }
        ProviderResults = await external;
        Items = local.Concat(ProviderResults.SelectMany(r => r.Models).Where(m => m.Show)
            .Select(m => new ModelInfo(m.QualifiedId, m.DisplayName, m.Vision, m.Context, m.Provider.Name))).ToList();
        try
        {
            if (Items.Count > 0 && !Items.Any(m => m.Id == settings.Model)
                && Items.FirstOrDefault(m => m.Id.Contains("translategemma", StringComparison.OrdinalIgnoreCase)) is ModelInfo tg)
            {
                settings.Model = tg.Id;
                settings.Save();
            }
        }
        catch { }
        Changed?.Invoke();
    }

    /// <summary>Externe Anbieter neu einlesen und abrufen (entfernte Modelle und eine um „/v1“ ergänzte Adresse werden gespeichert).</summary>
    private static async Task<List<ProviderResult>> LoadProvidersAsync(TimeSpan? maxAge)
    {
        try { return await Providers.LoadAllAsync(ProviderStore.Load(), maxAge); }
        catch { return new(); }
    }

    public static string DisplayName(string id) => Items.FirstOrDefault(m => m.Id == id)?.Name ?? id;
}

/// <summary>Fehlermeldungen beim Übersetzen in verständliche Sätze fassen.</summary>
internal static class Errors
{
    public static string Describe(Exception ex) => ex switch
    {
        HttpRequestException => "llama-swap nicht erreichbar (läuft der Local KI Manager? Adresse in den Einstellungen).",
        TaskCanceledException => "Zeitüberschreitung – llama-swap antwortet nicht.",
        LlmException { Status: 404 } f => "Modell nicht gefunden (Einstellungen → Modell). " + f.Message,
        _ => ex.Message,
    };
}
