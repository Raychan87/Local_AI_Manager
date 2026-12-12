using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;

using Palette = Local_AI_Manager.ThemeColors;

namespace Local_AI_Manager;

// Gleicher Inhalt in Translate/Windows/Widgets.cs und Manager/Windows/Widgets.cs (dort mit „using Palette = ThemeColors;“)
// – Änderungen bitte in beiden Dateien machen.

/// <summary>
/// Auswahlfeld in den Farben des Designs: rund oder eckig (<see cref="Skin.ControlRadius"/>), Einträge selbst gezeichnet
/// (keine blaue Systemmarkierung), eigener Pfeil, Rahmen in Akzentfarbe bei Fokus. Die Aufklappliste bekommt passende
/// Ecken, Rahmen und Bildlaufleiste. Höhe exakt einstellbar (<see cref="SetHeight"/>) – so hoch wie Knöpfe und Felder daneben.
/// </summary>
internal sealed class ThemedComboBox : ComboBox
{
    private const int WM_PAINT = 0x0F;

    public ThemedComboBox()
    {
        DropDownStyle = ComboBoxStyle.DropDownList;
        DrawMode = DrawMode.OwnerDrawFixed;
        // Standard statt Flat: WinForms zeichnet bei Flat seinen Rahmen selbst direkt aufs Fenster (Aufblitzen beim Überfahren);
        // Rahmen und Pfeil malt hier ohnehin WndProc über einen Puffer
        FlatStyle = FlatStyle.Standard;
        BackColor = Palette.Surface;
        ForeColor = Palette.Text;
        Margin = Padding.Empty;
        SetHeight(Skin.Scale(this, 32));
        HandleCreated += (_, _) => SetHeight(Skin.Scale(this, 32));   // erst mit Handle ist der Rand sicher bekannt
        DropDown += (_, _) =>
        {
            if (Info() is { } info) Skin.PopupWindow(info.hwndList, removeOwnBorder: true);
        };
        GotFocus += (_, _) => Invalidate();
        LostFocus += (_, _) => Invalidate();
        DropDownClosed += (_, _) => Invalidate();
        EnabledChanged += (_, _) => Invalidate();
    }

    /// <summary>Gesamthöhe in Pixeln (ItemHeight wird passend gewählt).</summary>
    public void SetHeight(int height)
    {
        int border = Height - ItemHeight;
        ItemHeight = Math.Max(Font.Height, height - border);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        SetHeight(Skin.Scale(this, 32));
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        bool inEditField = (e.State & DrawItemState.ComboBoxEdit) != 0;
        bool selected = !inEditField && (e.State & DrawItemState.Selected) != 0;
        if (inEditField)
            using (var bg = new SolidBrush(Palette.Surface)) e.Graphics.FillRectangle(bg, e.Bounds);
        else Skin.FillItem(e.Graphics, e.Bounds, this, selected, Palette.Surface);
        Rectangle r = Rectangle.Inflate(e.Bounds, -Skin.Scale(this, inEditField ? 4 : 8), 0);
        TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, r, Enabled ? Palette.Text : Palette.Dimmed,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        base.OnDrawItem(e);   // eigene Zeichnung (DrawItem-Ereignis) darf übermalen
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_SIZE = 0x05, WM_SETFONT = 0x30, WM_WINDOWPOSCHANGED = 0x47, WM_ERASEBKGND = 0x14;
        bool own = DropDownStyle != ComboBoxStyle.Simple && IsHandleCreated;
        if (own && m.Msg == WM_ERASEBKGND) { m.Result = 1; return; }   // Fläche malt WM_PAINT (sonst kurz die Systemfarbe)
        if (own && m.Msg == WM_PAINT && m.WParam == IntPtr.Zero) { PaintBuffered(); m.Result = IntPtr.Zero; return; }
        base.WndProc(ref m);
        if (m.Msg is WM_SIZE or WM_SETFONT or WM_WINDOWPOSCHANGED) CenterEdit();
    }

    /// <summary>
    /// Ohne Flackern zeichnen: Windows malt das Feld (samt Eintrag über OnDrawItem) in einen Puffer, darüber kommen Fläche,
    /// Rahmen und Pfeil – erst dann wird das fertige Bild gezeigt. Direkt gezeichnet blitzte der helle Systemrahmen kurz auf.
    /// </summary>
    private void PaintBuffered()
    {
        var ps = new PAINTSTRUCT();
        IntPtr hdc = BeginPaint(Handle, ref ps);
        try
        {
            if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
            using var buffer = new Bitmap(ClientSize.Width, ClientSize.Height);
            using (Graphics g = Graphics.FromImage(buffer))
            {
                IntPtr mem = g.GetHdc();
                try
                {
                    var paint = Message.Create(Handle, WM_PAINT, mem, IntPtr.Zero);
                    base.WndProc(ref paint);
                }
                finally { g.ReleaseHdc(mem); }
                PaintChrome(g);
            }
            using Graphics screen = Graphics.FromHdc(hdc);
            screen.DrawImageUnscaled(buffer, 0, 0);
        }
        finally { EndPaint(Handle, ref ps); }
    }

    private void PaintChrome(Graphics g)
    {
        if (Info() is not { } info) return;
        // Alles außer dem Textbereich (den zeichnet OnDrawItem bzw. das Eingabefeld) neu: Fläche, Rahmen, Pfeil
        var item = Rectangle.FromLTRB(info.rcItem.Left, info.rcItem.Top, info.rcItem.Right, info.rcItem.Bottom);
        if (DropDownStyle == ComboBoxStyle.DropDown && info.hwndItem != IntPtr.Zero)
        {
            // Eingabefeld (von CenterEdit verschoben): nur seine Fläche aussparen, der Rest gehört zur Fläche des Felds
            GetWindowRect(info.hwndItem, out RECT e);
            var origin = new POINT { X = e.Left, Y = e.Top };
            ScreenToClient(Handle, ref origin);
            item = new Rectangle(origin.X, origin.Y, e.Right - e.Left, e.Bottom - e.Top);
        }
        var button = Rectangle.FromLTRB(info.rcButton.Left, info.rcButton.Top, info.rcButton.Right, info.rcButton.Bottom);
        g.ExcludeClip(item);
        bool active = Focused || ContainsFocus || DroppedDown;
        Skin.FillFrame(g, ClientRectangle, Skin.ControlRadius(this), Skin.BackOf(Parent), Palette.Surface,
            active && Enabled ? Palette.Accent : Palette.Border);
        g.ResetClip();
        if (button.Width <= 0) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float mx = button.Left + button.Width / 2f, my = button.Top + button.Height / 2f, s = Skin.Scale(this, 4);
        using var pen = new Pen(Enabled ? Palette.Dimmed : Palette.Border, Math.Max(1.5f, Skin.Scale(this, 2) * 0.75f))
        {
            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round,
        };
        g.DrawLines(pen, new[] { new PointF(mx - s, my - s / 2), new PointF(mx, my + s / 2), new PointF(mx + s, my - s / 2) });
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        CenterEdit();
    }

    /// <summary>
    /// Eingabefeld (Auswahlfeld mit freiem Text) senkrecht mittig und mit demselben Textanfang wie die reinen Auswahlfelder –
    /// Windows setzt es sonst oben an.
    /// </summary>
    private void CenterEdit()
    {
        if (DropDownStyle != ComboBoxStyle.DropDown || Info() is not { } info || info.hwndItem == IntPtr.Zero) return;
        const int EM_GETMARGINS = 0xD4;
        int left = (int)SendMessage(info.hwndItem, EM_GETMARGINS, IntPtr.Zero, IntPtr.Zero) & 0xFFFF;
        int h = Font.Height;
        int x = info.rcItem.Left + Skin.Scale(this, 7) - left;   // gleicher Textanfang wie OnDrawItem
        int y = (ClientSize.Height - h) / 2;
        int w = Math.Max(1, info.rcItem.Right - x);
        GetWindowRect(info.hwndItem, out RECT now);
        var origin = new POINT { X = now.Left, Y = now.Top };
        ScreenToClient(Handle, ref origin);
        if (origin.X == x && origin.Y == y && now.Right - now.Left == w && now.Bottom - now.Top == h) return;
        MoveWindow(info.hwndItem, x, y, w, h, true);
    }

    private COMBOBOXINFO? Info()
    {
        if (!IsHandleCreated) return null;
        var info = new COMBOBOXINFO { cbSize = Marshal.SizeOf<COMBOBOXINFO>() };
        return GetComboBoxInfo(Handle, ref info) ? info : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct COMBOBOXINFO
    {
        public int cbSize;
        public RECT rcItem, rcButton;
        public int stateButton;
        public IntPtr hwndCombo, hwndItem, hwndList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public bool fErase;
        public RECT rcPaint;
        public bool fRestore, fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
    }

    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr hwnd, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool GetComboBoxInfo(IntPtr hwnd, ref COMBOBOXINFO info);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd, ref POINT p);
    [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr hwnd, int x, int y, int w, int h, bool repaint);
}

/// <summary>
/// Liste mit Häkchen (statt CheckedListBox mit Windows-Häkchen und blauer Markierung): Häkchen und Markierung wie im übrigen
/// Design. Klick auf das Häkchen oder einen Eintrag schaltet um (wie <c>CheckOnClick</c>), Leertaste ebenso.
/// </summary>
internal sealed class CheckList : ListBox
{
    private readonly List<bool> checks = new();
    private int hover = -1;

    public CheckList()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        BackColor = Palette.Surface;
        ForeColor = Palette.Text;
        IntegralHeight = false;
        ItemHeight = Skin.Scale(this, 26);
    }

    /// <summary>Häkchen wird gleich umgeschaltet (wie bei CheckedListBox: <see cref="ItemCheckEventArgs.NewValue"/> ist der neue Zustand).</summary>
    public event ItemCheckEventHandler? ItemCheck;

    public bool GetItemChecked(int index) => index >= 0 && index < checks.Count && checks[index];

    public void SetItemChecked(int index, bool value)
    {
        Sync();
        if (index < 0 || index >= checks.Count || checks[index] == value) return;
        var e = new ItemCheckEventArgs(index, value ? CheckState.Checked : CheckState.Unchecked, checks[index] ? CheckState.Checked : CheckState.Unchecked);
        ItemCheck?.Invoke(this, e);
        checks[index] = e.NewValue != CheckState.Unchecked;
        Invalidate(GetItemRectangle(index));
    }

    /// <summary>Alle angehakten Einträge.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public IReadOnlyList<object> CheckedItems
    {
        get { Sync(); return Enumerable.Range(0, Items.Count).Where(i => checks[i]).Select(i => Items[i]).ToList(); }
    }

    /// <summary>Häkchen-Liste an die Einträge anpassen (Einträge kommen über <see cref="ListBox.Items"/> hinzu oder weg).</summary>
    private void Sync()
    {
        while (checks.Count < Items.Count) checks.Add(false);
        if (checks.Count > Items.Count) checks.RemoveRange(Items.Count, checks.Count - Items.Count);
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;
        Sync();
        bool selected = (e.State & DrawItemState.Selected) != 0;
        Skin.FillItem(e.Graphics, e.Bounds, this, selected, BackColor);
        Color back = selected ? Palette.AccentDark : BackColor;
        int size = Skin.Scale(this, 16), x = e.Bounds.X + Skin.Scale(this, 8);
        var box = new Rectangle(x, e.Bounds.Y + (e.Bounds.Height - size) / 2, size, size);
        Skin.DrawCheck(e.Graphics, this, box, checks[e.Index] ? CheckState.Checked : CheckState.Unchecked, back, Enabled, false, hover == e.Index);
        var text = Rectangle.FromLTRB(box.Right + Skin.Scale(this, 8), e.Bounds.Y, e.Bounds.Right - Skin.Scale(this, 6), e.Bounds.Bottom);
        TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, text, Enabled ? ForeColor : Palette.Dimmed,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int i = IndexFromPoint(e.Location);
        if (e.Button == MouseButtons.Left && i >= 0 && GetItemRectangle(i).Contains(e.Location)) SetItemChecked(i, !GetItemChecked(i));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i = IndexFromPoint(e.Location);
        if (i >= 0 && !GetItemRectangle(i).Contains(e.Location)) i = -1;
        if (i == hover) return;
        if (hover >= 0 && hover < Items.Count) Invalidate(GetItemRectangle(hover));
        hover = i;
        if (hover >= 0) Invalidate(GetItemRectangle(hover));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hover >= 0 && hover < Items.Count) Invalidate(GetItemRectangle(hover));
        hover = -1;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Space && SelectedIndex >= 0) { SetItemChecked(SelectedIndex, !GetItemChecked(SelectedIndex)); e.Handled = true; }
    }
}

/// <summary>
/// Zahlenfeld als einfaches Textfeld (statt NumericUpDown mit hellen Systempfeilen): Ziffern tippen, Pfeiltasten oder
/// Mausrad ändern um <see cref="Increment"/>, beim Verlassen wird auf Minimum/Maximum begrenzt. Rahmen wie alle Felder.
/// </summary>
internal sealed class NumberBox : TextBox
{
    private decimal value, minimum, maximum = 100, increment = 1;
    private int decimals;
    private bool updating;

    public NumberBox()
    {
        BorderStyle = BorderStyle.FixedSingle;
        BackColor = Palette.Surface;
        ForeColor = Palette.Text;
        ShowValue();
    }

    /// <summary>Wert hat sich geändert (Tippen, Pfeiltasten, Mausrad oder <see cref="Value"/>).</summary>
    public event EventHandler? ValueChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public decimal Minimum { get => minimum; set { minimum = value; Value = this.value; } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public decimal Maximum { get => maximum; set { maximum = value; Value = this.value; } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public decimal Increment { get => increment; set => increment = value; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int DecimalPlaces { get => decimals; set { decimals = Math.Max(0, value); ShowValue(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public decimal Value
    {
        get => value;
        set
        {
            decimal v = Math.Clamp(Math.Round(value, decimals), minimum, Math.Max(minimum, maximum));
            bool changed = v != this.value;
            this.value = v;
            ShowValue();
            if (changed) ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ShowValue()
    {
        updating = true;
        string s = value.ToString("F" + decimals, CultureInfo.CurrentCulture);
        if (Text != s) Text = s;
        updating = false;
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        if (updating) return;
        // beim Tippen: gültige Zahl im Bereich sofort übernehmen, sonst erst beim Verlassen begrenzen
        if (decimal.TryParse(Text, NumberStyles.Number, CultureInfo.CurrentCulture, out decimal v) && v >= minimum && v <= maximum && v != value)
        {
            value = Math.Round(v, decimals);
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        string sep = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        bool ok = char.IsControl(e.KeyChar) || char.IsDigit(e.KeyChar) || (e.KeyChar == '-' && minimum < 0)
            || (decimals > 0 && sep.Contains(e.KeyChar));
        if (!ok) e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        int step = e.KeyCode switch { Keys.Up => 1, Keys.Down => -1, Keys.PageUp => 10, Keys.PageDown => -10, _ => 0 };
        if (step == 0) return;
        Value = value + step * increment;
        SelectAll();
        e.Handled = e.SuppressKeyPress = true;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!Focused || e.Delta == 0) return;
        Value = value + Math.Sign(e.Delta) * increment;
        if (e is HandledMouseEventArgs h) h.Handled = true;
    }

    protected override void OnLeave(EventArgs e)
    {
        base.OnLeave(e);
        Value = decimal.TryParse(Text, NumberStyles.Number, CultureInfo.CurrentCulture, out decimal v) ? v : value;
        ShowValue();
    }
}

/// <summary>Fortschrittsbalken in den Farben des Designs (Spur und Füllung in Akzentfarbe, Ecken nach der Form).</summary>
internal sealed class ProgressLine : Control
{
    private int value, maximum = 100;

    public ProgressLine()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        TabStop = false;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Maximum { get => maximum; set { maximum = Math.Max(1, value); Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Value { get => value; set { this.value = Math.Clamp(value, 0, maximum); Invalidate(); } }

    /// <summary>Nur zur Verträglichkeit mit ProgressBar; gezeichnet wird immer durchgehend.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ProgressBarStyle Style { get; set; } = ProgressBarStyle.Continuous;

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Color back = Skin.BackOf(Parent);
        int radius = Appearance.Shape == AppShape.Square ? 0 : Height / 2;
        Skin.FillFrame(g, ClientRectangle, radius, back, Palette.IsDark ? Palette.Surface : Palette.Border, Color.Empty);
        int w = (int)Math.Round(Width * (double)value / maximum);
        if (w <= 0) return;
        Skin.FillFrame(g, new Rectangle(0, 0, Math.Max(w, Math.Min(Width, 2 * radius)), Height), radius, Color.Transparent, Palette.Accent, Color.Empty);
    }
}

/// <summary>
/// Auswahl der Akzentfarbe: oben „Wie Windows“, darunter die zehn Farbsätze als Farbfelder im Ton des aktuellen Designs.
/// Pfeiltasten wechseln die Auswahl; der Name steht im Tooltip. Ecken nach der Form (<see cref="Skin.ControlRadius"/>).
/// </summary>
internal sealed class AccentPicker : Control
{
    private static readonly string WindowsText = Lang.T("core.likeWindows");
    private readonly ToolTip tip = Skin.Tip(new ToolTip());
    private readonly List<(string Id, string Name, Rectangle Box)> items = new();
    private string selected = Appearance.DefaultAccent;
    private int hover = -1;

    public AccentPicker()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        TabStop = true;
        Arrange();
    }

    /// <summary>Id des gewählten Farbsatzes oder <see cref="Appearance.WindowsAccent"/>.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Selected
    {
        get => selected;
        set { selected = value; Invalidate(); }
    }

    private int S(int px) => Skin.Scale(this, px);

    /// <summary>Lage der Felder: Feldgröße wie die Zeilenhöhe (32), Abstand 8, Rand 3 für den Auswahlrahmen.</summary>
    private void Arrange()
    {
        items.Clear();
        int size = S(32), gap = S(8), o = S(3), y = o;
        if (Appearance.WindowsAccentAvailable)
        {
            int w = S(12) + S(8) + TextRenderer.MeasureText(WindowsText, Font).Width + S(24);
            items.Add((Appearance.WindowsAccent, WindowsText, new Rectangle(o, y, w, size)));
            y += size + gap;
        }
        for (int i = 0; i < Appearance.Presets.Length; i++)
            items.Add((Appearance.Presets[i].Id, Appearance.Presets[i].Name, new Rectangle(o + i * (size + gap), y, size, size)));
        int right = items.Max(x => x.Box.Right), bottom = items.Max(x => x.Box.Bottom);
        Size = new Size(right + o, bottom + o);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); Arrange(); }
    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); Arrange(); }

    private static Color ToColor(Rgb c) => Color.FromArgb(c.R, c.G, c.B);

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Color back = Skin.BackOf(this);
        using (var b = new SolidBrush(back)) g.FillRectangle(b, ClientRectangle);
        int radius = Skin.ControlRadius(this);
        for (int i = 0; i < items.Count; i++)
        {
            (string id, string name, Rectangle box) = items[i];
            Color tone = ToColor(Appearance.BaseAccent(Palette.IsDark, id));
            bool windows = id == Appearance.WindowsAccent;
            Skin.FillFrame(g, box, radius, back, windows ? (i == hover ? Palette.Border : Palette.Surface) : tone,
                i == hover && !windows ? Palette.Text : Palette.Border);
            if (windows)
            {
                int dot = S(12);
                var dotBox = new Rectangle(box.X + S(12), box.Y + (box.Height - dot) / 2, dot, dot);
                Skin.FillFrame(g, dotBox, radius / 2, i == hover ? Palette.Border : Palette.Surface, tone, Color.Empty);
                var textBox = new Rectangle(dotBox.Right + S(8), box.Y, box.Right - dotBox.Right - S(8), box.Height);
                TextRenderer.DrawText(g, name, Font, textBox, Palette.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
            }
            if (id == selected)
            {
                SmoothingMode old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float o = S(3) - 1;
                var ring = new RectangleF(box.X + 0.5f - o, box.Y + 0.5f - o, box.Width - 1 + 2 * o, box.Height - 1 + 2 * o);
                using var path = Skin.RoundedRect(ring, radius == 0 ? 0 : radius + o);
                using var pen = new Pen(Focused ? Palette.Accent : Palette.Text, Math.Max(2, S(2)));
                g.DrawPath(pen, path);
                g.SmoothingMode = old;
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i = items.FindIndex(x => x.Box.Contains(e.Location));
        if (i == hover) return;
        hover = i;
        tip.SetToolTip(this, i < 0 ? null : items[i].Name);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hover = -1;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        int i = items.FindIndex(x => x.Box.Contains(e.Location));
        if (e.Button == MouseButtons.Left && i >= 0) Selected = items[i].Id;
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        int step = e.KeyCode is Keys.Left or Keys.Up ? -1 : e.KeyCode is Keys.Right or Keys.Down ? 1 : 0;
        if (step == 0) return;
        int i = Math.Max(0, items.FindIndex(x => x.Id == selected));
        Selected = items[Math.Clamp(i + step, 0, items.Count - 1)].Id;
        e.Handled = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) tip.Dispose();
        base.Dispose(disposing);
    }
}
