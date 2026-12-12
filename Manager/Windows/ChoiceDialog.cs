namespace Local_AI_Manager;

/// <summary>
/// Rückfrage mit Text, Häkchen (alle zunächst aus) und einem roten Knopf für die Aktion, z. B. „Deinstallieren“.
/// Ergebnis in Choice: Zustand der Häkchen, null = abgebrochen.
/// </summary>
internal sealed class ChoiceDialog : Form
{
    private readonly List<CheckBox> boxes = new();

    public bool[]? Choice { get; private set; }

    public ChoiceDialog(string title, string text, IReadOnlyList<(string Label, string? Hint)> options, string okText, Icon icon)
    {
        Text = title;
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
        Load += (_, _) => Skin.Apply(this);

        var column = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
        };
        Controls.Add(column);
        column.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(0, 0, 0, 6) });

        foreach (var (label, hint) in options)
        {
            var box = new CheckBox
            {
                Text = label, AutoSize = true, ForeColor = ThemeColors.Text, Margin = new Padding(0, 10, 0, 0),
                Font = new Font("Segoe UI Semibold", 10f),
            };
            column.Controls.Add(box);
            boxes.Add(box);
            if (!string.IsNullOrEmpty(hint))
                column.Controls.Add(new Label
                {
                    Text = hint, AutoSize = true, MaximumSize = new Size(540, 0),
                    ForeColor = ThemeColors.Dimmed, Margin = new Padding(22, 0, 0, 2),
                });
        }

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Margin = new Padding(0, 16, 0, 0) };
        Button ok = MakeButton(okText, ThemeColors.Red);
        Button cancel = MakeButton(Lang.T("models.cancel"), ThemeColors.Surface);
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        column.Controls.Add(buttons);

        ok.Click += (_, _) => { Choice = boxes.Select(b => b.Checked).ToArray(); Close(); };
        cancel.Click += (_, _) => Close();
        AcceptButton = cancel;   // Enter bricht ab – die Aktion braucht einen bewussten Klick
        CancelButton = cancel;
        Shown += (_, _) => cancel.Focus();
    }

    private static Button MakeButton(string text, Color color)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, Padding = new Padding(14, 4, 14, 4), Margin = new Padding(8, 0, 0, 0),
            FlatStyle = FlatStyle.Flat, BackColor = color, ForeColor = color == ThemeColors.Red ? Color.White : ThemeColors.Text,
        };
        b.FlatAppearance.BorderColor = ThemeColors.Border;
        return b;
    }
}
