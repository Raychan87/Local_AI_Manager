namespace Local_AI_Translate;

/// <summary>Fertig übersetzte (oder abgebrochene) Datei im Hintergrund: Meldung, Ergebnisdatei (null bei Fehler/Abbruch).</summary>
internal sealed record BackgroundResult(string Message, string? Output, DateTime At);

/// <summary>
/// Dokumente im Hintergrund übersetzen (Tray-Menü „Dokument übersetzen …“, Explorer-Kontextmenü): eine Datei nach der
/// anderen, ohne Ansicht. Ergebnis neben dem Original („Name.de.pdf“, Zielsprache aus den Einstellungen, Quellsprache je
/// Seite erkannt); Textdokumente (DOCX, DOC, ODT, TXT, Markdown, AsciiDoc) Absatz für Absatz, im selben Format.
/// Eigene Texterkennung, damit sich Hauptfenster und Hintergrund nicht in die Quere kommen.
/// Läuft im UI-Thread (async); die Ereignisse kommen dort an (Schritt-Meldungen evtl. aus anderen Threads). Den Stand
/// zeigt das Statusfenster des jeweiligen Systems (BackgroundWindow).
/// </summary>
internal sealed class BackgroundDocuments
{
    private const int KeptResults = 5;

    private readonly Settings settings;
    private readonly IImageTools tools;
    private readonly DocumentTranslator translator;
    private readonly TextDocumentTranslator textTranslator;
    private readonly Queue<string> queue = new();
    private readonly List<BackgroundResult> results = new();
    private CancellationTokenSource? cts;

    /// <param name="ocr">Eigene Texterkennung des Systems (nicht die des Hauptfensters).</param>
    public BackgroundDocuments(Settings settings, LlmClient llm, ISystemOcr ocr, IImageTools tools)
    {
        this.settings = settings;
        this.tools = tools;
        var recognizer = new TextRecognizer(ocr, tools, llm);
        var blocks = new BlockTranslator(llm);
        translator = new DocumentTranslator(recognizer, blocks, tools);
        textTranslator = new TextDocumentTranslator(blocks);
    }

    public bool Running { get; private set; }

    // ---------------------------------------------------------------- Stand der laufenden Datei

    /// <summary>Datei, die gerade übersetzt wird; null = keine.</summary>
    public string? CurrentFile { get; private set; }
    /// <summary>Einheit des Fortschritts: „Seite“ bei PDFs, „Absatz“ bei Textdokumenten.</summary>
    public string Unit { get; private set; } = Lang.T("bg.unit.page");
    /// <summary>Seiten (bzw. Absätze) der Datei (0 = noch nicht geöffnet).</summary>
    public int PageCount { get; private set; }
    /// <summary>Fertige Seiten der Datei.</summary>
    public int PagesDone { get; private set; }
    /// <summary>Was gerade geschieht (z. B. „Lese die Seite …“, „speichere …“).</summary>
    public string Step { get; private set; } = "";
    /// <summary>Beginn der laufenden Datei.</summary>
    public DateTime FileStarted { get; private set; }
    private DateTime lastPageDone;

    /// <summary>Wartende Dateien (vollständige Pfade, in Reihenfolge).</summary>
    public IReadOnlyList<string> Waiting => queue.ToList();
    /// <summary>Zuletzt fertige Dateien, neueste zuerst (höchstens fünf).</summary>
    public IReadOnlyList<BackgroundResult> Results => results;

    /// <summary>
    /// Geschätzte Restzeit der laufenden Datei: Schnitt der fertigen Seiten mal offene Seiten, abzüglich der Zeit, die
    /// an der aktuellen Seite schon vergangen ist. Null = noch keine Seite fertig (kein Schnitt).
    /// </summary>
    public TimeSpan? Remaining
    {
        get
        {
            if (CurrentFile == null || PagesDone == 0 || PageCount == 0) return null;
            double perPage = (lastPageDone - FileStarted).TotalSeconds / PagesDone;
            double left = perPage * (PageCount - PagesDone) - (DateTime.Now - lastPageDone).TotalSeconds;
            return TimeSpan.FromSeconds(Math.Max(0, left));
        }
    }

    /// <summary>Fortschritt für den Tray-Tooltip, z. B. „Buch.pdf: Seite 3/40“; leer = fertig.</summary>
    public event Action<string>? Progress;

    /// <summary>Stand geändert (Seite, Schritt, Warteschlange, Ergebnis) – für das Statusfenster.</summary>
    public event Action? Changed;

    /// <summary>Eine Datei ist fertig: Meldung für die Benachrichtigung und übersetzte Datei (null bei Fehler oder Abbruch).</summary>
    public event Action<string, string?>? Finished;

    /// <summary>Datei einreihen (doppelte werden übergangen).</summary>
    public void Add(string path)
    {
        if (queue.Contains(path, StringComparer.OrdinalIgnoreCase)
            || string.Equals(CurrentFile, path, StringComparison.OrdinalIgnoreCase)) return;
        queue.Enqueue(path);
        Changed?.Invoke();
        if (!Running) _ = RunAsync();
    }

    /// <summary>Ergebnis aus der Liste „Zuletzt fertig“ nehmen; null = alle.</summary>
    public void RemoveResult(BackgroundResult? result)
    {
        if (result == null) results.Clear();
        else results.Remove(result);
        Changed?.Invoke();
    }

    /// <summary>Laufende Übersetzung abbrechen und die Warteschlange leeren (Tray-Menü, Programmende).</summary>
    public void Cancel()
    {
        queue.Clear();
        cts?.Cancel();
        Resume();
        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- Pause, einzeln abbrechen

    /// <summary>Pause gewünscht: Die laufende Seite (bzw. der laufende Absatz) wird noch fertig, danach hält alles an (auch vor der nächsten Datei).</summary>
    public bool Paused { get; private set; }
    /// <summary>Steht tatsächlich still (wartet auf „Fortsetzen“); false, solange die letzte Seite vor der Pause noch läuft.</summary>
    public bool Halted { get; private set; }
    private TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Nach der aktuellen Seite anhalten.</summary>
    public void Pause()
    {
        if (Paused || !Running) return;
        Paused = true;
        resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Changed?.Invoke();
    }

    /// <summary>Weitermachen (nächste Seite bzw. nächste Datei der Warteschlange).</summary>
    public void Resume()
    {
        if (!Paused) return;
        Paused = false;
        resume.TrySetResult();
        Changed?.Invoke();
    }

    /// <summary>Nur die laufende Datei abbrechen; die Warteschlange bleibt und wird angehalten (weiter mit „Fortsetzen“).</summary>
    public void CancelCurrent()
    {
        if (CurrentFile == null) return;
        if (queue.Count > 0) Pause();
        cts?.Cancel();
        Changed?.Invoke();
    }

    /// <summary>Wartende Datei aus der Warteschlange nehmen.</summary>
    public void RemoveWaiting(string path)
    {
        List<string> rest = queue.Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase)).ToList();
        queue.Clear();
        foreach (string p in rest) queue.Enqueue(p);
        // Angehalten vor der nächsten Datei und nichts mehr da: die Pause hat keinen Zweck mehr
        if (queue.Count == 0 && CurrentFile == null) Resume();
        Changed?.Invoke();
    }

    /// <summary>
    /// Bei Pause hier warten, bis „Fortsetzen“ kommt (Abbrechen der Datei beendet das Warten). Die Wartezeit zählt nicht
    /// zur Dauer der Datei, damit Restzeit und „Bisher“ stimmen.
    /// </summary>
    private async Task WaitWhilePausedAsync(CancellationToken ct)
    {
        if (!Paused) return;
        DateTime since = DateTime.Now;
        Halted = true;
        string step = Step;
        SetStep(Lang.T("bg.step.paused"));
        Progress?.Invoke(CurrentFile != null ? $"{Path.GetFileName(CurrentFile)}: {Lang.T("bg.step.paused")}" : Lang.T("bg.step.paused"));
        try { await resume.Task.WaitAsync(ct); }
        finally
        {
            Halted = false;
            TimeSpan paused = DateTime.Now - since;
            FileStarted += paused;
            lastPageDone += paused;
            Step = step;
        }
    }

    private async Task RunAsync()
    {
        Running = true;
        while (queue.Count > 0)
        {
            // Angehalten (z. B. nach „Diese Datei abbrechen“): erst nach „Fortsetzen“ die nächste Datei
            await WaitWhilePausedAsync(CancellationToken.None);
            if (queue.Count == 0) break;
            string path = queue.Dequeue();
            string name = Path.GetFileName(path);
            CurrentFile = path;
            PageCount = PagesDone = 0;
            FileStarted = lastPageDone = DateTime.Now;
            SetStep(Lang.T("bg.step.opening"));
            using var token = cts = new CancellationTokenSource();
            Unit = TextDocument.IsSupported(path) ? Lang.T("bg.unit.paragraph") : Lang.T("bg.unit.page");
            try
            {
                if (TextDocument.IsSupported(path)) { await RunTextDocumentAsync(path, name, token.Token); continue; }
                using var job = new DocumentJob(PdfFile.Open(path));
                PageCount = job.Pages.Count;
                Language target = Languages.Target(settings.TargetLanguage);
                foreach (DocumentPage page in job.Pages)
                {
                    await WaitWhilePausedAsync(token.Token);
                    string waiting = queue.Count > 0 ? " " + Lang.T("bg.waiting", queue.Count) : "";
                    Progress?.Invoke($"{name}: {Lang.T("bg.unit.page")} {page.Index + 1}/{job.Pages.Count}{waiting}");
                    Changed?.Invoke();
                    await translator.TranslatePageAsync(job, page, null, target, settings, SetStep, _ => { }, live: false, token.Token);
                    PagesDone++;
                    lastPageDone = DateTime.Now;
                }
                Progress?.Invoke($"{name}: {Lang.T("bg.step.saving")}");
                SetStep(Lang.T("bg.step.saving"));
                string output = job.OutputPath(target, ".pdf");
                await Task.Run(() =>
                {
                    job.Save(output, tools);
                    if (settings.DocumentTextFile) job.SaveText(Path.ChangeExtension(output, ".txt"));
                });
                int failed = job.Pages.Count(p => p.State == PageState.Failed);
                string? error = job.Pages.FirstOrDefault(p => p.State == PageState.Failed)?.Error;
                Finish(failed == 0
                    ? Lang.T("bg.done", name, Path.GetFileName(output))
                    : Lang.T(failed == 1 ? "bg.donePageFailed" : "bg.donePagesFailed", name, failed, error,
                          Path.GetFileName(output)), output);
            }
            catch (OperationCanceledException) { Finish(Lang.T("bg.cancelled", name), null); }
            catch (DocumentException ex) { Finish($"{name}: {ex.Message}", null); }
            catch (Exception ex) { AppLog.Error(ex); Finish($"{name}: {Errors.Describe(ex)}", null); }
            finally
            {
                cts = null;
                CurrentFile = null;
                Changed?.Invoke();
            }
        }
        Running = false;
        Paused = Halted = false;
        CurrentFile = null;
        Step = "";
        Progress?.Invoke("");
        Changed?.Invoke();
    }

    /// <summary>
    /// Textdokument (DOCX, DOC, ODT, TXT, Markdown, AsciiDoc): Absatz für Absatz übersetzen, gespeichert im selben Format
    /// neben dem Original („Name.de.docx“; DOC wird DOCX). Fehler und Abbruch meldet <see cref="RunAsync"/>.
    /// </summary>
    private async Task RunTextDocumentAsync(string path, string name, CancellationToken ct)
    {
        TextDocument doc = await Task.Run(() => TextDocument.Open(path), ct);
        PageCount = doc.Visible.Count();
        Language target = Languages.Target(settings.TargetLanguage);
        string Waiting() => queue.Count > 0 ? " " + Lang.T("bg.waiting", queue.Count) : "";
        Progress?.Invoke($"{name}: {Lang.T("bg.unit.paragraph")} 1/{PageCount}{Waiting()}");
        await textTranslator.TranslateAsync(doc, null, target, settings,
            s =>
            {
                if (s.Hidden) return;
                PagesDone++;
                lastPageDone = DateTime.Now;
                Progress?.Invoke($"{name}: {Lang.T("bg.unit.paragraph")} {Math.Min(PagesDone + 1, PageCount)}/{PageCount}{Waiting()}");
                Changed?.Invoke();
            },
            m => SetStep(Translator.IsLoadingStatus(m) ? m : ""), ct, WaitWhilePausedAsync);
        Progress?.Invoke($"{name}: {Lang.T("bg.step.saving")}");
        SetStep(Lang.T("bg.step.saving"));
        string output = doc.OutputPath(target);
        await Task.Run(() => doc.Save(output), CancellationToken.None);
        int failed = doc.Visible.Count(s => s.State == SegmentState.Failed);
        Finish(failed == 0
            ? Lang.T("bg.done", name, Path.GetFileName(output))
            : Lang.T(failed == 1 ? "bg.doneParagraphKept" : "bg.doneParagraphsKept", name, failed,
                  Path.GetFileName(output)), output);
    }

    /// <summary>Schritt merken (Meldungen der Erkennung und Übersetzung); kann aus einem anderen Thread kommen.</summary>
    private void SetStep(string step)
    {
        Step = step;
        Changed?.Invoke();
    }

    private void Finish(string message, string? output)
    {
        results.Insert(0, new BackgroundResult(message, output, DateTime.Now));
        if (results.Count > KeptResults) results.RemoveAt(results.Count - 1);
        Finished?.Invoke(output != null ? message + " " + Lang.T("bg.clickToOpen") : message, output);
        Changed?.Invoke();
    }
}
