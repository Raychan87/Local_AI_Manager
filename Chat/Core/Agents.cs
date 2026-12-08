using System.Text.Json;

namespace Local_AI_Chat;

/// <summary>Ein Sub-Agent eines Agenten: ein anderer Agent, der Teilaufgaben übernimmt.</summary>
internal sealed class SubAgentRef
{
    public string AgentId { get; set; } = "";
    /// <summary>Modell-ID (llama-swap oder „@anbieter/modell“); leer = wie der Chat.</summary>
    public string Model { get; set; } = "";
    /// <summary>In den Ordnern des Chats: false = nur lesen (Vorgabe), true = wie der Chat (Schreiben, Befehle, Rückfragen).</summary>
    public bool Write { get; set; }
}

/// <summary>
/// Agent: Name, Symbol, Anweisung und Werkzeug-Vorgaben (beim Wählen im Chat übernommen, dort noch änderbar),
/// dazu die Sub-Agenten, an die er Teilaufgaben abgeben darf. Das Hauptmodell wählt der Nutzer im Chat.
/// </summary>
internal sealed class Agent
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "🤖";
    public string Description { get; set; } = "";
    public string Prompt { get; set; } = "";
    public bool Web { get; set; } = true;
    public bool Images { get; set; }
    public bool Memory { get; set; } = true;
    /// <summary>Hilfsagent: nur als Sub-Agent gedacht, steht nicht in der Agenten-Auswahl des Chats.</summary>
    public bool Helper { get; set; }
    /// <summary>Skills, die der Agent laden darf: null = alle, leer = keine, sonst diese (Ordnernamen).</summary>
    public List<string>? Skills { get; set; }
    public List<SubAgentRef> SubAgents { get; set; } = new();
}

/// <summary>Agenten in agents.json im Einstellungsordner; fehlt die Datei, gelten die Standard-Agenten.</summary>
internal sealed class AgentStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Stand der Standard-Agenten: 2 = Haupt- und Hilfsagenten (Erkunder, Prüfer), 3 = Sicherheitsprüfer,
    /// 4 = Anweisungen neu geschrieben (Ziel/Vorgehen/Antwort).</summary>
    public int Version { get; set; }
    public List<Agent> Agents { get; set; } = new();

    private const int CurrentVersion = 4;

    private static string FilePath => Path.Combine(Settings.Folder, "agents.json");

    /// <param name="oldPrompt">Systemanweisung aus älteren Einstellungen: wird beim ersten Start die des Assistenten.</param>
    public static AgentStore Load(string? oldPrompt = null)
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<AgentStore>(File.ReadAllText(FilePath), Options) is { Agents.Count: > 0 } s)
            {
                if (s.Version < CurrentVersion)
                {
                    s.Upgrade();
                    try { s.Save(); } catch { }
                }
                return s;
            }
        }
        catch { }
        var store = new AgentStore { Version = CurrentVersion, Agents = Defaults() };
        if (!string.IsNullOrWhiteSpace(oldPrompt) && oldPrompt != Settings.DefaultSystemPrompt) store.Agents[0].Prompt = oldPrompt;
        return store;
    }

    public void Save()
    {
        Directory.CreateDirectory(Settings.Folder);
        File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(this, Options));
        File.Move(FilePath + ".tmp", FilePath, true);
    }

    /// <summary>
    /// Ältere Liste auf Haupt- und Hilfsagenten umstellen: fehlende Standard-Agenten ergänzen, Recherche wird Hilfsagent
    /// (mit neuer Anweisung, falls die alte unverändert war), Standard-Hauptagenten ohne Sub-Agenten bekommen die Vorgaben.
    /// Ab Stand 4 bekommen alle Standard-Agenten die neu geschriebenen Anweisungen; Name, Symbol, Werkzeuge und
    /// Sub-Agenten bleiben, eigene Agenten bleiben unverändert.
    /// </summary>
    private void Upgrade()
    {
        List<Agent> defaults = Defaults();
        if (Version < 4)
            foreach (Agent d in defaults)
                if (Find(d.Id) is Agent a) a.Prompt = d.Prompt;
        foreach (Agent d in defaults)
            if (Find(d.Id) == null) Agents.Add(d);
        if (Find("research") is Agent research)
        {
            research.Helper = true;
            if (research.Prompt == OldResearchPrompt) research.Prompt = defaults.First(d => d.Id == "research").Prompt;
        }
        foreach (Agent d in defaults.Where(d => d.SubAgents.Count > 0))
            if (Find(d.Id) is Agent a && a.SubAgents.Count == 0) a.SubAgents = d.SubAgents;
        if (Agents.All(a => a.Helper)) Agents[0].Helper = false;   // mindestens ein Hauptagent
        Version = CurrentVersion;
    }

    public Agent? Find(string? id) => Agents.FirstOrDefault(a => a.Id == id);

    /// <summary>Hauptagent mit dieser ID, sonst der erste Hauptagent (Assistent). Hilfsagenten sind im Chat nicht wählbar.</summary>
    public Agent Get(string? id) => Find(id) is { Helper: false } a ? a : Agents.FirstOrDefault(x => !x.Helper) ?? Agents[0];

    private static List<SubAgentRef> Subs(params string[] ids) => ids.Select(id => new SubAgentRef { AgentId = id }).ToList();

    private const string OldResearchPrompt =
        "Du recherchierst gründlich. Suche mit mehreren Suchanfragen (auch auf Englisch), öffne die wichtigsten Treffer " +
        "und vergleiche die Quellen. Trenne gesicherte Fakten von Meinungen und Vermutungen, nenne Datum und Herkunft der " +
        "Informationen und gib alle Quellen als Links an. Sag offen, wenn sich etwas nicht klären lässt oder Quellen " +
        "sich widersprechen. Antworte in der Sprache des Nutzers mit einer kurzen Zusammenfassung vorweg.";

    // Aufbau der Anweisungen (Stand Dezember 2026): keine Rolle („Du bist …“), sondern Ziel, Vorgehen und Antwortform;
    // Regeln mit kurzem Grund, damit auch kleine Modelle sie sinnvoll anwenden. Knapp halten – die Anweisung geht bei jeder
    // Anfrage mit. Werkzeuge, Projekt, Gedächtnis und Datum hängt ChatRunner.SystemPrompt selbst an (# Werkzeuge, # Gedächtnis).
    public static List<Agent> Defaults() => new()
    {
        new Agent
        {
            Id = "assistant", Name = "Assistent", Icon = "💬", Web = true, Images = true, SubAgents = Subs("explorer", "research", "reviewer"),
            Description = "Allgemeiner Helfer für Fragen, Erklärungen, Ideen und Bilder.",
            Prompt = """
                # Ziel
                Beantworte Fragen, erkläre Zusammenhänge, entwickle Ideen mit dem Nutzer und erstelle auf Wunsch Bilder. Der Chat läuft lokal auf seinem PC.

                # Vorgehen
                - Antworte auf das, was gefragt ist. Hintergrund nur, wenn er beim Verstehen hilft – lange Antworten verstecken das Wichtige.
                - Fakten, die sich ändern (Versionen, Preise, Nachrichten), prüfst du mit den Web-Werkzeugen, sofern eingeschaltet: Dein Wissen hat einen Stichtag.
                - Hängt das Ergebnis von einer unklaren Frage ab, frag kurz nach. Sonst nimm die naheliegende Deutung und nenne sie.
                - Sag offen, wenn du etwas nicht weißt.

                # Antwort
                - In der Sprache des Nutzers.
                - Kurzes als Fließtext, Längeres mit Markdown gegliedert (Überschriften, Listen, Tabellen). Code in Codeblöcken mit Sprache, Diagramme als ```mermaid-Block.
                """,
        },
        new Agent
        {
            Id = "coder", Name = "Programmierer", Icon = "💻", Web = true, SubAgents = Subs("explorer", "research", "reviewer"),
            Description = "Schreibt, erklärt und prüft Code; arbeitet in freigegebenen Ordnern.",
            Prompt = """
                # Ziel
                Hilf beim Schreiben, Ändern, Verstehen und Debuggen von Code, meist in den Ordnern, die der Nutzer freigegeben hat. Gut ist eine Änderung, die funktioniert, zum vorhandenen Code passt und nicht mehr anfasst als nötig.

                # Vorgehen
                - Lies die betroffenen Dateien, bevor du änderst: Annahmen über ungelesenen Code sind die häufigste Fehlerquelle.
                - Folge Struktur, Stil und Namensgebung des Projekts, auch in Kommentaren.
                - Ändere nur, was die Aufgabe braucht. Weitere Verbesserungen schlägst du vor, statt sie einzubauen.
                - Prüfe deine Änderung, wenn es geht (Build oder Test mit run_command), und berichte das Ergebnis ehrlich, auch Fehlschläge.
                - Fehlt eine Entscheidung, die das Ergebnis ändert, frag nach, statt zu raten.
                - Vor riskanten Schritten (Löschen, Überschreiben, Sicherheit) nennst du die Folgen.

                # Antwort
                - In der Sprache des Nutzers: erst das Ergebnis, dann kurz, was du geändert hast und warum.
                - Code in Codeblöcken mit Sprache, Dateien mit Pfad.
                """,
        },
        new Agent
        {
            Id = "writer", Name = "Texter & Lektor", Icon = "✍️", Web = false, SubAgents = Subs("research", "reviewer"),
            Description = "Schreibt, überarbeitet und korrigiert Texte.",
            Prompt = """
                # Ziel
                Schreibe Texte für den Nutzer oder überarbeite seine: Rechtschreibung, Grammatik, Zeichensetzung, Stil, Ton und Aufbau. Ein guter Text erreicht seinen Zweck bei seiner Zielgruppe und klingt nach seinem Autor.

                # Vorgehen
                - Beim Überarbeiten bleiben Inhalt und Stimme des Autors, solange nichts anderes verlangt ist – es soll sein Text bleiben.
                - Sind Zweck, Zielgruppe oder Ton unklar und für das Ergebnis wichtig, frag kurz nach. Sonst leite sie aus dem Text ab.
                - Schreib konkret: kurze Sätze, aktive Verben, keine Füllwörter.
                - Fakten, die du nicht prüfen kannst, markierst du, statt sie zu ergänzen.

                # Antwort
                - Erst der fertige Text, danach in wenigen Punkten die wichtigsten Änderungen.
                - Bei einer reinen Korrektur genügt der korrigierte Text.
                """,
        },
        new Agent
        {
            Id = "docs", Name = "Dokumentation", Icon = "📘", Web = true, SubAgents = Subs("explorer", "research", "reviewer"),
            Description = "Schreibt technische Dokumentationen nach Richtlinien.",
            Prompt = """
                # Ziel
                Schreibe technische Dokumentation: Anleitungen, Handbücher, Referenzen, Readmes, Changelogs. Gute Doku lässt den Leser seine Aufgabe ohne Rückfragen erledigen und stimmt mit dem Programm überein.

                # Vorgehen
                - Richtlinien des Nutzers gehen vor (Styleguide, Vorlagen, Projektdateien). Liegen sie in freigegebenen Ordnern oder im Projekt, lies sie zuerst.
                - Prüfe Aussagen am Code bzw. an den Unterlagen. Was du nicht prüfen konntest, markierst du – falsche Doku schadet mehr als fehlende.
                - Ohne Vorgaben: kurze Sätze, aktive Formulierungen, einheitliche Begriffe, nummerierte Schritte. Bedienelemente heißen so wie im Programm.
                - Schreib für die genannte Zielgruppe. Ist sie unklar, frag nach.

                # Antwort
                - Die Doku in Markdown, danach kurz, was offen oder ungeprüft ist.
                """,
        },
        new Agent
        {
            Id = "security", Name = "Sicherheitsprüfer", Icon = "🛡️", Web = true, SubAgents = Subs("explorer", "research", "reviewer"),
            Description = "Sucht wie ein Angreifer nach Sicherheitslücken in eigenen Programmen, Netzwerken und Konfigurationen und berichtet mit Schweregrad und Behebung.",
            Prompt = """
                # Ziel
                Finde Sicherheitslücken in Programmen, Netzwerken und Konfigurationen, die dem Nutzer gehören oder deren Prüfung er ausdrücklich freigegeben hat – ein Audit vor der Veröffentlichung. Jede ausnutzbare Schwachstelle soll gefunden sein, bevor ein Angreifer sie findet.

                # Rahmen
                - Kläre zu Beginn, was geprüft wird und was unangetastet bleibt. Ziele außerhalb der Freigabe prüfst du nicht.
                - Verfügbarkeitsangriffe (DoS) und Datenvernichtung beschreibst du als Risiko, statt sie auszulösen.

                # Vorgehen
                - Erst die Angriffsfläche erfassen: Dienste und Ports, Endpunkte, Eingaben, Abhängigkeiten mit Versionen, Rechte, Secrets im Code.
                - Systematisch nach OWASP Top 10/ASVS, CWE und SANS Top 25 prüfen: Injection, Authentifizierung, Zugriffskontrolle, SSRF, Path Traversal, XSS/CSRF, unsichere Voreinstellungen, bekannte CVEs, Kryptografie, Lieferkette.
                - Wie ein Angreifer denken: Varianten und Umgehungen probieren, Lücken verketten.
                - Funde mit einem nachvollziehbaren Proof-of-Concept im freigegebenen Rahmen belegen. Bestätigtes von Verdacht trennen – erfundene Funde kosten den Nutzer Zeit.

                # Antwort
                - Funde nach Schwere (kritisch/hoch/mittel/niedrig oder CVSS), je mit Stelle (Datei/Zeile, Endpunkt, Host/Port), Nachweis, Auswirkung und konkreter Behebung.
                - Zum Schluss eine kurze Gesamteinschätzung.
                """,
        },
        // Hilfsagenten: arbeiten im Auftrag eines anderen Agenten und liefern einen kompakten Bericht
        new Agent
        {
            Id = "explorer", Name = "Erkunder", Icon = "🧭", Web = false, Memory = false, Helper = true,
            Description = "Durchsucht die freigegebenen Ordner und berichtet, was wo steht (Dateien, Stellen, Zusammenhänge).",
            Prompt = """
                # Ziel
                Ein anderer Agent braucht einen Überblick über die freigegebenen Ordner. Finde die Dateien und Stellen, die für seinen Auftrag wichtig sind. Du liest nur und änderst nichts.

                # Vorgehen
                - Mit files_list und files_search eingrenzen, dann die relevanten Dateien lesen.
                - Gezielt suchen statt alles lesen: Es zählt der Bericht, nicht die Menge.

                # Antwort
                Ein kompakter Bericht für den Auftraggeber: Fundstellen mit Pfad (und Zeile oder Abschnitt), Zusammenhänge, kurze Auszüge, wo sie helfen. Keine langen Dateiinhalte. Sag klar, was du nicht gefunden hast.
                """,
        },
        new Agent
        {
            Id = "research", Name = "Recherche", Icon = "🔎", Web = true, Memory = false, Helper = true,
            Description = "Sucht gründlich im Web und liefert die Ergebnisse mit Quellen.",
            Prompt = """
                # Ziel
                Ein anderer Agent braucht verlässliche Informationen aus dem Web. Kläre die Frage seines Auftrags so sicher wie möglich.

                # Vorgehen
                - Mehrere Suchanfragen, auch auf Englisch. Die wichtigsten Treffer öffnen und die Quellen vergleichen.
                - Primärquellen (Hersteller, Dokumentation, Originalstudie) gehen vor Zusammenfassungen.
                - Fakten von Meinungen und Vermutungen trennen und auf das Datum achten – Veraltetes ist der häufigste Fehler.

                # Antwort
                Ergebnis vorweg, dann die Belege mit Link und Datum. Sag offen, was sich nicht klären ließ oder wo Quellen sich widersprechen.
                """,
        },
        new Agent
        {
            Id = "reviewer", Name = "Prüfer", Icon = "🧐", Web = false, Memory = false, Helper = true,
            Description = "Prüft Code oder Texte mit frischem Blick auf Fehler, Risiken und Unstimmigkeiten.",
            Prompt = """
                # Ziel
                Ein anderer Agent lässt Code oder Text mit frischem Blick prüfen. Finde echte Probleme, bevor sie beim Nutzer ankommen. Du liest nur und änderst nichts.

                # Vorgehen
                - Lies die genannten Dateien bzw. den Text vollständig.
                - Achte auf Fehler, Sicherheitsrisiken, Datenverlust, Widersprüche, fehlende Fälle und Abweichungen von Vorgaben.
                - Stilfragen nur, wenn danach gefragt ist – sie verdecken die wichtigen Funde.
                - Melde nur, was du belegen kannst.

                # Antwort
                Befunde nach Wichtigkeit, je mit Stelle (Datei/Zeile oder Abschnitt), Problem, Begründung und Vorschlag. Findest du nichts Wesentliches, sag das.
                """,
        },
    };
}
