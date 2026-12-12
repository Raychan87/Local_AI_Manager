namespace Local_AI_Chat;

/// <summary>
/// Skills, die der Chat mitbringt (Quelle „Eingebaut“, ohne Ordner). Ein Skill gleichen Ordnernamens in Projekt, Zentrale, allgemeinen Skills
/// oder Benutzerordner geht vor – so lässt sich ein eingebauter Skill durch eine eigene Fassung ersetzen.
/// </summary>
internal static class BuiltInSkills
{
    public const string Source = "Eingebaut";

    /// <summary>Ersteinrichtung und Anpassen der AGENTS.md (Entscheidung des Nutzers 11.12.2026: Skill + Knopf).</summary>
    public const string AgentsSetupId = "agents-md-setup";

    public static IEnumerable<Skill> All()
    {
        yield return new Skill(AgentsSetupId, "AGENTS.md einrichten",
            "Richtet die AGENTS.md der Zentrale oder eines Projekts ein oder passt sie an: fragt den Nutzer Schritt für Schritt aus " +
            "und schreibt die Datei. Nutzen, wenn eine AGENTS.md fehlt oder der Nutzer sie ändern will.",
            AgentsSetupBody.Trim(), "", Source);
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
}
