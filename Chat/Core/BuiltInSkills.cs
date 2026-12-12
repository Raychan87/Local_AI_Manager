namespace Local_AI_Chat;

/// <summary>
/// Skills, die der Chat mitbringt (Quelle „Eingebaut“, ohne Ordner). Ein Skill gleichen Ordnernamens in Projekt, Zentrale, allgemeinen Skills
/// oder Benutzerordner geht vor – so lässt sich ein eingebauter Skill durch eine eigene Fassung ersetzen.
/// </summary>
internal static class BuiltInSkills
{
    public static string Source => Lang.T("skills.source.builtIn");

    /// <summary>Ersteinrichtung und Anpassen der AGENTS.md (Entscheidung des Nutzers 11.12.2026: Skill + Knopf).</summary>
    public const string AgentsSetupId = "agents-md-setup";

    public static IEnumerable<Skill> All()
    {
        yield return new Skill(AgentsSetupId, Lang.T("skill.agentsSetup.name"), Lang.T("skill.agentsSetup.description"),
            (Lang.IsGerman ? AgentsSetupBody : AgentsSetupBodyEnglish).Trim(), "", Source);
    }

    // Stand Dezember 2026: AGENTS.md als offener Standard (Codex, Cursor, Copilot u. a.), kurz, Stichpunkte, Details in
    // eigenen Dateien mit Verweis – sie geht bei jeder Anfrage mit.
    private const string AgentsSetupBody = """
        # Ziel
        Eine AGENTS.md, die der KI in jedem Chat sagt, wer der Nutzer ist, was er erwartet und wo was liegt – kurz genug, dass sie bei jeder Anfrage mitgehen kann.

        # Vorgehen
        1. **Welche Datei?** Zentrale des Chats (`work/AGENTS.md` bzw. `private/AGENTS.md`, gilt für alle Chats dieses Bereichs) oder Projekt (`Projekt/AGENTS.md`, nur für dieses Projekt). Ist es unklar, frag. Gibt es die Datei schon, lies sie zuerst; beim Anpassen änderst du nur, was der Nutzer will, und fragst gezielt nach dem, was sich ändern soll.
        2. **Ausfragen:** in kleinen Runden, höchstens zwei bis drei Fragen auf einmal. Gibt es das Werkzeug ask_user, stellst du die Fragen damit (Antwortvorschläge zum Anklicken, Mehrfachauswahl, wo mehreres passt; eine eigene Antwort ist immer möglich) – sonst im Text mit Beispielen. „Weiß nicht“, „egal“ oder Überspringen ist in Ordnung – dann fällt der Punkt weg. Fass zwischendurch kurz zusammen, was du verstanden hast.
           - Zentrale: Wer ist der Nutzer (Rolle, Beruf, Kenntnisse; Name und Anrede nur, wenn er will)? Wofür nutzt er die KI? Sprache, Ton, Länge und Form der Antworten? Regeln – was immer, was nie (z. B. erst fragen, nichts löschen, Quellen nennen)? Wie soll Wissen abgelegt werden (Unterordner und Dateinamen vorschlagen)?
           - Projekt: Sieh dir vorher den Ordner an (files_list, wichtige Dateien wie README lesen) und mach Vorschläge. Dann: Zweck und Ziel, Aufbau (wichtige Ordner und Dateien), Befehle (bauen, testen, starten), Regeln und Konventionen, was nicht angefasst werden darf.
        3. **Entwurf zeigen:** die ganze Datei als Markdown-Codeblock, dann die Frage, ob sie so passt (mit ask_user z. B. „Passt – schreiben“ / „Ändern“).
        4. **Schreiben**, sobald der Nutzer zustimmt: files_write (neu) bzw. files_replace (Anpassung). Lege die Ordner an, die die Datei als Ablage nennt. Bestätige kurz, was wo steht, und dass die Datei ab dem nächsten Chat gilt.

        # Eine gute AGENTS.md
        - Kurz: Ziel unter etwa 100 Zeilen. Längeres (Hintergrund, Listen, Wissen) kommt in eigene Dateien, die AGENTS.md verweist darauf („Mehr dazu: `wissen/beruf.md`“).
        - Stichpunkte statt Fließtext, Anweisungen statt Beschreibungen („Antworte auf Deutsch“), mit kurzem Grund, wo er beim Anwenden hilft.
        - Nur Dauerhaftes. Nichts Vertrauliches (Passwörter, Schlüssel, Kontodaten).
        - Im Projekt nur, was vom Projekt abhängt; was schon in der Zentrale steht, nicht wiederholen. Widerspricht etwas der Zentrale, ausdrücklich sagen („Abweichend von der Zentrale: …“).

        # Vorlage Zentrale
        ```markdown
        # AGENTS.md – Zentrale

        ## Über mich
        - …

        ## Wofür ich die KI nutze
        - …

        ## Antworten
        - Sprache: … · Ton: … · Länge: …

        ## Regeln
        - …

        ## Ablage
        - `wissen/` – Fakten über mich und meine Themen, eine Datei je Thema
        - Neues Wissen legt die KI dort ab und ergänzt hier einen Verweis.
        ```

        # Vorlage Projekt
        ```markdown
        # AGENTS.md – <Projektname>

        ## Zweck
        - …

        ## Aufbau
        - `…/` – …

        ## Befehle
        - Bauen: `…` · Testen: `…`

        ## Regeln
        - …
        ```
        """;

    /// <summary>Englische Fassung von <see cref="AgentsSetupBody"/> (Oberfläche auf Englisch).</summary>
    private const string AgentsSetupBodyEnglish = """
        # Goal
        An AGENTS.md that tells the AI in every chat who the user is, what they expect and where things are – short enough to be sent with every request.

        # Steps
        1. **Which file?** The hub of the chat (`work/AGENTS.md` or `private/AGENTS.md`, applies to all chats of this area) or the project (`Project/AGENTS.md`, only for this project). If it is unclear, ask. If the file already exists, read it first; when adjusting, change only what the user wants and ask specifically about what should change.
        2. **Interview:** in small rounds, at most two or three questions at once. If the ask_user tool exists, ask with it (answer suggestions to click, multiple choice where several fit; an own answer is always possible) – otherwise in the text with examples. "Don't know", "doesn't matter" or skipping is fine – then the point is dropped. Briefly summarize in between what you have understood.
           - Hub: Who is the user (role, job, skills; name and form of address only if they want)? What do they use the AI for? Language, tone, length and form of answers? Rules – what always, what never (e.g. ask first, delete nothing, name sources)? How should knowledge be stored (suggest subfolders and file names)?
           - Project: Look at the folder first (files_list, read important files such as README) and make suggestions. Then: purpose and goal, structure (important folders and files), commands (build, test, run), rules and conventions, what must not be touched.
        3. **Show a draft:** the whole file as a Markdown code block, then ask whether it fits (with ask_user e.g. "Fits – write it" / "Change").
        4. **Write** as soon as the user agrees: files_write (new) or files_replace (adjustment). Create the folders the file names for storage. Briefly confirm what is where and that the file applies from the next chat on.

        # A good AGENTS.md
        - Short: aim for under about 100 lines. Longer things (background, lists, knowledge) go into separate files that the AGENTS.md refers to ("More: `knowledge/job.md`").
        - Bullet points instead of prose, instructions instead of descriptions ("Answer in English"), with a short reason where it helps to apply them.
        - Only lasting things. Nothing confidential (passwords, keys, account data).
        - In the project only what depends on the project; do not repeat what is already in the hub. If something contradicts the hub, say so explicitly ("Unlike the hub: …").

        # Template hub
        ```markdown
        # AGENTS.md – Hub

        ## About me
        - …

        ## What I use the AI for
        - …

        ## Answers
        - Language: … · Tone: … · Length: …

        ## Rules
        - …

        ## Storage
        - `knowledge/` – facts about me and my topics, one file per topic
        - The AI stores new knowledge there and adds a reference here.
        ```

        # Template project
        ```markdown
        # AGENTS.md – <project name>

        ## Purpose
        - …

        ## Structure
        - `…/` – …

        ## Commands
        - Build: `…` · Test: `…`

        ## Rules
        - …
        ```
        """;
}
