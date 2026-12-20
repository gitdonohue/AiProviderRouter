using AiProviderRouter.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AiProviderRouter.App;

public partial class App : Application
{
    private const string MutexName = @"Local\AiProviderRouter.SingleInstance";

    private Mutex? _instanceMutex;
    private DispatcherQueue? _dispatcher;
    private bool _ownsMutex;
    private bool _isExiting;

    public App()
    {
        InitializeComponent();
        Services = new AppServices();
        UnhandledException += OnUnhandledException;
    }

    public static new App Current => (App)Application.Current;

    public AppServices Services { get; }
    public MainWindow? MainWindow { get; private set; }
    public TrayIcon? Tray { get; private set; }
    public ElementTheme CurrentTheme { get; set; } = ElementTheme.Dark;
    public bool IsExiting => _isExiting;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            // Another instance is already running: ask it to bring its window to the front and exit.
            TrayIcon.BroadcastShowRequest();
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Exit();
            return;
        }

        _ownsMutex = true;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        var startMinimized = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase))
            || StartupTaskService.IsLaunchedByStartupTask();

        MainWindow = new MainWindow();

        try
        {
            var assets = Path.Combine(AppContext.BaseDirectory, "Assets");
            var tray = new TrayIcon(
                Path.Combine(assets, "AppIcon.ico"),
                Path.Combine(assets, "AppIconStopped.ico"));
            Tray = tray;
            Services.AttachTray(tray);

            tray.ShowRequested = () => MainWindow?.ShowFromTray();
            tray.ToggleRouterRequested = () => _ = ToggleRouterFromTrayAsync();
            tray.CopyEndpointRequested = CopyEndpointFromTray;
            tray.OpenDataFolderRequested = OpenDataFolder;
            tray.ExitRequested = () => _ = ExitApplicationAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("Tray icon initialization failed.", ex);
        }

        Services.Router.StatusChanged += OnRouterStatusChanged;
        Services.Settings.Changed += OnSettingsChanged;

        if (startMinimized)
        {
            MainWindow.Activate();
            MainWindow.HideToTray(silent: true, showBalloon: false);
        }
        else
        {
            MainWindow.Activate();
        }

        UpdateTrayState();
        _ = InitializeRouterAsync();
        _ = InitializePluginsAsync();
    }

    public async Task ExitApplicationAsync()
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;

        try
        {
            Tray?.Dispose();
            Tray = null;
            MainWindow?.PrepareForExit();
            MainWindow?.HideToTray(silent: true, showBalloon: false);
            await Services.DisposeAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("Exit cleanup failed.", ex);
        }
        finally
        {
            try
            {
                MainWindow?.Close();
            }
            catch (Exception ex)
            {
                AppLog.Write("Closing the main window failed.", ex);
            }

            if (_ownsMutex)
            {
                try
                {
                    _instanceMutex?.ReleaseMutex();
                }
                catch
                {
                    // best effort
                }
            }

            _instanceMutex?.Dispose();
            _instanceMutex = null;
            Exit();
        }
    }

    private async Task InitializeRouterAsync()
    {
        try
        {
            await Services.InitializeRouterAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("Router initialization failed.", ex);
        }

        _dispatcher?.TryEnqueue(UpdateTrayState);
    }

    private async Task InitializePluginsAsync()
    {
        try
        {
            var result = await Services.RunAutomaticPluginUpdatesAsync();
            if (result.Updated.Count > 0)
            {
                var message = result.Updated.Count == 1
                    ? $"{result.Updated[0].PluginId} updated to {result.Updated[0].ToVersion}"
                    : $"{result.Updated.Count} plugins updated";
                _dispatcher?.TryEnqueue(() => MainWindow?.ShowToast(message));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Automatic plugin update check failed.", ex);
        }
    }

    private async Task ToggleRouterFromTrayAsync()
    {
        if (_isExiting)
        {
            return;
        }

        try
        {
            if (Services.Router.IsRunning)
            {
                await Services.Router.StopAsync();
            }
            else
            {
                var started = await Services.Router.StartAsync();
                if (!started)
                {
                    Tray?.ShowBalloon("Router could not start", Services.Router.Status.Error ?? "Unknown error");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Toggling the router from the tray failed.", ex);
        }
    }

    private void CopyEndpointFromTray()
    {
        var url = Services.CurrentEndpointUrl;
        if (ClipboardHelper.TrySetText(url))
        {
            Tray?.ShowBalloon("Endpoint copied", url);
        }
        else
        {
            AppLog.Write("Copying the endpoint URL from the tray failed.");
        }
    }

    private void OpenDataFolder()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{Services.DataDirectory}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Write("Opening the data folder failed.", ex);
        }
    }

    private void OnRouterStatusChanged(object? sender, EventArgs e) => _dispatcher?.TryEnqueue(UpdateTrayState);

    private void OnSettingsChanged(object? sender, EventArgs e) => _dispatcher?.TryEnqueue(UpdateTrayState);

    private void UpdateTrayState()
    {
        if (Tray is null)
        {
            return;
        }

        var status = Services.Router.Status;
        var settings = Services.Settings.Current;
        var port = status.IsRunning ? status.Port : settings.Port;
        Tray.SetRouterState(status.IsRunning, port, settings.GetActiveProvider()?.Name ?? "No provider");
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        AppLog.Write("Unhandled UI exception.", e.Exception);

        // This is a tray daemon first: keep the router and tray icon alive even if a UI
        // interaction fails, and surface the problem as a toast when possible.
        e.Handled = true;
        try
        {
            MainWindow?.ShowToast("Something went wrong — details were written to the app log");
        }
        catch
        {
            // best effort
        }
    }
}
