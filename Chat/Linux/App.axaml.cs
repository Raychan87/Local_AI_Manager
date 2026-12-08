using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace Local_AI_Chat;

/// <summary>Programm unter Linux: ein Fenster mit der Chat-Oberfläche; Schließen beendet den Chat (wie unter Windows).</summary>
public partial class App : Application
{
    private MainWindow? window;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            window = new MainWindow();
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Zweiter Programmstart: Fenster nach vorn holen. Aus einem Fremd-Thread.</summary>
    internal void ShowFromOutside() => Dispatcher.UIThread.Post(() =>
    {
        if (window == null) return;
        if (window.WindowState == Avalonia.Controls.WindowState.Minimized) window.WindowState = Avalonia.Controls.WindowState.Normal;
        window.Show();
        window.Activate();
    });
}
