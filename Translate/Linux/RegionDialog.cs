using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Local_AI_Translate;

/// <summary>Was im Bearbeiten-Feld gewählt wurde.</summary>
internal enum RegionDialogResult { Cancel, Apply, Delete }

/// <summary>
/// Bearbeiten-Feld für eine Textstelle (Doppelklick im Bearbeitungsmodus): erkannten Text korrigieren und neu übersetzen
/// lassen, die Übersetzung selbst ändern, Schriftgröße fest oder automatisch, Original stehen lassen, die Position der
/// Übersetzung zurücksetzen oder den Bereich löschen. Wurde nur das Original geändert, übersetzt „Übernehmen“ es neu.
/// </summary>
internal sealed class RegionDialog : Window
{
    private readonly Func<string, CancellationToken, Task<string>> translate;
    private readonly TextBox original, translation;
    private readonly CheckBox autoSize, keepOriginal;
    private readonly NumericUpDown size;
    private readonly TextBlock status;
    private readonly Button retranslateButton, deleteButton, resetButton, applyButton;
    private readonly string startOriginal;
    private readonly double unitsPerPixel;
    private string lastTranslation;
    private CancellationTokenSource? running;

    public RegionDialogResult Choice { get; private set; } = RegionDialogResult.Cancel;
    public string OriginalText => (original.Text ?? "").Replace("\r\n", "\n").Trim();
    public string TranslationText => (translation.Text ?? "").Replace("\r\n", "\n").Trim();
    public bool KeepOriginal => keepOriginal.IsChecked == true;
    public bool ResetPlacement { get; private set; }
    /// <summary>Feste Schriftgröße in Bildpunkten; null = automatisch.</summary>
    public double? ChosenFontSize => autoSize.IsChecked == true ? null : (double)(size.Value ?? 12) / unitsPerPixel;

    /// <param name="unitsPerPixel">Angezeigte Einheit je Bildpunkt (PDF: Punkt, Bild: 1 = Pixel).</param>
    /// <param name="unit">Name der Einheit („pt“ oder „px“).</param>
    /// <param name="translate">Text übersetzen (für „Neu übersetzen“).</param>
    public RegionDialog(TextRegion region, double unitsPerPixel, string unit, WindowIcon? icon, Func<string, CancellationToken, Task<string>> translate)
    {
        this.translate = translate;
        this.unitsPerPixel = unitsPerPixel;
        Title = "Textstelle bearbeiten";
        if (icon != null) Icon = icon;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Width = 600;
        Height = 540;
        MinWidth = 600;
        MinHeight = 460;

        original = TextArea(region.Text);
        retranslateButton = new Button { Content = "Neu übersetzen" };
        status = new TextBlock { Classes = { "dimmed" }, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        translation = TextArea(region.Translation ?? "");
        autoSize = new CheckBox { Content = "Schriftgröße automatisch", IsChecked = region.FontSize == null };
        double shown = (region.FontSize ?? (region.DrawnSize > 0 ? region.DrawnSize : region.LineHeight)) * unitsPerPixel;
        size = new NumericUpDown
        {
            Minimum = 2, Maximum = 400, Increment = 0.5m, FormatString = "0.0", Width = 130,
            Value = Math.Clamp((decimal)Math.Round(shown * 2) / 2, 2, 400), IsEnabled = region.FontSize != null,
        };
        keepOriginal = new CheckBox { Content = "Nicht übersetzen (Original stehen lassen)", IsChecked = region.KeepOriginal };
        deleteButton = new Button { Content = "Bereich löschen" };
        resetButton = new Button { Content = "Position zurücksetzen", IsEnabled = region.Placement != null };
        var cancelButton = new Button { Content = "Abbrechen" };
        applyButton = new Button { Content = "Übernehmen", Classes = { "accent" } };
        startOriginal = OriginalText;
        lastTranslation = TranslationText;

        // Aufbau: Original (2 Teile), Knopf „Neu übersetzen“, Übersetzung (3 Teile), Schriftgröße, Original stehen lassen, Knöpfe
        var grid = new Grid
        {
            Margin = new Thickness(16, 12, 16, 16),
            RowDefinitions = new RowDefinitions("Auto,2*,Auto,Auto,3*,Auto,Auto,Auto"),
            RowSpacing = 6,
        };
        void Add(Control c, int row) { Grid.SetRow(c, row); grid.Children.Add(c); }
        Add(new TextBlock { Classes = { "dimmed" }, Text = "Erkannter Text (Original) – korrigieren, falls falsch gelesen" }, 0);
        Add(original, 1);
        var retranslateRow = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
        DockPanel.SetDock(retranslateButton, Dock.Left);
        retranslateRow.Children.Add(retranslateButton);
        status.Margin = new Thickness(10, 0, 0, 0);
        retranslateRow.Children.Add(status);
        Add(retranslateRow, 2);
        Add(new TextBlock { Classes = { "dimmed" }, Text = "Übersetzung" }, 3);
        Add(translation, 4);
        var sizeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 6, 0, 0) };
        sizeRow.Children.Add(autoSize);
        sizeRow.Children.Add(size);
        sizeRow.Children.Add(new TextBlock { Classes = { "dimmed" }, Text = unit, VerticalAlignment = VerticalAlignment.Center });
        Add(sizeRow, 5);
        Add(keepOriginal, 6);
        var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var leftButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        leftButtons.Children.Add(deleteButton);
        leftButtons.Children.Add(resetButton);
        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        rightButtons.Children.Add(cancelButton);
        rightButtons.Children.Add(applyButton);
        DockPanel.SetDock(leftButtons, Dock.Left);
        buttons.Children.Add(leftButtons);
        buttons.Children.Add(rightButtons);
        Add(buttons, 7);
        Content = grid;

        autoSize.IsCheckedChanged += (_, _) => size.IsEnabled = autoSize.IsChecked != true;
        keepOriginal.IsCheckedChanged += (_, _) => UpdateKeep();
        UpdateKeep();
        retranslateButton.Click += async (_, _) => await RetranslateAsync();
        deleteButton.Click += (_, _) => { Choice = RegionDialogResult.Delete; Close(); };
        resetButton.Click += (_, _) =>
        {
            ResetPlacement = true;
            resetButton.IsEnabled = false;
            SetStatus("Position wird beim Übernehmen zurückgesetzt.", "dimmed");
        };
        cancelButton.Click += (_, _) => Close();
        applyButton.Click += async (_, _) => await ApplyAsync();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Closed += (_, _) => running?.Cancel();
    }

    private static TextBox TextArea(string text) => new()
    {
        Text = text.Replace("\r\n", "\n"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontSize = 15,
    };

    private void UpdateKeep() => translation.IsEnabled = retranslateButton.IsEnabled = keepOriginal.IsChecked != true;

    private void SetStatus(string text, string color)
    {
        status.Text = text;
        foreach (string c in new[] { "dimmed", "yellow", "red", "green" }) status.Classes.Set(c, c == color);
    }

    private async Task<bool> RetranslateAsync()
    {
        string text = OriginalText;
        if (text.Length == 0) { SetStatus("Kein Text zum Übersetzen.", "yellow"); return false; }
        running?.Cancel();
        var cts = running = new CancellationTokenSource();
        SetBusy(true);
        SetStatus("Übersetze …", "dimmed");
        try
        {
            string result = await translate(text, cts.Token);
            if (cts.IsCancellationRequested) return false;
            if (result.Length == 0) { SetStatus("Das Modell hat keine brauchbare Übersetzung geliefert.", "yellow"); return false; }
            translation.Text = result;
            lastTranslation = TranslationText;
            SetStatus("Neu übersetzt.", "dimmed");
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            SetStatus("Fehler: " + Errors.Describe(ex), "red");
            return false;
        }
        finally { SetBusy(false); }
    }

    private async Task ApplyAsync()
    {
        // Original korrigiert, Übersetzung aber nicht angefasst: erst neu übersetzen
        if (keepOriginal.IsChecked != true && OriginalText != startOriginal && TranslationText == lastTranslation)
            if (!await RetranslateAsync()) return;
        Choice = RegionDialogResult.Apply;
        Close();
    }

    private void SetBusy(bool busy)
    {
        retranslateButton.IsEnabled = !busy && keepOriginal.IsChecked != true;
        applyButton.IsEnabled = deleteButton.IsEnabled = !busy;
    }
}
