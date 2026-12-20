using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

/// <summary>Was das Fenster des jeweiligen Systems für den Chat bereitstellt (Windows: WebView2/WinForms, Linux: Avalonia).</summary>
internal interface IChatHost
{
    /// <summary>Nachricht an die Oberfläche schicken. Darf aus jedem Thread kommen.</summary>
    void Post(JsonObject message);

    /// <summary>„Speichern unter“-Dialog; null = abgebrochen.</summary>
    /// <summary>„Speichern unter“-Dialog; folder: Startordner (sonst Dokumente bzw. Bilder).</summary>
    Task<string?> AskSaveFileAsync(string title, string fileName, string extension, string? folder = null);

    /// <summary>„Datei öffnen“-Dialog (eine Datei, alle Typen); startFolder = Startordner, falls vorhanden; null = abgebrochen.</summary>
    Task<string?> PickFileAsync(string title, string? startFolder);

    Task CopyTextAsync(string text);

    Task CopyImageAsync(string path);

    /// <summary>Text aus der Zwischenablage (eigenes Kontextmenü → Einfügen); null = keiner.</summary>
    Task<string?> ReadTextAsync();
    /// <summary>Bild aus der Zwischenablage als PNG; null, wenn keins da ist.</summary>
    Task<byte[]?> ReadImageAsync();

    /// <summary>
    /// Bild (PNG) eines Ausschnitts der Oberfläche; Rechteck in CSS-Pixeln, viewWidth = Breite der Oberfläche in CSS-Pixeln
    /// (daraus der Maßstab). null = geht auf diesem System nicht (Linux: WebKitGTK bietet das nicht).
    /// </summary>
    Task<byte[]?> CapturePngAsync(double x, double y, double width, double height, double viewWidth);

    /// <summary>Die Oberfläche ist jetzt hell bzw. dunkel: Fenster (Titelleiste, Hintergrund) anpassen.</summary>
    void SetDarkMode(bool dark);

    /// <summary>Form „Eckig“ bzw. „Rund“: Fensterecken anpassen (Windows 11; unter Linux entscheidet der Fenstermanager).</summary>
    void SetSquareCorners(bool square);

    /// <summary>Ordner wählen; null = abgebrochen.</summary>
    Task<string?> PickFolderAsync(string title);

    /// <summary>
    /// Mindestbreite der Oberfläche in CSS-Pixeln (Seitenleiste + Chat + ggf. Dateibereich); scale = Gerätepixel je CSS-Pixel
    /// (Bildschirmskalierung und Zoom). Das Fenster wird nicht schmaler und ggf. verbreitert.
    /// </summary>
    void SetMinWidth(double width, double scale);

    /// <summary>
    /// Neues Browserfenster für die KI öffnen (Windows: WebView2, Linux: Chromium), mit Werbeblocker aus dem Ordner
    /// <paramref name="adBlock"/> (null = ohne). Fehler → Ausnahme mit Text für die KI.
    /// </summary>
    Task<IBrowserPage> OpenBrowserAsync(string? adBlock, CancellationToken ct);
}

/// <summary>
/// Der Chat ohne Fenster: verarbeitet die Nachrichten der Oberfläche ({type:…}), spricht mit llama-swap, Bild-MCP und Web
/// und verwaltet Verläufe und Galerie. Aufrufe kommen aus dem UI-Thread (Nachrichten, <see cref="TickAsync"/>).
/// </summary>
internal sealed class ChatController : IDisposable
{
    /// <summary>Adresse der Chat-Bilder in Nachrichten an die Oberfläche (Linux ersetzt sie beim Senden, siehe dort).</summary>
    public const string DataUrlPrefix = "https://data.local/";

    private readonly IChatHost host;
    private readonly Settings settings;
    private readonly LlmClient llm = new();
    private CodeCompletion? codeCompletion;
    private CodeCompletion Completion => codeCompletion ??= new CodeCompletion(llm);
    private readonly McpClient mcp = new();
    private List<ModelInfo> models = new();
    /// <summary>Offene Rückfragen an den Nutzer (Datei-Werkzeuge, Befehle): ID → Antwort.</summary>
    private readonly Dictionary<string, TaskCompletionSource<bool>> confirmations = new();
    /// <summary>Offene Rückfragen mit Auswahl (ask_user): ID → Antworten je Frage, null = übersprungen.</summary>
    private readonly Dictionary<string, TaskCompletionSource<JsonArray?>> questions = new();
    /// <summary>Offene Abfragen der SSH-Passphrase (Id → Antwort, null = abgebrochen).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<string?>> passphrases = new();
    /// <summary>Letzter Abruf der externen Anbieter (alle Modelle samt Erkennung, Fehler).</summary>
    private List<ProviderResult> providerResults = new();
    private bool providersLoaded;
    private Conversation? chat;
    private CancellationTokenSource? running;
    private CancellationTokenSource? imageRunning;
    private bool ready;

    private static string ImagesFolder => Path.Combine(Settings.DataFolder, "images");
    private static string GalleryFile => Path.Combine(ImagesFolder, "gallery.json");

    public ChatController(IChatHost host, Settings settings)
    {
        this.host = host;
        this.settings = settings;
        CommandGuard.Settings = settings;
        GitClient.TrustedRepos = settings.TrustedRepos;
        SshPassphrase.Ask = AskPassphraseAsync;
        browser =new BrowserTools(host.OpenBrowserAsync, () => settings.AdBlockEnabled);
        terminals = new TerminalManager(Post);
        // Gemeinsames Aussehen aller Local-AI-Programme; ändert es ein anderes Programm, zieht der Chat sofort nach
        Appearance.Load(Appearance.ParseTheme(settings.Theme));
        Appearance.Watch();
        Appearance.Changed += OnAppearanceChanged;
        host.SetSquareCorners(Appearance.Shape == AppShape.Square);
        // Sprache gilt für alle Local-AI-Programme; der Chat schaltet sofort um (auch wenn Manager oder Übersetzer sie ändern)
        Lang.Watch();
        Lang.Changed += OnLanguageChanged;
    }

    private void OnLanguageChanged()
    {
        if (ready) Post(LanguageMessage());
    }

    /// <summary>Sprache für die Oberfläche: gültige Sprache, Einstellung, Auswahl und alle Texte (Core/Lang/*.json).</summary>
    private static JsonObject LanguageMessage()
    {
        var choices = new JsonArray();
        foreach (var (value, text) in Lang.Choices) choices.Add(new JsonObject { ["value"] = value, ["text"] = text });
        var texts = new JsonObject();
        foreach (var (k, v) in Lang.Texts()) texts[k] = v;
        return new JsonObject { ["type"] = "lang", ["lang"] = Lang.Current, ["setting"] = Lang.Setting, ["choices"] = choices, ["texts"] = texts };
    }

    private void OnAppearanceChanged()
    {
        host.SetSquareCorners(Appearance.Shape == AppShape.Square);
        if (ready) Post(AppearanceMessage());
    }

    /// <summary>
    /// Design, Form und Akzent für die Oberfläche; die Farben aller Farbsätze (und „Wie Windows“) fertig berechnet für Hell und
    /// Dunkel – so zeigt die Oberfläche beim Auswählen sofort die Vorschau.
    /// </summary>
    private static JsonObject AppearanceMessage()
    {
        static JsonObject Colors(bool dark, string id)
        {
            AccentColors c = Appearance.AccentFor(dark, id);
            Rgb a = c.Accent;
            return new JsonObject
            {
                ["accent"] = a.Hex, ["accentDark"] = c.AccentDark.Hex, ["accentHover"] = c.AccentHover.Hex, ["accentLine"] = c.AccentLine.Hex,
                ["link"] = c.Link.Hex, ["accentSoft"] = $"rgba({a.R},{a.G},{a.B},{c.SoftAlpha.ToString(System.Globalization.CultureInfo.InvariantCulture)})",
            };
        }
        var presets = new JsonArray();
        var accents = new JsonObject();
        foreach (AccentPreset p in Appearance.Presets)
        {
            presets.Add(new JsonObject { ["id"] = p.Id, ["name"] = p.Name });
            accents[p.Id] = new JsonObject { ["dark"] = Colors(true, p.Id), ["light"] = Colors(false, p.Id) };
        }
        if (Appearance.WindowsAccentAvailable)
            accents[Appearance.WindowsAccent] = new JsonObject { ["dark"] = Colors(true, Appearance.WindowsAccent), ["light"] = Colors(false, Appearance.WindowsAccent) };
        return new JsonObject
        {
            ["type"] = "appearance", ["theme"] = Appearance.ThemeText(Appearance.Theme), ["shape"] = Appearance.ShapeText(Appearance.Shape),
            ["accent"] = Appearance.Accent, ["windowsAccent"] = Appearance.WindowsAccentAvailable, ["presets"] = presets, ["accents"] = accents,
        };
    }

    private void Post(JsonObject o) => host.Post(o);

    /// <summary>Laufende Antwort und Bild-Auftrag abbrechen (beim Schließen des Fensters).</summary>
    public void CancelAll()
    {
        running?.Cancel();
        imageRunning?.Cancel();
    }

    public void Dispose()
    {
        Appearance.Changed -= OnAppearanceChanged;
        Lang.Changed -= OnLanguageChanged;
        llm.Dispose();
        mcp.Dispose();
        browser.Dispose();
        terminals.Dispose();
    }

    /// <summary>Terminals unten im Chat (eigene Shells und Reiter „KI“ mit den Befehlen der KI).</summary>
    private readonly TerminalManager terminals;

    /// <summary>
    /// Startordner eines neuen Terminals: im Projekt (angewählt oder Chat im Projekt) der Projektordner, sonst der erste
    /// Ordner des Chats mit Vollzugriff, sonst der Benutzerordner.
    /// </summary>
    private string TerminalFolder(string? projectId)
    {
        try
        {
            if (Projects.Load(projectId ?? chat?.ProjectId) is Project p && p.Path.Length > 0 && Directory.Exists(p.Path)) return p.Path;
            if (ChatGrants(chat?.Folders ?? new(), Projects.Load(chat?.ProjectId), chat).FirstOrDefault(g => g.Write) is GrantedLocation g
                && Directory.Exists(g.Root)) return g.Root;
        }
        catch (Exception ex) { AppLog.Error(ex); }
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>Browser der KI (ein Fenster für alle Chats, Knopf „Browser“).</summary>
    private readonly BrowserTools browser;

    /// <summary>
    /// Eingebettete Oberfläche (ui\…) entpacken, nur wenn sie nicht zu diesem Build passt: Kennung (Version + ModuleVersionId,
    /// ändert sich bei jedem Bauen) in ui\.build. Die Datei wird zuletzt geschrieben – ein abgebrochenes Entpacken wiederholt sich.
    /// Spart bei jedem Start das Löschen und Neuschreiben von rund 1000 Dateien (Notebook: 5,6 s).
    /// </summary>
    public static void ExtractUi(string target)
    {
        Assembly a = typeof(ChatController).Assembly;
        string marker = Path.Combine(target, ".build");
        string build = $"{AppInfo.Title} {a.ManifestModule.ModuleVersionId}";
        try { if (File.Exists(marker) && File.ReadAllText(marker) == build) return; } catch { }
        if (Directory.Exists(target)) Directory.Delete(target, true);
        foreach (string name in a.GetManifestResourceNames().Where(n => n.StartsWith("ui/", StringComparison.Ordinal)))
        {
            // Unterordner stehen im Ressourcennamen je nach Build-System mit / oder \
            string file = Path.Combine(target, name[3..].Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using Stream s = a.GetManifestResourceStream(name)!;
            using FileStream f = File.Create(file);
            s.CopyTo(f);
        }
        File.WriteAllText(marker, build);
    }

    public static void OpenInBrowser(string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    // ------------------------------------------------------------------ Verbindung

    private bool llmOk;
    private bool connecting;
    private DateTime nextMcpAttempt = DateTime.MinValue;


    /// <summary>Letzte Abrufe aus dem Anbieter-Editor je Anbieter-ID (für „Speichern“).</summary>
    private readonly Dictionary<string, ProviderCache> detectedCaches = new();

    /// <param name="reloadProviders">Externe Anbieter neu abrufen (beim Start, nach „Speichern“ und Änderungen an den
    /// Anbietern); das automatische Wiederverbinden mit llama-swap nimmt den letzten Abruf.</param>
    /// <param name="providerMaxAge">Jüngere Abrufe der Anbieter übernehmen statt neu abzurufen (spart Anfragen); null = neu.</param>
    private async Task ConnectAsync(bool reloadProviders = true, TimeSpan? providerMaxAge = null)
    {
        if (connecting) return;
        connecting = true;
        try { await ConnectInnerAsync(reloadProviders || !providersLoaded, providerMaxAge); }
        finally { connecting = false; }
        await TickAsync();
    }

    private async Task ConnectInnerAsync(bool reloadProviders, TimeSpan? providerMaxAge)
    {
        configuredBases = (settings.SwapBase, settings.McpBase, settings.SearchBase);
        llm.Configure(settings.SwapBase, settings.Key);
        mcp.Configure(settings.McpBase, settings.Key);
        WebTools.Configure(settings.SearchBase, settings.Key);
        Task<List<ProviderResult>>? external = reloadProviders ? LoadProvidersAsync(providerMaxAge) : null;
        string? llmError = null;
        List<ModelInfo> local;
        try { local = await llm.GetModelsAsync(); }
        catch (Exception ex) { AppLog.Error(ex); local = new(); llmError = ErrorText(ex); }
        StartupTimes.Mark("Modelle von llama-swap");
        if (external != null)
        {
            providerResults = await external;
            providersLoaded = true;
            PostProviders();
            StartupTimes.Mark("externe Anbieter (" + providerResults.Count + ")");
        }
        // zuerst llama-swap, dann je Anbieter dessen angezeigte Modelle
        models = local.Concat(providerResults.SelectMany(r => r.Models).Where(m => m.Show)
            .Select(m => new ModelInfo(m.QualifiedId, m.DisplayName, m.Vision, null, m.Name, m.Context, m.Provider.Name, m.Video))).ToList();
        llmOk = llmError == null;
        nextMcpAttempt = DateTime.Now.AddSeconds(10);
        bool mcpOk = llmOk && await mcp.ConnectAsync();
        StartupTimes.Mark("Bild-MCP");
        Post(new JsonObject
        {
            ["type"] = "connection",
            ["llm"] = llmError == null, ["llmError"] = llmError, ["mcp"] = mcpOk,
            // ComfyUI fehlt auf dem PC: llama-swap antwortet, listet aber kein comfyui_auto, und der Bild-MCP ist nicht da
            ["comfyMissing"] = llmOk && !llm.ComfyListed && !mcpOk,
            ["server"] = settings.Server, ["keySet"] = settings.Key.Length > 0,
            ["models"] = new JsonArray(models.Select(m => (JsonNode)new JsonObject
            {
                ["id"] = m.Id, ["name"] = m.Name, ["vision"] = m.Vision, ["video"] = m.Video,
                ["label"] = m.Label, ["context"] = m.Context, ["provider"] = m.Provider,
            }).ToArray()),
            ["lastModel"] = settings.LastModel,
            ["tools"] = new JsonArray(mcp.Tools.Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t.Name, ["description"] = t.Description, ["schema"] = t.Schema.DeepClone(),
            }).ToArray()),
        });
    }

    /// <summary>Externe Anbieter neu einlesen und abrufen (entfernte Modelle und eine um „/v1“ ergänzte Adresse werden gespeichert).</summary>
    private static async Task<List<ProviderResult>> LoadProvidersAsync(TimeSpan? maxAge)
    {
        try { return await Providers.LoadAllAsync(ProviderStore.Load(), maxAge); }
        catch { return new(); }
    }

    public static string ErrorText(Exception ex) => ex switch
    {
        HttpRequestException h when h.InnerException is System.Net.Sockets.SocketException => Lang.T("error.unreachable"),
        TaskCanceledException => Lang.T("error.timeout"),
        _ => ex.Message,
    };

    private DateTime nextLlmAttempt = DateTime.MinValue;

    /// <summary>
    /// Alle 3 s vom Fenster aufgerufen: geladene Modelle abfragen – und dabei selbst wieder verbinden: war llama-swap
    /// nicht erreichbar (z. B. Chat vor dem Manager gestartet) und antwortet jetzt, alles neu laden; fehlt nur der
    /// Bild-MCP (startet etwas nach llama-swap), alle 10 s erneut versuchen.
    /// </summary>
    /// <summary>Adressen der letzten Verbindung; ändern sich die Ports im Manager (ports.json), wird neu verbunden.</summary>
    private (string Swap, string Mcp, string Search) configuredBases;

    public async Task TickAsync()
    {
        if (!ready || connecting) return;
        if (configuredBases != (settings.SwapBase, settings.McpBase, settings.SearchBase)) { await ConnectAsync(reloadProviders: false); return; }
        try
        {
            List<RunningModel> l = await llm.GetRunningAsync();
            Post(new JsonObject
            {
                ["type"] = "status", ["ok"] = true,
                ["running"] = new JsonArray(l.Select(m => (JsonNode)new JsonObject { ["id"] = m.Id, ["state"] = m.State, ["name"] = m.Name }).ToArray()),
            });
            if (!llmOk && DateTime.Now >= nextLlmAttempt)
            {
                nextLlmAttempt = DateTime.Now.AddSeconds(10);   // bei Dauerfehler (z. B. falscher Key) nicht im Kreis
                await ConnectAsync(reloadProviders: false);
            }
            else if (llmOk && !mcp.Connected && running == null && DateTime.Now >= nextMcpAttempt)
            {
                nextMcpAttempt = DateTime.Now.AddSeconds(10);
                if (await mcp.IsHealthyAsync()) await ConnectAsync(reloadProviders: false);
            }
        }
        catch
        {
            if (llmOk) { llmOk = false; nextLlmAttempt = DateTime.MinValue; }   // Verbindung verloren → neu verbinden, sobald wieder da
            Post(new JsonObject { ["type"] = "status", ["ok"] = false, ["server"] = settings.Server });
        }
    }

    // ------------------------------------------------------------------ Nachrichten der Oberfläche

    public async Task HandleMessageAsync(string json)
    {
        JsonNode? m;
        try { m = JsonNode.Parse(json); } catch { return; }
        string type = m?["type"]?.GetValue<string>() ?? "";
        try
        {
            switch (type)
            {
                case "clientError":   // Fehler im JavaScript der Oberfläche (window.onerror, unhandledrejection)
                    AppLog.Error("Oberfläche: " + (m!["text"]?.GetValue<string>() ?? "?") +
                                 (m["where"]?.GetValue<string>() is { Length: > 0 } where ? " – " + where : ""));
                    break;
                case "ready":
                    StartupTimes.Mark("Oberfläche laden");
                    if (m!["timing"]?.GetValue<string>() is { Length: > 0 } timing) StartupTimes.Detail(timing);
                    ready = true;
                    terminals.CloseAll();   // Oberfläche neu geladen: ihre Terminals gibt es nicht mehr
                    Post(LanguageMessage());   // zuerst, damit alles Folgende gleich in der richtigen Sprache erscheint
                    Post(new JsonObject
                    {
                        ["type"] = "init",
                        ["settings"] = new JsonObject
                        {
                            ["server"] = settings.Server, ["swapPort"] = settings.SwapPort, ["mcpPort"] = settings.McpPort, ["searchPort"] = settings.SearchPort,
                            ["keySet"] = settings.Key.Length > 0,
                            ["imageTools"] = settings.ImageToolsEnabled, ["webTools"] = settings.WebToolsEnabled, ["browserTools"] = settings.BrowserToolsEnabled,
                            ["helper"] = settings.HelperEnabled, ["adBlock"] = settings.AdBlockEnabled,
                            ["sendThinking"] = settings.SendThinking, ["qwen4EmptyTurn"] = settings.Qwen4EmptyTurn,
                            ["helperModel"] = settings.HelperModel, ["compactKeep"] = settings.CompactKeepPercent, ["ffmpeg"] = AnimationVideo.Available,
                            ["codeCompletionModel"] = settings.CodeCompletionModel, ["codeCompletionTrigger"] = settings.CodeCompletionTrigger,
                        },
                    });
                    // Hinweis auf eine veraltete Browser-Engine (nur Windows, einmal je Start)
                    if (EngineCheck.Warning is string engineWarning)
                        Post(new JsonObject { ["type"] = "engineWarning", ["text"] = engineWarning, ["command"] = EngineCheck.UpdateCommand });
                    Post(AppearanceMessage());
                    PostCentral();
                    PostSkills();
                    PostLocations();
                    PostGitAccounts();
                    PostGuardRules();
                    PostProjects();
                    PostChatList();
                    NewChat();
                    PostGallery();
                    StartupTimes.Mark("Zentrale, Chats, Galerie");
                    await ConnectAsync();
                    StartupTimes.Finish();
                    break;
                case "projectVsCode":
                {
                    // Rechtsklick auf ein Projekt → „In VS Code öffnen“: Workspace im Projektordner, sonst der Ordner
                    Project? p = Projects.Load(m!["id"]?.GetValue<string>());
                    if (p == null || Projects.RootOf(p) is not string root) { Post(ChatRunner.Notice(Lang.T("project.notFound", p?.Path ?? ""))); break; }
                    if (!VsCode.Open(VsCode.Target(root, p.Name))) Post(ChatRunner.Notice(Lang.T("vscode.failed")));
                    break;
                }
                case "guardCheck":
                {
                    // Prüffeld im Reiter „Sicherheit“: mit den Regeln aus dem Formular (noch nicht gespeichert)
                    string text = m!["command"]?.GetValue<string>() ?? "";
                    var probe = new Settings
                    {
                        DisabledCommandRules = (m["disabledCommandRules"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").ToList() ?? settings.DisabledCommandRules,
                        CustomCommandRules = (m["customCommandRules"] as JsonArray)?.OfType<JsonObject>()
                            .Select(x => new CommandRule { Pattern = x["pattern"]?.GetValue<string>() ?? "", Enabled = x["enabled"]?.GetValue<bool>() ?? true }).ToList()
                            ?? settings.CustomCommandRules,
                    };
                    CommandGuard.Hit? hit = CommandGuard.Check(text, probe);
                    Post(new JsonObject
                    {
                        ["type"] = "guardCheck", ["command"] = text, ["blocked"] = hit != null,
                        ["id"] = hit?.Id, ["builtIn"] = hit?.BuiltIn ?? false, ["text"] = hit == null ? null : CommandGuard.Describe(hit),
                    });
                    break;
                }
                case "saveSettings":
                    settings.Server = (m!["server"]?.GetValue<string>() ?? "127.0.0.1").Trim();
                    settings.SwapPort = m["swapPort"]?.GetValue<int>() ?? 9292;
                    settings.McpPort = m["mcpPort"]?.GetValue<int>() ?? 9294;
                    settings.SearchPort = m["searchPort"]?.GetValue<int>() ?? 9296;
                    if (m["key"]?.GetValue<string>() is string k && k.Length > 0) settings.Key = k;
                    if (m["deleteKey"]?.GetValue<bool>() == true) settings.EncryptedKey = null;
                    if (m["sharedSkillsFolder"] is JsonValue sf && sf.TryGetValue(out string? shared)) settings.SharedSkillsFolder = (shared ?? "").Trim();
                    if (m["helperModel"] is JsonValue hm && hm.TryGetValue(out string? helperModel)) settings.HelperModel = helperModel ?? "";
                    if (m["compactKeep"] is JsonValue ck && ck.TryGetValue(out int keep)) settings.CompactKeepPercent = Math.Clamp(keep, 10, 50);
                    if (m["sendThinking"]?.GetValue<bool>() is bool sendThinking) settings.SendThinking = sendThinking;
                    if (m["qwen4EmptyTurn"]?.GetValue<bool>() is bool emptyTurn) settings.Qwen4EmptyTurn = emptyTurn;
                    if (m["adBlock"]?.GetValue<bool>() is bool adBlock && adBlock != settings.AdBlockEnabled)
                    {
                        settings.AdBlockEnabled = adBlock;
                        browser.Close();   // gilt beim nächsten Öffnen des Browserfensters
                    }
                    if (m["disabledCommandRules"] is JsonArray dcr)
                        settings.DisabledCommandRules = dcr.Select(x => x?.GetValue<string>() ?? "").Where(x => CommandGuard.BuiltIn.Any(r => r.Id == x)).Distinct().ToList();
                    if (m["customCommandRules"] is JsonArray ccr)
                        settings.CustomCommandRules = ccr.OfType<JsonObject>()
                            .Select(x => new CommandRule { Pattern = (x["pattern"]?.GetValue<string>() ?? "").Trim(), Enabled = x["enabled"]?.GetValue<bool>() ?? true })
                            .Where(x => x.Pattern.Length > 0).ToList();
                    settings.Save();
                    PostCentral();
                    PostSkills();
                    PostGuardRules();
                    // Design, Form und Akzent gelten für alle Local-AI-Programme
                    Appearance.Save(Appearance.ParseTheme(m["theme"]?.GetValue<string>()), Appearance.ParseShape(m["shape"]?.GetValue<string>()),
                                    m["accent"]?.GetValue<string>() ?? Appearance.Accent);
                    // Sprache gilt ebenfalls für alle Programme; bei Wechsel meldet Lang.Changed die neuen Texte
                    if (m["language"] is JsonValue lv && lv.TryGetValue(out string? language) && language != Lang.Setting && !Lang.Save(language))
                        Post(LanguageMessage());   // nur die Einstellung ist anders (z. B. Automatisch → Deutsch bei deutschem System)
                    await ConnectAsync(providerMaxAge: Providers.RecentAge);
                    break;
                case "connect":
                    await ConnectAsync();
                    break;
                case "providerDetect": await DetectProviderAsync(m!); break;
                case "providerSave": await SaveProviderAsync(m!); break;
                case "providerDelete":
                {
                    ProviderStore store = ProviderStore.Load();
                    store.Providers.RemoveAll(p => p.Id == m!["id"]?.GetValue<string>());
                    store.Save();
                    await ConnectAsync(providerMaxAge: Providers.RecentAge);
                    break;
                }
                case "theme":
                    host.SetDarkMode(m!["dark"]?.GetValue<bool>() ?? true);
                    break;
                case "termShells": Post(terminals.ShellsMessage()); break;
                case "termOpen":
                    terminals.Open(m!["id"]?.GetValue<string>() ?? "", m["shell"]?.GetValue<string>() ?? "", TerminalFolder(m["projectId"]?.GetValue<string>()),
                                   m["cols"]?.GetValue<int>() ?? 80, m["rows"]?.GetValue<int>() ?? 24);
                    break;
                case "termInput": terminals.Input(m!["id"]?.GetValue<string>() ?? "", m["data"]?.GetValue<string>() ?? ""); break;
                case "termResize": terminals.Resize(m!["id"]?.GetValue<string>() ?? "", m["cols"]?.GetValue<int>() ?? 80, m["rows"]?.GetValue<int>() ?? 24); break;
                case "termClose": terminals.Close(m!["id"]?.GetValue<string>() ?? ""); break;
                case "minWidth":
                    host.SetMinWidth(m!["width"]?.GetValue<double>() ?? 0, m["scale"]?.GetValue<double>() ?? 1);
                    break;
                case "toolToggles":
                    settings.ImageToolsEnabled = m!["images"]?.GetValue<bool>() ?? true;
                    settings.WebToolsEnabled = m["web"]?.GetValue<bool>() ?? true;
                    settings.HelperEnabled = m["helper"]?.GetValue<bool>() ?? true;
                    settings.BrowserToolsEnabled = m["browser"]?.GetValue<bool>() ?? false;
                    settings.Save();
                    break;
                case "browserClear": await ClearBrowserAsync(); break;
                case "adBlockSettings":
                    if (await browser.OpenAdBlockSettingsAsync(CancellationToken.None) is string adBlockError)
                        Post(new JsonObject { ["type"] = "toast", ["text"] = adBlockError, ["error"] = true });
                    break;
                case "newChat": NewChat(m!["projectId"]?.GetValue<string>(), m["hub"]?.GetValue<string>()); break;
                case "chatHub": SetChatHub(m!["id"]?.GetValue<string>() ?? chat?.Id, m["hub"]?.GetValue<string>()); break;
                case "askAnswer":
                    if (questions.Remove(m!["id"]?.GetValue<string>() ?? "", out var asked))
                        asked.TrySetResult(m["skipped"]?.GetValue<bool>() == true ? null : (m["answers"] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray());
                    break;
                case "confirmAnswer":
                    if (confirmations.Remove(m!["id"]?.GetValue<string>() ?? "", out var waiting)) waiting.TrySetResult(m["allow"]?.GetValue<bool>() == true);
                    break;
                // Skills
                case "skillSave":
                {
                    string? id = m!["id"]?.GetValue<string>();
                    string scope = Skills.NormalizeScope(m["scope"]?.GetValue<string>());
                    string saved = Skills.Save(settings, scope, id, m["name"]?.GetValue<string>() ?? "", m["description"]?.GetValue<string>() ?? "", m["body"]?.GetValue<string>() ?? "");
                    PostSkills();
                    Post(ChatRunner.Notice(Lang.T("skills.saved", Skills.Find(settings, scope, saved)?.Name ?? saved)));
                    break;
                }
                case "skillDelete":
                {
                    string id = m!["id"]?.GetValue<string>() ?? "";
                    await Skills.DeleteAsync(settings, Skills.NormalizeScope(m["scope"]?.GetValue<string>()), id);
                    settings.DisabledSkills.Remove(id);
                    settings.Save();
                    PostSkills();
                    break;
                }
                case "skillToggle":
                {
                    string id = m!["id"]?.GetValue<string>() ?? "";
                    settings.DisabledSkills.Remove(id);
                    if (m["enabled"]?.GetValue<bool>() == false) settings.DisabledSkills.Add(id);
                    settings.Save();
                    PostSkills();
                    break;
                }
                case "skillImport":
                {
                    string? folder = await host.PickFolderAsync(Lang.T("skills.import.pick"));
                    if (folder == null) break;
                    int count = Skills.Import(settings, Skills.NormalizeScope(m!["scope"]?.GetValue<string>()), folder);
                    PostSkills();
                    Post(ChatRunner.Notice(count == 0 ? Lang.T("skills.import.none")
                                                      : count == 1 ? Lang.T("skills.import.one") : Lang.T("skills.import.many", count)));
                    break;
                }
                case "skillsOpenFolder":
                {
                    string folder = Skills.Folder(settings, Skills.NormalizeScope(m!["scope"]?.GetValue<string>()));
                    try { Directory.CreateDirectory(folder); } catch { }
                    OpenFolder(folder);
                    break;
                }
                // Zentralen
                case "centralOpen":
                    if (Central.Root(settings, Central.Normalize(m!["hub"]?.GetValue<string>())) is string hubRoot)
                    {
                        try { Directory.CreateDirectory(hubRoot); } catch { }
                        OpenFolder(hubRoot);
                    }
                    break;
                case "centralCheck": PostCentral(); break;
                case "areaSave": SaveArea(m!["area"]!); break;
                case "areaDelete": DeleteArea(m!["id"]?.GetValue<string>() ?? ""); break;
                case "folderInfo":
                {
                    // Zustand eines eingegebenen Ordners für die Formulare (Bereich, Projekt): vorhanden, Git-Repo, AGENTS.md
                    string path = (m!["path"]?.GetValue<string>() ?? "").Trim();
                    bool exists = false; string? repo = null; bool entry = false;
                    try
                    {
                        if (path.Length > 0 && Directory.Exists(path))
                        {
                            exists = true;
                            repo = GitClient.TopLevel(path);
                            entry = Central.EntryPath(path) != null;
                        }
                    }
                    catch { }
                    Post(new JsonObject { ["type"] = "folderInfo", ["path"] = path, ["exists"] = exists, ["git"] = repo, ["hasEntry"] = entry });
                    break;
                }
                // Ordner
                case "locationSave": SaveLocation(m!["location"]!); break;
                case "locationDelete":
                    settings.Locations.RemoveAll(l => l.Id == m!["id"]?.GetValue<string>());
                    settings.Save();
                    PostLocations();
                    break;
                case "pickFolder":
                {
                    // purpose: wofür die Oberfläche den Ordner braucht (Freigabe, Zentrale, Projekt)
                    string purpose = m!["purpose"]?.GetValue<string>() ?? "location";
                    string? folder = await host.PickFolderAsync(purpose switch
                    {
                        "areaForm" => Lang.T("pick.area"),
                        "sharedSkills" => Lang.T("pick.sharedSkills"),
                        "project" => Lang.T("pick.project"),
                        _ => Lang.T("pick.location"),
                    });
                    if (folder != null) Post(new JsonObject { ["type"] = "folderPicked", ["path"] = folder, ["purpose"] = purpose });
                    break;
                }
                case "pickFile":
                {
                    // purpose „sshKey“: Start im Ordner .ssh des Benutzers (liegt dort meist der Schlüssel)
                    string purpose = m!["purpose"]?.GetValue<string>() ?? "";
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    string start = Path.Combine(home, ".ssh");
                    string? file = await host.PickFileAsync(Lang.T("pick.sshKey"), purpose == "sshKey" && Directory.Exists(start) ? start : home);
                    if (file != null) Post(new JsonObject { ["type"] = "filePicked", ["path"] = file, ["purpose"] = purpose });
                    break;
                }
                case "localPorts": Post(new JsonObject { ["type"] = "localPorts", ["swap"] = LocalPorts.Swap, ["mcp"] = LocalPorts.Mcp, ["search"] = LocalPorts.Search }); break;
                // Projekte
                case "projectSave": SaveProject(m!["project"]!); break;
                case "projectDelete":
                {
                    string id = m!["id"]!.GetValue<string>();
                    string hub = Projects.Load(id)?.HubOrDefault ?? Central.Anonymous;
                    Projects.Delete(id);
                    // Chats bleiben, ohne Projekt, im Bereich des Projekts; der Ordner bleibt unangetastet
                    foreach (ChatSummary c in History.List().Where(c => c.ProjectId == id))
                        if (History.Load(c.Id) is Conversation conv) { conv.ProjectId = null; conv.Hub = hub; History.Save(conv); }
                    if (chat?.ProjectId == id) { chat.ProjectId = null; chat.Hub = hub; }
                    PostProjects();
                    PostChatList();
                    break;
                }
                case "projectDeleteAll":
                {
                    // Projekt samt seinen Chats endgültig löschen (Entscheidung des Nutzers 12.12.2026): Verlauf, Anhänge und
                    // Ausgabe im Datenordner (History.Delete). Projektordner und freigegebene Ordner werden nie angefasst.
                    string id = m!["id"]!.GetValue<string>();
                    if (running != null && chat?.ProjectId == id) { Post(ChatRunner.Notice(Lang.T("chat.waitForAnswer"))); break; }
                    int count = 0;
                    foreach (ChatSummary c in History.List().Where(c => c.ProjectId == id)) { History.Delete(c.Id); count++; }
                    Projects.Delete(id);
                    if (chat?.ProjectId == id) NewChat();
                    PostProjects();
                    PostChatList();
                    Post(new JsonObject { ["type"] = "toast", ["text"] = count == 0 ? Lang.T("project.deleted") : Lang.T("project.deleted.chats", count) });
                    break;
                }
                case "openChat":
                {
                    if (running != null) break;
                    Conversation? left = chat;
                    chat = History.Load(m!["id"]!.GetValue<string>()) ?? chat;
                    PostChat();
                    break;
                }
                case "deleteChat":
                {
                    string id = m!["id"]!.GetValue<string>();
                    if (running != null && chat?.Id == id) break;
                    History.Delete(id);
                    if (chat?.Id == id) NewChat();
                    PostChatList();
                    break;
                }
                case "chatMove":
                {
                    // Chat in ein Projekt verschieben bzw. heraus (projectId null); Einstellungen des Chats bleiben. Im Projekt gilt
                    // dessen Bereich, heraus behält er den bisherigen. Die Rückfrage bei „Nur lokale KI“ stellt die Oberfläche.
                    string id = m!["id"]!.GetValue<string>();
                    Project? target = Projects.Load(m["projectId"]?.GetValue<string>());
                    string? projectId = target?.Id;
                    Conversation? c = chat?.Id == id ? chat : History.Load(id);
                    if (c == null || c.ProjectId == projectId) break;
                    if (c == chat && running != null) { Post(ChatRunner.Notice(Lang.T("chat.waitForAnswer"))); break; }
                    string hub = Central.HubOf(c, Projects.Load(c.ProjectId));
                    c.ProjectId = projectId;
                    c.Hub = target?.HubOrDefault ?? hub;
                    if (c.Messages.Count > 0 && (c != chat || running == null)) History.Save(c, touch: false);
                    if (c == chat) PostChatHub(c);
                    PostChatList();
                    break;
                }
                case "changeGet": PostChange(m!["id"]?.GetValue<string>() ?? ""); break;
                case "changeRevert": await RevertChangeAsync(m!); break;
                case "folderList": PostFolder(m!); break;
                case "fileOpen": PostFile(m!); break;
                case "fileSave": await SaveFileAsync(m!); break;
                case "attachmentOpen": OpenAttachment(m!); break;
                case "fileExternal": OpenExternal(m!); break;
                case "fileRename": UserFileAction(m!, "rename"); break;
                case "fileDuplicate": UserFileAction(m!, "duplicate"); break;
                case "fileDelete": await DeleteUserFileAsync(m!); break;
                case "gitRepos": PostGitRepos(m!); break;
                case "sshPassphraseAnswer":
                    if (passphrases.TryRemove(m!["id"]?.GetValue<string>() ?? "", out var passphraseWait))
                        passphraseWait.TrySetResult(m["passphrase"]?.GetValue<string>());
                    break;
                case "gitState": await PostGitStateAsync(m!); break;
                case "gitFileDiff": await PostGitFileDiffAsync(m!); break;
                case "gitShow": await PostGitShowAsync(m!); break;
                case "gitCommitFiles": await PostGitCommitFilesAsync(m!); break;
                case "gitStage": case "gitDiscard": case "gitCommit": case "gitRemote": await GitActionAsync(m!, type); break;
                case "gitTrust": await TrustRepoAsync(m!); break;
                case "gitAccountSave": await SaveGitAccountAsync(m!); break;
                case "gitAccountDelete":
                    settings.GitAccounts.RemoveAll(a => a.Id == m!["id"]?.GetValue<string>());
                    settings.Save();
                    PostGitAccounts();
                    break;
                case "fileCreate": UserTreeAction(m!, "create"); break;
                case "fileMove": UserTreeAction(m!, "move"); break;
                case "fileImport": UserTreeAction(m!, "import"); break;
                case "folderReveal":
                    try { OpenFolder(BrowseTools(m!).FolderFullPath(m!["path"]?.GetValue<string>() ?? "")); }
                    catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice(Lang.T("files.revealFailed", ex.Message))); }
                    break;
                case "fileAttach": AttachFile(m!); break;
                case "fileSaveAs": await SaveFileAsAsync(m!); break;
                case "codeSaveAs": await SaveNewCodeFileAsync(m!); break;
                case "codeComplete": _ = CodeCompleteAsync(m!); break;   // nicht abwarten: Weitertippen bricht sie ab
                case "codeCompleteStop": Completion.Stop(m!["id"]?.GetValue<int>()); break;
                case "codeCompleteSettings":
                    if (m!["model"] is JsonValue ccm && ccm.TryGetValue(out string? completionModel)) settings.CodeCompletionModel = completionModel ?? "";
                    if (m["trigger"]?.GetValue<string>() is "all" or "comments" or "manual") settings.CodeCompletionTrigger = m["trigger"]!.GetValue<string>();
                    if (settings.CodeCompletionModel.Length == 0) Completion.Stop();
                    settings.Save();
                    break;
                case "fileReveal": RevealFile(m!); break;
                case "fileImage": PostFileImage(m!); break;
                case "capture": await CaptureAsync(m!); break;
                case "pcImages": await PostPcImagesAsync(); break;
                case "cardArt": PostCardArt(); break;
                case "cardArtDownload": await DownloadCardArtAsync(); break;
                case "cardCharacters": await PostCardCharactersAsync(); break;
                case "cardLocal": await PostLocalCardsAsync(); break;
                case "cardExtras": await PostCardExtrasAsync(); break;
                case "pcThumb": await PostPcThumbAsync(m!); break;
                case "pcImageOpen": await OpenPcImageAsync(m!); break;
                case "pcImageAction": await PcImageActionAsync(m!); break;
                case "imageInfo": await PostImageInfoAsync(m!); break;
                case "imageProps": await PostImagePropsAsync(m!); break;
                case "pasteText":   // Rechtsklick → Einfügen: Text, sonst ein Bild (z. B. nach „Bild kopieren“) wie bei Strg+V
                {
                    string? text = await host.ReadTextAsync();
                    byte[]? image = text == null ? await host.ReadImageAsync() : null;
                    Post(new JsonObject { ["type"] = "pasteText", ["text"] = text, ["image"] = image != null ? Convert.ToBase64String(image) : null });
                    break;
                }
                case "renameChat":
                {
                    string id = m!["id"]!.GetValue<string>();
                    Conversation? c = chat?.Id == id ? chat : History.Load(id);
                    if (c != null && m["title"]?.GetValue<string>() is string t && t.Trim().Length > 0)
                    {
                        c.Title = t.Trim();
                        c.TitleSource = "user";   // selbst umbenannt: die KI ändert ihn nicht mehr
                        if (c.Messages.Count > 0) History.Save(c);
                    }
                    PostChatList();
                    break;
                }
                case "send": await SendAsync(m!, SendMode.Send); break;
                case "compact": await CompactAsync(m!); break;
                case "contextFor": await PostContextAsync(m!["model"]?.GetValue<string>()); break;
                case "regenerate": await SendAsync(m!, SendMode.Regenerate); break;
                case "edit": await SendAsync(m!, SendMode.Edit); break;
                case "stop": running?.Cancel(); break;
                case "deleteMessage": DeleteMessage(m!["index"]!.GetValue<int>()); break;
                case "saveImage": await SaveImageAsync(m!["url"]!.GetValue<string>(), m["original"]?.GetValue<string>()); break;
                case "copyImage": await CopyImageAsync(m!["url"]!.GetValue<string>()); break;
                case "imageAsAttachment": ImageAsAttachment(m!["url"]!.GetValue<string>(), m["target"]?.GetValue<string>() ?? "chat"); break;
                case "copyText": await host.CopyTextAsync(m!["text"]?.GetValue<string>() ?? " "); break;
                case "link": OpenInBrowser(m!["url"]!.GetValue<string>()); break;
                case "imageTool": await RunImageToolAsync(m!); break;
                case "imageStop": imageRunning?.Cancel(); break;
                case "deleteFromGallery": await DeleteFromGalleryAsync(new[] { m!["url"]!.GetValue<string>() }); break;
                case "galleryAction": await GalleryActionAsync(m!); break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Crash($"Fehler bei der Nachricht „{type}“ der Oberfläche", ex);   // Programmfehler: mit Stack-Trace
            Post(new JsonObject { ["type"] = "error", ["text"] = ex.Message });
        }
    }

    // ------------------------------------------------------------------ Vervollständigung im Code-Editor

    /// <summary>
    /// Vorschlag für die Schreibmarke (Nachricht „codeComplete“ der Oberfläche). Antwort „codeCompletion“ mit derselben id:
    /// text und way (infill | chat) bzw. error; abgebrochen: leerer text.
    /// </summary>
    private async Task CodeCompleteAsync(JsonNode m)
    {
        int id = m["id"]?.GetValue<int>() ?? 0;
        string model = m["model"]?.GetValue<string>() ?? "";
        if (model.Length == 0) return;
        var extra = (m["extra"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(x => new CodeCompletion.Extra(x["path"]?.GetValue<string>() ?? "", x["text"]?.GetValue<string>() ?? ""))
            .Where(x => x.Text.Length > 0).ToList();
        CodeCompletion.Comment? comment = m["comment"] is JsonObject c
            ? new CodeCompletion.Comment(c["kind"]?.GetValue<string>() ?? "block", c["marker"]?.GetValue<string>() ?? "",
                                         c["code"]?.GetValue<string>() ?? "", c["examples"]?.GetValue<string>() ?? "")
            : null;
        try
        {
            CodeCompletion.Result? r = await Completion.CompleteAsync(id, model, m["path"]?.GetValue<string>() ?? "",
                m["language"]?.GetValue<string>() ?? "", m["prefix"]?.GetValue<string>() ?? "", m["suffix"]?.GetValue<string>() ?? "", extra, comment);
            // abgebrochen: leere Antwort, damit die Oberfläche nicht weiter wartet
            Post(new JsonObject { ["type"] = "codeCompletion", ["id"] = id, ["text"] = r?.Text ?? "", ["way"] = r?.Way });
        }
        catch (Exception ex)
        {
            AppLog.Info($"Vervollständigung mit {model}: {ex.Message.ReplaceLineEndings(" ")}");
            Post(new JsonObject { ["type"] = "codeCompletion", ["id"] = id, ["error"] = ex.Message });
        }
    }

    // ------------------------------------------------------------------ Externe Anbieter (Einstellungen → Anbieter)

    /// <summary>Anbieterliste für die Einstellungen: Name, Adresse, an/aus, Key gesetzt, Stand des letzten Abrufs, eigene Werte je Modell.</summary>
    private void PostProviders()
    {
        var list = new JsonArray();
        foreach (Provider p in ProviderStore.Current.Providers)
        {
            ProviderResult? r = providerResults.FirstOrDefault(x => x.Provider.Id == p.Id);
            list.Add(new JsonObject
            {
                ["id"] = p.Id, ["name"] = p.Name, ["url"] = p.Url, ["enabled"] = p.Enabled, ["keySet"] = p.EncryptedKey != null,
                ["state"] = Providers.StateText(p, r),
                ["newModels"] = p.Enabled && r?.Error == null && r?.Models.Any(x => x.IsNew) == true,
                ["error"] = p.Enabled && r?.Error != null,
            });
        }
        Post(new JsonObject { ["type"] = "providers", ["list"] = list });
    }

    /// <summary>
    /// Anbieter aus den Feldern des Editors: der gespeicherte (falls vorhanden) mit Name, Adresse, an/aus und – falls
    /// eingegeben – neuem Key. Leerer Key = gespeicherten behalten, außer deleteKey.
    /// </summary>
    private static Provider ProviderFrom(JsonNode m)
    {
        JsonNode e = m["provider"]!;
        string? id = e["id"]?.GetValue<string>();
        Provider p = (id != null ? ProviderStore.Load().Find(id)?.Copy() : null) ?? new Provider();
        if (id != null) p.Id = id;
        p.Url = (e["url"]?.GetValue<string>() ?? "").Trim();
        p.Enabled = e["enabled"]?.GetValue<bool>() ?? true;
        if (e["key"]?.GetValue<string>() is string k && k.Trim().Length > 0) p.Key = k;
        else if (e["deleteKey"]?.GetValue<bool>() == true) p.EncryptedKey = null;
        string name = (e["name"]?.GetValue<string>() ?? "").Trim();
        if (name.Length == 0 && Uri.TryCreate(p.Url.Contains("://") ? p.Url : "https://" + p.Url, UriKind.Absolute, out Uri? uri))
            name = uri.Host;
        p.Name = name;
        return p;
    }

    /// <summary>
    /// „Modelle abrufen“ im Editor: Modelle samt Erkennung zurückschicken (noch nichts speichern). useCache (beim Öffnen):
    /// einen Abruf jünger als <see cref="Providers.RecentAge"/> zeigen statt neu abzurufen.
    /// </summary>
    private async Task DetectProviderAsync(JsonNode m)
    {
        Provider p = ProviderFrom(m);
        bool useCache = m["useCache"]?.GetValue<bool>() == true;
        ProviderResult r = await Providers.DetectAsync(p, useCache ? Providers.RecentAge : null);
        if (p.Cache != null) detectedCaches[p.Id] = p.Cache;   // wird mit „Speichern“ übernommen
        if (r.CachedFrom == null) Providers.Prune(r);   // nicht mehr gemeldete Modelle nicht mehr anbieten (gespeichert wird erst mit „Speichern“)
        Post(new JsonObject
        {
            ["type"] = "providerModels", ["id"] = p.Id, ["url"] = p.Url, ["error"] = r.Error,
            ["cachedFrom"] = r.CachedFrom?.ToString("dd.MM. HH:mm"),
            ["models"] = new JsonArray(r.Models.OrderByDescending(x => x.IsNew).Select(x => (JsonNode)new JsonObject
            {
                ["id"] = x.Id, ["name"] = x.Name, ["likelyChat"] = x.LikelyChat, ["isNew"] = x.IsNew,
                ["detectedVision"] = x.DetectedVision, ["visionSource"] = x.VisionSource,
                ["detectedVideo"] = x.DetectedVideo, ["videoSource"] = x.VideoSource,
                ["detectedContext"] = x.DetectedContext, ["contextSource"] = x.ContextSource,
                ["show"] = x.Setting?.Show, ["vision"] = x.Setting?.Vision, ["video"] = x.Setting?.Video, ["context"] = x.Setting?.Context,
            }).ToArray()),
        });
    }

    /// <summary>Anbieter speichern. models: je Modell die eigenen Werte (null = wie erkannt); fehlt es, bleiben die alten.</summary>
    private async Task SaveProviderAsync(JsonNode m)
    {
        Provider p = ProviderFrom(m);
        if (m["provider"]?["models"] is JsonObject list)
        {
            p.Models.Clear();
            foreach (var (id, v) in list)
            {
                var s = new ModelSetting
                {
                    Show = v?["show"]?.GetValue<bool>(),
                    Vision = v?["vision"]?.GetValue<bool>(),
                    Video = v?["video"]?.GetValue<bool>(),
                    Context = v?["context"]?.GetValue<int>() is int c && c >= 256 ? c : null,
                };
                if (!s.IsEmpty) p.Models[id] = s;
            }
        }
        // letzter Abruf aus dem Editor, falls neuer als der gespeicherte
        if (detectedCaches.TryGetValue(p.Id, out ProviderCache? cache) && (p.Cache == null || cache.Fetched > p.Cache.Fetched)) p.Cache = cache;
        ProviderStore store = ProviderStore.Load();
        int index = store.Providers.FindIndex(x => x.Id == p.Id);
        if (index >= 0) store.Providers[index] = p;
        else store.Providers.Add(p);
        store.Save();
        Post(ChatRunner.Notice(Lang.T("provider.saved", p.Name)));
        await ConnectAsync(providerMaxAge: Providers.RecentAge);
    }

    // ------------------------------------------------------------------ Rückfragen (Datei-Werkzeuge, Befehle)

    /// <summary>Rückfrage in der Oberfläche zeigen und auf „Erlauben“/„Ablehnen“ warten (Stopp = abgelehnt).</summary>
    private async Task<bool> ConfirmAsync(string title, FileChange change, CancellationToken ct)
    {
        string id = Guid.NewGuid().ToString("N")[..10];
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        confirmations[id] = answer;
        Post(new JsonObject { ["type"] = "confirm", ["id"] = id, ["title"] = title, ["change"] = ChangeJson(change, full: true) });
        using (ct.Register(() => answer.TrySetCanceled()))
        {
            try { return await answer.Task; }
            finally
            {
                confirmations.Remove(id);
                Post(new JsonObject { ["type"] = "confirmDone", ["id"] = id });
            }
        }
    }

    /// <summary>
    /// „Browser-Daten löschen“: Fenster schließen, dann das Profil (Cookies, Anmeldungen, Verlauf) löschen. WebView2 bzw.
    /// Chromium geben die Dateien erst kurz nach dem Schließen frei – daher mehrere Versuche.
    /// </summary>
    private async Task ClearBrowserAsync()
    {
        if (running != null) { Post(ChatRunner.Notice(Lang.T("chat.waitForAnswer"))); return; }
        browser.Close();
        string folder = BrowserTools.ProfileFolder;
        string? error = null;
        for (int i = 0; i < 10; i++)
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); error = null; break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; await Task.Delay(500); }
        }
        if (error != null) AppLog.Info("Browser-Daten löschen: " + error);
        Post(new JsonObject { ["type"] = "browserCleared", ["ok"] = error == null });
    }

    /// <summary>Rückfrage mit Auswahl (ask_user) als Karte über der Eingabe zeigen und auf die Antwort warten.</summary>
    private async Task<JsonArray?> AskAsync(JsonArray list, CancellationToken ct)
    {
        string id = Guid.NewGuid().ToString("N")[..10];
        var answer = new TaskCompletionSource<JsonArray?>(TaskCreationOptions.RunContinuationsAsynchronously);
        questions[id] = answer;
        Post(new JsonObject { ["type"] = "ask", ["id"] = id, ["questions"] = list.DeepClone() });
        using (ct.Register(() => answer.TrySetCanceled()))
        {
            try { return await answer.Task; }
            finally
            {
                questions.Remove(id);
                Post(new JsonObject { ["type"] = "askDone", ["id"] = id });
            }
        }
    }

    // ------------------------------------------------------------------ Geändert (Datei-Aktionen der KI je Chat)

    private static string ChangesFolder(string chatId) => Path.Combine(History.FilesFolder(chatId), "changes");

    private static JsonObject ChangeJson(FileChange c, bool full) => new()
    {
        ["id"] = c.Id, ["kind"] = c.Kind, ["path"] = c.Path, ["target"] = c.Target, ["time"] = c.Time.ToString("o"),
        ["detail"] = c.Detail, ["shell"] = c.Shell, ["reverted"] = c.Reverted,
        ["before"] = full ? c.Before : null, ["after"] = full ? c.After : null,
    };

    /// <summary>Ausgeführte Datei-Aktion im Chat festhalten (Inhalt vorher/nachher als Datei, Kurzfassung im Chat).</summary>
    private void RecordChange(Conversation c, FileChange change)
    {
        try
        {
            Directory.CreateDirectory(ChangesFolder(c.Id));
            File.WriteAllText(Path.Combine(ChangesFolder(c.Id), change.Id + ".json"), System.Text.Json.JsonSerializer.Serialize(change));
        }
        catch { }
        // Sub-Agenten laufen im Hintergrund (eigener Thread): Liste nur unter Sperre ändern, History.Save sperrt ebenso
        lock (c) c.Changes.Add(new ChangeSummary { Id = change.Id, Kind = change.Kind, Path = change.Path, Target = change.Target, Time = change.Time });
        if (chat == c) Post(new JsonObject { ["type"] = "fileChanged", ["change"] = ChangeJson(change, full: false) });
    }

    private void PostChange(string id)
    {
        FileChange? change = LoadChange(id);
        if (change != null) Post(new JsonObject { ["type"] = "change", ["change"] = ChangeJson(change, full: true) });
    }

    /// <summary>Gespeicherte Datei-Aktion des offenen Chats; fehlt sie: Hinweis, null.</summary>
    private FileChange? LoadChange(string id)
    {
        if (chat == null || id.Length == 0 || id.Contains('/') || id.Contains('\\') || id.Contains("..")) return null;
        string file = Path.Combine(ChangesFolder(chat.Id), id + ".json");
        if (!File.Exists(file)) { Post(ChatRunner.Notice(Lang.T("change.gone"))); return null; }
        return System.Text.Json.JsonSerializer.Deserialize<FileChange>(File.ReadAllText(file));
    }

    /// <summary>
    /// Arbeitsschritt der KI rückgängig machen (Entscheidung des Nutzers 19.12.2026): apply=false schickt der Oberfläche
    /// den Stand für die Vorschau (bei „geändert“ rechnet sie die Blöcke dieses Schritts heraus, spätere Änderungen bleiben);
    /// apply=true führt es aus („text“ = neuer Inhalt bei „geändert“). Befehle, Git, ZIP usw. lassen sich nicht zurücknehmen.
    /// </summary>
    private async Task RevertChangeAsync(JsonNode m)
    {
        Conversation? c = chat;
        FileChange? change = LoadChange(m["id"]?.GetValue<string>() ?? "");
        if (c == null || change == null) return;
        try
        {
            FileTools tools = BrowseTools(m);
            if (m["apply"]?.GetValue<bool>() != true)
            {
                bool exists = tools.UserExists(change.Path);
                string? current = exists && change.Kind is "write" or "create" ? tools.Open(change.Path).Text : null;
                Post(new JsonObject
                {
                    ["type"] = "changeRevertPreview", ["change"] = ChangeJson(change, full: true), ["exists"] = exists, ["current"] = current,
                    ["targetExists"] = change.Target != null && tools.UserExists(change.Target),
                });
                return;
            }
            switch (change.Kind)
            {
                case "write": await tools.UserRestoreAsync(change.Path, m["text"]?.GetValue<string>() ?? throw new Exception("text"), createOnly: false); break;
                case "delete" when change.Before != null: await tools.UserRestoreAsync(change.Path, change.Before, createOnly: true); break;
                case "create": await tools.UserDeleteAsync(change.Path); break;
                case "move" when change.Target != null: tools.UserMoveBack(change.Target, change.Path); break;
                case "folder": tools.UserDeleteEmptyFolder(change.Path); break;
                default: throw new Exception(Lang.T("change.revert.unsupported"));
            }
            change.Reverted = true;
            File.WriteAllText(Path.Combine(ChangesFolder(c.Id), change.Id + ".json"), System.Text.Json.JsonSerializer.Serialize(change));
            lock (c)
            {
                if (c.Changes.Find(x => x.Id == change.Id) is ChangeSummary s) s.Reverted = true;
                c.PendingNotes.Add(Lang.T("change." + change.Kind) + ": " + change.Path + (change.Target != null ? " → " + change.Target : "")
                                   + " (" + change.Time.ToString("HH:mm") + ")");
            }
            History.Save(c, touch: false);
            if (chat == c) Post(new JsonObject { ["type"] = "changeReverted", ["change"] = ChangeJson(change, full: false) });
        }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice(Lang.T("change.revert.failed", ex.Message))); }
    }

    // ------------------------------------------------------------------ Dateibereich (Ordner des Chats, Anhänge)

    /// <summary>Datei-Werkzeuge mit den Ordnern, die die Oberfläche gerade für den Chat gewählt hat.</summary>
    private FileTools BrowseTools(JsonNode m)
    {
        List<FolderGrant> folders = m["folders"] is JsonArray a
            ? a.Select(f => new FolderGrant { LocationId = f?["locationId"]?.GetValue<string>() ?? "", Write = f?["write"]?.GetValue<bool>() == true }).ToList()
            : chat?.Folders ?? new();
        return new FileTools(ChatGrants(folders, Projects.Load(chat?.ProjectId), chat), false, PermissionModes.Yolo, (_, _, _) => Task.FromResult(false));
    }

    /// <summary>
    /// Orte eines Chats: Zentrale seines Bereichs und Projektordner (immer, vorn), dazu die gewählten Freigaben. Eine Freigabe
    /// gleichen Namens (z. B. „Projekt“ aus der Zeit vor dem Umbau) entfällt, damit die Pfade eindeutig bleiben.
    /// </summary>
    /// <param name="run">Für eine Antwort der KI: „Ausgabe“ immer anbieten (entsteht beim ersten Schreiben); sonst nur, wenn es den Ordner gibt.</param>
    /// <param name="images">Bildwerkzeuge an: Ort „Bilder“ schon vor dem ersten Bild anbieten (entsteht mit dem ersten Bild).</param>
    private List<GrantedLocation> ChatGrants(IEnumerable<FolderGrant> folders, Project? project, Conversation? forChat, bool newAttachments = false,
                                             bool run = false, bool images = false)
    {
        List<GrantedLocation> list = Central.Grants(settings, Central.HubOf(forChat, project), project);
        // Anhänge des Chats: nur lesen (personenbezogene Daten bleiben im Datenordner, die KI darf sie nur auswerten)
        if (forChat != null && (newAttachments || forChat.Messages.Any(n => n.Attachments.Any(a => !a.Deleted))))
        {
            string root = AttachmentsFolder(forChat.Id);
            // Einzelbilder und Videos älterer Chats lagen hier; ausblenden, damit die KI die Animation ansieht statt Dateinamen zu lesen
            var hidden = new HashSet<string>(forChat.Messages.SelectMany(n => n.Attachments)
                .SelectMany(a => (a.Frames ?? new()).Select(f => f.RelativePath).Append(a.VideoPath))
                .OfType<string>().Select(p => Path.GetFullPath(Path.Combine(Settings.DataFolder, p))), StringComparer.OrdinalIgnoreCase);
            list.Add(new GrantedLocation(new Location { Id = "attachments", Name = ChatRunner.AttachmentsName, Path = root }, false, root,
                                         Hidden: hidden.Count > 0 ? hidden : null));
        }
        // Bilder des Chats (vom Bildwerkzeug erzeugt): nur lesen, damit die KI ihre eigenen Bilder ansehen kann
        // (Entscheidung des Nutzers 12.12.2026); nur dieser Chat, nicht die Bilder anderer Chats oder der ComfyUI-Ausgabe
        if (forChat != null && (images || Directory.Exists(ChatImagesFolder(forChat.Id))))
        {
            string root = ChatImagesFolder(forChat.Id);
            list.Add(new GrantedLocation(new Location { Id = "images", Name = ChatRunner.ImagesName, Path = root }, false, root));
        }
        // Ausgabe des Chats: erzeugte Dateien, Vollzugriff ohne Rückfrage (gehört nur zu diesem Chat, wird mit ihm gelöscht)
        if (forChat != null && (run || Directory.Exists(OutputFolder(forChat.Id))))
        {
            string root = OutputFolder(forChat.Id);
            list.Add(new GrantedLocation(new Location { Id = FileTools.OutputLocationId, Name = ChatRunner.OutputName, Path = root }, true, root, Trusted: true));
        }
        foreach (GrantedLocation g in FileTools.Grants(folders, settings.Locations))
            if (!list.Any(x => x.Location.Name.Equals(g.Location.Name, StringComparison.OrdinalIgnoreCase))) list.Add(g);
        return list;
    }

    private static string AttachmentsFolder(string chatId) => Path.Combine(History.ChatsFolder, chatId, "attachments");
    private static string OutputFolder(string chatId) => Path.Combine(History.ChatsFolder, chatId, "output");
    private static string ChatImagesFolder(string chatId) => Path.Combine(History.ChatsFolder, chatId, "images");

    /// <summary>Anhänge eines Chats löschen (Werkzeug attachments_delete): Dateien weg, im Verlauf bleibt der Name mit „gelöscht“.</summary>
    private Task<string> DeleteAttachmentsAsync(Conversation c)
    {
        string folder = AttachmentsFolder(c.Id);
        var names = new List<string>();
        foreach (Attachment a in c.Messages.SelectMany(n => n.Attachments).Where(a => !a.Deleted))
        {
            try
            {
                if (a.RelativePath != null) File.Delete(Path.Combine(Settings.DataFolder, a.RelativePath));
                foreach (AttachmentFrame f in a.Frames ?? new()) File.Delete(Path.Combine(Settings.DataFolder, f.RelativePath));
                if (a.VideoPath != null) File.Delete(Path.Combine(Settings.DataFolder, a.VideoPath));
            }
            catch (Exception ex) { AppLog.Error(ex); return Task.FromResult($"Fehler: {a.Name} ließ sich nicht löschen ({ex.Message})."); }
            a.Deleted = true;
            names.Add(a.Name);
        }
        // was files_view aus Anhängen gemacht hat, gehört auch dazu
        string attachmentsRoot = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
        DeleteViewFiles(c.Messages.SelectMany(n => n.Views)
                         .Where(v => v.Source != null && Path.GetFullPath(v.Source).StartsWith(attachmentsRoot, StringComparison.OrdinalIgnoreCase)));
        foreach (string f in new[] { folder, Path.Combine(Settings.DataFolder, ChatRunner.MediaFolder(c.Id)) })
            try { if (Directory.Exists(f) && !Directory.EnumerateFileSystemEntries(f).Any()) Directory.Delete(f); } catch { }
        Documents.Forget(folder);
        History.Save(c);
        Post(new JsonObject { ["type"] = "attachmentsDeleted", ["id"] = c.Id });
        return Task.FromResult(names.Count == 0 ? Lang.T("attach.deleteNone")
            : Lang.T("attach.deleted", string.Join(", ", names)));
    }

    private static void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) { AppLog.Error(ex); }
    }

    private void PostFolder(JsonNode m)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        var list = new JsonArray();
        string? error = null;
        try
        {
            foreach (FileTools.Entry e in BrowseTools(m).Browse(path))
                list.Add(new JsonObject { ["name"] = e.Name, ["path"] = e.Path, ["folder"] = e.Folder, ["size"] = e.Size, ["link"] = e.Link });
        }
        catch (Exception ex) { AppLog.Error(ex); error = ex.Message; }
        Post(new JsonObject { ["type"] = "folder", ["path"] = path, ["entries"] = list, ["error"] = error });
    }

    private void PostFile(JsonNode m)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        try
        {
            FileTools tools = BrowseTools(m);
            var (text, size, writable) = tools.Open(path);
            Post(new JsonObject
            {
                ["type"] = "file", ["source"] = "folder", ["path"] = path, ["name"] = Path.GetFileName(path), ["text"] = text,
                ["size"] = FileTools.Size(size), ["writable"] = writable,
                // keine Textdatei: Vorschau (Bild, PDF, Tabelle, Dokument) oder nur Infos
                ["preview"] = text == null ? FilePreview.Build(tools.FullPath(path)) : null,
            });
        }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice("Datei nicht lesbar: " + ex.Message)); }
    }

    private async Task SaveFileAsync(JsonNode m)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        try
        {
            await BrowseTools(m).SaveAsync(path, m["text"]?.GetValue<string>() ?? "");
            Post(new JsonObject { ["type"] = "fileSaved", ["path"] = path });
        }
        catch (Exception ex) { AppLog.Error(ex); Post(new JsonObject { ["type"] = "fileSaved", ["path"] = path, ["error"] = ex.Message }); }
    }

    /// <summary>Endungen, die beim Öffnen etwas ausführen würden: werden nicht mit dem Standardprogramm geöffnet.</summary>
    private static readonly HashSet<string> RunnableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp", ".scr",
        ".pif", ".lnk", ".url", ".reg", ".hta", ".cpl", ".jar", ".appimage", ".sh", ".run", ".desktop", ".application", ".appref-ms",
    };

    private static void StartWithDefaultProgram(string full)
    {
        if (RunnableExtensions.Contains(Path.GetExtension(full)))
            throw new Exception(Lang.T("files.noExecutables"));
        Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
    }

    /// <summary>Datei aus dem Dateibereich (Ordner oder Anhang) mit dem Standardprogramm des Systems öffnen.</summary>
    private void OpenExternal(JsonNode m)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        try
        {
            string full;
            if (path.StartsWith(DataUrlPrefix, StringComparison.Ordinal))
            {
                full = Path.GetFullPath(Path.Combine(Settings.DataFolder, Uri.UnescapeDataString(path[DataUrlPrefix.Length..])));
                if (!full.StartsWith(Path.GetFullPath(History.ChatsFolder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
            }
            else full = BrowseTools(m).FullPath(path);
            StartWithDefaultProgram(full);
        }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice("Lässt sich nicht öffnen: " + ex.Message)); }
    }

    // ---------------- Kontextmenü im Ordner-Baum (der Nutzer, nicht die KI: auch bei „Nur lesen“, nicht unter „Geändert“)

    private void UserFileAction(JsonNode m, string action)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        try
        {
            FileTools tools = BrowseTools(m);
            string newPath = action == "rename" ? tools.UserRename(path, m["name"]?.GetValue<string>() ?? "") : tools.UserDuplicate(path);
            Post(new JsonObject { ["type"] = "fileAction", ["action"] = action, ["path"] = path, ["newPath"] = newPath });
        }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            Post(new JsonObject { ["type"] = "fileAction", ["action"] = action, ["path"] = path, ["error"] = ex.Message });
            Post(ChatRunner.Notice(Lang.T(action == "rename" ? "files.renameFailed" : "files.duplicateFailed", ex.Message)));
        }
    }

    /// <summary>
    /// Neu anlegen (parent, name, folder), Verschieben/Kopieren im Baum (path, target, copy) und Hereinziehen von außen
    /// (target + paths = volle Pfade unter Windows, sonst name + data = Inhalt als Base64). Danach lädt die Oberfläche neu.
    /// </summary>
    private void UserTreeAction(JsonNode m, string action)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        string target = m["target"]?.GetValue<string>() ?? m["parent"]?.GetValue<string>() ?? "";
        try
        {
            FileTools tools = BrowseTools(m);
            var paths = new JsonArray();
            switch (action)
            {
                case "create":
                    paths.Add(tools.UserCreate(target, m["name"]?.GetValue<string>() ?? "", m["folder"]?.GetValue<bool>() == true));
                    break;
                case "move":
                    paths.Add(tools.UserMove(path, target, m["copy"]?.GetValue<bool>() == true));
                    break;
                default:
                    if (m["paths"] is JsonArray sources)
                        foreach (string p in tools.UserImport(target, sources.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0))) paths.Add(p);
                    else if (m["data"]?.GetValue<string>() is string data)
                        paths.Add(tools.UserImportData(target, m["name"]?.GetValue<string>() ?? "", Convert.FromBase64String(data)));
                    break;
            }
            Post(new JsonObject { ["type"] = "fileAction", ["action"] = action, ["path"] = path, ["target"] = target, ["newPaths"] = paths,
                                  ["newPath"] = paths.Count > 0 ? paths[0]?.GetValue<string>() : null, ["folder"] = m["folder"]?.GetValue<bool>() == true });
        }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            Post(new JsonObject { ["type"] = "fileAction", ["action"] = action, ["path"] = path, ["target"] = target, ["error"] = ex.Message });
            Post(ChatRunner.Notice(Lang.T("files." + action + "Failed", ex.Message)));
        }
    }

    private async Task DeleteUserFileAsync(JsonNode m)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        try
        {
            await BrowseTools(m).UserDeleteAsync(path);
            Post(new JsonObject { ["type"] = "fileAction", ["action"] = "delete", ["path"] = path });
        }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice("Nicht gelöscht: " + ex.Message)); }
    }

    // große Anhänge aus dem Dateibaum: die Oberfläche bekommt nur eine Kennung, C# liest die Datei beim Senden selbst
    private readonly Dictionary<string, string> attachmentRefs = new();

    /// <summary>
    /// Inhalt eines Anhangs der Nachricht „send“: Base64 („data“), Datei vom Datenträger („file“ = Nummer in „paths“, die
    /// WebView2 mitschickt) oder große Datei aus dem Dateibaum („ref“). Prüft die Höchstgröße.
    /// </summary>
    private byte[] AttachmentData(JsonNode a, JsonNode m)
    {
        string name = a["name"]?.GetValue<string>() ?? "", mime = a["mime"]?.GetValue<string>() ?? "";
        if (a["data"] is JsonValue data) return Convert.FromBase64String(data.GetValue<string>());
        string? path = a["file"]?.GetValue<int>() is int i && m["paths"] is JsonArray paths && i >= 0 && i < paths.Count ? paths[i]?.GetValue<string>()
                     : a["ref"]?.GetValue<string>() is string r && attachmentRefs.TryGetValue(r, out string? p) ? p : null;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) throw new Exception(Lang.T("attach.notReadable", name));
        long max = ChatRunner.MaxAttachmentBytes(name, mime, fromDisk: true);
        if (new FileInfo(path).Length > max) throw new Exception(Lang.T("attach.tooLarge", name, max / (1024 * 1024)));
        return File.ReadAllBytes(path);
    }

    /// <summary>Datei als Anhang an die nächste Chat-Nachricht (wie „Im Chat anhängen“ bei Bildern).</summary>
    private void AttachFile(JsonNode m)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        try
        {
            string full = BrowseTools(m).FullPath(path);
            string name = Path.GetFileName(full), mime = FilePreview.MimeType(full);
            long size = new FileInfo(full).Length, max = ChatRunner.MaxAttachmentBytes(name, mime, fromDisk: true);
            if (size > max) throw new Exception(Lang.T("attach.tooLarge", name, max / (1024 * 1024)));
            var o = new JsonObject { ["type"] = "attachment", ["target"] = "chat", ["name"] = name, ["mime"] = mime };
            if (size <= ChatRunner.BridgeBytes) o["data"] = Convert.ToBase64String(File.ReadAllBytes(full));
            else
            {
                string id = Guid.NewGuid().ToString("N");
                attachmentRefs[id] = full;
                o["ref"] = id;
            }
            Post(o);
        }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice("Nicht angehängt: " + ex.Message)); }
    }

    private async Task SaveFileAsAsync(JsonNode m)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        try
        {
            string full = BrowseTools(m).FullPath(path);
            string? target = await host.AskSaveFileAsync(Lang.T("files.saveAs.title"), Path.GetFileName(full), Path.GetExtension(full));
            if (target == null) return;
            if (Path.GetFullPath(target).Equals(Path.GetFullPath(full), StringComparison.OrdinalIgnoreCase)) return;
            File.Copy(full, target, true);
            Post(ChatRunner.Notice(Lang.T("files.saved", target)));
        }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice("Nicht gespeichert: " + ex.Message)); }
    }

    /// <summary>
    /// Leere Seite der Code-Ansicht speichern: „Speichern unter“ im ersten Ordner des Chats mit Vollzugriff (im Projekt: der
    /// Projektordner). Antwort codeSavedAs mit dem Pfad „Ort/relativ“, wenn die Datei in einem Ort des Chats liegt.
    /// </summary>
    private async Task SaveNewCodeFileAsync(JsonNode m)
    {
        string tab = m["tab"]?.GetValue<string>() ?? "";
        var answer = new JsonObject { ["type"] = "codeSavedAs", ["tab"] = tab };
        try
        {
            FileTools tools = BrowseTools(m);
            var roots = tools.Roots.ToList();
            string? folder = roots.Where(r => r.Write).Select(r => r.Root).FirstOrDefault() ?? roots.Select(r => r.Root).FirstOrDefault();
            string name = m["name"]?.GetValue<string>() ?? "";
            string? target = await host.AskSaveFileAsync(Lang.T("files.saveAs.title"), name, Path.GetExtension(name), folder);
            if (target == null) { answer["cancelled"] = true; Post(answer); return; }
            await File.WriteAllTextAsync(target, m["text"]?.GetValue<string>() ?? "", new System.Text.UTF8Encoding(false));
            answer["full"] = target;
            answer["name"] = Path.GetFileName(target);
            answer["path"] = tools.Shown(Path.GetFullPath(target));
        }
        catch (Exception ex) { AppLog.Error(ex); answer["error"] = ex.Message; }
        Post(answer);
    }

    /// <summary>„Im Ordner zeigen“ (Dateikarte): Windows markiert die Datei im Explorer, Linux öffnet den Ordner.</summary>
    private void RevealFile(JsonNode m)
    {
        try
        {
            string full = BrowseTools(m).FullPath(m["path"]?.GetValue<string>() ?? "");
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = false });
            else OpenFolder(Path.GetDirectoryName(full)!);
        }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice("Lässt sich nicht zeigen: " + ex.Message)); }
    }

    /// <summary>Bild für die fertige Ansicht von Markdown/AsciiDoc (relativer Pfad, schon zu „Ort/relativ“ aufgelöst).</summary>
    private void PostFileImage(JsonNode m)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        string? data = null;
        try
        {
            string full = BrowseTools(m).FullPath(path);
            JsonObject p = FilePreview.Build(full);
            if (p["kind"]?.GetValue<string>() == "image") data = p["data"]?.GetValue<string>();
            else if (Path.GetExtension(full).Equals(".svg", StringComparison.OrdinalIgnoreCase) && new FileInfo(full).Length < 5_000_000)
                data = "data:image/svg+xml;base64," + Convert.ToBase64String(File.ReadAllBytes(full));   // als <img>: Skripte darin laufen nicht
        }
        catch { }
        Post(new JsonObject { ["type"] = "fileImage", ["id"] = m["id"]?.GetValue<string>(), ["data"] = data });
    }

    /// <summary>Bild der Ansicht (Screenshot): in die Zwischenablage oder als PNG speichern.</summary>
    private async Task CaptureAsync(JsonNode m)
    {
        double Get(string key) => m[key]?.GetValue<double>() ?? 0;
        byte[]? png = await host.CapturePngAsync(Get("x"), Get("y"), Get("width"), Get("height"), Get("viewWidth"));
        if (png == null) { Post(ChatRunner.Notice(Lang.T("files.captureUnsupported"))); return; }
        string name = Path.GetFileNameWithoutExtension(m["name"]?.GetValue<string>() ?? Lang.T("files.view.rendered")) + ".png";
        if (m["mode"]?.GetValue<string>() == "save")
        {
            string? target = await host.AskSaveFileAsync(Lang.T("image.saveAs.title"), name, ".png");
            if (target == null) return;
            await File.WriteAllBytesAsync(target, png);
            Post(ChatRunner.Notice(Lang.T("files.saved", target)));
            return;
        }
        string temp = Path.Combine(Path.GetTempPath(), "local-ai-chat-capture.png");
        await File.WriteAllBytesAsync(temp, png);
        await host.CopyImageAsync(temp);
        Post(ChatRunner.Notice(Lang.T("files.captureCopied")));
    }

    // ---------------- Bilder-Ordner des PCs (Dateibereich → „Bilder“): über den Bild-MCP, klappt auch vom Notebook

    private static string ImageMime(string path) => FilePreview.MimeType(path) is var m && m.StartsWith("image/") ? m : "image/png";

    // ---------------- Prompt-Karten im Bilder-Reiter: Bildpaket (CardArt) und Figuren des PCs (über den Bild-MCP)

    private bool cardArtLoading;

    /// <summary>Stand des Bildpakets an die Oberfläche: fehlt, lädt oder bereit (mit Tag → Datei).</summary>
    private void PostCardArt()
    {
        JsonObject? files = cardArtLoading ? null : CardArt.Files();
        Post(new JsonObject
        {
            ["type"] = "cardArt", ["state"] = cardArtLoading ? "loading" : files == null ? "missing" : "ready",
            ["base"] = DataUrlPrefix + "cards/thumb/", ["files"] = files, ["credit"] = CardArt.Credit,
        });
    }

    private async Task DownloadCardArtAsync()
    {
        if (cardArtLoading) return;
        cardArtLoading = true;
        try
        {
            await CardArt.DownloadAsync((p, text) => Post(new JsonObject { ["type"] = "cardArt", ["state"] = "loading", ["progress"] = p, ["text"] = text }),
                                        CancellationToken.None);
            cardArtLoading = false;
            PostCardArt();
        }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            cardArtLoading = false;
            Post(new JsonObject { ["type"] = "cardArt", ["state"] = "missing", ["error"] = Lang.T("cards.art.error", ex.Message) });
        }
    }

    /// <summary>Figuren als Karten: erst die Liste, dann die Bilder einzeln (reference.png oder Vorschau von Civitai –
    /// der erste Abruf kann dauern).</summary>
    private async Task PostCardCharactersAsync()
    {
        JsonArray list;
        try { list = await mcp.CharactersAsync(CancellationToken.None); }
        catch (Exception ex) { AppLog.Error(ex); Post(new JsonObject { ["type"] = "cardCharacters", ["characters"] = new JsonArray(), ["error"] = McpError(ex) }); return; }
        JsonObject families;
        try { families = await mcp.RecipeFamiliesAsync(CancellationToken.None); } catch { families = new JsonObject(); }
        Post(new JsonObject { ["type"] = "cardCharacters", ["characters"] = list.DeepClone(), ["recipeFamilies"] = families });
        await PostCardImagesAsync("characters", list);
    }

    /// <summary>Extras (Zusatz-LoRAs) als Karten, Bilder wie bei den Figuren.</summary>
    private async Task PostCardExtrasAsync()
    {
        JsonArray list;
        try { list = await mcp.ExtrasAsync(CancellationToken.None); }
        catch (Exception ex) { AppLog.Error(ex); Post(new JsonObject { ["type"] = "cardExtras", ["extras"] = new JsonArray(), ["error"] = McpError(ex) }); return; }
        Post(new JsonObject { ["type"] = "cardExtras", ["extras"] = list.DeepClone() });
        await PostCardImagesAsync("extras", list);
    }

    private async Task PostCardImagesAsync(string kind, JsonArray list)
    {
        foreach (JsonNode? c in list)
        {
            if (c?["image"]?.GetValue<bool>() != true || c["name"]?.GetValue<string>() is not string name) continue;
            try
            {
                if (await mcp.CardImageAsync(kind, name, CancellationToken.None) is not { } img) continue;
                Post(new JsonObject
                {
                    ["type"] = "cardImage", ["kind"] = kind, ["name"] = name, ["nsfwLevel"] = img.NsfwLevel,
                    ["src"] = "data:image/jpeg;base64," + Convert.ToBase64String(img.Data),
                });
            }
            catch { }
        }
    }

    /// <summary>Private Zusatzkarten vom Bild-MCP (z. B. NSFW) – stehen bewusst nicht im eingebetteten Katalog.</summary>
    private async Task PostLocalCardsAsync()
    {
        try { Post(new JsonObject { ["type"] = "cardLocal", ["categories"] = await mcp.LocalCardsAsync(CancellationToken.None) }); }
        catch (Exception ex) { AppLog.Error(ex); Post(new JsonObject { ["type"] = "cardLocal", ["categories"] = new JsonArray(), ["error"] = McpError(ex) }); }
    }

    private async Task PostPcImagesAsync()
    {
        try { Post(new JsonObject { ["type"] = "pcImages", ["images"] = await mcp.ListImagesAsync(CancellationToken.None) }); }
        catch (Exception ex) { AppLog.Error(ex); Post(new JsonObject { ["type"] = "pcImages", ["images"] = new JsonArray(), ["error"] = McpError(ex) }); }
    }

    private static string McpError(Exception ex) => ex is HttpRequestException or TaskCanceledException
        ? Lang.T("images.mcpUnreachable", ex.Message) : ex.Message;

    private async Task PostPcThumbAsync(JsonNode m)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        string? data = null;
        try { data = "data:image/jpeg;base64," + Convert.ToBase64String(await mcp.ThumbAsync(path, CancellationToken.None)); }
        catch { }
        Post(new JsonObject { ["type"] = "pcThumb", ["id"] = m["id"]?.GetValue<string>(), ["data"] = data });
    }

    /// <summary>Bild groß in der Ansicht des Dateibereichs.</summary>
    private async Task OpenPcImageAsync(JsonNode m)
    {
        string path = m["path"]?.GetValue<string>() ?? "";
        try
        {
            byte[] data = await mcp.ImageAsync(path, CancellationToken.None);
            bool video = path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase);
            Post(new JsonObject
            {
                ["type"] = "file", ["source"] = "pcImage", ["path"] = path, ["name"] = path.Split('/')[^1], ["text"] = null,
                ["size"] = FileTools.Size(data.Length), ["writable"] = false,
                ["preview"] = new JsonObject
                {
                    ["kind"] = video ? "video" : "image", ["data"] = $"data:{(video ? "video/webm" : ImageMime(path))};base64,{Convert.ToBase64String(data)}",
                    ["modified"] = m["modified"]?.GetValue<string>(),
                },
            });
        }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice("Bild nicht geladen: " + McpError(ex))); }
    }

    /// <summary>Rechtsklick auf ein Bild: attach (Chat), input (Eingabebild „Bilder“), copy, save, delete.</summary>
    private async Task PcImageActionAsync(JsonNode m)
    {
        string path = m["path"]?.GetValue<string>() ?? "", action = m["action"]?.GetValue<string>() ?? "";
        string name = path.Split('/')[^1];
        // Mehrfachauswahl: paths statt path
        if (m["paths"] is JsonArray many)
        {
            await PcImagesActionAsync(many.Select(n => n?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToList(), action);
            return;
        }
        try
        {
            if (action == "delete")
            {
                await mcp.DeleteImageAsync(path, CancellationToken.None);
                Post(ChatRunner.Notice(Lang.T("pcImages.deleted", name)));
                RemoveFromGallery(new[] { path });
                await PostPcImagesAsync();
                return;
            }
            if (action is "attach" or "input" or "copy" && path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
            {
                Post(ChatRunner.Notice(Lang.T("pcImages.webm", name)));
                return;
            }
            byte[] data = await mcp.ImageAsync(path, CancellationToken.None);
            switch (action)
            {
                case "attach":
                case "input":
                    Post(new JsonObject
                    {
                        ["type"] = "attachment", ["target"] = action == "input" ? "image" : "chat", ["name"] = name,
                        ["mime"] = ImageMime(path), ["data"] = Convert.ToBase64String(data),
                    });
                    break;
                case "copy":
                {
                    string temp = Path.Combine(Path.GetTempPath(), "local-ai-chat-copy" + Path.GetExtension(name));
                    await File.WriteAllBytesAsync(temp, data);
                    await host.CopyImageAsync(temp);
                    Post(ChatRunner.Notice(Lang.T("image.copied")));
                    break;
                }
                case "save":
                {
                    string? target = await host.AskSaveFileAsync(Lang.T("image.saveAs.title"), name, Path.GetExtension(name));
                    if (target == null) return;
                    await File.WriteAllBytesAsync(target, data);
                    Post(ChatRunner.Notice(Lang.T("files.saved", target)));
                    break;
                }
            }
        }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice("Bild: " + McpError(ex))); }
    }

    /// <summary>Aktion für mehrere Bilder des PCs (Dateibereich → ComfyUI Bilder): anhängen, in einen Ordner speichern, löschen.</summary>
    private async Task PcImagesActionAsync(List<string> paths, string action)
    {
        if (paths.Count == 0) return;
        string? folder = null;
        if (action == "save" && (folder = await host.PickFolderAsync(Lang.T("image.saveIn.title"))) == null) return;
        int done = 0;
        var errors = new List<string>();
        var deleted = new List<string>();
        foreach (string path in paths)
        {
            string name = path.Split('/')[^1];
            try
            {
                switch (action)
                {
                    case "delete":
                        await mcp.DeleteImageAsync(path, CancellationToken.None);
                        deleted.Add(path);
                        break;
                    case "attach":
                    {
                        byte[] data = await mcp.ImageAsync(path, CancellationToken.None);
                        Post(new JsonObject
                        {
                            ["type"] = "attachment", ["target"] = "chat", ["name"] = name,
                            ["mime"] = ImageMime(path), ["data"] = Convert.ToBase64String(data),
                        });
                        break;
                    }
                    case "save":
                    {
                        byte[] data = await mcp.ImageAsync(path, CancellationToken.None);
                        await File.WriteAllBytesAsync(FreeFileName(Path.Combine(folder!, name)), data);
                        break;
                    }
                    default: return;
                }
                done++;
            }
            catch (Exception ex) { AppLog.Error(ex); errors.Add(name + ": " + McpError(ex)); }
        }
        string summary = action switch
        {
            "delete" => Lang.T("pcImages.deletedMany", done),
            "save" => Lang.T("image.savedMany", done, folder),
            _ => Lang.T("image.attachedMany", done),
        };
        Post(ChatRunner.Notice(errors.Count == 0 ? summary : summary + " " + Lang.T("common.error", string.Join("; ", errors))));
        if (action == "delete")
        {
            RemoveFromGallery(deleted);
            await PostPcImagesAsync();
        }
    }

    /// <summary>Freier Dateiname: „bild.png“, sonst „bild (2).png“, „bild (3).png“ …</summary>
    private static string FreeFileName(string path)
    {
        if (!File.Exists(path)) return path;
        string folder = Path.GetDirectoryName(path)!, stem = Path.GetFileNameWithoutExtension(path), extension = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(folder, $"{stem} ({i}){extension}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    /// <summary>Anhang ansehen: Textdateien im Dateibereich, andere mit dem Standardprogramm.</summary>
    private void OpenAttachment(JsonNode m)
    {
        string url = m["url"]?.GetValue<string>() ?? "";
        if (!url.StartsWith(DataUrlPrefix, StringComparison.Ordinal)) return;
        string root = Path.GetFullPath(History.ChatsFolder);
        string full = Path.GetFullPath(Path.Combine(Settings.DataFolder, Uri.UnescapeDataString(url[DataUrlPrefix.Length..])));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return;
        string? text = FileTools.ReadText(full, out long size);
        if (text != null && text.Length > FileTools.MaxPreviewChars) text = null;
        JsonObject? preview = text == null ? FilePreview.Build(full) : null;
        if (text != null || preview?["kind"]?.GetValue<string>() != "other")
            Post(new JsonObject
            {
                ["type"] = "file", ["source"] = "attachment", ["path"] = url, ["name"] = m["name"]?.GetValue<string>() ?? Path.GetFileName(full),
                ["text"] = text, ["size"] = FileTools.Size(size), ["writable"] = false, ["preview"] = preview,
            });
        else
            try { StartWithDefaultProgram(full); }
            catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice("Anhang lässt sich nicht öffnen: " + ex.Message)); }
    }

    // ------------------------------------------------------------------ Agenten, Ordner, Projekte, Gedächtnis

    // ---------------- Git: Reiter „Git“ im Dateibereich (Aktionen des Nutzers) und Konten in den Einstellungen

    /// <summary>Regeln für verbotene Befehle an die Oberfläche (Reiter „Sicherheit“).</summary>
    private void PostGuardRules()
    {
        var builtIn = new JsonArray();
        foreach (var r in CommandGuard.BuiltIn)
            builtIn.Add(new JsonObject
            {
                ["id"] = r.Id, ["group"] = r.Group, ["text"] = Lang.T("guard.rule." + r.Id), ["pattern"] = r.Pattern.ToString(),
                ["enabled"] = !settings.DisabledCommandRules.Contains(r.Id, StringComparer.OrdinalIgnoreCase),
            });
        var custom = new JsonArray();
        foreach (var c in settings.CustomCommandRules)
            custom.Add(new JsonObject { ["pattern"] = c.Pattern, ["enabled"] = c.Enabled, ["valid"] = CommandGuard.Compile(c.Pattern) != null });
        Post(new JsonObject { ["type"] = "guardRules", ["builtIn"] = builtIn, ["custom"] = custom });
    }

    private void PostGitAccounts() => Post(new JsonObject
    {
        ["type"] = "gitAccounts",
        ["available"] = GitClient.Available,
        ["list"] = new JsonArray(settings.GitAccounts.Select(a => (JsonNode)new JsonObject
        {
            ["id"] = a.Id, ["name"] = a.Name, ["host"] = a.Host, ["owner"] = a.Owner, ["userName"] = a.UserName,
            ["authorName"] = a.AuthorName, ["email"] = a.Email, ["sshKey"] = a.SshKey,
        }).ToArray()),
    });

    /// <summary>Konto speichern; ein mitgeschicktes Token geht nur in den Anmeldespeicher von Git.</summary>
    private async Task SaveGitAccountAsync(JsonNode m)
    {
        JsonNode e = m["account"]!;
        string Get(string k) => (e[k]?.GetValue<string>() ?? "").Trim();
        string host = GitClient.NormalizeHost(Get("host"));
        if (host.Length == 0) { Post(ChatRunner.Notice(Lang.T("git.account.hostNeeded"))); return; }
        string? id = e["id"]?.GetValue<string>();
        GitAccount a = settings.GitAccounts.FirstOrDefault(x => x.Id == id) ?? new GitAccount();
        a.Name = Get("name").Length > 0 ? Get("name") : host + (Get("owner").Length > 0 ? "/" + Get("owner") : "");
        a.Host = host; a.Owner = Get("owner"); a.UserName = Get("userName"); a.AuthorName = Get("authorName"); a.Email = Get("email"); a.SshKey = Get("sshKey");
        if (!settings.GitAccounts.Contains(a)) settings.GitAccounts.Add(a);
        settings.Save();
        string token = m["token"]?.GetValue<string>() ?? "";
        if (token.Trim().Length > 0)
        {
            try { await GitClient.StoreTokenAsync(a, token, CancellationToken.None); Post(new JsonObject { ["type"] = "toast", ["text"] = Lang.T("git.account.tokenStored") }); }
            catch (Exception ex) { Post(new JsonObject { ["type"] = "toast", ["error"] = true, ["text"] = Lang.T("git.account.tokenFailed", ex.Message) }); }
        }
        PostGitAccounts();
    }

    /// <summary>Repos in den Ordnern des Chats (Ort selbst und Unterordner bis Tiefe 2).</summary>
    private void PostGitRepos(JsonNode m)
    {
        var list = new JsonArray();
        string? error = GitClient.Available ? null : Lang.T("git.notInstalled");
        try
        {
            FileTools tools = BrowseTools(m);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (error == null)
                foreach (var (_, root, _) in tools.Roots)
                    foreach (string repo in GitClient.FindRepos(root))
                        if (seen.Add(repo) && tools.Shown(repo) is string shown) list.Add(shown);
        }
        catch (Exception ex) { AppLog.Error(ex); error = ex.Message; }
        Post(new JsonObject { ["type"] = "gitRepos", ["list"] = list, ["error"] = error });
    }

    /// <summary>Repo zum Pfad der Oberfläche; die Wurzel muss in einem freigegebenen Ort liegen.</summary>
    private string GitRepo(JsonNode m)
    {
        string path = m["repo"]?.GetValue<string>() ?? "";
        var (full, _, root) = BrowseTools(m).GitFolder(path);
        string top = GitClient.TopLevel(full) ?? throw new Exception(Lang.T("git.noRepo", path));
        if (!top.Equals(root, StringComparison.OrdinalIgnoreCase) && !top.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new Exception(Lang.T("git.repoOutside", path));
        return top;
    }

    /// <summary>Knopf „Repo vertrauen“: nur der Nutzer, nie die KI. Gilt nur in diesem Programm.</summary>
    private async Task TrustRepoAsync(JsonNode m)
    {
        try
        {
            string repo = GitRepo(m);
            if (!settings.TrustedRepos.Contains(repo, StringComparer.OrdinalIgnoreCase)) { settings.TrustedRepos.Add(repo); settings.Save(); }
        }
        catch (Exception ex) { AppLog.Error(ex); Post(new JsonObject { ["type"] = "toast", ["error"] = true, ["text"] = ex.Message }); }
        await PostGitStateAsync(m);
    }

    private async Task PostGitStateAsync(JsonNode m)
    {
        string repoPath = m["repo"]?.GetValue<string>() ?? "";
        var o = new JsonObject { ["type"] = "gitState", ["repo"] = repoPath };
        try
        {
            string repo = GitRepo(m);
            GitStatus s = await GitClient.StatusAsync(repo, CancellationToken.None);
            List<GitCommit> log = await GitClient.LogAsync(repo, 200, null, CancellationToken.None);
            HashSet<string> unpushed = await GitClient.UnpushedAsync(repo, CancellationToken.None);
            string? url = await GitClient.RemoteUrlAsync(repo, CancellationToken.None);
            GitAccount? account = GitClient.AccountFor(url, settings.GitAccounts);
            o["branch"] = s.Branch; o["upstream"] = s.Upstream; o["ahead"] = s.Ahead; o["behind"] = s.Behind; o["noCommits"] = s.NoCommits;
            o["remote"] = url; o["account"] = account?.Name;
            o["files"] = new JsonArray(s.Files.Select(f => (JsonNode)new JsonObject
            {
                ["path"] = f.Path, ["oldPath"] = f.OldPath, ["index"] = f.Index.ToString(), ["work"] = f.Work.ToString(),
                ["staged"] = f.Staged, ["changed"] = f.Changed, ["untracked"] = f.Untracked,
            }).ToArray());
            o["log"] = new JsonArray(log.Select(c => (JsonNode)new JsonObject
            {
                ["hash"] = c.Hash, ["short"] = c.Short, ["author"] = c.Author, ["date"] = c.Date, ["subject"] = c.Subject, ["unpushed"] = unpushed.Contains(c.Hash),
            }).ToArray());
        }
        catch (GitUntrustedException ex) { o["error"] = ex.Message; o["untrusted"] = true; }   // Oberfläche zeigt „Repo vertrauen“
        catch (Exception ex) { AppLog.Error(ex); o["error"] = ex.Message; }
        Post(o);
    }

    /// <summary>Änderung einer Datei (letzter Commit ↔ Arbeitskopie) als „Änderung“ für den Dateibereich.</summary>
    private async Task PostGitFileDiffAsync(JsonNode m)
    {
        try
        {
            string repo = GitRepo(m);
            string path = GitClient.CheckPath(repo, m["path"]?.GetValue<string>() ?? "");
            string? oldPath = m["oldPath"]?.GetValue<string>() is { Length: > 0 } op ? GitClient.CheckPath(repo, op) : null;
            string? before = await GitClient.HeadContentAsync(repo, oldPath ?? path, CancellationToken.None);
            string full = Path.Combine(repo, path);
            string? after = File.Exists(full) && new FileInfo(full).Length <= FileTools.MaxPreviewChars ? await File.ReadAllTextAsync(full) : null;
            if (after != null && after.Contains('\0')) after = null;
            bool exists = File.Exists(full);
            string kind = !exists ? "delete" : before == null ? "create" : "write";
            Post(new JsonObject
            {
                ["type"] = "gitFileDiff", ["repo"] = m["repo"]?.GetValue<string>(),
                ["change"] = new JsonObject
                {
                    ["id"] = "git:" + path, ["kind"] = kind, ["path"] = (m["repo"]?.GetValue<string>() ?? "") + "/" + path, ["before"] = before,
                    ["after"] = after?.Replace("\r\n", "\n"), ["detail"] = oldPath != null ? Lang.T("git.renamedFrom", oldPath) : null,
                },
            });
        }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice(ex.Message)); }
    }

    private async Task PostGitShowAsync(JsonNode m)
    {
        try
        {
            string text = await GitClient.ShowAsync(GitRepo(m), m["hash"]?.GetValue<string>() ?? "", CancellationToken.None);
            Post(new JsonObject { ["type"] = "gitShow", ["hash"] = m["hash"]?.GetValue<string>(), ["subject"] = m["subject"]?.GetValue<string>(), ["text"] = text });
        }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice(ex.Message)); }
    }

    /// <summary>Code-Ansicht: alle Dateien eines Commits mit Vorher/Nachher (je eigener Reiter). Höchstens 40 Dateien.</summary>
    private async Task PostGitCommitFilesAsync(JsonNode m)
    {
        const int maxFiles = 40;
        string hash = m["hash"]?.GetValue<string>() ?? "";
        var o = new JsonObject { ["type"] = "gitCommitFiles", ["repo"] = m["repo"]?.GetValue<string>(), ["hash"] = hash, ["subject"] = m["subject"]?.GetValue<string>() };
        try
        {
            string repo = GitRepo(m);
            var all = await GitClient.CommitFilesAsync(repo, hash, CancellationToken.None);
            var list = new JsonArray();
            foreach (var (status, path, oldPath) in all.Take(maxFiles))
            {
                string? before = status == 'A' ? null : await GitClient.ContentAtAsync(repo, hash + "^", oldPath ?? path, CancellationToken.None);
                string? after = status == 'D' ? null : await GitClient.ContentAtAsync(repo, hash, path, CancellationToken.None);
                bool binary = (status != 'A' && before == null) || (status != 'D' && after == null)
                              || (before?.Length ?? 0) > FileTools.MaxPreviewChars || (after?.Length ?? 0) > FileTools.MaxPreviewChars;
                list.Add(new JsonObject
                {
                    ["status"] = status.ToString(), ["path"] = path, ["oldPath"] = oldPath, ["binary"] = binary,
                    ["before"] = binary ? null : before?.Replace("\r\n", "\n"), ["after"] = binary ? null : after?.Replace("\r\n", "\n"),
                });
            }
            o["files"] = list; o["total"] = all.Count;
        }
        catch (Exception ex) { AppLog.Error(ex); o["error"] = ex.Message; }
        Post(o);
    }

    /// <summary>Stagen, Verwerfen, Commit, Fetch/Pull/Push aus dem Reiter „Git“; danach neuer Stand.</summary>
    private async Task GitActionAsync(JsonNode m, string type)
    {
        string action = type == "gitRemote" ? m["action"]?.GetValue<string>() ?? "" : type;
        Post(new JsonObject { ["type"] = "gitBusy", ["busy"] = true, ["action"] = action });
        try
        {
            string repo = GitRepo(m);
            GitResult? r = null;
            switch (type)
            {
                case "gitStage":
                {
                    var paths = (m["paths"] as JsonArray)?.Select(p => p?.GetValue<string>() ?? "").Where(p => p.Length > 0).ToList() ?? new();
                    if (paths.Count > 0)
                        r = m["stage"]?.GetValue<bool>() == true ? await GitClient.StageAsync(repo, paths, CancellationToken.None)
                                                                : await GitClient.UnstageAsync(repo, paths, CancellationToken.None);
                    break;
                }
                case "gitDiscard":
                {
                    string path = m["path"]?.GetValue<string>() ?? "";
                    GitStatus s = await GitClient.StatusAsync(repo, CancellationToken.None);
                    GitFile f = s.Files.FirstOrDefault(x => x.Path == path) ?? throw new Exception(Lang.T("files.notFoundAny", path));
                    await GitClient.DiscardAsync(repo, f, CancellationToken.None);
                    break;
                }
                case "gitCommit":
                {
                    GitAccount? account = await GitClient.AccountForRepoAsync(repo, settings.GitAccounts, CancellationToken.None);
                    r = await GitClient.CommitAsync(repo, m["message"]?.GetValue<string>() ?? "", account, CancellationToken.None);
                    if (r.Ok) Post(new JsonObject { ["type"] = "gitCommitted" });
                    break;
                }
                default:
                {
                    GitAccount? account = await GitClient.AccountForRepoAsync(repo, settings.GitAccounts, CancellationToken.None);
                    r = action switch
                    {
                        "fetch" => await GitClient.FetchAsync(repo, account, true, CancellationToken.None),
                        "pull" => await GitClient.PullAsync(repo, account, true, CancellationToken.None),
                        "push" => await GitClient.PushAsync(repo, account, true, CancellationToken.None),
                        _ => null,
                    };
                    if (r?.Ok == true) Post(new JsonObject { ["type"] = "toast", ["text"] = Lang.T("git.remote." + action + ".done") });
                    break;
                }
            }
            if (r is { Ok: false }) Post(new JsonObject { ["type"] = "toast", ["error"] = true, ["text"] = r.Message.Length > 0 ? r.Message : Lang.T("git.failed") });
        }
        catch (Exception ex) { AppLog.Error(ex); Post(new JsonObject { ["type"] = "toast", ["error"] = true, ["text"] = ex.Message }); }
        finally { Post(new JsonObject { ["type"] = "gitBusy", ["busy"] = false, ["action"] = action }); }
        await PostGitStateAsync(m);
    }

    /// <summary>Passphrase eines SSH-Schlüssels in der Oberfläche abfragen (Fenster mit Passwortfeld); null = abgebrochen.</summary>
    private async Task<string?> AskPassphraseAsync(string keyPath)
    {
        string id = Guid.NewGuid().ToString("N");
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        passphrases[id] = answer;
        Post(new JsonObject { ["type"] = "sshPassphrase", ["id"] = id, ["key"] = keyPath });
        try { return await answer.Task.WaitAsync(TimeSpan.FromMinutes(10)); }
        catch (TimeoutException) { passphrases.TryRemove(id, out _); return null; }
    }

    private void PostLocations() => Post(new JsonObject
    {
        ["type"] = "locations",
        ["list"] = new JsonArray(settings.Locations.Select(l => (JsonNode)new JsonObject
        {
            ["id"] = l.Id, ["name"] = l.Name, ["path"] = l.Path, ["exists"] = Directory.Exists(l.Path),
        }).ToArray()),
    });

    /// <summary>Ort speichern; der Name ist der Anfang der Pfade für die KI (ohne / und \, eindeutig).</summary>
    private void SaveLocation(JsonNode e)
    {
        string path = (e["path"]?.GetValue<string>() ?? "").Trim();
        if (path.Length == 0 || !Directory.Exists(path)) { Post(ChatRunner.Notice(Lang.T("folders.notFound", path))); return; }
        string name = string.Concat((e["name"]?.GetValue<string>() ?? "").Trim().Select(c => c is '/' or '\\' or ':' ? '_' : c));
        if (name.Length == 0) name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } n ? n : Lang.T("imageProps.folder");
        string? id = e["id"]?.GetValue<string>();
        Location l = settings.Locations.FirstOrDefault(x => x.Id == id) ?? new Location();
        string unique = name;
        // „Wissen“ und „Projekt“ sind für den Wissensordner des Bereichs und den Projektordner vergeben
        bool Taken(string n) => n.Equals(Lang.T("location.knowledge"), StringComparison.OrdinalIgnoreCase)
                              || n.Equals(Central.ProjectName, StringComparison.OrdinalIgnoreCase)
                              || ChatRunner.ReservedNames.Contains(n, StringComparer.OrdinalIgnoreCase)
                                || settings.Locations.Any(x => x != l && x.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
        for (int i = 2; Taken(unique); i++) unique = $"{name} {i}";
        l.Name = unique;
        l.Path = path;
        if (!settings.Locations.Contains(l)) settings.Locations.Add(l);
        settings.Save();
        PostLocations();
    }

    private static JsonObject GitRightsJson(GitRights g) => new() { ["read"] = g.Read, ["commit"] = g.Commit, ["push"] = g.Push };

    private static GitRights GitRightsFrom(JsonObject o)
    {
        var g = new GitRights();
        if (o["read"] is JsonValue r && r.TryGetValue(out bool read)) g.Read = read;
        g.Commit = GitRights.Normalize(o["commit"]?.GetValue<string>(), g.Commit);
        g.Push = GitRights.Normalize(o["push"]?.GetValue<string>(), g.Push);
        return g;
    }

    private static JsonArray FoldersJson(IEnumerable<FolderGrant> folders) =>
        new(folders.Select(f => (JsonNode)new JsonObject { ["locationId"] = f.LocationId, ["write"] = f.Write }).ToArray());

    private void PostProjects() => Post(new JsonObject
    {
        ["type"] = "projects",
        ["vscode"] = VsCode.Exe != null,
        ["list"] = new JsonArray(Projects.List().Select(p => (JsonNode)new JsonObject
        {
            ["id"] = p.Id, ["name"] = p.Name, ["path"] = p.Path, ["hub"] = p.HubOrDefault, ["icon"] = p.Icon, ["folders"] = FoldersJson(p.Folders),
            ["git"] = Projects.RootOf(p) is string top ? GitClient.TopLevel(top) : null,
            ["exists"] = Projects.RootOf(p) != null, ["hasEntry"] = Projects.RootOf(p) is string root && Central.EntryPath(root) != null,
        }).ToArray()),
    });

    private void SaveProject(JsonNode e)
    {
        string path = (e["path"]?.GetValue<string>() ?? "").Trim();
        // Ordner neu oder vorhanden (Nutzer 18.12.2026): ein neuer wird angelegt, wenn sein übergeordneter Ordner existiert
        try { if (path.Length > 0 && !Directory.Exists(path) && Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(path)))) Directory.CreateDirectory(path); }
        catch (Exception ex) { AppLog.Error(ex); }
        if (path.Length == 0 || !Directory.Exists(path)) { Post(ChatRunner.Notice(Lang.T("project.notFound", path))); return; }
        Project p = Projects.Load(e["id"]?.GetValue<string>()) ?? new Project();
        if (e["icon"]?.GetValue<string>() is { Length: > 0 } icon) p.Icon = icon;
        p.Path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        p.Name = (e["name"]?.GetValue<string>() ?? "").Trim() is { Length: > 0 } name ? name
               : Path.GetFileName(p.Path) is { Length: > 0 } folderName ? folderName : Lang.T("project.title");
        // Bereich: die Chats des Projekts wechseln mit (Rückfrage bei „Nur lokale KI“ stellt die Oberfläche)
        p.Hub = Central.Normalize(e["hub"]?.GetValue<string>());
        p.Folders = (e["folders"] as JsonArray ?? new JsonArray())
            .Select(f => new FolderGrant { LocationId = f?["locationId"]?.GetValue<string>() ?? "", Write = f?["write"]?.GetValue<bool>() == true })
            .Where(f => settings.Locations.Any(l => l.Id == f.LocationId)).ToList();
        Projects.Save(p);
        PostProjects();
        Post(new JsonObject { ["type"] = "projectSaved", ["id"] = p.Id });
    }

    /// <summary>
    /// Bereiche für die Oberfläche: Name, Symbol, eingestellter Pfad, tatsächlicher Ordner, ob es ihn und die AGENTS.md gibt,
    /// Modelle und Gedächtnis.
    /// </summary>
    private void PostCentral()
    {
        Post(new JsonObject
        {
            ["type"] = "central",
            ["areas"] = new JsonArray(Areas.List().Select(a =>
            {
                string root = Central.Root(settings, a.Id)!;
                return (JsonNode)new JsonObject
                {
                    ["id"] = a.Id, ["name"] = a.Name, ["icon"] = a.Icon, ["folder"] = a.Path, ["root"] = root, ["isDefault"] = a.Path.Trim().Length == 0,
                    ["exists"] = Directory.Exists(root), ["hasEntry"] = Central.EntryPath(root) != null,
                    ["external"] = a.External, ["memoryAuto"] = a.MemoryAuto,
                    ["git"] = Directory.Exists(root) ? GitClient.TopLevel(root) : null,
                };
            }).ToArray()),
            ["sharedSkillsFolder"] = settings.SharedSkillsFolder, ["sharedSkillsRoot"] = Central.SharedSkillsRoot(settings),
        });
    }

    /// <summary>Bereich anlegen (ohne id) oder ändern: Name, Symbol, Ordner für das Wissen, Modelle, Gedächtnis.</summary>
    private void SaveArea(JsonNode e)
    {
        string name = (e["name"]?.GetValue<string>() ?? "").Trim();
        if (name.Length == 0) { Post(new JsonObject { ["type"] = "toast", ["error"] = true, ["text"] = Lang.T("area.needName") }); return; }
        string? id = e["id"]?.GetValue<string>();
        Area a = Areas.Find(id) ?? new Area();
        a.Name = name;
        if (e["icon"]?.GetValue<string>() is { Length: > 0 } icon) a.Icon = icon;
        a.Path = (e["path"]?.GetValue<string>() ?? "").Trim();
        a.External = e["external"]?.GetValue<bool>() == true;
        a.MemoryAuto = e["memoryAuto"]?.GetValue<bool>() == true;
        Areas.Save(a, settings.Locations.Select(l => l.Name));
        // Ordner gleich anlegen (vorhandene Struktur bleibt; fehlende AGENTS.md bietet die KI im ersten Chat an)
        try { if (Central.Root(settings, a.Id) is string root) Directory.CreateDirectory(root); } catch (Exception ex) { AppLog.Error(ex); }
        PostCentral();
        PostSkills();
        PostChatList();
        if (chat != null) PostChatHub(chat);
        Post(new JsonObject { ["type"] = "areaSaved", ["id"] = a.Id });
    }

    /// <summary>
    /// Bereich samt seinen Chats und Projekten löschen (Nutzer 18.12.2026, Bestätigung mit dem Namen in der Oberfläche):
    /// Verläufe, Anhänge und Ausgabe im Datenordner (History.Delete) und die Einträge der Projekte. Wissensordner,
    /// Projektordner und freigegebene Ordner werden nie angefasst.
    /// </summary>
    private void DeleteArea(string id)
    {
        if (Areas.Find(id) == null) return;
        var projectIds = Projects.List().Where(p => p.Hub == id).Select(p => p.Id).ToHashSet();
        bool openAffected = chat != null && (projectIds.Contains(chat.ProjectId ?? "") || (chat.ProjectId == null && chat.Hub == id));
        if (running != null && openAffected) { Post(ChatRunner.Notice(Lang.T("chat.waitForAnswer"))); return; }
        int count = 0;
        foreach (ChatSummary c in History.List().Where(c => c.ProjectId != null && projectIds.Contains(c.ProjectId) || c.ProjectId == null && c.Hub == id))
        {
            History.Delete(c.Id);
            count++;
        }
        foreach (string p in projectIds) Projects.Delete(p);
        Areas.Delete(id);
        if (openAffected) NewChat();
        PostCentral();
        PostSkills();
        PostProjects();
        PostChatList();
        Post(new JsonObject { ["type"] = "toast", ["text"] = Lang.T("area.deleted", count, projectIds.Count) });
    }

    private void PostSkills() => Post(new JsonObject
    {
        ["type"] = "skills",
        ["folders"] = new JsonObject
        {
            [Skills.Shared] = Skills.Folder(settings, Skills.Shared),
        },
        ["list"] = new JsonArray(Skills.All(settings).Select(k => (JsonNode)new JsonObject
        {
            ["id"] = k.Id, ["name"] = k.Name, ["description"] = k.Description, ["body"] = k.Body,
            ["source"] = k.Source, ["scope"] = k.Scope, ["editable"] = k.Editable, ["folderPath"] = k.Folder,
            ["enabled"] = !settings.DisabledSkills.Contains(k.Id),
            ["files"] = k.Folder.Length == 0 ? 0 : Directory.EnumerateFiles(k.Folder, "*", SearchOption.AllDirectories).Count() - 1,
        }).ToArray()),
    });

    // ------------------------------------------------------------------ Chats

    /// <summary>
    /// Bereich eines Chats ohne Projekt ändern (Auswahl in der Eingabeleiste, Ziehen auf einen Abschnitt der Seitenleiste);
    /// gespeicherte Chats werden gleich gespeichert. Die Rückfrage bei „Nur lokale KI“ stellt die Oberfläche.
    /// </summary>
    private void SetChatHub(string? id, string? value)
    {
        Conversation? c = id == null ? null : chat?.Id == id ? chat : History.Load(id);
        if (c == null || c.ProjectId != null) return;
        string hub = Central.Normalize(value);
        if (hub == Central.Normalize(c.Hub)) return;
        if (c == chat && running != null)
        {
            Post(new JsonObject { ["type"] = "toast", ["error"] = true, ["text"] = Lang.T("chat.waitForAnswer") });
            if (c == chat) PostChatHub(c);
            return;
        }
        c.Hub = hub;
        if (c.Messages.Count > 0) { History.Save(c, touch: false); PostChatList(); }
        if (c == chat) PostChatHub(c);
    }

    /// <summary>Projekt und Bereich des offenen Chats an die Oberfläche (Auswahl neben „Helfer“).</summary>
    private void PostChatHub(Conversation c)
    {
        Project? p = Projects.Load(c.ProjectId);
        Post(new JsonObject { ["type"] = "chatProject", ["id"] = c.Id, ["projectId"] = p?.Id, ["hub"] = Central.HubOf(c, p), ["locked"] = Central.IsLocked(c, p) });
    }

    /// <summary>Neuer Chat, ggf. im Projekt: dessen Bereich und Ordner-Vorgaben gelten. Ohne Projekt anonym, außer hub sagt anderes.</summary>
    private void NewChat(string? projectId = null, string? hub = null)
    {
        if (running != null) return;
        Project? p = Projects.Load(projectId);
        chat = new Conversation
        {
            ProjectId = p?.Id,
            Hub = p?.HubOrDefault ?? Central.Normalize(hub),
            Folders = p?.Folders.Select(f => new FolderGrant { LocationId = f.LocationId, Write = f.Write }).ToList() ?? new(),
        };
        PostChat();
    }

    private void PostChat()
    {
        if (chat == null) return;
        Post(new JsonObject
        {
            ["type"] = "chat", ["id"] = chat.Id, ["title"] = chat.Title, ["model"] = chat.Model,
            ["projectId"] = Projects.Load(chat.ProjectId)?.Id,
            ["hub"] = Central.HubOf(chat, Projects.Load(chat.ProjectId)), ["hubLocked"] = Central.IsLocked(chat, Projects.Load(chat.ProjectId)),
            ["folders"] = FoldersJson(chat.Folders), ["mode"] = chat.Mode, ["commands"] = chat.Commands, ["git"] = GitRightsJson(chat.Git),
            ["changes"] = new JsonArray(chat.Changes.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id, ["kind"] = c.Kind, ["path"] = c.Path, ["target"] = c.Target, ["time"] = c.Time.ToString("o"),
                ["reverted"] = c.Reverted,
            }).ToArray()),
            ["messages"] = new JsonArray(chat.Messages.Select((n, i) => (JsonNode)ChatRunner.ToJson(n, i)).ToArray()),
        });
        // Füllstand fragt die Oberfläche danach selbst ab („contextFor“), für das dort gewählte Modell
    }

    /// <summary>
    /// Füllstand samt Maximum für das gewählte Modell: sofort beim Öffnen eines Chats und beim Modellwechsel, nicht erst
    /// nach der nächsten Antwort. Ein nicht geladenes Modell wird dafür nicht geladen (gemerkter Wert).
    /// </summary>
    private async Task PostContextAsync(string? modelId)
    {
        Conversation? shown = chat;
        if (shown == null) return;
        try
        {
            JsonObject json = ChatRunner.ContextJson(shown);
            modelId ??= settings.LastModel;
            if (models.FirstOrDefault(x => x.Id == modelId) is ModelInfo model)
            {
                int? size = model.Context;
                if (!model.External)
                {
                    size = await llm.GetContextAsync(model.Id, CancellationToken.None);
                    if (size is int n && settings.ContextSizes.GetValueOrDefault(model.Id) != n)
                    {
                        settings.ContextSizes[model.Id] = n;
                        settings.Save();
                    }
                    else if (size == null && settings.ContextSizes.TryGetValue(model.Id, out int known)) size = known;
                }
                json["size"] = size;   // unbekannt = leer, nie der Wert eines früher genutzten Modells
            }
            if (chat == shown) Post(json);
        }
        catch (Exception ex) { AppLog.Error(ex); }
    }

    private void PostChatList()
    {
        // IDs früherer Projekte (vor dem Umbau) passen zu keinem Projekt: diese Chats stehen in der normalen Liste
        var projectIds = Projects.List().Select(p => p.Id).ToHashSet();
        Post(new JsonObject
        {
            ["type"] = "chats",
            ["list"] = new JsonArray(History.List().Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id, ["title"] = c.Title, ["modified"] = c.Modified.ToString("o"),
                ["projectId"] = c.ProjectId != null && projectIds.Contains(c.ProjectId) ? c.ProjectId : null,
                ["hub"] = Central.Normalize(c.Hub),
            }).ToArray()),
        });
    }

    private enum SendMode { Send, Regenerate, Edit }

    /// <summary>
    /// Send: neue Nachricht. Regenerate: letzte Antwort verwerfen, gleiche Nachricht erneut.
    /// Edit: Text der letzten eigenen Nachricht ersetzen (Anhänge bleiben), alles danach verwerfen, erneut senden.
    /// </summary>
    private async Task SendAsync(JsonNode m, SendMode mode)
    {
        if (running != null || chat == null) return;
        string modelId = m["model"]?.GetValue<string>() ?? "";
        ModelInfo? model = models.FirstOrDefault(x => x.Id == modelId);
        if (model == null) { Post(ChatRunner.Notice(Lang.T("chat.chooseModel"))); return; }
        settings.LastModel = model.Id;
        RunOptions options = BuildOptions(m, model);
        if (!ModelAllowed(model, options.Hub)) return;
        Conversation runChat = chat;

        running = new CancellationTokenSource();
        var runner = new ChatRunner(llm, mcp, settings, Post);
        bool answered = false;
        try
        {
            if (mode != SendMode.Send)
            {
                // letzte Antwort (samt Werkzeug-Runden und Bildern) verwerfen, bis zur letzten Nachricht des Nutzers
                int last = chat.Messages.FindLastIndex(n => n.Role == "user");
                if (last < 0) return;
                chat.Messages.RemoveRange(last + 1, chat.Messages.Count - last - 1);
                if (mode == SendMode.Edit)
                {
                    Message n = chat.Messages[last];
                    n.Text = m["text"]?.GetValue<string>() ?? "";
                    // erste Frage geändert: vorläufiger Titel, nach der Antwort neu von der KI (außer selbst umbenannt)
                    if (chat.Messages.Count(x => x.Role == "user") == 1 && chat.TitleSource != "user") { chat.Title = ChatRunner.TitleFrom(n); chat.TitleSource = null; }
                }
                History.Save(chat);
                PostChat();
                PostChatList();
            }
            else
            {
                var attachments = new List<NewAttachment>();
                foreach (JsonNode? a in m["attachments"]?.AsArray() ?? new JsonArray())
                    attachments.Add(new NewAttachment(a!["name"]!.GetValue<string>(), a["mime"]?.GetValue<string>() ?? "application/octet-stream",
                                                      AttachmentData(a, m),
                                                      // Einzelbilder einer Animation, falls die Oberfläche sie zerlegen konnte
                                                      a["frames"] is JsonArray fr && fr.Count > 0
                                                          ? fr.Select(f => new NewFrame(Convert.FromBase64String(f!["data"]!.GetValue<string>()),
                                                                                         f["t"]?.GetValue<double>())).ToList()
                                                          : null,
                                                      a["duration"]?.GetValue<double>(),
                                                      a["webm"]?.GetValue<string>() is { Length: > 0 } webm ? Convert.FromBase64String(webm) : null));
                Message n = await runner.AddUserMessageAsync(chat, m["text"]?.GetValue<string>() ?? "", attachments, running.Token);
                // Rückgängig gemachte Arbeitsschritte: die KI erfährt es mit dieser Nachricht (Entscheidung des Nutzers 19.12.2026)
                lock (chat)
                {
                    if (chat.PendingNotes.Count > 0) { n.Note = Lang.T("change.revert.note") + "\n" + string.Join("\n", chat.PendingNotes.Select(x => "- " + x)); chat.PendingNotes.Clear(); }
                }
                Post(new JsonObject { ["type"] = "user", ["message"] = ChatRunner.ToJson(n, chat.Messages.Count - 1), ["title"] = chat.Title, ["id"] = chat.Id });
                History.Save(chat);
                PostChatList();
            }
            await runner.RespondAsync(chat, model, options, running.Token);
            answered = true;
        }
        catch (OperationCanceledException) { Post(ChatRunner.Notice(Lang.T("common.cancelled"))); }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            chat.Messages.Add(new Message { Role = "assistant", Text = "**" + Lang.T("common.errorLabel") + "** " + ErrorText(ex), Error = true });
            Post(new JsonObject { ["type"] = "responseEnd", ["message"] = ChatRunner.ToJson(chat.Messages[^1], chat.Messages.Count - 1) });
        }
        finally
        {
            foreach (var waiting in confirmations.Values) waiting.TrySetResult(false);
            confirmations.Clear();
            running.Dispose();
            running = null;
            if (chat.Messages.Count > 0) History.Save(chat);
            Post(new JsonObject { ["type"] = "done" });
            PostChatList();
            if (answered) _ = TitleAsync(runChat, model);   // im Hintergrund, der Chat ist schon wieder frei
        }
    }

    /// <summary>Bereich „Nur lokale KI“: externe Modelle werden nicht gefragt (Hinweis statt Anfrage).</summary>
    private bool ModelAllowed(ModelInfo model, string hub)
    {
        if (!model.External || !Central.LocalOnly(hub)) return true;
        Post(ChatRunner.Notice(Lang.T("area.localOnly", Central.Label(hub), model.Name)));
        return false;
    }

    /// <summary>Werkzeuge und Freigaben für eine Anfrage aus der Eingabeleiste (Senden und „Komprimieren“).</summary>
    private RunOptions BuildOptions(JsonNode m, ModelInfo model)
    {
        if (chat == null) throw new InvalidOperationException();
        bool imageTools = m["images"]?.GetValue<bool>() ?? settings.ImageToolsEnabled;
        bool webTools = m["web"]?.GetValue<bool>() ?? settings.WebToolsEnabled;
        bool helper = m["helper"]?.GetValue<bool>() ?? settings.HelperEnabled;
        bool browserTools = m["browser"]?.GetValue<bool>() ?? settings.BrowserToolsEnabled;
        // Einstellungen des Chats aus der Eingabeleiste übernehmen (werden mit dem Chat gespeichert)
        if (m["folders"] is JsonArray folders)
            chat.Folders = folders.Select(f => new FolderGrant { LocationId = f?["locationId"]?.GetValue<string>() ?? "", Write = f?["write"]?.GetValue<bool>() == true })
                                  .Where(f => settings.Locations.Any(l => l.Id == f.LocationId)).ToList();
        if (m["mode"]?.GetValue<string>() is string permission) chat.Mode = PermissionModes.Normalize(permission);
        if (m["commands"] is JsonValue cv && cv.TryGetValue(out bool commands)) chat.Commands = commands;
        if (m["git"] is JsonObject gr) chat.Git = GitRightsFrom(gr);
        // Bereich aus der Eingabeleiste (ohne Projekt)
        if (chat.ProjectId == null && m["hub"]?.GetValue<string>() is string hub) chat.Hub = Central.Normalize(hub);
        // Modell des Helfers: eigenes aus den Einstellungen, sonst (leer oder nicht erreichbar) das des Chats
        ModelInfo helperModel = model;
        if (helper && settings.HelperModel.Length > 0)
        {
            if (models.FirstOrDefault(x => x.Id == settings.HelperModel) is ModelInfo own) helperModel = own;
            else Post(ChatRunner.Notice(Lang.T("helper.modelMissing", settings.HelperModel)));
        }
        Conversation runChat = chat;
        Project? project = Projects.Load(chat.ProjectId);
        if (helperModel.External && Central.LocalOnly(Central.HubOf(chat, project)))
        {
            Post(ChatRunner.Notice(Lang.T("area.helperLocal", helperModel.Name)));
            helperModel = model;
        }
        var files = new FileTools(ChatGrants(chat.Folders, project, chat, (m["attachments"] as JsonArray)?.Count > 0, run: true, images: imageTools), chat.Commands, chat.Mode,
                                  ConfirmAsync, change => RecordChange(runChat, change)) { Vision = model.Vision, Mirror = terminals };
        return new RunOptions
        {
            Project = project, Hub = Central.HubOf(chat, project), Web = webTools, Images = imageTools,
            Files = files,
            Git = chat.Git.Any ? new GitTools(files, chat.Git, settings.GitAccounts) : null,
            Skills = Skills.For(settings, project, Central.HubOf(chat, project)),
            Helper = helper ? helperModel : null,
            Ask = AskAsync,
            Browser = browserTools ? browser : null,
            Confirm = ConfirmAsync,
            Redraw = PostChat,
            DeleteAttachments = runChat.Messages.Any(n => n.Attachments.Count > 0) || (m["attachments"] as JsonArray)?.Count > 0
                ? _ => DeleteAttachmentsAsync(runChat) : null,
        };
    }

    /// <summary>Knopf „Komprimieren“: ältere Teile des Verlaufs vom Modell des Chats zusammenfassen lassen.</summary>
    private async Task CompactAsync(JsonNode m)
    {
        if (running != null || chat == null) return;
        ModelInfo? model = models.FirstOrDefault(x => x.Id == m["model"]?.GetValue<string>());
        if (model == null) { Post(ChatRunner.Notice(Lang.T("chat.chooseModel"))); Post(new JsonObject { ["type"] = "done" }); return; }
        Conversation runChat = chat;
        RunOptions options = BuildOptions(m, model);
        if (!ModelAllowed(model, options.Hub)) { Post(new JsonObject { ["type"] = "done" }); return; }
        running = new CancellationTokenSource();
        try { await new ChatRunner(llm, mcp, settings, Post).CompactNowAsync(runChat, model, options, running.Token); }
        catch (OperationCanceledException) { Post(ChatRunner.Notice(Lang.T("common.cancelled"))); }
        catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice(Lang.T("compact.failed", ErrorText(ex)))); }
        finally
        {
            running.Dispose();
            running = null;
            Post(new JsonObject { ["type"] = "done" });
            PostChatList();
        }
    }

    /// <summary>
    /// Titel von der KI: einmal nach der ersten Antwort aus Frage und Antwort, mit dem Modell des Chats (Entscheidungen des
    /// Nutzers 12.12.2026). Nur solange der Titel vorläufig ist; selbst umbenannte bleiben. Fehler: vorläufiger Titel bleibt.
    /// </summary>
    private async Task TitleAsync(Conversation c, ModelInfo model)
    {
        if (c.TitleSource != null || c.Messages.Count(x => x.Role == "user") != 1) return;
        Message? question = c.Messages.FirstOrDefault(x => x.Role == "user");
        Message? answer = c.Messages.LastOrDefault(x => x.Role == "assistant" && !x.Error && x.Text.Trim().Length > 0);
        if (question == null || answer == null) return;
        static string Cut(string s, int n) => s.Length > n ? s[..n] + " …" : s;
        string asked = question.Text.Trim().Length > 0 ? question.Text : Lang.T("title.attachmentsOnly", string.Join(", ", question.Attachments.Select(a => a.Name)));
        var request = new JsonObject
        {
            ["model"] = model.Id,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] =
                    Lang.T("title.prompt") },
                new JsonObject { ["role"] = "user", ["content"] = Lang.T("title.input", Cut(asked, 2000), Cut(answer.Text, 2000)) },
            },
            ["max_tokens"] = 2048,   // Modelle mit Denkblock brauchen Platz vor dem Titel
        };
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            ResponseResult r = await llm.StreamAsync(request, _ => { }, _ => { }, timeout.Token);
            // manche Modelle schreiben ihr Denken als <think>…</think> in den Text
            string text = System.Text.RegularExpressions.Regex.Replace(r.Text.ToString(), @"<think>[\s\S]*?(</think>|$)", "");
            string title = text.Split('\n').Select(l => l.Trim().Trim('"', '„', '“', '\'', '*', '#', ' ').TrimEnd('.')).FirstOrDefault(l => l.Length > 0) ?? "";
            if (title.Length == 0 || c.TitleSource != null) return;
            c.Title = title.Length > 60 ? title[..60].TrimEnd() + " …" : title;
            c.TitleSource = "ai";
            History.Save(c, touch: false);
            PostChatList();
        }
        catch (Exception ex) { AppLog.Error(ex); }
    }

    /// <summary>
    /// Eine Nachricht aus dem Verlauf löschen. KI-Antwort: samt ihrer Werkzeug-Ergebnisse (sonst wäre der Verlauf für
    /// das Modell unvollständig). Bild-/Anhangdateien der gelöschten Nachrichten werden mit entfernt.
    /// </summary>
    private void DeleteMessage(int index)
    {
        if (running != null || chat == null || index < 0 || index >= chat.Messages.Count) return;
        Message n = chat.Messages[index];
        var remove = new List<Message> { n };
        if (n.Role == "assistant" && n.ToolCalls.Count > 0)
        {
            var ids = n.ToolCalls.Select(a => a.Id).ToHashSet();
            remove.AddRange(chat.Messages.Where(x => x.Role == "tool" && x.ToolCallId != null && ids.Contains(x.ToolCallId)));
        }
        foreach (Message x in remove)
        {
            chat.Messages.Remove(x);
            foreach (string? file in x.Images.Select(b => b.RelativePath).Concat(x.Attachments.Select(a => a.RelativePath))
                         .Concat(x.Attachments.Select(a => a.VideoPath))
                         .Concat(x.Attachments.SelectMany(a => (a.Frames ?? new()).Select(f => f.RelativePath))))
            {
                if (file == null) continue;
                try { File.Delete(Path.Combine(Settings.DataFolder, file)); } catch { }
            }
            DeleteViewFiles(x.Views.Where(v => v.Source != null));
        }
        History.Save(chat);
        PostChat();
        PostChatList();
    }

    /// <summary>Einzelbilder und MP4, die files_view im Ordner media angelegt hat (nicht die angesehenen Dateien selbst).</summary>
    private static void DeleteViewFiles(IEnumerable<ViewImage> views)
    {
        foreach (ViewImage v in views.Where(v => v.Source != null))
        {
            try { File.Delete(v.Path); } catch { }
            if (v.Video != null && !v.Video.Equals(v.Source, StringComparison.OrdinalIgnoreCase)) try { File.Delete(v.Video); } catch { }
        }
    }

    // ------------------------------------------------------------------ Bilder: speichern, kopieren, anhängen

    /// <summary>https://data.local/… → Datei im Datenordner (ohne Ausbruch aus dem Ordner).</summary>
    public static string? LocalPath(string url)
    {
        if (!url.StartsWith(DataUrlPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        string rel = Uri.UnescapeDataString(url[DataUrlPrefix.Length..].Split('?')[0]).Replace('/', Path.DirectorySeparatorChar);
        string root = Path.GetFullPath(Settings.DataFolder);
        string full = Path.GetFullPath(Path.Combine(root, rel));
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.StartsWith(root, cmp) && File.Exists(full) ? full : null;
    }

    private async Task SaveImageAsync(string url, string? original)
    {
        string? path = LocalPath(url);
        if (path == null) return;
        string extension = Path.GetExtension(original ?? path);
        string name = Path.GetFileName(original != null ? Uri.UnescapeDataString(original.Split('?')[0].Split('/')[^1]) : path);
        string? target = await host.AskSaveFileAsync(Lang.T("image.saveAs.title"), name, extension);
        if (target == null) return;
        if (original != null)
        {
            try
            {
                // volle Größe vom Bild-MCP (die Vorschau im Chat ist ggf. verkleinert)
                await File.WriteAllBytesAsync(target, await mcp.DownloadAsync(original, CancellationToken.None));
                return;
            }
            catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice("Original nicht geladen (" + ex.Message + ") – gespeichert wird die Vorschau.")); }
        }
        File.Copy(path, target, true);
    }

    private async Task CopyImageAsync(string url)
    {
        if (LocalPath(url) is not string p) return;
        await host.CopyImageAsync(p);
        Post(ChatRunner.Notice(Lang.T("image.copied")));
    }

    private void ImageAsAttachment(string url, string target)
    {
        if (LocalPath(url) is not string p) return;
        string extension = Path.GetExtension(p).ToLowerInvariant();
        Post(new JsonObject
        {
            ["type"] = "attachment", ["target"] = target, ["name"] = Path.GetFileName(p),
            ["mime"] = extension switch { ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", _ => "image/png" },
            ["data"] = Convert.ToBase64String(File.ReadAllBytes(p)),
        });
    }

    // ------------------------------------------------------------------ Reiter "Bilder": Bild-MCP direkt

    private async Task RunImageToolAsync(JsonNode m)
    {
        if (imageRunning != null) return;
        string tool = m["tool"]!.GetValue<string>();
        JsonObject args = m["arguments"] as JsonObject ?? new JsonObject();
        imageRunning = new CancellationTokenSource();
        try
        {
            // Eingabebilder (Felder image/image2 des Bild-MCP) erst zum PC hochladen
            foreach (var (field, value) in (m["images"] as JsonObject ?? new JsonObject()).ToList())
                if (value?["data"]?.GetValue<string>() is string data)
                    args[field] = await mcp.UploadAsync(Convert.FromBase64String(data), value["name"]?.GetValue<string>() ?? "bild.png", imageRunning.Token);
            McpResult e = await mcp.CallAsync(tool, (JsonObject)args.DeepClone(),
                f => Post(ChatRunner.ProgressJson("imageProgress", null, f)), imageRunning.Token);
            List<ChatImage> images = ChatRunner.SaveImages("images", e);
            var gallery = ReadGallery();
            foreach (ChatImage b in images)
            {
                var entry = new JsonObject
                {
                    ["url"] = ChatRunner.Url(b.RelativePath), ["original"] = b.Original, ["tool"] = tool,
                    ["prompt"] = args["prompt"]?.ToString(), ["time"] = DateTime.Now.ToString("o"), ["info"] = e.Text,
                };
                AddDimensions(entry);
                gallery.Insert(0, entry);
            }
            File.WriteAllText(GalleryFile, gallery.ToJsonString());
            Post(new JsonObject
            {
                ["type"] = "imageResult", ["text"] = e.Text, ["error"] = e.Error,
                ["images"] = new JsonArray(images.Select(b => (JsonNode)new JsonObject { ["url"] = ChatRunner.Url(b.RelativePath), ["original"] = b.Original }).ToArray()),
            });
            PostGallery();
        }
        catch (OperationCanceledException) { Post(new JsonObject { ["type"] = "imageResult", ["text"] = Lang.T("common.cancelled"), ["error"] = true }); }
        catch (Exception ex) { AppLog.Error(ex); Post(new JsonObject { ["type"] = "imageResult", ["text"] = "Fehler: " + ErrorText(ex), ["error"] = true }); }
        finally
        {
            imageRunning.Dispose();
            imageRunning = null;
        }
    }

    private static JsonArray ReadGallery()
    {
        try { return JsonNode.Parse(File.ReadAllText(GalleryFile)) as JsonArray ?? new JsonArray(); }
        catch { return new JsonArray(); }
    }

    private void PostGallery()
    {
        JsonArray g = ReadGallery();
        // ältere Einträge ohne Bildgröße einmalig ergänzen (die Galerie baut ihre Zeilen nach dem Seitenverhältnis)
        bool changed = false;
        foreach (JsonObject entry in g.OfType<JsonObject>())
            if (entry["w"] == null) changed |= AddDimensions(entry);
        if (changed) try { File.WriteAllText(GalleryFile, g.ToJsonString()); } catch (IOException) { }
        Post(new JsonObject { ["type"] = "gallery", ["list"] = g });
    }

    /// <summary>Breite und Höhe des Bildes (aus der lokalen Kopie) als w/h in den Galerie-Eintrag schreiben.</summary>
    private static bool AddDimensions(JsonObject entry)
    {
        if (entry["url"]?.GetValue<string>() is not string url || LocalPath(url) is not string p) return false;
        if (ImageDimensions.Read(p) is not { } size || size.Width <= 0 || size.Height <= 0) return false;
        entry["w"] = size.Width;
        entry["h"] = size.Height;
        return true;
    }

    /// <summary>Aktion für mehrere markierte Bilder der Galerie: anhängen, in einen Ordner speichern, löschen.</summary>
    private async Task GalleryActionAsync(JsonNode m)
    {
        string action = m["action"]?.GetValue<string>() ?? "";
        var urls = (m["urls"] as JsonArray ?? new JsonArray()).Select(n => n?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToList();
        if (urls.Count == 0) return;
        if (action == "delete") { await DeleteFromGalleryAsync(urls); return; }
        if (action == "attach")
        {
            foreach (string url in urls) ImageAsAttachment(url, "chat");
            return;
        }
        if (action != "save" || await host.PickFolderAsync(Lang.T("image.saveIn.title")) is not string folder) return;
        var originals = ReadGallery().OfType<JsonObject>()
            .Where(e => e["url"] != null && e["original"] != null)
            .GroupBy(e => e["url"]!.GetValue<string>())
            .ToDictionary(g => g.Key, g => g.First()["original"]!.GetValue<string>());
        int done = 0, previews = 0;
        var errors = new List<string>();
        foreach (string url in urls)
        {
            if (LocalPath(url) is not string path) continue;
            string? original = originals.GetValueOrDefault(url);
            string name = original != null ? Path.GetFileName(Uri.UnescapeDataString(original.Split('?')[0].Split('/')[^1])) : Path.GetFileName(path);
            try
            {
                byte[]? data = null;
                if (original != null)
                {
                    // volle Größe vom Bild-MCP; ist er nicht erreichbar, die Vorschau aus dem Chat
                    try { data = await mcp.DownloadAsync(original, CancellationToken.None); }
                    catch (Exception) { previews++; }
                }
                data ??= await File.ReadAllBytesAsync(path);
                await File.WriteAllBytesAsync(FreeFileName(Path.Combine(folder, name)), data);
                done++;
            }
            catch (Exception ex) { AppLog.Error(ex); errors.Add(name + ": " + McpError(ex)); }
        }
        string summary = Lang.T("image.savedMany", done, folder);
        if (previews > 0) summary += " " + Lang.T("image.previewsOnly", previews);
        Post(ChatRunner.Notice(errors.Count == 0 ? summary : summary + " " + Lang.T("common.error", string.Join("; ", errors))));
    }

    /// <summary>Bild aus der Galerie löschen – die Kopie im Chat und das Original auf dem PC (samt Zusatzformaten,
    /// in den Papierkorb über den Bild-MCP).</summary>
    private async Task DeleteFromGalleryAsync(IReadOnlyCollection<string> urls)
    {
        JsonArray g = ReadGallery();
        var originals = new List<string>();
        foreach (JsonNode? e in g.ToList())
            if (e?["url"]?.GetValue<string>() is string u && urls.Contains(u))
            {
                if (e["original"]?.GetValue<string>() is string o) originals.Add(o);
                g.Remove(e);
            }
        Directory.CreateDirectory(ImagesFolder);
        File.WriteAllText(GalleryFile, g.ToJsonString());
        foreach (string url in urls)
            if (LocalPath(url) is string p) try { File.Delete(p); } catch { }
        PostGallery();
        foreach (string o in originals)
        {
            if (OriginalRel(o) is not string rel) continue;
            try { await mcp.DeleteImageAsync(rel, CancellationToken.None, siblings: true); }
            catch (Exception ex) { AppLog.Error(ex); Post(ChatRunner.Notice("Original auf dem PC nicht gelöscht: " + McpError(ex))); }
        }
    }

    /// <summary>Pfad im Bilder-Ordner des PCs aus der Original-Adresse http://&lt;server&gt;:9294/images/&lt;pfad&gt;.</summary>
    private static string? OriginalRel(string original)
    {
        int i = original.IndexOf("/images/", StringComparison.Ordinal);
        return i < 0 ? null : Uri.UnescapeDataString(original[(i + "/images/".Length)..].Split('?')[0]);
    }

    /// <summary>„Prompt anzeigen“: Angaben zum Bild (Prompt, Seed, Rezept …) aus dem PNG über den Bild-MCP;
    /// ohne gespeicherte Angaben die der Galerie.</summary>
    private async Task PostImageInfoAsync(JsonNode m)
    {
        string? original = m["original"]?.GetValue<string>();
        string? url = m["url"]?.GetValue<string>();
        string? rel = m["path"]?.GetValue<string>() ?? (original != null ? OriginalRel(original) : null);
        JsonObject? info = null;
        string? error = null;
        if (rel != null)
        {
            try { info = await mcp.ImageInfoAsync(rel, CancellationToken.None); }
            catch (Exception ex) { AppLog.Error(ex); error = "Bild-MCP nicht erreichbar: " + McpError(ex); }
        }
        if (info == null || info["source"]?.GetValue<string>() == "none")
        {
            // Rückfall: der Eintrag in der Galerie (Werkzeug, eigener Prompt, Ausgabetext mit Rezept und Seed)
            JsonObject? entry = ReadGallery().OfType<JsonObject>().FirstOrDefault(e =>
                (url != null && e["url"]?.GetValue<string>() == url) ||
                (rel != null && e["original"]?.GetValue<string>() is string o && string.Equals(OriginalRel(o), rel, StringComparison.OrdinalIgnoreCase)));
            if (entry != null)
                info = new JsonObject
                {
                    ["source"] = "gallery", ["tool"] = entry["tool"]?.DeepClone(), ["prompt"] = entry["prompt"]?.DeepClone(),
                    ["text"] = entry["info"]?.DeepClone(),
                };
        }
        string name = rel != null ? Path.GetFileName(rel) : "";
        Post(new JsonObject { ["type"] = "imageInfo", ["info"] = info, ["error"] = error, ["name"] = name });
    }

    /// <summary>„Eigenschaften“: Angaben zur Datei vom Bild-MCP (Original auf dem PC); ist er nicht erreichbar oder gibt es
    /// kein Original, die der Kopie im Chat (source "local").</summary>
    private async Task PostImagePropsAsync(JsonNode m)
    {
        string? original = m["original"]?.GetValue<string>();
        string? url = m["url"]?.GetValue<string>();
        string? rel = m["path"]?.GetValue<string>() ?? (original != null ? OriginalRel(original) : null);
        JsonObject? props = null;
        string? error = null;
        if (rel != null)
        {
            try { props = await mcp.ImagePropsAsync(rel, CancellationToken.None); }
            catch (Exception ex) { AppLog.Error(ex); error = "Bild-MCP nicht erreichbar: " + McpError(ex); }
            if (props == null && error == null) error = Lang.T("imageProps.unknownOriginal");
            props?.Add("source", "pc");
        }
        if (props == null && url != null && LocalPath(url) is string p && File.Exists(p))
        {
            var fi = new FileInfo(p);
            props = new JsonObject
            {
                ["source"] = "local", ["file"] = fi.Name, ["size"] = fi.Length,
                ["format"] = fi.Extension.TrimStart('.').ToUpperInvariant(),
                ["modified"] = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds(),
                ["created"] = new DateTimeOffset(fi.CreationTimeUtc).ToUnixTimeSeconds(),
            };
            if (ImageDimensions.Read(p) is { } size && size.Width > 0) { props["width"] = size.Width; props["height"] = size.Height; }
        }
        string name = rel != null ? Path.GetFileName(rel) : props?["file"]?.GetValue<string>() ?? "";
        Post(new JsonObject { ["type"] = "imageProps", ["props"] = props, ["error"] = error, ["name"] = name });
    }

    /// <summary>Unter „ComfyUI Bilder“ gelöschte Bilder auch aus der Galerie des Bilder-Reiters nehmen (samt lokaler Kopie).</summary>
    private void RemoveFromGallery(IReadOnlyCollection<string> deleted)
    {
        var rels = new HashSet<string>(deleted, StringComparer.OrdinalIgnoreCase);
        JsonArray g = ReadGallery();
        bool changed = false;
        foreach (JsonNode? e in g.ToList())
        {
            if (e?["original"]?.GetValue<string>() is not string o || OriginalRel(o) is not string rel || !rels.Contains(rel)) continue;
            if (e["url"]?.GetValue<string>() is string url && LocalPath(url) is string p) try { File.Delete(p); } catch (IOException) { }
            g.Remove(e);
            changed = true;
        }
        if (!changed) return;
        File.WriteAllText(GalleryFile, g.ToJsonString());
        PostGallery();
    }
}
