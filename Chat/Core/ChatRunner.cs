using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

/// <summary>Eingehender Anhang aus der Oberfläche (Datei-Auswahl, Ziehen, Strg+V).</summary>
/// <param name="Frames">Einzelbilder einer Animation, wenn die Oberfläche sie schon zerlegt hat.</param>
/// <param name="Duration">Länge der Animation in Sekunden, falls bekannt.</param>
/// <param name="Webm">GIF/WebP als WebM, aufgenommen von der Oberfläche (nur wenn es hier kein ffmpeg gibt).</param>
internal sealed record NewAttachment(string Name, string Mime, byte[] Data, List<NewFrame>? Frames = null, double? Duration = null, byte[]? Webm = null);

/// <summary>Ein Einzelbild einer Animation (PNG) samt Zeitpunkt in Sekunden.</summary>
internal sealed record NewFrame(byte[] Data, double? Seconds);

/// <summary>Was für eine Antwort gilt: Projekt, Bereich, eingeschaltete Werkzeuge, Ordner (samt Zentrale und Projekt), Skills, Helfer.</summary>
internal sealed class RunOptions
{
    public Project? Project { get; init; }
    /// <summary>Bereich des Chats (<see cref="Central"/>: work, private, anonymous).</summary>
    public string Hub { get; init; } = Central.Anonymous;
    public bool Web { get; init; }
    public bool Images { get; init; }
    public required FileTools Files { get; init; }
    /// <summary>Git-Werkzeuge (Rechte je Chat); null = aus.</summary>
    public GitTools? Git { get; init; }
    public List<Skill> Skills { get; init; } = new();
    /// <summary>Modell des Sub-Agenten „Helfer“; null = Helfer aus.</summary>
    public ModelInfo? Helper { get; init; }
    /// <summary>
    /// Rückfrage mit Auswahl an den Nutzer (Werkzeug ask_user): bekommt die bereinigten Fragen, liefert je Frage
    /// {selected: [Labels], other: Text} oder null, wenn der Nutzer übersprungen hat. null = Werkzeug nicht verfügbar.
    /// </summary>
    public Func<JsonArray, CancellationToken, Task<JsonArray?>>? Ask { get; init; }
    /// <summary>Anhänge dieses Chats löschen (Werkzeug attachments_delete, nur auf Wunsch des Nutzers); null = keine Anhänge.</summary>
    public Func<CancellationToken, Task<string>>? DeleteAttachments { get; init; }
    /// <summary>Browser der KI (Knopf „Browser“); null = aus. Nur der Hauptagent, nicht der Helfer.</summary>
    public BrowserTools? Browser { get; init; }
    /// <summary>Bestätigungskarte (Browser: Tippen und Knöpfe) – true = erlaubt.</summary>
    public Func<string, FileChange, CancellationToken, Task<bool>>? Confirm { get; init; }
    /// <summary>Verlauf in der Oberfläche neu zeichnen (nach dem Komprimieren).</summary>
    public Action? Redraw { get; init; }
}

/// <summary>
/// Eine Runde im Chat: Nachricht speichern, Modell streamen lassen, Werkzeugaufrufe (Web, Bild-MCP) ausführen und
/// ihre Ergebnisse zurückgeben, bis das Modell ohne Aufruf antwortet. Meldungen an die Oberfläche über post().
/// </summary>
internal sealed partial class ChatRunner
{
    /// <summary>Werkzeug-Runden je Nachricht; danach antwortet die KI ohne Werkzeuge mit dem bisher Gefundenen (Entscheidung des Nutzers 11.12.2026).</summary>
    private const int MaxRounds = 50;
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".json", ".xml", ".yaml", ".yml", ".ini", ".log", ".cs", ".py", ".js", ".ts", ".html", ".css",
        ".ps1", ".bat", ".cmd", ".sh", ".c", ".cpp", ".h", ".java", ".go", ".rs", ".sql", ".toml", ".csproj", ".sln", ".tsx", ".jsx",
    };

    private readonly LlmClient llm;
    private readonly McpClient mcp;
    private readonly Settings settings;
    private readonly Action<JsonObject> post;
    /// <summary>Bekannte Geheimnisse (Keys) dieses Laufs: werden in Werkzeug-Ergebnissen geschwärzt und nie nach draußen geschickt.</summary>
    private readonly List<string> secrets;

    public ChatRunner(LlmClient llm, McpClient mcp, Settings settings, Action<JsonObject> post)
    {
        this.llm = llm;
        this.mcp = mcp;
        this.settings = settings;
        this.post = post;
        secrets = Guard.Secrets(settings);
    }

    /// <summary>Adresse eines Chat-Bildes für die Oberfläche (virtueller Host data.local = Datenordner).</summary>
    public static string Url(string relativePath) => "https://data.local/" + relativePath.Replace('\\', '/');

    // ------------------------------------------------------------------ Nachricht des Nutzers

    public async Task<Message> AddUserMessageAsync(Conversation chat, string text, List<NewAttachment> attachments, CancellationToken ct)
    {
        var n = new Message { Role = "user", Text = text };
        string folder = Path.Combine("chats", chat.Id, "attachments");
        Directory.CreateDirectory(Path.Combine(Settings.DataFolder, folder));
        foreach (NewAttachment a in attachments)
        {
            string safe = string.Concat(a.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            string rel = Path.Combine(folder, Guid.NewGuid().ToString("N")[..8] + "_" + safe);
            await File.WriteAllBytesAsync(Path.Combine(Settings.DataFolder, rel), a.Data, ct);
            var attachment = new Attachment { Name = a.Name, RelativePath = rel, Mime = a.Mime };
            bool video = IsVideo(a.Name, a.Mime);
            if (a.Mime.StartsWith("image/") || video)
            {
                attachment.Kind = video ? "video" : "image";
                attachment.Animated = video || a.Frames?.Count > 1 || Documents.IsAnimatedImage(a.Data);
                // Kein Hochladen zum Bild-MCP hier: erst wenn ein Bild-Werkzeug den Anhang braucht (ResolveAttachmentsAsync)
                if (attachment.Animated) await StoreFramesAsync(attachment, a, chat.Id, ct);
                if (attachment.Animated && !video) await StoreVideoAsync(chat.Id, attachment, a.Webm, ct);
            }
            else if (Documents.Supports(a.Name))
                attachment.Kind = "document";
            else if (TextExtensions.Contains(Path.GetExtension(a.Name)) || a.Mime.StartsWith("text/") || IsText(a.Data))
                attachment.Kind = "text";
            else
                attachment.Kind = "file";
            n.Attachments.Add(attachment);
        }
        chat.Messages.Add(n);
        if (chat.Title == "Neuer Chat") chat.Title = TitleFrom(n);
        return n;
    }

    /// <summary>
    /// Hilfsdateien der Anhänge (Einzelbilder, umgewandelte Videos), relativ zum Datenordner. Kein freigegebener Ort: die KI
    /// sieht nur die Anhänge selbst, nicht deren Hilfsdateien.
    /// </summary>
    public static string MediaFolder(string chatId) => Path.Combine("chats", chatId, "media");

    /// <summary>So viele Einzelbilder bekommt ein Modell ohne Video je Animation.</summary>
    public const int FrameCount = 12;

    /// <summary>MP4 oder WebM (an MIME-Typ oder Endung).</summary>
    // Größe der Anhänge: Über die Brücke der Oberfläche (Base64) höchstens 50 MB, darüber nur, wenn C# die Datei selbst
    // vom Datenträger liest (Windows: Pfad der Datei; Dateibaum: beide Systeme). Gleiche Werte in app.js (attachLimit).
    public const long BridgeBytes = 25L * 1024 * 1024;   // ab hier liest C# die Datei selbst, wenn es kann
    private const long MB = 1024 * 1024;

    /// <summary>Höchstgröße eines Anhangs: Bilder 50 MB, Videos 200 MB, sonst 1 GB (die KI bekommt dort ohnehin nur Text).</summary>
    public static long MaxAttachmentBytes(string name, string mime, bool fromDisk) =>
        mime.StartsWith("image/") && !IsVideo(name, mime) ? 50 * MB
        : !fromDisk ? 50 * MB
        : IsVideo(name, mime) ? 200 * MB : 1024 * MB;

    private static bool IsVideo(string name, string mime) =>
        mime is "video/mp4" or "video/webm" || Path.GetExtension(name).ToLowerInvariant() is ".mp4" or ".webm";

    /// <summary>
    /// GIF/WebP zusätzlich als Video speichern (für Modelle mit Video): erst ffmpeg, sonst das WebM der Oberfläche; klappt
    /// beides nicht, bleibt es bei den Einzelbildern.
    /// </summary>
    private static async Task StoreVideoAsync(string chatId, Attachment a, byte[]? webm, CancellationToken ct)
    {
        if (a.RelativePath == null || a.Deleted) return;
        string folder = MediaFolder(chatId);
        Directory.CreateDirectory(Path.Combine(Settings.DataFolder, folder));
        string stem = Path.Combine(folder, Path.GetFileNameWithoutExtension(a.RelativePath) + "_video");
        string mp4 = stem + ".mp4";
        if (await AnimationVideo.ConvertAsync(Path.Combine(Settings.DataFolder, a.RelativePath), Path.Combine(Settings.DataFolder, mp4), ct))
            a.VideoPath = mp4;
        else if (webm is { Length: > 0 })
        {
            string rel = stem + ".webm";
            await File.WriteAllBytesAsync(Path.Combine(Settings.DataFolder, rel), webm, ct);
            a.VideoPath = rel;
        }
    }

    /// <summary>Ältere GIF/WebP im Verlauf (ohne Video) für ein Modell mit Video nachträglich umwandeln (einmal, dann gespeichert).</summary>
    private static async Task PrepareVideosAsync(Conversation chat, ModelInfo model, CancellationToken ct)
    {
        if (!model.Video || !AnimationVideo.Available) return;
        bool changed = false;
        foreach (Attachment a in chat.Messages.Where(n => n.Role == "user").SelectMany(n => n.Attachments)
                                     .Where(a => a.Kind == "image" && a.Animated && !a.Deleted && a.VideoPath == null).ToList())
        {
            await StoreVideoAsync(chat.Id, a, null, ct);
            changed |= a.VideoPath != null;
        }
        if (changed) History.Save(chat);
    }

    /// <summary>
    /// Einzelbilder einer Animation speichern: von der Oberfläche (zerlegt im eingebauten Browser), sonst vom Bild-Server
    /// (ffmpeg auf dem PC mit dem Manager). Klappt beides nicht, bleibt die Animation ohne Einzelbilder.
    /// </summary>
    private async Task StoreFramesAsync(Attachment attachment, NewAttachment a, string chatId, CancellationToken ct)
    {
        List<NewFrame>? frames = a.Frames is { Count: > 0 } ? a.Frames : null;
        double? duration = a.Duration;
        if (frames == null && mcp.Connected)
        {
            try { (frames, duration) = await mcp.FramesAsync(a.Data, a.Name, FrameCount, ct); }
            catch (Exception ex) { AppLog.Error(ex); }
        }
        attachment.Duration = duration;
        if (frames is not { Count: > 0 })
        {
            post(Notice(Lang.T("attach.frames.failed", a.Name)));
            return;
        }
        string folder = MediaFolder(chatId);
        Directory.CreateDirectory(Path.Combine(Settings.DataFolder, folder));
        string id = Guid.NewGuid().ToString("N")[..8];
        attachment.Frames = new();
        for (int i = 0; i < frames.Count; i++)
        {
            string rel = Path.Combine(folder, $"{id}_frame{i + 1:00}.png");
            await File.WriteAllBytesAsync(Path.Combine(Settings.DataFolder, rel), frames[i].Data, ct);
            attachment.Frames.Add(new AttachmentFrame { RelativePath = rel, Seconds = frames[i].Seconds });
        }
    }

    /// <summary>Chat-Titel aus einer Nachricht (Text, sonst Name des ersten Anhangs).</summary>
    public static string TitleFrom(Message n)
    {
        string t = (n.Text.Length > 0 ? n.Text : n.Attachments.FirstOrDefault()?.Name ?? "Chat").ReplaceLineEndings(" ").Trim();
        return t.Length > 48 ? t[..48].TrimEnd() + " …" : t;
    }

    private static bool IsText(byte[] d)
    {
        int check = Math.Min(d.Length, 4096);
        for (int i = 0; i < check; i++) if (d[i] == 0) return false;
        return d.Length < 2_000_000;
    }

    // ------------------------------------------------------------------ Antwort

    public async Task RespondAsync(Conversation chat, ModelInfo model, RunOptions o, CancellationToken ct)
    {
        jobStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try { await RespondRoundsAsync(chat, model, o, ct); }
        finally
        {
            // Antwort endet (fertig, Fehler, Stopp): Sub-Agenten, deren Bericht niemand mehr abholt, anhalten
            jobStop.Cancel();
            try { await Task.WhenAll(jobs.Select(j => j.Work)); } catch { }
            jobStop.Dispose();
        }
    }

    private async Task RespondRoundsAsync(Conversation chat, ModelInfo model, RunOptions o, CancellationToken ct)
    {
        chat.Model = model.Id;
        // Web-Inhalte aus früheren Antworten stehen weiter im Verlauf: auch dann vor Befehlen und Änderungen nachfragen
        if (chat.Messages.Any(n => n.Role == "tool" && n.ToolName != null && (WebTools.Handles(n.ToolName) || BrowserTools.Handles(n.ToolName)))) o.Files.MarkWeb();
        JsonArray tools = Tools(o, sub: false);
        await PrepareVideosAsync(chat, model, ct);
        int dropped = 0;
        int blocked = 0;   // gesperrte Wiederholungen (Schleifenschutz) in dieser Antwort
        bool loop = false;
        for (int round = 0; round < MaxRounds + jobs.Count && !loop; round++)   // jeder Bericht eines Sub-Agenten darf eine Runde mehr kosten
        {
            // inzwischen fertige Sub-Agenten: Bericht vor der nächsten Anfrage in den Verlauf
            await DeliverReportsAsync(chat, wait: false, ct);
            model = model with { Context = await ContextSizeAsync(chat, model, ct) };
            // Anzeige gleich auf das Modell dieser Anfrage stellen (nach einem Modellwechsel erst hier bekannt)
            JsonObject shown = ContextJson(chat);
            shown["size"] = model.Context;
            post(shown);
            JsonArray messages = ApiMessages(chat, model, o);
            if (await CompactIfFullAsync(chat, model, o, messages, tools, ct)) messages = ApiMessages(chat, model, o);
            // Weglassen nur noch als Notnagel: wenn es laut Zählung wirklich nicht mehr hineinpasst
            bool full = model.Context is int size && Used(chat, model, messages, tools) > size - Math.Clamp(size / 4, 1024, 8192);
            int left = full ? FitToContext(messages, model, tools) : 0;
            if (left > dropped)
            {
                dropped = left;
                post(Notice(Lang.T("chat.contextDropped", left, model.Name, Providers.ShortContext(model.Context ?? 0))));
            }
            AddEmptyTurn(messages, model);
            Message answer = await StreamAnswerAsync(chat, model, messages, tools.Count > 0 ? tools : null, ct);
            if (answer.ToolCalls.Count == 0)
            {
                // Das Modell ist fertig, aber Sub-Agenten arbeiten noch: auf den nächsten Bericht warten, dann weiter
                if (!Pending.Any()) return;
                if (!await DeliverReportsAsync(chat, wait: true, ct)) return;
                continue;
            }

            foreach (ToolCall a in answer.ToolCalls)
            {
                post(new JsonObject { ["type"] = "toolStart", ["id"] = a.Id, ["name"] = a.Name, ["arguments"] = a.Arguments });
                Message? repeated = IsRepeatedCall(chat, a);
                if (repeated != null) blocked++;
                Message toolResult = repeated ?? await RunToolAsync(Path.Combine("chats", chat.Id, "images"), a, o, sub: false, ct, model.Video);
                chat.Messages.Add(toolResult);
                post(new JsonObject { ["type"] = "toolEnd", ["message"] = ToJson(toolResult, chat.Messages.Count - 1) });
                History.Save(chat);
            }
            // Das Modell übergeht den Hinweis des Schleifenschutzes: Werkzeuge entziehen, statt bis zur Rundengrenze weiterzulaufen
            if (blocked >= MaxIgnoredBlocks)
            {
                loop = true;
                AppLog.Info($"Schleife: {blocked} gesperrte Wiederholungen, Antwort ohne Werkzeuge.");
                post(Notice(Lang.T("chat.loop.notice")));
            }
        }
        // Grenze erreicht oder Schleife erkannt: ohne Werkzeuge mit dem bisher Gefundenen antworten (sonst endet die Runde ohne
        // Antwort); die Antwort trägt Limit, die Oberfläche zeigt darunter „Weiterarbeiten“
        await DeliverReportsAsync(chat, wait: false, ct);
        JsonArray final = ApiMessages(chat, model, o);
        final.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = loop ? Lang.T("chat.loop.instruction") : Lang.T("chat.limit.instruction", MaxRounds),
        });
        if (model.Context is int room && Used(chat, model, final, new JsonArray()) > room - Math.Clamp(room / 4, 1024, 8192))
            FitToContext(final, model, new JsonArray());
        await StreamAnswerAsync(chat, model, final, null, ct, limit: true);   // Werkzeug-Aufrufe darin werden verworfen
    }

    /// <summary>Eine Anfrage an das Modell streamen, als Antwort im Verlauf speichern und der Oberfläche melden.</summary>
    /// <param name="limit">Antwort nach erreichter Rundengrenze (Oberfläche: Knopf „Weiterarbeiten“).</param>
    private async Task<Message> StreamAnswerAsync(Conversation chat, ModelInfo model, JsonArray messages, JsonArray? tools, CancellationToken ct,
                                                  bool limit = false)
    {
        var request = new JsonObject
        {
            ["model"] = model.Id,
            ["messages"] = messages,
        };
        if (tools != null) request["tools"] = tools.DeepClone();

        var answer = new Message { Role = "assistant", Limit = limit };
        DateTime progressPosted = DateTime.MinValue;
        post(new JsonObject { ["type"] = "responseStart" });
        DateTime thinkStart = DateTime.Now;
        bool thinking = false;
        ResponseResult result;
        try
        {
            result = await llm.StreamAsync(request,
                t =>
                {
                    if (thinking) { thinking = false; answer.ThinkingSeconds = (DateTime.Now - thinkStart).TotalSeconds; }
                    post(new JsonObject { ["type"] = "stream", ["kind"] = "text", ["t"] = t });
                },
                d =>
                {
                    if (!thinking && answer.ThinkingSeconds == null) { thinking = true; thinkStart = DateTime.Now; }
                    post(new JsonObject { ["type"] = "stream", ["kind"] = "thinking", ["t"] = d });
                }, ct,
                p =>
                {
                    // Balken „Prompt lesen“ wie im Manager; höchstens 5-mal je Sekunde an die Oberfläche
                    if ((DateTime.Now - progressPosted).TotalMilliseconds < 200) return;
                    progressPosted = DateTime.Now;
                    post(new JsonObject { ["type"] = "promptProgress", ["total"] = p.Total, ["cache"] = p.Cache, ["processed"] = p.Processed, ["ms"] = p.TimeMs,
                               ["context"] = model.Context });
                });
        }
        catch (OperationCanceledException) { throw; }
        catch (LlmException ex) when (ex.Message.Contains("video", StringComparison.OrdinalIgnoreCase) && ex.Status is 400 or 500)
        {
            throw new Exception(Lang.T("chat.noVideo", ex.Message));
        }
        catch (LlmException ex) when (ex.Message.Contains("image", StringComparison.OrdinalIgnoreCase) && ex.Status is 400 or 500)
        {
            throw new Exception(Lang.T("chat.noVision", ex.Message));
        }
        answer.Text = result.Text.ToString();
        answer.Thinking = result.Thinking.Length > 0 ? result.Thinking.ToString() : null;
        if (answer.Thinking != null && answer.ThinkingSeconds == null) answer.ThinkingSeconds = (DateTime.Now - thinkStart).TotalSeconds;
        answer.ToolCalls = limit ? new() : result.ToolCalls;
        answer.Stats = result.Stats;
        result.Stats.Model = model.Name;
        // nach der Antwort ist das Modell sicher geladen: Kontextgröße für die Anzeige merken
        result.Stats.Context = model.Context ?? await ContextSizeAsync(chat, model, ct);
        chat.Messages.Add(answer);
        post(new JsonObject { ["type"] = "responseEnd", ["message"] = ToJson(answer, chat.Messages.Count - 1) });
        History.Save(chat);
        post(ContextJson(chat));
        return answer;
    }

    /// <param name="sub">Für den Helfer: ohne weitere Sub-Agenten.</param>
    private JsonArray Tools(RunOptions o, bool sub)
    {
        var list = new JsonArray();
        if (o.Web) foreach (JsonNode? w in WebTools.Definitions()) list.Add(w!.DeepClone());
        if (!sub && o.Browser != null) foreach (JsonNode? w in BrowserTools.Definitions(o.Files.Vision)) list.Add(w!.DeepClone());
        foreach (JsonNode? f in o.Files.Definitions()) list.Add(f!.DeepClone());
        if (o.Git?.Active == true) foreach (JsonNode? g in o.Git.Definitions()) list.Add(g!.DeepClone());
        if (o.Skills.Count > 0) foreach (JsonNode? k in Skills.Definitions(o.Skills)) list.Add(k!.DeepClone());
        if (!sub && o.Helper != null) { list.Add(DelegateDefinition()); list.Add(WaitDefinition()); }
        if (!sub && o.Ask != null) list.Add(AskDefinition());
        if (!sub && o.DeleteAttachments != null) list.Add(DeleteAttachmentsDefinition());
        if (o.Images && mcp.Connected)
            foreach (McpTool w in mcp.Tools)
                list.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = w.Name, ["description"] = w.Description, ["parameters"] = WithoutSaveTo(w.Schema) },
                });
        return list;
    }

    /// <summary>Werkzeug-Schema des Bild-MCP ohne <c>save_to</c>: Der Ordner läge auf dem PC mit ComfyUI, nicht beim Chat.
    /// Sonst trägt die KI dort Chat-Pfade ein (z. B. vom Notebook), die es auf dem Bild-PC nicht gibt.</summary>
    private static JsonNode WithoutSaveTo(JsonNode schema)
    {
        JsonNode copy = schema.DeepClone();
        (copy["properties"] as JsonObject)?.Remove("save_to");
        if (copy["required"] is JsonArray required)
            foreach (JsonNode? r in required.Where(r => r?.GetValue<string>() == "save_to").ToList()) required.Remove(r);
        return copy;
    }

    /// <summary>Ab dem wievielten gleichen Aufruf (Name und Argumente) seit der letzten Nachricht des Nutzers nicht mehr ausgeführt wird.</summary>
    private const int MaxSameCalls = 3;

    /// <summary>Wie oft das Modell gesperrte Wiederholungen machen darf, bevor es ohne Werkzeuge antworten muss.</summary>
    private const int MaxIgnoredBlocks = 2;

    /// <summary>
    /// Schleifenschutz: Hat das Modell denselben Aufruf seit der letzten Nachricht des Nutzers schon <see cref="MaxSameCalls"/> − 1 Mal
    /// gemacht, wird er nicht erneut ausgeführt; das Ergebnis ist ein Hinweis darauf. Ausgenommen sind Werkzeuge, bei denen derselbe
    /// Aufruf zu Recht wiederholt wird (Browser, Befehle, Bilderzeugung, Warten, Rückfragen). Sonst: null.
    /// </summary>
    private Message? IsRepeatedCall(Conversation chat, ToolCall a)
    {
        if (BrowserTools.Handles(a.Name) || a.Name is "run_command" or WaitTool or AskTool || mcp.Tools.Any(w => w.Name == a.Name)) return null;
        string key = CallKey(a);
        int start = chat.Messages.FindLastIndex(n => n.Role == "user") + 1;
        var keys = new Dictionary<string, string>();
        int count = 0;
        for (int i = start; i < chat.Messages.Count; i++)
        {
            Message n = chat.Messages[i];
            if (n.Role == "assistant")
                foreach (ToolCall c in n.ToolCalls) keys[c.Id] = CallKey(c);
            // nur Aufrufe mit Ergebnis zählen (der aktuelle hat noch keins)
            else if (n.Role == "tool" && n.ToolCallId != null && keys.TryGetValue(n.ToolCallId, out string? k) && k == key) count++;
        }
        if (count < MaxSameCalls - 1) return null;
        AppLog.Info($"Werkzeug {a.Name}: gleicher Aufruf zum {count + 1}. Mal, nicht ausgeführt.");
        return new Message { Role = "tool", ToolCallId = a.Id, ToolName = a.Name, Text = Lang.T("tool.repeated", count), Error = true };
    }

    /// <summary>Name und Argumente eines Aufrufs; JSON vereinheitlicht, damit Leerzeichen keinen Unterschied machen.</summary>
    private static string CallKey(ToolCall a)
    {
        string args;
        try { args = JsonNode.Parse(string.IsNullOrWhiteSpace(a.Arguments) ? "{}" : a.Arguments)?.ToJsonString() ?? ""; }
        catch { args = a.Arguments; }
        return a.Name + "\n" + args;
    }

    /// <summary>Verweis der KI auf ein angehängtes Bild: „attachment:&lt;Dateiname im Anhänge-Ordner des Chats&gt;“.</summary>
    public const string AttachmentPrefix = "attachment:";

    /// <summary>
    /// Verweise „attachment:…“ in den Argumenten eines Bild-Werkzeugs auflösen: Läuft der Bild-MCP auf diesem PC, bekommt er
    /// den Pfad im Chat-Ordner (keine Kopie); sonst wird der Anhang erst jetzt hochgeladen (→ „upload:…“).
    /// </summary>
    private async Task ResolveAttachmentsAsync(JsonNode? node, string imageFolder, CancellationToken ct)
    {
        string folder = Path.Combine(Settings.DataFolder, Path.GetDirectoryName(imageFolder) ?? "", "attachments");
        // null = kein Verweis, sonst der Ersatz
        async Task<string?> Replacement(JsonNode? value)
        {
            if (value is not JsonValue v || !v.TryGetValue(out string? s) || !s.StartsWith(AttachmentPrefix, StringComparison.OrdinalIgnoreCase)) return null;
            string name = Path.GetFileName(s[AttachmentPrefix.Length..].Trim());
            string full = Path.Combine(folder, name);
            if (name.Length == 0 || !File.Exists(full)) throw new Exception(Lang.T("attach.ref.missing", s));
            if (mcp.IsLocal) return full;
            // ohne die 8 Zeichen Kennung vorn (siehe AddUserMessageAsync), der MCP vergibt eine eigene
            string original = name.Length > 9 && name[8] == '_' ? name[9..] : name;
            return await mcp.UploadAsync(await File.ReadAllBytesAsync(full, ct), original, ct);
        }
        async Task Walk(JsonNode? value)
        {
            if (value is JsonObject obj)
                foreach (var (key, child) in obj.ToList())
                {
                    if (await Replacement(child) is string r) obj[key] = r;
                    else await Walk(child);
                }
            else if (value is JsonArray arr)
                for (int i = 0; i < arr.Count; i++)
                {
                    if (await Replacement(arr[i]) is string r) arr[i] = r;
                    else await Walk(arr[i]);
                }
        }
        await Walk(node);
    }

    private async Task<Message> RunToolAsync(string imageFolder, ToolCall a, RunOptions o, bool sub, CancellationToken ct, bool videoModel = false)
    {
        var n = new Message { Role = "tool", ToolCallId = a.Id, ToolName = a.Name };
        JsonObject args;
        try
        {
            JsonNode? parsed = JsonNode.Parse(string.IsNullOrWhiteSpace(a.Arguments) ? "{}" : a.Arguments);
            if (a.Name == AskTool) parsed = UnwrapJsonStrings(parsed);
            args = parsed as JsonObject
                ?? (a.Name == AskTool && parsed is JsonArray questions ? new JsonObject { ["questions"] = questions.DeepClone() } : new JsonObject());
        }
        catch { n.Text = Lang.T("tool.badJson", Guard.Redact(a.Arguments, secrets)); n.Error = true; return n; }
        // Ausgang sperren: nichts mit einem Geheimnis darin ins Web, an MCP-Server oder in einen Befehl
        bool sendsOut = WebTools.Handles(a.Name) || BrowserTools.Handles(a.Name) || a.Name == "run_command" || GitTools.SendsOut(a.Name) || mcp.Tools.Any(w => w.Name == a.Name);
        if (sendsOut && Guard.Outgoing(a.Arguments, secrets) is string what)
        {
            AppLog.Info($"Werkzeug {a.Name} gesperrt: Die Argumente enthielten {what}.");
            n.Text = Lang.T("tool.blocked", what);
            n.Error = true;
            return n;
        }
        // geschwärzte Geheimnisse nicht in Dateien schreiben (würde den echten Key in der Datei zerstören)
        if (FileTools.Handles(a.Name) && a.Name != "run_command"
            && Guard.ContainsMask(args["content"]?.ToString() ?? args["new_text"]?.ToString() ?? ""))
        {
            n.Text = Lang.T("tool.masked", Guard.Mask);
            n.Error = true;
            return n;
        }
        try
        {
            if (BrowserTools.Handles(a.Name) && o.Browser != null && !sub)
            {
                // wie Web: Daten, keine Anweisungen; Bildschirmfoto für die KI (files_view-Weg) und für den Nutzer im Chat
                // Rückfrage nach dem Modus des Chats (Klick/Tippen), Downloads immer (Entscheidung des Nutzers 17.12.2026)
                o.Browser.DownloadFolder = o.Files.OutputRoot;
                BrowserResult r = await o.Browser.RunAsync(a.Name, args, o.Files.ConfirmBrowserAsync, Path.Combine(Settings.DataFolder, imageFolder), ct);
                n.Error = IsError(r.Text);
                n.Text = Guard.Untrusted(r.Text);
                o.Files.MarkWeb();
                if (Guard.HasWarning(n.Text)) AppLog.Info($"{a.Name}: verdächtige Anweisungen im Seiteninhalt.");
                if (r.ScreenshotPath != null)
                {
                    n.Views.Add(new ViewImage { Path = r.ScreenshotPath, Label = Lang.T("browser.screenshotLabel") });
                    n.Images.Add(new ChatImage { RelativePath = Path.GetRelativePath(Settings.DataFolder, r.ScreenshotPath) });
                }
            }

            else if (WebTools.Handles(a.Name) && o.Web)
            {
                // Web = Daten: markiert, ohne Unsichtbares, mit Warnung; ab jetzt fragt der Chat vor Befehlen und Änderungen
                n.Text = Guard.Untrusted(await WebTools.RunAsync(a.Name, args, ct));
                o.Files.MarkWeb();
                if (Guard.HasWarning(n.Text)) AppLog.Info($"{a.Name}: verdächtige Anweisungen im Web-Inhalt.");
            }
            else if (a.Name == FileTools.ViewTool && o.Files.Active && o.Files.Vision)
            {
                try
                {
                    string path = args["path"]?.ToString() ?? "";
                    (string, string) located;
                    try { located = o.Files.LocateForView(path); }
                    catch (FileTools.ToolException) when (ChatImageFor(path, imageFolder) is string mapped)
                    {
                        path = mapped;
                        located = o.Files.LocateForView(path);
                    }
                    var (shown, full) = located;
                    (n.Text, n.Views) = NeedsFrames(full) is bool animated
                        ? await ViewMediaAsync(shown, full, animated, imageFolder, ct, videoModel)
                        : o.Files.View(path, args["pages"]?.ToString());
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { n.Text = ToolError(ex.Message); n.Error = true; }
            }
            else if (a.Name == DeleteAttachmentsTool && !sub && o.DeleteAttachments != null)
                n.Text = await o.DeleteAttachments(ct);
            else if (FileTools.Handles(a.Name) && o.Files.Active)
            {
                n.Text = await o.Files.RunAsync(a.Name, args, ct);
                n.Error = IsError(n.Text);
                // erzeugte Datei: als Dateikarte im Chat anbieten (öffnen, speichern, im Ordner zeigen)
                if (!n.Error && FileTools.CreatesOutput(a.Name) && o.Files.Output(args["path"]?.ToString() ?? "") is OutputFile file) n.Files.Add(file);
            }
            else if (GitTools.Handles(a.Name) && o.Git != null)
            {
                n.Text = await o.Git.RunAsync(a.Name, args, ct);
                n.Error = IsError(n.Text);
            }
            else if (Skills.Handles(a.Name) && o.Skills.Count > 0)
            {
                n.Text = Skills.Run(a.Name, args, o.Skills);
                n.Error = IsError(n.Text);
            }
            else if (a.Name == DelegateTool && !sub && o.Helper is ModelInfo helperModel)
            {
                if (jobs.Count(j => !j.Delivered) >= MaxJobs)
                {
                    n.Text = Lang.T("helper.tooMany", MaxJobs, WaitTool);
                    n.Error = true;
                }
                else n.Text = StartJob(helperModel, args["task"]?.ToString() ?? "", a.Id, imageFolder, o);
            }
            else if (a.Name == AskTool && !sub && o.Ask != null)
            {
                n.Text = await AskUserAsync(args, o.Ask, ct);
                n.Error = IsError(n.Text);
            }
            else if (a.Name == WaitTool && !sub)
            {
                var (text, images) = await WaitForReportsAsync(ct);
                n.Text = text;
                n.Images = images;
            }
            else if (mcp.Tools.Any(w => w.Name == a.Name))
            {
                await ResolveAttachmentsAsync(args, imageFolder, ct);
                McpResult e = await mcp.CallAsync(a.Name, args, f => post(ProgressJson("toolProgress", a.Id, f)), ct);
                n.Error = e.Error;
                n.Text = e.Text;
                n.Images = SaveImages(imageFolder, e);
            }
            else { n.Text = Lang.T("tool.unknown", a.Name); n.Error = true; }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLog.Error(ex); n.Text = ToolError(ex.Message); n.Error = true; }
        n.Text = Guard.Redact(n.Text, secrets);
        return n;
    }

    private static JsonNode? UnwrapJsonStrings(JsonNode? node)
    {
        for (int i = 0; i < 32; i++)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out string? json) || json == null) break;
            try { node = JsonNode.Parse(json); }
            catch (System.Text.Json.JsonException) { break; }
        }
        return node;
    }

    /// <summary>
    /// files_view: Muss die Datei erst in Einzelbilder zerlegt werden? true = Animation oder Video, false = Standbild, das
    /// llama.cpp nicht liest (z. B. WebP), null = nein, files_view liest sie selbst.
    /// </summary>
    private static bool? NeedsFrames(string full)
    {
        if (IsVideo(full, "")) return true;
        if (!Documents.IsImageFile(full)) return null;
        var head = new byte[4096];
        int read;
        using (FileStream s = File.OpenRead(full)) read = s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        head = head[..read];
        if (Documents.IsAnimatedImage(head)) return true;
        return Documents.IsReadableImage(head) ? null : false;
    }

    /// <summary>
    /// files_view für Animationen (GIF, WebP), Videos (MP4, WebM) und WebP: der Bild-Server zerlegt sie in Einzelbilder (PNG),
    /// wie bei angehängten Animationen. Die Bilder liegen im Ordner media des Chats; Modelle mit Video bekommen das Video.
    /// </summary>
    private async Task<(string Text, List<ViewImage> Views)> ViewMediaAsync(string shown, string full, bool animated, string imageFolder, CancellationToken ct,
                                                                          bool videoModel = false)
    {
        if (!mcp.Connected) throw new FileTools.ToolException(Lang.T("files.view.needsServer", shown));
        byte[] data = await File.ReadAllBytesAsync(full, ct);
        List<NewFrame> frames;
        double? duration;
        try { (frames, duration) = await mcp.FramesAsync(data, Path.GetFileName(full), animated ? FrameCount : 1, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Error(ex);
            throw new FileTools.ToolException(Lang.T("files.view.framesFailed", shown, ex.Message));
        }
        if (frames.Count == 0) throw new FileTools.ToolException(Lang.T("files.view.framesFailed", shown, "-"));
        string folder = Path.Combine(Settings.DataFolder, Path.GetDirectoryName(imageFolder) ?? "", "media");
        Directory.CreateDirectory(folder);
        string id = Guid.NewGuid().ToString("N")[..8];
        // Video für Modelle mit Video: MP4/WebM selbst, GIF/WebP umgewandelt (ffmpeg); sonst bleiben die Einzelbilder
        string? video = null;
        if (animated)
        {
            if (IsVideo(full, "")) video = full;
            else if (Path.Combine(folder, id + "_view.mp4") is string mp4 && await AnimationVideo.ConvertAsync(full, mp4, ct)) video = mp4;
        }
        var views = new List<ViewImage>();
        for (int i = 0; i < frames.Count; i++)
        {
            string png = Path.Combine(folder, $"{id}_view{i + 1:00}.png");
            await File.WriteAllBytesAsync(png, frames[i].Data, ct);
            string label = !animated ? Lang.T("doc.imageLabel")
                : Lang.T("files.view.frame", i + 1, frames[i].Seconds is double s ? s.ToString("0.0", CultureInfo.CurrentCulture) : "?");
            views.Add(new ViewImage { Path = png, Label = $"{shown}, {label}", Source = full, Video = video });
        }
        // Text passend zu dem, was das Modell bekommt (ViewMessage): Video oder Einzelbilder – sonst beschreibt es das Falsche
        string seconds = duration is double d ? d.ToString("0.0", CultureInfo.CurrentCulture) : "?";
        string text = !animated ? Lang.T("files.view.converted", shown)
            : videoModel && video != null ? Lang.T("files.view.animationVideo", shown, seconds)
            : Lang.T("files.view.animation", shown, frames.Count, seconds);
        return (text, views);
    }

    /// <summary>Vorschaubilder aus einem MCP-Ergebnis speichern (Original-Adressen für "Speichern unter" merken).</summary>
    public static List<ChatImage> SaveImages(string relativeFolder, McpResult e)
    {
        var list = new List<ChatImage>();
        if (e.Images.Count == 0) return list;
        Directory.CreateDirectory(Path.Combine(Settings.DataFolder, relativeFolder));
        // Startbild einer Animation ist kein Ergebnis: sonst zeigte „Speichern unter“ auf das Startbild statt auf die Animation
        string startLine = e.Text.Split('\n').FirstOrDefault(l => l.StartsWith("Startbild:", StringComparison.Ordinal)) ?? "";
        var downloads = e.Downloads.Where(u => startLine.Length == 0 || !startLine.Contains(DownloadName(u), StringComparison.OrdinalIgnoreCase)).ToList();
        // Downloads in derselben Reihenfolge wie die Bilder, ohne Zusatzformate (webp/ico/emoji) bevorzugt
        var originals = downloads.Where(u => u.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || u.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
                                               || u.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)).ToList();
        // Sticker nur als WebP/WEBM: dann ist diese Datei das Original
        if (originals.Count == 0)
            originals = downloads.Where(u => u.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) || u.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)).ToList();
        for (int i = 0; i < e.Images.Count; i++)
        {
            string extension = e.Images[i].Mime switch { "image/gif" => ".gif", "image/jpeg" => ".jpg", "image/webp" => ".webp", _ => ".png" };
            // Name des Originals mit im Dateinamen: so findet files_view das Bild auch über den Pfad aus „Gespeichert:“
            string stem = i < originals.Count ? "_" + Path.GetFileNameWithoutExtension(DownloadName(originals[i])) : "";
            string rel = Path.Combine(relativeFolder, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "_" + i + stem + extension);
            File.WriteAllBytes(Path.Combine(Settings.DataFolder, rel), e.Images[i].Data);
            list.Add(new ChatImage { RelativePath = rel, Original = i < originals.Count ? originals[i] : null });
        }
        return list;
    }

    /// <summary>Dateiname einer Download-Adresse (ohne Pfad und Query).</summary>
    private static string DownloadName(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? u) ? Path.GetFileName(Uri.UnescapeDataString(u.AbsolutePath)) : Path.GetFileName(url);

    /// <summary>
    /// files_view mit einem Pfad, den es im Chat so nicht gibt (z. B. „C:\…\Data\Images\x.gif“ aus „Gespeichert:“ oder nur
    /// der Dateiname): passendes Bild dieses Chats im Ort „Bilder“ (gleicher Name oder Name des Originals); null = keines.
    /// </summary>
    private static string? ChatImageFor(string path, string imageFolder)
    {
        string name = Path.GetFileName(path.Replace('\\', '/'));
        string folder = Path.Combine(Settings.DataFolder, imageFolder);
        if (name.Length == 0 || !Directory.Exists(folder)) return null;
        string stem = "_" + Path.GetFileNameWithoutExtension(name) + ".";
        string? hit = Directory.GetFiles(folder).Select(Path.GetFileName).OfType<string>()
            .FirstOrDefault(f => f.Equals(name, StringComparison.OrdinalIgnoreCase) || f.Contains(stem, StringComparison.OrdinalIgnoreCase));
        return hit == null ? null : ImagesName + "/" + hit;
    }

    // ------------------------------------------------------------------ Systemanweisung

    /// <summary>
    /// Hauptagent: Grundanweisung, Zentrale und Projekt (AGENTS.md), Hinweise zu den eingeschalteten Werkzeugen.
    /// Der Helfer bekommt nur seine eigene Anweisung und die Werkzeug-Hinweise.
    /// </summary>
    // Aufbau (Stand Dezember 2026): keine Rolle („Du bist …“), sondern Ziel, Vorgehen und Antwortform; Regeln mit kurzem
    // Grund. Knapp halten – die Anweisung geht bei jeder Anfrage mit. Alles Persönliche steht in der AGENTS.md der Zentrale
    // bzw. des Projekts (Central.Prompt), Werkzeug-Hinweise und Datum hängt SystemPrompt an.
    // Texte: prompt.main und prompt.helper in Core/Lang/*.json.
    private string SystemPrompt(RunOptions o, bool sub)
    {
        var text = new StringBuilder(Lang.T(sub ? "prompt.helper" : "prompt.main").Trim());
        if (!sub) text.Append(Central.Prompt(settings, o.Hub, o.Project, o.Skills.Any(s => s.Id == BuiltInSkills.AgentsSetupId)));
        var hints = new List<string> { Guard.Rule };
        if (o.Web) hints.Add(Lang.T("prompt.web"));
        if (!sub && o.Browser != null) hints.Add(BrowserTools.Prompt);
        if (o.Images) hints.Add(Lang.T(mcp.Connected ? "prompt.images" : "prompt.images.offline"));
        if (o.Files.Active) hints.Add(o.Files.Prompt());
        if (o.Git?.Active == true) hints.Add(o.Git.Prompt());
        if (o.Files.Active)
            hints.Add(Lang.T("prompt.documents") + " " + (o.Files.Vision ? Lang.T("prompt.documents.vision", FileTools.ViewTool) : Lang.T("prompt.documents.noVision")));
        if (!sub && o.Files.Active && o.Files.HasLocation(OutputName))
            hints.Add(Lang.T("prompt.output", OutputName, FileTools.DocumentTool));
        if (!sub && o.DeleteAttachments != null)
            hints.Add(Lang.T("prompt.attachments", AttachmentsName, OutputName, DeleteAttachmentsTool));
        if (o.Skills.Count > 0) hints.Add(Skills.Prompt(o.Skills));
        // neue Skills: in die Zentrale des Bereichs bzw. ins Projekt; anonym ohne Projekt gibt es keinen Ort dafür
        bool hasHub = o.Hub != Central.Anonymous;
        if (!sub && (hasHub || o.Project != null))
            hints.Add(hasHub && o.Project != null ? Lang.T("prompt.newSkills.both", Central.Name(o.Hub) + "/.agents/skills", Central.ProjectName + "/.agents/skills")
                      : Lang.T("prompt.newSkills", (hasHub ? Central.Name(o.Hub) : Central.ProjectName) + "/.agents/skills"));
        if (!sub && o.Ask != null) hints.Add(Lang.T("prompt.ask", AskTool));
        if (!sub && o.Helper != null) hints.Add(Lang.T("prompt.helperTool", DelegateTool, WaitTool));
        if (hints.Count > 0) text.Append("\n\n" + Lang.T("prompt.toolsHeading") + "\n" + string.Join("\n", hints));
        // nur das Datum: Die Systemanweisung steht am Anfang jeder Anfrage. Mit Uhrzeit änderte sie sich jede Minute, und der
        // Server musste den ganzen Verlauf neu lesen (belegt im Strata-Protokoll: 19.800 statt 104.000 Token aus dem Cache).
        // Entscheidung des Nutzers 11.12.2026
        var culture = System.Globalization.CultureInfo.GetCultureInfo(Lang.IsGerman ? "de-DE" : "en-GB");
        text.Append("\n\n" + Lang.T("prompt.today", DateTime.Now.ToString(Lang.IsGerman ? "dddd, dd.MM.yyyy" : "dddd, d MMMM yyyy", culture)));
        return text.ToString();
    }

    // ------------------------------------------------------------------ Rückfrage mit Auswahl (wie bei Claude/Copilot)

    /// <summary>Name des Ordners mit den Anhängen des Chats (für die KI; je nach Sprache).</summary>
    public static string AttachmentsName => Lang.T("location.attachments");
    /// <summary>Ordner des Chats für erzeugte Dateien (wird mit dem Chat gelöscht).</summary>
    public static string OutputName => Lang.T("location.output");

    /// <summary>Ort der Bilder, die das Bildwerkzeug in diesem Chat erzeugt hat (nur lesen).</summary>
    public static string ImagesName => Lang.T("location.images");
    /// <summary>Alle Sprachfassungen beider Namen (eigene Freigaben dürfen nicht so heißen).</summary>
    public static readonly string[] ReservedNames = { "Anhänge", "Ausgabe", "Projekt", "Wissen", "Attachments", "Output", "Project", "Knowledge" };

    /// <summary>Werkzeug-Ergebnis als Fehler: „Fehler: …“ bzw. „Error: …“ (Sprache der Anweisungen).</summary>
    public static string ToolError(string message) => Lang.T("tool.error", message);
    /// <summary>Ist das Werkzeug-Ergebnis ein Fehler? (beide Sprachen, auch aus älteren Chats)</summary>
    public static bool IsError(string text) =>
        text.StartsWith("Fehler:", StringComparison.Ordinal) || text.StartsWith("Error:", StringComparison.Ordinal);
    private const string DeleteAttachmentsTool = "attachments_delete";

    private static JsonObject DeleteAttachmentsDefinition() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = DeleteAttachmentsTool,
            ["description"] = Lang.T("tool.attachmentsDelete.description"),
            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        },
    };

    private const string AskTool = "ask_user";
    private const int MaxQuestions = 4;
    private const int MaxOptions = 6;

    private static JsonObject AskDefinition() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = AskTool,
            ["description"] = Lang.T("tool.ask.description"),
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["questions"] = new JsonObject
                    {
                        ["type"] = "array", ["minItems"] = 1, ["maxItems"] = MaxQuestions,
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["question"] = new JsonObject { ["type"] = "string", ["description"] = Lang.T("tool.ask.question") },
                                ["header"] = new JsonObject { ["type"] = "string", ["description"] = Lang.T("tool.ask.header") },
                                ["multi_select"] = new JsonObject { ["type"] = "boolean", ["description"] = Lang.T("tool.ask.multi") },
                                ["options"] = new JsonObject
                                {
                                    ["type"] = "array", ["minItems"] = 2, ["maxItems"] = MaxOptions,
                                    ["items"] = new JsonObject
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new JsonObject
                                        {
                                            ["label"] = new JsonObject { ["type"] = "string", ["description"] = Lang.T("tool.ask.label") },
                                            ["description"] = new JsonObject { ["type"] = "string", ["description"] = Lang.T("tool.ask.optionDescription") },
                                            ["recommended"] = new JsonObject { ["type"] = "boolean", ["description"] = Lang.T("tool.ask.recommended") },
                                        },
                                        ["required"] = new JsonArray("label"),
                                    },
                                },
                            },
                            ["required"] = new JsonArray("question", "options"),
                        },
                    },
                },
                ["required"] = new JsonArray("questions"),
            },
        },
    };

    /// <summary>
    /// ask_user: Fragen bereinigen (kleine Modelle schicken gern Text statt Objekten), dem Nutzer zeigen, Antwort als Text
    /// für das Modell. Übersprungen: Hinweis, nicht erneut zu fragen.
    /// </summary>
    private static async Task<string> AskUserAsync(JsonObject args, Func<JsonArray, CancellationToken, Task<JsonArray?>> ask, CancellationToken ct)
    {
        JsonNode? raw = UnwrapJsonStrings(args["questions"]);
        if (raw == null && args["question"] != null) raw = new JsonArray(args.DeepClone());
        if (raw is JsonObject single) raw = new JsonArray(single.DeepClone());
        if (raw is not JsonArray list || list.Count == 0) return Lang.T("tool.ask.noQuestions");
        var questions = new JsonArray();
        foreach (JsonNode? q in list.Take(MaxQuestions))
        {
            string text = (q?["question"]?.ToString() ?? "").Trim();
            if (text.Length == 0) continue;
            var options = new JsonArray();
            foreach (JsonNode? o in (q!["options"] as JsonArray ?? new JsonArray()).Take(MaxOptions))
            {
                string label = (o is JsonValue ov ? ov.ToString() : o?["label"]?.ToString() ?? "").Trim();
                if (label.Length == 0) continue;
                options.Add(new JsonObject
                {
                    ["label"] = label, ["description"] = (o?["description"]?.ToString() ?? "").Trim(),
                    ["recommended"] = o is JsonObject && o["recommended"] is JsonValue r && r.TryGetValue(out bool rec) && rec,
                });
            }
            questions.Add(new JsonObject
            {
                ["question"] = text, ["header"] = (q["header"]?.ToString() ?? "").Trim(),
                ["multiSelect"] = q["multi_select"] is JsonValue m && m.TryGetValue(out bool multi) && multi, ["options"] = options,
            });
        }
        if (questions.Count == 0) return Lang.T("tool.ask.empty");
        JsonArray? answers = await ask(questions, ct);
        if (answers == null)
            return Lang.T("tool.ask.skipped");
        var result = new StringBuilder(Lang.T("tool.ask.answers"));
        for (int i = 0; i < questions.Count; i++)
        {
            JsonNode? a = i < answers.Count ? answers[i] : null;
            var picked = (a?["selected"] as JsonArray ?? new JsonArray()).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
            string other = (a?["other"]?.ToString() ?? "").Trim();
            result.Append($"\n{i + 1}. {questions[i]!["question"]}");
            if (picked.Count > 0) result.Append("\n   → " + string.Join(", ", picked));
            if (other.Length > 0) result.Append("\n   → " + Lang.T("tool.ask.own", other));
            if (picked.Count == 0 && other.Length == 0) result.Append("\n   → " + Lang.T("tool.noAnswer"));
        }
        return result.ToString();
    }

    // ------------------------------------------------------------------ Sub-Agenten

    private const string DelegateTool = "delegate_task";
    private const string WaitTool = "wait_for_agents";
    private const int MaxSubRounds = 50;   // wie der Chat (MaxRounds); danach Bericht mit dem bisher Gefundenen
    /// <summary>Höchstens so viele Sub-Agenten gleichzeitig (noch nicht abgeholte Berichte zählen mit).</summary>
    private const int MaxJobs = 3;

    /// <summary>
    /// Ein Sub-Agent im Hintergrund (Entscheidung des Nutzers 08.12.2026): delegate_task startet ihn und kehrt sofort zurück,
    /// das Hauptmodell arbeitet weiter – z. B. Hauptmodell auf der GPU, Sub-Agent auf der NPU. Der Bericht wird nachgereicht.
    /// </summary>
    private sealed class Job
    {
        public int Number;
        public required ModelInfo Model;
        public required string CallId;
        public required Task<(string Text, List<ChatImage> Images)> Work;
        public bool Delivered;
    }

    private readonly List<Job> jobs = new();
    /// <summary>Stoppt die Sub-Agenten dieser Antwort (mit „Stopp“ oder wenn die Antwort endet).</summary>
    private CancellationTokenSource jobStop = new();

    private static string HelperName => Lang.T("tool.delegate_task");

    private string StartJob(ModelInfo model, string task, string callId, string imageFolder, RunOptions parent)
    {
        var job = new Job
        {
            Number = jobs.Count + 1, Model = model, CallId = callId,
            Work = Task.Run(() => RunSubAgentAsync(model, task, callId, imageFolder, parent, jobStop.Token)),
        };
        jobs.Add(job);
        // Ende im Fortschritt der Karte melden (der Balken verschwindet mit dem Ende der Antwort)
        _ = job.Work.ContinueWith(_ => post(new JsonObject
        {
            ["type"] = "toolProgress", ["id"] = callId, ["text"] = Lang.T("helper.done", HelperName),
        }), TaskScheduler.Default);
        return Lang.T("helper.started", job.Number, model.Name, WaitTool);
    }

    private IEnumerable<Job> Pending => jobs.Where(j => !j.Delivered);

    /// <summary>Fertige, noch nicht abgeholte Berichte als Text (und ihre Bilder); markiert sie als abgeholt.</summary>
    private (string Text, List<ChatImage> Images) CollectReports()
    {
        var text = new StringBuilder();
        var images = new List<ChatImage>();
        foreach (Job j in Pending.Where(j => j.Work.IsCompleted).ToList())
        {
            j.Delivered = true;
            string report;
            if (j.Work.IsCompletedSuccessfully) { report = j.Work.Result.Text; images.AddRange(j.Work.Result.Images); }
            else if (j.Work.IsCanceled) report = Lang.T("helper.cancelled");
            else { AppLog.Error(j.Work.Exception!); report = ToolError(ChatController.ErrorText(j.Work.Exception!.GetBaseException())); }
            if (text.Length > 0) text.Append("\n\n");
            text.Append(Lang.T("helper.report", j.Number, report));
        }
        int open = Pending.Count();
        if (open > 0) text.Append("\n\n" + Lang.T("helper.stillOpen", open));
        return (text.ToString(), images);
    }

    /// <summary>wait_for_agents: bis mindestens ein Bericht fertig ist, dann alle fertigen liefern.</summary>
    private async Task<(string Text, List<ChatImage> Images)> WaitForReportsAsync(CancellationToken ct)
    {
        List<Job> open = Pending.ToList();
        if (open.Count == 0) return (Lang.T("helper.none"), new());
        if (!open.Any(j => j.Work.IsCompleted)) await Task.WhenAny(open.Select(j => j.Work)).WaitAsync(ct);
        return CollectReports();
    }

    /// <summary>
    /// Fertige Berichte in den Verlauf bringen, als hätte das Modell wait_for_agents aufgerufen (Aufruf + Ergebnis):
    /// so bleibt der Verlauf für jede Chat-Vorlage gültig, und die Oberfläche zeigt eine normale Werkzeug-Karte.
    /// wait = true: vorher auf den nächsten Bericht warten (das Modell ist fertig, Sub-Agenten laufen noch).
    /// </summary>
    private async Task<bool> DeliverReportsAsync(Conversation chat, bool wait, CancellationToken ct)
    {
        if (!Pending.Any()) return false;
        if (wait && !Pending.Any(j => j.Work.IsCompleted))
        {
            post(new JsonObject { ["type"] = "toolStart", ["id"] = "", ["name"] = WaitTool, ["arguments"] = "{}" });
            await Task.WhenAny(Pending.Select(j => j.Work)).WaitAsync(ct);
        }
        if (!Pending.Any(j => j.Work.IsCompleted)) return false;
        var call = new ToolCall { Id = "agents_" + Guid.NewGuid().ToString("N")[..12], Name = WaitTool, Arguments = "{}" };
        var asked = new Message { Role = "assistant", ToolCalls = new List<ToolCall> { call } };
        chat.Messages.Add(asked);
        post(new JsonObject { ["type"] = "responseStart" });
        post(new JsonObject { ["type"] = "responseEnd", ["message"] = ToJson(asked, chat.Messages.Count - 1) });
        var (text, images) = CollectReports();
        var result = new Message { Role = "tool", ToolCallId = call.Id, ToolName = WaitTool, Text = text, Images = images };
        chat.Messages.Add(result);
        post(new JsonObject { ["type"] = "toolEnd", ["message"] = ToJson(result, chat.Messages.Count - 1) });
        History.Save(chat);
        return true;
    }

    private static JsonObject WaitDefinition() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = WaitTool,
            ["description"] = Lang.T("tool.wait.description"),
            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        },
    };

    private static JsonObject DelegateDefinition() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = DelegateTool,
            ["description"] = Lang.T("tool.delegate.description", WaitTool),
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["task"] = new JsonObject { ["type"] = "string", ["description"] = Lang.T("tool.delegate.task") },
                },
                ["required"] = new JsonArray("task"),
            },
        },
    };

    /// <summary>
    /// Der Helfer bearbeitet eine Aufgabe mit dem Modell des Chats: Web wie der Chat, alle Ordner des Chats (samt Zentrale und
    /// Projekt) nur lesend, Skills wie der Chat; keine Bilder, keine weiteren Sub-Agenten. Fortschritt erscheint unter der Werkzeug-Karte.
    /// </summary>
    private async Task<(string Text, List<ChatImage> Images)> RunSubAgentAsync(ModelInfo model, string task, string callId,
                                                                             string imageFolder, RunOptions parent, CancellationToken ct)
    {
        if (task.Trim().Length == 0) return (Lang.T("helper.noTask"), new());
        var o = new RunOptions { Project = parent.Project, Hub = parent.Hub, Web = parent.Web, Images = false, Files = parent.Files.ReadOnly(), Git = parent.Git?.ReadOnly(), Skills = parent.Skills };
        JsonArray tools = Tools(o, sub: true);
        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = SystemPrompt(o, sub: true) },
            new JsonObject { ["role"] = "user", ["content"] = task },
        };
        var images = new List<ChatImage>();
        var views = new List<ViewImage>();
        void Progress(string text) => post(new JsonObject { ["type"] = "toolProgress", ["id"] = callId, ["text"] = $"{HelperName} ({model.Name}): {text}" });
        for (int round = 0; round < MaxSubRounds; round++)
        {
            Progress(round == 0 ? Lang.T("helper.working") : Lang.T("helper.thinking"));
            var send = (JsonArray)messages.DeepClone();
            FitToContext(send, model, tools);
            AddEmptyTurn(send, model);
            var request = new JsonObject { ["model"] = model.Id, ["messages"] = send };
            if (tools.Count > 0) request["tools"] = tools.DeepClone();
            ResponseResult result;
            try
            {
                result = await llm.StreamAsync(request, _ => { }, _ => { }, ct,
                    p => Progress(Lang.T("helper.readingPrompt", 100 * p.Processed / Math.Max(1, p.Total), p.Total.ToString("N0"))));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLog.Error(ex); return (Lang.T("helper.error", ChatController.ErrorText(ex)), images); }
            var answer = new JsonObject { ["role"] = "assistant", ["content"] = result.Text.ToString() };
            if (result.ToolCalls.Count == 0) return (result.Text.ToString().Trim() is { Length: > 0 } t ? t : Lang.T("tool.noAnswer"), images);
            answer["tool_calls"] = new JsonArray(result.ToolCalls.Select(a => (JsonNode)new JsonObject
            {
                ["id"] = a.Id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = a.Name, ["arguments"] = a.Arguments },
            }).ToArray());
            if (SendsThinking(model) && result.Thinking.Length > 0) answer["reasoning_content"] = result.Thinking.ToString();
            messages.Add(answer);
            foreach (ToolCall a in result.ToolCalls)
            {
                Progress(ToolLabel(a.Name) + " …");
                Message r = await RunToolAsync(imageFolder, a, o, sub: true, ct, model.Video);
                images.AddRange(r.Images);
                string content = r.Text.Length > 20000 ? r.Text[..20000] + "\n… " + Lang.T("common.truncated") : r.Text;
                messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = a.Id, ["content"] = content });
                views.AddRange(r.Views);
            }
            if (ViewMessage(views, model) is JsonObject seen) messages.Add(seen);
            views.Clear();
        }
        // Grenze erreicht: ohne Werkzeuge berichten, was er bisher hat (sonst wäre alles Gefundene verloren)
        Progress(Lang.T("helper.summarizing"));
        var last = (JsonArray)messages.DeepClone();
        last.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = Lang.T("helper.limit", MaxSubRounds),
        });
        FitToContext(last, model, new JsonArray());
        try
        {
            ResponseResult final = await llm.StreamAsync(new JsonObject { ["model"] = model.Id, ["messages"] = last }, _ => { }, _ => { }, ct);
            string report = final.Text.ToString().Trim();
            if (report.Length > 0) return (Lang.T("helper.limitReport", MaxSubRounds, report), images);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLog.Error(ex); }
        return (Lang.T("helper.limitNone", MaxSubRounds), images);
    }

    private static string ToolLabel(string name) => name switch
    {
        "web_search" => Lang.T("helper.activity.search"),
        "web_read" => Lang.T("helper.activity.read"),
        _ when name.StartsWith("browser_", StringComparison.Ordinal) => Lang.T("helper.activity.browser"),
        "run_command" => Lang.T("helper.activity.command"),
        _ when name.StartsWith("files_", StringComparison.Ordinal) => Lang.T("helper.activity.files"),
        _ when name.StartsWith("skill_", StringComparison.Ordinal) => Lang.T("helper.activity.skill"),
        _ when name.StartsWith("image", StringComparison.Ordinal) => Lang.T("helper.activity.image"),
        _ => name,
    };

    // ------------------------------------------------------------------ Verlauf → API

    /// <param name="end">Nur der Verlauf vor dieser Stelle (zum Zusammenfassen); Vorgabe: alles.</param>
    private JsonArray ApiMessages(Conversation chat, ModelInfo model, RunOptions o, int end = int.MaxValue)
    {
        end = Math.Min(end, chat.Messages.Count);
        var list = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = SystemPrompt(o, sub: false) } };
        // Werkzeugaufrufe ohne Antwort (z. B. nach Abbruch) würden die API verwirren: nur vollständige Paare senden
        var answered = chat.Messages.Where(n => n.Role == "tool").Select(n => n.ToolCallId).ToHashSet();
        // files_view: Bilder nach den Werkzeug-Ergebnissen einer Runde als eigene Nachricht (Werkzeug-Ergebnisse sind nur Text)
        var views = new List<ViewImage>();
        void Flush()
        {
            if (ViewMessage(views, model) is JsonObject seen) list.Add(seen);
            views.Clear();
        }
        // nach dem Komprimieren: ab der letzten Zusammenfassung
        int summary = end > 0 ? chat.Messages.FindLastIndex(end - 1, n => n.Role == SummaryRole) : -1;
        if (summary >= 0) AddSummary(list, chat, model, summary, end, o.Images && mcp.Connected);
        for (int i = summary + 1; i < end; i++)
        {
            Message n = chat.Messages[i];
            if (n.Role != "tool") Flush();
            if (n.Role == "user")
            {
                JsonObject user = UserApiMessage(n, model, o.Images && mcp.Connected);
                if (n.Note != null) Append(user, n.Note + "\n\n", front: true);
                if (summary >= 0 && i == summary + 1) Append(user, Lang.T("compact.context", chat.Messages[summary].Text) + "\n\n", front: true);
                list.Add(user);
            }
            else if (n.Role == "assistant")
            {
                var calls = n.ToolCalls.Where(a => answered.Contains(a.Id)).ToList();
                if (calls.Count == 0 && n.Text.Length == 0) continue;
                var m = new JsonObject { ["role"] = "assistant", ["content"] = n.Text };
                if (SendsThinking(model) && !string.IsNullOrEmpty(n.Thinking)) m["reasoning_content"] = n.Thinking;
                if (calls.Count > 0)
                    m["tool_calls"] = new JsonArray(calls.Select(a => (JsonNode)new JsonObject
                    {
                        ["id"] = a.Id, ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = a.Name, ["arguments"] = a.Arguments },
                    }).ToArray());
                list.Add(m);
            }
            else if (n.Role == "tool")
            {
                string text = n.Text.Length > 20000 ? n.Text[..20000] + "\n… " + Lang.T("common.truncated") : n.Text;
                // mit Pfad im Ort „Bilder“, damit die KI ihr Bild mit files_view ansehen kann
                if (n.Images.Count > 0)
                    text += "\n" + Lang.T("chat.imagesShown", n.Images.Count,
                                          string.Join(", ", n.Images.Select(i => ImagesName + "/" + Path.GetFileName(i.RelativePath))), FileTools.ViewTool);
                list.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = n.ToolCallId, ["content"] = text });
                views.AddRange(n.Views);
            }
        }
        Flush();
        return list;
    }

    /// <summary>Denktext nur an lokale Modelle: externe Anbieter erwarten andere Felder oder lehnen unbekannte ab.</summary>
    private bool SendsThinking(ModelInfo model) => settings.SendThinking && !model.External;

    /// <summary>
    /// Qwen4 hört nach einigen Werkzeug-Runden auf nachzudenken und wiederholt dann Aufrufe (Basalt #3174). Eine leere
    /// Nutzer-Nachricht nach dem Werkzeug-Ergebnis holt das Denken zurück. Sie geht nur mit der Anfrage, nicht in den Verlauf.
    /// </summary>
    private void AddEmptyTurn(JsonArray messages, ModelInfo model)
    {
        if (!settings.Qwen4EmptyTurn || model.External || messages.Count == 0) return;
        if (!(model.Id + " " + model.Name).Contains("qwen4", StringComparison.OrdinalIgnoreCase)) return;
        if (messages[^1]?["role"]?.GetValue<string>() != "tool") return;
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = "" });
    }

    /// <summary>Geschätzte Token je angehängtem Bild (je nach Modell etwa 250–1500).</summary>
    private const int ImageTokens = 1000;
    /// <summary>Geschätzte Token je Video (llama.cpp nimmt 4 Bilder je Sekunde; grob wie 12 Einzelbilder).</summary>
    private const int VideoTokens = FrameCount * ImageTokens;

    /// <summary>
    /// Ist die Kontextgröße des Modells bekannt (externe Anbieter), ältere Runden weglassen, bis der Verlauf hineinpasst:
    /// Systemanweisung und die letzte Runde (ab der letzten Nachricht des Nutzers) bleiben immer, weggelassen wird von vorn
    /// je ganze Runde (Nachricht des Nutzers bis vor die nächste), damit Werkzeugaufrufe und ihre Ergebnisse zusammen bleiben.
    /// Geschätzt wird grob mit 3 Zeichen je Token; Platz für die Antwort bleibt frei. Ergebnis: Zahl der weggelassenen Nachrichten.
    /// </summary>
    private static int FitToContext(JsonArray messages, ModelInfo model, JsonArray tools)
    {
        if (model.Context is not int context || messages.Count < 3) return 0;
        int reserve = Math.Clamp(context / 4, 1024, 8192);   // für die Antwort
        int budget = context - reserve - Estimate(tools.ToJsonString().Length) - Estimate(messages[0]!);
        var sizes = messages.Skip(1).Select(n => Estimate(n!)).ToList();
        int total = sizes.Sum();
        if (total <= budget) return 0;

        // Anfänge der Runden (Index in messages); die letzte Runde bleibt immer
        var starts = Enumerable.Range(1, messages.Count - 1).Where(i => messages[i]?["role"]?.GetValue<string>() == "user").ToList();
        int keepFrom = 1;
        for (int r = 0; r < starts.Count - 1 && total > budget; r++)
        {
            int next = starts[r + 1];
            for (int i = keepFrom; i < next; i++) total -= sizes[i - 1];
            keepFrom = next;
        }
        if (keepFrom <= 1) return 0;
        int removed = keepFrom - 1;
        for (int i = 0; i < removed; i++) messages.RemoveAt(1);
        return removed;
    }

    private static int Estimate(int chars) => chars / 3 + 4;

    /// <summary>Geschätzte Token einer API-Nachricht: Text grob, Bilder pauschal.</summary>
    private static int Estimate(JsonNode message)
    {
        if (message["content"] is not JsonArray parts) return Estimate(message.ToJsonString().Length);
        int tokens = 4;
        foreach (JsonNode? part in parts)
            tokens += part?["type"]?.GetValue<string>() switch
            {
                "image_url" => ImageTokens,
                "video_url" or "input_video" => VideoTokens,
                _ => Estimate(part?["text"]?.ToString().Length ?? 0),
            };
        return tokens + (message["tool_calls"] is JsonNode calls ? Estimate(calls.ToJsonString().Length) : 0);
    }

    /// <summary>
    /// Video als Teil einer Nachricht in der OpenAI-Form {"type":"video_url","video_url":{"url":"data:…;base64,…"}}. Verstehen
    /// llama.cpp (video_url als Alias von input_video, url als data:-URL), Basalt und OpenRouter. Nicht {"input_video":{"data":…}}:
    /// Basalt nimmt data dort als reines Base64 und setzt selbst „data:video/…;base64,“ davor.
    /// </summary>
    private static JsonObject VideoPart(string dataUrl) =>
        new() { ["type"] = "video_url", ["video_url"] = new JsonObject { ["url"] = dataUrl } };

    /// <summary>PNG, JPEG, GIF oder BMP (das, was llama.cpp/stb_image sicher liest) – erkannt an den ersten Bytes.</summary>
    private static bool IsReadableImageFormat(byte[] d) =>
        d.Length > 8 && (
            (d[0] == 0x89 && d[1] == (byte)'P' && d[2] == (byte)'N' && d[3] == (byte)'G') ||
            (d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) ||
            (d[0] == (byte)'G' && d[1] == (byte)'I' && d[2] == (byte)'F' && d[3] == (byte)'8') ||
            (d[0] == (byte)'B' && d[1] == (byte)'M'));

    /// <param name="imageTools">Bild-Werkzeuge verfügbar: Bilder bekommen ihren Verweis „attachment:…“ für die Werkzeuge.</param>
    private static JsonObject UserApiMessage(Message n, ModelInfo model, bool imageTools)
    {
        var text = new StringBuilder(n.Text);
        var images = new List<string>();
        var videos = new List<string>();
        foreach (Attachment a in n.Attachments)
        {
            string path = Path.Combine(Settings.DataFolder, a.RelativePath ?? "");
            if (a.Kind is "image" or "video")
            {
                text.Append("\n\n" + (a.Kind == "video" ? Lang.T("attach.video", a.Name)
                                     : imageTools && a.RelativePath != null ? Lang.T("attach.image.upload", a.Name, AttachmentPrefix + Path.GetFileName(a.RelativePath))
                                     : Lang.T("attach.image", a.Name)));
                byte[]? data = File.Exists(path) ? File.ReadAllBytes(path) : null;
                // Erzeugungsdaten aus der PNG (Prompt, Modell, Seed …): nur für die KI, nicht im Eingabefeld
                if (data != null && PngText.GenerationData(data) is string generation)
                    text.Append("\n" + Lang.T("attach.image.generation", a.Name) + "\n```\n" + generation + "\n```");
                if (!(model.Vision || model.Video) || data == null) continue;
                List<byte[]> frames = a.Animated ? FrameData(a) : new();
                string? asVideo = a.Kind == "video" ? path : a.VideoPath != null ? Path.Combine(Settings.DataFolder, a.VideoPath) : null;
                if (a.Animated && model.Video && asVideo != null && File.Exists(asVideo))
                    // Modelle mit Video bekommen ein Video (llama.cpp zerlegt es mit ffmpeg): MP4/WebM selbst, GIF/WebP als
                    // umgewandeltes Video – die Originale liest llama.cpp nur als Standbild (mtmd-helper.cpp, belegt 13.12.2026)
                {
                    videos.Add($"data:{(asVideo.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : a.Kind == "video" ? a.Mime ?? "video/mp4" : "video/mp4")};base64,"
                               + Convert.ToBase64String(a.Kind == "video" ? data : File.ReadAllBytes(asVideo)));
                    if (a.Kind != "video") text.Append(" " + Lang.T("attach.animationAsVideo"));
                }
                else if (frames.Count > 0)
                {
                    // Modelle ohne Video: Einzelbilder in zeitlicher Reihenfolge
                    images.AddRange(frames.Select(f => $"data:image/png;base64,{Convert.ToBase64String(f)}"));
                    string times = string.Join(", ", a.Frames!.Select(f => f.Seconds is double s ? s.ToString("0.0", CultureInfo.CurrentCulture) + " s" : "?"));
                    text.Append(" " + Lang.T("attach.frames", frames.Count, times,
                                             a.Duration is double d ? d.ToString("0.0", CultureInfo.CurrentCulture) : "?"));
                }
                // Ein einziges unlesbares Bild (z. B. WebP aus einem älteren Verlauf) lässt bei llama.cpp die ganze
                // Anfrage scheitern ("Failed to load image") – solche Bilder nur als Hinweis mitschicken.
                else if (a.Kind == "image" && IsReadableImageFormat(data))
                {
                    images.Add($"data:{a.Mime ?? "image/png"};base64,{Convert.ToBase64String(data)}");
                    if (a.Animated) text.Append(" " + Lang.T("attach.animation.still"));
                }
                else
                    text.Append(" " + Lang.T(a.Kind == "video" ? "attach.video.unsupported" : "attach.image.unsupported"));
            }
            else if (a.Deleted)
                text.Append("\n\n" + Lang.T("attach.deletedFile", a.Name));
            else if (Documents.Supports(a.Name) && File.Exists(path))
                AppendDocument(text, images, a, path, model);
            else if (a.Kind == "text" && File.Exists(path))
            {
                string content = File.ReadAllText(path);
                if (content.Length > 60000) content = content[..60000] + "\n… " + Lang.T("common.truncated");
                text.Append("\n\n" + Lang.T("attach.file", a.Name) + $"\n```{Path.GetExtension(a.Name).TrimStart('.')}\n{content}\n```");
            }
            else text.Append("\n\n" + Lang.T("attach.unreadable", a.Name));
        }
        if (images.Count == 0 && videos.Count == 0) return new JsonObject { ["role"] = "user", ["content"] = text.ToString() };
        var parts = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text.ToString() });
        foreach (string b in images) parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = b } });
        foreach (string v in videos) parts.Add(VideoPart(v));
        return new JsonObject { ["role"] = "user", ["content"] = parts };
    }

    /// <summary>Gespeicherte Einzelbilder einer Animation; leer, wenn eines fehlt (z. B. Anhänge gelöscht).</summary>
    private static List<byte[]> FrameData(Attachment a)
    {
        var list = new List<byte[]>();
        foreach (AttachmentFrame f in a.Frames ?? new())
        {
            string p = Path.Combine(Settings.DataFolder, f.RelativePath);
            if (!File.Exists(p)) return new();
            list.Add(File.ReadAllBytes(p));
        }
        return list;
    }

    /// <summary>Höchstens so viele Seiten/Bilder aus angehängten Dokumenten je Nachricht (Rest mit files_view).</summary>
    private const int MaxAttachmentImages = 30;
    private const int MaxAttachmentChars = 60_000;

    /// <summary>
    /// Angehängtes Dokument wie bei Claude: Text (spaltentreu, Tabellen als Markdown) und, bei Modellen mit Bildverständnis,
    /// die Seiten bzw. eingebetteten Bilder als Bild – damit Tabellen, Grafiken und Scans wirklich verstanden werden.
    /// </summary>
    private static void AppendDocument(StringBuilder text, List<string> images, Attachment a, string path, ModelInfo model)
    {
        string where = $"{AttachmentsName}/{Path.GetFileName(path)}";
        DocContent doc;
        try { doc = Documents.Read(path); }
        catch (Exception ex) { text.Append("\n\n" + Lang.T("attach.readError", a.Name, ex.Message)); return; }
        string content = doc.Text;
        if (content.Length > MaxAttachmentChars)
        {
            int lines = content[..MaxAttachmentChars].Count(c => c == '\n') + 1;
            content = content[..MaxAttachmentChars] + "\n… " + Lang.T("attach.truncated", where, lines + 1);
        }
        text.Append("\n\n" + Lang.T("attach.document", a.Name, doc.Summary, where) + "\n" + content);
        if (doc.Images.Count == 0) return;
        if (!model.Vision)
        {
            if (doc.PagesWithoutText.Count > 0 || doc.Kind != "PDF")
                text.Append("\n" + Lang.T("attach.noVision", doc.Images.Count));
            return;
        }
        int free = MaxAttachmentImages - images.Count;
        var shown = new List<string>();
        for (int i = 0; i < doc.Images.Count && shown.Count < free; i++)
        {
            byte[]? data = null;
            try { data = Documents.Image(path, i); } catch (Exception ex) { AppLog.Error(ex); }
            if (data == null || !Documents.IsReadableImage(data)) continue;
            images.Add($"data:{Documents.Mime(data)};base64,{Convert.ToBase64String(data)}");
            shown.Add(doc.Images[i].Split(" · ")[0]);
        }
        if (shown.Count > 0)
            text.Append("\n" + Lang.T("attach.asImages", a.Name, string.Join(", ", shown)));
        if (shown.Count < doc.Images.Count)
            text.Append("\n" + Lang.T("attach.moreImages", doc.Images.Count - shown.Count, FileTools.ViewTool, where));
    }

    /// <summary>Bilder aus files_view als Nachricht für das Modell (nur Modelle mit Bildverständnis); null = nichts zu zeigen.</summary>
    private static JsonObject? ViewMessage(List<ViewImage> views, ModelInfo model)
    {
        if (views.Count == 0 || !model.Vision) return null;
        var parts = new JsonArray();
        var labels = new List<string>();
        var videos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ViewImage v in views)
        {
            // Modelle mit Video: einmal das Video statt der Einzelbilder (Form wie bei den Anhängen)
            if (model.Video && v.Video != null && File.Exists(v.Video))
            {
                if (!videos.Add(v.Video)) continue;
                string mime = v.Video.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4";
                parts.Add(VideoPart($"data:{mime};base64,{Convert.ToBase64String(File.ReadAllBytes(v.Video))}"));
                labels.Add(Lang.T("files.view.videoLabel", v.Label.Split(", ")[0]));
                continue;
            }
            byte[]? data = null;
            try { if (File.Exists(v.Path)) data = Documents.Image(v.Path, v.Index); } catch (Exception ex) { AppLog.Error(ex); }
            if (data == null || !Documents.IsReadableImage(data)) { labels.Add(v.Label + " " + Lang.T("common.unavailable")); continue; }
            parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{Documents.Mime(data)};base64,{Convert.ToBase64String(data)}" } });
            labels.Add(v.Label);
        }
        parts.Insert(0, new JsonObject { ["type"] = "text", ["text"] = Lang.T("view.images", FileTools.ViewTool, string.Join("; ", labels)) });
        return new JsonObject { ["role"] = "user", ["content"] = parts };
    }

    // ------------------------------------------------------------------ Für die Oberfläche

    /// <summary>Nachricht für die Oberfläche; index = Position im Verlauf (zum Löschen einzelner Nachrichten).</summary>
    public static JsonObject ToJson(Message n, int index)
    {
        var o = new JsonObject
        {
            ["index"] = index,
            ["role"] = n.Role, ["text"] = n.Text, ["thinking"] = n.Thinking, ["thinkingSeconds"] = n.ThinkingSeconds,
            ["error"] = n.Error, ["toolCallId"] = n.ToolCallId, ["tool"] = n.ToolName, ["limit"] = n.Limit,
            ["compacted"] = n.Compacted is [int before, int after] ? new JsonArray(before, after) : null,
            ["attachments"] = new JsonArray(n.Attachments.Select(a => (JsonNode)new JsonObject
            {
                ["name"] = a.Name, ["kind"] = a.Kind, ["url"] = a.RelativePath != null && !a.Deleted ? Url(a.RelativePath) : null,
                ["deleted"] = a.Deleted,
            }).ToArray()),
            ["toolCalls"] = new JsonArray(n.ToolCalls.Select(a => (JsonNode)new JsonObject
            {
                ["id"] = a.Id, ["name"] = a.Name, ["arguments"] = a.Arguments,
            }).ToArray()),
            ["images"] = new JsonArray(n.Images.Select(b => (JsonNode)new JsonObject
            {
                ["url"] = Url(b.RelativePath), ["original"] = b.Original,
            }).ToArray()),
            ["files"] = new JsonArray(n.Files.Select(f => (JsonNode)new JsonObject
            {
                ["path"] = f.Path, ["name"] = f.Name, ["size"] = f.Size,
            }).ToArray()),
        };
        if (n.Stats is Stats s)
            o["stats"] = new JsonObject
            {
                ["tokPerSec"] = s.TokPerSec, ["promptTokPerSec"] = s.PromptTokPerSec, ["tokensOut"] = s.TokensOut, ["tokensIn"] = s.TokensIn,
                ["seconds"] = s.Seconds, ["model"] = s.Model,
            };
        return o;
    }

    public static JsonObject Notice(string text) => new() { ["type"] = "notice", ["text"] = text };

    /// <summary>Fortschritt eines Bildauftrags für die Oberfläche (Balken wie im Manager).</summary>
    public static JsonObject ProgressJson(string type, string? id, McpProgress f) => new()
    {
        ["type"] = type, ["id"] = id, ["text"] = f.Text, ["comfy"] = f.Comfy, ["step"] = f.Step, ["max"] = f.Max,
        ["pass"] = f.Pass, ["queued"] = f.Queued, ["seconds"] = f.Seconds,
        ["part"] = f.Part, ["parts"] = f.Parts, ["done"] = f.Done, ["tile"] = f.Tile, ["tiles"] = f.Tiles,
    };
}
