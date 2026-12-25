using System.Text.Json;

namespace Local_AI_Manager;

/// <summary>Wie oft der Fuchs im Standby etwas anderes tut.</summary>
internal enum AssistantPace { Never, Rarely, Normal, Often, Always }

/// <summary>Was der Fuchs ohne Arbeit tut.</summary>
/// <param name="Games">Erlaubte Beschäftigungen (Namen der Animationen).</param>
/// <param name="SleepMinutes">Ohne Arbeit so lange, bis er schläft; 0 = nie.</param>
/// <param name="Pose">Grundhaltung (Name der Animation) oder <see cref="ChangingPose"/>.</param>
internal sealed record AssistantIdle(IReadOnlyList<string> Games, AssistantPace Pace, int SleepMinutes, string Pose = "idle")
{
    /// <summary>Wechselt nach jeder Beschäftigung und sonst alle paar Minuten die Haltung.</summary>
    public const string ChangingPose = "changing";
    public static readonly string[] AllPoses = { "idle", "chinrest", "crossed", "looking", "coffee", "waking" };
    /// <summary>Auswahl in den Einstellungen.</summary>
    public static readonly string[] PoseChoices = AllPoses.Append(ChangingPose).ToArray();

    /// <summary>Alle Beschäftigungen, Reihenfolge wie in den Einstellungen; „peeking“ geht nur auf einer Kante.</summary>
    public static readonly string[] AllGames = { "yawning", "coffee", "dancing", "juggling", "butterfly", "peeking" };
    public static readonly int[] SleepChoices = { 5, 10, 30, 60, 0 };
    public static AssistantIdle Default { get; } = new(AllGames, AssistantPace.Normal, 10);

    /// <summary>Pause zwischen zwei Beschäftigungen in Sekunden.</summary>
    public (int From, int To) Pause => Pace switch
    {
        AssistantPace.Rarely => (300, 600), AssistantPace.Often => (20, 60), AssistantPace.Always => (3, 8), _ => (60, 180),
    };
}

/// <summary>Einstellungen des Fuchses (settings.json): an/aus, Standby und die Plätze, an die er zuletzt gezogen wurde.</summary>
internal static class AssistantSettings
{
    private const string EnabledKey = "assistant", FreeKey = "assistantFree", EdgeKey = "assistantEdge", TaskbarKey = "assistantTaskbar",
                         GamesOffKey = "assistantIdleOff", PaceKey = "assistantPace", SleepKey = "assistantSleep",
                         PoseKey = "assistantPose", OnlyStatusKey = "assistantOnlyStatus";

    /// <summary>Fuchs ein- oder ausgeschaltet (Einstellungen oder Tray-Menü). Kommt aus dem Thread, der umschaltet.</summary>
    public static event Action? Changed;

    /// <summary>Standard: an.</summary>
    public static bool Enabled
    {
        get => UserSettings.GetString(EnabledKey) != "off";
        set
        {
            if (value == Enabled) return;
            UserSettings.SetString(EnabledKey, value ? "on" : "off");
            Changed?.Invoke();
        }
    }

    /// <summary>Nur zeigen, solange das Statusfenster offen ist (Standard: aus, dann sitzt er sonst auf Taskleiste oder Desktop).</summary>
    public static bool OnlyWithStatus
    {
        get => UserSettings.GetString(OnlyStatusKey) == "on";
        set
        {
            if (value == OnlyWithStatus) return;
            UserSettings.SetString(OnlyStatusKey, value ? "on" : null);
            IdleChanged?.Invoke();
        }
    }

    /// <summary>Haltung, Beschäftigungen, Zeiten oder <see cref="OnlyWithStatus"/> geändert.</summary>
    public static event Action? IdleChanged;

    /// <summary>Standby. Gespeichert sind die abgeschalteten Beschäftigungen, neue sind damit von selbst an.</summary>
    public static AssistantIdle Idle
    {
        get
        {
            string[] off = UserSettings.GetString(GamesOffKey)?.Split(',') ?? Array.Empty<string>();
            return new AssistantIdle(AssistantIdle.AllGames.Except(off).ToArray(),
                Enum.TryParse(UserSettings.GetString(PaceKey), true, out AssistantPace pace) && Enum.IsDefined(pace) ? pace : AssistantIdle.Default.Pace,
                int.TryParse(UserSettings.GetString(SleepKey), out int minutes) && minutes >= 0 ? minutes : AssistantIdle.Default.SleepMinutes,
                UserSettings.GetString(PoseKey) is string pose && AssistantIdle.PoseChoices.Contains(pose) ? pose : AssistantIdle.Default.Pose);
        }
        set
        {
            string off = string.Join(',', AssistantIdle.AllGames.Except(value.Games));
            UserSettings.SetString(GamesOffKey, off.Length > 0 ? off : null);
            UserSettings.SetString(PaceKey, value.Pace.ToString().ToLowerInvariant());
            UserSettings.SetString(SleepKey, value.SleepMinutes.ToString());
            UserSettings.SetString(PoseKey, value.Pose);
            IdleChanged?.Invoke();
        }
    }

    /// <summary>Platz frei auf dem Desktop: Körpermitte und Boden in Bildschirm-Pixeln; null = er sitzt auf der Taskleiste.</summary>
    public static (int X, int Y)? FreePlace { get => Place(FreeKey); set => SetPlace(FreeKey, value); }

    /// <summary>Platz auf der Taskleiste: Körpermitte und Oberkante in Bildschirm-Pixeln; null = Standard (links neben dem Infobereich).</summary>
    public static (int X, int Y)? TaskbarPlace { get => Place(TaskbarKey); set => SetPlace(TaskbarKey, value); }

    private static (int X, int Y)? Place(string key)
    {
        string[]? p = UserSettings.GetString(key)?.Split(',');
        return p is { Length: 2 } && int.TryParse(p[0], out int x) && int.TryParse(p[1], out int y) ? (x, y) : null;
    }

    private static void SetPlace(string key, (int X, int Y)? value) => UserSettings.SetString(key, value is var (x, y) ? $"{x},{y}" : null);

    /// <summary>Platz auf der Fensterkante: Abstand der Körpermitte vom linken Fensterrand (Pixel bei 96 dpi).</summary>
    public static int EdgeOffset
    {
        get => int.TryParse(UserSettings.GetString(EdgeKey), out int x) ? x : 150;
        set => UserSettings.SetString(EdgeKey, value.ToString());
    }
}

/// <summary>Eine Animation: Zahl der Einzelbilder und belegter Bereich im Einzelbild (Pixel bei 96 dpi).</summary>
internal sealed record AssistantAnimation(string Name, int Frames, int Left, int Top, int Right, int Bottom);

/// <summary>
/// Verzeichnis der Animationen (Assistant/animations.json). Jede Animation gibt es frei im Raum („…_free“) und auf der
/// Fensterkante („…_edge“); ein PNG enthält alle Einzelbilder in einem Raster. Maße gelten bei 96 dpi, der Satz „2x“ ist doppelt so groß.
/// </summary>
internal sealed class AssistantCatalog
{
    public int Fps { get; }
    public int Columns { get; }
    public int FrameWidth { get; }
    public int FrameHeight { get; }
    /// <summary>Körpermitte (x), Fensterkante und Boden (y) im Einzelbild.</summary>
    public int CenterX { get; }
    public int EdgeY { get; }
    public int FloorY { get; }
    private readonly Dictionary<string, AssistantAnimation> animations = new();

    public AssistantCatalog(Stream json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement r = doc.RootElement;
        int N(string key) => r.GetProperty(key).GetInt32();
        (Fps, Columns, FrameWidth, FrameHeight, CenterX, EdgeY, FloorY) =
            (N("fps"), N("columns"), N("frameWidth"), N("frameHeight"), N("centerX"), N("edgeY"), N("floorY"));
        foreach (JsonProperty p in r.GetProperty("animations").EnumerateObject())
        {
            int[] c = p.Value.GetProperty("content").EnumerateArray().Select(v => v.GetInt32()).ToArray();
            animations[p.Name] = new AssistantAnimation(p.Name, p.Value.GetProperty("frames").GetInt32(), c[0], c[1], c[2], c[3]);
        }
    }

    public IEnumerable<string> Names => animations.Keys;

    /// <summary>Animation für den Platz; gibt es sie dort nicht (z. B. „peeking“ nur auf der Kante), den Ruhezustand.</summary>
    public AssistantAnimation Find(string scene, bool edge)
    {
        string place = edge ? "_edge" : "_free";
        return animations.GetValueOrDefault(scene + place) ?? animations["idle" + place];
    }
}

/// <summary>
/// Entscheidet, was der Fuchs gerade tut: aus dem Zustand des Managers (AppState), kurzen Ereignissen (Antwort fertig, Bild fertig …)
/// und Fehlern. In die Sprechblase kommen nur Fehler und neue Updates (Entscheidung des Nutzers 23.12.2026). Ohne Oberfläche, für Windows und später Linux.
/// </summary>
internal sealed class AssistantDirector
{
    public const int HotDegrees = 85, CoolDegrees = 80;
    public const double MemoryFull = 0.97;

    private readonly Random random;
    private AssistantIdle idle = AssistantIdle.Default;
    private string? lastGame;
    private string pose = "idle";                           // jetzige Haltung bei „wechselt ab“
    private DateTime nextPose;
    private readonly DateTime started;
    private AppState? state;
    private DateTime idleSince, nextGame, startingSince, answerSince, imageSince, nextQueueGlance, queueUntil, nextMemory = DateTime.MinValue;
    private (string Scene, DateTime Until)? moment;    // kurzes Ereignis
    private (string Text, DateTime Until)? error;
    private readonly Dictionary<string, (string Text, DateTime Since, bool Told)> serviceErrors = new();
    private string? textPhase;
    private readonly HashSet<string> updatesSeen = new();   // „Name Version“, schon gemeldet
    private readonly List<string> updates = new();          // Meldung in der Sprechblase
    private string[] available = Array.Empty<string>();     // alle Updates, die es gerade gibt
    private bool pointed, pointedDismissed;
    private DateTime? updatesUntil;                         // null = noch nicht gezeigt (z. B. Vollbild oder gerade ein Fehler)
    private bool starting, computing, hot, busy = true;
    private DateTime? failedImage;

    public AssistantDirector(DateTime now, Random? random = null)
    {
        this.random = random ?? new Random();
        started = idleSince = now;
        moment = ("greeting", now.AddSeconds(4));
        nextGame = now.AddSeconds(60);
    }

    /// <summary>Geänderte Standby-Einstellungen übernehmen (gelten sofort).</summary>
    public void SetIdle(AssistantIdle value, DateTime now)
    {
        idle = value;
        if (value.Pose != AssistantIdle.ChangingPose) pose = value.Pose;
        else nextPose = now.AddMinutes(PoseMinutes);
        nextGame = now.AddSeconds(Pause());
    }

    private const int PoseMinutes = 3;

    private void ChangePose(DateTime now)
    {
        if (idle.Pose != AssistantIdle.ChangingPose) return;
        string[] others = AssistantIdle.AllPoses.Where(p => p != pose).ToArray();
        pose = others[random.Next(others.Length)];
        nextPose = now.AddMinutes(PoseMinutes);
    }

    private int Pause() => random.Next(idle.Pause.From, idle.Pause.To + 1);

    /// <summary>Fehler zeigen: Fehler-Animation und Sprechblase, je nach Länge 8 bis 20 Sekunden.</summary>
    public void ReportError(string text, DateTime now)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (text.Length > 280) text = text[..279] + "…";
        error = (text, now.AddSeconds(Math.Clamp(6 + text.Length / 15.0, 8, 20)));
    }

    /// <summary>Zeigt er gerade einen Fehler?</summary>
    public bool ErrorShown(DateTime now) => error is var (_, until) && now < until;

    /// <summary>Text der Sprechblase (Fehler, sonst neue Updates), null = keine. Nur aufrufen, wenn der Fuchs zu sehen ist.</summary>
    public string? Bubble(DateTime now)
    {
        if (ErrorShown(now)) return error!.Value.Text;
        IReadOnlyList<string> list = PointedUpdates ? available : UpdatesShown(now) ? updates : Array.Empty<string>();
        if (list.Count == 0) return null;
        const int lines = 5;
        string text = Lang.T("fox.updates") + "\n" + string.Join("\n", list.Take(lines));
        return list.Count > lines ? text + "\n" + Lang.T("fox.moreUpdates", list.Count - lines) : text;
    }

    /// <summary>Maus auf dem Fuchs, seiner Sprechblase oder dem Statusfenster: gibt es Updates, zeigt er sie, solange sie dort bleibt.</summary>
    public void Point(bool value)
    {
        pointed = value;
        if (!value) pointedDismissed = false;
    }

    private bool PointedUpdates => pointed && !pointedDismissed && available.Length > 0;

    /// <summary>Update-Meldung: die Zeit läuft erst, wenn sie wirklich zu sehen ist (nach dem Winken und nach einem Fehler).</summary>
    private bool UpdatesShown(DateTime now)
    {
        if (updates.Count == 0 || now - started < TimeSpan.FromSeconds(4)) return false;
        updatesUntil ??= now.AddSeconds(12);
        if (now < updatesUntil) return true;
        updates.Clear();
        updatesUntil = null;
        return false;
    }

    /// <summary>Sprechblase weggeklickt.</summary>
    public void DismissBubble(DateTime now)
    {
        if (ErrorShown(now)) { error = null; return; }
        updates.Clear();
        updatesUntil = null;
        pointedDismissed = pointed;   // erst wieder, wenn die Maus weg war
    }

    /// <summary>Neuer Zustand des Managers (alle 1–1,5 s): Übergänge erkennen.</summary>
    public void Update(AppState z, DateTime now)
    {
        // Textanfrage: Beginn der Antwort merken (dann kurz „denkt nach“), Ende melden
        string? phase = z.TextLive?.Phase;
        if (phase != null && phase != "Prompt" && (textPhase == null || textPhase == "Prompt")) answerSince = now;
        if (phase == null && textPhase != null && textPhase != "Prompt") Moment("done", 5, now);
        textPhase = phase;

        // Bildauftrag fertig (kein weiterer in der Warteschlange); nach langen Aufträgen wird gejubelt
        bool images = z.Comfy is { Computing: true } or { Queued: > 0 };
        if (images && !computing) imageSince = now;
        if (!images && computing && z.Comfy != null && z.Mcp is not { Running: true } && z.Mcp?.Error == null)
            Moment(now - imageSince > TimeSpan.FromMinutes(2) ? "cheering" : "picture", 6, now);
        computing = images;
        // fehlgeschlagenes Bild: Fehlertext des Bild-MCP, einmal je Auftrag
        if (z.Mcp is { Running: false, Error: { Length: > 0 } text } mcp && failedImage != mcp.Start)
        {
            failedImage = mcp.Start;
            ReportError(text, now);
        }

        if (z.SwapStarting && !starting) startingSince = now;
        starting = z.SwapStarting;

        // Dienste: erst melden, wenn der Fehler ein paar Sekunden bleibt (beide starten nach einem Absturz selbst neu)
        ServiceError("mcp", z.McpServiceError, now);
        ServiceError("search", z.SearchError, now);

        // jede neue Version einmal je Programmstart melden; läuft schon ein Update, ist die Meldung überholt
        bool updating = z.UpdateRunning != null || z.ProgramUpdateText != null;
        available = z.Programs.Where(p => p.Newer != null).Select(p => p.Name + " " + p.Newer)
            .Concat(z.Versions.Where(v => v.Installed != null && v.IsNew != null).Select(v => v.Name + " " + v.IsNew)).ToArray();
        foreach (string u in available)
        {
            if (!updatesSeen.Add(u)) continue;
            updates.Add(u);
            updatesUntil = null;
        }
        if (updating) { available = Array.Empty<string>(); updates.Clear(); updatesUntil = null; }

        // Grafikkarte: diese Werte liegen nur bei offenem Statusfenster vor
        if (z.Gpu is GpuInfo gpu)
        {
            if (gpu.Temperature is int t)
            {
                if (t >= HotDegrees && !hot) { hot = true; Moment("hot", 8, now); }
                else if (t <= CoolDegrees) hot = false;
            }
            if (gpu.VramTotalMb > 0 && gpu.VramUsedMb >= gpu.VramTotalMb * MemoryFull && now >= nextMemory)
            {
                nextMemory = now.AddMinutes(30);   // ein gut gefüllter Speicher ist bei Modellen normal: nur ab und zu
                Moment("memory", 6, now);
            }
        }
        state = z;
    }

    private void Moment(string scene, double seconds, DateTime now) => moment = (scene, now.AddSeconds(seconds));

    private void ServiceError(string service, string? text, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(text)) { serviceErrors.Remove(service); return; }
        if (!serviceErrors.TryGetValue(service, out var e) || e.Text != text) e = (text, now, false);
        if (!e.Told && now - e.Since >= TimeSpan.FromSeconds(6)) { e.Told = true; ReportError(text, now); }
        serviceErrors[service] = e;
    }

    /// <summary>Was der Fuchs jetzt tut (Name der Animation ohne Platz). hover: Maus auf dem Fuchs, edge: sitzt auf der Fensterkante.</summary>
    public string Scene(DateTime now, bool hover = false, bool edge = false)
    {
        if (ErrorShown(now)) return "error";
        if (PointedUpdates) return "update";
        string? work = Work(now);
        if (work != null) busy = true;
        else if (busy) { busy = false; idleSince = now; nextGame = now.AddSeconds(Pause()); }

        if (moment is var (scene, until))
        {
            if (now < until && (work == null && !UpdatesShown(now) || scene is not ("greeting" or "peeking" or "dancing" or "juggling" or "butterfly" or "coffee" or "yawning"))) return scene;
            moment = null;
        }
        if (work != null) return work;           // Updates meldet dann nur die Sprechblase
        if (UpdatesShown(now)) return "update";
        if (hover) return "listening";
        if (serviceErrors.ContainsKey("mcp")) return "disconnected";
        if (state is { SwapRunning: false } || idle.SleepMinutes > 0 && now - idleSince > TimeSpan.FromMinutes(idle.SleepMinutes)) return "sleeping";
        if (state?.SwapRestartPending == true) return "waiting";
        if (idle.Pace != AssistantPace.Never && now >= nextGame)
        {
            string[] games = idle.Games.Where(g => (edge || g != "peeking") && g != pose).ToArray();   // „coffee“ gibt es auch als Haltung
            if (games.Length > 1) games = games.Where(g => g != lastGame).ToArray();   // nicht zweimal dasselbe
            if (games.Length == 0) return Rest(now);
            string game = lastGame = games[random.Next(games.Length)];
            double seconds = game switch { "coffee" => 11.2, "peeking" or "butterfly" => 10, _ => 8 };   // ganze Durchläufe
            Moment(game, seconds, now);
            nextGame = now.AddSeconds(seconds + Pause());
            ChangePose(now);   // danach sitzt er anders da
            return game;
        }
        return Rest(now);
    }

    private string Rest(DateTime now)
    {
        if (now >= nextPose) ChangePose(now);
        return pose;
    }

    /// <summary>Laufende Arbeit, null = nichts zu tun.</summary>
    private string? Work(DateTime now)
    {
        if (state is not AppState z) return null;
        if (z.KeyMissing) return "key";
        if (z.ProgramUpdateText != null) return "downloading";
        // Fortschritt mit Prozent oder MB = Herunterladen, sonst Entpacken und Einrichten
        if (z.UpdateRunning != null) return z.UpdateText is string u && (u.Contains('%') || u.Contains("MB")) ? "downloading" : "building";
        if (z.SwapStarting) return now - startingSince < TimeSpan.FromSeconds(10) ? "waking" : "coffee";
        if (!z.SwapRunning) return null;
        if (z.Models.FirstOrDefault(m => m.Status == "starting") is RunningModel m1)
            return m1.StatusText == Lang.T("status.waitingForComfy") ? "waiting" : "loading";
        if (now - z.LastSearch < TimeSpan.FromSeconds(5)) return "searching";
        if (z.TextLive is TextLive l)
        {
            if (l.QueueCount > 0)   // alle 30 s kurz: es warten noch welche
            {
                if (now >= nextQueueGlance) { queueUntil = now.AddSeconds(4); nextQueueGlance = now.AddSeconds(30); }
                if (now < queueUntil) return "queue";
            }
            if (l.Phase == "Prompt") return "reading";
            return now - answerSince < TimeSpan.FromSeconds(3) ? "thinking" : "typing";
        }
        if (z.Comfy is { Computing: true } c) return c.Tiles > 1 ? "tiles" : c.Step != null ? "painting" : "preparing";
        if (z.Comfy is { Queued: > 0 } || z.Mcp is { Running: true }) return "preparing";
        return null;
    }
}
