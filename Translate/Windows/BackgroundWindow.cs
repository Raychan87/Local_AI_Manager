namespace Local_AI_Translate;

/// <summary>
/// Stand der Hintergrund-Übersetzung (Tray-Menü „Hintergrund-Übersetzung anzeigen“): laufende Datei mit Seite, Schritt,
/// Fortschrittsbalken, bisheriger Dauer und geschätzter Restzeit, die wartenden und die zuletzt fertigen Dateien.
/// Schließen versteckt nur das Fenster – die Übersetzung läuft weiter. Die Höhe richtet sich nach dem Inhalt
/// (keine Bildlaufleiste).
/// </summary>
internal sealed class BackgroundWindow : Form
{
    private readonly BackgroundDocuments background;
    private readonly Label fileTitle, pageLine, timeLine, waitingTitle, resultsTitle;
    private readonly ProgressStrip bar;
    private readonly Button pauseButton, cancelButton, closeButton, clearButton;
    private readonly ToolTip tips = new();
    private readonly List<Control> rows = new();   // Zeilen der Warteschlange und der Ergebnisse (werden neu aufgebaut)
    private readonly System.Windows.Forms.Timer clock = new() { Interval = 1000 };
    private bool pending;

    public BackgroundWindow(BackgroundDocuments background, Icon icon)
    {
        this.background = background;
        Text = AppInfo.Versioned("Local AI Translate – Hintergrund-Übersetzung");
        Icon = icon;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = true;
        MinimizeBox = true;
        MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        BackColor = Palette.Background;
        ForeColor = Palette.Text;
        Font = Ui.BaseFont;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        HandleCreated += (_, _) => Dwm.TitleBar(Handle);
        Load += (_, _) => Skin.Apply(this);   // Form (Rund/Eckig) für alle Bedienelemente

        fileTitle = Section("");
        pageLine = Ui.RowLabel("", Palette.Text);
        bar = new ProgressStrip();
        timeLine = Ui.RowLabel("", Palette.Dimmed);
        waitingTitle = Section("Warteschlange");
        resultsTitle = Section("Zuletzt fertig");
        pauseButton = Ui.NewButton("Pause");
        cancelButton = Ui.NewButton("Diese Datei abbrechen");
        closeButton = Ui.NewButton("Schließen", primary: true);
        clearButton = Ui.NewButton("Liste leeren");
        Controls.AddRange(new Control[]
        {
            fileTitle, pageLine, bar, timeLine, pauseButton, cancelButton, waitingTitle, resultsTitle, closeButton, clearButton,
        });
        clearButton.Click += (_, _) => background.RemoveResult(null);
        pauseButton.Click += (_, _) => { if (background.Paused) background.Resume(); else background.Pause(); };
        cancelButton.Click += (_, _) =>
        {
            if (background.CurrentFile is not string file) return;
            string next = background.Waiting.Count > 0 ? " Die Warteschlange wird danach angehalten (weiter mit „Fortsetzen“)." : "";
            if (MessageBox.Show(this, $"Übersetzung von {Path.GetFileName(file)} abbrechen?{next}", "Hintergrund-Übersetzung",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                background.CancelCurrent();
        };
        closeButton.Click += (_, _) => Hide();
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
        FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Hide();
        };
        background.Changed += OnChanged;
        FormClosed += (_, _) => background.Changed -= OnChanged;
        clock.Tick += (_, _) => UpdateTimes();
        VisibleChanged += (_, _) => { clock.Enabled = Visible; if (Visible) Rebuild(); };
        Rebuild();
    }

    private int S(int px) => Ui.S(this, px);

    private static Label Section(string text) => new()
    {
        Text = text, Font = Ui.SectionFont, ForeColor = Palette.Accent, AutoSize = false, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false, BackColor = Color.Transparent,
    };

    /// <summary>Neben dem Infobereich zeigen (unten rechts) und nach vorn holen.</summary>
    public void ShowNearTray()
    {
        if (!Visible)
        {
            Rebuild();
            Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? Screen.FromControl(this).WorkingArea;
            Location = new Point(area.Right - Width - S(16), area.Bottom - Height - S(16));
            Show();
        }
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    /// <summary>Stand geändert – Ereignisse können gehäuft (Schritt-Meldungen) und aus anderen Threads kommen.</summary>
    private void OnChanged()
    {
        if (IsDisposed || !IsHandleCreated || pending) return;
        pending = true;
        BeginInvoke(() =>
        {
            pending = false;
            if (Visible) Rebuild();
        });
    }

    // ================================================================ Aufbau

    private void Rebuild()
    {
        foreach (Control c in rows) { Controls.Remove(c); c.Dispose(); }
        rows.Clear();

        int r = S(18), g = S(6), h = Ui.RowHeight(this), w = S(520), inner = w - 2 * r;
        int y = S(12);
        bool running = background.CurrentFile != null;
        bool waitingForResume = !running && background.Paused;   // zwischen zwei Dateien angehalten

        fileTitle.Text = running ? Path.GetFileName(background.CurrentFile)
            : waitingForResume ? "Pausiert" : "Keine Übersetzung im Hintergrund";
        fileTitle.ForeColor = running ? Palette.Accent : waitingForResume ? Palette.Yellow : Palette.Dimmed;
        fileTitle.SetBounds(r, y, inner, h);
        y += h;
        pageLine.Visible = bar.Visible = timeLine.Visible = cancelButton.Visible = running;
        pauseButton.Visible = running || waitingForResume;
        if (running)
        {
            pageLine.SetBounds(r, y, inner, h);
            y += h + S(2);
            bar.SetBounds(r, y, inner, S(10));
            y += S(10) + S(4);
            timeLine.SetBounds(r, y, inner, h);
            y += h;
            UpdateTimes();
        }
        else if (waitingForResume)
            y += Wrapped("Die Warteschlange ist angehalten. „Fortsetzen“ startet die nächste Datei.", Palette.Dimmed, r, y, inner);
        else
        {
            y += Wrapped("Dokumente übersetzen: Tray-Menü „Dokument übersetzen …“ oder im Explorer Rechtsklick auf eine PDF.",
                Palette.Dimmed, r, y, inner);
        }
        if (pauseButton.Visible)
        {
            // Pause / Fortsetzen und „Diese Datei abbrechen“ unter dem Stand der Datei
            pauseButton.Text = background.Paused ? "Fortsetzen" : "Pause";
            pauseButton.SetBounds(r, y + S(6), Ui.ButtonWidth(pauseButton), h);
            cancelButton.SetBounds(pauseButton.Right + g, y + S(6), Ui.ButtonWidth(cancelButton), h);
            y += h + S(6);
        }

        IReadOnlyList<string> waiting = background.Waiting;
        waitingTitle.Visible = waiting.Count > 0;
        if (waiting.Count > 0)
        {
            y += S(10);
            waitingTitle.Text = $"Warteschlange ({waiting.Count})";
            waitingTitle.SetBounds(r, y, inner, h);
            y += h;
            const int shown = 6;
            foreach (string file in waiting.Take(shown))
            {
                // „×“ rechts: diese Datei aus der Warteschlange nehmen
                LinkLabel remove = Link("×", "Aus der Warteschlange nehmen", () => background.RemoveWaiting(file));
                remove.Font = Ui.SectionFont;
                int removeW = remove.PreferredSize.Width;
                Row(Path.GetFileName(file), Palette.Text).SetBounds(r, y, inner - removeW - g, S(24));
                remove.Location = new Point(r + inner - removeW, y + (S(24) - remove.PreferredSize.Height) / 2);
                y += S(24);
            }
            if (waiting.Count > shown)
            {
                Row($"… und {waiting.Count - shown} weitere", Palette.Dimmed).SetBounds(r, y, inner, S(24));
                y += S(24);
            }
        }

        IReadOnlyList<BackgroundResult> results = background.Results;
        resultsTitle.Visible = results.Count > 0;
        if (results.Count > 0)
        {
            y += S(10);
            resultsTitle.SetBounds(r, y, inner, h);
            y += h;
            foreach (BackgroundResult result in results)
            {
                // Rechts neben der Meldung: „Öffnen“ (falls es die Datei gibt) und „×“ (Eintrag entfernen)
                LinkLabel remove = Link("×", "Aus der Liste entfernen", () => background.RemoveResult(result));
                remove.Font = Ui.SectionFont;
                int linksW = remove.PreferredSize.Width + g;
                LinkLabel? open = null;
                if (result.Output != null && File.Exists(result.Output))
                {
                    string output = result.Output;
                    open = Link("Öffnen", null, () => OpenFile(output));
                    linksW += open.PreferredSize.Width + g;
                }
                Color color = result.Output != null ? Palette.Text : Palette.Yellow;
                int textW = inner - linksW;
                int top = y + S(3);
                int textH = Wrapped($"{result.At:HH:mm}  {result.Message}", color, r, top, textW);
                int x = r + textW + g;
                if (open != null)
                {
                    open.Location = new Point(x, top);
                    x = open.Right + g;
                }
                remove.Location = new Point(x, top + (open?.PreferredSize.Height ?? S(22)) / 2 - remove.PreferredSize.Height / 2);
                y = top + textH + S(4);
            }
        }

        y += S(16);
        clearButton.Visible = results.Count > 0;
        int cw = Ui.ButtonWidth(closeButton);
        closeButton.SetBounds(w - r - cw, y, cw, h);
        clearButton.SetBounds(r, y, Ui.ButtonWidth(clearButton), h);
        y += h + S(16);

        // Höhe nach dem Inhalt (höchstens Bildschirm); unten rechts verankert bleiben, wenn das Fenster dort steht
        Rectangle screen = Screen.FromControl(this).WorkingArea;
        int oldBottom = Bottom;
        ClientSize = new Size(w, Math.Min(y, screen.Height - (Height - ClientSize.Height)));
        if (Visible && oldBottom > 0 && Math.Abs(oldBottom - (screen.Bottom - S(16))) < S(4))
            Top = screen.Bottom - S(16) - Height;
    }

    private Label Row(string text, Color color)
    {
        Label l = Ui.RowLabel(text, color);
        rows.Add(l);
        Controls.Add(l);
        return l;
    }

    /// <summary>Verweis in der Akzentfarbe (Teil der neu aufgebauten Zeilen).</summary>
    private LinkLabel Link(string text, string? tip, Action action)
    {
        var link = new LinkLabel
        {
            Text = text, AutoSize = true, Font = Ui.BaseFont, LinkColor = Palette.Accent, ActiveLinkColor = Palette.AccentHover,
            VisitedLinkColor = Palette.Accent, LinkBehavior = LinkBehavior.HoverUnderline, BackColor = Color.Transparent, UseMnemonic = false,
        };
        if (tip != null) tips.SetToolTip(link, tip);
        link.LinkClicked += (_, _) => action();
        rows.Add(link);
        Controls.Add(link);
        return link;
    }

    /// <summary>Mehrzeilige Beschriftung (bricht um statt zu kürzen); liefert ihre Höhe.</summary>
    private int Wrapped(string text, Color color, int x, int y, int width)
    {
        Label l = Row(text, color);
        l.AutoEllipsis = false;
        l.TextAlign = ContentAlignment.TopLeft;
        int height = Math.Max(S(22), TextRenderer.MeasureText(text, l.Font, new Size(width, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + S(2));
        l.SetBounds(x, y, width, height);
        return height;
    }

    /// <summary>Seite, Schritt, Dauer und Restzeit (jede Sekunde neu).</summary>
    private void UpdateTimes()
    {
        if (background.CurrentFile == null) return;
        int total = background.PageCount, done = background.PagesDone;
        string step = background.Step.Trim();
        pageLine.Text = total == 0
            ? step
            : $"{background.Unit} {Math.Min(done + 1, total)} von {total}" + (step.Length > 0 ? " · " + step : "");
        bar.Value = total == 0 ? 0 : (double)done / total;
        if (background.Halted)
        {
            pageLine.Text = total == 0 ? "Pausiert" : $"Pausiert vor {background.Unit} {Math.Min(done + 1, total)} von {total}";
            timeLine.Text = "Die Zeit läuft während der Pause nicht mit.";
            return;
        }
        if (background.Paused) pageLine.Text += (background.Unit == "Seite" ? " · hält nach dieser Seite an" : " · hält nach diesem Absatz an");
        TimeSpan elapsed = DateTime.Now - background.FileStarted;
        TimeSpan? left = background.Remaining;
        string rest = left switch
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

    private static void OpenFile(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { clock.Dispose(); tips.Dispose(); }
        base.Dispose(disposing);
    }

    /// <summary>Schlichter Fortschrittsbalken in den Farben des Designs.</summary>
    private sealed class ProgressStrip : Control
    {
        private double value;

        public ProgressStrip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        }

        /// <summary>Anteil 0 … 1.</summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public double Value
        {
            get => value;
            set { this.value = Math.Clamp(value, 0, 1); Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // Spur und Füllung wie ProgressLine: rund = Pille, eckig = Rechteck
            Graphics g = e.Graphics;
            int radius = Appearance.Shape == AppShape.Square ? 0 : Height / 2;
            Skin.FillFrame(g, ClientRectangle, radius, Skin.BackOf(Parent), Palette.IsDark ? Palette.Surface : Palette.Border, Color.Empty);
            int w = (int)Math.Round(Width * value);
            if (w > 0)
                Skin.FillFrame(g, new Rectangle(0, 0, Math.Max(w, Math.Min(Width, 2 * radius)), Height), radius, Color.Transparent, Palette.Accent, Color.Empty);
        }
    }
}
