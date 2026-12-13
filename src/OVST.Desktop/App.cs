using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using AvaloniaApplication = Avalonia.Application;

namespace OVST.Desktop;

internal sealed class App : AvaloniaApplication
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
{
    var startup = DesktopStartup.Run(AppContext.BaseDirectory);
    desktop.MainWindow = new MainWindow(startup);
}

        base.OnFrameworkInitializationCompleted();
    }
}
