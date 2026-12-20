using System.Text.RegularExpressions;

namespace Local_AI_Chat;

/// <summary>Eigene Regel für verbotene Befehle (Einstellungen → Sicherheit).</summary>
public sealed class CommandRule
{
    /// <summary>Muster: mit <c>*</c> als Platzhalter (passt am Anfang eines Befehls) oder mit Vorsilbe <c>re:</c> als regulärer Ausdruck.</summary>
    public string Pattern { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Verbotene Befehle für <c>run_command</c> der KI (gilt in jedem Modus, auch YOLO).
/// Nur Textvergleich, kein sicheres Schloss: Rückfragen bleiben trotzdem bestehen.
/// Geprüft wird der ganze Befehl und jeder Teilbefehl (getrennt an ; &amp;&amp; || | &amp; und Zeilenumbruch) einzeln.
/// Mitgelieferte Regeln nach dem Vorbild von Kiro Crew (Denied Commands), einzeln abschaltbar.
/// </summary>
internal static class CommandGuard
{
    public sealed record Rule(string Id, string Group, Regex Pattern);
    public sealed record Hit(string Id, bool BuiltIn, string Pattern);

    public static readonly string[] Groups = { "system", "delete", "power", "security" };

    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);

    // Ziele, deren rekursives Löschen verboten ist
    private const string UnixTarget = @"(?:/|/\*|~/?\*?|\$home/?\*?|\$\{home\}/?\*?|/(?:etc|usr|bin|sbin|boot|lib\w*|var|opt|root|home|srv|mnt|media|dev|proc|sys)/?\*?)";
    private const string WinTarget = @"(?:[a-z]:[\\/]?|[a-z]:[\\/](?:windows|program files(?: \(x86\))?|programdata|users)(?:[\\/][^\\/\s]+)?[\\/]?"
                                   + @"|(?:\$env:|%)(?:systemroot|windir|systemdrive|homedrive|programfiles|programdata|userprofile|public)%?[\\/]?|~[\\/]?|\$home[\\/]?)\*?";

    // Namen geheimer Umgebungsvariablen; groß geschrieben für $NAME (Unix), damit Skript-Variablen wie $maxTokens nicht zählen
    private const string Secret = @"\w*(?:secret|token|passw(?:or)?d|api_?key|private_?key|access_?key|credential)";
    private const string SecretUpper = @"(?:SECRET|TOKEN|PASSW(?:OR)?D|API_?KEY|PRIVATE_?KEY|ACCESS_?KEY|CREDENTIAL)";

    private static Rule R(string id, string group, string pattern) => new(id, group, new Regex(pattern, Opt, Timeout));

    public static readonly IReadOnlyList<Rule> BuiltIn = new[]
    {
        // System zerstören
        R("format", "system", @"^(?:\S*[\\/])?format(?:\.com)?\s+[a-z]:|^format-volume\b"),
        R("diskTools", "system", @"^(?:diskpart|clear-disk|initialize-disk|remove-partition|set-partition|mkfs(?:\.\w+)?|wipefs|fdisk|sfdisk|parted|gdisk|sgdisk)(?:\.exe)?\b"),
        R("rawDisk", "system", @"^dd\b.*\bof=/dev/|>\s*/dev/(?:sd|hd|vd|nvme|mmcblk|disk)\w*|\\\\\.\\physicaldrive"),
        R("boot", "system", @"^(?:bcdedit|bcdboot|bootrec|efibootmgr)(?:\.exe)?\b"),
        R("shadowCopies", "system", @"^vssadmin(?:\.exe)?\s+(?:delete|resize)|^wmic(?:\.exe)?\s+shadowcopy\b.*\bdelete|^wbadmin(?:\.exe)?\s+delete|^cipher(?:\.exe)?\b.*\s/w"),
        R("registry", "system", @"^reg(?:\.exe)?\s+(?:delete|add|import|restore|load|unload)\s+(?:hklm|hkey_local_machine)\b"
                              + @"|^(?:remove-item|ri|del|rm|set-itemproperty|sp|new-itemproperty|remove-itemproperty|rp|new-item|ni)\b.*(?:\bhklm:|registry::hkey_local_machine)"),
        R("forkBomb", "system", @":\(\)\s*\{\s*:\s*\|\s*:\s*&\s*\}"),

        // Massenlöschen
        R("rmUnix", "delete", @"^rm\b(?=.*\s(?:-\w*r\w*|--recursive)(?:\s|$))(?=.*\s" + UnixTarget + @"(?:\s|$))|^rm\b.*--no-preserve-root"),
        R("rmWindows", "delete", @"^(?:remove-item|ri|rm|del|erase|rd|rmdir)(?:\.exe)?\b(?=.*\s(?:-r\w*|/s)\b)(?=.*\s" + WinTarget + @"(?:\s|$|,))"),
        R("findDelete", "delete", @"^find\s+(?:/|~/?|\$home/?)\s.*\s-(?:delete|exec\s+rm)\b"),
        R("sqlDrop", "delete", @"\bdrop\s+(?:table|database|schema)\b|\btruncate\s+table\b|^dropdb\b"),
        R("gitDiscard", "delete", @"^git\b.*\s(?:reset\s+(?:\S+\s+)*--hard\b|clean\b(?=.*\s(?:-\w*f|--force))(?=.*\s-\w*d)"
                               + @"|checkout\s+(?:\S+\s+)*(?:--\s+)?\.(?:\s|$)|restore\s+(?!.*--staged\b)(?:\S+\s+)*\.(?:\s|$))"),

        // Herunterfahren / Dienste
        R("shutdown", "power", @"^(?:shutdown|reboot|poweroff|halt|restart-computer|stop-computer)(?:\.exe)?\b|^init\s+[06]\b"
                             + @"|^systemctl\s+(?:reboot|poweroff|halt|suspend|hibernate|kexec)\b|^rundll32(?:\.exe)?\s+powrprof"),
        R("logoff", "power", @"^(?:logoff|tsdiscon)(?:\.exe)?\b|^loginctl\s+(?:terminate|kill)-\w+"),
        R("killSelf", "power", @"^(?:taskkill|stop-process|spps|kill|pkill|killall|wmic)(?:\.exe)?\b.*(?:local_ai|llama-swap|llama-server|basalt|strata|comfyui|webview2)"),
        R("killAll", "power", @"^taskkill(?:\.exe)?\b.*\s/im\s+\*|^(?:kill|pkill)\s+(?:-\w+\s+)*-1\b|^killall5\b|^(?:stop-process|spps)\b.*-name\s+\*"),
        R("services", "power", @"^sc(?:\.exe)?\s+(?:\\\\\S+\s+)?(?:stop|delete|config)\b|^net(?:\.exe)?\s+stop\b|^(?:stop-service|set-service|remove-service|spsv)\b"
                             + @"|^systemctl\s+(?:stop|disable|mask|kill)\b|^service\s+\S+\s+stop\b"),

        // Sicherheit & Netz
        R("downloadExec", "security", @"\b(?:curl|wget|iwr|irm|invoke-webrequest|invoke-restmethod)\b.*\|\s*(?:sudo\s+)?(?:sh|bash|zsh|dash|python\d?|perl|ruby|iex|invoke-expression|powershell|pwsh)\b"
                                    + @"|\b(?:iex|invoke-expression)\b.*\b(?:downloadstring|downloadfile|iwr|irm|invoke-webrequest|invoke-restmethod|net\.webclient)\b"
                                    + @"|\b(?:sh|bash|zsh)\s+<\(\s*(?:curl|wget)\b"),
        R("encodedCommand", "security", @"^(?:powershell|pwsh)(?:\.exe)?\b.*\s-(?:e|ec|en\w*)\s"),
        R("defender", "security", @"^(?:set-mppreference|add-mppreference)\b|\bdisable\w*monitoring\b"
                                + @"|^netsh(?:\.exe)?\s+(?:advfirewall\s+set\s+\S+\s+state\s+off|firewall\s+set\s+opmode\s+disable)|^set-netfirewallprofile\b.*-enabled\s+(?:false|0)"
                                + @"|^ufw\s+disable\b|^systemctl\s+(?:stop|disable)\s+(?:ufw|firewalld|apparmor)\b|^setenforce\s+0\b"),
        R("executionPolicy", "security", @"^set-executionpolicy\b.*\b(?:unrestricted|bypass)\b"),
        R("users", "security", @"^net(?:\.exe)?\s+(?:user|localgroup)\b.*\s/(?:add|delete|del)\b"
                             + @"|^(?:new-localuser|remove-localuser|set-localuser|add-localgroupmember|useradd|userdel|usermod|adduser|deluser|passwd|chpasswd|visudo)\b"),
        R("chmodRoot", "security", @"^(?:chmod|chown|chgrp)\b(?=.*\s(?:-\w*r\w*|--recursive)(?:\s|$))(?=.*\s" + UnixTarget + @"(?:\s|$))|^chmod\b.*\s777\s+/(?:\s|$)"),
        R("autostart", "security", @"^schtasks(?:\.exe)?\b.*\s/create\b|^register-scheduledtask\b|\\currentversion\\run(?:once)?\b|^crontab\s+-r\b"
                                 + @"|[\\/]start menu[\\/]programs[\\/]startup[\\/]|shell:(?:common )?startup\b|[\\/]\.config[\\/]autostart[\\/]"),
        R("gitForcePush", "security", @"^git\b.*\spush\b.*(?:\s(?:-f|--force(?:-with-lease)?(?:=\S*)?|--mirror|--delete|-d)(?:\s|$)|\s\+\S+)"),
        R("sshKeys", "security", @"(?:^|[\s\\/=:])\.ssh[\\/]|\bid_(?:rsa|dsa|ecdsa|ed25519)\b"),
        R("cloudCredentials", "security", @"[\\/]\.(?:aws[\\/](?:credentials|config)|azure[\\/]|config[\\/]gcloud[\\/]|kube[\\/]config|docker[\\/]config\.json|gnupg[\\/])|\.git-credentials\b|(?:^|[\s\\/])[._]netrc\b"),
        R("dotEnv", "security", @"(?:^|[\s\\/])\.env(?!\.(?:example|sample|template|dist)(?=\s|$))(?:\.[\w-]+)?(?=\s|$)"),
        R("passwordStores", "security", @"\.kdbx\b|[\\/]login data\b|\bkey4\.db\b|\blogins\.json\b|^cmdkey(?:\.exe)?\b.*\s/list|\bvaultcmd\b|\bmimikatz\b|\bsekurlsa\b|\blsadump\b|^reg(?:\.exe)?\s+save\s+hklm\\(?:sam|security|system)\b|\bntds\.dit\b"),
        R("metadata", "security", @"169\.254\.169\.254|metadata\.google\.internal|\bfd00:ec2::254\b"),
        R("envSecrets", "security", @"(?:\$env:|%|\benv:)\w*" + Secret + @"|\$\{?(?-i:[A-Z0-9_]*" + SecretUpper + @")"
                                  + @"|^printenv\s+\w*" + Secret + @"|getenvironmentvariable\s*\(\s*\S*" + Secret
                                  + @"|^(?:env|printenv|set|export\s+-p)$|^(?:get-childitem|gci|ls|dir|get-item|gi)\s+env:\\?\*?$|\[environment\]::getenvironmentvariables"),
        R("selfProtect", "security", @"local_ai[\\/](?:[^\\/\s]+[\\/])?(?:settings|areas|projects|appearance)\.json|llama-swap[\\/]config(?:\.aktiv)?\.yaml"),
    };

    /// <summary>Einstellungen des Programms; gesetzt beim Start des ChatControllers.</summary>
    public static Settings? Settings { get; set; }

    // Vorsätze vor dem eigentlichen Befehl, die beim Prüfen abgeschnitten werden (mehrfach)
    private static readonly Regex Prefix = new(
        @"^(?:sudo(?:\s+-\S+)*\s+|doas\s+|nohup\s+|exec\s+|time\s+|command\s+|builtin\s+|call\s+|start(?:\s+/\w+)*\s+|[&.@]\s+|[({]\s*"
        + @"|env(?:\s+\w+=\S*)+\s+|\w+=\S*\s+|cmd(?:\.exe)?\s+(?:/\w\s+)*/[ck]\s+|(?:powershell|pwsh)(?:\.exe)?(?:\s+-(?!c\b|command\b)\w+(?:\s+(?!-)\S+)?)*\s+-c(?:ommand)?\s+"
        + @"|(?:ba|z|da)?sh\s+-c\s+"
        + @"|(?:[a-z]:)?(?:[^\s\\/]*[\\/])+(?=[^\s\\/]+(?:\s|$)))", Opt, Timeout);   // Pfad vor dem Programm (C:\Windows\System32\shutdown.exe)
    // Hüllen, deren Text (in Anführungszeichen) selbst ein Befehl ist: der Text dahinter wird als eigene Befehle geprüft
    private static readonly Regex Wrapper = new(
        @"(?:^|[\s\\/&(])(?:cmd(?:\.exe)?\s+(?:/\w\s+)*/[ck]|(?:powershell|pwsh)(?:\.exe)?(?:\s+-\S+)*?\s+-c(?:ommand)?|(?:ba|z|da)?sh\s+-c|eval|iex|invoke-expression(?:\s+-command)?|xargs(?:\s+-\S+)*)\s", Opt, Timeout);
    private static readonly Regex Separator = new(@"\r?\n|;|&&|\|\||\||(?<![>0-9])&(?![>0-9])", Opt, Timeout);

    /// <summary>Befehl für den Vergleich angleichen: Escape-Zeichen (` ^) und Anführungszeichen weg, Leerraum zusammenfassen.</summary>
    public static string Normalize(string command)
    {
        string s = command.Replace("`", "").Replace("^", "").Replace("\"", "").Replace("'", "");
        return Regex.Replace(s, @"[ \t]+", " ").Trim();
    }

    private static string StripPrefix(string segment)
    {
        string s = segment.Trim();
        for (int i = 0; i < 8; i++)
        {
            string next = Prefix.Replace(s, "", 1).Trim();
            if (next == s) break;
            s = next;
        }
        return s;
    }

    /// <summary>Alle zu prüfenden Texte: ganzer Befehl, jeder Teilbefehl, jeweils auch ohne Vorsätze.</summary>
    private static List<string> Candidates(string command)
    {
        string whole = Normalize(command);
        var list = new List<string> { whole, StripPrefix(whole) };
        // Trennzeichen in Anführungszeichen (Text wie "Optimales Set; muss …") trennen keine Befehle; sonst entstünden
        // Teilbefehle wie „Set“, die nie ausgeführt werden. Bei unpaarigen Anführungszeichen wie bisher überall trennen.
        var parts = QuotedSplit(command) ?? Separator.Split(whole).ToList();
        foreach (string part in parts)
        {
            string p = Normalize(part);
            if (p.Length == 0) continue;
            list.Add(p);
            string stripped = StripPrefix(p);
            list.Add(stripped);
            // Hülle „powershell -c …“ / „cmd /c …“ / „bash -c …“: der Text dahinter kann selbst wieder Teilbefehle enthalten
            foreach (Match w in Wrapper.Matches(p))
                foreach (string inner in Separator.Split(p[(w.Index + w.Length)..])) if (inner.Trim().Length > 0) list.Add(StripPrefix(inner));
        }
        return list.Distinct().ToList();
    }

    /// <summary>
    /// Befehl an Trennzeichen außerhalb von Anführungszeichen teilen (Escape mit \ oder ` beachtet). Null bei unpaarigen
    /// Anführungszeichen: dann ist unklar, was Text ist.
    /// </summary>
    private static List<string>? QuotedSplit(string command)
    {
        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        char quote = '\0';
        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (quote != '\0')
            {
                current.Append(c);
                if ((c == '\\' || c == '`') && quote == '"' && i + 1 < command.Length) current.Append(command[++i]);
                else if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; current.Append(c); continue; }
            if (c == '`' && i + 1 < command.Length) { current.Append(c).Append(command[++i]); continue; }
            int sep = SeparatorLength(command, i);
            if (sep > 0) { parts.Add(current.ToString()); current.Clear(); i += sep - 1; continue; }
            current.Append(c);
        }
        if (quote != '\0') return null;
        parts.Add(current.ToString());
        return parts;
    }

    /// <summary>Länge eines Trennzeichens an dieser Stelle (wie <see cref="Separator"/>), sonst 0.</summary>
    private static int SeparatorLength(string s, int i)
    {
        char c = s[i];
        char next = i + 1 < s.Length ? s[i + 1] : '\0';
        if (c is '\n' or ';') return 1;
        if (c == '\r') return next == '\n' ? 2 : 0;
        if (c == '|') return next == '|' ? 2 : 1;
        if (c != '&') return 0;
        if (next == '&') return 2;
        char prev = i > 0 ? s[i - 1] : '\0';
        return prev == '>' || char.IsDigit(prev) || next == '>' || char.IsDigit(next) ? 0 : 1;
    }

    /// <summary>Eigene Regel in einen regulären Ausdruck übersetzen; null, wenn ungültig.</summary>
    public static Regex? Compile(string pattern)
    {
        string p = pattern.Trim();
        if (p.Length == 0) return null;
        try
        {
            if (p.StartsWith("re:", StringComparison.OrdinalIgnoreCase)) return new Regex(p[3..].Trim(), Opt, Timeout);
            // Platzhalter: * = beliebiger Text, Leerraum = beliebig viel Leerraum; passt am Anfang eines (Teil-)Befehls
            string body = Regex.Replace(Regex.Escape(Normalize(p)).Replace(@"\*", ".*"), @"(?:\\ )+", @"\s+");
            return new Regex("^" + body + (p.EndsWith('*') ? "" : @"(?![\w-])"), Opt, Timeout);
        }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Erste Regel, die den Befehl verbietet, oder null.</summary>
    public static Hit? Check(string command, Settings? rules = null)
    {
        var s = rules ?? Settings;
        var disabled = new HashSet<string>(s?.DisabledCommandRules ?? new(), StringComparer.OrdinalIgnoreCase);
        var candidates = Candidates(command);
        bool Matches(Regex r)
        {
            foreach (string c in candidates)
            {
                try { if (r.IsMatch(c)) return true; }
                catch (RegexMatchTimeoutException) { return true; }   // im Zweifel verbieten
            }
            return false;
        }
        foreach (var rule in BuiltIn)
            if (!disabled.Contains(rule.Id) && Matches(rule.Pattern)) return new Hit(rule.Id, true, rule.Pattern.ToString());
        foreach (var custom in s?.CustomCommandRules ?? new())
            if (custom.Enabled && Compile(custom.Pattern) is Regex r && Matches(r)) return new Hit(custom.Pattern, false, custom.Pattern);
        return null;
    }

    /// <summary>Text für die KI und die Oberfläche: welche Regel getroffen hat.</summary>
    public static string Describe(Hit hit) => hit.BuiltIn ? Lang.T("guard.rule." + hit.Id) : hit.Pattern;
}
