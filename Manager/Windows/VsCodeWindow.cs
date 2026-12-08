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
    private readonly Label status = new() { AutoSize = true, ForeColor = ThemeColors.Dimmed, Text = "wird erzeugt …" };
    private IReadOnlyList<VsCodeConfig.Entry> entries = Array.Empty<VsCodeConfig.Entry>();
    private readonly string network = VsCodeConfig.NetworkAddress();

    public VsCodeWindow(Icon icon) : base("Local AI Manager – VS-Code-Konfiguration", icon)
    {
        ClientSize = new Size(S(620), Math.Min(S(720), Screen.FromPoint(Cursor.Position).WorkingArea.Height - S(80)));
        MinimumSize = new Size(S(480), S(360));
        Padding = new Padding(S(16));

        address = Dropdown(S(300), "Dieser PC (127.0.0.1)", $"Netzwerk ({network})");
        address.SelectedIndexChanged += (_, _) => Fill();
        var copy = MakeButton("Kopieren", ThemeColors.AccentDark);
        FieldHeight(copy);
        copy.Click += (_, _) =>
        {
            if (view.Text.Length == 0) return;
            Clipboard.SetText(view.Text);
            status.Text = "Kopiert. In VS Code in \"models\": [ … ] einfügen.";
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
            catch (Exception ex) { if (!IsDisposed) status.Text = "Fehler: " + ex.Message; }
        };
    }

    private void Fill()
    {
        view.Text = VsCodeConfig.Build(entries, address.SelectedIndex == 1 ? network : "127.0.0.1");
        view.Select(0, 0);
        string note = VsCodeConfig.Note(entries);
        status.Text = entries.Count == 0 ? "Keine llama.cpp-, Strata- oder exllamav3-Modelle eingerichtet."
                    : $"{entries.Count} Einträge." + (note.Length > 0 ? " " + note : "");
    }
}
