using System.Runtime.InteropServices;
using AiProviderRouter.App.Services;
using AiProviderRouter.App.Views;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace AiProviderRouter.App;

public sealed partial class MainWindow : Window
{
    private const int SwRestore = 9;

    private bool _allowClose;
    private DispatcherQueueTimer? _toastTimer;

    public MainWindow()
    {
        InitializeComponent();

        var app = App.Current;
        var hwnd = WindowNative.GetWindowHandle(this);
        ConfigureWindow(hwnd);

        RootGrid.ActualThemeChanged += (_, _) => app.CurrentTheme = RootGrid.ActualTheme;
        app.CurrentTheme = RootGrid.ActualTheme;

        AppWindow.Closing += OnAppWindowClosing;
        app.Services.Router.StatusChanged += OnRouterStatusChanged;

        UpdateRouterStatus();
        NavView.SelectedItem = DashboardItem;
        if (ContentFrame.CurrentSourcePageType is null)
        {
            NavigateFrame("dashboard");
        }
    }

    public void ShowFromTray()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        AppWindow.Show();
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SwRestore);
        }

        Activate();
        SetForegroundWindow(hwnd);
    }

    /// <summary>Hides the window to the tray. Returns false when no tray icon is available.</summary>
    public bool HideToTray(bool silent = false, bool showBalloon = true)
    {
        var tray = App.Current.Tray;
        if (tray is null || !tray.IsAttached)
        {
            return false;
        }

        try
        {
            AppWindow.Hide();
            if (showBalloon)
            {
                tray.NotifyHiddenToTray();
            }

            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write("Hiding the window to the tray failed.", ex);
            return false;
        }
    }

    public void PrepareForExit()
    {
        _allowClose = true;
    }

    public void UpdateRouterStatus()
    {
        if (SidebarStatusText is null)
        {
            return;
        }

        var services = App.Current.Services;
        var status = services.Router.Status;
        var port = status.IsRunning ? status.Port : services.Settings.Current.Port;

        if (status.IsRunning)
        {
            SidebarStatusText.Text = "Router running";
            SidebarEndpointText.Text = $"127.0.0.1:{port}";
            ToolTipService.SetToolTip(SidebarEndpointText, services.CurrentEndpointUrl);
            StatusDot.Background = ThemeHelper.GetBrush("SuccessBrush");
            SidebarToggleButton.Content = "Stop router";
        }
        else
        {
            SidebarStatusText.Text = status.Error is null ? "Router stopped" : "Router needs attention";
            SidebarEndpointText.Text = status.Error is null ? $"127.0.0.1:{port} · stopped" : "Port unavailable";
            ToolTipService.SetToolTip(SidebarEndpointText, status.Error ?? $"The router is stopped. Click Start router to listen on 127.0.0.1:{port}.");
            StatusDot.Background = ThemeHelper.GetBrush(status.Error is null ? "TertiaryTextBrush" : "WarningBrush");
            SidebarToggleButton.Content = "Start router";
        }
    }

    public void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;

        if (_toastTimer is null)
        {
            _toastTimer = DispatcherQueue.CreateTimer();
            _toastTimer.Interval = TimeSpan.FromSeconds(2.8);
            _toastTimer.IsRepeating = false;
            _toastTimer.Tick += (_, _) => ToastBorder.Visibility = Visibility.Collapsed;
        }

        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void NavigateTo(string tag)
    {
        var item = ItemForTag(tag);
        if (item is not null && !ReferenceEquals(NavView.SelectedItem, item))
        {
            NavView.SelectedItem = item;
            return;
        }

        NavigateFrame(tag);
    }

    private static NavigationViewItem? ItemForTag(string tag) => tag switch
    {
        "dashboard" => App.Current.MainWindow?.DashboardItem,
        "providers" => App.Current.MainWindow?.ProvidersItem,
        "activity" => App.Current.MainWindow?.ActivityItem,
        "setup" => App.Current.MainWindow?.SetupItem,
        "settings" => App.Current.MainWindow?.SettingsItem,
        _ => null,
    };

    private static Type PageTypeFor(string tag) => tag switch
    {
        "providers" => typeof(ProvidersPage),
        "activity" => typeof(ActivityPage),
        "setup" => typeof(SetupPage),
        "settings" => typeof(SettingsPage),
        _ => typeof(DashboardPage),
    };

    private void NavigateFrame(string tag)
    {
        var pageType = PageTypeFor(tag);
        if (ContentFrame.CurrentSourcePageType != pageType)
        {
            ContentFrame.Navigate(pageType);
        }
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer?.Tag is string tag)
        {
            NavigateFrame(tag);
        }
    }

    private void ConfigureWindow(IntPtr hwnd)
    {
        try
        {
            AppWindow.Title = "AiProvider Router";
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(iconPath))
            {
                AppWindow.SetIcon(iconPath);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Setting the window icon failed.", ex);
        }

        try
        {
            var dpi = GetDpiForWindow(hwnd);
            var scale = dpi > 0 ? dpi / 96.0 : 1.0;
            var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = display.WorkArea;
            var width = (int)Math.Min(1270 * scale, work.Width - 32);
            var height = (int)Math.Min(850 * scale, work.Height - 32);
            var x = work.X + Math.Max(0, (work.Width - width) / 2);
            var y = work.Y + Math.Max(0, (work.Height - height) / 2);
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }
        catch (Exception ex)
        {
            AppLog.Write("Sizing the main window failed.", ex);
        }

        try
        {
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        }
        catch (Exception ex)
        {
            AppLog.Write("Mica backdrop is not available; using the default background.", ex);
        }

        try
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
        }
        catch (Exception ex)
        {
            AppLog.Write("Custom title bar initialization failed.", ex);
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose || App.Current.IsExiting)
        {
            return;
        }

        // Closing the window hides it to the tray; the router and tray keep running.
        if (HideToTray(silent: false, showBalloon: true))
        {
            args.Cancel = true;
        }
    }

    private void OnRouterStatusChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(UpdateRouterStatus);
    }

    private async void SidebarToggleButton_Click(object sender, RoutedEventArgs e)
    {
        var services = App.Current.Services;
        SidebarToggleButton.IsEnabled = false;
        try
        {
            if (services.Router.IsRunning)
            {
                SidebarToggleButton.Content = "Stopping…";
                await services.Router.StopAsync();
            }
            else
            {
                SidebarToggleButton.Content = "Starting…";
                var started = await services.Router.StartAsync();
                if (!started)
                {
                    await ShowMessageAsync(
                        "Router could not start",
                        services.Router.Status.Error ?? "The local endpoint could not be started.");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Toggling the router failed.", ex);
            await ShowMessageAsync("Router error", ex.Message);
        }
        finally
        {
            SidebarToggleButton.IsEnabled = true;
            UpdateRouterStatus();
        }
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        await dialog.ShowAsync();
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
