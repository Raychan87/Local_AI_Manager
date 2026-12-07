using System.Text.RegularExpressions;

namespace Local_KI_Manager;

/// <summary>
/// Modellfenster, Teil 4: „Testen“ – Server der gewählten Betriebsart selbst starten (auch ungespeichert), VRAM und RAM messen,
/// Prompt- und Ausgabe-Tempo bei 8k Prompt + 256 Token Antwort. Ergebnisse je Betriebsart, nebeneinander zum Vergleich.
/// </summary>
internal sealed partial class LlamaManagerWindow
{
    private static readonly string[] ModeLabels = { "Nur VRAM", "RAM + VRAM", "Nur CPU" };

    private Dictionary<string, Dictionary<string, TestResult>> tests = new();
    private CancellationTokenSource? testCts;
    private Panel testArea = null!;
    /// <summary>Feste Zellen der Testtabelle: Kopf + drei Betriebsarten × fünf Spalten (werden nur neu beschriftet).</summary>
    private readonly Label[,] testCells = new Label[4, 5];
    private Label testNote = null!;

    // Spalten der Testtabelle (x, Breite) – Zahlen rechtsbündig
    private static readonly (int X, int W)[] TestColumns = { (14, 100), (114, 60), (174, 58), (232, 62), (294, 64) };

    private void BuildTestArea(Card card)
    {
        CardTitle(card, "Test");
        var sub = At(card, new Label { Text = $"{ModelTest.PromptTarget / 1024}k Prompt + {ModelTest.GenTokens} Token Antwort", AutoSize = true, ForeColor = ThemeColors.Dimmed }, 74, 14);
        paramTips.SetToolTip(sub, $"„Testen“ startet das Modell selbst, schickt einen Prompt mit etwa {ModelTest.PromptTarget:N0} Token und lässt {ModelTest.GenTokens} Token antworten. " +
                                  "Gemessen werden VRAM, RAM und das Tempo beim Lesen (Prompt) und Schreiben (Antwort).");
        string[] head = { "Betriebsart", "VRAM", "RAM", "Prompt", "Antwort" };
        string[] headTips =
        {
            "Wo das Modell lief. Hell = die oben gewählte Betriebsart",
            "Belegter Grafikspeicher während des Tests",
            "Zusätzlich belegter Arbeitsspeicher während des Tests",
            "Tempo beim Lesen des Prompts (Token pro Sekunde)",
            "Tempo beim Schreiben der Antwort (Token pro Sekunde) – das spürt man im Chat",
        };
        for (int r = 0; r < 4; r++)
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
        testNote = At(card, new Label { AutoSize = false, ForeColor = ThemeColors.Dimmed, UseMnemonic = false }, 14, 46 + 4 * 28 + 10, GRW - 28, 140);
    }

    // ================================================================== Schlüssel: Betriebsart und Startbefehl

    /// <summary>Betriebsart und Startbefehl des angezeigten (auch ungespeicherten) Stands; null = nicht testbar.</summary>
    private (string Mode, string Cmd)? CurrentTestKey()
    {
        if (current is not ModelItem mp) return null;
        if (IsExlCurrent && xEdited != null) return (xEdited.Hybrid ? ModeLabels[1] : ModeLabels[0], ExlKey(xEdited));
        if (mp.IsLlama && edited != null) return (ModeLabels[ModeOf(edited)], CmdKey(edited));
        if (mp.IsFlm && FlmBlockNow() is List<string> fb) return (FlmMode, LlamaSettings.CmdText(fb));
        if (mp.Model.Kind == "Strata" && mp.Block != null) return ("Strata", LlamaSettings.CmdText(mp.Block));
        return null;
    }

    /// <summary>Gespeicherter Test eines Modells in dieser Betriebsart – nur, wenn er mit genau diesem Startbefehl lief.</summary>
    private TestResult? TestFor(string id, string mode, string cmd) =>
        tests.GetValueOrDefault(id)?.GetValueOrDefault(mode) is TestResult r && r.Cmd == cmd ? r : null;

    // ================================================================== Anzeige

    /// <summary>Tabelle der Tests des gewählten Modells: je Betriebsart eine Zeile, die aktuelle hervorgehoben. Die Zellen bleiben, nur der Text wechselt.</summary>
    private void ShowTests()
    {
        for (int r = 1; r < 4; r++)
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
            int r = i + 1;
            bool now = m == mode;
            TestResult? t = mine.GetValueOrDefault(m);
            bool fits = t != null && (!now || t.Cmd == cmd);   // andere Betriebsarten: letzter Test, egal mit welchen Einstellungen
            if (now && t != null && t.Cmd != cmd) outdated = true;
            Color color = now ? ThemeColors.Text : ThemeColors.Dimmed;
            Color val = fits ? color : ThemeColors.Dimmed;
            void Set(int c, string text, Color col) { testCells[r, c].Text = text; testCells[r, c].ForeColor = col; }
            Set(0, m + (now && t != null && !fits ? " *" : ""), color);
            if (t == null) { Set(1, "–", ThemeColors.Dimmed); Set(2, "–", ThemeColors.Dimmed); Set(3, "–", ThemeColors.Dimmed); Set(4, "–", ThemeColors.Dimmed); continue; }
            Set(1, t.VramGb > 0.05 ? $"{t.VramGb:0.0} GB" : "–", val);
            Set(2, t.RamGb > 0.05 ? $"{t.RamGb:0.0} GB" : "–", val);
            Set(3, $"{t.PromptTps:0} t/s", val);
            Set(4, $"{t.GenTps:0.0} t/s", now && fits ? ThemeColors.Green : val);
            string tip = $"getestet am {t.Time:dd.MM.yyyy HH:mm}, geladen in {t.LoadSeconds:0} s" + (fits ? "" : " – mit anderen Einstellungen");
            for (int c = 0; c < 5; c++) paramTips.SetToolTip(testCells[r, c], tip);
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
            return new TestRequest("llama.cpp", cmd, "/health", mode, null, mp.Model.Id, ModelBlock.WithPrefix(mp.Model.Kind, ShownName(mp)));
        }
        if (IsExlCurrent)
        {
            if (!Setup.TabbyPresent()) { problem = "exllamav3 ist nicht installiert."; return null; }
            if (xEdited != null && xEdited.Context < TestContext) { problem = $"Für den Test braucht das Modell mindestens {TestContext / 1024}k Kontext (eingestellt: {xEdited.Context / 1024}k)."; return null; }
            return new TestRequest("exllamav3", cmd, "/health", mode, null, mp.Model.Id, ModelBlock.WithPrefix(mp.Model.Kind, ShownName(mp)));
        }
        if (mp.IsFlm)
        {
            if (!Flm.Present()) { problem = "FastFlowLM ist nicht installiert."; return null; }
            if (mp.FlmTag == null) { problem = "Im Eintrag fehlt „flm serve <Modell>“."; return null; }
            if (Flm.ReadContext(FlmBlockNow()!) is int fk && fk < TestContext) { problem = $"Für den Test braucht das Modell mindestens {TestContext / 1024}k Kontext (eingestellt: {fk / 1024}k)."; return null; }
            return new TestRequest("FastFlowLM", cmd, "/health", mode, null, mp.Model.Id, ModelBlock.WithPrefix("FastFlowLM", ShownName(mp)), mp.FlmTag);
        }
        if (!Setup.StrataPresent()) { problem = "Strata ist nicht installiert."; return null; }
        string? stop = mp.Block is { } b && Regex.Match(string.Join("\n", b), @"(?m)^    cmdStop:\s*(.+?)\s*$") is { Success: true } s ? s.Groups[1].Value : null;
        return new TestRequest("Strata", cmd, "/v1/models", mode, stop, mp.Model.Id, ModelBlock.WithPrefix("Strata", ShownName(mp)));
    }

    /// <summary>Kleinster Kontext für den Test: Prompt + Antwort + Reserve für Chat-Vorlage und Zählfehler, auf 1k aufgerundet.</summary>
    private static int TestContext => (ModelTest.PromptTarget + ModelTest.GenTokens + 1024 + 1023) / 1024 * 1024;

    /// <summary>Angezeigter Name (Formularstand) ohne Präfix, sonst der gespeicherte bzw. die ID.</summary>
    private string ShownName(ModelItem mp) => ModelBlock.WithoutPrefix(mp.Model.Name ?? mp.Model.Id);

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
            Status($"Test fertig ({r.Mode}): Prompt {r.PromptTps:0} t/s, Antwort {r.GenTps:0.0} t/s, VRAM {r.VramGb:0.0} GB, RAM {r.RamGb:0.0} GB, " +
                   $"geladen in {r.LoadSeconds:0} s. Der Testserver ist beendet; llama-swap lädt Modelle wieder bei Bedarf.", ThemeColors.Green);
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
