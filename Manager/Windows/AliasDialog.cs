using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Alias anlegen: Name (hinter dem festen Präfix der Engine) und ID für die API. Die ID folgt dem Namen, bis man sie selbst ändert.
/// Ergebnis in Name/Id, null = abgebrochen.
/// </summary>
internal sealed class AliasDialog : Form
{
    public string? AliasName { get; private set; }
    public string? Id { get; private set; }

    public AliasDialog(string prefix, string baseName, string baseId, ISet<string> usedIds, Icon icon)
    {
        Text = "Alias anlegen";
        Icon = icon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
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
        column.Controls.Add(new Label
        {
            Text = $"Kopie von „{baseName}“ mit eigenem Namen, eigener ID und eigenen Einstellungen (z. B. andere Temperatur oder " +
                   "anderer Kontext). Erscheint im Chat, in VS Code und über die API als eigenes Modell. Wechsel zwischen Modell und " +
                   "Alias lädt neu.",
            AutoSize = true, MaximumSize = new Size(520, 0), Margin = new Padding(0, 0, 0, 10),
        });

        var table = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
        Label Caption(string t) => new() { Text = t, AutoSize = true, ForeColor = ThemeColors.Dimmed, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 14, 6) };
        var name = new TextBox { Width = 300, BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text, BorderStyle = BorderStyle.FixedSingle };
        var namePanel = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 3, 0, 3), Anchor = AnchorStyles.Left };
        namePanel.Controls.Add(new Label { Text = prefix.Trim(), AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, 4, 6, 0) });
        namePanel.Controls.Add(name);
        var id = new TextBox { Width = 300, BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 3, 0, 3) };
        table.Controls.Add(Caption("Name"), 0, 0);
        table.Controls.Add(namePanel, 1, 0);
        table.Controls.Add(Caption("ID (für die API)"), 0, 1);
        table.Controls.Add(id, 1, 1);
        column.Controls.Add(table);
        var error = new Label { AutoSize = true, ForeColor = ThemeColors.Red, MaximumSize = new Size(520, 0), Margin = new Padding(0, 6, 0, 0) };
        column.Controls.Add(error);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
        Button ok = MakeButton("Alias anlegen", ThemeColors.AccentDark);
        Button cancel = MakeButton("Abbrechen", ThemeColors.Surface);
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        column.Controls.Add(buttons);

        // ID folgt dem Namen, bis sie von Hand geändert wird
        bool idTouched = false, setting = false;
        string Suggest(string n) => ConfigFile.FreeId(baseId + "-" + (n.Trim().Length > 0 ? n : "alias"), usedIds);
        name.TextChanged += (_, _) => { if (idTouched) return; setting = true; id.Text = Suggest(name.Text); setting = false; };
        id.TextChanged += (_, _) => { if (!setting) idTouched = true; };
        name.Text = ModelBlock.WithoutPrefix(baseName) + " ";
        id.Text = Suggest("");

        ok.Click += (_, _) =>
        {
            string n = name.Text.Trim(), i = id.Text.Trim();
            if (n.Length == 0) { error.Text = "Bitte einen Namen angeben."; return; }
            if (!Regex.IsMatch(i, @"^[A-Za-z0-9][A-Za-z0-9._-]*$")) { error.Text = "Die ID darf nur Buchstaben, Ziffern, Punkt, - und _ enthalten."; return; }
            if (usedIds.Contains(i)) { error.Text = $"Die ID „{i}“ gibt es schon."; return; }
            AliasName = prefix + n;
            Id = i;
            DialogResult = DialogResult.OK;
            Close();
        };
        cancel.Click += (_, _) => Close();
        AcceptButton = ok;
        CancelButton = cancel;
        Shown += (_, _) => { name.Focus(); name.SelectionStart = name.Text.Length; };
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
}
