using System.Net;
using System.Text.Json;

namespace Local_AI_Manager;

/// <summary>GitHub hat das Abfrage-Limit erreicht (ohne Anmeldung 60 Anfragen je Stunde und IP).</summary>
internal sealed class GitHubLimitException(DateTime until) : Exception(Lang.T("update.githubLimit", until.ToString("HH:mm")))
{
    public DateTime Until { get; } = until;
}

/// <summary>
/// Sparsam mit der GitHub-API (Entscheidungen des Nutzers 12.12.2026):
/// - Das letzte Prüfergebnis (neueste Versionen) liegt in version-cache.json. Startet der Manager innerhalb von <see cref="CacheAge"/>
///   neu, fragt die automatische Prüfung GitHub nicht erneut (jede Prüfung kostet 7 Anfragen). Von Hand und nach Updates wird
///   immer gefragt. ETag hilft nicht: ohne Anmeldung zählt auch die Antwort 304 (getestet 12.12.2026).
/// - Beim Limit (403/429) bricht die Prüfung die weiteren Anfragen ab, die zuletzt bekannten Versionen bleiben stehen (keine Meldung
///   im Statusfenster), ein Eintrag geht ins Protokoll, und nach der Freigabe prüft der Manager von selbst neu.
/// </summary>
internal sealed partial class Updater
{
    private static readonly TimeSpan CacheAge = TimeSpan.FromHours(1);
    private static string CacheFile => Path.Combine(UserSettings.Folder, "version-cache.json");

    private sealed class VersionCache
    {
        public DateTime Checked { get; set; }
        public Dictionary<string, string> Tools { get; set; } = new();
        public Dictionary<string, string>? Programs { get; set; }
        public string? ReleaseUrl { get; set; }
    }

    private readonly VersionCache cache = LoadCache();
    private DateTime limitedUntil = DateTime.MinValue;

    /// <summary>Nach einem GitHub-Limit: Zeitpunkt der nächsten automatischen Prüfung; sonst null.</summary>
    public DateTime? RecheckAt { get; private set; }

    private static VersionCache LoadCache()
    {
        try { return JsonSerializer.Deserialize<VersionCache>(File.ReadAllText(CacheFile)) ?? new(); }
        catch { return new(); }   // fehlt oder kaputt: wie beim ersten Start
    }

    private void SaveCache()
    {
        try
        {
            Directory.CreateDirectory(UserSettings.Folder);
            File.WriteAllText(CacheFile, JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { ManagerLog.Write("version-cache.json nicht gespeichert: " + ex.Message); }
    }

    /// <summary>Gemerktes Ergebnis jünger als <see cref="CacheAge"/>?</summary>
    private bool CacheFresh => DateTime.Now - cache.Checked < CacheAge && cache.Checked <= DateTime.Now;

    /// <summary>GET an die GitHub-API; beim Abfrage-Limit <see cref="GitHubLimitException"/> (ohne weitere Anfragen bis zur Freigabe).</summary>
    private async Task<string> GitHubAsync(string url)
    {
        if (DateTime.Now < limitedUntil) throw new GitHubLimitException(limitedUntil);
        using HttpResponseMessage response = await gh.GetAsync(url);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests && IsRateLimit(response))
        {
            limitedUntil = LimitEnd(response);
            RecheckAt = limitedUntil.AddSeconds(30);
            ManagerLog.Write($"GitHub: Abfrage-Limit erreicht ({(int)response.StatusCode}), keine weiteren Anfragen bis {limitedUntil:HH:mm:ss}; " +
                             "bis dahin bleiben die zuletzt bekannten Versionen stehen, danach prüft der Manager neu");
            throw new GitHubLimitException(limitedUntil);
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static bool IsRateLimit(HttpResponseMessage r) =>
        r.StatusCode == HttpStatusCode.TooManyRequests || Header(r, "X-RateLimit-Remaining") == "0" || r.Headers.RetryAfter != null;

    /// <summary>Ende des Limits aus X-RateLimit-Reset (Unix-Zeit) oder Retry-After; sonst in einer Stunde.</summary>
    private static DateTime LimitEnd(HttpResponseMessage r)
    {
        if (long.TryParse(Header(r, "X-RateLimit-Reset"), out long unix))
            return DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime;
        if (r.Headers.RetryAfter?.Delta is TimeSpan delta) return DateTime.Now + delta;
        return DateTime.Now.AddHours(1);
    }

    private static string? Header(HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out IEnumerable<string>? v) ? v.FirstOrDefault() : null;
}
