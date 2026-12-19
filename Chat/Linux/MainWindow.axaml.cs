using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Local_AI_Chat;

/// <summary>
/// Chat-Fenster unter Linux: Webansicht (WebKitGTK über Avalonia.Controls.WebView) mit der Oberfläche aus ..\ui.
/// Die Nachrichten verarbeitet <see cref="ChatController"/> im Kern. Oberfläche und Chat-Bilder liefert ein lokaler
/// Webserver (<see cref="LocalServer"/>), weil WebKitGTK keine virtuellen Hosts wie app.local/data.local kennt.
/// Chat-Bilder heißen im Kern weiter https://data.local/…; das Fenster tauscht die Adresse beim Senden und Empfangen.
/// </summary>
public partial class MainWindow : Window, IChatHost
{
    private readonly Settings settings = null!;
    private readonly ChatController controller = null!;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private LocalServer? server;
    private Bitmap? copiedImage;
    private bool loaded;

    public MainWindow()
    {
        InitializeComponent();
        if (Design.IsDesignMode) return;
        Title = AppInfo.Title;
        settings = Settings.Load();
        controller = new ChatController(this, settings);
        Width = Math.Max(800, settings.WindowWidth);
        Height = Math.Max(600, settings.WindowHeight);
        // Bis die Oberfläche ihr Design meldet ({type:"theme"}): „light“ sofort hell, sonst dunkel wie bisher
        if (settings.Theme == "light") ApplyColors(false);

        web.EnvironmentRequested += (_, e) =>
        {
            // Cache und Daten der Webansicht im Cache-Ordner des Chats (nicht im Standardordner von WebKit)
            if (e is GtkWebViewEnvironmentRequestedEventArgs gtk)
            {
                gtk.BaseDataDirectory = Path.Combine(Settings.LocalFolder, "webkit", "data");
                gtk.BaseCacheDirectory = Path.Combine(Settings.LocalFolder, "webkit", "cache");
            }
            e.EnableDevTools = false;
        };
        web.WebMessageReceived += async (_, e) =>
        {
            if (server == null || e.Body is not string body) return;
            await controller.HandleMessageAsync(body.Replace(server.DataBase, ChatController.DataUrlPrefix, StringComparison.Ordinal));
        };
        // Links nie im Fenster öffnen, sondern im Standard-Browser
        web.NavigationStarted += (_, e) =>
        {
            string url = e.Request?.ToString() ?? "";
            if (server != null && url.StartsWith(server.AppBase, StringComparison.Ordinal)) return;
            e.Cancel = true;
            ChatController.OpenInBrowser(url);
        };
        web.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            ChatController.OpenInBrowser(e.Request?.ToString() ?? "");
        };

        Opened += (_, _) => Start();
        Closing += (_, _) =>
        {
            controller.CancelAll();
            if (WindowState == WindowState.Normal)
            {
                settings.WindowWidth = (int)Math.Round(Bounds.Width);
                settings.WindowHeight = (int)Math.Round(Bounds.Height);
            }
            try { settings.Save(); } catch { }
        };
        Closed += (_, _) =>
        {
            timer.Stop();
            controller.Dispose();
            server?.Dispose();
        };
        timer.Tick += async (_, _) => await controller.TickAsync();
    }

    private void Start()
    {
        try
        {
            string ui = Path.Combine(Settings.LocalFolder, "ui");
            ChatController.ExtractUi(ui);
            Directory.CreateDirectory(Settings.DataFolder);
            server = new LocalServer(ui);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            ShowError(Lang.T("chat.startFailed", ex.Message));
            return;
        }
        loaded = true;
        web.Navigate(new Uri(server.AppBase + "index.html?host=avalonia"));
        timer.Start();
    }

    private void ShowError(string text)
    {
        web.IsVisible = false;
        errorLabel.Text = text;
        errorLabel.IsVisible = true;
    }

    // ------------------------------------------------------------------ IChatHost

    public void Post(JsonObject o)
    {
        if (!loaded || server == null) return;
        string json = o.ToJsonString().Replace(ChatController.DataUrlPrefix, server.DataBase, StringComparison.Ordinal);
        Dispatcher.UIThread.Post(async () =>
        {
            try { await web.InvokeScript("window.lkReceive && window.lkReceive(" + json + ")"); } catch { }
        });
    }

    public async Task<string?> AskSaveFileAsync(string title, string fileName, string extension, string? folder = null)
    {
        string pattern = "*" + extension;
        bool image = FilePreview.IsImage(extension);
        var all = new FilePickerFileType(Lang.T("pick.allFiles")) { Patterns = new[] { "*" } };
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = fileName,
            DefaultExtension = extension.Length > 0 ? extension.TrimStart('.') : null,
            SuggestedStartLocation = (folder != null && Directory.Exists(folder) ? await StorageProvider.TryGetFolderFromPathAsync(folder) : null)
                ?? await StorageProvider.TryGetWellKnownFolderAsync(image ? WellKnownFolder.Pictures : WellKnownFolder.Documents),
            FileTypeChoices = extension.Length > 0
                ? new[] { new FilePickerFileType(Lang.T(image ? "pick.image" : "pick.file") + " (" + pattern + ")") { Patterns = new[] { pattern } }, all }
                : new[] { all },
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> ReadTextAsync() => Clipboard != null ? await Clipboard.TryGetTextAsync() : null;

    private static readonly DataFormat<byte[]> PngFormat = DataFormat.CreateBytesPlatformFormat("image/png");

    public async Task<byte[]?> ReadImageAsync()
    {
        if (Clipboard == null) return null;
        // erst die PNG-Datei selbst (mit Text-Einträgen), sonst das Bild neu als PNG
        if (await Clipboard.TryGetValueAsync(PngFormat) is { Length: > 0 } png) return png;
        if (await Clipboard.TryGetBitmapAsync() is not Bitmap bitmap) return null;
        using (bitmap)
        {
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            return stream.ToArray();
        }
    }

    /// <summary>WebKitGTK (über Avalonia) bietet kein Bild der Ansicht.</summary>
    public Task<byte[]?> CapturePngAsync(double x, double y, double width, double height, double viewWidth) => Task.FromResult<byte[]?>(null);

    public async Task<string?> PickFolderAsync(string title)
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickFileAsync(string title, string? startFolder)
    {
        IStorageFolder? start = startFolder is { Length: > 0 } && Directory.Exists(startFolder) ? await StorageProvider.TryGetFolderFromPathAsync(startFolder) : null;
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = false, SuggestedStartLocation = start,
            FileTypeFilter = new[] { new FilePickerFileType(Lang.T("pick.allFiles")) { Patterns = new[] { "*" } } },
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task CopyTextAsync(string text)
    {
        if (Clipboard != null) await Clipboard.SetTextAsync(text);
    }

    public async Task CopyImageAsync(string path)
    {
        if (Clipboard == null) return;
        // PNG unverändert als image/png: so bleiben die Erzeugungsdaten (Text-Einträge) erhalten (unter Linux ungetestet)
        if (Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
        {
            await Clipboard.SetValueAsync(PngFormat, await File.ReadAllBytesAsync(path));
            return;
        }
        // Bild behalten: unter X11 holt sich das Zielprogramm die Daten erst beim Einfügen
        Bitmap? previous = copiedImage;
        copiedImage = new Bitmap(path);
        await Clipboard.SetBitmapAsync(copiedImage);
        previous?.Dispose();
    }

    public void SetMinWidth(double width, double scale)
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetMinWidth(width, scale)); return; }
        // CSS-Pixel → Gerätepixel → Avalonia-Einheiten; ist das Fenster schmaler, wird es verbreitert
        double scaling = RenderScaling > 0 ? RenderScaling : 1;
        MinWidth = Math.Max(BaseMinimumWidth, Math.Ceiling(width * (scale > 0 ? scale : 1) / scaling));
        if (WindowState == WindowState.Normal && Bounds.Width < MinWidth) Width = MinWidth;
    }

    /// <summary>Mindestbreite aus MainWindow.axaml, bis die Oberfläche ihre eigene meldet.</summary>
    private const double BaseMinimumWidth = 760;

    /// <summary>Browser der KI: installiertes Chromium (bzw. Chrome/Edge) als eigenes Fenster mit eigenem Profil (ungetestet).</summary>
    async Task<IBrowserPage> IChatHost.OpenBrowserAsync(string? adBlock, CancellationToken ct) =>
        await ChromiumPage.StartAsync(BrowserTools.ProfileFolder, adBlock, ct);

    /// <summary>Fensterecken bestimmt unter Linux der Fenstermanager.</summary>
    public void SetSquareCorners(bool square) { }

    public void SetDarkMode(bool dark)
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetDarkMode(dark)); return; }
        ApplyColors(dark);
    }

    /// <summary>Fenster, Fehlermeldung und Systemdialoge hell oder dunkel – passend zur Oberfläche (Farben wie in app.css).</summary>
    private void ApplyColors(bool dark)
    {
        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = dark ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
        var background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(dark ? "#1C1A22" : "#F7F6FA"));
        Background = background;
        web.Background = background;
        errorLabel.Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(dark ? "#E8E6ED" : "#1E1B24"));
    }
}
