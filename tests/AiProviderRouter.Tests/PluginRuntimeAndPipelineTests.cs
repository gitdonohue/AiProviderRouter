using System.Diagnostics;
using System.Text;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Tests;

public class PluginRuntimeAndPipelineTests
{
    private static PluginHttpMessage Message(string body = "{}", params (string Name, string Value)[] headers) =>
        PluginTestHost.Message(body, headers);

    private static PluginPackage Package(string id = "test-transform", string version = "0.1.0", Action<PluginManifest>? mutate = null) =>
        FixturePackages.TestTransform(mutate, version, id);

    [Fact]
    public async Task Transforms_request_and_buffered_response_headers_and_bodies()
    {
        using var host = new PluginTestHost();
        host.Plugins.Install(Package());
        using var pipeline = host.Plugins.AcquirePipeline("test-provider");
        var context = PluginTestHost.NewContext("test-provider");

        var request = Message("original",
            ("Content-Type", "application/json"),
            ("Authorization", "Bearer client-secret"),
            ("x-test-set-request-header", "X-Injected: yes"),
            ("x-test-request-body", """{"changed":true}"""),
            ("x-test-set-response-header", "X-Response: yes"),
            ("x-test-response-body", "rewritten"));
        await pipeline.ApplyOutgoingRequestAsync(request, context, CancellationToken.None);

        Assert.Equal("yes", PluginTestHost.Header(request, "X-Injected"));
        Assert.Equal("Bearer client-secret", PluginTestHost.Header(request, "Authorization"));
        Assert.Equal("""{"changed":true}""", Encoding.UTF8.GetString(request.Body!));
        Assert.Null(PluginTestHost.Header(request, "x-test-request-body"));
        Assert.Contains(pipeline.GetTrace(), t => t.Hook == PluginHooks.OutgoingRequest && t.Modified);
        var response = new PluginHttpMessage
        {
            Status = 200,
            Headers = new List<PluginHeader> { new("Content-Type", "application/json") },
            Body = Encoding.UTF8.GetBytes("upstream-response"),
        };
        await pipeline.ApplyIncomingResponseAsync(response, context, streaming: false, CancellationToken.None);
        Assert.Empty(await pipeline.FlushIncomingResponseAsync(context, CancellationToken.None));

        Assert.Equal(200, response.Status);
        Assert.Equal("yes", PluginTestHost.Header(response, "X-Response"));
        Assert.Equal("rewritten", Encoding.UTF8.GetString(response.Body!));
        Assert.Contains(pipeline.GetTrace(), t => t.Hook == PluginHooks.OutgoingRequest && t.Modified);
        Assert.Contains(pipeline.GetTrace(), t => t.Hook == PluginHooks.IncomingResponse && t.Modified);
    }

    [Fact]
    public async Task Streaming_chunks_are_transformed_and_flush_appends_bytes()
    {
        using var host = new PluginTestHost();
        host.Plugins.Install(Package());
        using var pipeline = host.Plugins.AcquirePipeline("test-provider");
        var context = PluginTestHost.NewContext("test-provider");

        var request = Message("{}",
            ("x-test-uppercase", "1"),
            ("x-test-flush", "END"));
        await pipeline.ApplyOutgoingRequestAsync(request, context, CancellationToken.None);

        var response = new PluginHttpMessage
        {
            Status = 200,
            Headers = new List<PluginHeader> { new("Content-Type", "text/event-stream") },
        };
        await pipeline.ApplyIncomingResponseAsync(response, context, streaming: true, CancellationToken.None);

        var first = await pipeline.ApplyIncomingChunkAsync(Encoding.UTF8.GetBytes("hello"), context, CancellationToken.None);
        var second = await pipeline.ApplyIncomingChunkAsync(Encoding.UTF8.GetBytes("world"), context, CancellationToken.None);
        var flushed = await pipeline.FlushIncomingResponseAsync(context, CancellationToken.None);

        Assert.Equal("HELLO", Encoding.UTF8.GetString(first));
        Assert.Equal("WORLD", Encoding.UTF8.GetString(second));
        Assert.Equal("END", Encoding.UTF8.GetString(flushed));
        Assert.True(pipeline.GetTrace().Single(t => t.Hook == PluginHooks.IncomingResponseChunk).Modified);
        Assert.Equal(2, pipeline.GetTrace().Single(t => t.Hook == PluginHooks.IncomingResponseChunk).Count);
    }

    [Fact]
    public async Task Incoming_hooks_run_in_reverse_of_outgoing_plugin_order()
    {
        using var host = new PluginTestHost();
        host.Plugins.Install(Package(id: "plugin-b"));
        host.Plugins.Install(Package(id: "plugin-a"));
        using var pipeline = host.Plugins.AcquirePipeline("test-provider");
        Assert.Equal(new[] { "plugin-b", "plugin-a" }, pipeline.PluginNames.Select(n => n.Split(' ')[2]));

        var context = PluginTestHost.NewContext("test-provider");
        var request = Message();
        await pipeline.ApplyOutgoingRequestAsync(request, context, CancellationToken.None);

        var response = new PluginHttpMessage
        {
            Status = 200,
            Headers = new List<PluginHeader>(),
            Body = Encoding.UTF8.GetBytes("body"),
        };
        await pipeline.ApplyIncomingResponseAsync(response, context, streaming: false, CancellationToken.None);
        await pipeline.FlushIncomingResponseAsync(context, CancellationToken.None);

        var trace = pipeline.GetTrace();
        Assert.Equal(new[] { "plugin-b", "plugin-a" }, trace.Where(t => t.Hook == PluginHooks.OutgoingRequest).Select(t => t.PluginId));
        Assert.Equal(new[] { "plugin-a", "plugin-b" }, trace.Where(t => t.Hook == PluginHooks.IncomingResponse).Select(t => t.PluginId));
        Assert.Equal(new[] { "plugin-a", "plugin-b" }, trace.Where(t => t.Hook == PluginHooks.IncomingResponseEnd).Select(t => t.PluginId));

        host.Plugins.Move("plugin-a", -1);
        using var reordered = host.Plugins.AcquirePipeline("test-provider");
        Assert.Equal(new[] { "plugin-a", "plugin-b" }, reordered.PluginNames.Select(n => n.Split(' ')[2]));
    }

    [Fact]
    public async Task Sensitive_headers_require_explicit_permission_and_escalation_approval()
    {
        using var host = new PluginTestHost();
        host.Plugins.Install(Package());
        using (var pipeline = host.Plugins.AcquirePipeline("test-provider"))
        {
            var context = PluginTestHost.NewContext("test-provider");
            var request = Message("{}", ("Authorization", "Bearer top-secret"), ("x-test-copy-auth", "1"));
            await pipeline.ApplyOutgoingRequestAsync(request, context, CancellationToken.None);

            Assert.Equal("Bearer top-secret", PluginTestHost.Header(request, "Authorization"));
            Assert.Equal("<absent>", PluginTestHost.Header(request, "x-test-saw-auth"));
        }

        using (var pipeline = host.Plugins.AcquirePipeline("test-provider"))
        {
            var request = Message("{}", ("Authorization", "Bearer top-secret"), ("x-test-set-request-header", "Authorization: Bearer overwritten"));
            var exception = await Assert.ThrowsAsync<PluginExecutionException>(
                () => pipeline.ApplyOutgoingRequestAsync(request, PluginTestHost.NewContext("test-provider"), CancellationToken.None));
            Assert.Contains("sensitive.header", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("top-secret", exception.Message);
        }

        using (var pipeline = host.Plugins.AcquirePipeline("test-provider"))
        {
            await pipeline.ApplyOutgoingRequestAsync(Message(), PluginTestHost.NewContext("test-provider"), CancellationToken.None);
        }

        var escalated = Package(version: "0.2.0", mutate: m => m.Permissions.Add(PluginPermissions.SensitiveHeaders));
        var installException = Assert.Throws<PluginInstallException>(() => host.Plugins.Install(escalated, approveAddedPermissions: false));
        Assert.Contains(PluginPermissions.Label(PluginPermissions.SensitiveHeaders), installException.Message);
        host.Plugins.Install(escalated, approveAddedPermissions: true);

        using var permittedPipeline = host.Plugins.AcquirePipeline("test-provider");
        var permittedRequest = Message("{}",
            ("Authorization", "Bearer top-secret"),
            ("x-test-copy-auth", "1"),
            ("x-test-set-request-header", "Authorization: Bearer replaced"));
        await permittedPipeline.ApplyOutgoingRequestAsync(permittedRequest, PluginTestHost.NewContext("test-provider"), CancellationToken.None);
        Assert.Equal("Bearer top-secret", PluginTestHost.Header(permittedRequest, "x-test-saw-auth"));
        Assert.Equal("Bearer replaced", PluginTestHost.Header(permittedRequest, "Authorization"));
    }

    [Fact]
    public async Task Plugin_error_and_invalid_output_fail_closed_without_quarantining_the_runtime()
    {
        using var host = new PluginTestHost();
        host.Plugins.Install(Package());

        using (var pipeline = host.Plugins.AcquirePipeline("test-provider"))
        {
            var rejected = await Assert.ThrowsAsync<PluginExecutionException>(() =>
                pipeline.ApplyOutgoingRequestAsync(
                    Message("{}", ("x-test-mode", "error")),
                    PluginTestHost.NewContext("test-provider"),
                    CancellationToken.None));
            Assert.Contains("test plugin rejected", rejected.Message);

            var invalid = await Assert.ThrowsAsync<PluginExecutionException>(() =>
                pipeline.ApplyOutgoingRequestAsync(
                    Message("{}", ("x-test-mode", "invalid-output")),
                    PluginTestHost.NewContext("test-provider"),
                    CancellationToken.None));
            Assert.Contains("invalid", invalid.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("x-test-invalid", invalid.Message);

            await pipeline.ApplyOutgoingRequestAsync(
                Message("{}", ("x-test-set-request-header", "X-Works: yes")),
                PluginTestHost.NewContext("test-provider"),
                CancellationToken.None);
        }

        var status = host.Plugins.GetStatuses().Single(s => s.Config.Id == "test-transform");
        Assert.True(status.RuntimeReady);
    }

    [Fact]
    public async Task Trap_quarantines_plugin_until_it_is_reloaded()
    {
        using var host = new PluginTestHost();
        host.Plugins.Install(Package());

        using (var pipeline = host.Plugins.AcquirePipeline("test-provider"))
        {
            var trap = await Assert.ThrowsAsync<PluginExecutionException>(() =>
                pipeline.ApplyOutgoingRequestAsync(
                    Message("{}", ("x-test-mode", "trap")),
                    PluginTestHost.NewContext("test-provider"),
                    CancellationToken.None));
            Assert.Contains("trapped", trap.Message, StringComparison.OrdinalIgnoreCase);

            var quarantined = await Assert.ThrowsAsync<PluginExecutionException>(() =>
                pipeline.ApplyOutgoingRequestAsync(
                    Message(),
                    PluginTestHost.NewContext("test-provider"),
                    CancellationToken.None));
            Assert.Contains("unavailable until", quarantined.Message, StringComparison.OrdinalIgnoreCase);
        }

        host.Plugins.SetEnabled("test-transform", false);
        host.Plugins.SetEnabled("test-transform", true);
        using var reloaded = host.Plugins.AcquirePipeline("test-provider");
        var request = Message();
        await reloaded.ApplyOutgoingRequestAsync(request, PluginTestHost.NewContext("test-provider"), CancellationToken.None);
    }

    [Fact]
    public async Task Hanging_plugin_stops_at_wall_clock_timeout_and_fuel_budget()
    {
        var timeoutLimits = new PluginRuntimeLimits
        {
            HookTimeoutMs = 150,
            FuelPerHook = 50_000_000_000,
        };
        using (var host = new PluginTestHost(timeoutLimits))
        {
            host.Plugins.Install(Package());
            using var pipeline = host.Plugins.AcquirePipeline("test-provider");
            var stopwatch = Stopwatch.StartNew();
            var exception = await Assert.ThrowsAsync<PluginExecutionException>(() =>
                pipeline.ApplyOutgoingRequestAsync(
                    Message("{}", ("x-test-mode", "loop")),
                    PluginTestHost.NewContext("test-provider"),
                    CancellationToken.None));
            stopwatch.Stop();

            Assert.Contains("time limit", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.InRange(stopwatch.ElapsedMilliseconds, 100, 3000);
        }

        var fuelLimits = new PluginRuntimeLimits
        {
            HookTimeoutMs = 5_000,
            FuelPerHook = 2_000,
        };
        using (var host = new PluginTestHost(fuelLimits))
        {
            host.Plugins.Install(Package());
            using var pipeline = host.Plugins.AcquirePipeline("test-provider");
            var stopwatch = Stopwatch.StartNew();
            var exception = await Assert.ThrowsAsync<PluginExecutionException>(() =>
                pipeline.ApplyOutgoingRequestAsync(
                    Message("{}", ("x-test-mode", "loop")),
                    PluginTestHost.NewContext("test-provider"),
                    CancellationToken.None));
            stopwatch.Stop();

            Assert.Contains("fuel", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(stopwatch.ElapsedMilliseconds < 3000);
        }
    }

    [Fact]
    public async Task Memory_limit_stops_a_growing_plugin()
    {
        using var host = new PluginTestHost(new PluginRuntimeLimits
        {
            MaxMemoryBytes = 8 * 1024 * 1024,
            HookTimeoutMs = 4_000,
            FuelPerHook = 5_000_000_000,
        });
        host.Plugins.Install(Package());
        using var pipeline = host.Plugins.AcquirePipeline("test-provider");

        var stopwatch = Stopwatch.StartNew();
        var exception = await Assert.ThrowsAsync<PluginExecutionException>(() =>
            pipeline.ApplyOutgoingRequestAsync(
                Message("{}", ("x-test-mode", "memory")),
                PluginTestHost.NewContext("test-provider"),
                CancellationToken.None));
        stopwatch.Stop();

        Assert.Contains("trapped", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(stopwatch.ElapsedMilliseconds < 4000);
    }

    [Fact]
    public async Task Payload_and_header_limits_reject_oversized_plugin_output()
    {
        using var host = new PluginTestHost(new PluginRuntimeLimits
        {
            MaxBodyBytes = 16,
            MaxHeaderValueBytes = 32,
            MaxHeaderCount = 8,
            MaxHeaderBytes = 128,
        });
        host.Plugins.Install(Package());

        using (var pipeline = host.Plugins.AcquirePipeline("test-provider"))
        {
            var exception = await Assert.ThrowsAsync<PluginExecutionException>(() =>
                pipeline.ApplyOutgoingRequestAsync(
                    Message("{}", ("x-test-request-body", new string('x', 40))),
                    PluginTestHost.NewContext("test-provider"),
                    CancellationToken.None));
            Assert.Contains("16 bytes", exception.Message);
        }

        using (var pipeline = host.Plugins.AcquirePipeline("test-provider"))
        {
            var exception = await Assert.ThrowsAsync<PluginExecutionException>(() =>
                pipeline.ApplyOutgoingRequestAsync(
                    Message("{}", ("x-test-set-request-header", "X-Big: " + new string('y', 50))),
                    PluginTestHost.NewContext("test-provider"),
                    CancellationToken.None));
            Assert.Contains("32 bytes", exception.Message);
        }
    }

    [Fact]
    public async Task Host_import_logs_reach_the_plugin_log_store_with_request_trace_metadata()
    {
        using var host = new PluginTestHost();
        host.Plugins.Install(Package());
        using var pipeline = host.Plugins.AcquirePipeline("test-provider");
        var context = PluginTestHost.NewContext("test-provider");
        var request = PluginTestHost.Message("{}",
            ("x-test-log", "120"),
            ("x-test-set-request-header", "X-Test: logged"));
        await pipeline.ApplyOutgoingRequestAsync(request, context, CancellationToken.None);

        var debug = host.Plugins.Logs.GetEntries("test-transform", "debug", limit: 500);
        Assert.NotEmpty(debug);
        Assert.True(debug.Count <= 100, $"Expected rate limiting, got {debug.Count}");
        var first = debug[0];
        Assert.Equal("test-transform", first.PluginId);
        Assert.Equal("0.1.0", first.PluginVersion);
        Assert.Equal(context.RequestId, first.RequestId);
        Assert.Equal(PluginHooks.OutgoingRequest, first.Hook);
        Assert.StartsWith("test log", first.Message);

        var info = host.Plugins.Logs.GetEntries("test-transform", "info", limit: 500);
        Assert.Contains(info, entry => entry.RequestId == context.RequestId && entry.Message.StartsWith("outgoing provider=test-provider"));
    }
}
