using System.Diagnostics;
using AiProviderRouter.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AiProviderRouter.App.Views;

public sealed partial class SettingsPage : Page
{
    private bool _loaded;
    private bool _saving;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _loaded = true;
            LoadFromSettings();
        };
        Unloaded += (_, _) => _loaded = false;
    }

    private static AppServices Services => App.Current.Services;

    private void LoadFromSettings()
    {
        var settings = Services.Settings.Current;
        PortBox.Value = settings.Port;
        StartOnLaunchToggle.IsOn = settings.StartRouterOnLaunch;
        try
        {
            StartWithWindowsToggle.IsOn = AutoStartManager.IsEnabled();
        }
        catch
        {
            StartWithWindowsToggle.IsOn = settings.StartWithWindows;
        }

        SessionToggle.IsOn = settings.InjectSessionHeader;
        UserAgentToggle.IsOn = settings.OverrideUserAgent;
        UserAgentBox.Text = settings.UserAgent;
        UserAgentBox.IsEnabled = settings.OverrideUserAgent;
        StreamUsageToggle.IsOn = settings.InjectStreamUsageOption;
        DataFolderText.Text = Services.DataDirectory;
        SaveStatusText.Text = string.Empty;
    }

    private void UserAgentToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (UserAgentBox is not null)
        {
            UserAgentBox.IsEnabled = UserAgentToggle.IsOn;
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
        var userAgent = (UserAgentBox.Text ?? string.Empty).Trim();
        if (UserAgentToggle.IsOn && userAgent.Length == 0)
        {
            await ShowErrorAsync("Invalid User-Agent", "Enter a User-Agent value, or turn off the User-Agent override.");
            return;
        }

        if (userAgent.Contains('\n') || userAgent.Contains('\r') || userAgent.Length > 200)
        {
            await ShowErrorAsync("Invalid User-Agent", "User-Agent must be a single line of at most 200 characters.");
            return;
        }

        var wantStartWithWindows = StartWithWindowsToggle.IsOn;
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

        var before = Services.Settings.Current;
        var portChanged = before.Port != port;

        try
        {
            Services.Settings.Update(s =>
            {
                s.Port = port;
                s.StartRouterOnLaunch = StartOnLaunchToggle.IsOn;
                s.StartWithWindows = wantStartWithWindows;
                s.InjectSessionHeader = SessionToggle.IsOn;
                s.OverrideUserAgent = UserAgentToggle.IsOn;
                s.UserAgent = userAgent.Length > 0 ? userAgent : s.UserAgent;
                s.InjectStreamUsageOption = StreamUsageToggle.IsOn;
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
