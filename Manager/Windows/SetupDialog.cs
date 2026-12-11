namespace Local_AI_Manager;

/// <summary>
/// Startdialog, wenn Teile fehlen: je Teil ein Haken (Pflicht = fest an), dann der Reihe nach installieren.
/// Optionale Teile, die abgewählt bleiben, kann man "nicht mehr anbieten" lassen (Data\manager.json).
/// </summary>
internal sealed class SetupDialog : Form
{
    private readonly Updater updater;
    private readonly SwapClient swap;
    private readonly List<(Tool W, CheckBox MakeCheckBox)> parts = new();
    private readonly Label status;
    private readonly Button install, later;
    private readonly CheckBox dontAskAgain;
    private readonly System.Windows.Forms.Timer label = new() { Interval = 400 };

    public List<string> Error { get; } = new();
    public bool Installed { get; private set; }

    public SetupDialog(Updater updater, SwapClient swap, IReadOnlyList<Tool> missingList, Icon icon)
    {
        this.updater = updater;
        this.swap = swap;
        Text = AppInfo.Versioned("Local AI Manager – Einrichtung");
        Icon = icon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = ThemeColors.Background;
        ForeColor = ThemeColors.Text;
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Font;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(18);
        HandleCreated += (_, _) => Dwm.TitleBar(Handle);
        Load += (_, _) => Skin.Apply(this);   // Form (Rund/Eckig) für alle Bedienelemente

        var column = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
        };
        Controls.Add(column);

        column.Controls.Add(new Label
        {
            Text = "Es fehlen noch Teile. Was soll jetzt installiert werden?",
            Font = new Font("Segoe UI Semibold", 11.5f), AutoSize = true, Margin = new Padding(0, 0, 0, 10),
        });
        foreach (Tool w in missingList)
        {
            bool required = Updater.Required(w);
            var check = new CheckBox
            {
                Text = updater.GetName(w) + (required ? "  (Pflicht)" : "  (optional)"),
                Checked = required || w is Tool.LlamaCpp or Tool.ComfyUI or Tool.Ffmpeg or Tool.Flm or Tool.SearXng,
                Enabled = !required,
                AutoSize = true, ForeColor = ThemeColors.Text, Margin = new Padding(0, 6, 0, 0),
                Font = new Font("Segoe UI Semibold", 10f),
            };
            column.Controls.Add(check);
            column.Controls.Add(new Label
            {
                Text = Updater.Description(w), AutoSize = true, MaximumSize = new Size(520, 0),
                ForeColor = ThemeColors.Dimmed, Margin = new Padding(22, 0, 0, 2),
            });
            parts.Add((w, check));
        }

        dontAskAgain = new CheckBox
        {
            Text = "Abgewählte optionale Teile nicht mehr anbieten (geht später im Statusfenster unter „Versionen“)",
            AutoSize = true, MaximumSize = new Size(540, 0), ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, 14, 0, 0),
            Visible = missingList.Any(w => !Updater.Required(w)),
        };
        column.Controls.Add(dontAskAgain);

        status = new Label { AutoSize = true, MaximumSize = new Size(540, 0), ForeColor = ThemeColors.Yellow, Margin = new Padding(0, 12, 0, 0) };
        column.Controls.Add(status);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Margin = new Padding(0, 14, 0, 0) };
        install = MakeButton("Installieren", ThemeColors.AccentDark);
        later = MakeButton("Später", ThemeColors.Surface);
        buttons.Controls.Add(install);
        buttons.Controls.Add(later);
        column.Controls.Add(buttons);

        install.Click += async (_, _) => await InstallAsync();
        later.Click += (_, _) => { Remember(); Close(); };
        label.Tick += (_, _) => { if (updater.ProgressInfo is string f) status.Text = f; };
        AcceptButton = install;
    }

    private static Button MakeButton(string text, Color color)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, Padding = new Padding(14, 4, 14, 4), Margin = new Padding(8, 0, 0, 0),
            FlatStyle = FlatStyle.Flat, BackColor = color, ForeColor = ThemeColors.Text,
        };
        b.FlatAppearance.BorderColor = ThemeColors.Border;
        return b;
    }

    private void Remember()
    {
        if (!dontAskAgain.Checked) return;
        HashSet<string> list = Setup.DontAsk;
        foreach (var (w, check) in parts)
            if (!Updater.Required(w) && !check.Checked) list.Add(w.ToString());
        Setup.DontAsk = list;
    }

    private async Task InstallAsync()
    {
        Remember();
        var selection = parts.Where(t => t.MakeCheckBox.Checked).Select(t => t.W).ToList();
        if (selection.Count == 0) { Close(); return; }
        foreach (Control c in new Control[] { install, later, dontAskAgain }) c.Enabled = false;
        foreach (var t in parts) t.MakeCheckBox.Enabled = false;
        ControlBox = false;   // nicht mitten in der Installation schließen
        running = true;
        label.Start();
        foreach (Tool w in selection)
        {
            status.ForeColor = ThemeColors.Yellow;
            status.Text = updater.GetName(w) + " wird installiert …";
            string? error = await updater.RefreshAsync(w, swap, startSwap: false);
            if (error != null) Error.Add($"{updater.GetName(w)}: {error}");
        }
        label.Stop();
        running = false;
        Installed = true;
        ControlBox = true;
        status.ForeColor = Error.Count == 0 ? ThemeColors.Green : ThemeColors.Red;
        status.Text = Error.Count == 0 ? "Fertig. llama-swap wird jetzt gestartet." : "Nicht alles hat geklappt:\n" + string.Join("\n", Error);
        later.Text = "Schließen";
        later.Enabled = true;
        AcceptButton = later;
        later.Focus();
    }

    private bool running;

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (running && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) label.Dispose();
        base.Dispose(disposing);
    }
}
