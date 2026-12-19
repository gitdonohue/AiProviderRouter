using System.Diagnostics;
using System.Text;
using AiProviderRouter.App.Services;
using AiProviderRouter.Core.Integration;
using AiProviderRouter.Core.Models;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AiProviderRouter.App.Views;

public sealed partial class SetupPage : Page
{
    private bool _loaded;
    private bool _busy;

    public SetupPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) =>
        {
            if (_loaded)
            {
                RefreshPage();
            }
        };
    }

    private static AppServices Services => App.Current.Services;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        Services.Router.StatusChanged += OnServiceChanged;
        Services.Settings.Changed += OnServiceChanged;
        RefreshPage();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        Services.Router.StatusChanged -= OnServiceChanged;
        Services.Settings.Changed -= OnServiceChanged;
    }

    private void OnServiceChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_loaded)
            {
                RefreshPage();
            }
        });
    }

    private void RefreshPage()
    {
        var status = Services.Router.Status;
        var settings = Services.Settings.Current;
        var effectivePort = status.IsRunning ? status.Port : settings.Port;
        var endpoint = $"http://127.0.0.1:{effectivePort}/v1";

        EndpointText.Text = endpoint;
        ManualEndpointText.Text = endpoint;

        if (status.IsRunning)
        {
            RouterStatusText.Text = "Router running";
            RouterStatusPill.Background = ThemeHelper.GetBrush("SuccessSoftBrush");
            RouterStatusDot.Background = ThemeHelper.GetBrush("SuccessBrush");
            RouterStatusText.Foreground = ThemeHelper.GetBrush("SuccessBrush");
        }
        else if (status.Error is not null)
        {
            RouterStatusText.Text = "Router unavailable";
            RouterStatusPill.Background = ThemeHelper.GetBrush("DangerSoftBrush");
            RouterStatusDot.Background = ThemeHelper.GetBrush("DangerBrush");
            RouterStatusText.Foreground = ThemeHelper.GetBrush("DangerBrush");
        }
        else
        {
            RouterStatusText.Text = "Router stopped";
            RouterStatusPill.Background = ThemeHelper.GetBrush("WarningSoftBrush");
            RouterStatusDot.Background = ThemeHelper.GetBrush("WarningBrush");
            RouterStatusText.Foreground = ThemeHelper.GetBrush("WarningBrush");
        }

        var example = new StringBuilder();
        example.AppendLine($"POST {endpoint}/chat/completions");
        example.AppendLine("Authorization: Bearer oc_sk_...");
        if (settings.InjectSessionHeader)
        {
            example.AppendLine("x-opencode-session: ses_4f1c9d2e8b7a...   <- injected by the router");
        }
        else
        {
            example.AppendLine("x-opencode-session: (session injection is off in Settings)");
        }

        if (settings.OverrideUserAgent)
        {
            example.AppendLine($"User-Agent: {settings.UserAgent}   <- configured in Settings");
        }
        else
        {
            example.AppendLine($"User-Agent: {settings.UserAgent} (override is off; client value is forwarded)");
        }

        example.Append("Content-Type: application/json");
        InjectionExampleText.Text = example.ToString();

        CurlExampleText.Text =
            "$body = '{\"model\":\"deepseek-v4.1-flash\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"Say hello\"}]}'\n" +
            $"curl.exe -N {endpoint}/chat/completions `\n" +
            "  -H \"Authorization: Bearer $env:OPENCODE_API_KEY\" `\n" +
            "  -H \"Content-Type: application/json\" `\n" +
            "  -d $body";

        var targetPort = effectivePort;
        var vs = Services.VsIntegration.Inspect(targetPort);
        var vsRunning = IsVisualStudioRunning();
        VsRunningInfoBar.IsOpen = vsRunning && vs.ConfigExists && vs.HasOpenCodeGoEntries;

        PopulateEntries(vs, targetPort);
        UpdateVsInfoBar(vs, targetPort);

        ApplyVsButton.IsEnabled = !_busy && vs.ConfigExists && vs.HasOpenCodeGoEntries && !vs.IsFullyRouted;
        ApplyVsButtonText.Text = vs.IsFullyRouted
            ? "VS 2026 is connected"
            : vs.IsPartiallyRouted && vs.RoutedModelCount > 0
                ? "Update VS 2026 URLs"
                : "Point VS 2026 at this router";
        RestoreVsButton.IsEnabled = !_busy && vs.ConfigExists && (vs.RoutedModelCount > 0 || vs.HasBackup);

        if (vs.HasBackup && !string.IsNullOrEmpty(vs.BackupPath))
        {
            VsBackupText.Text = $"Backup: {vs.BackupPath}";
            ToolTipService.SetToolTip(VsBackupText, vs.BackupPath);
        }
        else
        {
            VsBackupText.Text = "A timestamped backup is created in the app data folder before any change.";
            ToolTipService.SetToolTip(VsBackupText, null);
        }
    }

    private void UpdateVsInfoBar(VsIntegrationStatus status, int routerPort)
    {
        if (status.ParseError is not null)
        {
            SetInfoBar(VsInfoBar, InfoBarSeverity.Error, "Visual Studio configuration could not be read", status.ParseError);
            return;
        }

        if (status.HasOpenCodeGoEntries && status.IsFullyRouted)
        {
            SetInfoBar(
                VsInfoBar,
                InfoBarSeverity.Success,
                "Visual Studio is routed through AiProvider Router",
                $"{status.ModelCount} OpenCode Go model URL(s) point to {VsConfigIntegrationService.LocalBaseUrl(routerPort)}. Restart Visual Studio if it was open when you applied this.");
            return;
        }

        if (status.HasOpenCodeGoEntries && status.IsPartiallyRouted)
        {
            var otherPorts = status.LocalPorts.Where(p => p != routerPort).ToList();
            var message = otherPorts.Count > 0
                ? $"The configuration currently points to 127.0.0.1:{otherPorts[0]}, but the router is listening for port {routerPort}. Apply again to update the URLs."
                : $"{status.RoutedModelCount} of {status.ModelCount} model URLs point to the local router. Apply again to finish.";
            SetInfoBar(VsInfoBar, InfoBarSeverity.Warning, "Visual Studio is only partially routed", message);
            return;
        }

        VsInfoBar.IsOpen = false;
    }

    private static void SetInfoBar(InfoBar bar, InfoBarSeverity severity, string title, string message)
    {
        bar.Severity = severity;
        bar.Title = title;
        bar.Message = message;
        bar.IsOpen = true;
    }

    private void PopulateEntries(VsIntegrationStatus status, int routerPort)
    {
        VsEntriesPanel.Children.Clear();

        if (!status.ConfigExists)
        {
            AddEmptyState(
                "No Visual Studio 2026 BYOM configuration found",
                $"Looked for:\n{status.ConfigPath}\nAdd a Custom Endpoint provider once in Visual Studio (steps on the left), then return here to route it through the router.");
            return;
        }

        if (status.ParseError is not null)
        {
            AddEmptyState(
                "Couldn't read the Visual Studio configuration",
                $"{status.ConfigPath}\n{status.ParseError}");
            return;
        }

        if (!status.HasOpenCodeGoEntries)
        {
            AddEmptyState(
                "No OpenCode Go provider in the Visual Studio configuration",
                $"Found {status.ConfigPath}, but no Custom Endpoint entry for OpenCode Go. Add one in Visual Studio, or point a new entry straight at the router using the manual steps on the left.");
            return;
        }

        foreach (var entry in status.Entries)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 12, 14, 12),
                Background = ThemeHelper.GetBrush("CardBackgroundSubtleBrush"),
                BorderBrush = ThemeHelper.GetBrush("DividerBrush"),
                BorderThickness = new Thickness(1),
            };

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 3 };

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titleRow.Children.Add(new TextBlock
            {
                Text = entry.Label,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            titleRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(8, 2, 8, 2),
                Background = ThemeHelper.GetBrush("NeutralSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = $"{entry.ModelCount} {(entry.ModelCount == 1 ? "model" : "models")}",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                },
            });
            left.Children.Add(titleRow);

            var urlText = new TextBlock
            {
                Text = string.IsNullOrEmpty(entry.EntryCustomUrl) ? "(entry CustomURL not set)" : entry.EntryCustomUrl,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true,
            };
            ToolTipService.SetToolTip(urlText, entry.EntryCustomUrl);
            left.Children.Add(urlText);

            string detail;
            if (entry.LocalPort is { } localPort && localPort != routerPort)
            {
                detail = $"Configuration points to 127.0.0.1:{localPort}; the router is on port {routerPort}. {entry.RoutedModelCount} of {entry.ModelCount} model URLs are local.";
            }
            else if (entry.RoutedModelCount == 0)
            {
                detail = "All model URLs call OpenCode Go directly. Apply to route them through 127.0.0.1.";
            }
            else
            {
                detail = $"{entry.RoutedModelCount} of {entry.ModelCount} model URLs use the local router.";
            }

            left.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 12.5,
                Foreground = ThemeHelper.GetBrush("TertiaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });

            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            var stateText = entry.IsFullyRoutedToRouterPort
                ? "Pointing to router"
                : entry.RoutedModelCount > 0
                    ? "Partially routed"
                    : "Direct to OpenCode Go";
            var stateForeground = entry.IsFullyRoutedToRouterPort ? "SuccessBrush" : "WarningBrush";
            var stateBackground = entry.IsFullyRoutedToRouterPort ? "SuccessSoftBrush" : "WarningSoftBrush";
            var pill = new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(10, 4, 10, 4),
                Background = ThemeHelper.GetBrush(stateBackground),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = stateText,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ThemeHelper.GetBrush(stateForeground),
                },
            };
            Grid.SetColumn(pill, 1);
            grid.Children.Add(pill);

            card.Child = grid;
            VsEntriesPanel.Children.Add(card);
        }
    }

    private void AddEmptyState(string title, string detail)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        panel.Children.Add(new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(10),
            Background = ThemeHelper.GetBrush("NeutralSoftBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new FontIcon { Glyph = "\uE946", FontSize = 15, Foreground = ThemeHelper.GetBrush("SecondaryTextBrush") },
        });
        var text = new StackPanel { Spacing = 3 };
        text.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
        });
        text.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 12.5,
            Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });
        panel.Children.Add(text);
        VsEntriesPanel.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12),
            Background = ThemeHelper.GetBrush("CardBackgroundSubtleBrush"),
            BorderBrush = ThemeHelper.GetBrush("DividerBrush"),
            BorderThickness = new Thickness(1),
            Child = panel,
        });
    }

    private static bool IsVisualStudioRunning()
    {
        try
        {
            return Process.GetProcessesByName("devenv").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private void CopyEndpoint_Click(object sender, RoutedEventArgs e)
    {
        if (ClipboardHelper.TrySetText(Services.CurrentEndpointUrl))
        {
            App.Current.MainWindow?.ShowToast("Local endpoint copied to clipboard");
        }
    }

    private void CopyCurl_Click(object sender, RoutedEventArgs e)
    {
        if (ClipboardHelper.TrySetText(CurlExampleText.Text))
        {
            App.Current.MainWindow?.ShowToast("PowerShell smoke-test command copied");
        }
    }

    private void RefreshVs_Click(object sender, RoutedEventArgs e)
    {
        RefreshPage();
        App.Current.MainWindow?.ShowToast("Visual Studio configuration refreshed");
    }

    private async void ApplyVs_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        var targetPort = Services.Router.Status.IsRunning ? Services.Router.Status.Port : Services.Settings.Current.Port;
        var localBase = VsConfigIntegrationService.LocalBaseUrl(targetPort);
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Point Visual Studio at the router?",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = $"AiProvider Router will back up Visual Studio's BYOM configuration and change the OpenCode Go CustomURL values to:\n\n{localBase}\n\nOther providers in the file stay untouched. Restart Visual Studio after applying so it reads the new file.",
            },
            PrimaryButtonText = "Apply changes",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        _busy = true;
        RefreshPage();
        try
        {
            var result = await Task.Run(() => Services.VsIntegration.Apply(targetPort));
            if (!result.Success)
            {
                await ShowErrorAsync("Could not update Visual Studio", result.Message);
            }
            else
            {
                App.Current.MainWindow?.ShowToast(result.AlreadyPointing
                    ? "Visual Studio already points at the router"
                    : $"Updated {result.UrlsUpdated} Visual Studio URL(s)");
            }
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not update Visual Studio", ex.Message);
        }
        finally
        {
            _busy = false;
            RefreshPage();
        }
    }

    private async void RestoreVs_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Restore original OpenCode Go URLs?",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = "This puts the original OpenCode Go endpoint URLs back into Visual Studio's BYOM configuration. Unrelated providers are not changed. Restart Visual Studio afterwards.",
            },
            PrimaryButtonText = "Restore URLs",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        _busy = true;
        RefreshPage();
        try
        {
            var result = await Task.Run(() => Services.VsIntegration.Restore());
            if (!result.Success)
            {
                await ShowErrorAsync("Could not restore Visual Studio", result.Message);
            }
            else
            {
                App.Current.MainWindow?.ShowToast("Original OpenCode Go URLs restored");
            }
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not restore Visual Studio", ex.Message);
        }
        finally
        {
            _busy = false;
            RefreshPage();
        }
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        await dialog.ShowAsync();
    }
}
