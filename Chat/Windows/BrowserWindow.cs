using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Local_AI_Chat;

/// <summary>
/// Browser der KI unter Windows: eigenes Fenster mit WebView2 (Edge-Engine, von Windows aktuell gehalten) und eigenem,
/// dauerhaftem Profil (<see cref="BrowserTools.ProfileFolder"/>). Gesteuert über das DevTools-Protokoll von WebView2;
/// der Nutzer kann im Fenster selbst klicken, sich anmelden oder ein Captcha lösen.
/// </summary>
internal sealed class BrowserWindow : Form, IBrowserPage
{
    private readonly WebView2 web = new() { Dock = DockStyle.Fill };
    private volatile bool alive;

    private BrowserWindow()
    {
        Text = AppInfo.Versioned(Lang.T("browser.window.title"));
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? Application.ExecutablePath); } catch { }
        StartPosition = FormStartPosition.WindowsDefaultLocation;
        Size = new Size(1280, 900);
        Controls.Add(web);
        FormClosed += (_, _) => alive = false;
    }

    /// <summary>
    /// Fenster öffnen (auf dem UI-Thread aufrufen) und WebView2 mit dem Profil des Browsers starten; <paramref name="adBlock"/> =
    /// Ordner von uBlock Origin Lite (null = Werbeblocker aus bzw. nicht vorhanden).
    /// </summary>
    public static async Task<BrowserWindow> OpenAsync(string? adBlock)
    {
        var w = new BrowserWindow();
        w.Show();
        try
        {
            Directory.CreateDirectory(BrowserTools.ProfileFolder);
            var options = new CoreWebView2EnvironmentOptions { AreBrowserExtensionsEnabled = true };
            CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, BrowserTools.ProfileFolder, options);
            await w.web.EnsureCoreWebView2Async(environment);
            w.adBlockId = await InstallAdBlockAsync(w.web.CoreWebView2.Profile, adBlock);
        }
        catch
        {
            w.Close();
            throw;
        }
        CoreWebView2 c = w.web.CoreWebView2;
        c.Settings.AreDevToolsEnabled = false;
        c.Settings.IsStatusBarEnabled = true;
        // Neue Fenster (target=_blank) im selben Fenster öffnen, damit die KI sie sieht
        // (Seiten von Erweiterungen nicht – sie würden die Seite der KI verdrängen)
        c.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (!e.Uri.StartsWith("chrome-extension:", StringComparison.OrdinalIgnoreCase)) c.Navigate(e.Uri);
        };
        c.DocumentTitleChanged += (_, _) => w.Text = w.Caption() + " · " + c.DocumentTitle;
        // Downloads anhalten und nachfragen (Download-Handler von BrowserTools); ohne Handler oder abgelehnt: abbrechen
        c.DownloadStarting += async (_, e) =>
        {
            CoreWebView2Deferral deferral = e.GetDeferral();
            try
            {
                string? target = null;
                if (w.Download is { } handler)
                {
                    long? size = e.DownloadOperation.TotalBytesToReceive is ulong n ? (long)n : null;
                    target = await handler(new BrowserDownload(e.DownloadOperation.Uri, Path.GetFileName(e.ResultFilePath), size));
                }
                if (target == null) e.Cancel = true;
                else { e.ResultFilePath = target; e.Handled = true; }
            }
            catch (Exception ex) { AppLog.Error(ex); e.Cancel = true; }
            finally { deferral.Complete(); }
        };
        w.Text = w.Caption();
        w.alive = true;
        return w;
    }

    public bool Alive => alive && !IsDisposed;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<BrowserDownload, Task<string?>>? Download { get; set; }

    private string? adBlockId;

    private string Caption() => AppInfo.Versioned(Lang.T("browser.window.title")) + (adBlockId != null ? Lang.T("browser.window.adBlockOn") : Lang.T("browser.window.adBlockOff"))
        + (EngineCheck.Warning != null ? Lang.T("browser.window.outdated") : "");

    public Task<string?> AdBlockIdAsync(CancellationToken ct) => Task.FromResult(adBlockId);

    /// <summary>Fenster nach vorn, auch aus anderen Threads (ersetzt bewusst Control.BringToFront).</summary>
    public new void BringToFront()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(BringToFront); } catch (InvalidOperationException) { } return; }
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    /// <summary>
    /// uBlock Origin Lite im Profil installieren. Er kommt immer aus demselben festen Ordner (<see cref="AdBlock.ActiveFolder"/>),
    /// daher bleibt er installiert, WebView2 lädt neue Dateien beim Start selbst und seine Einstellungen bleiben erhalten.
    /// Der Ordner steht in ublock.txt im Profil; ein anderer Ordner (ältere Fassung) wird ersetzt. Nach dem Installieren kurz
    /// warten, bis die Regeln geladen sind (gemessen 11.12.2026: nach 4 s blockiert). adBlock = null: Blocker ausschalten.
    /// Rückgabe: Kennung des aktiven Blockers oder null.
    /// </summary>
    private static async Task<string?> InstallAdBlockAsync(CoreWebView2Profile profile, string? adBlock)
    {
        try
        {
            string marker = Path.Combine(BrowserTools.ProfileFolder, "ublock.txt");
            IReadOnlyList<CoreWebView2BrowserExtension> installed = await profile.GetBrowserExtensionsAsync();
            var ublock = installed.Where(e => e.Name.Contains("uBlock", StringComparison.OrdinalIgnoreCase)).ToList();
            string? installedFrom = File.Exists(marker) ? File.ReadAllText(marker).Trim() : null;
            if (adBlock == null)
            {
                foreach (var e in ublock) if (e.IsEnabled) await e.EnableAsync(false);
                return null;
            }
            if (installedFrom == adBlock && ublock.Count == 1)
            {
                if (!ublock[0].IsEnabled) await ublock[0].EnableAsync(true);
                return ublock[0].Id;
            }
            foreach (var e in ublock) await e.RemoveAsync();
            CoreWebView2BrowserExtension added = await profile.AddBrowserExtensionAsync(adBlock);
            File.WriteAllText(marker, adBlock);
            AppLog.Info($"Browser der KI: {added.Name} aus {adBlock} installiert");
            await Task.Delay(4000);
            return added.Id;
        }
        catch (Exception ex)
        {
            AppLog.Error("Browser der KI: Werbeblocker nicht installiert: " + ex.Message);
            return null;
        }
    }

    public Task<JsonObject> CallAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        if (!Alive) throw new InvalidOperationException(Lang.T("browser.closed"));
        // WebView2 nur auf dem UI-Thread; das Ergebnis kommt als JSON-Text
        if (InvokeRequired) return (Task<JsonObject>)Invoke(() => CallAsync(method, parameters, ct));
        return Run();

        async Task<JsonObject> Run()
        {
            string json = await web.CoreWebView2.CallDevToolsProtocolMethodAsync(method, parameters.ToJsonString()).WaitAsync(TimeSpan.FromSeconds(30), ct);
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
    }

    void IDisposable.Dispose()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(Close); } catch (InvalidOperationException) { } return; }
        Close();
    }
}
