using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Local_AI_Chat;

/// <summary>
/// Fenster mit WebView2: die Oberfläche (ui\, HTML/JS) läuft unter https://app.example/, Chat-Bilder unter https://data.example/.
/// Nicht .local: solche Namen löst Windows erst im Netz auf (Multicast-DNS) – jede Seite wartete rund 2 s auf die erste Datei
/// (gemessen 08.12.2026: 2070 ms statt 224 ms). Der Kern nennt Chat-Bilder weiter https://data.local/… (auch in gespeicherten
/// Verläufen); das Fenster tauscht die Adresse beim Senden und Empfangen, wie unter Linux.
/// Die Nachrichten der Oberfläche ({type:…}) verarbeitet <see cref="ChatController"/> im Kern; hier nur Fenster,
/// WebView2, Dialoge und Zwischenablage.
/// </summary>
internal sealed class MainWindow : Form, IChatHost
{
    private static readonly Color DarkBackground = Color.FromArgb(0x1C, 0x1A, 0x22), LightBackground = Color.FromArgb(0xF7, 0xF6, 0xFA);
    private readonly WebView2 web = new() { Dock = DockStyle.Fill };
    private readonly Settings settings = Settings.Load();
    private bool dark;
    private readonly ChatController controller;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 3000 };
    /// <summary>Mindestbreite, bis die Oberfläche ihre eigene meldet (<see cref="SetMinWidth"/>).</summary>
    private const int BaseMinimumWidth = 760;

    public MainWindow()
    {
        controller = new ChatController(this, settings);
        Text = AppInfo.Title;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? Application.ExecutablePath); } catch { }
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(Math.Max(800, settings.WindowWidth), Math.Max(600, settings.WindowHeight));
        MinimumSize = new Size(BaseMinimumWidth, 520);
        // Bis die Oberfläche ihr Design meldet ({type:"theme"}): nach der Einstellung, damit beim Start nichts aufblitzt
        dark = settings.Theme switch { "light" => false, "dark" => true, _ => !SystemUsesLightTheme() };
        BackColor = web.DefaultBackgroundColor = dark ? DarkBackground : LightBackground;
        Controls.Add(web);
        Load += async (_, _) => await StartAsync();
        FormClosing += (_, _) =>
        {
            controller.CancelAll();
            if (WindowState == FormWindowState.Normal) { settings.WindowWidth = Width; settings.WindowHeight = Height; }
            try { settings.Save(); } catch { }
        };
        timer.Tick += async (_, _) => await controller.TickAsync();
        // Windows-Akzentfarbe geändert → bei „Wie Windows“ neu einfärben
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    // ------------------------------------------------------------------ Start

    private async Task StartAsync()
    {
        StartupTimes.Mark("Programmstart bis Fenster");
        string local = Settings.LocalFolder;
        string ui = Path.Combine(local, "ui");
        try
        {
            ChatController.ExtractUi(ui);
            Directory.CreateDirectory(Settings.Folder);
            Directory.CreateDirectory(Settings.DataFolder);
            StartupTimes.Mark("Oberfläche entpacken");
            CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(local, "WebView2"));
            await web.EnsureCoreWebView2Async(environment);
            StartupTimes.Mark("WebView2");
            // Alter der Engine prüfen; den Hinweis zeigt der Chat nach dem Laden der Oberfläche
            EngineCheck.Version = environment.BrowserVersionString;
            if (EngineCheck.Warning is string engineWarning) AppLog.Error(engineWarning + " " + EngineCheck.UpdateCommand);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(Lang.T("engine.missing"), Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }
        CoreWebView2 w = web.CoreWebView2;
        w.SetVirtualHostNameToFolderMapping(AppHost, ui, CoreWebView2HostResourceAccessKind.Deny);
        w.SetVirtualHostNameToFolderMapping(DataHost, Settings.DataFolder, CoreWebView2HostResourceAccessKind.Allow);
        // NSFW-Kartenbilder liegen im Local_AI-Ordner unter Data (nicht im Repo, nicht im Datenordner). Den Ordner gibt es nur,
        // wo sie erzeugt wurden – WebView2 wirft bei einem fehlenden Ordner (DirectoryNotFoundException), daher nur wenn vorhanden.
        string nsfw = Path.Combine(AppContext.BaseDirectory, "Data", "cards-gen", "images");
        if (Directory.Exists(nsfw)) w.SetVirtualHostNameToFolderMapping(NsfwHost, nsfw, CoreWebView2HostResourceAccessKind.Allow);
        w.Settings.AreDevToolsEnabled = Debugger.IsAttached;
        w.Settings.IsStatusBarEnabled = false;
        w.Settings.AreDefaultContextMenusEnabled = false;  // eigene Menüs in der Oberfläche (Text, Bilder, Dateien)
        w.Settings.IsZoomControlEnabled = true;
        w.WebMessageReceived += async (_, e) =>
        {
            string json = e.WebMessageAsJson.Replace(DataBase, ChatController.DataUrlPrefix, StringComparison.Ordinal);
            // aus dem Explorer gezogene Dateien/Ordner (postMessageWithAdditionalObjects): echte Pfade als „paths“ anhängen
            if (e.AdditionalObjects is { Count: > 0 } extra && System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonObject o)
            {
                var paths = new System.Text.Json.Nodes.JsonArray();
                foreach (object x in extra) if (x is CoreWebView2File f) paths.Add(f.Path);
                o["paths"] = paths;
                json = o.ToJsonString();
            }
            await controller.HandleMessageAsync(json);
        };
        // Links nie im Fenster öffnen, sondern im Standard-Browser
        w.NewWindowRequested += (_, e) => { e.Handled = true; ChatController.OpenInBrowser(e.Uri); };
        w.NavigationStarting += (_, e) =>
        {
            if (!e.Uri.StartsWith($"https://{AppHost}/", StringComparison.OrdinalIgnoreCase)) { e.Cancel = true; ChatController.OpenInBrowser(e.Uri); }
        };
        StartupTimes.Mark("WebView2 einrichten");
        w.Navigate($"https://{AppHost}/index.html");
        timer.Start();
    }

    // ------------------------------------------------------------------ IChatHost

    // Virtuelle Hosts (.example ist reserviert und wird nie im Netz gesucht); NSFW-Kartenbilder siehe cards.js
    private const string AppHost = "app.example", DataHost = "data.example", NsfwHost = "nsfw.example";
    private const string DataBase = "https://" + DataHost + "/";

    public void Post(JsonObject o)
    {
        // Erst den Thread wechseln: web.CoreWebView2 darf nur der UI-Thread lesen (Sub-Agenten posten aus Hintergrund-Threads)
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(() => Post(o)); } catch (InvalidOperationException) { } return; }
        if (web.CoreWebView2 == null) return;
        try { web.CoreWebView2.PostWebMessageAsJson(o.ToJsonString().Replace(ChatController.DataUrlPrefix, DataBase, StringComparison.Ordinal)); } catch { }
    }

    public Task<string?> AskSaveFileAsync(string title, string fileName, string extension, string? folder = null)
    {
        bool image = FilePreview.IsImage(extension);
        using var d = new SaveFileDialog
        {
            Title = title,
            FileName = fileName,
            Filter = extension.Length > 0 ? $"{Lang.T(image ? "pick.image" : "pick.file")} (*{extension})|*{extension}|{Lang.T("pick.allFiles")} (*.*)|*.*" : $"{Lang.T("pick.allFiles")} (*.*)|*.*",
            InitialDirectory = folder != null && Directory.Exists(folder) ? folder
                : Environment.GetFolderPath(image ? Environment.SpecialFolder.MyPictures : Environment.SpecialFolder.MyDocuments),
        };
        return Task.FromResult(d.ShowDialog(this) == DialogResult.OK ? d.FileName : null);
    }

    public Task<string?> ReadTextAsync() => Task.FromResult(Clipboard.ContainsText() ? Clipboard.GetText() : null);

    public Task<byte[]?> ReadImageAsync()
    {
        // „PNG“ (Browser, Bildprogramme) behält die Transparenz; sonst das Windows-Bitmap
        if (Clipboard.TryGetData("PNG", out MemoryStream? png) && png != null) return Task.FromResult<byte[]?>(png.ToArray());
        if (Clipboard.GetImage() is not Image image) return Task.FromResult<byte[]?>(null);
        using (image)
        {
            using var stream = new MemoryStream();
            image.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            return Task.FromResult<byte[]?>(stream.ToArray());
        }
    }

    public async Task<byte[]?> CapturePngAsync(double x, double y, double width, double height, double viewWidth)
    {
        if (web.CoreWebView2 == null) return null;
        using var stream = new MemoryStream();
        await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        stream.Position = 0;
        using var all = new Bitmap(stream);
        // CSS-Pixel → Pixel des Bildes (Bildschirmskalierung und Zoom stecken im Maßstab)
        double scale = viewWidth > 0 ? all.Width / viewWidth : 1;
        var area = Rectangle.Intersect(new Rectangle(0, 0, all.Width, all.Height), Rectangle.Round(new RectangleF(
            (float)(x * scale), (float)(y * scale), (float)(width * scale), (float)(height * scale))));
        if (area.Width <= 0 || area.Height <= 0) return null;
        using Bitmap part = all.Clone(area, all.PixelFormat);
        using var output = new MemoryStream();
        part.Save(output, System.Drawing.Imaging.ImageFormat.Png);
        return output.ToArray();
    }

    public Task<string?> PickFolderAsync(string title)
    {
        if (InvokeRequired) return (Task<string?>)Invoke(() => PickFolderAsync(title));
        using var d = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true, ShowNewFolderButton = true };
        return Task.FromResult(d.ShowDialog(this) == DialogResult.OK ? d.SelectedPath : null);
    }

    public Task<string?> PickFileAsync(string title, string? startFolder)
    {
        if (InvokeRequired) return (Task<string?>)Invoke(() => PickFileAsync(title, startFolder));
        using var d = new OpenFileDialog
        {
            Title = title, CheckFileExists = true, Multiselect = false, ShowHiddenFiles = true,
            Filter = $"{Lang.T("pick.allFiles")} (*.*)|*.*",
            InitialDirectory = startFolder is { Length: > 0 } && Directory.Exists(startFolder) ? startFolder : "",
        };
        return Task.FromResult(d.ShowDialog(this) == DialogResult.OK ? d.FileName : null);
    }

    public Task CopyTextAsync(string text)
    {
        Clipboard.SetText(text);
        return Task.CompletedTask;
    }

    public Task CopyImageAsync(string path)
    {
        using Image image = Image.FromFile(path);
        var data = new DataObject();
        data.SetImage(new Bitmap(image));
        // PNG zusätzlich unverändert: so bleiben die Erzeugungsdaten (Text-Einträge) beim Einfügen erhalten (getestet 12.12.2026)
        if (Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            data.SetData("PNG", false, new MemoryStream(File.ReadAllBytes(path)));
        Clipboard.SetDataObject(data, true);
        return Task.CompletedTask;
    }

    public void SetMinWidth(double width, double scale)
    {
        if (InvokeRequired) { BeginInvoke(() => SetMinWidth(width, scale)); return; }
        // CSS-Pixel → Gerätepixel, dazu Rahmen und Titelleiste (Fenster- minus Innenbreite); WinForms verbreitert das Fenster selbst
        int frame = Width - ClientSize.Width;
        int needed = (int)Math.Ceiling(width * (scale > 0 ? scale : 1)) + frame;
        MinimumSize = new Size(Math.Max(BaseMinimumWidth, needed), MinimumSize.Height);
    }

    public async Task<IBrowserPage> OpenBrowserAsync(string? adBlock, CancellationToken ct)
    {
        // Fenster und WebView2 gehören auf den UI-Thread
        if (InvokeRequired) return await (Task<IBrowserPage>)Invoke(() => OpenBrowserAsync(adBlock, ct));
        try { return await BrowserWindow.OpenAsync(adBlock); }
        catch (WebView2RuntimeNotFoundException) { throw new InvalidOperationException(Lang.T("engine.missingBrowser")); }
    }

    private bool squareCorners;

    public void SetSquareCorners(bool square)
    {
        if (InvokeRequired) { BeginInvoke(() => SetSquareCorners(square)); return; }
        squareCorners = square;
        if (IsHandleCreated) ApplyTitleBar();
    }

    public void SetDarkMode(bool isDark)
    {
        if (InvokeRequired) { BeginInvoke(() => SetDarkMode(isDark)); return; }
        dark = isDark;
        BackColor = web.DefaultBackgroundColor = dark ? DarkBackground : LightBackground;
        if (IsHandleCreated) ApplyTitleBar();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            timer.Dispose();
            controller.Dispose();
        }
        base.Dispose(disposing);
    }

    private static void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category is Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color) Appearance.SystemAccentChanged();
    }

    // ------------------------------------------------------------------ Titelleiste (hell/dunkel)

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTitleBar();
    }

    /// <summary>Titelleiste hell oder dunkel (Windows 10/11) und in den Farben des Chats (Windows 11).</summary>
    private void ApplyTitleBar()
    {
        try
        {
            int on = dark ? 1 : 0;
            DwmSetWindowAttribute(Handle, 20, ref on, sizeof(int));          // DWMWA_USE_IMMERSIVE_DARK_MODE
            // Farben als COLORREF (0x00BBGGRR): Hintergrund, Text, Rand (Linienfarbe) wie in app.css
            int background = dark ? 0x00221A1C : 0x00FAF6F7;               // #1C1A22 / #F7F6FA
            int text = dark ? 0x00EDE6E8 : 0x00241B1E;                     // #E8E6ED / #1E1B24
            int border = dark ? 0x0045353A : 0x00DED2D6;                   // #3A3545 / #D6D2DE
            DwmSetWindowAttribute(Handle, 35, ref background, sizeof(int)); // DWMWA_CAPTION_COLOR (ab Windows 11)
            DwmSetWindowAttribute(Handle, 36, ref text, sizeof(int));       // DWMWA_TEXT_COLOR
            DwmSetWindowAttribute(Handle, 34, ref border, sizeof(int));     // DWMWA_BORDER_COLOR
            int corners = squareCorners ? 1 : 0;                           // DWMWCP_DONOTROUND bzw. DWMWCP_DEFAULT (rund)
            DwmSetWindowAttribute(Handle, 33, ref corners, sizeof(int));    // DWMWA_WINDOW_CORNER_PREFERENCE (ab Windows 11)
        }
        catch { }
    }

    /// <summary>Windows-Einstellung „Standard-App-Modus“ (Hell/Dunkel).</summary>
    private static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }
}
