using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace Local_AI_Manager;

/// <summary>Viewer: Modell-Einträge für VS Code zum Kopieren (wird bei jedem Öffnen neu erzeugt, nichts gespeichert).</summary>
internal sealed class VsCodeWindow : Window
{
    private readonly ComboBox address = new() { Width = 300 };
    private readonly TextBox view = new() { IsReadOnly = true, AcceptsReturn = true, FontFamily = new FontFamily("monospace") };
    private readonly TextBlock status = Ui.Text(Lang.T("vscode.beingCreated"), "dimmed");
    private readonly string network = VsCodeConfig.NetworkAddress();
    private IReadOnlyList<VsCodeConfig.Entry> entries = Array.Empty<VsCodeConfig.Entry>();

    public VsCodeWindow()
    {
        Title = AppInfo.Versioned(Lang.T("vscode.localAiManagerVs"));
        Icon = Ui.AppIcon();
        Width = 620;
        Height = 700;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        address.ItemsSource = new[] { Lang.T("vscode.thisPc1270"), Lang.T("vscode.network0", network) };
        address.SelectedIndex = 0;
        address.SelectionChanged += (_, _) => Fill();

        var top = Ui.Row(address, Ui.Button(Lang.T("images.copy"), () => _ = CopyAsync(), accent: true));
        top.Margin = new Thickness(0, 0, 0, 10);
        status.Margin = new Thickness(0, 10, 0, 0);
        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        root.Children.Add(top);
        root.Children.Add(status);
        root.Children.Add(view);
        Content = root;

        Opened += async (_, _) =>
        {
            try
            {
                entries = await VsCodeConfig.ReadAsync();
                Fill();
            }
            catch (Exception ex) { status.Text = Lang.T("vscode.error") + ex.Message; }
        };
    }

    private void Fill()
    {
        view.Text = VsCodeConfig.Build(entries, address.SelectedIndex == 1 ? network : "127.0.0.1");
        string note = VsCodeConfig.Note(entries);
        status.Text = entries.Count == 0 ? Lang.T("vscode.noLlamaCppStrata")
                    : Lang.T("vscode.0Entries", entries.Count) + (note.Length > 0 ? " " + note : "");
    }

    private async Task CopyAsync()
    {
        if (string.IsNullOrEmpty(view.Text) || Clipboard == null) return;
        try
        {
            await Clipboard.SetTextAsync(view.Text);
            status.Text = Lang.T("vscode.copiedPasteIntoModels");
        }
        catch (Exception ex) { status.Text = Lang.T("vscode.copyingFailed") + ex.Message; }
    }
}
