using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Local_AI_Manager;

/// <summary>Fläche mit dünnem Rahmen (rund oder eckig nach der Design-Einstellung) – Karte im festen Raster der Fenster.</summary>
internal sealed class Card : Panel
{
    public Card()
    {
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using GraphicsPath p = Skin.RoundedRect(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Skin.SurfaceRadius(this));
        using var pen = new Pen(ThemeColors.Border);
        e.Graphics.DrawPath(pen, p);
    }
}

/// <summary>
/// Gemeinsame Bausteine der großen Verwaltungsfenster (Modelle, ComfyUI, Einstellungen): Farbschema (hell/dunkel),
/// DPI-Skalierung und einheitliche Knöpfe, Auswahlfelder, Abschnitte und Chips.
/// </summary>
internal abstract class WindowBase : Form
{
    protected WindowBase(string title, Icon icon)
    {
        Text = AppInfo.Versioned(title);
        Icon = icon;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = ThemeColors.Background;
        ForeColor = ThemeColors.Text;
        Font = new Font("Segoe UI", 10f);
        KeyPreview = true;
        HandleCreated += (_, _) => Dwm.TitleBar(Handle);
        Load += (_, _) => Skin.Apply(this);   // Form (Rund/Eckig) und Bildlaufleisten für alle Bedienelemente
    }

    /// <summary>
    /// Eingabe-Auswahlfelder (ComboBox mit freiem Text) markieren ihren Text beim Füllen blau – sieht aus wie
    /// „ausgewählt“. Nach dem Aufbau die Markierung aufheben (auch in Unterelementen).
    /// </summary>
    protected void ClearMarker(Control root)
    {
        if (!IsHandleCreated) return;
        BeginInvoke(() =>
        {
            void Recursive(Control c)
            {
                if (c is ComboBox { DropDownStyle: ComboBoxStyle.DropDown, Focused: false } cb && cb.IsHandleCreated) cb.SelectionLength = 0;
                foreach (Control k in c.Controls) Recursive(k);
            }
            Recursive(root);
        });
    }

    /// <summary>Pixel bei 96 dpi → Pixel auf diesem Bildschirm.</summary>
    protected int S(int px) => (int)Math.Round(px * DeviceDpi / 96f);

    /// <summary>Element an feste Stelle setzen (Pixel bei 96 dpi); Breite/Höhe 0 = unverändert.</summary>
    protected T At<T>(Control parent, T c, int x, int y, int w = 0, int h = 0) where T : Control
    {
        c.Margin = Padding.Empty;
        c.Location = new Point(S(x), S(y));
        if (w > 0 || h > 0) c.Size = new Size(w > 0 ? S(w) : c.Width, h > 0 ? S(h) : c.Height);
        parent.Controls.Add(c);
        return c;
    }

    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    private const int WM_SETREDRAW = 0x0B;

    /// <summary>Zeichnen eines Bereichs anhalten (off) bzw. wieder einschalten und alles auf einmal neu zeichnen – kein Flackern beim Umbau.</summary>
    protected static void Redraw(Control c, bool on)
    {
        if (!c.IsHandleCreated) return;
        SendMessage(c.Handle, WM_SETREDRAW, on ? (IntPtr)1 : IntPtr.Zero, IntPtr.Zero);
        if (!on) return;
        c.Invalidate(true);
        c.Update();
    }

    protected FlowLayoutPanel Column() => new()
    {
        FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0),
    };

    /// <summary>
    /// Elemente nebeneinander; das erste beginnt bündig links, Knöpfe mit gleichem Abstand. Alle senkrecht mittig in der Zeile
    /// (Beschriftungen, Häkchen, Felder und Knöpfe auf einer Linie) – außer in Zeilen mit einem Abschnittstitel.
    /// </summary>
    protected FlowLayoutPanel TextLine(params Control[] c)
    {
        var z = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true, Margin = new Padding(0, S(6), 0, 0) };
        bool center = !c.Any(x => x is Label { Font.Size: > 11 });
        bool fields = c.Any(x => x is TextBox or ComboBox);
        for (int i = 0; i < c.Length; i++)
        {
            if (fields && c[i] is Button { AutoSize: true } b) FieldHeight(b);   // Knöpfe neben Feldern gleich hoch (32 px)
            if (c[i] is not Label) c[i].Margin = new Padding(i == 0 ? 0 : S(8), 0, 0, 0);
            else if (center) c[i].Margin = new Padding(i == 0 ? 0 : c[i].Margin.Left, 0, c[i].Margin.Right, 0);
            if (center) c[i].Anchor = AnchorStyles.Left;   // im FlowLayoutPanel: senkrecht mittig in der Zeile
        }
        z.Controls.AddRange(c);
        return z;
    }

    /// <summary>Knopf so hoch wie Felder und Auswahlfelder (32 px), Breite aus dem Text – folgt Schrift und Text.</summary>
    protected static void FieldHeight(Button b)
    {
        b.AutoSize = false;
        b.Padding = Padding.Empty;
        b.TextAlign = ContentAlignment.MiddleCenter;
        void Adjust() => b.Size = new Size(TextRenderer.MeasureText(b.Text, b.Font).Width + Skin.Scale(b, 28), Skin.Scale(b, 32));
        Adjust();
        b.FontChanged += (_, _) => Adjust();
        b.TextChanged += (_, _) => Adjust();
    }

    protected Label Section(string t) => new()
    {
        Text = t, AutoSize = true, Font = new Font("Segoe UI Semibold", 11.5f), ForeColor = ThemeColors.Accent, Margin = new Padding(0, S(18), 0, S(2)),
    };

    protected static Label Dimmed(string t) => new() { Text = t, AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, 6, 8, 0) };

    /// <summary>Einzeiliges Textfeld, so hoch wie Knöpfe (32 px); Rahmen rund oder eckig zeichnet <see cref="Skin"/>.</summary>
    protected static TextBox Input(string hint, int width)
    {
        var t = new TextBox
        {
            PlaceholderText = hint, Width = width, BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text, BorderStyle = BorderStyle.FixedSingle,
            AutoSize = false,
        };
        t.Height = Skin.Scale(t, 32);
        return t;
    }

    protected static ThemedComboBox Dropdown(int width, params string[] entryList)
    {
        var c = new ThemedComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = width };
        c.Items.AddRange(entryList);
        if (entryList.Length > 0) c.SelectedIndex = 0;
        return c;
    }

    /// <summary>Zahlenfeld (ohne Pfeilknöpfe: Pfeiltasten und Mausrad), so hoch wie Knöpfe.</summary>
    protected NumberBox Number(int min, int max)
    {
        var n = new NumberBox { Minimum = min, Maximum = max, Width = S(90), AutoSize = false };
        n.Height = S(32);
        return n;
    }

    protected static Button MakeButton(string text, Color color)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, Padding = new Padding(10, 3, 10, 3), Margin = new Padding(8, 0, 0, 0),
            FlatStyle = FlatStyle.Flat, BackColor = color, UseMnemonic = true,
            // Rote Knöpfe (Entfernen, Papierkorb): weiße Schrift, im hellen Design wäre dunkle Schrift auf Rot schlecht lesbar
            ForeColor = color == ThemeColors.Red ? Color.White : ThemeColors.Text,
        };
        b.FlatAppearance.BorderColor = ThemeColors.Border;
        return b;
    }

    /// <summary>Knopf in Höhe eines Eingabefelds (z. B. „Kopieren“ neben einem Textfeld).</summary>
    protected static Button FieldButton(string text, TextBox fieldControl)
    {
        var b = MakeButton(text, ThemeColors.Surface);
        b.AutoSize = false;
        b.Padding = Padding.Empty;
        b.TextAlign = ContentAlignment.MiddleCenter;
        // Größe erst, wenn Feld und Knopf ihre endgültige Schrift haben (geerbt vom Fenster)
        bool sets = false;
        void Adjust()
        {
            if (sets) return;
            sets = true;
            b.Height = fieldControl.Height;
            b.Width = TextRenderer.MeasureText(text, b.Font).Width + Skin.Scale(b, 28);
            b.Margin = new Padding(b.Margin.Left, 0, 0, 0);
            sets = false;
        }
        Adjust();
        fieldControl.SizeChanged += (_, _) => Adjust();
        fieldControl.FontChanged += (_, _) => Adjust();
        return b;
    }

    protected Label Chip(string text, Color color, string? tip = null)
    {
        var l = new Label
        {
            Text = text, AutoSize = true, ForeColor = color, BackColor = ThemeColors.Surface, Padding = new Padding(S(8), S(3), S(8), S(3)),
            Margin = new Padding(0, 0, S(6), S(6)),
        };
        if (tip != null) Skin.Tip(new ToolTip()).SetToolTip(l, tip);
        return l;
    }

    protected static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    /// <summary>Datei im Explorer markieren (oder den Ordner öffnen).</summary>
    protected static void InExplorer(string path)
    {
        try
        {
            if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    protected static string Gb(long b) => $"{b / 1073741824.0:0.0} GB";

    protected static void ToRecycleBin(string f)
    {
        ManagerLog.Event($"Papierkorb: {f}");
        if (Directory.Exists(f))
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(f, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                                                                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        else
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(f, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                                                               Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
    }

    /// <summary>Gezeichneter Listeneintrag: Hintergrund (gewählt/normal) und zwei Textzeilen, rechts ein kurzer Wert.</summary>
    protected void DrawEntry(DrawItemEventArgs e, bool selected, string line1, string line2, string right, Color rightColor, Color entry)
    {
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        Skin.FillItem(g, r, this, selected, ThemeColors.Surface);
        using var bold = new Font(Font, FontStyle.Bold);
        using var small = new Font(Font.FontFamily, Font.Size * 0.88f);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        int x = r.X + S(14);
        if (entry != Color.Empty)
        {
            using var b = new SolidBrush(entry);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(b, r.X + S(4), r.Y + S(11), S(6), S(6));
        }
        int rightWidth = right.Length > 0 ? TextRenderer.MeasureText(right, small).Width + S(10) : 0;
        TextRenderer.DrawText(g, line1, bold, new Rectangle(x, r.Y + S(6), r.Width - x - rightWidth - S(6), S(22)), ThemeColors.Text, tf);
        TextRenderer.DrawText(g, line2, small, new Rectangle(x, r.Y + S(27), r.Width - x - S(10), S(20)), ThemeColors.Dimmed, tf);
        if (right.Length > 0)
            TextRenderer.DrawText(g, right, small, new Rectangle(r.Right - rightWidth - S(6), r.Y + S(8), rightWidth, S(20)), rightColor, tf | TextFormatFlags.Right);
    }

    protected void DrawHeader(DrawItemEventArgs e, string text)
    {
        using (var hg = new SolidBrush(ThemeColors.Surface)) e.Graphics.FillRectangle(hg, e.Bounds);
        using var small = new Font(Font.FontFamily, Font.Size * 0.88f);
        TextRenderer.DrawText(e.Graphics, text, small, new Rectangle(e.Bounds.X + S(10), e.Bounds.Y + S(12), e.Bounds.Width - S(20), S(20)), ThemeColors.Accent,
                              TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
    }
}
