using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Metrics;
using AiProviderRouter.Core.Plugins;
using AiProviderRouter.Core.Proxy;

namespace AiProviderRouter.App.Services;

/// <summary>Composition root shared by the window, pages and tray icon.</summary>
public sealed class AppServices : IAsyncDisposable
{
    private bool _disposed;

    public AppServices()
    {
        DataDirectory = RouterPaths.GetDataDirectory();
        RouterPaths.EnsureDirectory(DataDirectory);
        Settings = new SettingsStore(DataDirectory);
        Metrics = new MetricsStore(DataDirectory);
        Plugins = new PluginManager(Settings);
        PluginRegistries = new PluginRegistryService(Settings, Plugins);
        Router = new RouterEngine(Settings, Metrics, Plugins);
    }

    public string DataDirectory { get; }
    public SettingsStore Settings { get; }
    public MetricsStore Metrics { get; }
    public PluginManager Plugins { get; }
    public PluginRegistryService PluginRegistries { get; }
    public RouterEngine Router { get; }
    public TrayIcon? Tray { get; private set; }

    public string CurrentEndpointUrl
    {
        get
        {
            var status = Router.Status;
            var port = status.IsRunning ? status.Port : Settings.Current.Port;
            return $"http://127.0.0.1:{port}/v1";
        }
    }

    public void AttachTray(TrayIcon tray) => Tray = tray;

    public async Task InitializeRouterAsync()
    {
        if (Settings.Current.StartRouterOnLaunch)
        {
            await Router.StartAsync();
        }
        else
        {
            Router.RefreshStoppedStatus();
        }
    }

    public Task<PluginAutoUpdateResult> RunAutomaticPluginUpdatesAsync() =>
        PluginRegistries.RunAutoUpdatesAsync();

    public async Task<bool> SetRouterRunningAsync(bool shouldRun)
    {
        if (shouldRun)
        {
            return await Router.StartAsync();
        }

        await Router.StopAsync();
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            await Router.DisposeAsync();
        }
        finally
        {
            try
            {
                await Metrics.DisposeAsync();
            }
            finally
            {
                try
                {
                    PluginRegistries.Dispose();
                }
                finally
                {
                    Plugins.Dispose();
                }
            }
        }
    }
}
