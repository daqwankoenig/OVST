using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace PhotoSpike.Viewer;

/// <summary>
/// Spike options. Usage:
///   dotnet run --project spikes\PhotoSpike.Viewer -c Release -- &lt;photo folder&gt; [--auto] [--width 2560] [--cache 5]
/// Interactive: Left/Right = flip, mouse wheel = zoom, drag = pan, D = toggle decode mode, 0 = reset zoom, Esc = quit.
/// --auto runs the whole benchmark (both decode modes) unattended, prints a summary and writes PhotoSpike-results.txt.
/// </summary>
internal sealed record SpikeOptions(string Folder, bool Auto, int Width, int CacheSize);

internal static class Program
{
    public static SpikeOptions Options { get; private set; } = new("", false, 2560, 5);

    [STAThread]
    public static int Main(string[] args)
    {
        var folder = args.FirstOrDefault(a => !a.StartsWith("--") && !int.TryParse(a, out _));
        if (folder is null || !Directory.Exists(folder))
        {
            Console.WriteLine("Usage: PhotoSpike.Viewer <photo folder> [--auto] [--width 2560] [--cache 5]");
            return 1;
        }
        Options = new SpikeOptions(
            Path.GetFullPath(folder),
            args.Contains("--auto"),
            IntArg(args, "--width", 2560),
            IntArg(args, "--cache", 5));

        return AppBuilder.Configure<SpikeApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    private static int IntArg(string[] args, string name, int fallback)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var v) ? v : fallback;
    }
}

internal sealed class SpikeApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new ViewerWindow(Program.Options);
        base.OnFrameworkInitializationCompleted();
    }
}
