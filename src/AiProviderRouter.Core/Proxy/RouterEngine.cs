using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Metrics;
using AiProviderRouter.Core.Models;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Core.Proxy;

/// <summary>
/// Owns the current RouterServer instance and serializes start/stop/restart operations.
/// Errors are turned into a stopped status with a user-readable message instead of throwing.
/// </summary>
public sealed class RouterEngine : IAsyncDisposable
{
    private readonly SettingsStore _settings;
    private readonly MetricsStore _metrics;
    private readonly PluginManager _plugins;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _statusGate = new();
    private RouterServer? _server;
    private RouterStatus _status;

    public RouterEngine(SettingsStore settings, MetricsStore metrics, PluginManager plugins)
    {
        _settings = settings;
        _metrics = metrics;
        _plugins = plugins;
        _status = new RouterStatus(false, settings.Current.Port, null, null);
    }

    public RouterStatus Status
    {
        get
        {
            lock (_statusGate)
            {
                return _status;
            }
        }
    }

    public bool IsRunning => _server is not null;

    public event EventHandler? StatusChanged;

    public async Task<bool> StartAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await StartCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RestartAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            return await StartCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Refreshes the stopped status when the port changes while the router is not running.</summary>
    public void RefreshStoppedStatus()
    {
        if (_server is not null)
        {
            return;
        }

        SetStatus(new RouterStatus(false, _settings.Current.Port, null, null));
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task<bool> StartCoreAsync()
    {
        if (_server is not null)
        {
            return true;
        }

        var port = _settings.Current.Port;
        var server = new RouterServer(_settings, _metrics, _plugins);
        try
        {
            await server.StartAsync(port).ConfigureAwait(false);
            _server = server;
            SetStatus(new RouterStatus(true, port, null, DateTimeOffset.UtcNow));
            return true;
        }
        catch (Exception ex)
        {
            try { await server.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
            SetStatus(new RouterStatus(false, port, ex.Message, null));
            return false;
        }
    }

    private async Task StopCoreAsync()
    {
        var server = _server;
        _server = null;
        if (server is not null)
        {
            try { await server.StopAsync().ConfigureAwait(false); } catch { /* ignore */ }
        }

        SetStatus(new RouterStatus(false, _settings.Current.Port, null, null));
    }

    private void SetStatus(RouterStatus status)
    {
        lock (_statusGate)
        {
            _status = status;
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}
