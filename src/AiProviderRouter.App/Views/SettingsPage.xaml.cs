using System.Diagnostics;
using AiProviderRouter.App.Services;
using AiProviderRouter.App.ViewModels;
using AiProviderRouter.Core.Plugins;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AiProviderRouter.App.Views;

public sealed partial class SettingsPage : Page
{
    private bool _loaded;
    private bool _saving;
    private bool _loadingLogs;
    private DispatcherQueueTimer? _logTimer;
    private long _lastLogVersion = -1;
    private List<string> _logPluginIds = new();

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _loaded = true;
            LoadFromSettings();
            StartLogTimer();
            RefreshPluginLogs(force: true);
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _logTimer?.Stop();
            _logTimer = null;
        };
        ActualThemeChanged += (_, _) => RefreshPluginLogs(force: true);
    }

    private static AppServices Services => App.Current.Services;

    private void LoadFromSettings()
    {
        var settings = Services.Settings.Current;
        PortBox.Value = settings.Port;
        StartOnLaunchToggle.IsOn = settings.StartRouterOnLaunch;
        if (PackagingInfo.IsPackaged)
        {
            StartWithWindowsToggle.IsOn = settings.StartWithWindows;
            _ = RefreshStartupTaskStatusAsync();
        }
        else
        {
            StartupStatusText.Visibility = Visibility.Collapsed;
            try
            {
                StartWithWindowsToggle.IsOn = AutoStartManager.IsEnabled();
            }
            catch
            {
                StartWithWindowsToggle.IsOn = settings.StartWithWindows;
            }
        }

        DeveloperModeToggle.IsOn = settings.DeveloperMode;
        DeveloperLogsPanel.Visibility = settings.DeveloperMode ? Visibility.Visible : Visibility.Collapsed;
        DataFolderText.Text = Services.DataDirectory;
        SaveStatusText.Text = string.Empty;
        PopulatePluginFilter();
        RefreshPluginLogs(force: true);
    }

    private async Task RefreshStartupTaskStatusAsync()
    {
        ApplyStartupTaskStatus(await StartupTaskService.GetStatusAsync());
    }

    private void ApplyStartupTaskStatus(StartupTaskStatus status)
    {
        StartWithWindowsToggle.IsOn = status.IsEnabled;
        StartWithWindowsToggle.IsEnabled = status.IsSupported;
        StartupStatusText.Text = status.StatusNote;
        StartupStatusText.Visibility = Visibility.Visible;
    }

    private void DeveloperModeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (DeveloperLogsPanel is null)
        {
            return;
        }

        var visible = DeveloperModeToggle.IsOn;
        DeveloperLogsPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible && _loaded)
        {
            PopulatePluginFilter();
            RefreshPluginLogs(force: true);
        }
    }

    private void StartLogTimer()
    {
        if (_logTimer is not null)
        {
            return;
        }

        _logTimer = DispatcherQueue.CreateTimer();
        _logTimer.Interval = TimeSpan.FromMilliseconds(500);
        _logTimer.Tick += (_, _) => RefreshPluginLogs(force: false);
        _logTimer.Start();
    }

    private void PopulatePluginFilter()
    {
        if (PluginLogPluginFilter is null)
        {
            return;
        }

        var selected = (PluginLogPluginFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        var ids = Services.Plugins.GetStatuses()
            .Select(s => s.Config.Id)
            .Concat(Services.Plugins.Logs.GetEntries(limit: PluginLogStore.MaxEntries).Select(e => e.PluginId))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (_logPluginIds.SequenceEqual(ids, StringComparer.OrdinalIgnoreCase) && PluginLogPluginFilter.Items.Count > 0)
        {
            return;
        }

        _loadingLogs = true;
        try
        {
            _logPluginIds = ids;
            PluginLogPluginFilter.Items.Clear();
            PluginLogPluginFilter.Items.Add(new ComboBoxItem { Content = "All plugins", Tag = string.Empty });
            foreach (var id in ids)
            {
                PluginLogPluginFilter.Items.Add(new ComboBoxItem { Content = id, Tag = id });
            }

            var selectedIndex = 0;
            for (var i = 0; i < PluginLogPluginFilter.Items.Count; i++)
            {
                if (PluginLogPluginFilter.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, selected, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIndex = i;
                    break;
                }
            }

            PluginLogPluginFilter.SelectedIndex = selectedIndex;
            UpdateLogLevelFilterHeaderIfNeeded();
        }
        finally
        {
            _loadingLogs = false;
        }
    }

    private void UpdateLogLevelFilterHeaderIfNeeded()
    {
        if (PluginLogLevelFilter is null || PluginLogLevelFilter.Items.Count > 0)
        {
            return;
        }

        _loadingLogs = true;
        try
        {
            PluginLogLevelFilter.Items.Clear();
            PluginLogLevelFilter.Items.Add(new ComboBoxItem { Content = "All levels", Tag = string.Empty });
            PluginLogLevelFilter.Items.Add(new ComboBoxItem { Content = "Debug", Tag = "debug" });
            PluginLogLevelFilter.Items.Add(new ComboBoxItem { Content = "Info", Tag = "info" });
            PluginLogLevelFilter.Items.Add(new ComboBoxItem { Content = "Warning", Tag = "warn" });
            PluginLogLevelFilter.Items.Add(new ComboBoxItem { Content = "Error", Tag = "error" });
            PluginLogLevelFilter.SelectedIndex = 0;
        }
        finally
        {
            _loadingLogs = false;
        }
    }

    private void LogFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingLogs && _loaded)
        {
            RefreshPluginLogs(force: true);
        }
    }

    private void LiveLogsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loaded)
        {
            RefreshPluginLogs(force: true);
        }
    }

    private void RefreshPluginLogs(bool force)
    {
        if (!_loaded || DeveloperModeToggle is null || !DeveloperModeToggle.IsOn)
        {
            return;
        }

        UpdateLogLevelFilterHeaderIfNeeded();
        if (!LiveLogsToggle.IsOn && !force)
        {
            return;
        }

        var logStore = Services.Plugins.Logs;
        var version = logStore.Version;
        if (!force && version == _lastLogVersion)
        {
            return;
        }

        _lastLogVersion = version;
        var pluginId = (PluginLogPluginFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        var level = (PluginLogLevelFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        var entries = logStore.GetEntries(pluginId, level, PluginLogStore.DefaultSnapshotLimit);
        var rows = entries.Select(e => new PluginLogRowViewModel(e, ActualTheme)).ToList();
        PluginLogsList.ItemsSource = rows;
        PluginLogsList.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        PluginLogsEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PluginLogsEmptyText.Text = string.IsNullOrEmpty(pluginId) && string.IsNullOrEmpty(level)
            ? "No plugin logs yet. Enable Developer mode and a plugin that logs messages, then send a request."
            : "No plugin log entries match the current filters.";
    }

    private void ClearPluginLogs_Click(object sender, RoutedEventArgs e)
    {
        Services.Plugins.ClearLogs();
        RefreshPluginLogs(force: true);
        SaveStatusText.Text = "Plugin logs cleared.";
    }

    private void OpenPluginLogFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Services.Plugins.Logs.LogDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{Services.Plugins.Logs.LogDirectory}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Write("Opening the plugin log folder failed.", ex);
            SaveStatusText.Text = "Could not open the plugin log folder.";
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{Services.DataDirectory}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Write("Opening the data folder failed.", ex);
            SaveStatusText.Text = "Could not open the folder.";
        }
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        LoadFromSettings();
        SaveStatusText.Text = "Changes discarded.";
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || !_loaded)
        {
            return;
        }

        var portValue = PortBox.Value;
        if (double.IsNaN(portValue) || portValue < 1024 || portValue > 65535)
        {
            await ShowErrorAsync("Invalid port", "Port must be a number between 1024 and 65535.");
            return;
        }

        var port = (int)Math.Round(portValue);

        var wantStartWithWindows = StartWithWindowsToggle.IsOn;
        var startWithWindowsEnabled = wantStartWithWindows;
        StartupTaskStatus? startupStatus = null;
        if (PackagingInfo.IsPackaged)
        {
            startupStatus = await StartupTaskService.SetEnabledAsync(wantStartWithWindows);
            startWithWindowsEnabled = startupStatus.IsEnabled;
            ApplyStartupTaskStatus(startupStatus);
        }
        else
        {
            try
            {
                AutoStartManager.Apply(wantStartWithWindows);
            }
            catch (Exception ex)
            {
                StartWithWindowsToggle.IsOn = AutoStartManager.IsEnabled();
                await ShowErrorAsync("Could not update Windows startup", $"The sign-in entry could not be changed: {ex.Message}");
                return;
            }
        }

        var before = Services.Settings.Current;
        var portChanged = before.Port != port;

        try
        {
            Services.Settings.Update(s =>
            {
                s.Port = port;
                s.StartRouterOnLaunch = StartOnLaunchToggle.IsOn;
                s.StartWithWindows = startWithWindowsEnabled;
                s.DeveloperMode = DeveloperModeToggle.IsOn;
            });
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not save settings", ex.Message);
            return;
        }

        _saving = true;
        SaveButton.IsEnabled = false;
        DiscardButtonState(false);
        SaveStatusText.Text = "Saving…";

        try
        {
            if (portChanged && Services.Router.IsRunning)
            {
                SaveStatusText.Text = $"Restarting router on port {port}…";
                var restarted = await Services.Router.RestartAsync();
                if (!restarted)
                {
                    SaveStatusText.Text = "Saved, but the router could not restart.";
                    await ShowErrorAsync(
                        "Router could not restart",
                        (Services.Router.Status.Error ?? "The local endpoint could not be started on the new port.") +
                        "\n\nYour settings were saved. Choose another port, or free that port and start the router again.");
                }
                else
                {
                    SaveStatusText.Text = $"Saved · router restarted on port {port}.";
                    App.Current.MainWindow?.ShowToast($"Settings saved · router now on port {port}");
                }
            }
            else
            {
                if (portChanged)
                {
                    Services.Router.RefreshStoppedStatus();
                }

                SaveStatusText.Text = "Saved.";
                App.Current.MainWindow?.ShowToast("Settings saved");
            }

            if (startWithWindowsEnabled != wantStartWithWindows)
            {
                var note = startupStatus?.StatusNote ?? "Windows did not enable the startup task.";
                SaveStatusText.Text = "Settings saved, but Start with Windows is still off.";
                await ShowErrorAsync("Start with Windows", note);
            }
        }
        finally
        {
            _saving = false;
            SaveButton.IsEnabled = true;
            DiscardButtonState(true);
        }
    }

    private void DiscardButtonState(bool enabled) => DiscardButton.IsEnabled = enabled;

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
