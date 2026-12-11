using System.Text;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

/// <summary>Eingehender Anhang aus der Oberfläche (Datei-Auswahl, Ziehen, Strg+V).</summary>
internal sealed record NewAttachment(string Name, string Mime, byte[] Data);

/// <summary>Was für eine Antwort gilt: Projekt, eingeschaltete Werkzeuge, Ordner (samt Zentrale und Projekt), Skills, Helfer.</summary>
internal sealed class RunOptions
{
    public Project? Project { get; init; }
    public bool Web { get; init; }
    public bool Images { get; init; }
    public required FileTools Files { get; init; }
    public List<Skill> Skills { get; init; } = new();
    /// <summary>Modell des Sub-Agenten „Helfer“; null = Helfer aus.</summary>
    public ModelInfo? Helper { get; init; }
    /// <summary>
    /// Rückfrage mit Auswahl an den Nutzer (Werkzeug ask_user): bekommt die bereinigten Fragen, liefert je Frage
    /// {selected: [Labels], other: Text} oder null, wenn der Nutzer übersprungen hat. null = Werkzeug nicht verfügbar.
    /// </summary>
    public Func<JsonArray, CancellationToken, Task<JsonArray?>>? Ask { get; init; }
}

/// <summary>
/// Eine Runde im Chat: Nachricht speichern, Modell streamen lassen, Werkzeugaufrufe (Web, Bild-MCP) ausführen und
/// ihre Ergebnisse zurückgeben, bis das Modell ohne Aufruf antwortet. Meldungen an die Oberfläche über post().
/// </summary>
internal sealed class ChatRunner
{
    private const int MaxRounds = 10;
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".json", ".xml", ".yaml", ".yml", ".ini", ".log", ".cs", ".py", ".js", ".ts", ".html", ".css",
        ".ps1", ".bat", ".cmd", ".sh", ".c", ".cpp", ".h", ".java", ".go", ".rs", ".sql", ".toml", ".csproj", ".sln", ".tsx", ".jsx",
    };

    private readonly LlmClient llm;
    private readonly McpClient mcp;
    private readonly Settings settings;
    private readonly Action<JsonObject> post;

    public ChatRunner(LlmClient llm, McpClient mcp, Settings settings, Action<JsonObject> post)
    {
        this.llm = llm;
        this.mcp = mcp;
        this.settings = settings;
        this.post = post;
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
            if (a.Mime.StartsWith("image/"))
            {
                attachment.Kind = "image";
                if (mcp.Connected)   // damit die Bild-Werkzeuge das Bild bearbeiten können (auch vom Notebook)
                {
                    try { attachment.Upload = await mcp.UploadAsync(a.Data, a.Name, ct); }
                    catch (Exception ex) { AppLog.Error(ex); post(Notice("Bild nicht zum PC hochgeladen: " + ex.Message)); }
                }
            }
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
        JsonArray tools = Tools(o, sub: false);
        int dropped = 0;
        for (int round = 0; round < MaxRounds + jobs.Count; round++)   // jeder Bericht eines Sub-Agenten darf eine Runde mehr kosten
        {
            // inzwischen fertige Sub-Agenten: Bericht vor der nächsten Anfrage in den Verlauf
            await DeliverReportsAsync(chat, wait: false, ct);
            JsonArray messages = ApiMessages(chat, model, o);
            int left = FitToContext(messages, model, tools);
            if (left > dropped)
            {
                dropped = left;
                post(Notice($"Älterer Verlauf weggelassen: {left} Nachricht(en) passen nicht mehr in den Kontext von „{model.Name}“ " +
                            $"({Providers.ShortContext(model.Context ?? 0)} Token). Für lange Gespräche einen neuen Chat beginnen."));
            }
            var request = new JsonObject
            {
                ["model"] = model.Id,
                ["messages"] = messages,
            };
            if (tools.Count > 0) request["tools"] = tools.DeepClone();

            var answer = new Message { Role = "assistant" };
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
                    }, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (LlmException ex) when (ex.Message.Contains("image", StringComparison.OrdinalIgnoreCase) && ex.Status is 400 or 500)
            {
                throw new Exception("Das Modell kann keine Bilder verarbeiten: " + ex.Message);
            }
            answer.Text = result.Text.ToString();
            answer.Thinking = result.Thinking.Length > 0 ? result.Thinking.ToString() : null;
            if (answer.Thinking != null && answer.ThinkingSeconds == null) answer.ThinkingSeconds = (DateTime.Now - thinkStart).TotalSeconds;
            answer.ToolCalls = result.ToolCalls;
            answer.Stats = result.Stats;
            result.Stats.Model = model.Name;
            chat.Messages.Add(answer);
            post(new JsonObject { ["type"] = "responseEnd", ["message"] = ToJson(answer, chat.Messages.Count - 1) });
            History.Save(chat);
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
                Message toolResult = await RunToolAsync(Path.Combine("chats", chat.Id, "images"), a, o, sub: false, ct);
                chat.Messages.Add(toolResult);
                post(new JsonObject { ["type"] = "toolEnd", ["message"] = ToJson(toolResult, chat.Messages.Count - 1) });
                History.Save(chat);
            }
        }
        post(Notice($"Nach {MaxRounds} Werkzeug-Runden angehalten."));
    }

    /// <param name="sub">Für den Helfer: ohne weitere Sub-Agenten.</param>
    private JsonArray Tools(RunOptions o, bool sub)
    {
        var list = new JsonArray();
        if (o.Web) foreach (JsonNode? w in WebTools.Definitions()) list.Add(w!.DeepClone());
        foreach (JsonNode? f in o.Files.Definitions()) list.Add(f!.DeepClone());
        if (o.Skills.Count > 0) foreach (JsonNode? k in Skills.Definitions(o.Skills)) list.Add(k!.DeepClone());
        if (!sub && o.Helper != null) { list.Add(DelegateDefinition()); list.Add(WaitDefinition()); }
        if (!sub && o.Ask != null) list.Add(AskDefinition());
        if (o.Images && mcp.Connected)
            foreach (McpTool w in mcp.Tools)
                list.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = w.Name, ["description"] = w.Description, ["parameters"] = w.Schema.DeepClone() },
                });
        return list;
    }

    private async Task<Message> RunToolAsync(string imageFolder, ToolCall a, RunOptions o, bool sub, CancellationToken ct)
    {
        var n = new Message { Role = "tool", ToolCallId = a.Id, ToolName = a.Name };
        JsonObject args;
        try { args = JsonNode.Parse(string.IsNullOrWhiteSpace(a.Arguments) ? "{}" : a.Arguments) as JsonObject ?? new JsonObject(); }
        catch { n.Text = "Fehler: Die Argumente sind kein gültiges JSON: " + a.Arguments; n.Error = true; return n; }
        try
        {
            if (WebTools.Handles(a.Name) && o.Web)
                n.Text = await WebTools.RunAsync(a.Name, args, ct);
            else if (FileTools.Handles(a.Name) && o.Files.Active)
            {
                n.Text = await o.Files.RunAsync(a.Name, args, ct);
                n.Error = n.Text.StartsWith("Fehler:", StringComparison.Ordinal);
            }
            else if (Skills.Handles(a.Name) && o.Skills.Count > 0)
            {
                n.Text = Skills.Run(a.Name, args, o.Skills);
                n.Error = n.Text.StartsWith("Fehler:", StringComparison.Ordinal);
            }
            else if (a.Name == DelegateTool && !sub && o.Helper is ModelInfo helperModel)
            {
                if (jobs.Count(j => !j.Delivered) >= MaxJobs)
                {
                    n.Text = $"Es arbeiten schon {MaxJobs} Helfer. Rufe {WaitTool} auf und warte auf einen Bericht, bevor du weitere Aufträge vergibst.";
                    n.Error = true;
                }
                else n.Text = StartJob(helperModel, args["task"]?.ToString() ?? "", a.Id, imageFolder, o);
            }
            else if (a.Name == AskTool && !sub && o.Ask != null)
            {
                n.Text = await AskUserAsync(args, o.Ask, ct);
                n.Error = n.Text.StartsWith("Fehler:", StringComparison.Ordinal);
            }
            else if (a.Name == WaitTool && !sub)
            {
                var (text, images) = await WaitForReportsAsync(ct);
                n.Text = text;
                n.Images = images;
            }
            else if (mcp.Tools.Any(w => w.Name == a.Name))
            {
                McpResult e = await mcp.CallAsync(a.Name, args, f => post(ProgressJson("toolProgress", a.Id, f)), ct);
                n.Error = e.Error;
                n.Text = e.Text;
                n.Images = SaveImages(imageFolder, e);
            }
            else { n.Text = $"Unbekanntes Werkzeug „{a.Name}“."; n.Error = true; }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLog.Error(ex); n.Text = "Fehler: " + ex.Message; n.Error = true; }
        return n;
    }

    /// <summary>Vorschaubilder aus einem MCP-Ergebnis speichern (Original-Adressen für "Speichern unter" merken).</summary>
    public static List<ChatImage> SaveImages(string relativeFolder, McpResult e)
    {
        var list = new List<ChatImage>();
        if (e.Images.Count == 0) return list;
        Directory.CreateDirectory(Path.Combine(Settings.DataFolder, relativeFolder));
        // Downloads in derselben Reihenfolge wie die Bilder, ohne Zusatzformate (webp/ico/emoji) bevorzugt
        var originals = e.Downloads.Where(u => u.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || u.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
                                               || u.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)).ToList();
        // Sticker nur als WebP/WEBM: dann ist diese Datei das Original
        if (originals.Count == 0)
            originals = e.Downloads.Where(u => u.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) || u.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)).ToList();
        for (int i = 0; i < e.Images.Count; i++)
        {
            string extension = e.Images[i].Mime switch { "image/gif" => ".gif", "image/jpeg" => ".jpg", "image/webp" => ".webp", _ => ".png" };
            string rel = Path.Combine(relativeFolder, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "_" + i + extension);
            File.WriteAllBytes(Path.Combine(Settings.DataFolder, rel), e.Images[i].Data);
            list.Add(new ChatImage { RelativePath = rel, Original = i < originals.Count ? originals[i] : null });
        }
        return list;
    }

    // ------------------------------------------------------------------ Systemanweisung

    // Aufbau (Stand Dezember 2026): keine Rolle („Du bist …“), sondern Ziel, Vorgehen und Antwortform; Regeln mit kurzem
    // Grund. Knapp halten – die Anweisung geht bei jeder Anfrage mit. Alles Persönliche steht in der AGENTS.md der Zentrale
    // bzw. des Projekts (Central.Prompt), Werkzeug-Hinweise und Datum hängt SystemPrompt an.
    private const string MainPrompt = """
        # Ziel
        Hilf dem Nutzer bei allem, worum er bittet: Fragen beantworten, Texte und Code schreiben, mit seinen Dateien arbeiten, Bilder erstellen. Der Chat läuft lokal auf seinem PC. Wer der Nutzer ist und welche Regeln gelten, steht in der AGENTS.md (unten) – sie geht diesen Grundregeln vor.

        # Vorgehen
        - Antworte auf das, was gefragt ist. Hintergrund nur, wenn er beim Verstehen hilft.
        - Fakten, die sich ändern (Versionen, Preise, Nachrichten), prüfst du mit den Web-Werkzeugen, sofern eingeschaltet: Dein Wissen hat einen Stichtag.
        - Lies Dateien, bevor du sie änderst, und ändere nur, was die Aufgabe braucht.
        - Hängt das Ergebnis von einer unklaren Frage ab, frag kurz nach. Sonst nimm die naheliegende Deutung und nenne sie.
        - Sag offen, wenn du etwas nicht weißt oder etwas nicht geklappt hat.

        # Antwort
        - In der Sprache des Nutzers.
        - Kurzes als Fließtext, Längeres mit Markdown gegliedert. Code in Codeblöcken mit Sprache, Diagramme als ```mermaid-Block.
        """;

    private const string HelperPrompt = """
        # Ziel
        Erledige den Auftrag des Hauptagenten selbstständig und liefere einen kurzen, vollständigen Bericht. Du kannst nur lesen (Web, Dateien, Skills) und nichts ändern; Rückfragen sind nicht möglich.

        # Vorgehen
        - Recherche: mehrere Suchanfragen (auch auf Englisch), die wichtigsten Treffer öffnen, Quellen vergleichen; Datum und Herkunft beachten.
        - Ordner und Dateien: gezielt suchen (files_search), nur das Nötige lesen.
        - Trenne Gesichertes von Vermutungen und sag, was sich nicht klären ließ.

        # Antwort
        - Erst das Ergebnis in wenigen Sätzen, dann die Belege: Links bzw. Dateipfade mit Zeilen.
        - Nur was der Auftrag braucht – der Hauptagent hat wenig Platz für deinen Bericht.
        """;

    /// <summary>
    /// Hauptagent: Grundanweisung, Zentrale und Projekt (AGENTS.md), Hinweise zu den eingeschalteten Werkzeugen.
    /// Der Helfer bekommt nur seine eigene Anweisung und die Werkzeug-Hinweise.
    /// </summary>
    private string SystemPrompt(RunOptions o, bool sub)
    {
        var text = new StringBuilder((sub ? HelperPrompt : MainPrompt).Trim());
        if (!sub) text.Append(Central.Prompt(settings, o.Project, o.Skills.Any(s => s.Id == BuiltInSkills.AgentsSetupId)));
        var hints = new List<string>();
        if (o.Web)
            hints.Add("Für aktuelle Fakten, Nachrichten oder wenn du unsicher bist: web_search nutzen und danach wichtige Treffer mit " +
                      "web_read öffnen; nenne die Quellen als Links.");
        if (o.Images)
            hints.Add(mcp.Connected
                ? "Bilder erzeugst oder bearbeitest du mit den image_-Werkzeugen, animierte Sticker mit animation_sticker – sie erscheinen automatisch im Chat, beschreibe sie danach " +
                  "nur kurz (Rezept, Modell, Seed). Angehängte Bilder haben einen Wert upload:…, den du bei Bild-Werkzeugen als Parameter image angibst."
                : "Der Bild-MCP ist gerade nicht erreichbar – keine Bilder möglich.");
        if (o.Files.Active) hints.Add(o.Files.Prompt());
        if (o.Skills.Count > 0) hints.Add(Skills.Prompt(o.Skills));
        if (!sub)
            hints.Add($"Neue Skills legst du als Ordner mit SKILL.md (Kopf mit name und description) in {Central.CentralName}/.agents/skills an" +
                      (o.Project != null ? $", nur für dieses Projekt nützliche in {Central.ProjectName}/.agents/skills." : "."));
        if (!sub && o.Ask != null)
            hints.Add("Brauchst du vom Nutzer eine Entscheidung oder Angaben mit naheliegenden Antwortmöglichkeiten, frag mit " + AskTool +
                      " (Antworten zum Anklicken, dazu immer ein Feld für eine eigene Antwort) statt die Möglichkeiten im Text aufzuzählen. " +
                      "Danach wartet der Chat auf seine Antwort.");
        if (!sub && o.Helper != null)
            hints.Add("Mit " + DelegateTool + " gibst du Aufgaben an einen Helfer ab, bei denen viel gelesen wird und ein kurzes Ergebnis reicht: " +
                      "im Web recherchieren, Ordner oder die Zentrale durchsuchen, lange Dokumente auswerten. So bleibt dein Kontext frei. " +
                      "Der Helfer kann nur lesen und arbeitet im Hintergrund, während du weiterarbeitest; sein Bericht kommt von selbst (Werkzeug " +
                      WaitTool + "), brauchst du ihn sofort, rufe " + WaitTool + " auf. Änderungen machst du selbst. Beschreibe die Aufgabe " +
                      "vollständig mit allem Hintergrund – der Helfer kennt den Chat nicht.");
        if (hints.Count > 0) text.Append("\n\n# Werkzeuge\n" + string.Join("\n", hints));
        text.Append($"\n\nHeute ist {DateTime.Now:dddd, dd.MM.yyyy, HH:mm} Uhr.");
        return text.ToString();
    }

    // ------------------------------------------------------------------ Rückfrage mit Auswahl (wie bei Claude/Copilot)

    private const string AskTool = "ask_user";
    private const int MaxQuestions = 4;
    private const int MaxOptions = 6;

    private static JsonObject AskDefinition() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = AskTool,
            ["description"] = "Stellt dem Nutzer 1–4 Fragen mit Antworten zum Anklicken und wartet auf seine Antwort. Je Frage 2–6 kurze " +
                              "Antworten (1–5 Wörter) mit Beschreibung; höchstens eine je Frage als recommended markieren. Keine Antwort " +
                              "„Andere“ – ein Feld für eine eigene Antwort gibt es immer. Mehrfachauswahl mit multi_select.",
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
                                ["question"] = new JsonObject { ["type"] = "string", ["description"] = "Die vollständige Frage" },
                                ["header"] = new JsonObject { ["type"] = "string", ["description"] = "Stichwort, höchstens 2 Wörter" },
                                ["multi_select"] = new JsonObject { ["type"] = "boolean", ["description"] = "Mehrere Antworten erlaubt" },
                                ["options"] = new JsonObject
                                {
                                    ["type"] = "array", ["minItems"] = 2, ["maxItems"] = MaxOptions,
                                    ["items"] = new JsonObject
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new JsonObject
                                        {
                                            ["label"] = new JsonObject { ["type"] = "string", ["description"] = "Antwort, 1–5 Wörter" },
                                            ["description"] = new JsonObject { ["type"] = "string", ["description"] = "Was diese Antwort bedeutet" },
                                            ["recommended"] = new JsonObject { ["type"] = "boolean", ["description"] = "Deine Empfehlung" },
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
        JsonNode? raw = args["questions"];
        if (raw is JsonValue v && v.TryGetValue(out string? json))   // manche Modelle schicken das Array als Zeichenkette
            try { raw = JsonNode.Parse(json); } catch { raw = null; }
        if (raw is JsonObject single) raw = new JsonArray(single.DeepClone());
        if (raw is not JsonArray list || list.Count == 0) return "Fehler: questions fehlt (Array mit 1–4 Fragen).";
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
        if (questions.Count == 0) return "Fehler: keine Frage mit Text.";
        JsonArray? answers = await ask(questions, ct);
        if (answers == null)
            return "Der Nutzer hat die Rückfrage übersprungen. Frag nicht noch einmal dasselbe; arbeite mit der naheliegenden Annahme weiter und nenne sie.";
        var result = new StringBuilder("Antworten des Nutzers:");
        for (int i = 0; i < questions.Count; i++)
        {
            JsonNode? a = i < answers.Count ? answers[i] : null;
            var picked = (a?["selected"] as JsonArray ?? new JsonArray()).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
            string other = (a?["other"]?.ToString() ?? "").Trim();
            result.Append($"\n{i + 1}. {questions[i]!["question"]}");
            if (picked.Count > 0) result.Append("\n   → " + string.Join(", ", picked));
            if (other.Length > 0) result.Append("\n   → Eigene Antwort: " + other);
            if (picked.Count == 0 && other.Length == 0) result.Append("\n   → (keine Antwort)");
        }
        return result.ToString();
    }

    // ------------------------------------------------------------------ Sub-Agenten

    private const string DelegateTool = "delegate_task";
    private const string WaitTool = "wait_for_agents";
    private const int MaxSubRounds = 10;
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

    private const string HelperName = "🧭 Helfer";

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
            ["type"] = "toolProgress", ["id"] = callId, ["text"] = $"{HelperName}: fertig – Bericht folgt",
        }), TaskScheduler.Default);
        return $"Auftrag #{job.Number} an den Helfer ({model.Name}) gestartet – er arbeitet im Hintergrund. " +
               $"Sein Bericht kommt automatisch, sobald er fertig ist; arbeite inzwischen an anderem weiter. " +
               $"Brauchst du das Ergebnis jetzt, rufe {WaitTool} auf.";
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
            else if (j.Work.IsCanceled) report = "(abgebrochen)";
            else { AppLog.Error(j.Work.Exception!); report = "Fehler: " + ChatController.ErrorText(j.Work.Exception!.GetBaseException()); }
            if (text.Length > 0) text.Append("\n\n");
            text.Append($"## Bericht des Helfers zu Auftrag #{j.Number}\n{report}");
        }
        int open = Pending.Count();
        if (open > 0) text.Append($"\n\n({open} weitere(r) Auftrag/Aufträge laufen noch; die Berichte kommen automatisch.)");
        return (text.ToString(), images);
    }

    /// <summary>wait_for_agents: bis mindestens ein Bericht fertig ist, dann alle fertigen liefern.</summary>
    private async Task<(string Text, List<ChatImage> Images)> WaitForReportsAsync(CancellationToken ct)
    {
        List<Job> open = Pending.ToList();
        if (open.Count == 0) return ("Es arbeitet gerade kein Helfer, und alle Berichte sind schon abgeholt.", new());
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
            ["description"] = "Wartet, bis ein mit delegate_task beauftragter Helfer fertig ist, und liefert alle fertigen Berichte. " +
                              "Nur aufrufen, wenn du ein Ergebnis jetzt brauchst – sonst kommen Berichte von selbst.",
            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        },
    };

    private static JsonObject DelegateDefinition() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = DelegateTool,
            ["description"] = "Gibt eine Teilaufgabe an den Helfer ab (nur lesen: Web, Dateien, Skills) – z. B. recherchieren, Ordner " +
                              "durchsuchen, ein langes Dokument auswerten. Er arbeitet im Hintergrund; sein Bericht kommt später " +
                              "von selbst (oder sofort mit " + WaitTool + ").",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["task"] = new JsonObject { ["type"] = "string", ["description"] = "Vollständige Aufgabe mit allem nötigen Hintergrund" },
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
        if (task.Trim().Length == 0) return ("Fehler: keine Aufgabe.", new());
        var o = new RunOptions { Project = parent.Project, Web = parent.Web, Images = false, Files = parent.Files.ReadOnly(), Skills = parent.Skills };
        JsonArray tools = Tools(o, sub: true);
        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = SystemPrompt(o, sub: true) },
            new JsonObject { ["role"] = "user", ["content"] = task },
        };
        var images = new List<ChatImage>();
        void Progress(string text) => post(new JsonObject { ["type"] = "toolProgress", ["id"] = callId, ["text"] = $"{HelperName} ({model.Name}): {text}" });
        for (int round = 0; round < MaxSubRounds; round++)
        {
            Progress(round == 0 ? "arbeitet …" : "denkt weiter …");
            var send = (JsonArray)messages.DeepClone();
            FitToContext(send, model, tools);
            var request = new JsonObject { ["model"] = model.Id, ["messages"] = send };
            if (tools.Count > 0) request["tools"] = tools.DeepClone();
            ResponseResult result;
            try { result = await llm.StreamAsync(request, _ => { }, _ => { }, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLog.Error(ex); return ($"Fehler beim Helfer: {ChatController.ErrorText(ex)}", images); }
            var answer = new JsonObject { ["role"] = "assistant", ["content"] = result.Text.ToString() };
            if (result.ToolCalls.Count == 0) return (result.Text.ToString().Trim() is { Length: > 0 } t ? t : "(keine Antwort)", images);
            answer["tool_calls"] = new JsonArray(result.ToolCalls.Select(a => (JsonNode)new JsonObject
            {
                ["id"] = a.Id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = a.Name, ["arguments"] = a.Arguments },
            }).ToArray());
            messages.Add(answer);
            foreach (ToolCall a in result.ToolCalls)
            {
                Progress(ToolLabel(a.Name) + " …");
                Message r = await RunToolAsync(imageFolder, a, o, sub: true, ct);
                images.AddRange(r.Images);
                string content = r.Text.Length > 20000 ? r.Text[..20000] + "\n… (gekürzt)" : r.Text;
                messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = a.Id, ["content"] = content });
            }
        }
        return ($"Der Helfer hat nach {MaxSubRounds} Runden ohne Ergebnis angehalten.", images);
    }

    private static string ToolLabel(string name) => name switch
    {
        "web_search" => "sucht im Web",
        "web_read" => "liest eine Seite",
        "run_command" => "führt einen Befehl aus",
        _ when name.StartsWith("files_", StringComparison.Ordinal) => "arbeitet mit Dateien",
        _ when name.StartsWith("skill_", StringComparison.Ordinal) => "liest einen Skill",
        _ when name.StartsWith("image", StringComparison.Ordinal) => "erzeugt ein Bild",
        _ => name,
    };

    // ------------------------------------------------------------------ Verlauf → API

    private JsonArray ApiMessages(Conversation chat, ModelInfo model, RunOptions o)
    {
        var list = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = SystemPrompt(o, sub: false) } };
        // Werkzeugaufrufe ohne Antwort (z. B. nach Abbruch) würden die API verwirren: nur vollständige Paare senden
        var answered = chat.Messages.Where(n => n.Role == "tool").Select(n => n.ToolCallId).ToHashSet();
        foreach (Message n in chat.Messages)
        {
            if (n.Role == "user") list.Add(UserApiMessage(n, model));
            else if (n.Role == "assistant")
            {
                var calls = n.ToolCalls.Where(a => answered.Contains(a.Id)).ToList();
                if (calls.Count == 0 && n.Text.Length == 0) continue;
                var m = new JsonObject { ["role"] = "assistant", ["content"] = n.Text };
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
                string text = n.Text.Length > 20000 ? n.Text[..20000] + "\n… (gekürzt)" : n.Text;
                if (n.Images.Count > 0) text += $"\n[{n.Images.Count} Bild(er) wurden dem Nutzer im Chat angezeigt.]";
                list.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = n.ToolCallId, ["content"] = text });
            }
        }
        return list;
    }

    /// <summary>Geschätzte Token je angehängtem Bild (je nach Modell etwa 250–1500).</summary>
    private const int ImageTokens = 1000;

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
            tokens += part?["type"]?.GetValue<string>() == "image_url" ? ImageTokens : Estimate(part?["text"]?.ToString().Length ?? 0);
        return tokens + (message["tool_calls"] is JsonNode calls ? Estimate(calls.ToJsonString().Length) : 0);
    }

    /// <summary>PNG, JPEG, GIF oder BMP (das, was llama.cpp/stb_image sicher liest) – erkannt an den ersten Bytes.</summary>
    private static bool IsReadableImageFormat(byte[] d) =>
        d.Length > 8 && (
            (d[0] == 0x89 && d[1] == (byte)'P' && d[2] == (byte)'N' && d[3] == (byte)'G') ||
            (d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) ||
            (d[0] == (byte)'G' && d[1] == (byte)'I' && d[2] == (byte)'F' && d[3] == (byte)'8') ||
            (d[0] == (byte)'B' && d[1] == (byte)'M'));

    private static JsonObject UserApiMessage(Message n, ModelInfo model)
    {
        var text = new StringBuilder(n.Text);
        var images = new List<string>();
        foreach (Attachment a in n.Attachments)
        {
            string path = Path.Combine(Settings.DataFolder, a.RelativePath ?? "");
            if (a.Kind == "image")
            {
                text.Append($"\n\n[Bild angehängt: {a.Name}" + (a.Upload != null ? $" – für Bild-Werkzeuge: bild=\"{a.Upload}\"" : "") + "]");
                if (model.Vision && File.Exists(path))
                {
                    byte[] data = File.ReadAllBytes(path);
                    // Ein einziges unlesbares Bild (z. B. WebP aus einem älteren Verlauf) lässt bei llama.cpp die ganze
                    // Anfrage scheitern ("Failed to load image") – solche Bilder nur als Hinweis mitschicken.
                    if (IsReadableImageFormat(data))
                        images.Add($"data:{a.Mime ?? "image/png"};base64,{Convert.ToBase64String(data)}");
                    else
                        text.Append(" [Format nicht unterstützt – das Modell sieht dieses Bild nicht]");
                }
            }
            else if (a.Kind == "text" && File.Exists(path))
            {
                string content = File.ReadAllText(path);
                if (content.Length > 60000) content = content[..60000] + "\n… (gekürzt)";
                text.Append($"\n\nDatei {a.Name}:\n```{Path.GetExtension(a.Name).TrimStart('.')}\n{content}\n```");
            }
            else text.Append($"\n\n[Datei angehängt: {a.Name} – Inhalt kann nicht gelesen werden]");
        }
        if (images.Count == 0) return new JsonObject { ["role"] = "user", ["content"] = text.ToString() };
        var parts = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text.ToString() });
        foreach (string b in images) parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = b } });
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
            ["error"] = n.Error, ["toolCallId"] = n.ToolCallId, ["tool"] = n.ToolName,
            ["attachments"] = new JsonArray(n.Attachments.Select(a => (JsonNode)new JsonObject
            {
                ["name"] = a.Name, ["kind"] = a.Kind, ["url"] = a.RelativePath != null ? Url(a.RelativePath) : null,
            }).ToArray()),
            ["toolCalls"] = new JsonArray(n.ToolCalls.Select(a => (JsonNode)new JsonObject
            {
                ["id"] = a.Id, ["name"] = a.Name, ["arguments"] = a.Arguments,
            }).ToArray()),
            ["images"] = new JsonArray(n.Images.Select(b => (JsonNode)new JsonObject
            {
                ["url"] = Url(b.RelativePath), ["original"] = b.Original,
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
