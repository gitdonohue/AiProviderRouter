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
    private bool _discovering;
    private bool _syncingRegistryUi;

    public PluginsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _loaded = true;
            Render();
            _ = RefreshDiscoveryAsync();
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
            var headerStartupError = Services.Plugins.HeaderInjectionStartupError;
            var commonProvidersStartupError = Services.Plugins.CommonProvidersStartupError;
            ErrorInfoBar.IsOpen =
                !string.IsNullOrEmpty(headerStartupError) ||
                !string.IsNullOrEmpty(commonProvidersStartupError);
            ErrorInfoBar.Message = string.Join(
                Environment.NewLine,
                new[] { headerStartupError, commonProvidersStartupError }.Where(message => !string.IsNullOrEmpty(message)));

            PluginList.Children.Clear();
            var statuses = Services.Plugins.GetStatuses();
            if (statuses.Count == 0)
            {
                PluginList.Children.Add(BuildEmptyCard());
            }
            else
            {
                for (var i = 0; i < statuses.Count; i++)
                {
                    PluginList.Children.Add(BuildPluginCard(statuses[i], i, statuses.Count));
                }
            }

            RenderRegistries();
            RenderDiscovery();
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
            Text = "Install a .zip/.aiprplugin package or a .wasm component with a sidecar plugin.json. Bundled and registry plugins can be installed from Available Plugins below.",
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

    private static string SourceLabel(InstalledPlugin config)
    {
        var kind = config.SourceKind switch
        {
            "bundled" => PluginManager.IsBundledPlugin(config.Id) ? "Bundled with app" : "Legacy bundled copy",
            "oci" => "OCI registry",
            "local-wasm" => "Local .wasm + plugin.json",
            "local-archive" => "Local package archive",
            "local-directory" => "Local package directory",
            "local-rollback" => "Retained previous package",
            _ => "Local package",
        };
        return config.SourceKind.Equals("oci", StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(config.SourceLocation)
            ? $"{kind} · {config.SourceLocation}"
            : kind;
    }

    private async Task RefreshDiscoveryAsync()
    {
        if (_discovering || !_loaded)
        {
            return;
        }

        var registries = Services.PluginRegistries.GetRegistries();
        if (registries.Count == 0)
        {
            Render();
            return;
        }

        _discovering = true;
        Render();
        try
        {
            await Services.PluginRegistries.DiscoverAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("Checking plugin registries failed.", ex);
        }
        finally
        {
            _discovering = false;
            Render();
        }
    }

    private async void RefreshRegistries_Click(object sender, RoutedEventArgs e)
    {
        if (_discovering)
        {
            return;
        }

        if (Services.PluginRegistries.GetRegistries().Count == 0)
        {
            App.Current.MainWindow?.ShowToast("No plugin registries configured");
            return;
        }

        await RefreshDiscoveryAsync();
        if (_loaded)
        {
            App.Current.MainWindow?.ShowToast("Plugin registries checked");
        }
    }

    private void RenderRegistries()
    {
        _syncingRegistryUi = true;
        try
        {
            AutoUpdateToggle.IsOn = Services.Settings.Current.AutoUpdatePlugins;
        }
        finally
        {
            _syncingRegistryUi = false;
        }

        RegistryList.Children.Clear();
        var registries = Services.PluginRegistries.GetRegistries();
        var snapshot = Services.PluginRegistries.Snapshot;
        RegistryEmptyText.Visibility = registries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var registry in registries)
        {
            var check = snapshot?.Registries.FirstOrDefault(result =>
                result.Registry.Id.Equals(registry.Id, StringComparison.OrdinalIgnoreCase));
            RegistryList.Children.Add(BuildRegistryRow(registry, check));
        }

        var defaultReference = PluginRegistryReference.Normalize(PluginRegistryContract.DefaultReference);
        AddDefaultRegistryButton.Visibility = registries.Any(registry =>
            registry.Reference.Equals(defaultReference, StringComparison.OrdinalIgnoreCase))
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (_discovering)
        {
            RegistryStatusText.Text = registries.Count == 0 ? string.Empty : "Checking registries…";
        }
        else if (snapshot is not null && registries.Count > 0)
        {
            RegistryStatusText.Text =
                $"Last checked {snapshot.CheckedAtUtc.ToLocalTime():HH:mm:ss} · {registries.Count} registr{(registries.Count == 1 ? "y" : "ies")}";
        }
        else
        {
            RegistryStatusText.Text = registries.Count == 0 ? string.Empty : "Not checked yet.";
        }
    }

    private Border BuildRegistryRow(PluginRegistry registry, PluginRegistryCheckResult? check)
    {
        var info = new StackPanel { Spacing = 4 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = registry.Name,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (registry.HasCredentials)
        {
            titleRow.Children.Add(MakePill("CREDENTIALS", "AccentBrush", "AccentSoftBrush"));
        }

        info.Children.Add(titleRow);

        var referenceText = registry.Reference;
        if (!registry.CatalogTag.Equals(PluginRegistryContract.DefaultCatalogTag, StringComparison.Ordinal))
        {
            referenceText += $" · tag {registry.CatalogTag}";
        }

        info.Children.Add(new TextBlock
        {
            Text = referenceText,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });

        if (check?.Error is not null)
        {
            info.Children.Add(new TextBlock
            {
                Text = "Check failed: " + check.Error,
                FontSize = 12.5,
                Foreground = ThemeHelper.GetBrush("DangerBrush"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            });
        }
        else if (check is not null)
        {
            info.Children.Add(new TextBlock
            {
                Text = $"{check.Plugins.Count} plugin{(check.Plugins.Count == 1 ? string.Empty : "s")} available",
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
            });
        }
        else if (_discovering)
        {
            info.Children.Add(new TextBlock
            {
                Text = "Checking…",
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush("TertiaryTextBrush"),
            });
        }
        else
        {
            info.Children.Add(new TextBlock
            {
                Text = "Not checked yet.",
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush("TertiaryTextBrush"),
            });
        }

        var remove = MakeSmallButton("\uE74D", "Remove", $"Remove registry {registry.Name}", registry.Id);
        remove.Tag = registry.Id;
        remove.Click += RemoveRegistry_Click;
        remove.VerticalAlignment = VerticalAlignment.Top;

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(info, 0);
        Grid.SetColumn(remove, 1);
        grid.Children.Add(info);
        grid.Children.Add(remove);

        return new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeHelper.GetBrush("CardBorderBrush"),
            Background = ThemeHelper.GetBrush("CardBackgroundBrush"),
            Child = grid,
        };
    }

    private void RenderDiscovery()
    {
        DiscoveryList.Children.Clear();
        var registries = Services.PluginRegistries.GetRegistries();
        var snapshot = Services.PluginRegistries.Snapshot;
        var statuses = Services.Plugins.GetStatuses()
            .ToDictionary(status => status.Config.Id, StringComparer.OrdinalIgnoreCase);

        var bundled = Services.Plugins.GetBundledPlugins();
        var bundledIds = new HashSet<string>(bundled.Select(item => item.Id), StringComparer.OrdinalIgnoreCase);
        var registryEntries = new List<PluginDiscoveredEntry>();
        if (snapshot is not null && registries.Count > 0)
        {
            foreach (var item in snapshot.LatestPlugins())
            {
                if (!bundledIds.Contains(item.Entry.Id))
                {
                    registryEntries.Add(item);
                }
            }
        }

        foreach (var item in bundled)
        {
            statuses.TryGetValue(item.Id, out var installed);
            DiscoveryList.Children.Add(BuildBundledDiscoveryRow(item, installed));
        }

        foreach (var item in registryEntries)
        {
            statuses.TryGetValue(item.Entry.Id, out var installed);
            DiscoveryList.Children.Add(BuildDiscoveryRow(item, installed));
        }

        if (bundled.Count > 0 || registryEntries.Count > 0)
        {
            DiscoveryEmptyText.Visibility = Visibility.Collapsed;
            return;
        }

        if (registries.Count == 0)
        {
            DiscoveryEmptyText.Text = "No plugins available.";
        }
        else if (snapshot is null)
        {
            DiscoveryEmptyText.Text = _discovering
                ? "Checking registries…"
                : "No registry discovery result yet. Choose Check updates to fetch catalogs.";
        }
        else
        {
            DiscoveryEmptyText.Text = _discovering
                ? "Checking registries…"
                : "No plugins found. Review the registry messages above or add another registry.";
        }

        DiscoveryEmptyText.Visibility = Visibility.Visible;
    }

    private Border BuildBundledDiscoveryRow(BundledPluginInfo bundled, PluginStatus? installed)
    {
        var info = new StackPanel { Spacing = 4 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = bundled.Name,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (!string.IsNullOrWhiteSpace(bundled.Version))
        {
            titleRow.Children.Add(MakePill("v" + bundled.Version, "SecondaryTextBrush", "NeutralSoftBrush"));
        }

        if (bundled.Kind == PluginKinds.Provider)
        {
            titleRow.Children.Add(MakePill("PROVIDER", "VioletBrush", "VioletSoftBrush"));
        }

        info.Children.Add(titleRow);
        info.Children.Add(new TextBlock
        {
            Text = bundled.Id,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Foreground = ThemeHelper.GetBrush("TertiaryTextBrush"),
            IsTextSelectionEnabled = true,
        });

        AddDiscoverySource(info, "Bundled with app");

        if (!string.IsNullOrWhiteSpace(bundled.Description))
        {
            info.Children.Add(new TextBlock
            {
                Text = bundled.Description,
                FontSize = 13,
                Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        AddDiscoveryMetadata(info, bundled.Publisher, bundled.Homepage);
        if (!string.IsNullOrWhiteSpace(bundled.StartupError))
        {
            info.Children.Add(new TextBlock
            {
                Text = "Bundled package error: " + bundled.StartupError,
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush("DangerBrush"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            });
        }

        var actions = new StackPanel
        {
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        if (installed is not null)
        {
            var installedLabel = $"INSTALLED v{installed.Config.Version}";
            if (!installed.Config.Enabled)
            {
                installedLabel += " · DISABLED";
            }

            actions.Children.Add(MakePill(
                installedLabel,
                installed.Config.Enabled ? "SuccessBrush" : "SecondaryTextBrush",
                installed.Config.Enabled ? "SuccessSoftBrush" : "NeutralSoftBrush"));
        }
        else
        {
            var button = MakeSmallButton("\uE896", "Install", $"Install bundled {bundled.Name}", bundled.Id);
            button.Click += BundledInstallButton_Click;
            button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            actions.Children.Add(button);
        }

        return BuildDiscoveryCard(info, actions);
    }

    private static void AddDiscoverySource(StackPanel info, string source)
    {
        info.Children.Add(new TextBlock
        {
            Text = "Source: " + source,
            FontSize = 12,
            Foreground = ThemeHelper.GetBrush("TertiaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });
    }

    private static void AddDiscoveryMetadata(StackPanel info, string? publisher, string? homepage)
    {
        var metadata = new List<string>();
        if (!string.IsNullOrWhiteSpace(publisher))
        {
            metadata.Add("Publisher: " + publisher);
        }

        if (!string.IsNullOrWhiteSpace(homepage))
        {
            metadata.Add(homepage);
        }

        if (metadata.Count > 0)
        {
            info.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", metadata),
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush("TertiaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            });
        }
    }

    private static Border BuildDiscoveryCard(StackPanel info, StackPanel actions)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(info, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(info);
        grid.Children.Add(actions);

        return new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeHelper.GetBrush("CardBorderBrush"),
            Background = ThemeHelper.GetBrush("CardBackgroundSubtleBrush"),
            Child = grid,
        };
    }

    private Border BuildDiscoveryRow(PluginDiscoveredEntry discovered, PluginStatus? installed)
    {
        var entry = discovered.Entry;
        var info = new StackPanel { Spacing = 4 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = entry.Name,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleRow.Children.Add(MakePill("v" + entry.Version, "SecondaryTextBrush", "NeutralSoftBrush"));
        if (entry.Kind == PluginKinds.Provider)
        {
            titleRow.Children.Add(MakePill("PROVIDER", "VioletBrush", "VioletSoftBrush"));
        }

        info.Children.Add(titleRow);
        info.Children.Add(new TextBlock
        {
            Text = entry.Id,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Foreground = ThemeHelper.GetBrush("TertiaryTextBrush"),
            IsTextSelectionEnabled = true,
        });

        AddDiscoverySource(info, "OCI registry · " + discovered.Registry.Name);

        if (!string.IsNullOrWhiteSpace(entry.Description))
        {
            info.Children.Add(new TextBlock
            {
                Text = entry.Description,
                FontSize = 13,
                Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        AddDiscoveryMetadata(info, entry.Publisher, entry.Homepage);

        PluginVersion.TryParse(entry.Version, out var availableVersion);
        var hasUpdate = false;
        if (installed is not null &&
            PluginVersion.TryParse(installed.Config.Version, out var installedVersion))
        {
            hasUpdate = availableVersion.CompareTo(installedVersion) > 0;
        }

        var actions = new StackPanel
        {
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        if (installed is not null)
        {
            if (hasUpdate)
            {
                actions.Children.Add(new TextBlock
                {
                    Text = $"Installed v{installed.Config.Version}",
                    FontSize = 11.5,
                    Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
                    HorizontalAlignment = HorizontalAlignment.Right,
                });
            }
            else
            {
                var installedLabel = $"INSTALLED v{installed.Config.Version}";
                if (!installed.Config.Enabled)
                {
                    installedLabel += " · DISABLED";
                }

                actions.Children.Add(MakePill(
                    installedLabel,
                    installed.Config.Enabled ? "SuccessBrush" : "SecondaryTextBrush",
                    installed.Config.Enabled ? "SuccessSoftBrush" : "NeutralSoftBrush"));
            }
        }

        if (installed is null || hasUpdate)
        {
            var actionLabel = hasUpdate ? "Update" : "Install";
            var button = MakeSmallButton(
                "\uE896",
                actionLabel,
                hasUpdate ? $"Update {entry.Name} to {entry.Version}" : $"Install {entry.Name} {entry.Version}",
                discovered.Registry.Id);
            button.Tag = new DiscoveryAction(discovered.Registry.Id, entry.Clone());
            button.Click += DiscoveryAction_Click;
            if (installed is null)
            {
                button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            }

            actions.Children.Add(button);
        }

        return BuildDiscoveryCard(info, actions);
    }

    private async void BundledInstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } button)
        {
            return;
        }

        if (!id.Equals(PluginManager.HeaderInjectionPluginId, StringComparison.OrdinalIgnoreCase) &&
            !id.Equals(PluginManager.CommonProvidersPluginId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        button.IsEnabled = false;
        try
        {
            if (id.Equals(PluginManager.HeaderInjectionPluginId, StringComparison.OrdinalIgnoreCase))
            {
                await Task.Run(Services.Plugins.InstallBundledHeaderPlugin);
            }
            else
            {
                await Task.Run(Services.Plugins.InstallBundledCommonProvidersPlugin);
            }

            Render();
            App.Current.MainWindow?.ShowToast("Bundled plugin installed");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not install bundled plugin", ex.Message);
        }
        finally
        {
            if (button.XamlRoot is not null)
            {
                button.IsEnabled = true;
            }
        }
    }

    private async void DiscoveryAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DiscoveryAction action } button)
        {
            return;
        }

        var registry = Services.PluginRegistries.FindRegistry(action.RegistryId);
        if (registry is null)
        {
            await ShowErrorAsync("Registry was removed", "That registry is no longer configured. Refresh the registry list and try again.");
            return;
        }

        button.IsEnabled = false;
        try
        {
            var package = await Services.PluginRegistries.FetchPackageAsync(registry, action.Entry);
            var preview = Services.Plugins.Inspect(package);
            if (!await ConfirmInstallAsync(preview, registry))
            {
                return;
            }

            var approveAdded = preview.AddedPermissions.Count > 0;
            await Task.Run(() => Services.Plugins.Install(package, approveAdded));
            Render();
            App.Current.MainWindow?.ShowToast(
                $"{preview.Manifest.Name} {preview.Manifest.Version} {(preview.IsUpdate ? "updated" : "installed")}");
        }
        catch (Exception ex) when (ex is PluginRegistryException or PluginPackageException or PluginInstallException or IOException or UnauthorizedAccessException)
        {
            await ShowErrorAsync("Could not install plugin from registry", ex.Message);
        }
        catch (Exception ex)
        {
            AppLog.Write("Installing a plugin from a registry failed.", ex);
            await ShowErrorAsync("Could not install plugin from registry", ex.Message);
        }
        finally
        {
            if (button.XamlRoot is not null)
            {
                button.IsEnabled = true;
            }
        }
    }

    private async void AddRegistry_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Spacing = 12, Width = 460 };
        panel.Children.Add(new TextBlock
        {
            Text = "Enter the OCI repository that hosts a plugin catalog artifact. HTTPS is assumed when no scheme is given. Leave username and token empty for anonymous registries such as public GHCR packages.",
            FontSize = 12.5,
            Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        var nameBox = new TextBox { Header = "Registry name", PlaceholderText = "Team plugins" };
        var referenceBox = new TextBox
        {
            Header = "OCI repository reference",
            PlaceholderText = "ghcr.io/owner/repo/plugins",
        };
        var catalogTagBox = new TextBox
        {
            Header = "Catalog tag",
            Text = PluginRegistryContract.DefaultCatalogTag,
            PlaceholderText = PluginRegistryContract.DefaultCatalogTag,
        };
        var usernameBox = new TextBox { Header = "Username (optional)" };
        var tokenBox = new PasswordBox
        {
            PlaceholderText = "Token / password (optional)",
            PasswordRevealMode = PasswordRevealMode.Peek,
        };
        var tokenLabel = new TextBlock
        {
            Text = "Token / password (optional)",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
        };
        var tokenHint = new TextBlock
        {
            Text = "Stored encrypted with Windows DPAPI for your Windows account and only sent to the registry's token endpoint.",
            FontSize = 12,
            Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        var errorText = new TextBlock
        {
            Foreground = ThemeHelper.GetBrush("DangerBrush"),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        panel.Children.Add(nameBox);
        panel.Children.Add(referenceBox);
        panel.Children.Add(catalogTagBox);
        panel.Children.Add(usernameBox);
        panel.Children.Add(tokenLabel);
        panel.Children.Add(tokenBox);
        panel.Children.Add(tokenHint);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Add OCI registry",
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 570,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
            PrimaryButtonText = "Add registry",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        var addedName = string.Empty;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                var registry = Services.PluginRegistries.AddRegistry(
                    nameBox.Text,
                    referenceBox.Text,
                    usernameBox.Text,
                    tokenBox.Password,
                    catalogTagBox.Text);
                addedName = registry.Name;
            }
            catch (Exception ex) when (ex is PluginRegistryException or IOException or UnauthorizedAccessException)
            {
                args.Cancel = true;
                errorText.Text = ex.Message;
                errorText.Visibility = Visibility.Visible;
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || addedName.Length == 0)
        {
            return;
        }

        Render();
        App.Current.MainWindow?.ShowToast($"Registry '{addedName}' added");
        await RefreshDiscoveryAsync();
    }

    private async void RemoveRegistry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
        {
            return;
        }

        var registry = Services.PluginRegistries.FindRegistry(id);
        if (registry is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Remove registry {registry.Name}?",
            Content = new TextBlock
            {
                Text = $"Remove '{registry.Reference}' from the registry list? Already-installed plugins are kept and can still be uninstalled from this page.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Remove registry",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            Services.PluginRegistries.RemoveRegistry(id);
            Render();
            App.Current.MainWindow?.ShowToast("Registry removed · installed plugins kept");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not remove registry", ex.Message);
        }
    }

    private async void AddDefaultRegistry_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var registry = Services.PluginRegistries.AddDefaultRegistry();
            Render();
            App.Current.MainWindow?.ShowToast($"Opted in to '{registry.Name}' ({registry.Reference})");
            await RefreshDiscoveryAsync();
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not add AiProvider Router registry", ex.Message);
        }
    }

    private void AutoUpdateToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingRegistryUi || !_loaded || AutoUpdateToggle.IsOn == Services.Settings.Current.AutoUpdatePlugins)
        {
            return;
        }

        try
        {
            Services.Settings.Update(settings => settings.AutoUpdatePlugins = AutoUpdateToggle.IsOn);
            App.Current.MainWindow?.ShowToast(
                AutoUpdateToggle.IsOn ? "Automatic plugin updates enabled" : "Automatic plugin updates disabled");
        }
        catch (Exception ex)
        {
            _syncingRegistryUi = true;
            try
            {
                AutoUpdateToggle.IsOn = Services.Settings.Current.AutoUpdatePlugins;
            }
            finally
            {
                _syncingRegistryUi = false;
            }

            _ = ShowErrorAsync("Could not save automatic update setting", ex.Message);
        }
    }

    private sealed record DiscoveryAction(string RegistryId, PluginCatalogEntry Entry);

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

        info.Children.Add(new TextBlock
        {
            Text = "Source: " + SourceLabel(config),
            FontSize = 12,
            Foreground = ThemeHelper.GetBrush("TertiaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });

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

    private async Task<bool> ConfirmInstallAsync(PluginInstallPreview preview, PluginRegistry? registry = null)
    {
        var manifest = preview.Manifest;
        var text = new StringBuilder();
        text.AppendLine(preview.IsUpdate
            ? $"Update {preview.Existing!.Id} from {preview.Existing.Version} to {manifest.Version}?"
            : $"Install {manifest.Name} {manifest.Version}?");
        text.AppendLine();
        text.AppendLine($"Id: {manifest.Id}");
        text.AppendLine($"Publisher: {(string.IsNullOrEmpty(manifest.Publisher) ? "—" : manifest.Publisher)}");
        if (registry is not null)
        {
            text.AppendLine($"Registry: {registry.Name} ({registry.Reference})");
        }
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
