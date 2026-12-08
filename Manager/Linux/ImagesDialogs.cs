using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using static Local_AI_Manager.Fixed;

namespace Local_AI_Manager;

/// <summary>Name, Titel und Zweck für ein kopiertes Rezept. Ergebnis null = abgebrochen.</summary>
internal sealed class CopyRecipeWindow : Window
{
    public sealed record Result(string Name, string Title, string Usage, bool Overrides);

    private readonly TaskCompletionSource<Result?> result = new();

    private CopyRecipeWindow(string suggestion, string t, string w, bool hasOverrides)
    {
        Title = AppInfo.Versioned("Rezept kopieren");
        Icon = Ui.AppIcon();
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        TextBox name = Input("modell-zweck-stufe", 420);
        name.Text = suggestion;
        TextBox title = Input("Titel", 420);
        title.Text = t;
        TextBox usage = Input("Wofür? (sieht die KI bei der Auswahl)", 560);
        usage.AcceptsReturn = true;
        usage.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        usage.VerticalContentAlignment = VerticalAlignment.Top;
        usage.Height = 19 * 3 + 12;
        usage.Text = w;
        foreach (TextBox box in new[] { name, title, usage }) box.HorizontalAlignment = HorizontalAlignment.Left;
        var overrides = new CheckBox
        {
            Content = "Eigene Anpassungen (Sampler-Werte, Stile, Standard-Stil, Prompt-Hinweis) fest übernehmen", IsChecked = hasOverrides,
            Margin = new Thickness(0, 6, 0, 0),
        };
        TextBlock error = Label("", K.Red);

        string RecipeName() => (name.Text ?? "").Trim().ToLowerInvariant();
        Button ok = MakeButton("Kopieren", K.AccentDark);
        ok.IsDefault = true;
        ok.Click += (_, _) =>
        {
            if (!Regex.IsMatch(RecipeName(), @"^[a-z0-9][a-z0-9_]*(-[a-z0-9_]+){2,}$"))
            { error.Text = "Name: modell-zweck-stufe, nur a–z, 0–9 und _ (z. B. illustrious-anime_iwamushi-normal)."; return; }
            if ((title.Text ?? "").Trim().Length == 0) { error.Text = "Bitte einen Titel angeben."; return; }
            result.TrySetResult(new Result(RecipeName(), (title.Text ?? "").Trim(), (usage.Text ?? "").Trim(), overrides.IsChecked == true));
            Close();
        };
        Button cancel = MakeButton("Abbrechen");
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close();

        TextBlock L(string x)
        {
            TextBlock l = Label(x, K.Dimmed);
            l.Margin = new Thickness(0, 6, 0, 0);
            return l;
        }
        var panel = new StackPanel { Margin = new Thickness(18), Spacing = 4, MaxWidth = 600 };
        foreach (Control c in new Control[]
                 {
                     L("Name (Ordner, auch im Chat nutzbar)"), name, L("Titel"), title, L("Wofür"), usage, overrides,
                     Label("Das neue Rezept liegt in ComfyUI-MCP/recipes und gehört zum selben Bereich. Es ist zunächst nicht Standard.", K.Dimmed),
                     error,
                 })
            panel.Children.Add(c);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
        Opened += (_, _) => name.Focus();
        Closed += (_, _) => result.TrySetResult(null);
    }

    public static Task<Result?> ShowAsync(Window owner, string suggestion, string title, string usage, bool hasOverrides)
    {
        var w = new CopyRecipeWindow(suggestion, title, usage, hasOverrides);
        _ = w.ShowDialog(owner);
        return w.result.Task;
    }
}

/// <summary>Kleiner Dialog: Download-Adresse, Zielordner unter models, optional Dateiname (oder nur den Ordner). null = abgebrochen.</summary>
internal sealed class UrlWindow : Window
{
    public sealed record Result(string Address, string Folder, string? FileName);

    private readonly TaskCompletionSource<Result?> result = new();

    private UrlWindow(List<string> folderList, bool folderOnly)
    {
        Title = AppInfo.Versioned(folderOnly ? "Zielordner wählen" : "Modell von einer Adresse laden");
        Icon = Ui.AppIcon();
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        TextBox address = Input("https://huggingface.co/…/resolve/main/datei.safetensors oder civitai.com/models/…?modelVersionId=…", 600);
        TextBox name = Input("leer = Name aus der Adresse", 300);
        ComboBox folder = EditableDropdown(240);
        foreach (string f in folderList) folder.Items.Add(f);
        folder.Text = folderList.Contains("loras") ? "loras" : folderList.FirstOrDefault() ?? "";
        address.HorizontalAlignment = HorizontalAlignment.Left;

        Button ok = MakeButton(folderOnly ? "Übernehmen" : "Laden", K.AccentDark);
        ok.IsDefault = true;
        ok.Click += (_, _) =>
        {
            string a = (address.Text ?? "").Trim(), o = (folder.Text ?? "").Trim(), n = (name.Text ?? "").Trim();
            if (!folderOnly && !Uri.TryCreate(a, UriKind.Absolute, out _)) { address.Focus(); return; }
            if (o.Length == 0 || o.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { folder.Focus(); return; }
            result.TrySetResult(new Result(a, o, n.Length > 0 ? n : null));
            Close();
        };
        Button cancel = MakeButton("Abbrechen");
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close();

        StackPanel Line(string caption, Control field)
        {
            TextBlock c = Label(caption, K.Dimmed);
            c.VerticalAlignment = VerticalAlignment.Center;
            c.Width = 90;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(c);
            row.Children.Add(field);
            return row;
        }
        var panel = new StackPanel { Margin = new Thickness(18), Spacing = 8, MaxWidth = 640 };
        if (!folderOnly)
        {
            panel.Children.Add(Label("Adresse der Datei (Hugging Face, Civitai oder direkt). Civitai/HF mit Anmeldung: Schlüssel unter Einstellungen → Zugangsschlüssel.", K.Dimmed));
            panel.Children.Add(address);
        }
        panel.Children.Add(Line("Zielordner", folder));
        if (!folderOnly) panel.Children.Add(Line("Dateiname", name));
        panel.Children.Add(Label("checkpoints = komplette SDXL/SD-Modelle · diffusion_models = Flux/Qwen/… · loras · text_encoders · vae · upscale_models", K.Dimmed));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
        Opened += (_, _) => { if (folderOnly) folder.Focus(); else address.Focus(); };
        Closed += (_, _) => result.TrySetResult(null);
    }

    public static Task<Result?> ShowAsync(Window owner, List<string> folderList, bool folderOnly)
    {
        var w = new UrlWindow(folderList, folderOnly);
        _ = w.ShowDialog(owner);
        return w.result.Task;
    }
}
