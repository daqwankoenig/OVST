using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using OVST.Application;
using OVST.Infrastructure;

namespace OVST.Desktop;

internal sealed class MainWindow : Window
{
    private readonly DesktopStartupResult _startup;
    private readonly ISiteRepository? _repository;
    private readonly IInspectionRepository? _inspections;
    private string? _pendingOldCopy;
    private string? _pendingPreviousData;

    public MainWindow(DesktopStartupResult startup)
    {
        _startup = startup;
        _repository = startup.Sites;
        _inspections = startup.Inspections;
        _pendingOldCopy = startup.PendingOldCopy;
        _pendingPreviousData = startup.PendingPreviousData;

        Title = "OVST";
        Width = 1000;
        Height = 700;
        MinWidth = 720;
        MinHeight = 480;

        Content = startup.Status == DesktopStartupStatus.AttentionRequired
            ? BuildAttentionRequired()
            : BuildHomeView();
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

        panel.Children.Add(new TextBlock
        {
            Text = "OVST has preserved any available data and files. Normal work is temporarily unavailable.",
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

    private Control BuildSitesView()
    {
        var repository = _repository
            ?? throw new InvalidOperationException("A ready startup must provide Site access.");

        var panel = new StackPanel
        {
            Margin = new Thickness(32),
            Spacing = 16,
        };

        var headingRow = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
        };

        headingRow.Children.Add(new TextBlock
        {
            Text = "Sites",
            FontSize = 28,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var homeButton = new Button
        {
            Content = "Back to Home",
            Name = "BackToHomeButton",
        };
        homeButton.Click += (_, _) => Content = BuildHomeView();
        Grid.SetColumn(homeButton, 1);
        headingRow.Children.Add(homeButton);

        var createButton = new Button
        {
            Content = "Create Site",
            Name = "CreateSiteButton",
        };
        createButton.Click += (_, _) => Content = BuildCreateSiteView();
        panel.Children.Add(createButton);
        panel.Children.Add(headingRow);

        foreach (var notice in _startup.Notices)
        {
            panel.Children.Add(new TextBlock
            {
                Text = notice,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            });
        }

        AddInactiveCopyActions(panel);

        IReadOnlyList<SiteDetails> sites;
        try
        {
            sites = repository.ListSites();
        }
        catch
        {
            panel.Children.Add(new TextBlock
            {
                Text = "The Sites could not be loaded. Please try reopening the application.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            });
            return new ScrollViewer { Content = panel };
        }

        if (sites.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "No Sites yet.",
            });

            return new ScrollViewer { Content = panel };
        }

        foreach (SiteDetails site in sites)
        {
            var openButton = new Button
            {
                Content = "Open " + site.Name,
                Padding = new Thickness(12),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Tag = site.Id,
            };
            openButton.Click += (_, _) => OpenSite((Guid)openButton.Tag!);

            var sitePanel = new StackPanel { Spacing = 4 };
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

            openButton.Content = sitePanel;
            panel.Children.Add(openButton);
        }

        return new ScrollViewer { Content = panel };
    }

    private void AddInactiveCopyActions(StackPanel panel)
    {
        if (_pendingOldCopy is not null)
        {
            panel.Children.Add(BuildChoicePanel(
                "A previous Data Location copy is preserved.",
                "Keep Old Copy",
                "Permanently Delete Old Copy",
                _startup.KeepOldCopy,
                _startup.DeleteOldCopy,
                () => _pendingOldCopy = null));
        }

        if (_pendingPreviousData is not null)
        {
            panel.Children.Add(BuildChoicePanel(
                "Previous restored data is preserved.",
                "Keep Previous Data",
                "Permanently Delete Previous Data",
                _startup.KeepPreviousData,
                _startup.DeletePreviousData,
                () => _pendingPreviousData = null));
        }
    }

    private Control BuildChoicePanel(
        string message,
        string keepText,
        string deleteText,
        Action? keepAction,
        Action? deleteAction,
        Action clearPending)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12),
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        });
        var status = new TextBlock
        {
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            IsVisible = false,
        };
        panel.Children.Add(status);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };
        var keepButton = new Button { Content = keepText };
        keepButton.Click += (_, _) =>
        {
            if (RunChoice(keepAction))
            {
                clearPending();
                Content = BuildSitesView();
            }
            else
            {
                status.Text = "OVST could not complete that choice. The preserved copy was left unchanged.";
                status.IsVisible = true;
            }
        };
        buttons.Children.Add(keepButton);

        var deleteButton = new Button { Content = deleteText };
        deleteButton.Click += (_, _) =>
        {
            panel.Children.Remove(buttons);
            var confirmation = new StackPanel { Spacing = 8 };
            confirmation.Children.Add(new TextBlock
            {
                Text = "This permanently deletes the preserved copy. Continue only if you intend to remove it.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            });
            var confirm = new Button { Content = "Confirm permanent deletion" };
            confirm.Click += (_, _) =>
            {
                if (RunChoice(deleteAction))
                {
                    clearPending();
                    Content = BuildSitesView();
                }
                else
                {
                    status.Text = "OVST could not complete that deletion. The preserved copy was left unchanged.";
                    status.IsVisible = true;
                }
            };
            confirmation.Children.Add(confirm);
            panel.Children.Add(confirmation);
        };
        buttons.Children.Add(deleteButton);
        panel.Children.Add(buttons);
        border.Child = panel;
        return border;
    }

    private static bool RunChoice(Action? action)
    {
        if (action is null)
            return false;

        try
        {
            action();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private Control BuildCreateSiteView()
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(32),
            Spacing = 12,
        };

        panel.Children.Add(new TextBlock
        {
            Text = "Create Site",
            FontSize = 28,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });

        var nameBox = AddLabeledTextBox(panel, "Site Name", "SiteName");
        var addressBox = AddLabeledTextBox(panel, "Address/Location", "SiteAddress");
        var notesBox = AddLabeledTextBox(panel, "Site Notes (optional)", "SiteNotes", acceptReturn: true);

        var error = new TextBlock
        {
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            IsVisible = false,
        };
        panel.Children.Add(error);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };

        var submit = new Button
        {
            Content = "Save Site",
            Name = "SaveSiteButton",
        };
        submit.Click += (_, _) =>
        {
            var name = nameBox.Text?.Trim() ?? "";
            var address = addressBox.Text?.Trim() ?? "";
            var notes = string.IsNullOrWhiteSpace(notesBox.Text)
                ? null
                : notesBox.Text.Trim();

            if (name.Length == 0)
            {
                ShowValidation(error, "Site Name is required.");
                nameBox.Focus();
                return;
            }
            if (address.Length == 0)
            {
                ShowValidation(error, "Address/Location is required.");
                addressBox.Focus();
                return;
            }

            try
            {
                _repository!.CreateSite(name, address, notes);
                Content = BuildSitesView();
            }
            catch (OVST.Infrastructure.SiteNameInUseException ex)
            {
                ShowValidation(error, ex.Message);
                nameBox.Focus();
            }
            catch (ArgumentException ex)
            {
                ShowValidation(error, ex.Message);
            }
            catch
            {
                ShowValidation(error, "The Site could not be created. No Site was added.");
            }
        };
        buttons.Children.Add(submit);

        var cancel = new Button
        {
            Content = "Cancel",
            Name = "CancelCreateSiteButton",
        };
        cancel.Click += (_, _) => Content = BuildSitesView();
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        var root = new ScrollViewer { Content = panel };
        nameBox.Focus();
        return root;
    }

    private static TextBox AddLabeledTextBox(
        StackPanel panel,
        string label,
        string name,
        bool acceptReturn = false)
    {
        panel.Children.Add(new TextBlock
        {
            Text = label,
        });
        var textBox = new TextBox
        {
            Name = name,
            AcceptsReturn = acceptReturn,
            MinWidth = 360,
        };
        panel.Children.Add(textBox);
        return textBox;
    }

    private static void ShowValidation(TextBlock error, string message)
    {
        error.Text = message;
        error.IsVisible = true;
    }

    private void OpenSite(Guid siteId)
    {
        try
        {
            var site = _repository!.GetSite(siteId);
            Content = BuildSiteDetailView(site);
        }
        catch
        {
            Content = BuildSitesView();
        }
    }

    private Control BuildSiteDetailView(SiteDetails site)
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(32),
            Spacing = 12,
        };

        panel.Children.Add(new TextBlock
        {
            Text = "Site",
            FontSize = 28,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });

        panel.Children.Add(new TextBlock
        {
            Text = "Site Name",
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });
        panel.Children.Add(new TextBlock { Text = site.Name });

        panel.Children.Add(new TextBlock
        {
            Text = "Address/Location",
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });
        panel.Children.Add(new TextBlock
        {
            Text = site.Address,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        });

        panel.Children.Add(new TextBlock
        {
            Text = "Site Notes",
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });
        panel.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(site.Notes)
                ? "No notes provided."
                : site.Notes,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        });

        var createInspection = new Button
        {
            Content = "Create Inspection",
            Name = "CreateInspectionButton",
        };
        createInspection.Click += (_, _) => Content = BuildCreateInspectionView(site);
        panel.Children.Add(createInspection);

        panel.Children.Add(new TextBlock
        {
            Text = "Inspection History",
            FontSize = 20,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });

        try
        {
            var inspections = _inspections!.ListInspectionsForSite(site.Id);
            if (inspections.Count == 0)
            {
                panel.Children.Add(new TextBlock { Text = "No Inspections yet." });
            }
            else
            {
                foreach (var inspection in inspections)
                {
                    var openButton = new Button
                    {
                        Content = BuildInspectionHistoryItem(inspection),
                        Name = "OpenInspectionButton",
                        Padding = new Thickness(12),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                        Tag = inspection.Id,
                    };
                    openButton.Click += (_, _) => OpenInspection((Guid)openButton.Tag!);
                    panel.Children.Add(openButton);
                }
            }
        }
        catch
        {
            panel.Children.Add(new TextBlock
            {
                Text = "The Inspection history could not be loaded.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            });
        }

        var back = new Button
        {
            Content = "Back to Sites",
            Name = "BackToSitesButton",
        };
        back.Click += (_, _) => Content = BuildSitesView();
        panel.Children.Add(back);

        return new ScrollViewer { Content = panel };
    }

    private Control BuildHomeView()
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(32),
            Spacing = 16,
        };

        panel.Children.Add(new TextBlock
        {
            Text = "OVST Home",
            FontSize = 28,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });

        var sitesButton = new Button
        {
            Content = "Sites",
            Name = "SitesNavigationButton",
            MinWidth = 180,
        };
        sitesButton.Click += (_, _) => Content = BuildSitesView();
        panel.Children.Add(sitesButton);

        return new ScrollViewer { Content = panel };
    }

    private static Control BuildInspectionHistoryItem(InspectionDetails inspection)
    {
        var item = new StackPanel { Spacing = 4 };
        item.Children.Add(new TextBlock
        {
            Text = inspection.Date.ToString("MMMM d, yyyy"),
            FontSize = 16,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });
        item.Children.Add(new TextBlock
        {
            Text = InspectionStatusText(inspection.Status),
        });
        return item;
    }

    private Control BuildCreateInspectionView(SiteDetails site)
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(32),
            Spacing = 12,
        };

        panel.Children.Add(new TextBlock
        {
            Text = "Create Inspection",
            FontSize = 28,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });

        panel.Children.Add(new TextBlock
        {
            Text = site.Name,
            FontSize = 18,
        });

        panel.Children.Add(new TextBlock { Text = "Inspection Date" });
        var dateBox = new TextBox
        {
            Name = "InspectionDate",
            Text = DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd"),
            MinWidth = 360,
        };
        panel.Children.Add(dateBox);

        var error = new TextBlock
        {
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            IsVisible = false,
        };
        panel.Children.Add(error);

        InspectionDetails? existing = null;
        var openExisting = new Button
        {
            Content = "Open Existing Inspection",
            Name = "OpenExistingInspectionButton",
            IsVisible = false,
        };
        openExisting.Click += (_, _) =>
        {
            if (existing is not null)
                OpenInspection(existing.Id);
        };
        panel.Children.Add(openExisting);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };

        var create = new Button
        {
            Content = "Create Inspection",
            Name = "SaveInspectionButton",
        };
        create.Click += (_, _) =>
        {
            existing = null;
            openExisting.IsVisible = false;

            if (!DateOnly.TryParseExact(
                dateBox.Text?.Trim(),
                "yyyy-MM-dd",
                null,
                System.Globalization.DateTimeStyles.None,
                out var date))
            {
                ShowValidation(error, "Enter a valid Inspection Date in YYYY-MM-DD format.");
                dateBox.Focus();
                return;
            }

            try
            {
                var inspectionId = _inspections!.CreateInspection(site.Id, date);
                OpenInspection(inspectionId);
            }
            catch (OVST.Infrastructure.DuplicateInspectionException)
            {
                existing = _inspections!.FindInspection(site.Id, date);
                ShowValidation(
                    error,
                    "An Inspection already exists for " + site.Name + " on " +
                    date.ToString("MMMM d, yyyy") + ".");
                openExisting.IsVisible = existing is not null;
                dateBox.Focus();
            }
            catch (ArgumentException ex)
            {
                ShowValidation(error, ex.Message);
                dateBox.Focus();
            }
            catch
            {
                ShowValidation(error, "The Inspection could not be created. No Inspection was added.");
                dateBox.Focus();
            }
        };
        buttons.Children.Add(create);

        var cancel = new Button
        {
            Content = "Cancel",
            Name = "CancelCreateInspectionButton",
        };
        cancel.Click += (_, _) => Content = BuildSiteDetailView(site);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        var root = new ScrollViewer { Content = panel };
        dateBox.Focus();
        return root;
    }

    private void OpenInspection(Guid inspectionId)
    {
        try
        {
            var inspection = _inspections!.GetInspection(inspectionId);
            var site = _repository!.GetSite(inspection.SiteId);
            Content = BuildInspectionView(site, inspection);
        }
        catch
        {
            if (_repository is not null)
            {
                try
                {
                    var firstSite = _repository.ListSites().FirstOrDefault();
                    if (firstSite is not null)
                    {
                        Content = BuildSiteDetailView(firstSite);
                        return;
                    }
                }
                catch
                {
                }
            }
            Content = BuildHomeView();
        }
    }

    private Control BuildInspectionView(SiteDetails site, InspectionDetails inspection)
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(32),
            Spacing = 12,
        };

        panel.Children.Add(new TextBlock
        {
            Text = "Inspection",
            FontSize = 28,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });

        panel.Children.Add(new TextBlock
        {
            Text = "Site Name",
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });
        panel.Children.Add(new TextBlock { Text = site.Name });

        panel.Children.Add(new TextBlock
        {
            Text = "Inspection Date",
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });
        panel.Children.Add(new TextBlock
        {
            Text = inspection.Date.ToString("MMMM d, yyyy"),
        });

        panel.Children.Add(new TextBlock
        {
            Text = "Status",
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
        });
        panel.Children.Add(new TextBlock
        {
            Text = InspectionStatusText(inspection.Status),
        });

        var back = new Button
        {
            Content = "Back to Site",
            Name = "BackToSiteButton",
        };
        back.Click += (_, _) => Content = BuildSiteDetailView(site);
        panel.Children.Add(back);

        return new ScrollViewer { Content = panel };
    }

    private static string InspectionStatusText(OVST.Domain.InspectionStatus status) =>
        status switch
        {
            OVST.Domain.InspectionStatus.InProgress => "In Progress",
            OVST.Domain.InspectionStatus.Completed => "Completed",
            OVST.Domain.InspectionStatus.Closed => "Closed",
            _ => status.ToString(),
        };
}