using System.Diagnostics;
using System.Text;

namespace Local_AI_Chat;

/// <summary>
/// Git-Konto aus den Einstellungen (je Nutzer, nichts fest im Programm). Gilt für Remotes auf <see cref="Host"/>, bei
/// gesetztem <see cref="Owner"/> nur für Repos dieses Besitzers (z. B. „raychan87“ auf github.com). Das HTTPS-Token liegt
/// nie hier, sondern im Anmeldespeicher von Git (Credential Manager).
/// </summary>
internal sealed class GitAccount
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    /// <summary>Anzeigename, z. B. „GitHub privat“.</summary>
    public string Name { get; set; } = "";
    /// <summary>Host ohne Protokoll, z. B. github.com oder git.example.de.</summary>
    public string Host { get; set; } = "";
    /// <summary>Optional: Besitzer/Organisation (erster Teil des Repo-Pfads); leer = alle Repos auf dem Host.</summary>
    public string Owner { get; set; } = "";
    /// <summary>Benutzername für HTTPS (und für den Anmeldespeicher).</summary>
    public string UserName { get; set; } = "";
    /// <summary>Autor der Commits (leer = Einstellung von git).</summary>
    public string AuthorName { get; set; } = "";
    public string Email { get; set; } = "";
    /// <summary>Privater SSH-Schlüssel (voller Pfad); leer = SSH wie in git/ssh eingerichtet.</summary>
    public string SshKey { get; set; } = "";
}

/// <summary>Ergebnis eines git-Aufrufs.</summary>
internal sealed record GitResult(int Code, string Out, string Err)
{
    public bool Ok => Code == 0;
    /// <summary>git verweigert das Repo, weil es einem anderen Benutzer gehört (z. B. Netzlaufwerk) und nicht freigegeben ist.</summary>
    public bool Untrusted => !Ok && Err.Contains("detected dubious ownership", StringComparison.Ordinal);
    /// <summary>Meldung für Nutzer bzw. KI: Fehlertext, sonst Ausgabe.</summary>
    public string Message => Untrusted ? Lang.T("git.untrusted") : (Ok ? Out : Err.Trim().Length > 0 ? Err : Out).Trim();
}

/// <summary>Repo gehört einem anderen Benutzer und ist nicht freigegeben (<see cref="GitResult.Untrusted"/>).</summary>
internal sealed class GitUntrustedException(string message) : Exception(message);

internal sealed record GitFile(string Path, string? OldPath, char Index, char Work)
{
    public bool Untracked => Index == '?';
    public bool Staged => Index is not (' ' or '?' or '!');
    public bool Changed => Work is not (' ' or '!') || Untracked;
}

internal sealed record GitStatus(string Branch, string? Upstream, int Ahead, int Behind, bool NoCommits, List<GitFile> Files);

internal sealed record GitCommit(string Hash, string Short, string Author, string Date, string Subject);

/// <summary>
/// Das installierte git (git.exe bzw. git) ohne Shell aufrufen. Nie interaktiv für die KI (GIT_TERMINAL_PROMPT=0,
/// GCM_INTERACTIVE=never); für Aktionen des Nutzers darf der Credential Manager sein Anmeldefenster zeigen.
/// </summary>
internal static class GitClient
{
    /// <summary>Höchstens so viele Zeichen Ausgabe je Aufruf (Diffs großer Dateien).</summary>
    public const int MaxOutput = 400_000;

    private static bool? available;

    /// <summary>
    /// Vom Nutzer freigegebene Repos mit fremdem Besitzer (Settings.TrustedRepos). Sie bekommen safe.directory nur für den
    /// einzelnen Aufruf; die globale Git-Konfiguration bleibt unverändert (Entscheidung des Nutzers 17.12.2026).
    /// </summary>
    public static IReadOnlyCollection<string> TrustedRepos { get; set; } = [];

    private static bool IsTrusted(string repo) => TrustedRepos.Contains(repo, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Ist git installiert? (einmal geprüft)</summary>
    public static bool Available
    {
        get
        {
            if (available is bool b) return b;
            // Synchron ohne async: wird auch im UI-Thread gefragt (Start), dort würde .GetResult() auf RunAsync verklemmen
            // (Fortsetzung wartet auf den blockierten UI-Thread) – so hing der Chat am 17.12.2026 bei „verbinde …“.
            try
            {
                using var p = Process.Start(new ProcessStartInfo("git", "--version")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                });
                if (p == null) available = false;
                else
                {
                    p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
                    available = p.WaitForExit(10_000) && p.ExitCode == 0;
                }
            }
            catch { available = false; }
            return available.Value;
        }
    }

    /// <summary>git im Ordner <paramref name="folder"/> ausführen. account: Name/E-Mail, SSH-Schlüssel, Benutzername für HTTPS.</summary>
    public static async Task<GitResult> RunAsync(string folder, IEnumerable<string> args, GitAccount? account, bool interactive, CancellationToken ct,
                                                 int timeoutSeconds = 120, string? input = null)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
        };
        // Umlaute in Pfaden nicht als \303\244 ausgeben; keine Farben, kein Pager
        foreach (string c in new[] { "core.quotepath=false", "color.ui=false", "core.pager=cat" }) { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(c); }
        if (TopLevel(folder) is string top && IsTrusted(top)) { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("safe.directory=" + top.Replace('\\', '/')); }
        if (account != null)
        {
            if (account.AuthorName.Trim().Length > 0) { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("user.name=" + account.AuthorName.Trim()); }
            if (account.Email.Trim().Length > 0) { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("user.email=" + account.Email.Trim()); }
            if (account.UserName.Trim().Length > 0) { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("credential.username=" + account.UserName.Trim()); }
        }
        foreach (string a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["LC_ALL"] = "C";   // Meldungen englisch und gleichbleibend (zum Auswerten)
        if (!interactive) { psi.Environment["GCM_INTERACTIVE"] = "never"; psi.Environment["GIT_ASKPASS"] = ""; psi.Environment["SSH_ASKPASS"] = ""; }
        string key = account?.SshKey.Trim() ?? "";
        if (key.Length > 0)
        {
            // Schlüssel mit Passphrase: ssh holt sie per Askpass vom Chat (BatchMode würde das verbieten); sonst nie fragen
            string ask = SshPassphrase.Apply(psi, key)
                ? "-o BatchMode=no -o PasswordAuthentication=no -o KbdInteractiveAuthentication=no -o NumberOfPasswordPrompts=1"
                : "-o BatchMode=yes";
            psi.Environment["GIT_SSH_COMMAND"] = $"ssh -i \"{key.Replace('\\', '/')}\" -o IdentitiesOnly=yes {ask} -o StrictHostKeyChecking=accept-new";
        }

        using var p = new Process { StartInfo = psi };
        try { p.Start(); }
        catch (Exception ex) { return new GitResult(-1, "", Lang.T("git.notInstalled") + " (" + ex.Message + ")"); }
        if (input != null) await p.StandardInput.WriteAsync(input);
        p.StandardInput.Close();
        Task<string> outTask = ReadLimitedAsync(p.StandardOutput), errTask = ReadLimitedAsync(p.StandardError);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            if (ct.IsCancellationRequested) throw;
            return new GitResult(-1, "", Lang.T("git.timeout", timeoutSeconds));
        }
        return new GitResult(p.ExitCode, await outTask, await errTask);
    }

    private static async Task<string> ReadLimitedAsync(StreamReader r)
    {
        var sb = new StringBuilder();
        var buf = new char[8192];
        int n;
        while ((n = await r.ReadAsync(buf, 0, buf.Length)) > 0)
            if (sb.Length < MaxOutput) sb.Append(buf, 0, Math.Min(n, MaxOutput - sb.Length));
        return sb.Length >= MaxOutput ? sb + "\n" + Lang.T("git.outputCut") : sb.ToString();
    }

    // ------------------------------------------------------------------ Repos finden

    /// <summary>Oberster Ordner des Repos, in dem <paramref name="folder"/> liegt; null = kein Repo.</summary>
    public static string? TopLevel(string folder)
    {
        for (string? d = Path.GetFullPath(folder); d != null; d = Path.GetDirectoryName(d))
            if (Directory.Exists(Path.Combine(d, ".git")) || File.Exists(Path.Combine(d, ".git"))) return Path.TrimEndingDirectorySeparator(d);
        return null;
    }

    /// <summary>Repos in einem Ordner: er selbst (wenn er Wurzel eines Repos ist) und Unterordner bis zur Tiefe 2.</summary>
    public static List<string> FindRepos(string root, int depth = 2)
    {
        var list = new List<string>();
        void Walk(string d, int level)
        {
            if (Directory.Exists(Path.Combine(d, ".git")) || File.Exists(Path.Combine(d, ".git"))) { list.Add(Path.TrimEndingDirectorySeparator(d)); return; }
            if (level >= depth) return;
            try
            {
                foreach (string sub in Directory.GetDirectories(d))
                {
                    string name = Path.GetFileName(sub);
                    if (name.StartsWith('.') || name is "node_modules" or "bin" or "obj" || new DirectoryInfo(sub).LinkTarget != null) continue;
                    Walk(sub, level + 1);
                }
            }
            catch { }
        }
        Walk(root, 0);
        return list;
    }

    // ------------------------------------------------------------------ Konto zum Repo

    /// <summary>Adresse des Remotes „origin“ (sonst des ersten); null = keins.</summary>
    public static async Task<string?> RemoteUrlAsync(string repo, CancellationToken ct)
    {
        GitResult r = await RunAsync(repo, ["remote", "get-url", "origin"], null, false, ct, 15);
        if (r.Ok) return r.Out.Trim();
        GitResult list = await RunAsync(repo, ["remote"], null, false, ct, 15);
        string? first = list.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (first == null) return null;
        r = await RunAsync(repo, ["remote", "get-url", first], null, false, ct, 15);
        return r.Ok ? r.Out.Trim() : null;
    }

    /// <summary>Host und Besitzer aus https://host/owner/repo, ssh://user@host:port/owner/repo oder user@host:owner/repo.</summary>
    public static (string Host, string Owner)? ParseRemote(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? u) && u.Host.Length > 0)
            return (u.Host.ToLowerInvariant(), u.AbsolutePath.Trim('/').Split('/')[0]);
        // scp-Form: user@host:owner/repo.git
        int colon = url.IndexOf(':'), at = url.IndexOf('@');
        if (colon > 0 && !url.Contains("://"))
        {
            string host = url[(at >= 0 && at < colon ? at + 1 : 0)..colon];
            return (host.ToLowerInvariant(), url[(colon + 1)..].Trim('/').Split('/')[0]);
        }
        return null;
    }

    /// <summary>Passendes Konto: gleicher Host, bei mehreren das mit passendem Besitzer (sonst das ohne Besitzer).</summary>
    public static GitAccount? AccountFor(string? remoteUrl, IEnumerable<GitAccount> accounts)
    {
        if (ParseRemote(remoteUrl) is not { } parsed) return null;
        var (host, owner) = parsed;
        var onHost = accounts.Where(a => NormalizeHost(a.Host).Equals(host, StringComparison.OrdinalIgnoreCase)).ToList();
        return onHost.FirstOrDefault(a => a.Owner.Trim().Length > 0 && a.Owner.Trim().Equals(owner, StringComparison.OrdinalIgnoreCase))
            ?? onHost.FirstOrDefault(a => a.Owner.Trim().Length == 0);
    }

    /// <summary>„https://github.com/“ → „github.com“.</summary>
    public static string NormalizeHost(string host)
    {
        host = host.Trim();
        if (Uri.TryCreate(host, UriKind.Absolute, out Uri? u) && u.Host.Length > 0) return u.Host.ToLowerInvariant();
        return host.Trim('/').Split('/')[0].ToLowerInvariant();
    }

    public static async Task<GitAccount?> AccountForRepoAsync(string repo, IEnumerable<GitAccount> accounts, CancellationToken ct) =>
        AccountFor(await RemoteUrlAsync(repo, ct), accounts);

    /// <summary>
    /// HTTPS-Token im Anmeldespeicher von Git ablegen (git credential approve). Ohne eingerichteten credential.helper
    /// geht das nicht – dann Fehler mit Hinweis.
    /// </summary>
    public static async Task StoreTokenAsync(GitAccount account, string token, CancellationToken ct)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        GitResult helper = await RunAsync(home, ["config", "--get-all", "credential.helper"], null, false, ct, 15);
        if (!helper.Ok || helper.Out.Trim().Length == 0) throw new Exception(Lang.T("git.noCredentialHelper"));
        if (account.UserName.Trim().Length == 0) throw new Exception(Lang.T("git.userNameNeeded"));
        string input = $"protocol=https\nhost={NormalizeHost(account.Host)}\nusername={account.UserName.Trim()}\npassword={token.Trim()}\n\n";
        GitResult r = await RunAsync(home, ["credential", "approve"], null, false, ct, 30, input);
        if (!r.Ok) throw new Exception(r.Message);
    }

    // ------------------------------------------------------------------ Abfragen

    public static async Task<GitStatus> StatusAsync(string repo, CancellationToken ct)
    {
        GitResult r = await RunAsync(repo, ["status", "--porcelain=v1", "-z", "--branch", "--untracked-files=all"], null, false, ct, 60);
        if (r.Untrusted) throw new GitUntrustedException(r.Message);
        if (!r.Ok) throw new Exception(r.Message);
        string[] parts = r.Out.Split('\0');
        string branch = "", upstreamName = "";
        string? upstream = null;
        int ahead = 0, behind = 0;
        bool noCommits = false;
        var files = new List<GitFile>();
        for (int i = 0; i < parts.Length; i++)
        {
            string e = parts[i];
            if (e.Length == 0) continue;
            if (e.StartsWith("## "))
            {
                string head = e[3..];
                if (head.StartsWith("No commits yet on ")) { noCommits = true; branch = head["No commits yet on ".Length..]; continue; }
                if (head.StartsWith("Initial commit on ")) { noCommits = true; branch = head["Initial commit on ".Length..]; continue; }
                int bracket = head.IndexOf(" [", StringComparison.Ordinal);
                string names = bracket >= 0 ? head[..bracket] : head;
                if (bracket >= 0)
                {
                    string info = head[(bracket + 2)..].TrimEnd(']');
                    foreach (string piece in info.Split(", "))
                    {
                        if (piece.StartsWith("ahead ")) int.TryParse(piece[6..], out ahead);
                        else if (piece.StartsWith("behind ")) int.TryParse(piece[7..], out behind);
                    }
                }
                int dots = names.IndexOf("...", StringComparison.Ordinal);
                if (dots >= 0) { branch = names[..dots]; upstreamName = names[(dots + 3)..]; upstream = upstreamName; }
                else branch = names;
                continue;
            }
            if (e.Length < 4) continue;
            char x = e[0], y = e[1];
            string path = e[3..];
            string? old = null;
            if (x is 'R' or 'C' && i + 1 < parts.Length) old = parts[++i];
            files.Add(new GitFile(path, old, x, y));
        }
        return new GitStatus(branch, upstream, ahead, behind, noCommits, files);
    }

    public static async Task<List<GitCommit>> LogAsync(string repo, int count, string? path, CancellationToken ct)
    {
        var args = new List<string> { "log", "-n", count.ToString(), "--date=iso-strict", "--pretty=format:%H%x1f%h%x1f%an%x1f%ad%x1f%s%x1e" };
        if (path is { Length: > 0 }) { args.Add("--"); args.Add(path); }
        GitResult r = await RunAsync(repo, args, null, false, ct, 60);
        if (r.Untrusted) throw new GitUntrustedException(r.Message);
        if (!r.Ok) return new();   // z. B. noch kein Commit
        return r.Out.Split('\x1e', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim('\n', '\r').Split('\x1f'))
            .Where(f => f.Length >= 5)
            .Select(f => new GitCommit(f[0], f[1], f[2], f[3], f[4])).ToList();
    }

    /// <summary>Hashes der Commits, die noch nicht beim Upstream sind (für „nicht gepusht“ in der Historie).</summary>
    public static async Task<HashSet<string>> UnpushedAsync(string repo, CancellationToken ct)
    {
        GitResult r = await RunAsync(repo, ["rev-list", "@{u}..HEAD"], null, false, ct, 30);
        return r.Ok ? r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet() : new();
    }

    /// <summary>Ein Commit mit Kopf, Dateiliste und Diff (Text).</summary>
    public static async Task<string> ShowAsync(string repo, string commit, CancellationToken ct)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(commit, "^[0-9a-fA-F]{4,64}$|^HEAD(~[0-9]+)?$")) throw new Exception(Lang.T("git.badCommit", commit));
        GitResult r = await RunAsync(repo, ["show", "--stat", "--patch", "-M", "--format=commit %H%nAuthor: %an <%ae>%nDate:   %ad%n%n%B", commit], null, false, ct, 60);
        if (!r.Ok) throw new Exception(r.Message);
        return r.Out;
    }

    /// <summary>Dateien eines Commits: Status (A, M, D, R …), Pfad, alter Pfad bei Umbenennung.</summary>
    public static async Task<List<(char Status, string Path, string? OldPath)>> CommitFilesAsync(string repo, string commit, CancellationToken ct)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(commit, "^[0-9a-fA-F]{4,64}$")) throw new Exception(Lang.T("git.badCommit", commit));
        GitResult r = await RunAsync(repo, ["diff-tree", "--no-commit-id", "--root", "-r", "-M", "--name-status", "-z", commit], null, false, ct, 60);
        if (!r.Ok) throw new Exception(r.Message);
        var list = new List<(char, string, string?)>();
        string[] parts = r.Out.Split('\0');
        for (int i = 0; i < parts.Length; i++)
        {
            string st = parts[i];
            if (st.Length == 0) continue;
            char c = st[0];
            if (c is 'R' or 'C') { if (i + 2 < parts.Length) { list.Add((c, parts[i + 2], parts[i + 1])); i += 2; } }
            else if (i + 1 < parts.Length) { list.Add((c, parts[i + 1], null)); i++; }
        }
        return list;
    }

    /// <summary>Inhalt einer Datei in einem Stand (z. B. „abc123“ oder „abc123^“); null = gibt es dort nicht (oder binär).</summary>
    public static async Task<string?> ContentAtAsync(string repo, string rev, string path, CancellationToken ct)
    {
        GitResult r = await RunAsync(repo, ["show", rev + ":" + path.Replace('\\', '/')], null, false, ct, 30);
        return r.Ok && !r.Out.Contains('\0') ? r.Out : null;
    }

    /// <summary>Inhalt einer Datei im letzten Commit; null = gibt es dort nicht (oder binär).</summary>
    public static async Task<string?> HeadContentAsync(string repo, string path, CancellationToken ct)
    {
        GitResult r = await RunAsync(repo, ["show", "HEAD:" + path.Replace('\\', '/')], null, false, ct, 30);
        return r.Ok && !r.Out.Contains('\0') ? r.Out : null;
    }

    // ------------------------------------------------------------------ Änderungen

    /// <summary>Pfad im Repo prüfen (relativ, nicht hinaus).</summary>
    public static string CheckPath(string repo, string path)
    {
        string full = Path.GetFullPath(Path.Combine(repo, path));
        if (!full.StartsWith(Path.TrimEndingDirectorySeparator(repo) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new Exception(Lang.T("files.outside"));
        return Path.GetRelativePath(repo, full).Replace('\\', '/');
    }

    public static Task<GitResult> StageAsync(string repo, IEnumerable<string> paths, CancellationToken ct) =>
        RunAsync(repo, ["add", "-A", "--", .. paths.Select(p => CheckPath(repo, p))], null, false, ct, 60);

    public static async Task<GitResult> UnstageAsync(string repo, IEnumerable<string> paths, CancellationToken ct)
    {
        string[] list = paths.Select(p => CheckPath(repo, p)).ToArray();
        GitResult r = await RunAsync(repo, ["restore", "--staged", "--", .. list], null, false, ct, 60);
        // ohne ersten Commit gibt es kein HEAD für restore: dann aus dem Index nehmen
        return r.Ok ? r : await RunAsync(repo, ["rm", "--cached", "-q", "-r", "--", .. list], null, false, ct, 60);
    }

    /// <summary>Änderung einer Datei verwerfen: Neues in den Papierkorb, sonst Stand des letzten Commits.</summary>
    public static async Task DiscardAsync(string repo, GitFile f, CancellationToken ct)
    {
        string path = CheckPath(repo, f.Path);
        string full = Path.Combine(repo, path);
        if (f.Untracked || f.Index == 'A')
        {
            if (f.Index == 'A') await RunAsync(repo, ["rm", "--cached", "-q", "--", path], null, false, ct, 30);
            if (File.Exists(full) || Directory.Exists(full)) await Trash.MoveAsync(full, Directory.Exists(full));
            return;
        }
        var list = new List<string> { path };
        if (f.OldPath != null) list.Add(CheckPath(repo, f.OldPath));
        GitResult r = await RunAsync(repo, ["restore", "--source=HEAD", "--staged", "--worktree", "--", .. list], null, false, ct, 60);
        if (!r.Ok) throw new Exception(r.Message);
        if (f.Index == 'R' && File.Exists(full)) await Trash.MoveAsync(full, false);   // umbenannt: neue Datei weg, alte zurück
    }

    public static async Task<GitResult> CommitAsync(string repo, string message, GitAccount? account, CancellationToken ct)
    {
        if (message.Trim().Length == 0) return new GitResult(1, "", Lang.T("git.messageNeeded"));
        return await RunAsync(repo, ["commit", "-F", "-"], account, false, ct, 120, message.Replace("\r\n", "\n"));
    }

    public static Task<GitResult> FetchAsync(string repo, GitAccount? account, bool interactive, CancellationToken ct) =>
        RemoteAsync(repo, ["fetch", "--prune"], account, interactive, ct);

    /// <summary>Nur vorspulen (fast-forward): keine Merge-Commits, keine Konflikte im Chat.</summary>
    public static Task<GitResult> PullAsync(string repo, GitAccount? account, bool interactive, CancellationToken ct) =>
        RemoteAsync(repo, ["pull", "--ff-only"], account, interactive, ct);

    /// <summary>Push; ohne Upstream mit -u auf origin (gleicher Branch-Name).</summary>
    public static async Task<GitResult> PushAsync(string repo, GitAccount? account, bool interactive, CancellationToken ct)
    {
        GitStatus s = await StatusAsync(repo, ct);
        return s.Upstream != null
            ? await RemoteAsync(repo, ["push"], account, interactive, ct)
            : await RemoteAsync(repo, ["push", "-u", "origin", "HEAD"], account, interactive, ct);
    }

    /// <summary>Befehl mit Verbindung zum Server: vorher die Passphrase des SSH-Schlüssels sichern, bei Ablehnung vergessen.</summary>
    private static async Task<GitResult> RemoteAsync(string repo, string[] args, GitAccount? account, bool interactive, CancellationToken ct)
    {
        if (await SshPassphrase.EnsureAsync(account) is string problem) return new GitResult(1, "", problem);
        GitResult r = await RunAsync(repo, args, account, interactive, ct, 300);
        if (!r.Ok && account?.SshKey.Trim() is { Length: > 0 } key && r.Err.Contains("Permission denied (publickey)", StringComparison.Ordinal)
            && SshPassphrase.IsEncrypted(key))
        {
            SshPassphrase.Forget(key);
            return new GitResult(r.Code, r.Out, r.Err.TrimEnd() + "\n" + Lang.T("git.ssh.rejected"));
        }
        return r;
    }
}
