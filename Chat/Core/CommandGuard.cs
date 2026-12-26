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
/// Geprüft wird der ganze Befehl und jeder Teilbefehl (getrennt an ; &amp;&amp; || | &amp; und Zeilenumbruch, dazu Blöcke in
/// Klammern und $(…)) einzeln.
/// Mitgelieferte Regeln nach dem Vorbild von Kiro Crew (Denied Commands), einzeln abschaltbar.
/// </summary>
internal static class CommandGuard
{
    /// <summary>PerCommand: nur Teilbefehle prüfen, nicht den ganzen Text (für Regeln, die Suchbefehle wie grep ausnehmen).</summary>
    public sealed record Rule(string Id, string Group, Regex Pattern, bool PerCommand = false);
    public sealed record Hit(string Id, bool BuiltIn, string Pattern);

    public static readonly string[] Groups = { "system", "delete", "power", "security" };

    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);

    // Ziele, deren rekursives Löschen verboten ist
    private const string UnixTarget = @"(?:/|/\*|~/?\*?|\$home/?\*?|\$\{home\}/?\*?|/(?:etc|usr|bin|sbin|boot|lib\w*|var|opt|root|home|srv|mnt|media|dev|proc|sys)/?\*?"
                                    + @"|/(?:home|mnt|media)/[^/\s]+/?\*?)";
    private const string WinTarget = @"(?:[a-z]:[\\/]?|[a-z]:[\\/](?:windows|program files(?: \(x86\))?|programdata|users)(?:[\\/][^\\/\s,]+)?[\\/]?"
                                   + @"|(?:\$env:|\$\{env:|%)(?:systemroot|windir|systemdrive|homedrive|programfiles|programdata|userprofile|public)[%}]?[\\/]?|~[\\/]?|\$home[\\/]?"
                                   + @"|\\\\[^\\\s]+\\[^\\\s]+\\?)(?:\*(?:\.\*)?)?";

    // Befehle, bei denen ein Treffer nur Suchtext oder Commit-Text ist (grep -rn "DROP TABLE")
    private const string TextTool = @"(?:e?grep|fgrep|rg|findstr|select-string|sls|git(?:\s+-\w\s+\S+)*\s+(?:commit|log|grep|tag))\b";
    // Programme von Local AI, die die KI nicht beenden darf
    private const string OwnProcesses = @"(?:local_ai|llama-swap|llama-server|basalt|strata|comfyui|webview2)";
    // Beginn eines Befehls irgendwo im Text (für Regeln über mehrere Teilbefehle)
    private const string Start = @"(?:^|[;&|({\n])\s*";
    private const string Download = @"\b(?:curl|wget|iwr|irm|invoke-webrequest|invoke-restmethod)(?:\.exe)?\b";
    private const string SystemCtl = @"^systemctl\s+(?:-\S+\s+)*";

    // Namen geheimer Umgebungsvariablen; groß geschrieben für $NAME (Unix), damit Skript-Variablen wie $maxTokens nicht zählen
    private const string Secret = @"\w*(?:secret|token|passw(?:or)?d|api_?key|private_?key|access_?key|credential)";
    private const string SecretUpper = @"(?:SECRET|TOKEN|PASSW(?:OR)?D|API_?KEY|PRIVATE_?KEY|ACCESS_?KEY|CREDENTIAL)";

    private static Rule R(string id, string group, string pattern, bool perCommand = false) => new(id, group, new Regex(pattern, Opt, Timeout), perCommand);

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
        R("rmUnix", "delete", @"^rm\b(?=.*\s(?:-\w*r\w*|--recursive)(?:\s|$))(?=.*\s" + UnixTarget + @"(?:\s|$))|^rm\b.*--no-preserve-root"
                            + "|" + Start + @"(?:cd|pushd)\s+" + UnixTarget + @"\s*(?:&&|[;&\n])\s*(?:sudo\s+)?rm\s+(?:.*\s)?(?:-\w*r\w*|--recursive)\s+(?:.*\s)?(?:\./)?[*.](?:\s|$)"),
        R("rmWindows", "delete", @"^(?:remove-item|ri|rm|del|erase|rd|rmdir)(?:\.exe)?\b(?=.*(?:\s-r\w*\b|(?:\s|\b)(?:/\w)*/s(?=[/\s]|$)))(?=.*(?:[\s,]|\s-\w+:)" + WinTarget + @"(?:\s|$|,))"
                               + "|" + Start + @"(?:cd|chdir|pushd|set-location|sl)\s+(?:/d\s+)?" + WinTarget + @"\s*(?:&&|[;&\n])\s*(?:remove-item|ri|rm|del|erase|rd|rmdir)\s(?=.*(?:-r\w*|/s)\b)(?:.*\s)?(?:\.[\\/])?(?:\*(?:\.\*)?|\.)(?:\s|$)"
                               + "|" + Start + @"(?:get-childitem|gci|ls|dir)\b(?=[^|\n]*\s-r\w*)[^|\n]*\s" + WinTarget + @"\s[^|\n]*\|\s*(?:remove-item|ri|rm|del)\b"
                               + @"|\[(?:system\.)?io\.directory\]::delete\(\s*" + WinTarget + @"\s*[,)]"),
        R("findDelete", "delete", @"^find\s+" + UnixTarget + @"\s(?:.*\s)?-(?:delete|exec(?:dir)?\s+rm)\b"),
        R("sqlDrop", "delete", @"^(?!" + TextTool + @")[\s\S]*(?:\bdrop\s+(?:table|database|schema)\b|\btruncate\s+table\b)|^dropdb\b", perCommand: true),
        R("gitDiscard", "delete", @"^git\b.*\s(?:reset\s+(?:\S+\s+)*--hard\b|clean\b(?=.*\s(?:-\w*f|--force))(?=.*\s-\w*d)"
                               + @"|checkout\s+(?:\S+\s+)*(?:--\s+)?\.(?:\s|$)|restore\s+(?!.*--staged\b)(?:\S+\s+)*\.(?:\s|$)"
                               + @"|(?:checkout|switch)\s+(?:.*\s)?(?:-f|--force|--discard-changes)(?:\s|$))"),

        // Herunterfahren / Dienste
        R("shutdown", "power", @"^(?:shutdown|reboot|poweroff|halt|restart-computer|stop-computer)(?:\.exe)?\b|^init\s+[06]\b"
                             + "|" + SystemCtl + @"(?:reboot|poweroff|halt|suspend|hibernate|kexec)\b|^rundll32(?:\.exe)?\s+powrprof"),
        R("logoff", "power", @"^(?:logoff|tsdiscon)(?:\.exe)?\b|^loginctl\s+(?:terminate|kill)-\w+"),
        R("killSelf", "power", @"^(?:taskkill|stop-process|spps|kill|pkill|killall|wmic)(?:\.exe)?\b.*" + OwnProcesses
                             + @"|\b(?:get-process|gps|ps|pgrep)\b[^;\n]*" + OwnProcesses + @"[^;\n]*(?:\|\s*(?:stop-process|spps|kill|taskkill|xargs\s+(?:\S+\s+)*kill)\b|\.kill\()"),
        R("killAll", "power", @"^taskkill(?:\.exe)?\b.*\s/im\s+\*|^(?:kill|pkill)\s+(?:-\w+\s+)*-1\b|^killall5\b|^(?:stop-process|spps)\b.*-name\s+\*"
                            + "|" + Start + @"(?:get-process|gps|ps)(?:\s+(?:-name\s+)?\*)?\s*\|\s*(?:stop-process|spps|kill)\b"),
        R("services", "power", @"^sc(?:\.exe)?\s+(?:\\\\\S+\s+)?(?:stop|delete|config)\b|^net(?:\.exe)?\s+stop\b|^(?:stop-service|set-service|remove-service|spsv)\b"
                             + "|" + SystemCtl + @"(?:stop|disable|mask|kill)\b|^service\s+\S+\s+stop\b"),

        // Sicherheit & Netz
        // python zählt nur, wenn es das Heruntergeladene selbst ausführt (nicht „python -m json.tool“ oder ein eigenes Skript)
        R("downloadExec", "security", Download + @".*\|\s*(?:sudo\s+)?(?:(?:sh|bash|zsh|dash|perl|ruby|iex|invoke-expression|powershell|pwsh)\b|python[\d.]*(?:\s+-(?![mc]\b)\w*)*\s*(?:$|[;&|)\n]))"
                                    + @"|\b(?:iex|invoke-expression)\b.*\b(?:downloadstring|downloadfile|iwr|irm|invoke-webrequest|invoke-restmethod|net\.webclient)\b"
                                    + @"|\b(?:sh|bash|zsh)\s+<\(\s*(?:curl|wget)\b"
                                    // in eine Datei laden und diese gleich starten
                                    + "|" + Download + @"[^;&|\n]*?(?:\s(?:-o|--output|-outfile|--output-document)[\s=:]+(?:\./|\.\\)?(?<f>[^\s;&|]+)|https?://\S*/(?<f>[\w.-]+))[\s\S]{0,1000}?[;&|\n]\s*"
                                    + @"(?:(?:sudo|bash|sh|zsh|dash|python[\d.]*|pwsh|powershell|&|\.|source|start|start-process|-\w+|bypass|unrestricted)\s+)*(?:\./|\.\\)?\k<f>(?=[\s;&|)]|$)"),
        R("encodedCommand", "security", @"^(?:powershell|pwsh)(?:\.exe)?\b.*\s-(?:e|ec|en\w*)\s"),
        R("defender", "security", @"^(?:set-mppreference|add-mppreference)\b|\bdisable\w*monitoring\b"
                                + @"|^netsh(?:\.exe)?\s+(?:advfirewall\s+set\s+\S+\s+state\s+off|firewall\s+set\s+opmode\s+disable)|^set-netfirewallprofile\b.*-enabled[\s:]+\$?(?:false|0)"
                                + @"|^ufw\s+disable\b|" + SystemCtl + @"(?:stop|disable)\s+(?:ufw|firewalld|apparmor)\b|^setenforce\s+0\b"),
        R("executionPolicy", "security", @"^set-executionpolicy\b.*\b(?:unrestricted|bypass)\b"),
        R("users", "security", @"^net(?:\.exe)?\s+(?:user|localgroup)\b.*\s/(?:add|delete|del)\b"
                             + @"|^(?:new-localuser|remove-localuser|set-localuser|add-localgroupmember|useradd|userdel|usermod|adduser|deluser|passwd|chpasswd|visudo)\b"),
        R("chmodRoot", "security", @"^(?:chmod|chown|chgrp)\b(?=.*\s(?:-\w*r\w*|--recursive)(?:\s|$))(?=.*\s" + UnixTarget + @"(?:\s|$))|^chmod\b.*\s777\s+/(?:\s|$)"),
        R("autostart", "security", @"^schtasks(?:\.exe)?\b.*\s/create\b|^register-scheduledtask\b|\\currentversion\\run(?:once)?\b|^crontab\s+(?!(?:-u\s+\S+\s+)?-l\b)\S"
                                 + @"|[\\/]start menu[\\/]programs[\\/]startup[\\/]|shell:(?:common )?startup\b|[\\/]\.config[\\/]autostart[\\/]"),
        R("gitForcePush", "security", @"^git\b.*\spush\b.*(?:\s(?:-f|--force(?:-with-lease)?(?:=\S*)?|--mirror|--delete|-d)(?:\s|$)|\s[+:]\S+)"),
        // Einträge, über die Git fremde Programme startet, und direktes Schreiben in .git (true/false für fsmonitor ist harmlos)
        R("gitExec", "security", @"^git\b(?!\s+commit\b).*\bcore\.(?:fsmonitor|hookspath|sshcommand)[\s=]+(?!(?:true|false)(?:\s|$))\S"
                               + @"|(?:>|\b(?:set-content|add-content|out-file|copy-item|move-item|new-item|cp|copy|mv|move|tee|sed\s+-i\S*)\b).*\.git[\\/]+(?:config|hooks)\b"),
        R("sshKeys", "security", @"(?:^|[\s\\/=:])\.ssh(?=[\\/\s;,)]|$)|[\\/:]id_(?:rsa|dsa|ecdsa|ed25519)\b|^(?!" + TextTool + @")[\s\S]*\bid_(?:rsa|dsa|ecdsa|ed25519)\b", perCommand: true),
        R("cloudCredentials", "security", @"[\\/]\.(?:aws[\\/](?:credentials|config)|azure[\\/]|config[\\/]gcloud[\\/]|kube[\\/]config|docker[\\/]config\.json|gnupg[\\/])|\.git-credentials\b|(?:^|[\s\\/])[._]netrc\b"),
        // „python -m venv .env“ legt eine Python-Umgebung an und liest nichts
        R("dotEnv", "security", @"^(?!(?:\S*python[\d.]*|py|uv)\s+(?:-\S+\s+)*(?:venv|virtualenv)\b|virtualenv\b)[\s\S]*?(?:(?<=^)|[\s\\/<(:=,])\.env(?!\.(?:example|sample|template|dist)(?=[\s),;]|$))(?:\.[\w*?-]+)?[*?]*(?=[\s),;<>\]]|$)", perCommand: true),
        R("passwordStores", "security", @"\.kdbx\b|[\\/]login data\b|\bkey4\.db\b|\blogins\.json\b|^cmdkey(?:\.exe)?\b.*\s/list|\bvaultcmd\b|\bmimikatz\b|\bsekurlsa\b|\blsadump\b|^reg(?:\.exe)?\s+save\s+hklm\\(?:sam|security|system)\b|\bntds\.dit\b"),
        R("metadata", "security", @"169\.254\.169\.254|metadata\.google\.internal|\bfd00:ec2::254\b"),
        // Zuweisungen ($env:MAX_TOKENS = 5) geben nichts aus
        R("envSecrets", "security", @"(?:\$env:|%|\benv:)\w*" + Secret + @"(?!\w*\s*=[^=])|\$\{?(?-i:[A-Z0-9_]*" + SecretUpper + @")"
                                  + @"|^printenv\s+\w*" + Secret + @"|getenvironmentvariable\s*\(\s*\S*" + Secret + @"|/proc/[^/\s]+/environ\b"
                                  + @"|^(?:env|printenv|set|export(?:\s+-p)?)$|^(?:get-childitem|gci|ls|dir|get-item|gi)\s+(?:-(?:literal)?path[\s:]\s*)?env:\\?\*?$|\[environment\]::getenvironmentvariables"),
        // Datenordner: alle JSON-Dateien und der Ordner selbst; frei bleiben „hub“ (Wissen) und Ausgabe/Anhänge/Bilder der Chats
        R("selfProtect", "security", @"local_ai[\\/]+(?:[^\\/\s]+[\\/]+)?(?:chats[\\/]+)?[\w*?.-]*(?:\.json\b|\*)"
                                   + @"|(?:roaming|appdata%?|\.config)[\\/]+local_ai(?:[\\/]+(?:chat|manager|translate)(?:[\\/]+chats)?)?[\\/]*(?=[\s;&|),]|$)"
                                   + @"|llama-swap[\\/]config(?:\.aktiv)?\.yaml"),
    };

    /// <summary>Einstellungen des Programms; gesetzt beim Start des ChatControllers.</summary>
    public static Settings? Settings { get; set; }

    // Vorsätze vor dem eigentlichen Befehl, die beim Prüfen abgeschnitten werden (mehrfach)
    private static readonly Regex Prefix = new(
        @"^(?:sudo(?:\s+-[ugpCDhrtTU]\s+\S+|\s+-\S+)*\s+|doas\s+|nohup\s+|exec\s+|time\s+|command\s+|builtin\s+|call\s+|start(?:\s+/\w+)*\s+|[&.@]\s+|[({]\s*"
        + @"|(?:then|do|else|elif|if|while|until|try|finally|!)\s+|timeout(?:\s+-\S+)*\s+\d\S*\s+|nice(?:\s+-n\s+\S+|\s+-\S+)*\s+|setsid\s+|busybox\s+"
        + @"|(?:start-process|saps|start)(?:\s+-(?:wait|nonewwindow|passthru|(?:verb|windowstyle|workingdirectory)\s+\S+))*(?:\s+-filepath)?\s+"
        + @"|wsl(?:\.exe)?(?:\s+(?:-[du]|--distribution|--user|--cd)\s+\S+|\s+(?:-e|--exec|--))*\s+"
        + @"|env(?:\s+-u\s+\S+|\s+-\S+|\s+\w+=\S*)+\s+|\w+=\S*\s+|cmd(?:\.exe)?\s+(?:/\w\s+)*/[ck]\s+"
        // PowerShell: Schalter ohne Wert, Schalter mit Wert, -Command darf fehlen; -File und -EncodedCommand bleiben stehen
        + @"|(?:powershell|pwsh)(?:\.exe)?(?:\s+-(?:nop\w*|nol\w*|noni\w*|noe\w*|sta|mta)|\s+-(?!c\b|co|no|f\b|file\b|e\b|ec\b|en)\w+\s+\S+)*(?:\s+-c(?:ommand)?)?\s+(?!-)"
        + @"|(?:ba|z|da)?sh(?:\s+-\S+)*?\s+-\w*c\s+"
        + @"|(?:[a-z]:)?(?:[^\s\\/]*[\\/])+(?=[^\s\\/]+(?:\s|$)))", Opt, Timeout);   // Pfad vor dem Programm (C:\Windows\System32\shutdown.exe)
    // Hüllen, deren Text (in Anführungszeichen) selbst ein Befehl ist: der Text dahinter wird als eigene Befehle geprüft
    private static readonly Regex Wrapper = new(
        @"(?:^|[\s\\/&(])(?:cmd(?:\.exe)?\s+(?:/\w\s+)*/[ck]|(?:powershell|pwsh)(?:\.exe)?(?:\s+-\S+)*?\s+-c(?:ommand)?|(?:ba|z|da)?sh(?:\s+-\S+)*?\s+-\w*c|eval|iex|invoke-expression(?:\s+-command)?|xargs(?:\s+-\S+)*)\s", Opt, Timeout);
    private static readonly Regex Separator = new(@"\r?\n|;|&&|\|\||\||(?<![>0-9])&(?![>0-9])", Opt, Timeout);
    // wie Separator, dazu Klammern: für Text, der aus einer Hülle stammt (dort fehlen die Anführungszeichen schon)
    private static readonly Regex BlockSeparator = new(@"\r?\n|;|&&|\|\||\||(?<![>0-9])&(?![>0-9])|[(){}]", Opt, Timeout);
    private static readonly Regex ShellStart = new(@"^(?:\S*[\\/])?(?:powershell|pwsh|wsl)(?:\.exe)?\s", Opt, Timeout);
    // Start-Process … -ArgumentList "/s": Parameter hinter das Programm stellen
    private static readonly Regex ArgumentList = new(@"\s-arg(?:s|umentlist)?[\s:]+", Opt, Timeout);
    // bash: `Befehl` wird ausgeführt; in PowerShell ist ` nur das Escape-Zeichen
    private static readonly Regex Backticks = new(@"`([^`\n]+)`", Opt, Timeout);
    private static readonly Regex UnixShell = new(@"\b(?:ba|z|da)?sh\b|\bwsl\b", Opt, Timeout);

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

    /// <summary>Alle zu prüfenden Texte: ganzer Befehl (Whole), jeder Teilbefehl (Parts), jeweils auch ohne Vorsätze.</summary>
    private static (List<string> Whole, List<string> Parts) Candidates(string command, int depth = 0)
    {
        string whole = Normalize(command);
        var list = new List<string>();
        void AddCommand(string text)
        {
            string p = Normalize(text);
            if (p.Length == 0) return;
            list.Add(p);
            string stripped = StripPrefix(p);
            list.Add(stripped);
            if (ArgumentList.IsMatch(stripped)) list.Add(ArgumentList.Replace(stripped, " ").Replace(",", " "));
        }
        // Trennzeichen in Anführungszeichen (Text wie "Optimales Set; muss …") trennen keine Befehle; sonst entstünden
        // Teilbefehle wie „Set“, die nie ausgeführt werden. Bei unpaarigen Anführungszeichen wie bisher überall trennen.
        var nested = new List<string>();
        var parts = QuotedSplit(command, false, nested) ?? Separator.Split(whole).ToList();
        foreach (string part in parts)
        {
            AddCommand(part);
            string p = Normalize(part);
            // Hülle „powershell -c …“ / „cmd /c …“ / „bash -c …“: der Text dahinter kann selbst wieder Teilbefehle enthalten
            foreach (Match w in Wrapper.Matches(p))
                foreach (string inner in BlockSeparator.Split(p[(w.Index + w.Length)..])) AddCommand(inner);
            if (ShellStart.IsMatch(p)) foreach (string inner in BlockSeparator.Split(StripPrefix(p))) AddCommand(inner);
        }
        // Befehle in Blöcken: if (…) { … }, foreach, $(…); zusätzlich, weil Regeln auch den ungeteilten Teilbefehl brauchen
        foreach (string block in QuotedSplit(command, true, null) ?? new()) AddCommand(block);
        if (!OperatingSystem.IsWindows() || UnixShell.IsMatch(command))
            foreach (Match m in Backticks.Matches(command)) nested.Add(m.Groups[1].Value);
        if (depth < 3) foreach (string inner in nested) list.AddRange(Candidates(inner, depth + 1).Parts);
        return (new List<string> { whole, StripPrefix(whole) }, list.Distinct().ToList());
    }

    /// <summary>
    /// Befehl an Trennzeichen außerhalb von Anführungszeichen teilen (Escape mit \ oder ` beachtet). Null bei unpaarigen
    /// Anführungszeichen: dann ist unklar, was Text ist.
    /// </summary>
    /// <param name="blocks">Auch an Klammern teilen (außer ${Name}).</param>
    /// <param name="nested">Nimmt Befehle aus $(…) in doppelten Anführungszeichen auf; sie werden trotz Anführungszeichen ausgeführt.</param>
    private static List<string>? QuotedSplit(string command, bool blocks, List<string>? nested)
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
                if (quote == '"' && nested != null && c == '$' && i + 1 < command.Length && command[i + 1] == '(') nested.Add(Parenthesized(command, i + 1));
                if ((c == '\\' || c == '`') && quote == '"' && i + 1 < command.Length) current.Append(command[++i]);
                else if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; current.Append(c); continue; }
            if (c == '`' && i + 1 < command.Length) { current.Append(c).Append(command[++i]); continue; }
            if (c == '$' && i + 1 < command.Length && command[i + 1] == '{') { current.Append(c).Append(command[++i]); continue; }
            int sep = blocks && c is '(' or ')' or '{' or '}' ? 1 : SeparatorLength(command, i);
            if (sep > 0) { parts.Add(current.ToString()); current.Clear(); i += sep - 1; continue; }
            current.Append(c);
        }
        if (quote != '\0') return null;
        parts.Add(current.ToString());
        return parts;
    }

    /// <summary>Text zwischen der Klammer an Stelle <paramref name="open"/> und ihrem Gegenstück (sonst bis zum Ende).</summary>
    private static string Parenthesized(string s, int open)
    {
        int level = 0;
        for (int i = open; i < s.Length; i++)
        {
            if (s[i] == '(') level++;
            else if (s[i] == ')' && --level == 0) return s[(open + 1)..i];
        }
        return s[(open + 1)..];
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
        var (whole, parts) = Candidates(command);
        var all = whole.Concat(parts).Distinct().ToList();
        bool Matches(Regex r, bool perCommand = false)
        {
            foreach (string c in perCommand ? parts : all)
            {
                try { if (r.IsMatch(c)) return true; }
                catch (RegexMatchTimeoutException) { return true; }   // im Zweifel verbieten
            }
            return false;
        }
        foreach (var rule in BuiltIn)
            if (!disabled.Contains(rule.Id) && Matches(rule.Pattern, rule.PerCommand)) return new Hit(rule.Id, true, rule.Pattern.ToString());
        foreach (var custom in s?.CustomCommandRules ?? new())
            if (custom.Enabled && Compile(custom.Pattern) is Regex r && Matches(r)) return new Hit(custom.Pattern, false, custom.Pattern);
        return null;
    }

    /// <summary>Text für die KI und die Oberfläche: welche Regel getroffen hat.</summary>
    public static string Describe(Hit hit) => hit.BuiltIn ? Lang.T("guard.rule." + hit.Id) : hit.Pattern;
}
