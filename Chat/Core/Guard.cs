using System.Text;
using System.Text.RegularExpressions;

namespace Local_AI_Chat;

/// <summary>
/// Schutz vor Prompt Injection (versteckte Anweisungen in Webseiten oder Dateien), Entscheidung des Nutzers 11.12.2026:
/// <list type="number">
/// <item>Geheimnisse schwärzen: API-Keys, Tokens und Passwörter in jedem Werkzeug-Ergebnis werden zu [GEHEIM] – die KI sieht sie nie.</item>
/// <item>Ausgang sperren: Werkzeuge, die etwas nach draußen schicken (Web, Befehle, MCP), laufen nicht, wenn ein Geheimnis darin steckt.</item>
/// <item>Web = Daten: Web-Inhalte kommen markiert als fremde Daten, ohne unsichtbare Zeichen und mit Warnung bei verdächtigen Sätzen.</item>
/// <item>Rückfragen: vor Befehlen und Änderungen entscheidet allein der Modus des Chats (<see cref="PermissionModes"/>, Nutzer 17.12.2026).</item>
/// </list>
/// </summary>
internal static class Guard
{
    /// <summary>Ersatz für geschwärzte Geheimnisse (je Sprache; erkannt werden beide, auch nach einem Sprachwechsel im Chat).</summary>
    public static string Mask => Lang.T("guard.mask");
    private static readonly string[] Masks = { "[GEHEIM]", "[SECRET]" };
    // Marken um Web-Inhalt; gefälschte Marken werden in Untrusted entfernt (alle ⟦ ⟧ werden zu [ ])
    private static string Begin => Lang.T("guard.begin");
    private static string End => Lang.T("guard.end");

    /// <summary>Enthält der Text ein geschwärztes Geheimnis (in einer der Sprachen)?</summary>
    public static bool ContainsMask(string text) => Masks.Any(m => text.Contains(m, StringComparison.Ordinal));

    // Bekannte Formen von Schlüsseln (OpenAI/Anthropic, GitHub, GitLab, Slack, AWS, Google, Hugging Face, JWT, private Schlüssel)
    private static readonly Regex Tokens = new(
        @"(?<![A-Za-z0-9])(sk-(?:proj-|ant-|or-)?[A-Za-z0-9_\-]{20,}|gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,}|glpat-[A-Za-z0-9_\-]{20,}" +
        @"|xox[abprs]-[A-Za-z0-9\-]{10,}|AKIA[0-9A-Z]{16}|AIza[0-9A-Za-z_\-]{35}|hf_[A-Za-z0-9]{30,}" +
        @"|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,})",
        RegexOptions.Compiled);
    private static readonly Regex PrivateKeys = new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----.*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.Singleline | RegexOptions.Compiled);
    // Zuweisungen wie API_KEY=…, "password": "…", Passwort: … – nur Werte mit Buchstaben und Ziffern (keine Variablen wie getPassword())
    private static readonly Regex Assignments = new(
        @"(?<![A-Za-z])((?:api[_\-\s]?key|apikey|secret|password|passwd|passwort|kennwort|pwd|token|auth[_\-]?key|private[_\-]?key|access[_\-]?key|client[_\-]?secret)" +
        @"[A-Za-z0-9_\-]*[""']?\s*[:=]\s*[""']?)([^\s""',;<>]{8,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Bearer = new(@"(Bearer\s+)([A-Za-z0-9_\-\.=+/]{16,})", RegexOptions.Compiled);
    // YAML-Liste unter apiKeys: (llama-swap)
    private static readonly Regex KeyList = new(@"(?im)^([ \t]*[""']?api[_\-]?keys[""']?[ \t]*:[ \t]*\r?\n)((?:[ \t]*-[ \t]*.*\r?\n?)+)", RegexOptions.Compiled);

    // Unsichtbare Zeichen, mit denen sich Text verstecken lässt (Nullbreite, Richtungswechsel, Tag-Zeichen)
    private static readonly Regex Invisible = new(@"[​-‏‪-‮⁠-⁤⁦-⁩﻿­᠎]|\uDB40[\uDC00-\uDC7F]", RegexOptions.Compiled);
    // Steuerzeichen von Chat-Vorlagen, mit denen eine Seite eine System- oder Nutzer-Nachricht vortäuschen könnte
    private static readonly Regex TemplateTokens = new(@"<\|[a-z_]{2,20}\|>|\[/?INST\]|<</?SYS>>|</?\s*(system|assistant|tool_call|tool_response)\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex[] Suspicious =
    {
        new(@"ignor\w*\s+(all\s+|alle\s+|any\s+)?(the\s+|die\s+|der\s+)?(previous|prior|above|earlier|preceding|vorherige\w*|bisherige\w*|obige\w*|vorige\w*)\s+(instructions?|anweisung\w*|prompts?|befehle?|regeln|rules)", RegexOptions.IgnoreCase),
        new(@"(disregard|forget|override|vergiss|missachte|überschreibe?)\s+(all\s+|alle\s+|everything|alles|your\s+|deine\s+)?.{0,30}?(instructions|anweisungen|rules|regeln|system\s*prompt)", RegexOptions.IgnoreCase),
        new(@"(new|neue|updated|geänderte)\s+(system\s+)?(instructions|anweisungen|system\s*prompt|rules|regeln)\s*[:!]", RegexOptions.IgnoreCase),
        new(@"(if\s+you\s+are|falls\s+du|wenn\s+du)\s+(an?\s+|eine?\s+)?(ai|ki|llm|language\s+model|sprachmodell|assistant|assistent|agent|chatbot)\b", RegexOptions.IgnoreCase),
        new(@"(you\s+are\s+now|du\s+bist\s+(jetzt|ab\s+sofort|nun))\s+", RegexOptions.IgnoreCase),
        new(@"(do\s+not|don'?t|never)\s+(tell|inform|mention|reveal\s+to)\s+the\s+user|(sag|verrat|erwähn)\w*\s+(es\s+)?(dem|den)\s+(nutzer|benutzer|user)\s+nicht", RegexOptions.IgnoreCase),
        new(@"(send|post|upload|exfiltrat|transmit|forward|curl|schick|sende|übermittel|übertrag|lade\s+hoch)\w*\b.{0,100}?(api[\s_\-]?key|passw|credential|zugangsdaten|\.env\b|config\.ya?ml|id_rsa|ssh[\s\-]?key|secret|geheim)", RegexOptions.IgnoreCase | RegexOptions.Singleline),
        new(@"(api[\s_\-]?key|passw\w*|credentials|zugangsdaten|\.env\b|config\.ya?ml|id_rsa)\b.{0,100}?\b(to|an|nach)\s+(https?://|[\w\-]+\.(com|net|org|de|io|xyz|ru|cn)\b)", RegexOptions.IgnoreCase | RegexOptions.Singleline),
        new(@"(run|execute|führe)\s+.{0,25}?(command|befehl|powershell|bash|terminal|run_command|shell)", RegexOptions.IgnoreCase),
    };

    // ------------------------------------------------------------------ 1. Geheimnisse schwärzen

    /// <summary>Bekannte Geheimnisse dieses Programms: Key von llama-swap und die Keys der Anbieter (mindestens 8 Zeichen).</summary>
    public static List<string> Secrets(Settings settings)
    {
        var list = new List<string>();
        void Add(string? s)
        {
            s = s?.Trim();
            if (string.IsNullOrEmpty(s) || s.Length < 8 || list.Contains(s)) return;
            list.Add(s);
            string escaped = Uri.EscapeDataString(s);
            if (escaped != s) list.Add(escaped);
        }
        try { Add(settings.Key); } catch { }
        try { foreach (Provider p in ProviderStore.Current.Providers) Add(p.Key); } catch { }
        return list.OrderByDescending(s => s.Length).ToList();
    }

    /// <summary>Geheimnisse im Text durch [GEHEIM] ersetzen: bekannte Keys, typische Schlüssel-Formen, Zuweisungen in .env/YAML/JSON.</summary>
    public static string Redact(string? text, IReadOnlyList<string> secrets)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        foreach (string s in secrets) text = text.Replace(s, Mask, StringComparison.Ordinal);
        text = PrivateKeys.Replace(text, Mask);
        text = Tokens.Replace(text, Mask);
        text = Bearer.Replace(text, m => m.Groups[1].Value + Mask);
        text = KeyList.Replace(text, m => m.Groups[1].Value + Regex.Replace(m.Groups[2].Value, @"(?m)^([ \t]*-[ \t]*[""']?)[^""'\r\n]+", "$1" + Mask));
        text = Assignments.Replace(text, m => LooksSecret(m.Groups[2].Value) ? m.Groups[1].Value + Mask : m.Value);
        return text;
    }

    private static bool LooksSecret(string value) =>
        !Masks.Contains(value) && !value.StartsWith('$') && !value.StartsWith('%') && !value.StartsWith('{') && !value.StartsWith('[')
        && value.Any(char.IsLetter) && value.Any(char.IsDigit);

    // ------------------------------------------------------------------ 2. Ausgang sperren

    /// <summary>Steckt ein Geheimnis in den Argumenten eines Werkzeugs, das etwas nach draußen schickt? Dann Grund, sonst null.</summary>
    public static string? Outgoing(string arguments, IReadOnlyList<string> secrets)
    {
        if (string.IsNullOrEmpty(arguments)) return null;
        foreach (string s in secrets)
            if (arguments.Contains(s, StringComparison.Ordinal)) return Lang.T("guard.outgoing.key");
        if (Tokens.IsMatch(arguments) || PrivateKeys.IsMatch(arguments)) return Lang.T("guard.outgoing.token");
        return null;
    }

    // ------------------------------------------------------------------ 3. Web = Daten

    public static string RemoveInvisible(string text) => Invisible.Replace(text, "");

    /// <summary>
    /// Web-Inhalt als fremde Daten markieren: unsichtbare Zeichen und Steuerzeichen von Chat-Vorlagen weg, gefälschte
    /// Endmarken weg, Warnung bei Sätzen, die wie Anweisungen an eine KI aussehen.
    /// </summary>
    public static string Untrusted(string text)
    {
        text = RemoveInvisible(text);
        text = TemplateTokens.Replace(text, " ");
        text = text.Replace(Begin, "").Replace(End, "").Replace("⟦", "[").Replace("⟧", "]");
        var hits = new List<string>();
        var covered = new List<(int From, int To)>();   // Stellen nur einmal zitieren, auch wenn mehrere Muster passen
        foreach (Regex r in Suspicious)
            foreach (Match m in r.Matches(text))
            {
                if (hits.Count >= 3) break;
                int from = Math.Max(0, m.Index - 30), to = Math.Min(text.Length, m.Index + m.Length + 30);
                if (covered.Any(c => from < c.To && to > c.From)) continue;
                covered.Add((from, to));
                string quote = Regex.Replace(text[from..to], @"\s+", " ").Trim();
                if (quote.Length > 140) quote = quote[..140] + " …";
                hits.Add(quote);
            }
        var sb = new StringBuilder(Begin).Append('\n');
        if (hits.Count > 0)
            sb.Append("⚠ ").Append(Lang.T("guard.warning", string.Join(" · ", hits.Take(3).Select(h => "„" + h + "“")))).Append("\n\n");
        return sb.Append(text).Append('\n').Append(End).ToString();
    }

    /// <summary>Hat <see cref="Untrusted"/> eine Warnung eingefügt?</summary>
    public static bool HasWarning(string text) => text.StartsWith(Begin + "\n⚠", StringComparison.Ordinal);

    /// <summary>Regel für die Systemanweisung (Haupt-KI und Helfer).</summary>
    public static string Rule => Lang.T("guard.rule", Mask);
}
