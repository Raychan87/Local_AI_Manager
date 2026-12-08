using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Local_AI_Translate;

/// <summary>
/// Stand der Hintergrund-Übersetzung (Tray-Menü „Hintergrund-Übersetzung anzeigen“): laufende Datei mit Seite, Schritt,
/// Fortschrittsbalken, bisheriger Dauer und geschätzter Restzeit; Pause/Fortsetzen und „Diese Datei abbrechen“; die
/// wartenden Dateien (je mit „×“) und die zuletzt fertigen (mit „Öffnen“ und „×“, „Liste leeren“).
/// Schließen versteckt nur das Fenster – die Übersetzung läuft weiter. Die Höhe richtet sich nach dem Inhalt.
/// </summary>
internal sealed class BackgroundWindow : Window
{
    private const int ShownWaiting = 6;
    private readonly BackgroundDocuments background;
    private readonly TextBlock fileTitle, pageLine, timeLine, idleHint;
    private readonly ProgressBar bar;
    private readonly Button pauseButton, cancelButton, clearButton;
    private readonly StackPanel fileButtons, waitingPanel, resultsPanel;
    private readonly TextBlock waitingTitle, resultsTitle;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool pending;

    /// <summary>Beim Beenden des Programms wirklich schließen (sonst versteckt Schließen nur).</summary>
    public bool AllowClose { get; set; }

    public BackgroundWindow(BackgroundDocuments background, WindowIcon? icon)
    {
        this.background = background;
        Title = AppInfo.Versioned("Local AI Translate – Hintergrund-Übersetzung");
        if (icon != null) Icon = icon;
        Width = 540;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        fileTitle = new TextBlock { Classes = { "section" }, TextTrimming = TextTrimming.CharacterEllipsis };
        pageLine = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0) };
        bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 10, Margin = new Thickness(0, 6, 0, 2) };
        timeLine = new TextBlock { Classes = { "dimmed" } };
        idleHint = new TextBlock { Classes = { "hint" } };
        pauseButton = new Button { Content = "Pause" };
        cancelButton = new Button { Content = "Diese Datei abbrechen" };
        fileButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        fileButtons.Children.Add(pauseButton);
        fileButtons.Children.Add(cancelButton);
        waitingTitle = new TextBlock { Classes = { "section" }, Margin = new Thickness(0, 16, 0, 4) };
        waitingPanel = new StackPanel { Spacing = 2 };
        resultsTitle = new TextBlock { Classes = { "section" }, Text = "Zuletzt fertig", Margin = new Thickness(0, 16, 0, 4) };
        resultsPanel = new StackPanel { Spacing = 4 };
        clearButton = new Button { Content = "Liste leeren" };
        var closeButton = new Button { Content = "Schließen", Classes = { "accent" }, HorizontalAlignment = HorizontalAlignment.Right };
        var bottom = new DockPanel { Margin = new Thickness(0, 18, 0, 0) };
        DockPanel.SetDock(clearButton, Dock.Left);
        bottom.Children.Add(clearButton);
        bottom.Children.Add(closeButton);

        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 16) };
        foreach (Control c in new Control[] { fileTitle, pageLine, bar, timeLine, idleHint, fileButtons, waitingTitle, waitingPanel, resultsTitle, resultsPanel, bottom })
            root.Children.Add(c);
        Content = root;

        pauseButton.Click += (_, _) => { if (background.Paused) background.Resume(); else background.Pause(); };
        cancelButton.Click += async (_, _) =>
        {
            if (background.CurrentFile is not string file) return;
            string next = background.Waiting.Count > 0 ? " Die Warteschlange wird danach angehalten (weiter mit „Fortsetzen“)." : "";
            if (await Ask($"Übersetzung von {Path.GetFileName(file)} abbrechen?{next}")) background.CancelCurrent();
        };
        clearButton.Click += (_, _) => background.RemoveResult(null);
        closeButton.Click += (_, _) => Hide();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Hide(); } };
        Closing += (_, e) =>
        {
            if (AllowClose) return;
            e.Cancel = true;
            Hide();
        };
        background.Changed += OnChanged;
        Closed += (_, _) => { background.Changed -= OnChanged; clock.Stop(); };
        clock.Tick += (_, _) => UpdateTimes();
        Opened += (_, _) => clock.Start();
        Rebuild();
    }

    /// <summary>Zeigen und nach vorn holen.</summary>
    public void ShowAndFocus()
    {
        Rebuild();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        clock.Start();
    }

    /// <summary>Stand geändert – Ereignisse können gehäuft (Schritt-Meldungen) und aus anderen Threads kommen.</summary>
    private void OnChanged()
    {
        if (pending) return;
        pending = true;
        Dispatcher.UIThread.Post(() =>
        {
            pending = false;
            if (IsVisible) Rebuild();
        });
    }

    private void Rebuild()
    {
        bool running = background.CurrentFile != null;
        bool waitingForResume = !running && background.Paused;   // zwischen zwei Dateien angehalten
        fileTitle.Text = running ? Path.GetFileName(background.CurrentFile)
            : waitingForResume ? "Pausiert" : "Keine Übersetzung im Hintergrund";
        SetColor(fileTitle, running ? null : waitingForResume ? "yellow" : "dimmed");
        pageLine.IsVisible = bar.IsVisible = timeLine.IsVisible = cancelButton.IsVisible = running;
        fileButtons.IsVisible = running || waitingForResume;
        pauseButton.Content = background.Paused ? "Fortsetzen" : "Pause";
        idleHint.IsVisible = !running;
        idleHint.Text = waitingForResume
            ? "Die Warteschlange ist angehalten. „Fortsetzen“ startet die nächste Datei."
            : "Dokumente übersetzen: Tray-Menü „Dokument übersetzen …“ oder im Dateimanager Rechtsklick auf eine PDF → „Öffnen mit“ → „Mit Local AI übersetzen“.";
        UpdateTimes();

        IReadOnlyList<string> waiting = background.Waiting;
        waitingTitle.IsVisible = waitingPanel.IsVisible = waiting.Count > 0;
        waitingTitle.Text = $"Warteschlange ({waiting.Count})";
        waitingPanel.Children.Clear();
        foreach (string file in waiting.Take(ShownWaiting))
            waitingPanel.Children.Add(Row(new TextBlock { Text = Path.GetFileName(file), TextTrimming = TextTrimming.CharacterEllipsis },
                RemoveButton("Aus der Warteschlange nehmen", () => background.RemoveWaiting(file))));
        if (waiting.Count > ShownWaiting)
            waitingPanel.Children.Add(new TextBlock { Classes = { "dimmed" }, Text = $"… und {waiting.Count - ShownWaiting} weitere" });

        IReadOnlyList<BackgroundResult> results = background.Results;
        resultsTitle.IsVisible = resultsPanel.IsVisible = clearButton.IsVisible = results.Count > 0;
        resultsPanel.Children.Clear();
        foreach (BackgroundResult result in results)
        {
            var text = new TextBlock { Text = $"{result.At:HH:mm}  {result.Message}", TextWrapping = TextWrapping.Wrap };
            if (result.Output == null) SetColor(text, "yellow");
            var links = new List<Control>();
            if (result.Output != null && File.Exists(result.Output))
            {
                string output = result.Output;
                var open = new Button { Content = "Öffnen", Padding = new Thickness(10, 2), MinHeight = 26, VerticalAlignment = VerticalAlignment.Top };
                open.Click += (_, _) => Desktop.Open(output);
                links.Add(open);
            }
            links.Add(RemoveButton("Aus der Liste entfernen", () => background.RemoveResult(result)));
            resultsPanel.Children.Add(Row(text, links.ToArray()));
        }
    }

    /// <summary>Zeile: Text links (füllt), Knöpfe rechts oben.</summary>
    private static DockPanel Row(Control text, params Control[] right)
    {
        var row = new DockPanel();
        for (int i = right.Length - 1; i >= 0; i--)
        {
            right[i].Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(right[i], Dock.Right);
            row.Children.Add(right[i]);
        }
        text.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(text);
        return row;
    }

    private static Button RemoveButton(string tip, Action action)
    {
        var b = new Button { Content = "×", Padding = new Thickness(8, 0), MinHeight = 26, FontSize = 16, VerticalAlignment = VerticalAlignment.Top };
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => action();
        return b;
    }

    /// <summary>Seite, Schritt, Dauer und Restzeit (jede Sekunde neu).</summary>
    private void UpdateTimes()
    {
        if (background.CurrentFile == null) return;
        int total = background.PageCount, done = background.PagesDone;
        bar.Value = total == 0 ? 0 : (double)done / total;
        if (background.Halted)
        {
            pageLine.Text = total == 0 ? "Pausiert" : $"Pausiert vor {background.Unit} {Math.Min(done + 1, total)} von {total}";
            timeLine.Text = "Die Zeit läuft während der Pause nicht mit.";
            return;
        }
        string step = background.Step.Trim();
        pageLine.Text = (total == 0 ? step : $"{background.Unit} {Math.Min(done + 1, total)} von {total}" + (step.Length > 0 ? " · " + step : ""))
                        + (background.Paused ? (background.Unit == "Seite" ? " · hält nach dieser Seite an" : " · hält nach diesem Absatz an") : "");
        TimeSpan elapsed = DateTime.Now - background.FileStarted;
        string rest = background.Remaining switch
        {
            null => "Restzeit wird ermittelt …",
            { TotalSeconds: < 60 } => "noch weniger als 1 Min.",
            { TotalHours: >= 1 } t => $"noch etwa {(int)t.TotalHours} Std. {t.Minutes} Min.",
            TimeSpan t => $"noch etwa {Math.Ceiling(t.TotalMinutes)} Min.",
        };
        timeLine.Text = $"Bisher {Duration(elapsed)} · {rest}";
    }

    private static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    private static void SetColor(TextBlock label, string? color)
    {
        foreach (string c in new[] { "dimmed", "yellow", "red", "green" }) label.Classes.Set(c, c == color);
    }

    /// <summary>Ja/Nein-Rückfrage als kleines Fenster.</summary>
    private async Task<bool> Ask(string question)
    {
        bool yes = false;
        var dialog = new Window
        {
            Title = "Hintergrund-Übersetzung", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Icon = Icon,
        };
        var yesButton = new Button { Content = "Abbrechen", Classes = { "accent" } };
        var noButton = new Button { Content = "Weiter übersetzen" };
        yesButton.Click += (_, _) => { yes = true; dialog.Close(); };
        noButton.Click += (_, _) => dialog.Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(noButton);
        buttons.Children.Add(yesButton);
        var panel = new StackPanel { Margin = new Thickness(18, 16) };
        panel.Children.Add(new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(buttons);
        dialog.Content = panel;
        await dialog.ShowDialog(this);
        return yes;
    }
}
