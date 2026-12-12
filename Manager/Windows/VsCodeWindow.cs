namespace Local_AI_Manager;

/// <summary>Viewer: Modell-Einträge für VS Code zum Kopieren (wird bei jedem Öffnen neu erzeugt, nichts gespeichert).</summary>
internal sealed class VsCodeWindow : WindowBase
{
    private readonly ThemedComboBox address;
    private readonly TextBox view = new()
    {
        Multiline = true, ReadOnly = true, WordWrap = false, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.FixedSingle,
        BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text, Font = new Font("Consolas", 10f), Dock = DockStyle.Fill,
        AcceptsTab = true,
    };
    private readonly Label status = new() { AutoSize = true, ForeColor = ThemeColors.Dimmed, Text = Lang.T("vscode.beingCreated") };
    private IReadOnlyList<VsCodeConfig.Entry> entries = Array.Empty<VsCodeConfig.Entry>();
    private readonly string network = VsCodeConfig.NetworkAddress();

    public VsCodeWindow(Icon icon) : base(Lang.T("vscode.localAiManagerVs"), icon)
    {
        ClientSize = new Size(S(620), Math.Min(S(720), Screen.FromPoint(Cursor.Position).WorkingArea.Height - S(80)));
        MinimumSize = new Size(S(480), S(360));
        Padding = new Padding(S(16));

        address = Dropdown(S(300), Lang.T("vscode.thisPc1270"), Lang.T("vscode.network0", network));
        address.SelectedIndexChanged += (_, _) => Fill();
        var copy = MakeButton(Lang.T("images.copy"), ThemeColors.AccentDark);
        FieldHeight(copy);
        copy.Click += (_, _) =>
        {
            if (view.Text.Length == 0) return;
            Clipboard.SetText(view.Text);
            status.Text = Lang.T("vscode.copiedPasteIntoModels");
        };

        var top = TextLine(address, copy);
        top.Dock = DockStyle.Top;
        top.Margin = new Padding(0);
        top.Padding = new Padding(0, 0, 0, S(10));
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, S(10), 0, 0) };
        bottom.Controls.Add(status);
        Controls.Add(view);
        Controls.Add(top);
        Controls.Add(bottom);

        Shown += async (_, _) =>
        {
            try
            {
                entries = await VsCodeConfig.ReadAsync();
                if (!IsDisposed) Fill();
            }
            catch (Exception ex) { if (!IsDisposed) status.Text = Lang.T("vscode.error") + ex.Message; }
        };
    }

    private void Fill()
    {
        view.Text = VsCodeConfig.Build(entries, address.SelectedIndex == 1 ? network : "127.0.0.1");
        view.Select(0, 0);
        string note = VsCodeConfig.Note(entries);
        status.Text = entries.Count == 0 ? Lang.T("vscode.noLlamaCppStrata")
                    : Lang.T("vscode.0Entries", entries.Count) + (note.Length > 0 ? " " + note : "");
    }
}
