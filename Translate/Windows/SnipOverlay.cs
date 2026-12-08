using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Local_AI_Translate;

/// <summary>
/// Bildschirmausschnitt wählen: Alle Bildschirme werden eingefroren und abgedunkelt, mit der Maus wird ein Rechteck
/// aufgezogen (auch über mehrere Bildschirme). Esc oder Rechtsklick bricht ab. Je Bildschirm ein eigenes Fenster,
/// damit unterschiedliche Skalierungen (DPI) sauber bleiben; gerechnet wird in echten Bildschirmpixeln.
/// </summary>
internal static class SnipOverlay
{
    /// <summary>Ergebnis: der Ausschnitt als Bild und seine Lage auf dem Bildschirm; null = abgebrochen.</summary>
    public static Task<(Bitmap Image, Rectangle Area)?> SelectAsync()
    {
        Rectangle virtualScreen = SystemInformation.VirtualScreen;
        var shot = new Bitmap(virtualScreen.Width, virtualScreen.Height, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(shot))
            g.CopyFromScreen(virtualScreen.Location, Point.Empty, virtualScreen.Size, CopyPixelOperation.SourceCopy);

        var result = new TaskCompletionSource<(Bitmap, Rectangle)?>();
        var session = new Session(shot, virtualScreen);
        var forms = Screen.AllScreens.Select(s => new SnipForm(session, s.Bounds)).ToList();
        session.Forms = forms;
        session.Finished += area =>
        {
            foreach (SnipForm f in forms) f.Close();
            if (area is Rectangle a && a.Width >= 4 && a.Height >= 4)
            {
                var crop = new Rectangle(a.X - virtualScreen.X, a.Y - virtualScreen.Y, a.Width, a.Height);
                result.TrySetResult((shot.Clone(crop, PixelFormat.Format32bppArgb), a));
            }
            else result.TrySetResult(null);
            shot.Dispose();
        };
        foreach (SnipForm f in forms) f.Show();
        // Das Fenster unter dem Mauszeiger bekommt die Tastatur (für Esc)
        SnipForm active = forms.FirstOrDefault(f => f.Bounds.Contains(Cursor.Position)) ?? forms[0];
        active.Activate();
        Native.SetForegroundWindow(active.Handle);
        return result.Task;
    }

    /// <summary>Gemeinsamer Zustand aller Overlay-Fenster: Bildschirmfoto und aktuelle Auswahl (in Bildschirmpixeln).</summary>
    private sealed class Session
    {
        public Session(Bitmap shot, Rectangle virtualScreen)
        {
            Shot = shot;
            VirtualScreen = virtualScreen;
        }

        public Bitmap Shot { get; }
        public Rectangle VirtualScreen { get; }
        public List<SnipForm> Forms { get; set; } = new();
        public Point? Start { get; set; }
        public Rectangle Selection { get; set; }
        private bool done;

        public event Action<Rectangle?>? Finished;

        public void Finish(Rectangle? area)
        {
            if (done) return;
            done = true;
            Finished?.Invoke(area);
        }

        public void Redraw()
        {
            foreach (SnipForm f in Forms) f.Invalidate();
        }
    }

    private sealed class SnipForm : Form
    {
        private const int WM_DPICHANGED = 0x02E0;
        private readonly Session session;
        private readonly Rectangle screen;

        public SnipForm(Session session, Rectangle screen)
        {
            this.session = session;
            this.screen = screen;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = screen;
            DoubleBuffered = true;
            Cursor = Cursors.Cross;
            KeyPreview = true;
            BackColor = Color.Black;
            Text = "Local AI Translate – Ausschnitt";

            KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) session.Finish(null); };
            Deactivate += (_, _) =>
            {
                // Klick in ein anderes Programm (z. B. Alt+Tab): abbrechen, aber nicht beim Wechsel zwischen den Overlay-Fenstern
                BeginInvoke(() =>
                {
                    if (session.Forms.All(f => !f.ContainsFocus && Form.ActiveForm != f)) session.Finish(null);
                });
            };
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DPICHANGED) return;   // Größe bleibt genau der Bildschirm, nichts umskalieren
            base.WndProc(ref m);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Bounds = screen;
        }

        private Point ToScreen(Point p) => new(p.X + screen.X, p.Y + screen.Y);

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right) { session.Finish(null); return; }
            if (e.Button != MouseButtons.Left) return;
            Capture = true;
            session.Start = ToScreen(e.Location);
            session.Selection = new Rectangle(session.Start.Value, Size.Empty);
            session.Redraw();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (session.Start is not Point start) return;
            Point p = ToScreen(e.Location);
            session.Selection = Rectangle.FromLTRB(Math.Min(start.X, p.X), Math.Min(start.Y, p.Y), Math.Max(start.X, p.X), Math.Max(start.Y, p.Y));
            session.Redraw();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || session.Start == null) return;
            Capture = false;
            Rectangle area = session.Selection;
            session.Start = null;
            if (area.Width < 4 || area.Height < 4)
            {
                // nur geklickt: weiter wählen
                session.Selection = Rectangle.Empty;
                session.Redraw();
                return;
            }
            session.Finish(area);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            var source = new Rectangle(screen.X - session.VirtualScreen.X, screen.Y - session.VirtualScreen.Y, screen.Width, screen.Height);
            g.DrawImage(session.Shot, new Rectangle(Point.Empty, screen.Size), source, GraphicsUnit.Pixel);
            using (var dim = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
                g.FillRectangle(dim, ClientRectangle);

            Rectangle sel = session.Selection;
            if (sel.Width > 0 && sel.Height > 0)
            {
                // Auswahl hell (Originalbild), mit Rahmen in der Akzentfarbe und Größe in Pixeln
                var local = new Rectangle(sel.X - screen.X, sel.Y - screen.Y, sel.Width, sel.Height);
                var shotPart = new Rectangle(sel.X - session.VirtualScreen.X, sel.Y - session.VirtualScreen.Y, sel.Width, sel.Height);
                g.DrawImage(session.Shot, local, shotPart, GraphicsUnit.Pixel);
                using var pen = new Pen(Palette.Accent, Math.Max(2, DeviceDpi / 48)) { Alignment = PenAlignment.Outset };
                g.DrawRectangle(pen, local);
                string size = $"{sel.Width} × {sel.Height}";
                using var font = new Font("Segoe UI", 9f);
                Size ts = TextRenderer.MeasureText(size, font);
                var label = new Rectangle(local.X, local.Y - ts.Height - 6 < 0 ? local.Bottom + 4 : local.Y - ts.Height - 6, ts.Width + 8, ts.Height + 2);
                using (var back = new SolidBrush(Color.FromArgb(200, 28, 26, 34))) g.FillRectangle(back, label);
                TextRenderer.DrawText(g, size, font, label, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            // Hinweis oben mittig auf dem Bildschirm mit dem Mauszeiger
            if (session.Start == null && screen.Contains(Cursor.Position))
            {
                const string hint = "Bereich zum Übersetzen aufziehen  ·  Esc bricht ab";
                using var font = new Font("Segoe UI", 11f);
                Size ts = TextRenderer.MeasureText(hint, font);
                var box = new Rectangle((Width - ts.Width) / 2 - 14, 24, ts.Width + 28, ts.Height + 14);
                using (var back = new SolidBrush(Color.FromArgb(220, 28, 26, 34))) g.FillRectangle(back, box);
                TextRenderer.DrawText(g, hint, font, box, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }
    }
}
