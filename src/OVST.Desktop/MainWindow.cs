using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using OVST.Application;

namespace OVST.Desktop;

internal sealed class MainWindow : Window
{
    private readonly DesktopStartupResult _startup;

    public MainWindow(DesktopStartupResult startup)
    {
        _startup = startup;

        Title = "OVST";
        Width = 1000;
        Height = 700;
        MinWidth = 720;
        MinHeight = 480;

        Content = startup.Status == DesktopStartupStatus.AttentionRequired
            ? BuildAttentionRequired()
            : BuildSites();
    }

    private Control BuildAttentionRequired()
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(32),
            Spacing = 16,
        };

        panel.Children.Add(new TextBlock
        {
            Text = "Attention required",
            FontSize = 28,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });

        panel.Children.Add(new TextBlock
        {
            Text = "OVST cannot safely open the normal inspection workspace right now.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        });

        foreach (var notice in _startup.Notices)
        {
            panel.Children.Add(new TextBlock
            {
                Text = notice,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            });
        }

        return panel;
    }

    private Control BuildSites()
    {
        var repository = _startup.Sites
            ?? throw new InvalidOperationException("A ready startup must provide Site access.");

        var sites = repository.ListSites();

        var panel = new StackPanel
        {
            Margin = new Thickness(32),
            Spacing = 16,
        };

        panel.Children.Add(new TextBlock
        {
            Text = "Sites",
            FontSize = 28,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });

        foreach (var notice in _startup.Notices)
        {
            panel.Children.Add(new TextBlock
            {
                Text = notice,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            });
        }

        if (sites.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "No Sites yet.",
            });

            return panel;
        }

        foreach (SiteDetails site in sites)
        {
            var sitePanel = new StackPanel
            {
                Spacing = 4,
            };

            sitePanel.Children.Add(new TextBlock
            {
                Text = site.Name,
                FontSize = 18,
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
            });

            sitePanel.Children.Add(new TextBlock
            {
                Text = site.Address,
            });

            panel.Children.Add(new Border
            {
                Padding = new Thickness(16),
                Child = sitePanel,
            });
        }

        return panel;
    }
}