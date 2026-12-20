using AiProviderRouter.App.Services;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Models;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AiProviderRouter.App.Views;

public sealed partial class ProvidersPage : Page
{
    public ProvidersPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Render();
        ActualThemeChanged += (_, _) => Render();
    }

    private static AppServices Services => App.Current.Services;

    private void Render()
    {
        if (XamlRoot is null)
        {
            return;
        }

        var settings = Services.Settings.Current;
        var active = settings.GetActiveProvider();

        if (active is null)
        {
            ActiveStatePill.Visibility = Visibility.Collapsed;
            ActiveNameText.Text = "No provider configured";
            ActiveUrlText.Text = "Add a provider to start routing /v1/...";
            ActiveDescriptionText.Text = "OpenCode Go is available as a preset, or add another upstream or plugin-provided provider.";
            ActiveKeyModeText.Text = "No upstream configured";
            ActiveKeyIcon.Glyph = "\uE946";
        }
        else
        {
            ActiveStatePill.Visibility = Visibility.Visible;
            ActiveStateText.Text = "RECEIVING TRAFFIC";
            ActiveNameText.Text = active.Name;
            ActiveUrlText.Text = active.BaseUrl;
            ActiveDescriptionText.Text = string.IsNullOrWhiteSpace(active.Description)
                ? "Custom endpoint."
                : active.Description;
            ActiveKeyModeText.Text = active.UseStoredApiKey
                ? (string.IsNullOrEmpty(active.ProtectedApiKey)
                    ? "Router-stored API key · no key stored yet (calls will return 503)"
                    : $"Router-stored API key is sent in {active.ApiKeyHeader}")
                : "Forwarding each client's credentials";
            ActiveKeyIcon.Glyph = active.UseStoredApiKey ? "\uE72E" : "\uE72A";
        }

        ActiveEndpointText.Text = Services.CurrentEndpointUrl;

        ProviderList.Children.Clear();
        if (settings.Providers.Count == 0)
        {
            ProviderList.Children.Add(BuildEmptyProvidersCard());
            return;
        }

        foreach (var provider in settings.Providers)
        {
            ProviderList.Children.Add(BuildProviderCard(provider, provider.Id == active?.Id));
        }
    }

    private static Border BuildEmptyProvidersCard()
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock
        {
            Text = "No providers configured",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Calls to /v1/... return HTTP 503 until you add one. Use Add provider above to pick a preset, a plugin-provided provider, or configure another upstream.",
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

    private Border BuildProviderCard(ProviderProfile provider, bool isActive)
    {
        var card = new Border
        {
            Style = (Style)Application.Current.Resources["CardStyle"],
            Padding = new Thickness(18),
            CornerRadius = new CornerRadius(14),
            Background = ThemeHelper.GetBrush(isActive ? "CardBackgroundBrush" : "CardBackgroundSubtleBrush"),
            BorderBrush = ThemeHelper.GetBrush(isActive ? "AccentBorderBrush" : "CardBorderBrush"),
            BorderThickness = new Thickness(isActive ? 1.5 : 1),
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
            Background = ThemeHelper.GetBrush(isActive ? "AccentSoftBrush" : "NeutralSoftBrush"),
            Child = new TextBlock
            {
                Text = GetInitials(provider.Name),
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeHelper.GetBrush(isActive ? "AccentBrush" : "SecondaryTextBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumn(iconBorder, 0);
        grid.Children.Add(iconBorder);

        var info = new StackPanel { Spacing = 4 };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = provider.Name,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (isActive)
        {
            titleRow.Children.Add(MakePill("ACTIVE", "SuccessBrush", "SuccessSoftBrush"));
        }

        info.Children.Add(titleRow);

        var urlText = new TextBlock
        {
            Text = provider.BaseUrl,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12.5,
            Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
        };
        ToolTipService.SetToolTip(urlText, provider.BaseUrl);
        info.Children.Add(urlText);

        if (!string.IsNullOrWhiteSpace(provider.Description))
        {
            info.Children.Add(new TextBlock
            {
                Text = provider.Description,
                FontSize = 12.5,
                Foreground = ThemeHelper.GetBrush("TertiaryTextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(0, 3, 0, 0) };
        if (provider.UseStoredApiKey)
        {
            var missingKey = string.IsNullOrEmpty(provider.ProtectedApiKey);
            metaRow.Children.Add(MakeMeta(
                "\uE72E",
                missingKey ? "Router key mode · no key stored (calls return 503)" : "Router-stored API key",
                missingKey ? "WarningBrush" : "SecondaryTextBrush"));
        }
        else
        {
            metaRow.Children.Add(MakeMeta("\uE72A", "Client API key forwarded", "SecondaryTextBrush"));
        }

        metaRow.Children.Add(MakeMeta("\uE946", $"/p/{provider.Id}/v1", "TertiaryTextBrush", monospace: true));
        info.Children.Add(metaRow);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (!isActive)
        {
            var useButton = new Button
            {
                Content = "Use",
                Tag = provider.Id,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 7, 12, 7),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            };
            ToolTipService.SetToolTip(useButton, $"Route /v1/... to {provider.Name}");
            useButton.Click += UseProvider_Click;
            actions.Children.Add(useButton);
        }

        var editButton = new Button
        {
            Tag = provider.Id,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 7, 9, 7),
            Content = new FontIcon { Glyph = "\uE70F", FontSize = 14 },
        };
        ToolTipService.SetToolTip(editButton, "Edit provider");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(editButton, "Edit provider");
        editButton.Click += EditProvider_Click;
        actions.Children.Add(editButton);

        var deleteButton = new Button
        {
            Tag = provider.Id,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 7, 9, 7),
            Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 },
        };
        ToolTipService.SetToolTip(deleteButton, "Delete provider");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(deleteButton, "Delete provider");
        deleteButton.Click += DeleteProvider_Click;
        actions.Children.Add(deleteButton);

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        card.Child = grid;
        return card;
    }

    private static Border MakePill(string text, string foregroundKey, string backgroundKey)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 2, 8, 2),
            Background = ThemeHelper.GetBrush(backgroundKey),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                CharacterSpacing = 40,
                Foreground = ThemeHelper.GetBrush(foregroundKey),
            },
        };
    }

    private static StackPanel MakeMeta(string glyph, string text, string brushKey, bool monospace = false)
    {
        var brush = ThemeHelper.GetBrush(brushKey);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12, Foreground = brush, VerticalAlignment = VerticalAlignment.Center });
        var textBlock = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = brush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (monospace)
        {
            textBlock.FontFamily = new FontFamily("Consolas");
        }

        panel.Children.Add(textBlock);
        return panel;
    }

    private static string GetInitials(string name)
    {
        var parts = (name ?? string.Empty).Split(new[] { ' ', '-', '_', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return "?";
        }

        if (parts.Length == 1)
        {
            return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
        }

        return string.Concat(parts[0][0], parts[1][0]).ToUpperInvariant();
    }

    private static string MakeUniqueId(string baseId, IEnumerable<ProviderProfile> providers)
    {
        var existing = providers.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = baseId;
        var suffix = 2;
        while (existing.Contains(candidate))
        {
            candidate = $"{baseId}-{suffix++}";
        }

        return candidate;
    }

    private void CopyActiveEndpoint_Click(object sender, RoutedEventArgs e)
    {
        if (ClipboardHelper.TrySetText(Services.CurrentEndpointUrl))
        {
            App.Current.MainWindow?.ShowToast("Local endpoint copied to clipboard");
        }
    }

    private void UseProvider_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id)
        {
            return;
        }

        try
        {
            var name = string.Empty;
            Services.Settings.Update(s =>
            {
                var provider = s.FindProvider(id) ?? throw new ArgumentException("That provider no longer exists.");
                s.ActiveProviderId = provider.Id;
                name = provider.Name;
            });
            Render();
            App.Current.MainWindow?.ShowToast($"{name} is now the active route");
        }
        catch (Exception ex)
        {
            _ = ShowErrorAsync("Could not switch provider", ex.Message);
        }
    }

    private async void EditProvider_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id)
        {
            return;
        }

        var provider = Services.Settings.Current.FindProvider(id);
        if (provider is null)
        {
            return;
        }

        await ShowProviderDialogAsync(provider);
    }

    private async void DeleteProvider_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id)
        {
            return;
        }

        var settings = Services.Settings.Current;
        var provider = settings.FindProvider(id);
        if (provider is null)
        {
            return;
        }

        var isActive = settings.ActiveProviderId == provider.Id;
        var remaining = settings.Providers.Count - 1;
        var message = !isActive
            ? $"Remove '{provider.Name}' from the router? Its stored key (if any) is removed as well."
            : remaining == 0
                ? $"'{provider.Name}' is the only provider and the active route. Deleting it leaves /v1/... unrouted (HTTP 503) until you add another provider. Its stored key (if any) is removed as well."
                : $"'{provider.Name}' is the active route. Deleting it switches /v1/... to the next available provider. Its stored key (if any) is removed as well.";

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Delete provider?",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = message,
            },
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            Services.Settings.Update(s =>
            {
                s.Providers.RemoveAll(p => p.Id == id);
                if (s.ActiveProviderId == id)
                {
                    s.ActiveProviderId = s.Providers.FirstOrDefault()?.Id ?? string.Empty;
                }
            });
            Render();
            App.Current.MainWindow?.ShowToast($"{provider.Name} removed");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not delete provider", ex.Message);
        }
    }

    private async void AddProvider_Click(object sender, RoutedEventArgs e)
    {
        await ShowProviderDialogAsync(null);
    }

    private async Task ShowProviderDialogAsync(ProviderProfile? existing)
    {
        var isEdit = existing is not null;
        var availablePresets = new List<ProviderPreset>(ProviderPresets.All);
        if (!isEdit)
        {
            try
            {
                availablePresets = BuildPresetList(await Services.Plugins.GetProviderPresetsAsync());
            }
            catch (Exception ex)
            {
                AppLog.Write("Loading provider plugin presets failed.", ex);
            }
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = isEdit ? "Edit provider" : "Add provider",
            PrimaryButtonText = isEdit ? "Save changes" : "Add provider",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        var panel = new StackPanel { Spacing = 12, Width = 460 };
        var description = existing?.Description ?? string.Empty;

        var nameBox = new TextBox
        {
            Header = "Display name",
            PlaceholderText = "e.g. OpenCode Go (work)",
            Text = existing?.Name ?? string.Empty,
        };
        var urlBox = new TextBox
        {
            Header = "Upstream base URL",
            PlaceholderText = "https://opencode.ai/inference/go/openai/v1",
            Text = existing?.BaseUrl ?? string.Empty,
        };
        var urlHint = new TextBlock
        {
            Style = (Style)Application.Current.Resources["SectionSubtitleStyle"],
            Text = "Base URL for the upstream API. Requests to /v1/... on the local endpoint are forwarded underneath it.",
        };

        ProviderPreset selectedPreset = availablePresets[^1]; // Custom
        if (!isEdit)
        {
            var presetList = availablePresets;
            var presetBox = new ComboBox
            {
                Header = "Start from a preset",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = presetList,
                DisplayMemberPath = "Name",
            };
            presetBox.SelectedIndex = presetList.Count - 1; // Custom
            presetBox.SelectionChanged += (_, _) =>
            {
                if (presetBox.SelectedItem is not ProviderPreset preset)
                {
                    return;
                }

                selectedPreset = preset;
                description = preset.Description;
                if (!string.IsNullOrEmpty(preset.BaseUrl))
                {
                    nameBox.Text = preset.Name;
                    urlBox.Text = preset.BaseUrl;
                }
                else
                {
                    // Leaving a preset for "Custom": clear fields that still hold preset values.
                    if (presetList.Any(p => p.Name.Equals(nameBox.Text, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(p.BaseUrl)))
                    {
                        nameBox.Text = string.Empty;
                    }

                    if (presetList.Any(p => p.BaseUrl.Equals(urlBox.Text, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(p.BaseUrl)))
                    {
                        urlBox.Text = string.Empty;
                    }
                }
            };
            panel.Children.Add(presetBox);
        }

        panel.Children.Add(nameBox);
        panel.Children.Add(urlBox);
        panel.Children.Add(urlHint);

        var existingKey = !string.IsNullOrEmpty(existing?.ProtectedApiKey);
        var storedToggle = new ToggleSwitch
        {
            Header = "Use a router-stored API key",
            OnContent = "On",
            OffContent = "Off",
            IsOn = existing?.UseStoredApiKey ?? false,
        };
        var storedHint = new TextBlock
        {
            Style = (Style)Application.Current.Resources["SectionSubtitleStyle"],
            Text = "Off: forward the provider's authentication headers from each client. On: send the key below using this provider's authentication header.",
        };

        var keyBox = new PasswordBox
        {
            PlaceholderText = existingKey ? "Leave blank to keep the stored key" : "Paste API key",
            PasswordRevealMode = PasswordRevealMode.Peek,
        };
        var keyHint = new TextBlock
        {
            Text = existingKey
                ? "A key is already stored (encrypted with Windows DPAPI). Leave this blank to keep it."
                : "Stored encrypted with Windows DPAPI for your Windows account.",
            FontSize = 12,
            Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        var clearKey = new CheckBox
        {
            Content = "Remove the stored key",
            Visibility = existingKey ? Visibility.Visible : Visibility.Collapsed,
        };
        var keyFields = new StackPanel { Spacing = 6 };
        keyFields.Children.Add(new TextBlock
        {
            Text = "API key",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeHelper.GetBrush("PrimaryTextBrush"),
        });
        keyFields.Children.Add(keyBox);
        keyFields.Children.Add(keyHint);
        if (existingKey)
        {
            keyFields.Children.Add(clearKey);
        }

        var keyPanel = new ContentControl
        {
            Content = keyFields,
            IsEnabled = storedToggle.IsOn,
            IsTabStop = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };

        storedToggle.Toggled += (_, _) => keyPanel.IsEnabled = storedToggle.IsOn;

        var errorText = new TextBlock
        {
            Foreground = ThemeHelper.GetBrush("DangerBrush"),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        panel.Children.Add(storedToggle);
        panel.Children.Add(storedHint);
        panel.Children.Add(keyPanel);
        panel.Children.Add(errorText);

        dialog.Content = new ScrollViewer
        {
            Content = panel,
            MaxHeight = 570,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        ProviderProfile? result = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            string? Validate()
            {
                var name = nameBox.Text.Trim();
                if (name.Length == 0)
                {
                    return "Give the provider a display name.";
                }

                var current = Services.Settings.Current;
                if (current.Providers.Any(p =>
                        !string.Equals(p.Id, existing?.Id, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    return $"A provider named '{name}' already exists. Choose a different name.";
                }

                string normalizedUrl;
                try
                {
                    normalizedUrl = ProviderUrlHelper.NormalizeBaseUrl(urlBox.Text);
                }
                catch (FormatException ex)
                {
                    return ex.Message;
                }

                urlBox.Text = normalizedUrl;
                var useStored = storedToggle.IsOn;
                var newKey = keyBox.Password.Trim();
                var removeKey = clearKey.IsChecked == true;
                string protectedKey;
                if (removeKey)
                {
                    protectedKey = string.Empty;
                }
                else if (newKey.Length > 0)
                {
                    protectedKey = ApiKeyProtector.Protect(newKey);
                }
                else
                {
                    protectedKey = existing?.ProtectedApiKey ?? string.Empty;
                }

                if (useStored && string.IsNullOrEmpty(protectedKey))
                {
                    return "Paste an API key, or turn off the router-stored API key option.";
                }

                var id = existing?.Id ?? MakeUniqueId(ProviderUrlHelper.Slugify(name), current.Providers);
                result = new ProviderProfile
                {
                    Id = id,
                    Name = name,
                    BaseUrl = normalizedUrl,
                    Description = string.IsNullOrWhiteSpace(description) ? "Custom endpoint." : description,
                    UseStoredApiKey = useStored,
                    ProtectedApiKey = protectedKey,
                    ApiKeyHeader = existing?.ApiKeyHeader ?? selectedPreset.ApiKeyHeader,
                    ApiKeyPrefix = existing?.ApiKeyPrefix ?? selectedPreset.ApiKeyPrefix,
                    DefaultHeaders = existing is not null
                        ? existing.DefaultHeaders.Select(header => header with { }).ToList()
                        : selectedPreset.DefaultHeaders.Select(header => header with { }).ToList(),
                };
                return null;
            }

            var error = Validate();
            if (error is not null)
            {
                errorText.Text = error;
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };

        var button = await dialog.ShowAsync();
        if (button != ContentDialogResult.Primary || result is null)
        {
            return;
        }

        try
        {
            var added = result;
            Services.Settings.Update(s =>
            {
                if (existing is not null)
                {
                    var index = s.Providers.FindIndex(p => p.Id == existing.Id);
                    if (index < 0)
                    {
                        throw new ArgumentException("That provider no longer exists.");
                    }

                    s.Providers[index] = added;
                }
                else
                {
                    s.Providers.Add(added);
                }
            });
            Render();
            App.Current.MainWindow?.ShowToast(isEdit ? "Provider updated" : "Provider added");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not save provider", ex.Message);
        }
    }

    private static List<ProviderPreset> BuildPresetList(IReadOnlyList<ProviderPreset> pluginPresets)
    {
        var result = new List<ProviderPreset>();
        var custom = ProviderPresets.All.Last();
        foreach (var preset in ProviderPresets.All.Where(p => !ReferenceEquals(p, custom)))
        {
            result.Add(preset);
        }

        foreach (var preset in pluginPresets)
        {
            if (result.Any(existing =>
                    existing.Key.Equals(preset.Key, StringComparison.OrdinalIgnoreCase) ||
                    existing.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(existing.BaseUrl) && existing.BaseUrl.Equals(preset.BaseUrl, StringComparison.OrdinalIgnoreCase))))
            {
                continue;
            }

            result.Add(preset);
        }

        result.Add(custom);
        return result;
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
