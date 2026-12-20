using System.Net;
using System.Net.Sockets;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Metrics;
using AiProviderRouter.Core.Plugins;
using AiProviderRouter.Core.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AiProviderRouter.Core.Proxy;

public sealed class RouterStartException : Exception
{
    public RouterStartException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// One running instance of the local HTTP endpoint, backed by Kestrel on 127.0.0.1 only.
/// </summary>
public sealed class RouterServer : IAsyncDisposable
{
    public static readonly string[] AllHttpMethods = { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" };

    private readonly SettingsStore _settings;
    private readonly MetricsStore _metrics;
    private readonly PluginManager _plugins;
    private readonly object _gate = new();
    private WebApplication? _app;
    private HttpClient? _http;
    private DateTimeOffset _startedAtUtc;

    public RouterServer(SettingsStore settings, MetricsStore metrics, PluginManager plugins)
    {
        _settings = settings;
        _metrics = metrics;
        _plugins = plugins;
    }

    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/v1";

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _app is not null;
            }
        }
    }

    public async Task StartAsync(int port, CancellationToken cancellationToken = default)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535.");
        }

        lock (_gate)
        {
            if (_app is not null)
            {
                throw new InvalidOperationException("The router server is already running.");
            }
        }

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = "AiProviderRouter",
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 256L * 1024 * 1024;
            options.Listen(IPAddress.Loopback, port);
        });

        var app = builder.Build();
        var http = CreateHttpClient();
        var handler = new RouterRequestHandler(_settings, _metrics, http, _plugins);
        var version = typeof(RouterServer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        var startedAt = DateTimeOffset.UtcNow;

        app.MapGet("/health", (HttpContext context) =>
        {
            var settings = _settings.Current;
            var active = settings.GetActiveProvider();
            var payload = new
            {
                status = "ok",
                service = "AiProviderRouter",
                version,
                port,
                endpoint = $"http://127.0.0.1:{port}/v1",
                activeProviderId = active?.Id ?? string.Empty,
                activeProvider = active?.Name ?? "No provider configured",
                upstreamBaseUrl = active?.BaseUrl ?? string.Empty,
                uptimeSeconds = Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds, 1),
            };
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(payload);
        });

        app.MapGet("/", (HttpContext context) =>
        {
            var settings = _settings.Current;
            var active = settings.GetActiveProvider();
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new
            {
                service = "AiProviderRouter",
                status = "running",
                version,
                endpoint = $"http://127.0.0.1:{port}/v1",
                health = "/health",
                activeProviderId = active?.Id ?? string.Empty,
                activeProvider = active?.Name ?? "No provider configured",
            });
        });

        app.MapMethods("/{**path}", AllHttpMethods, handler.HandleAsync);

        try
        {
            await app.StartAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or SocketException or Microsoft.AspNetCore.Connections.AddressInUseException or InvalidOperationException)
        {
            http.Dispose();
            try { await app.DisposeAsync(); } catch { /* ignore */ }
            throw new RouterStartException(ExplainStartFailure(port, ex), ex);
        }

        lock (_gate)
        {
            _app = app;
            _http = http;
            _startedAtUtc = startedAt;
            Port = port;
        }
    }

    public async Task StopAsync(TimeSpan? timeout = null)
    {
        WebApplication? app;
        HttpClient? http;
        lock (_gate)
        {
            app = _app;
            http = _http;
            _app = null;
            _http = null;
        }

        if (app is null)
        {
            http?.Dispose();
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(3));
            await app.StopAsync(cts.Token);
        }
        catch
        {
            // Forced disposal below always releases the port.
        }

        try { await app.DisposeAsync(); } catch { /* ignore */ }
        http?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private static HttpClient CreateHttpClient()
    {
        var sockets = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        return new HttpClient(sockets, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    private static string ExplainStartFailure(int port, Exception ex)
    {
        if (ex is Microsoft.AspNetCore.Connections.AddressInUseException ||
            ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ||
            ex.InnerException is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ||
            ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("only one usage of each socket address", StringComparison.OrdinalIgnoreCase))
        {
            return $"Port {port} is already in use. Choose a different port in Settings.";
        }

        if (ex is SocketException { SocketErrorCode: SocketError.AccessDenied } ||
            ex.InnerException is SocketException { SocketErrorCode: SocketError.AccessDenied })
        {
            return $"Port {port} cannot be bound on 127.0.0.1 (access denied). Choose a different port.";
        }

        return $"Could not start the local router on 127.0.0.1:{port}: {ex.Message}";
    }
}
