using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Modellfenster, Teil 4: „Testen“ – Server der gewählten Betriebsart selbst starten (auch ungespeichert), VRAM und RAM messen,
/// Prompt- und Ausgabe-Tempo bei 8k Prompt + 256 Token Antwort, bei schnellen Modellen zusätzlich 12k + 1k.
/// Ergebnisse je Betriebsart (zwei Zeilen: 8k und 12k), untereinander zum Vergleich.
/// </summary>
internal sealed partial class LlamaManagerWindow
{
    private static readonly string[] ModeLabels = { "Nur VRAM", "RAM + VRAM", "Nur CPU" };

    private Dictionary<string, Dictionary<string, TestResult>> tests = new();
    private CancellationTokenSource? testCts;
    private Panel testArea = null!;
    /// <summary>Zeilen der Testtabelle: Kopf + drei Betriebsarten × zwei Läufe (8k, 12k).</summary>
    private const int TestRows = 7;
    /// <summary>Feste Zellen der Testtabelle: Zeilen × fünf Spalten (werden nur neu beschriftet).</summary>
    private readonly Label[,] testCells = new Label[TestRows, 5];
    private Label testNote = null!;

    // Spalten der Testtabelle (x, Breite) – Zahlen rechtsbündig
    private static readonly (int X, int W)[] TestColumns = { (14, 100), (114, 60), (174, 58), (232, 62), (294, 64) };

    private void BuildTestArea(Card card)
    {
        CardTitle(card, "Test");
        var sub = At(card, new Label { Text = TestSubtitle, AutoSize = true, ForeColor = ThemeColors.Dimmed }, 74, 14);
        paramTips.SetToolTip(sub, TestSubtitleTip);
        string[] head = { "Betriebsart", "VRAM", "RAM", "Prompt", "Antwort" };
        string[] headTips =
        {
            "Wo das Modell lief. Hell = die oben gewählte Betriebsart",
            "Belegter Grafikspeicher während des Tests",
            "Zusätzlich belegter Arbeitsspeicher während des Tests",
            "Tempo beim Lesen des Prompts (Token pro Sekunde)",
            "Tempo beim Schreiben der Antwort (Token pro Sekunde) – das spürt man im Chat",
        };
        for (int r = 0; r < TestRows; r++)
            for (int c = 0; c < 5; c++)
            {
                var l = new Label
                {
                    AutoSize = false, AutoEllipsis = true, UseMnemonic = false, ForeColor = ThemeColors.Dimmed,
                    TextAlign = c == 0 ? ContentAlignment.MiddleLeft : ContentAlignment.MiddleRight,
                };
                At(card, l, TestColumns[c].X, 46 + r * 28, TestColumns[c].W, 24);
                if (r == 0) { l.Text = head[c]; paramTips.SetToolTip(l, headTips[c]); }
                testCells[r, c] = l;
            }
        At(card, new Panel { BackColor = ThemeColors.Border }, 14, 72, GRW - 28, 1);
        testNote = At(card, new Label { AutoSize = false, ForeColor = ThemeColors.Dimmed, UseMnemonic = false }, 14, 46 + TestRows * 28 + 6, GRW - 28, 64);
    }

    private static string TestSubtitle => $"{ModelTest.PromptTarget / 1024}k + {ModelTest.GenTokens}, schnelle Modelle auch {LongRunLabel}";

    private static string TestSubtitleTip =>
        $"„Testen“ startet das Modell selbst, schickt einen Prompt mit etwa {ModelTest.PromptTarget:N0} Token und lässt {ModelTest.GenTokens} Token antworten. " +
        $"Bei schnellen Modellen folgt gleich ein zweiter Lauf mit etwa {ModelTest.LongPromptTarget:N0} Token Prompt und {ModelTest.LongGenTokens:N0} Token Antwort " +
        $"(wenn er voraussichtlich höchstens {ModelTest.LongMaxSeconds} Sekunden dauert) – das gibt genauere Werte. " +
        "Gemessen werden VRAM, RAM und das Tempo beim Lesen (Prompt) und Schreiben (Antwort).";

    /// <summary>Beschriftung des langen Laufs, z. B. „12k + 1k“.</summary>
    private static string LongRunLabel => $"{ModelTest.LongPromptTarget / 1024}k + {ModelTest.LongGenTokens / 1024}k";

    // ================================================================== Schlüssel: Betriebsart und Startbefehl

    /// <summary>Betriebsart und Startbefehl des angezeigten (auch ungespeicherten) Stands; null = nicht testbar.</summary>
    private (string Mode, string Cmd)? CurrentTestKey()
    {
        if (current is not ModelItem mp) return null;
        if (IsExlCurrent && xEdited != null) return (xEdited.Hybrid ? ModeLabels[1] : ModeLabels[0], ExlKey(xEdited));
        if (mp.IsLlama && edited != null) return (ModeLabels[ModeOf(edited)], CmdKey(edited));
        if (mp.IsFlm && FlmBlockNow() is List<string> fb) return (Flm.Device(mp.FlmTag), LlamaSettings.CmdText(fb));
        if (mp.Model.Kind == "Strata" && mp.Block != null) return ("Strata", LlamaSettings.CmdText(mp.Block));
        return null;
    }

    /// <summary>Gespeicherter Test eines Modells in dieser Betriebsart – nur, wenn er mit genau diesem Startbefehl lief.</summary>
    private TestResult? TestFor(string id, string mode, string cmd) =>
        tests.GetValueOrDefault(id)?.GetValueOrDefault(mode) is TestResult r && r.Cmd == cmd ? r : null;

    // ================================================================== Anzeige

    /// <summary>
    /// Tabelle der Tests des gewählten Modells: je Betriebsart zwei Zeilen (8k, darunter 12k), die aktuelle hervorgehoben.
    /// Die Zellen bleiben, nur der Text wechselt.
    /// </summary>
    private void ShowTests()
    {
        for (int r = 1; r < TestRows; r++)
            for (int c = 0; c < 5; c++)
            {
                Label l = testCells[r, c];
                l.Text = "";
                paramTips.SetToolTip(l, null);
            }
        var key = CurrentTestKey();
        if (current is not ModelItem mp || key == null)
        {
            testNote.Text = current is FileItem or ExlFolderItem ? "Erst eintragen, dann lässt sich das Modell testen."
                : "Für dieses Modell gibt es hier keinen Test.";
            return;
        }
        var (mode, cmd) = key.Value;
        string[] modes = mp.IsLlama ? ModeLabels : mp.IsExl && mp.XConfig?.IsMoe == true ? ModeLabels[..2] : new[] { mode };
        Dictionary<string, TestResult> mine = tests.GetValueOrDefault(mp.Model.Id) ?? new();
        bool outdated = false;
        for (int i = 0; i < modes.Length; i++)
        {
            string m = modes[i];
            int r = 1 + i * 2;   // r = 8k-Lauf, r + 1 = 12k-Lauf
            bool now = m == mode;
            TestResult? t = mine.GetValueOrDefault(m);
            bool fits = t != null && (!now || t.Cmd == cmd);   // andere Betriebsarten: letzter Test, egal mit welchen Einstellungen
            if (now && t != null && t.Cmd != cmd) outdated = true;
            Color color = now ? ThemeColors.Text : ThemeColors.Dimmed;
            Color val = fits ? color : ThemeColors.Dimmed;
            void Set(int row, int c, string text, Color col) { testCells[row, c].Text = text; testCells[row, c].ForeColor = col; }
            Set(r, 0, m + (now && t != null && !fits ? " *" : ""), color);
            Set(r + 1, 0, "    " + LongRunLabel, ThemeColors.Dimmed);
            if (t == null)
            {
                for (int c = 1; c < 5; c++) Set(r, c, "–", ThemeColors.Dimmed);
                Set(r + 1, 3, "–", ThemeColors.Dimmed); Set(r + 1, 4, "–", ThemeColors.Dimmed);
                continue;
            }
            Set(r, 1, t.VramGb > 0.05 ? $"{t.VramGb:0.0} GB" : "–", val);
            Set(r, 2, t.RamGb > 0.05 ? $"{t.RamGb:0.0} GB" : "–", val);
            Set(r, 3, $"{t.PromptTps:0} t/s", val);
            Set(r, 4, $"{t.GenTps:0.0} t/s", now && fits ? ThemeColors.Green : val);
            string tip = $"{ModelTest.PromptTarget / 1024}k + {ModelTest.GenTokens}: getestet am {t.Time:dd.MM.yyyy HH:mm}, geladen in {t.LoadSeconds:0} s" +
                         (fits ? "" : " – mit anderen Einstellungen");
            for (int c = 0; c < 5; c++) paramTips.SetToolTip(testCells[r, c], tip);
            // 12k-Lauf: gleicher Server, also gleicher Speicher – nur das Tempo
            TestSpeed? lr = t.Long;
            Set(r + 1, 3, lr != null ? $"{lr.PromptTps:0} t/s" : "–", lr != null ? val : ThemeColors.Dimmed);
            Set(r + 1, 4, lr != null ? $"{lr.GenTps:0.0} t/s" : "–", lr == null ? ThemeColors.Dimmed : now && fits ? ThemeColors.Green : val);
            string longTip = lr != null
                ? $"{LongRunLabel}: Prompt {lr.PromptTokens:N0} Token, Antwort {lr.GenTokens:N0} Token – gleicher Lauf, Speicher wie in der Zeile darüber" +
                  (fits ? "" : " – mit anderen Einstellungen")
                : $"{LongRunLabel} läuft nur bei schnellen Modellen (wenn er voraussichtlich höchstens {ModelTest.LongMaxSeconds} s dauert) " +
                  $"und wenn der Kontext mindestens {LongTestContext / 1024}k beträgt.";
            for (int c = 0; c < 5; c++) paramTips.SetToolTip(testCells[r + 1, c], longTip);
        }
        testNote.Text = testCts != null ? "Test läuft – Fortschritt unten in der Statuszeile."
            : outdated ? "* mit anderen Einstellungen getestet – „Testen“ misst den aktuellen Stand."
            : mp.IsLlama ? "„Testen“ misst die gewählte Betriebsart – zum Vergleich umschalten und erneut testen (auch ohne Speichern)."
            : "„Testen“ misst den aktuellen Stand, auch ohne Speichern.";
    }

    /// <summary>Gemessene Werte für die Grafik (gelbe Dreiecke): letzter Test der aktuellen Betriebsart.</summary>
    private (long? Vram, long? Ram) MeasuredNow()
    {
        if (current is not ModelItem mp || CurrentTestKey() is not var (mode, _)) return (null, null);
        TestResult? t = tests.GetValueOrDefault(mp.Model.Id)?.GetValueOrDefault(mode);
        return t == null ? (null, null) : ((long)(t.VramGb * 1073741824), (long)(t.RamGb * 1073741824));
    }

    // ================================================================== Testen

    private TestRequest? BuildTestRequest(ModelItem mp, out string? problem)
    {
        problem = null;
        if (CurrentTestKey() is not var (mode, cmd)) { problem = "Dieses Modell lässt sich hier nicht testen."; return null; }
        if (mp.FileMissing) { problem = "Die Modelldatei bzw. der Modellordner fehlt."; return null; }
        if (mp.IsLlama)
        {
            if (ReadContext(context.Text) is not int k) { problem = "Kontext bitte als Zahl angeben, z. B. 32k oder 32768."; return null; }
            if (k < TestContext) { problem = $"Für den Test braucht das Modell mindestens {TestContext / 1024}k Kontext (eingestellt: {k / 1024}k)."; return null; }
            if (!Setup.LlamaCppPresent()) { problem = "llama.cpp ist nicht installiert."; return null; }
            return new TestRequest("llama.cpp", cmd, "/health", mode, null, mp.Model.Id, ModelBlock.WithPrefix(mp.Model.Kind, ShownName(mp)),
                                   LongAllowed: k >= LongTestContext);
        }
        if (IsExlCurrent)
        {
            if (!Setup.TabbyPresent()) { problem = "exllamav3 ist nicht installiert."; return null; }
            if (xEdited != null && xEdited.Context < TestContext) { problem = $"Für den Test braucht das Modell mindestens {TestContext / 1024}k Kontext (eingestellt: {xEdited.Context / 1024}k)."; return null; }
            return new TestRequest("exllamav3", cmd, "/health", mode, null, mp.Model.Id, ModelBlock.WithPrefix(mp.Model.Kind, ShownName(mp)),
                                   LongAllowed: xEdited == null || xEdited.Context >= LongTestContext);
        }
        if (mp.IsFlm)
        {
            if (!Flm.Present()) { problem = "FastFlowLM ist nicht installiert."; return null; }
            if (mp.FlmTag == null) { problem = "Im Eintrag fehlt „flm serve <Modell>“."; return null; }
            int? flmContext = Flm.ReadContext(FlmBlockNow()!);
            if (flmContext is int fk && fk < TestContext) { problem = $"Für den Test braucht das Modell mindestens {TestContext / 1024}k Kontext (eingestellt: {fk / 1024}k)."; return null; }
            // /v1/models statt /health: FLM antwortete im Test auf /health dauerhaft mit einem Fehler, obwohl das Modell geladen war;
            // der Port ist ohnehin erst nach dem Laden offen
            return new TestRequest("FastFlowLM", cmd, "/v1/models", mode, null, mp.Model.Id, ModelBlock.WithPrefix(Flm.PrefixKind(mp.FlmTag), ShownName(mp)), mp.FlmTag,
                                   LongAllowed: flmContext is not int fl || fl >= LongTestContext);
        }
        if (!Setup.StrataPresent()) { problem = "Strata ist nicht installiert."; return null; }
        string? stop = mp.Block is { } b && Regex.Match(string.Join("\n", b), @"(?m)^    cmdStop:\s*(.+?)\s*$") is { Success: true } s ? s.Groups[1].Value : null;
        return new TestRequest("Strata", cmd, "/v1/models", mode, stop, mp.Model.Id, ModelBlock.WithPrefix("Strata", ShownName(mp)));
    }

    /// <summary>Kleinster Kontext für den Test: Prompt + Antwort + Reserve für Chat-Vorlage und Zählfehler, auf 1k aufgerundet.</summary>
    private static int TestContext => (ModelTest.PromptTarget + ModelTest.GenTokens + 1024 + 1023) / 1024 * 1024;

    /// <summary>Kleinster Kontext für den langen Lauf (12k + 1k), gleiche Rechnung; darunter läuft nur der kurze.</summary>
    private static int LongTestContext => (ModelTest.LongPromptTarget + ModelTest.LongGenTokens + 1024 + 1023) / 1024 * 1024;

    /// <summary>Angezeigter Name (Formularstand) ohne Präfix, sonst der gespeicherte bzw. die ID.</summary>
    private string ShownName(ModelItem mp) => ModelBlock.WithoutPrefix(mp.Model.Name ?? mp.Model.Id);

    /// <summary>Meldung nach dem Test: Tempo beider Läufe (der lange nur, wenn er lief), Speicher, Ladezeit.</summary>
    private static string TestDoneText(TestResult r) =>
        $"Test fertig ({r.Mode}): {ModelTest.PromptTarget / 1024}k: Prompt {r.PromptTps:0} t/s, Antwort {r.GenTps:0.0} t/s" +
        (r.Long is TestSpeed l ? $" · {LongRunLabel}: Prompt {l.PromptTps:0} t/s, Antwort {l.GenTps:0.0} t/s" : "") +
        $" · VRAM {r.VramGb:0.0} GB, RAM {r.RamGb:0.0} GB, geladen in {r.LoadSeconds:0} s. Der Testserver ist beendet.";

    /// <summary>Knopf „Testen“ bzw. – während ein Test läuft – „Test abbrechen“.</summary>
    private async Task TestAsync()
    {
        if (testCts != null) { testCts.Cancel(); measure.Enabled = false; Status("breche den Test ab …", ThemeColors.Yellow); return; }
        if (current is not ModelItem mp) return;
        TestRequest? req = BuildTestRequest(mp, out string? problem);
        if (req == null) { Status(problem ?? "Testen geht hier nicht.", ThemeColors.Red); return; }

        testCts = new CancellationTokenSource();
        CancellationToken ct = testCts.Token;
        measure.Text = "Test abbrechen";
        measure.BackColor = ThemeColors.Red;
        measure.ForeColor = Color.White;
        foreach (Control c in new Control[] { save, discard, remove, alias, tune, placement, list, leftA, leftB, fit }) c.Enabled = false;
        foreach (Button t in tabs) t.Enabled = false;
        ShowTests();
        try
        {
            Status("entlade alle Modelle (VRAM und RAM frei machen) …", ThemeColors.Yellow);
            await swap.UnloadAsync();
            await Task.Delay(2500, ct);
            var progress = new Progress<string>(t => { if (!IsDisposed && testCts != null) Status(t, ThemeColors.Yellow); });
            TestResult r = await ModelTest.RunAsync(req, progress, ct);
            ModelTests.Remember(mp.Model.Id, r);
            if (IsDisposed) return;
            tests = ModelTests.All();
            Status(TestDoneText(r), ThemeColors.Green);
        }
        catch (OperationCanceledException) { if (!IsDisposed) Status("Test abgebrochen – der Testserver ist beendet.", ThemeColors.Yellow); }
        catch (Exception ex) { if (!IsDisposed) Status("Test: " + ex.Message, ThemeColors.Red); }
        finally
        {
            testCts?.Dispose();
            testCts = null;
            if (!IsDisposed)
            {
                measure.Text = "Testen";
                measure.BackColor = ThemeColors.Surface;
                measure.ForeColor = ThemeColors.Text;
                measure.Enabled = true;
                foreach (Control c in new Control[] { remove, alias, tune, placement, list, leftA, leftB, fit }) c.Enabled = true;
                foreach (Button t in tabs) t.Enabled = true;
                save.Enabled = changed;
                discard.Enabled = changed && current is ModelItem;
                alias.Enabled = !changed;
                ShowEstimate();
                ShowTests();
                list.Invalidate();
            }
        }
        if (!IsDisposed) await LiveAsync();
    }
}
