using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Startoption von llama-server für die Auswahl „+“ bei den Startparametern. Flags = alle Schreibweisen (zum Erkennen),
/// Insert = was eingefügt wird (mit üblichem Wert), Label/Tip = Anzeige.
/// </summary>
internal sealed record StartOption(string[] Flags, string Insert, string Label, string Tip);

/// <summary>
/// Die 20 gefragtesten llama-server-Optionen (Stand Dezember 2026, geprüft an der Hilfe der installierten Version). Was
/// das Modellfenster schon als eigenes Feld hat (GPU-Schichten, MoE, Kontext, KV-Cache, Flash Attention, Threads, mmproj),
/// fehlt hier.
/// </summary>
internal static class StartOptions
{
    public static readonly StartOption[] All =
    {
        new(new[] { "-lm", "--load-mode" }, "-lm none", "Laden ohne mmap",
            "Modell ganz in den Speicher lesen statt einzublenden (ersetzt das alte --no-mmap). Hilft, wenn Windows Teile auslagert; „-lm mlock“ hält es fest im RAM. Standard: auto."),
        new(new[] { "-np", "--parallel" }, "-np 1", "Parallele Anfragen",
            "Wie viele Anfragen gleichzeitig laufen (Slots). 1 = der ganze Kontext für eine Anfrage; mehr = Kontext wird geteilt. Standard: automatisch."),
        new(new[] { "-b", "--batch-size" }, "-b 2048", "Batch-Größe",
            "Logische Blockgröße beim Einlesen des Prompts. Größer = schneller bei langen Prompts, braucht mehr VRAM. Standard 2048."),
        new(new[] { "-ub", "--ubatch-size" }, "-ub 2048", "Micro-Batch",
            "Physische Blockgröße beim Einlesen. Bei MoE mit Experten im RAM bringen 2048–4096 oft deutlich mehr Prompt-Tempo, kostet VRAM. Standard 512."),
        new(new[] { "--cache-reuse" }, "--cache-reuse 256", "Cache wiederverwenden",
            "Teile eines früheren Prompts im KV-Cache wiederverwenden, auch wenn sich davor etwas geändert hat. Spart Neuberechnung in Chats und bei Agenten. 0 = aus."),
        new(new[] { "-cram", "--cache-ram" }, "-cram 8192", "Prompt-Cache im RAM",
            "So viele MiB Arbeitsspeicher für zwischengespeicherte Prompts (schnelles Wiederaufnehmen). Standard 8192, 0 = aus."),
        new(new[] { "--swa-full" }, "--swa-full", "Voller SWA-Cache",
            "Nur für Modelle mit Sliding Window Attention (z. B. Gemma): voller Cache statt Fenster – mehr VRAM, dafür muss der Prompt nicht ständig neu berechnet werden."),
        new(new[] { "-ctxcp", "--ctx-checkpoints", "--swa-checkpoints" }, "-ctxcp 8", "Kontext-Checkpoints",
            "Zwischenstände des Kontexts für Modelle mit SWA oder rekurrenten Schichten, damit bei Änderungen nicht alles neu berechnet wird. Mehr = mehr RAM."),
        new(new[] { "--reasoning-budget" }, "--reasoning-budget 4096", "Denk-Budget",
            "Höchstens so viele Token zum Nachdenken, danach muss das Modell antworten. -1 = unbegrenzt, 0 = sofort antworten."),
        new(new[] { "--spec-type" }, "--spec-type draft-mtp", "MTP-Vorausschau",
            "Spekulatives Dekodieren mit den eingebauten MTP-Köpfen des Modells (Dateien mit „mtp“ im Namen) – oft 1,5–2× schnellere Antworten ohne zweites Modell."),
        new(new[] { "--spec-draft-n-max" }, "--spec-draft-n-max 3", "Vorausschau: Token",
            "Wie viele Token je Schritt vorausgeraten werden. Üblich 2–5; zu viele = mehr Fehlversuche. Standard 3."),
        new(new[] { "--spec-draft-p-min", "--draft-p-min" }, "--spec-draft-p-min 0.75", "Vorausschau: Mindestsicherheit",
            "Vorausgeratene Token nur nutzen, wenn sie mindestens so wahrscheinlich sind. Üblich 0.75."),
        new(new[] { "-md", "--model-draft", "--spec-draft-model" }, "-md Data/Models/DATEI.gguf", "Entwurfsmodell",
            "Kleines Modell derselben Familie, das die Antwort vorausrät (spekulatives Dekodieren). Pfad zur GGUF-Datei anpassen."),
        new(new[] { "--image-min-tokens" }, "--image-min-tokens 1024", "Bild: min. Token",
            "Mindestzahl Token je Bild. Qwen-VL-Modelle brauchen 1024 für genaue Positionsangaben (Grounding)."),
        new(new[] { "--image-max-tokens" }, "--image-max-tokens 1024", "Bild: max. Token",
            "Höchstzahl Token je Bild – begrenzt Speicher und Zeit bei großen Bildern."),
        new(new[] { "-nkvo", "--no-kv-offload" }, "-nkvo", "KV-Cache im RAM",
            "Den KV-Cache (Kontext) im Arbeitsspeicher statt im VRAM halten. Spart viel VRAM bei langem Kontext, ist aber deutlich langsamer."),
        new(new[] { "-ot", "--override-tensor" }, "-ot exps=CPU", "Tensoren verschieben",
            "Bestimmte Gewichte (Regex auf den Tensornamen) auf ein Gerät legen, z. B. „exps=CPU“ = alle MoE-Experten in den RAM. Für Feinarbeit über „MoE-Experten im RAM“ hinaus."),
        new(new[] { "--rope-scaling" }, "--rope-scaling yarn --rope-scale 4 --yarn-orig-ctx 32768", "YaRN (Kontext dehnen)",
            "Kontext über die Trainingslänge hinaus dehnen (hier ×4 von 32k). Nur, wenn der Hersteller YaRN empfiehlt; Werte anpassen."),
        new(new[] { "-tb", "--threads-batch" }, "-tb 12", "Threads fürs Einlesen",
            "CPU-Threads beim Einlesen des Prompts („CPU-Threads“ gilt fürs Schreiben). Bei Experten im RAM oft = Zahl der Kerne."),
        new(new[] { "--no-warmup" }, "--no-warmup", "Ohne Aufwärmen",
            "Den Probelauf beim Start überspringen – das Modell ist etwas früher bereit, die erste Anfrage dafür etwas langsamer."),
    };

    /// <summary>Steht die Option schon in den Startparametern?</summary>
    public static bool Contains(IReadOnlyList<string> words, StartOption o) => words.Any(w => o.Flags.Contains(w));

    private static bool IsFlag(string w) => Regex.IsMatch(w, "^--?[A-Za-z]");

    /// <summary>Option entfernen: jede Schreibweise ihrer Flags samt folgendem Wert (auch die weiteren Flags von Insert, z. B. YaRN).</summary>
    public static List<string> Remove(IReadOnlyList<string> words, StartOption o)
    {
        var flags = new HashSet<string>(o.Flags);
        foreach (string w in LlamaSettings.Words(o.Insert)) if (IsFlag(w)) flags.Add(w);
        var r = new List<string>();
        for (int i = 0; i < words.Count; i++)
        {
            if (!flags.Contains(words[i])) { r.Add(words[i]); continue; }
            if (i + 1 < words.Count && !IsFlag(words[i + 1])) i++;   // Wert überspringen
        }
        return r;
    }
}
