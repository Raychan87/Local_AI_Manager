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
        Title = AppInfo.Versioned(Lang.T("images.copyRecipe"));
        Icon = Ui.AppIcon();
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        TextBox name = Input(Lang.T("images.modelPurposeLevel"), 420);
        name.Text = suggestion;
        TextBox title = Input(Lang.T("images.title"), 420);
        title.Text = t;
        TextBox usage = Input(Lang.T("images.whatForTheAi"), 560);
        usage.AcceptsReturn = true;
        usage.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        usage.VerticalContentAlignment = VerticalAlignment.Top;
        usage.Height = 19 * 3 + 12;
        usage.Text = w;
        foreach (TextBox box in new[] { name, title, usage }) box.HorizontalAlignment = HorizontalAlignment.Left;
        var overrides = new CheckBox
        {
            Content = Lang.T("images.applyOwnAdjustmentsSampler"), IsChecked = hasOverrides,
            Margin = new Thickness(0, 6, 0, 0),
        };
        TextBlock error = Label("", K.Red);

        string RecipeName() => (name.Text ?? "").Trim().ToLowerInvariant();
        Button ok = MakeButton(Lang.T("images.copy"), K.AccentDark);
        ok.IsDefault = true;
        ok.Click += (_, _) =>
        {
            if (!Regex.IsMatch(RecipeName(), @"^[a-z0-9][a-z0-9_]*(-[a-z0-9_]+){2,}$"))
            { error.Text = Lang.T("images.nameModelPurposeLevel"); return; }
            if ((title.Text ?? "").Trim().Length == 0) { error.Text = Lang.T("images.pleaseEnterATitle"); return; }
            result.TrySetResult(new Result(RecipeName(), (title.Text ?? "").Trim(), (usage.Text ?? "").Trim(), overrides.IsChecked == true));
            Close();
        };
        Button cancel = MakeButton(Lang.T("models.cancel"));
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
                     L(Lang.T("images.nameFolderAlsoUsable")), name, L(Lang.T("images.title")), title, L(Lang.T("images.whatFor")), usage, overrides,
                     Label(Lang.T("images.theNewRecipeIs2"), K.Dimmed),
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
        Title = AppInfo.Versioned(folderOnly ? Lang.T("images.chooseTargetFolder") : Lang.T("images.loadModelFromAn"));
        Icon = Ui.AppIcon();
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        TextBox address = Input(Lang.T("images.httpsHuggingfaceCoResolve"), 600);
        TextBox name = Input(Lang.T("images.emptyNameFromThe"), 300);
        ComboBox folder = EditableDropdown(240);
        foreach (string f in folderList) folder.Items.Add(f);
        folder.Text = folderList.Contains("loras") ? "loras" : folderList.FirstOrDefault() ?? "";
        address.HorizontalAlignment = HorizontalAlignment.Left;

        Button ok = MakeButton(folderOnly ? Lang.T("images.apply") : Lang.T("images.load"), K.AccentDark);
        ok.IsDefault = true;
        ok.Click += (_, _) =>
        {
            string a = (address.Text ?? "").Trim(), o = (folder.Text ?? "").Trim(), n = (name.Text ?? "").Trim();
            if (!folderOnly && !Uri.TryCreate(a, UriKind.Absolute, out _)) { address.Focus(); return; }
            if (o.Length == 0 || o.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { folder.Focus(); return; }
            result.TrySetResult(new Result(a, o, n.Length > 0 ? n : null));
            Close();
        };
        Button cancel = MakeButton(Lang.T("models.cancel"));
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
            panel.Children.Add(Label(Lang.T("images.addressOfTheFile2"), K.Dimmed));
            panel.Children.Add(address);
        }
        panel.Children.Add(Line(Lang.T("images.targetFolder"), folder));
        if (!folderOnly) panel.Children.Add(Line(Lang.T("images.fileName"), name));
        panel.Children.Add(Label(Lang.T("images.checkpointsCompleteSdxlSd"), K.Dimmed));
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
