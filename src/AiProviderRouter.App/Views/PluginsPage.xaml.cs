using System.Text;
using AiProviderRouter.App.Services;
using AiProviderRouter.Core.Models;
using AiProviderRouter.Core.Plugins;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AiProviderRouter.App.Views;

public sealed partial class PluginsPage : Page
{
    private bool _loaded;
    private bool _rendering;

    public PluginsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _loaded = true;
            Render();
        };
        Unloaded += (_, _) => _loaded = false;
        ActualThemeChanged += (_, _) => Render();
    }

    private static AppServices Services => App.Current.Services;

    private void Render()
    {
        if (!_loaded || XamlRoot is null)
        {
            return;
        }

        _rendering = true;
        try
        {
            var startupError = Services.Plugins.BundledStartupError;
            var missingBundled = !Services.Plugins.BundledPluginInstalled;
            BundledWarning.IsOpen = missingBundled;
            if (missingBundled && !string.IsNullOrEmpty(startupError))
            {
                BundledWarning.Message = startupError;
            }
            else if (missingBundled)
            {
                BundledWarning.Message = "OpenCode Go clients will not receive x-opencode-session until the bundled plugin is installed and enabled for that provider.";
            }

            var headerStartupError = Services.Plugins.HeaderInjectionStartupError;
            var missingHeader = !Services.Plugins.HeaderInjectionPluginInstalled;
            HeaderInjectionWarning.IsOpen = missingHeader;
            HeaderInjectionWarning.Message = missingHeader && !string.IsNullOrEmpty(headerStartupError)
                ? headerStartupError
                : "Outgoing provider calls will not receive the configured User-Agent override or stream usage option until this plugin is installed and enabled.";

            var providerStartupError = Services.Plugins.ProviderPluginStartupError;
            var missingProvider = !Services.Plugins.ProviderPluginInstalled;
            ProviderPluginWarning.IsOpen = missingProvider;
            ProviderPluginWarning.Message = missingProvider && !string.IsNullOrEmpty(providerStartupError)
                ? providerStartupError
                : "The Add Provider dialog will not offer Anthropic until this plugin is installed and enabled.";

            ErrorInfoBar.IsOpen =
                (!string.IsNullOrEmpty(startupError) && !missingBundled) ||
                (!string.IsNullOrEmpty(headerStartupError) && !missingHeader) ||
                (!string.IsNullOrEmpty(providerStartupError) && !missingProvider);
            ErrorInfoBar.Message = string.Join(
                Environment.NewLine,
                new[] { startupError, headerStartupError, providerStartupError }.Where(message => !string.IsNullOrEmpty(message)));

            PluginList.Children.Clear();
            var statuses = Services.Plugins.GetStatuses();
            if (statuses.Count == 0)
            {
                PluginList.Children.Add(BuildEmptyCard());
                return;
            }

            for (var i = 0; i < statuses.Count; i++)
            {
                PluginList.Children.Add(BuildPluginCard(statuses[i], i, statuses.Count));
            }
        }
        finally
        {
            _rendering = false;
        }
    }

    private static Border BuildEmptyCard()
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock
        {
            Text = "No plugins installed",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Install a .zip/.aiprplugin package or a .wasm component with a sidecar plugin.json. Bundled transform and provider-catalog plugins can be restored with the buttons above.",
            FontSize = 13,
            Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        return new Border
        {
            Style = (Style)Application.Current.Resources["CardStyle"],
            Padding = new Thickness(18),
            Background = ThemeHelper.GetBrush("CardBackgroundSubtleBrush"),
            Child = panel,
        };
    }

    private Border BuildPluginCard(PluginStatus status, int index, int count)
    {
        var config = status.Config;
        var manifest = status.Manifest;
        var isProviderKind = manifest?.Kind == PluginKinds.Provider;
        var card = new Border
        {
            Style = (Style)Application.Current.Resources["CardStyle"],
            Padding = new Thickness(18),
            CornerRadius = new CornerRadius(14),
            Background = ThemeHelper.GetBrush(config.Enabled && status.RuntimeReady ? "CardBackgroundBrush" : "CardBackgroundSubtleBrush"),
            BorderBrush = ThemeHelper.GetBrush(status.LoadError is not null ? "DangerBorderBrush" : config.Enabled ? "AccentBorderBrush" : "CardBorderBrush"),
            BorderThickness = new Thickness(status.LoadError is not null || config.Enabled ? 1.5 : 1),
        };

        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBorder = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Top,
            Background = ThemeHelper.GetBrush(status.RuntimeReady ? "AccentSoftBrush" : "NeutralSoftBrush"),
            Child = new FontIcon
            {
                Glyph = "\uE90F",
                FontSize = 19,
                Foreground = ThemeHelper.GetBrush(status.RuntimeReady ? "AccentBrush" : "SecondaryTextBrush"),
            },
        };
        Grid.SetColumn(iconBorder, 0);
        grid.Children.Add(iconBorder);

        var info = new StackPanel { Spacing = 5 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = status.Name,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleRow.Children.Add(MakePill("v" + config.Version, "SecondaryTextBrush", "NeutralSoftBrush"));
        if (status.IsBundled)
        {
            titleRow.Children.Add(MakePill("BUNDLED", "AccentBrush", "AccentSoftBrush"));
        }

        if (isProviderKind)
        {
            titleRow.Children.Add(MakePill("PROVIDER", "VioletBrush", "VioletSoftBrush"));
        }

        if (status.LoadError is not null)
        {
            titleRow.Children.Add(MakePill("LOAD FAILED", "DangerBrush", "DangerSoftBrush"));
        }
        else if (!config.Enabled)
        {
            titleRow.Children.Add(MakePill("DISABLED", "SecondaryTextBrush", "NeutralSoftBrush"));
        }
        else if (status.RuntimeReady)
        {
            titleRow.Children.Add(MakePill("READY", "SuccessBrush", "SuccessSoftBrush"));
        }
        else
        {
            titleRow.Children.Add(MakePill("LOADING", "WarningBrush", "WarningSoftBrush"));
        }

        info.Children.Add(titleRow);

        var idText = new TextBlock
        {
            Text = config.Id,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Foreground = ThemeHelper.GetBrush("TertiaryTextBrush"),
            IsTextSelectionEnabled = true,
        };
        info.Children.Add(idText);

        if (!string.IsNullOrWhiteSpace(manifest?.Description ?? config.Id))
        {
            info.Children.Add(new TextBlock
            {
                Text = manifest?.Description ?? string.Empty,
                FontSize = 13,
                Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (manifest is { Settings.Count: > 0 })
        {
            info.Children.Add(new TextBlock
            {
                Text = "Settings: " + SettingSummary(config, manifest),
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (isProviderKind)
        {
            info.Children.Add(new TextBlock
            {
                Text = "Contributes provider presets to the Add Provider dialog.",
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            var hooks = manifest?.Hooks ?? new List<string>();
            info.Children.Add(new TextBlock
            {
                Text = "Hooks: " + (hooks.Count == 0 ? "—" : string.Join(", ", hooks)),
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });

            info.Children.Add(new TextBlock
            {
                Text = "Providers: " + ProviderFilterLabel(config),
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var permissions = manifest?.Permissions ?? config.ApprovedPermissions;
        var sensitive = permissions.Contains(PluginPermissions.SensitiveHeaders, StringComparer.Ordinal);
        info.Children.Add(new TextBlock
        {
            Text = "Permissions: " + (permissions.Count == 0 ? "none" : string.Join(", ", permissions)),
            FontSize = 12,
            Foreground = ThemeHelper.GetBrush(sensitive ? "WarningBrush" : "SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });

        if (!string.IsNullOrEmpty(config.PreviousVersion))
        {
            info.Children.Add(new TextBlock
            {
                Text = $"Retained previous version: {config.PreviousVersion}",
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush("TertiaryTextBrush"),
            });
        }

        if (status.LoadError is not null)
        {
            info.Children.Add(new TextBlock
            {
                Text = "Load error: " + status.LoadError,
                FontSize = 12.5,
                Foreground = ThemeHelper.GetBrush("DangerBrush"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            });
        }

        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var actions = new StackPanel
        {
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var toggle = new ToggleSwitch
        {
            IsOn = config.Enabled,
            OnContent = "Enabled",
            OffContent = "Disabled",
            Tag = config.Id,
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        AutomationProperties.SetName(toggle, $"Enable {status.Name}");
        toggle.Toggled += PluginToggle_Toggled;
        actions.Children.Add(toggle);

        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        if (manifest is { Settings.Count: > 0 })
        {
            var settingsButton = MakeSmallButton("\uE713", "Settings", "Configure plugin settings", config.Id);
            settingsButton.Click += SettingsButton_Click;
            buttonRow.Children.Add(settingsButton);
        }

        if (!isProviderKind)
        {
            var providersButton = MakeSmallButton("\uE716", "Providers", "Configure providers", config.Id);
            providersButton.Click += ProvidersButton_Click;
            buttonRow.Children.Add(providersButton);
        }

        if (index > 0)
        {
            var up = MakeSmallButton("\uE74A", string.Empty, "Move earlier", config.Id);
            up.Click += MoveUp_Click;
            buttonRow.Children.Add(up);
        }

        if (index < count - 1)
        {
            var down = MakeSmallButton("\uE74B", string.Empty, "Move later", config.Id);
            down.Click += MoveDown_Click;
            buttonRow.Children.Add(down);
        }

        if (status.HasPreviousVersion)
        {
            var rollback = MakeSmallButton("\uE7A7", "Rollback", $"Switch back to {config.PreviousVersion}", config.Id);
            rollback.Click += RollbackButton_Click;
            buttonRow.Children.Add(rollback);
        }

        var uninstall = MakeSmallButton("\uE74D", string.Empty, "Uninstall plugin", config.Id);
        uninstall.Click += UninstallButton_Click;
        buttonRow.Children.Add(uninstall);

        actions.Children.Add(buttonRow);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        card.Child = grid;
        return card;
    }

    private static string SettingSummary(InstalledPlugin config, PluginManifest manifest)
    {
        var effective = manifest.Settings.ToDictionary(
            definition => definition.Key,
            definition => config.Settings.TryGetValue(definition.Key, out var configured) ? configured : definition.DefaultValue,
            StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        foreach (var definition in manifest.Settings)
        {
            var value = effective[definition.Key];
            if (!PluginSettings.IsVisible(definition, effective))
            {
                continue;
            }

            var display = definition.Type == "bool"
                ? (bool.TryParse(value, out var flag) && flag ? "On" : "Off")
                : (value.Length > 48 ? value[..48] + "…" : value);
            parts.Add($"{definition.Label}: {display}");
        }

        return parts.Count == 0 ? "none" : string.Join(" · ", parts);
    }

    private static string ProviderFilterLabel(InstalledPlugin config)
    {
        if (config.AllProviders)
        {
            return "All providers";
        }

        return config.ProviderIds.Count == 0 ? "No providers (inactive)" : string.Join(", ", config.ProviderIds);
    }

    private static Border MakePill(string text, string foregroundKey, string backgroundKey) => new()
    {
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(8, 2, 8, 2),
        Background = ThemeHelper.GetBrush(backgroundKey),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            CharacterSpacing = 30,
            Foreground = ThemeHelper.GetBrush(foregroundKey),
        },
    };

    private static Button MakeSmallButton(string glyph, string label, string tooltip, string tag)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        panel.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        if (label.Length > 0)
        {
            panel.Children.Add(new TextBlock { Text = label, FontSize = 12.5 });
        }

        var button = new Button
        {
            Content = panel,
            Tag = tag,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 7, 9, 7),
        };
        ToolTipService.SetToolTip(button, tooltip);
        AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private void PluginToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_rendering || !_loaded || sender is not ToggleSwitch { Tag: string id } toggle)
        {
            return;
        }

        var current = Services.Plugins.GetStatuses().FirstOrDefault(s => s.Config.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (current is not null && current.Config.Enabled == toggle.IsOn)
        {
            return;
        }

        try
        {
            Services.Plugins.SetEnabled(id, toggle.IsOn);
        }
        catch (Exception ex)
        {
            _ = ShowErrorAsync("Could not change plugin state", ex.Message);
        }

        Render();
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            Services.Plugins.Move(id, -1);
            Render();
        }
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            Services.Plugins.Move(id, 1);
            Render();
        }
    }

    private async void ProvidersButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
        {
            return;
        }

        var status = Services.Plugins.GetStatuses().FirstOrDefault(s => s.Config.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (status is null)
        {
            return;
        }

        var config = status.Config;
        var providerIds = Services.Settings.Current.Providers.Select(p => p.Id)
            .Concat(config.ProviderIds)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var panel = new StackPanel { Spacing = 10, Width = 420 };
        panel.Children.Add(new TextBlock
        {
            Text = "Choose which provider routes execute this plugin. Order controls composition with other plugins.",
            FontSize = 12.5,
            Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        var allToggle = new ToggleSwitch
        {
            IsOn = config.AllProviders,
            OnContent = "All configured providers",
            OffContent = "Only selected providers",
            Header = "Provider filter",
        };
        panel.Children.Add(allToggle);

        var checkboxes = new List<(string Id, CheckBox Box)>();
        if (providerIds.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "No providers are configured yet. Add one on the Providers page first.",
                FontSize = 12.5,
                Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        foreach (var providerId in providerIds)
        {
            var providerName = Services.Settings.Current.FindProvider(providerId)?.Name;
            var box = new CheckBox
            {
                Content = providerName is null ? providerId : $"{providerName} ({providerId})",
                IsChecked = config.ProviderIds.Contains(providerId, StringComparer.OrdinalIgnoreCase),
                IsEnabled = !allToggle.IsOn,
            };
            checkboxes.Add((providerId, box));
            panel.Children.Add(box);
        }

        allToggle.Toggled += (_, _) =>
        {
            foreach (var (_, box) in checkboxes)
            {
                box.IsEnabled = !allToggle.IsOn;
            }
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Providers for {status.Name}",
            Content = new ScrollViewer { Content = panel, MaxHeight = 430 },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            Services.Plugins.SetProviders(
                id,
                allToggle.IsOn,
                checkboxes.Where(c => c.Box.IsChecked == true).Select(c => c.Id));
            Render();
            App.Current.MainWindow?.ShowToast("Plugin provider filter saved");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not save provider filter", ex.Message);
        }
    }

    private async void InstallPackage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads,
                ViewMode = PickerViewMode.List,
            };
            picker.FileTypeFilter.Add(".zip");
            picker.FileTypeFilter.Add(".aiprplugin");
            picker.FileTypeFilter.Add(".wasm");
            var window = App.Current.MainWindow;
            if (window is null)
            {
                return;
            }

            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            var package = await Task.Run(() => PluginPackageReader.ReadFile(file.Path));
            var preview = Services.Plugins.Inspect(package);
            var confirmed = await ConfirmInstallAsync(preview);
            if (!confirmed)
            {
                return;
            }

            var approveAdded = preview.AddedPermissions.Count > 0;
            await Task.Run(() => Services.Plugins.Install(package, approveAdded));
            Render();
            App.Current.MainWindow?.ShowToast($"{preview.Manifest.Name} {preview.Manifest.Version} installed");
        }
        catch (Exception ex) when (ex is PluginPackageException or PluginInstallException or IOException or UnauthorizedAccessException)
        {
            await ShowErrorAsync("Could not install plugin", ex.Message);
        }
        catch (Exception ex)
        {
            AppLog.Write("Installing a plugin failed.", ex);
            await ShowErrorAsync("Could not install plugin", ex.Message);
        }
    }

    private async Task<bool> ConfirmInstallAsync(PluginInstallPreview preview)
    {
        var manifest = preview.Manifest;
        var text = new StringBuilder();
        text.AppendLine(preview.IsUpdate
            ? $"Update {preview.Existing!.Id} from {preview.Existing.Version} to {manifest.Version}?"
            : $"Install {manifest.Name} {manifest.Version}?");
        text.AppendLine();
        text.AppendLine($"Id: {manifest.Id}");
        text.AppendLine($"Publisher: {(string.IsNullOrEmpty(manifest.Publisher) ? "—" : manifest.Publisher)}");
        text.AppendLine($"Hooks: {string.Join(", ", manifest.Hooks)}");
        text.AppendLine($"Default providers: {(manifest.DefaultProviderIds is null ? "all providers" : manifest.DefaultProviderIds.Count == 0 ? "none" : string.Join(", ", manifest.DefaultProviderIds))}");
        text.AppendLine();
        text.AppendLine("Requested permissions:");
        if (manifest.Permissions.Count == 0)
        {
            text.AppendLine("• none");
        }

        foreach (var permission in manifest.Permissions)
        {
            var added = preview.AddedPermissions.Contains(permission, StringComparer.Ordinal);
            text.AppendLine($"• {PluginPermissions.Label(permission)}{(added ? " [NEW]" : string.Empty)}");
        }

        if (preview.AddedPermissions.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("This update requests permissions that were not previously approved.");
        }

        if (manifest.Permissions.Contains(PluginPermissions.SensitiveHeaders, StringComparer.Ordinal))
        {
            text.AppendLine();
            text.AppendLine("Warning: this plugin can read and modify credentials and cookies. Router-stored API keys are still applied after plugins and are never exposed.");
        }

        text.AppendLine();
        text.AppendLine("WebAssembly runs with fuel, time, memory, header and body limits, but a plugin can still log the data its permissions expose.");

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = preview.IsUpdate ? $"Update {manifest.Name}?" : $"Install {manifest.Name}?",
            Content = new ScrollViewer
            {
                Content = new TextBlock { Text = text.ToString(), TextWrapping = TextWrapping.Wrap, FontSize = 12.5 },
                MaxHeight = 480,
            },
            PrimaryButtonText = preview.IsUpdate ? "Update plugin" : "Install plugin",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void InstallBundled_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.Run(Services.Plugins.InstallBundledPlugin);
            Render();
            App.Current.MainWindow?.ShowToast("Bundled OpenCode Go Visual Studio Adaptor plugin installed");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not install bundled plugin", ex.Message);
        }
    }

    private async void InstallBundledHeader_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.Run(Services.Plugins.InstallBundledHeaderPlugin);
            Render();
            App.Current.MainWindow?.ShowToast("Bundled Header injection plugin installed");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not install bundled Header injection plugin", ex.Message);
        }
    }

    private async void InstallBundledProvider_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.Run(Services.Plugins.InstallBundledProviderPlugin);
            Render();
            App.Current.MainWindow?.ShowToast("Bundled Anthropic provider plugin installed");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not install bundled Anthropic provider plugin", ex.Message);
        }
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
        {
            return;
        }

        var status = Services.Plugins.GetStatuses().FirstOrDefault(s => s.Config.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (status?.Manifest is not { Settings.Count: > 0 } manifest)
        {
            return;
        }

        var config = status.Config;
        var panel = new StackPanel { Width = 480, Spacing = 16 };
        var containers = new Dictionary<string, FrameworkElement>(StringComparer.OrdinalIgnoreCase);
        var valueGetters = new Dictionary<string, Func<string>>(StringComparer.OrdinalIgnoreCase);
        var boolControls = new Dictionary<string, ToggleSwitch>(StringComparer.OrdinalIgnoreCase);

        foreach (var definition in manifest.Settings)
        {
            var current = config.Settings.TryGetValue(definition.Key, out var configured)
                ? configured
                : definition.DefaultValue;

            var section = new StackPanel { Spacing = 4 };
            section.Children.Add(new TextBlock
            {
                Text = definition.Label,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });

            if (!string.IsNullOrWhiteSpace(definition.Description))
            {
                section.Children.Add(new TextBlock
                {
                    Text = definition.Description,
                    FontSize = 12.5,
                    Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            if (definition.Type == "bool")
            {
                var isOn = bool.TryParse(current, out var parsed) && parsed;
                var toggle = new ToggleSwitch
                {
                    IsOn = isOn,
                    OnContent = "On",
                    OffContent = "Off",
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 4, 0, 0),
                };
                AutomationProperties.SetName(toggle, definition.Label);
                boolControls[definition.Key] = toggle;
                valueGetters[definition.Key] = () => toggle.IsOn ? "true" : "false";
                section.Children.Add(toggle);
            }
            else
            {
                var box = new TextBox
                {
                    Text = current,
                    PlaceholderText = definition.Placeholder,
                    MaxLength = definition.MaxLength > 0 ? definition.MaxLength : 200,
                    Margin = new Thickness(0, 4, 0, 0),
                };
                AutomationProperties.SetName(box, definition.Label);
                valueGetters[definition.Key] = () => box.Text ?? string.Empty;
                section.Children.Add(box);
            }

            containers[definition.Key] = section;
            panel.Children.Add(section);
        }

        void UpdateVisibility()
        {
            foreach (var definition in manifest.Settings)
            {
                var visible = true;
                if (PluginSettings.TryParseVisibility(definition, out var dependencyKey, out var expected) &&
                    boolControls.TryGetValue(dependencyKey, out var dependency))
                {
                    visible = dependency.IsOn == expected;
                }

                if (containers.TryGetValue(definition.Key, out var container))
                {
                    container.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                }
            }
        }

        foreach (var toggle in boolControls.Values)
        {
            toggle.Toggled += (_, _) => UpdateVisibility();
        }

        UpdateVisibility();

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Settings for {status.Name}",
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 520,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var values = valueGetters.ToDictionary(pair => pair.Key, pair => pair.Value(), StringComparer.OrdinalIgnoreCase);
        foreach (var definition in manifest.Settings.Where(setting => setting.Type == "string"))
        {
            values[definition.Key] = (values.GetValueOrDefault(definition.Key) ?? string.Empty).Trim();
        }
        try
        {
            await Task.Run(() => Services.Plugins.SetSettings(id, values));
            Render();
            App.Current.MainWindow?.ShowToast($"{status.Name} settings saved");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync($"Could not save {status.Name} settings", ex.Message);
        }
    }

    private async void RollbackButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
        {
            return;
        }

        var status = Services.Plugins.GetStatuses().FirstOrDefault(s => s.Config.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (status is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Roll back {status.Name}?",
            Content = new TextBlock
            {
                Text = $"Switch from {status.Config.Version} back to the retained {status.Config.PreviousVersion} package. Provider filters and enabled state are kept.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Rollback",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            await Task.Run(() => Services.Plugins.Rollback(id));
            Render();
            App.Current.MainWindow?.ShowToast("Plugin rolled back");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not roll back plugin", ex.Message);
        }
    }

    private async void UninstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
        {
            return;
        }

        var status = Services.Plugins.GetStatuses().FirstOrDefault(s => s.Config.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (status is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Uninstall {status.Name}?",
            Content = new TextBlock
            {
                Text = $"Remove {status.Name} {status.Config.Version} and its retained previous package from this machine. Provider settings and logs are kept.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Uninstall",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            Services.Plugins.Uninstall(id);
            Render();
            App.Current.MainWindow?.ShowToast("Plugin uninstalled");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not uninstall plugin", ex.Message);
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
