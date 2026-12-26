using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using static Local_AI_Manager.Fixed;

namespace Local_AI_Manager;

/// <summary>
/// LoRA auf Hugging Face suchen: zeigt nur echte LoRA-Dateien und ob sie zum Modell passen. Ergebnis: gewählte Datei und ob
/// daraus ein eigener Eintrag wird; geladen wird danach im Modelle-Fenster.
/// </summary>
internal sealed class LoraWindow : Window
{
    private readonly TaskCompletionSource<(LoraFile File, bool AsOwnEntry)?> result = new();
    private readonly GgufInfo? model;
    private readonly string? origin;
    private readonly bool canAddEntry;
    private readonly TextBox search;
    private readonly ListBox results;
    private readonly TextBlock status;
    private readonly Button own, here, link;
    private List<string>? baseModels;
    private CancellationTokenSource? cts;
    private bool closed;

    private LoraWindow(GgufInfo? model, string? origin, string modelName, bool canAddEntry)
    {
        (this.model, this.origin, this.canAddEntry) = (model, origin, canAddEntry);
        Title = AppInfo.Versioned(Lang.T("lora.title"));
        Icon = Ui.AppIcon();
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 10, Width = 768 };
        panel.Children.Add(Ui.Text(Lang.T("lora.explain", modelName), "dimmed"));
        search = Input(Lang.T("lora.searchHint"), 650);
        Button go = MakeButton(Lang.T("lora.search"), K.AccentDark);
        panel.Children.Add(Ui.Row(search, go));
        results = List();
        results.Height = 384;
        panel.Children.Add(results);
        status = Label("", K.Dimmed, trim: true);
        panel.Children.Add(status);

        own = MakeButton(Lang.T("lora.ownEntry"), K.AccentDark);
        here = MakeButton(Lang.T("lora.useHere"));
        link = MakeButton(Lang.T("models.openOnHuggingFace"));
        Button cancel = MakeButton(Lang.T("models.cancel"));
        cancel.IsCancel = true;
        Tip(own, Lang.T("lora.ownEntryTip"));
        Tip(here, Lang.T("lora.useHereTip"));
        panel.Children.Add(Ui.Row(own, here, link, cancel));
        Content = panel;

        go.Click += async (_, _) => await SearchAsync();
        search.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await SearchAsync(); } };
        results.SelectionChanged += (_, _) => Check();
        link.Click += (_, _) => { if (Selected(results) is LoraFile f) Open("https://huggingface.co/" + f.Repo); };
        own.Click += (_, _) => Finish(true);
        here.Click += (_, _) => Finish(false);
        cancel.Click += (_, _) => Close();
        Opened += async (_, _) => await SearchAsync();
        Closed += (_, _) => { closed = true; cts?.Cancel(); result.TrySetResult(null); };
        Check();
    }

    public static Task<(LoraFile File, bool AsOwnEntry)?> ShowAsync(Window owner, GgufInfo? model, string? origin, string modelName, bool canAddEntry)
    {
        var w = new LoraWindow(model, origin, modelName, canAddEntry);
        _ = w.ShowDialog(owner);
        return w.result.Task;
    }

    private void Finish(bool asOwnEntry)
    {
        if (Selected(results) is not LoraFile f) return;
        result.TrySetResult((f, asOwnEntry));
        Close();
    }

    private void Check()
    {
        bool ok = Selected(results) is LoraFile f && Lora.Fits(f.Header, model) != false;
        here.IsEnabled = ok;
        own.IsEnabled = ok && canAddEntry;
        link.IsEnabled = Selected(results) != null;
    }

    private void Report(string text, string color)
    {
        status.Text = text;
        status.Fg(color);
    }

    private async Task SearchAsync()
    {
        cts?.Cancel();
        cts = new CancellationTokenSource();
        CancellationToken ct = cts.Token;
        results.Items.Clear();
        ResetScroll(results);
        Check();
        Report(Lang.T("models.searching"), K.Yellow);
        try
        {
            baseModels ??= await Lora.BaseModelsAsync(origin, ct);
            var progress = new Progress<(int Done, int All)>(x =>
            {
                if (!closed && !ct.IsCancellationRequested && x.Done < x.All) Report(Lang.T("lora.checking", x.Done, x.All), K.Yellow);
            });
            List<LoraFile> files = await Lora.SearchAsync(search.Text ?? "", baseModels, model, progress, ct);
            if (closed || ct.IsCancellationRequested) return;
            cts.Cancel();   // späte Fortschrittsmeldungen nicht mehr anzeigen
            foreach (LoraFile f in files) { LoraFile file = f; results.Items.Add(Row(file, 44, (g, r) => DrawResult(g, r, file, model))); }
            int fits = files.Count(f => Lora.Fits(f.Header, model) == true);
            Report(files.Count == 0 ? Lang.T("lora.nothing") : Lang.T("lora.found", files.Count, fits), files.Count == 0 ? K.Red : K.Dimmed);
            if (fits > 0) results.SelectedIndex = 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closed && !ct.IsCancellationRequested) Report(Lang.T("images.searchFailed") + ex.Message, K.Red); }
    }

    private static void DrawResult(DrawingContext g, Rect r, LoraFile f, GgufInfo? model)
    {
        (string mark, string color) = Lora.Fits(f.Header, model) switch
        {
            true => ("✓ " + Lang.T("fit.good"), K.Green),
            false => (Lang.T("lora.doesNotFit"), K.Red),
            _ => (Lang.T("lora.unknownFit"), K.Yellow),
        };
        Draw.Text(g, f.Label, new Rect(10, 4, r.Width - 190, 20), K.Text, bold: true);
        Draw.Text(g, mark, new Rect(r.Width - 175, 5, 165, 20), color, Draw.Small, right: true);
        string line = $"{f.Repo}  ·  {f.Size / 1048576.0:0.#} MB" + (f.Downloads > 0 ? "  ·  ↓ " + HuggingFace.Number(f.Downloads) : "")
                      + (f.Present ? "  ·  " + Lang.T("models.loadedCheck").Trim() : "");
        Draw.Text(g, line, new Rect(10, 23, r.Width - 20, 18), K.Dimmed, Draw.Small);
    }
}
