namespace Local_AI_Translate;

/// <summary>
/// Tray-Programm: hält Hauptfenster, Einstellungsfenster, Popup und die globalen Auslöser (Hooks, Tastenkürzel).
/// Schließen der Fenster versteckt sie nur; beendet wird über das Tray-Menü.
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly Settings settings = Settings.Load();
    private readonly LlmClient llm = new();
    private readonly TextRecognizer recognizer;
    private readonly Icon icon;
    private readonly MainWindow window;
    private readonly Popup popup;
    private readonly Triggers triggers;
    private readonly NotifyIcon tray;
    private readonly ContextMenuStrip menu;
    private readonly BackgroundDocuments background;
    private readonly ToolStripMenuItem showBackground, cancelBackground;
    private SettingsWindow? settingsWindow;
    private BackgroundWindow? backgroundWindow;
    private Action? balloonClick;   // was ein Klick auf die zuletzt gezeigte Benachrichtigung tut
    private bool exiting, fetchingText, snipping;
    private string? lastDocument;   // zuletzt im Hintergrund übersetzte Datei (Klick auf die Benachrichtigung öffnet sie)

    public TrayApp(bool trayOnly)
    {
        llm.Configure(() => settings.SwapBase, settings.Key);
        Autostart.UpdatePath();
        ExplorerMenu.UpdatePath();
        icon = Icons.App();
        // Gemeinsames Aussehen aller Local-AI-Programme; ohne appearance.json gilt das bisherige Design dieses Programms
        Appearance.Load(settings.Theme);
        Appearance.Watch();
        Palette.Use();   // vor dem Anlegen der Fenster: sie übernehmen die Farben beim Erstellen
        recognizer = new TextRecognizer(new WindowsOcr(), new WindowsImageTools(), llm);

        window = new MainWindow(settings, llm, recognizer, icon, OpenSettings);
        _ = window.Handle;   // Handle sofort anlegen: ShowFromOutside marshalt darüber in den UI-Thread
        window.FormClosing += (_, e) =>
        {
            if (exiting || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            window.Hide();
            if (!settings.TrayHintShown)
            {
                settings.TrayHintShown = true;
                settings.Save();
                tray?.ShowBalloonTip(4000, "Local AI Translate", Lang.T("tray.stillRunning"), ToolTipIcon.Info);
            }
        };

        popup = new Popup(settings, llm, recognizer, (original, translation, kanji) =>
        {
            window.ShowAndFocus();
            window.ApplyResult(original, translation, kanji);
        });

        menu = new ContextMenuStrip { Renderer = new MenuRenderer(), ShowImageMargin = false };
        menu.Items.Add(MenuItem(Lang.T("common.open"), () => window.ShowAndFocus()));
        menu.Items.Add(MenuItem(Lang.T("tray.translateClipboard"), TranslateClipboard));
        menu.Items.Add(MenuItem(Lang.T("tray.translateSnip"), () => _ = SnipAsync(fromMenu: true)));
        menu.Items.Add(MenuItem(Lang.T("tray.translateDocument"), ChooseDocuments));
        showBackground = MenuItem(Lang.T("tray.showBackground"), ShowBackground);
        showBackground.Visible = false;
        menu.Items.Add(showBackground);
        cancelBackground = MenuItem(Lang.T("tray.cancelBackground"), () => background?.Cancel());
        cancelBackground.Visible = false;
        menu.Items.Add(cancelBackground);
        menu.Items.Add(MenuItem(Lang.T("tray.settings"), OpenSettings));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(MenuItem(Lang.T("common.exit"), Exit));
        tray = new NotifyIcon { Icon = icon, Text = "Local AI Translate", ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) window.ShowAndFocus(); };
        tray.BalloonTipClicked += (_, _) => balloonClick?.Invoke();

        background = new BackgroundDocuments(settings, llm, new WindowsOcr(), new WindowsImageTools());
        background.Progress += text =>
        {
            // Tooltip höchstens 127 Zeichen
            string tip = text.Length == 0 ? "Local AI Translate" : "Local AI Translate – " + text;
            tray.Text = tip.Length > 127 ? tip[..126] + "…" : tip;
            cancelBackground.Visible = text.Length > 0;
            showBackground.Visible = text.Length > 0 || background.Results.Count > 0;
        };
        // Liste geleert und nichts läuft: Menüeintrag ausblenden (Ereignis kann aus einem anderen Thread kommen)
        background.Changed += () =>
        {
            if (exiting || window.IsDisposed || !window.IsHandleCreated) return;
            window.BeginInvoke(() => showBackground.Visible = background.Running || background.Results.Count > 0);
        };
        background.Finished += (message, output) =>
        {
            lastDocument = output;
            balloonClick = OpenLastDocument;
            tray.ShowBalloonTip(6000, "Local AI Translate", message, output != null ? ToolTipIcon.Info : ToolTipIcon.Warning);
        };

        triggers = new Triggers();
        triggers.Fired += async (kind, point, source) => await OnTriggeredAsync(kind, point, source);
        triggers.SnipFired += () => _ = SnipAsync(fromMenu: false);
        triggers.SelectionMade += async (_, source) => await OnNextSelectionAsync(source);
        popup.WatchChanged += mode => triggers.WatchSelections(mode != SelectionWatch.Off, once: mode == SelectionWatch.Once);
        triggers.Configure(settings);
        settings.Changed += () =>
        {
            llm.Configure(() => settings.SwapBase, settings.Key);
            triggers.Configure(settings);
        };
        // Aussehen geändert (auch in Manager oder Chat): Ereignis kommt aus einem anderen Thread
        Appearance.Changed += OnAppearanceChanged;
        // „Wie System“ und „Wie Windows“: einem Wechsel in den Windows-Einstellungen sofort folgen
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        _ = ModelList.LoadAsync(llm, settings);
        if (!trayOnly) window.ShowAndFocus();
    }

    // ================================================================ Design

    private void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color)) return;
        Appearance.SystemAccentChanged();   // bei „Wie Windows“ → OnAppearanceChanged
        if (Appearance.Theme == AppTheme.System) OnAppearanceChanged();
    }

    private void OnAppearanceChanged()
    {
        if (!exiting && !window.IsDisposed && window.IsHandleCreated) window.BeginInvoke(ApplyTheme);
    }

    /// <summary>
    /// Aussehen nach der gemeinsamen Einstellung: alle Fenster sowie das Tray-Menü sofort umfärben, Titelleisten und
    /// Fensterecken anpassen und neu zeichnen (die Form wirkt beim Zeichnen).
    /// </summary>
    private void ApplyTheme()
    {
        ColorScheme old = Palette.Current;
        bool recolor = Palette.Use();
        var all = new List<Control?> { window, popup, settingsWindow, backgroundWindow, menu };
        foreach (Form f in Application.OpenForms) all.Add(f);   // auch offene Dialoge
        foreach (Control c in all.OfType<Control>().Distinct())
        {
            if (c.IsDisposed) continue;
            if (recolor) Palette.Recolor(c, old, Palette.Current);
            Skin.Refresh(c);   // Rahmen, Ecken und Bildlaufleisten (auch bei reinem Wechsel der Form)
        }
    }

    /// <summary>Zweiter Programmstart (z. B. Knopf im Manager): Fenster nach vorn holen. Aus einem Fremd-Thread.</summary>
    public void ShowFromOutside()
    {
        if (window.IsDisposed) return;
        window.BeginInvoke(() => window.ShowAndFocus());
    }

    // ================================================================ Dokumente im Hintergrund

    /// <summary>PDF oder Textdokument im Hintergrund übersetzen (Explorer-Kontextmenü, weiterer Programmstart). Aus jedem Thread.</summary>
    public void TranslateInBackground(string file)
    {
        if (window.IsDisposed) return;
        window.BeginInvoke(() =>
        {
            bool first = !background.Running;
            background.Add(file);
            if (first)
            {
                balloonClick = ShowBackground;
                tray.ShowBalloonTip(3000, "Local AI Translate", Lang.T("tray.backgroundStarted", Path.GetFileName(file)),
                    ToolTipIcon.Info);
            }
        });
    }

    /// <summary>Statusfenster der Hintergrund-Übersetzung zeigen (einmal angelegt, Schließen versteckt es nur).</summary>
    private void ShowBackground()
    {
        if (backgroundWindow is not { IsDisposed: false })
        {
            backgroundWindow = new BackgroundWindow(background, icon);
            _ = backgroundWindow.Handle;   // für BeginInvoke aus den Fortschritts-Ereignissen
        }
        backgroundWindow.ShowNearTray();
    }

    private void ChooseDocuments()
    {
        using var dialog = new OpenFileDialog
        {
            Title = Lang.T("tray.chooseTitle"), Multiselect = true,
            Filter = Lang.T("tray.filter.all") + $"|*.pdf;{string.Join(";", TextDocument.Extensions.Select(e => "*" + e))}|PDF (*.pdf)|*.pdf|" +
                     Lang.T("main.filter.text") + $"|{string.Join(";", TextDocument.Extensions.Select(e => "*" + e))}",
        };
        if (dialog.ShowDialog() != DialogResult.OK) return;
        foreach (string file in dialog.FileNames) TranslateInBackground(file);
    }

    private void OpenLastDocument()
    {
        if (lastDocument == null || !File.Exists(lastDocument)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(lastDocument) { UseShellExecute = true }); }
        catch { }
    }

    // ================================================================ Auslöser

    private async Task OnTriggeredAsync(TriggerKind kind, Point point, IntPtr source)
    {
        if (fetchingText) return;   // läuft schon (z. B. Strg+C+C+C)
        fetchingText = true;
        Selection.Result result;
        try
        {
            result = kind == TriggerKind.CtrlCC ? await Selection.FromClipboardAsync() : await Selection.CopyAsync(source);
        }
        finally { fetchingText = false; }

        if (result.Text == null)
        {
            popup.ShowMessage(point, result.Hint ?? Lang.T("tray.noSelection"));
            return;
        }
        string text = settings.JoinLines ? TextLines.Join(result.Text) : result.Text.Trim();
        popup.ShowAt(point, text, source);
    }

    /// <summary>Popup → „Nächste Markierung“ oder „Live“: der eben mit der Maus markierte Text kommt ins offene Popup.</summary>
    private async Task OnNextSelectionAsync(IntPtr source)
    {
        if (!popup.Visible) return;
        if (fetchingText) { popup.Rearm(); return; }   // holt gerade schon Text: diese Markierung auslassen, weiter warten
        fetchingText = true;
        Selection.Result result;
        try
        {
            await Task.Delay(80);   // das Programm die Markierung erst fertig setzen lassen (Doppelklick, Ziehen)
            result = await Selection.CopyAsync(source);
        }
        finally { fetchingText = false; }

        if (!popup.Visible) return;   // inzwischen geschlossen
        if (result.Text == null) { popup.SelectionFailed(result.Hint ?? Lang.T("tray.noSelection")); return; }
        popup.TakeSelection(settings.JoinLines ? TextLines.Join(result.Text) : result.Text.Trim(), source);
    }

    /// <summary>Bildschirmausschnitt wählen; der Text darin wird im Popup am Ausschnitt erkannt und übersetzt.</summary>
    private async Task SnipAsync(bool fromMenu)
    {
        if (snipping) return;
        snipping = true;
        try
        {
            popup.Hide();
            if (fromMenu) await Task.Delay(250);   // Tray-Menü erst ausblenden lassen, sonst ist es mit im Bild
            (Bitmap Image, Rectangle Area)? result = await SnipOverlay.SelectAsync();
            if (result is not (Bitmap image, Rectangle area)) return;
            byte[] png;
            using (image) png = Images.ToPng(image);
            popup.ShowImageAt(area, png);
        }
        finally { snipping = false; }
    }

    // ================================================================ Fenster

    private void OpenSettings()
    {
        if (settingsWindow is { IsDisposed: false })
        {
            if (settingsWindow.WindowState == FormWindowState.Minimized) settingsWindow.WindowState = FormWindowState.Normal;
            settingsWindow.Activate();
            return;
        }
        settingsWindow = new SettingsWindow(settings, llm, recognizer.System, icon);
        settingsWindow.FormClosed += (_, _) => settingsWindow = null;
        settingsWindow.RestartRequested += Restart;
        settingsWindow.Show();
    }

    private void TranslateClipboard()
    {
        string text = "";
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch { }
        byte[]? png = text.Length == 0 ? MainWindow.ClipboardImage() : null;
        window.ShowAndFocus();
        if (text.Trim().Length > 0) window.TranslateText(text);
        else if (png != null) window.TranslateImage(png);
    }

    /// <summary>Neu starten (nach dem Sprachwechsel): neue Instanz mit --restart wartet, bis diese beendet ist.</summary>
    private void Restart()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--restart") { UseShellExecute = false }); }
        catch (Exception ex) { AppLog.Error(ex); return; }
        Exit();
    }

    private void Exit()
    {
        exiting = true;
        background.Cancel();
        tray.Visible = false;
        settingsWindow?.Close();
        backgroundWindow?.Dispose();
        popup.Close();
        window.Close();
        ExitThread();
    }

    private static ToolStripMenuItem MenuItem(string text, Action action)
    {
        var item = new ToolStripMenuItem(text) { ForeColor = Palette.Text };
        item.Click += (_, _) => action();
        return item;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            Appearance.Changed -= OnAppearanceChanged;
            triggers.Dispose();
            tray.Visible = false;
            tray.Dispose();
            llm.Dispose();
        }
        base.Dispose(disposing);
    }
}
