using System.Net;
using System.Net.Sockets;
using AiProviderRouter.Core.Configuration;
using AiProviderRouter.Core.Metrics;
using AiProviderRouter.Core.Plugins;
using AiProviderRouter.Core.Proxy;

namespace AiProviderRouter.Tests;

public class RouterEngineTests
{
    [Fact]
    public async Task Engine_starts_restarts_stops_and_reports_port_conflicts()
    {
        using var temp = new TempDirectory();
        var settings = new SettingsStore(temp.Path);
        var metrics = new MetricsStore(temp.Path);
        using var plugins = new PluginManager(settings);
        await using var engine = new RouterEngine(settings, metrics, plugins);

        var statusChanges = 0;
        engine.StatusChanged += (_, _) => Interlocked.Increment(ref statusChanges);

        var freePort = TestPorts.GetFreePort();
        settings.Update(s => s.Port = freePort);
        Assert.True(await engine.StartAsync());
        Assert.True(engine.IsRunning);
        Assert.True(engine.Status.IsRunning);
        Assert.Equal(freePort, engine.Status.Port);
        Assert.Null(engine.Status.Error);
        Assert.True(engine.Status.StartedAtUtc.HasValue);

        using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
        {
            var health = await client.GetAsync($"http://127.0.0.1:{freePort}/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        // Second start is a no-op.
        Assert.True(await engine.StartAsync());

        var secondPort = TestPorts.GetFreePort();
        settings.Update(s => s.Port = secondPort);
        Assert.True(await engine.RestartAsync());
        Assert.Equal(secondPort, engine.Status.Port);

        using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
        {
            var oldPortRefused = false;
            try
            {
                await client.GetAsync($"http://127.0.0.1:{freePort}/health");
            }
            catch (HttpRequestException)
            {
                oldPortRefused = true;
            }

            Assert.True(oldPortRefused, "The old port should not respond after a restart.");
        }

        await engine.StopAsync();
        Assert.False(engine.IsRunning);
        Assert.False(engine.Status.IsRunning);
        Assert.Null(engine.Status.Error);

        // Occupy a port and verify a friendly conflict message.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var occupiedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            settings.Update(s => s.Port = occupiedPort);
            Assert.False(await engine.StartAsync());
            Assert.False(engine.Status.IsRunning);
            Assert.NotNull(engine.Status.Error);
            Assert.Contains("already in use", engine.Status.Error!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(occupiedPort, engine.Status.Port);
        }
        finally
        {
            listener.Stop();
        }

        Assert.True(await engine.StartAsync());
        Assert.True(engine.IsRunning);
        await engine.StopAsync();
        await metrics.DisposeAsync();
        Assert.True(statusChanges >= 6);
    }
}
