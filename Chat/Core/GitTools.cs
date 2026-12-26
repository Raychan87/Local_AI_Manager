using System.Text;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

/// <summary>
/// Git-Werkzeuge für das Modell, nur in Repos innerhalb der freigegebenen Ordner (das Repo darf nicht über die Freigabe
/// hinausreichen). Drei Gruppen nach <see cref="GitRights"/>: Lesen (git_status, git_diff, git_log, git_show), Commit
/// (git_commit, git_init – braucht Vollzugriff) und Push/Pull (git_push, git_pull, git_remote – braucht Vollzugriff).
/// Konten aus den Einstellungen.
/// </summary>
internal sealed class GitTools
{
    private readonly FileTools files;
    private readonly GitRights rights;
    private readonly List<GitAccount> accounts;

    public GitTools(FileTools files, GitRights rights, List<GitAccount> accounts)
    {
        this.files = files;
        this.rights = rights;
        this.accounts = accounts;
    }

    /// <summary>Gibt es etwas anzubieten? (Rechte, git installiert, ein Repo in den Freigaben – oder eins anlegen dürfen)</summary>
    public bool Active => rights.Any && GitClient.Available && (Repos().Count > 0 || CanInit);

    /// <summary>git_init möglich: Commit nicht aus und mindestens ein Ordner mit Vollzugriff.</summary>
    private bool CanInit => rights.Commit != GitRights.Off && files.Roots.Any(r => r.Write);

    /// <summary>Dieselben Repos, nur lesen (für den Helfer).</summary>
    public GitTools ReadOnly() => new(files, new GitRights { Read = rights.Read, Commit = GitRights.Off, Push = GitRights.Off }, accounts);

    public static bool Handles(string name) => name.StartsWith("git_", StringComparison.Ordinal);

    /// <summary>Werkzeuge, die etwas nach außen schicken bzw. dauerhaft festhalten (Geheimnis-Sperre wie bei Befehlen).</summary>
    public static bool SendsOut(string name) => name is "git_commit" or "git_push" or "git_remote";

    private Dictionary<string, string>? repos;

    /// <summary>Repos in den Freigaben: „Ort/relativ“ → voller Pfad (einmal je Antwort gesucht).</summary>
    private Dictionary<string, string> Repos() => repos ??= FindRepos();

    private Dictionary<string, string> FindRepos()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, root, _) in files.Roots)
            foreach (string repo in GitClient.FindRepos(root))
                if (files.Shown(repo) is string shown && !map.ContainsKey(shown)) map[shown] = repo;
        return map;
    }

    public JsonArray Definitions()
    {
        var list = new JsonArray();
        var repo = Str(Lang.T("git.arg.repo"));
        if (rights.Read)
        {
            list.Add(Tool("git_status", Lang.T("git.tool.status"), new() { ["repo"] = repo.DeepClone() }, "repo"));
            list.Add(Tool("git_diff", Lang.T("git.tool.diff"),
                new() { ["repo"] = repo.DeepClone(), ["path"] = Str(Lang.T("git.arg.path")), ["staged"] = Bool(Lang.T("git.arg.staged")) }, "repo"));
            list.Add(Tool("git_log", Lang.T("git.tool.log"),
                new() { ["repo"] = repo.DeepClone(), ["max_count"] = Int(Lang.T("git.arg.maxCount")), ["path"] = Str(Lang.T("git.arg.path")) }, "repo"));
            list.Add(Tool("git_show", Lang.T("git.tool.show"), new() { ["repo"] = repo.DeepClone(), ["commit"] = Str(Lang.T("git.arg.commit")) }, "repo", "commit"));
        }
        if (CanInit)
            list.Add(Tool("git_init", Lang.T("git.tool.init"),
                new() { ["path"] = Str(Lang.T("git.arg.initPath")), ["gitignore"] = Str(Lang.T("git.arg.gitignore")) }, "path"));
        if (rights.Commit != GitRights.Off)
            list.Add(Tool("git_commit", Lang.T("git.tool.commit"),
                new()
                {
                    ["repo"] = repo.DeepClone(), ["message"] = Str(Lang.T("git.arg.message")),
                    ["paths"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = Lang.T("git.arg.paths") },
                }, "repo", "message"));
        if (rights.Push != GitRights.Off)
        {
            list.Add(Tool("git_push", Lang.T("git.tool.push"), new() { ["repo"] = repo.DeepClone() }, "repo"));
            list.Add(Tool("git_pull", Lang.T("git.tool.pull"), new() { ["repo"] = repo.DeepClone() }, "repo"));
            list.Add(Tool("git_remote", Lang.T("git.tool.remote"),
                new() { ["repo"] = repo.DeepClone(), ["url"] = Str(Lang.T("git.arg.url")), ["name"] = Str(Lang.T("git.arg.remoteName")) }, "repo", "url"));
        }
        return list;
    }

    /// <summary>Abschnitt für die Systemanweisung: Repos und Rechte.</summary>
    public string Prompt()
    {
        var text = new StringBuilder(Repos().Count > 0 ? Lang.T("git.prompt", string.Join(", ", Repos().Keys)) : Lang.T("git.prompt.none"));
        text.Append(' ').Append(Lang.T("git.prompt.rights",
            Lang.T(rights.Read ? "git.right.on" : "git.right.off"), Lang.T("git.right." + rights.Commit), Lang.T("git.right." + rights.Push)));
        return text.ToString();
    }

    // ------------------------------------------------------------------ Ausführen

    public async Task<string> RunAsync(string name, JsonObject args, CancellationToken ct)
    {
        try
        {
            bool read = name is "git_status" or "git_diff" or "git_log" or "git_show";
            if (read && !rights.Read || name is "git_commit" or "git_init" && rights.Commit == GitRights.Off
                || name is "git_push" or "git_pull" or "git_remote" && rights.Push == GitRights.Off)
                return ChatRunner.ToolError(Lang.T("git.notAllowed"));
            if (name == "git_init") return await InitAsync(args["path"]?.ToString() ?? "", args["gitignore"]?.ToString(), ct);
            var (repo, shown, write) = Repo(args["repo"]?.ToString() ?? "");
            if (!read && !write) return ChatRunner.ToolError(Lang.T("files.readOnly", shown.Split('/')[0]));
            return name switch
            {
                "git_status" => await StatusAsync(repo, ct),
                "git_diff" => await DiffAsync(repo, args["path"]?.ToString(), args["staged"] is JsonValue v && v.TryGetValue(out bool s) && s, ct),
                "git_log" => await LogAsync(repo, Math.Clamp(IntArg(args, "max_count") ?? 20, 1, 200), args["path"]?.ToString(), ct),
                "git_show" => Cut(await GitClient.ShowAsync(repo, args["commit"]?.ToString() ?? "", ct)),
                "git_commit" => await CommitAsync(repo, shown, args["message"]?.ToString() ?? "", args["paths"] as JsonArray, ct),
                "git_push" => await RemoteAsync(repo, shown, push: true, ct),
                "git_pull" => await RemoteAsync(repo, shown, push: false, ct),
                "git_remote" => await SetRemoteAsync(repo, shown, args["url"]?.ToString() ?? "", args["name"]?.ToString(), ct),
                _ => Lang.T("tool.unknownShort"),
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (FileTools.ToolException ex) { return ChatRunner.ToolError(ex.Message); }
        catch (Exception ex) { AppLog.Error(ex); return ChatRunner.ToolError(ex.Message); }
    }

    /// <summary>Repo zum Pfad der KI: Wurzel des Repos muss innerhalb einer Freigabe liegen.</summary>
    private (string Repo, string Shown, bool Write) Repo(string path)
    {
        var (full, write, root) = files.GitFolder(path);
        string top = GitClient.TopLevel(full) ?? throw new FileTools.ToolException(Lang.T("git.noRepo", path));
        if (!top.Equals(root, StringComparison.OrdinalIgnoreCase) && !top.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new FileTools.ToolException(Lang.T("git.repoOutside", path));
        return (top, files.Shown(top) ?? path, write);
    }

    private static string Cut(string text, int max = 60_000) => text.Length <= max ? text : text[..max] + "\n" + Lang.T("git.outputCut");

    private static async Task<string> StatusAsync(string repo, CancellationToken ct)
    {
        GitStatus s = await GitClient.StatusAsync(repo, ct);
        var sb = new StringBuilder();
        sb.Append("branch: ").Append(s.Branch.Length > 0 ? s.Branch : "(detached)");
        if (s.Upstream != null) sb.Append($" → {s.Upstream} (ahead {s.Ahead}, behind {s.Behind})");
        else sb.Append(" (no upstream)");
        if (s.NoCommits) sb.Append(" · no commits yet");
        sb.Append('\n');
        if (s.Files.Count == 0) sb.Append(Lang.T("git.clean"));
        foreach (GitFile f in s.Files)
            sb.Append($"{f.Index}{f.Work} {f.Path}{(f.OldPath != null ? " (from " + f.OldPath + ")" : "")}\n");
        return sb.ToString().TrimEnd();
    }

    private static async Task<string> DiffAsync(string repo, string? path, bool staged, CancellationToken ct)
    {
        var args = new List<string> { "diff", "-M" };
        if (staged) args.Add("--cached");
        if (path is { Length: > 0 }) { args.Add("--"); args.Add(GitClient.CheckPath(repo, path)); }
        GitResult r = await GitClient.RunAsync(repo, args, null, false, ct, 60);
        if (!r.Ok) return ChatRunner.ToolError(r.Message);
        string text = r.Out;
        // neue Dateien zeigt git diff nicht: Namen dazuschreiben
        if (!staged)
        {
            GitStatus s = await GitClient.StatusAsync(repo, ct);
            var untracked = s.Files.Where(f => f.Untracked && (path is not { Length: > 0 } || f.Path.StartsWith(path.Replace('\\', '/').Trim('/')))).Select(f => f.Path).ToList();
            if (untracked.Count > 0) text += "\n" + Lang.T("git.untracked") + "\n" + string.Join("\n", untracked);
        }
        return text.Trim().Length == 0 ? Lang.T("git.noDiff") : Cut(text);
    }

    private static async Task<string> LogAsync(string repo, int count, string? path, CancellationToken ct)
    {
        List<GitCommit> log = await GitClient.LogAsync(repo, count, path is { Length: > 0 } ? GitClient.CheckPath(repo, path) : null, ct);
        return log.Count == 0 ? Lang.T("git.noCommits") : string.Join("\n", log.Select(c => $"{c.Short} {c.Date[..Math.Min(16, c.Date.Length)].Replace('T', ' ')} {c.Author}: {c.Subject}"));
    }

    private async Task<string> CommitAsync(string repo, string shown, string message, JsonArray? paths, CancellationToken ct)
    {
        if (message.Trim().Length == 0) return ChatRunner.ToolError(Lang.T("git.messageNeeded"));
        List<string> list = paths?.Select(p => p?.ToString() ?? "").Where(p => p.Length > 0).ToList() ?? new();
        // erst zeigen, was in den Commit kommt (Rückfrage), dann stagen und committen
        GitStatus s = await GitClient.StatusAsync(repo, ct);
        var included = list.Count == 0 ? s.Files : s.Files.Where(f => list.Any(p => Matches(repo, f.Path, p))).ToList();
        if (list.Count == 0 && included.Count == 0) return ChatRunner.ToolError(Lang.T("git.nothingToCommit"));
        var change = new FileChange
        {
            Kind = "git", Path = shown, Detail = Lang.T("git.confirm.commitDetail", s.Branch),
            After = message.Trim() + "\n\n" + string.Join("\n", (included.Count > 0 ? included : s.Files.Where(f => f.Staged)).Select(f => $"{f.Index}{f.Work} {f.Path}")),
        };
        if (!await files.ConfirmGitAsync(Lang.T("git.confirm.commit", shown), change, rights.Commit == GitRights.Ask, ct))
            return ChatRunner.ToolError(Lang.T("files.declined"));
        GitResult add = list.Count == 0 ? await GitClient.RunAsync(repo, ["add", "-A"], null, false, ct, 60) : await GitClient.StageAsync(repo, list, ct);
        if (!add.Ok) return ChatRunner.ToolError(add.Message);
        GitResult r = await GitClient.CommitAsync(repo, message, await GitClient.AccountForRepoAsync(repo, accounts, ct), ct);
        return r.Ok ? r.Message : ChatRunner.ToolError(r.Message);
    }

    private static bool Matches(string repo, string file, string path)
    {
        string p = GitClient.CheckPath(repo, path).TrimEnd('/');
        return file.Equals(p, StringComparison.OrdinalIgnoreCase) || file.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> RemoteAsync(string repo, string shown, bool push, CancellationToken ct)
    {
        GitStatus s = await GitClient.StatusAsync(repo, ct);
        string? url = await GitClient.RemoteUrlAsync(repo, ct);
        if (url == null) return ChatRunner.ToolError(Lang.T("git.noRemote"));
        var change = new FileChange
        {
            Kind = "git", Path = shown,
            Detail = Lang.T(push ? "git.confirm.pushDetail" : "git.confirm.pullDetail", s.Branch, url, s.Ahead, s.Behind),
        };
        if (push)
        {
            var log = await GitClient.LogAsync(repo, Math.Clamp(s.Upstream != null ? s.Ahead : 20, 1, 50), null, ct);
            change.After = string.Join("\n", log.Select(c => $"{c.Short} {c.Subject}"));
        }
        if (!await files.ConfirmGitAsync(Lang.T(push ? "git.confirm.push" : "git.confirm.pull", shown), change, rights.Push == GitRights.Ask, ct))
            return ChatRunner.ToolError(Lang.T("files.declined"));
        GitAccount? account = GitClient.AccountFor(url, accounts);
        GitResult r = push ? await GitClient.PushAsync(repo, account, false, ct) : await GitClient.PullAsync(repo, account, false, ct);
        return r.Ok ? (r.Message.Length > 0 ? r.Message : Lang.T("git.done")) : ChatRunner.ToolError(r.Message);
    }

    /// <summary>Neues Repo in einem Ordner mit Vollzugriff (Branch main), auf Wunsch mit .gitignore. Kein Commit.</summary>
    private async Task<string> InitAsync(string path, string? gitignore, CancellationToken ct)
    {
        var (full, write, _) = files.GitFolder(path);
        string shown = files.Shown(full) ?? path;
        if (!write) return ChatRunner.ToolError(Lang.T("files.readOnly", shown.Split('/')[0]));
        if (GitClient.TopLevel(full) is string top && files.Shown(top) is string inside)
            return ChatRunner.ToolError(Lang.T("git.init.exists", inside));
        string ignoreFile = Path.Combine(full, ".gitignore");
        bool writeIgnore = gitignore is { Length: > 0 } && !File.Exists(ignoreFile);
        var change = new FileChange
        {
            Kind = "git", Path = shown, Detail = Lang.T("git.confirm.initDetail"),
            After = writeIgnore ? ".gitignore:\n" + gitignore!.Trim() : null,
        };
        if (!await files.ConfirmGitAsync(Lang.T("git.confirm.init", shown), change, rights.Commit == GitRights.Ask, ct))
            return ChatRunner.ToolError(Lang.T("files.declined"));
        GitResult r = await GitClient.RunAsync(full, ["init", "-b", "main"], null, false, ct, 30);
        if (!r.Ok) return ChatRunner.ToolError(r.Message);
        if (writeIgnore) await File.WriteAllTextAsync(ignoreFile, gitignore!.Trim().Replace("\r\n", "\n") + "\n", ct);
        repos = null;   // die anderen git_*-Werkzeuge finden das neue Repo sofort
        return Lang.T("git.init.done", shown) + (gitignore is { Length: > 0 } && !writeIgnore ? " " + Lang.T("git.init.ignoreKept") : "");
    }

    /// <summary>Server (Remote) setzen oder ändern: https://…, ssh://… oder user@host:owner/repo.git.</summary>
    private async Task<string> SetRemoteAsync(string repo, string shown, string url, string? name, CancellationToken ct)
    {
        url = url.Trim();
        name = string.IsNullOrWhiteSpace(name) ? "origin" : name.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9._-]+$")) return ChatRunner.ToolError(Lang.T("git.remote.badName", name));
        bool web = Uri.TryCreate(url, UriKind.Absolute, out Uri? u) && u.Scheme is "https" or "http" or "ssh";
        if (!web && GitClient.ParseRemote(url) == null || url.StartsWith('-') || url.Any(char.IsWhiteSpace))
            return ChatRunner.ToolError(Lang.T("git.remote.badUrl", url));
        GitResult old = await GitClient.RunAsync(repo, ["remote", "get-url", name], null, false, ct, 15);
        string? before = old.Ok ? old.Out.Trim() : null;
        if (before == url) return Lang.T("git.remote.same", name, url);
        GitAccount? account = GitClient.AccountFor(url, accounts);
        var change = new FileChange
        {
            Kind = "git", Path = shown,
            Detail = Lang.T("git.confirm.remoteDetail", name, account != null ? account.Host + (account.Owner.Length > 0 ? "/" + account.Owner : "") : Lang.T("git.remote.noAccount")),
            Before = before, After = url,
        };
        if (!await files.ConfirmGitAsync(Lang.T("git.confirm.remote", shown), change, rights.Push == GitRights.Ask, ct))
            return ChatRunner.ToolError(Lang.T("files.declined"));
        GitResult r = await GitClient.RunAsync(repo, before == null ? ["remote", "add", name, url] : ["remote", "set-url", name, url], null, false, ct, 15);
        if (!r.Ok) return ChatRunner.ToolError(r.Message);
        return Lang.T("git.remote.done", name, url) + (account == null ? " " + Lang.T("git.remote.noAccountHint") : "");
    }

    // ------------------------------------------------------------------ Hilfen für Definitionen

    private static int? IntArg(JsonObject args, string key) => args[key] switch
    {
        JsonValue v when v.TryGetValue(out int i) => i,
        JsonValue v when v.TryGetValue(out double d) => (int)d,
        JsonValue v when int.TryParse(v.ToString(), out int i) => i,
        _ => null,
    };

    private static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };
    private static JsonObject Int(string description) => new() { ["type"] = "integer", ["description"] = description };
    private static JsonObject Bool(string description) => new() { ["type"] = "boolean", ["description"] = description };

    private static JsonObject Tool(string name, string description, JsonObject properties, params string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name, ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = properties,
                ["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
            },
        },
    };
}
