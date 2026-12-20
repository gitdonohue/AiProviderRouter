using System.Text;
using System.Text.Json;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Tests;

public class HeaderInjectionPluginTests
{
    private const string DefaultUserAgent = "AiProviderRouter/1.0 (Visual Studio Copilot)";
    private const string ChatStreamingBody = """{"model":"glm-5.3","stream":true,"messages":[{"role":"user","content":"hi"}]}""";

    private sealed record SendResult(
        PluginHttpMessage Message,
        PluginAnnotations Annotations,
        IReadOnlyList<PluginInvocationRecord> Trace,
        IReadOnlyList<string> PluginNames,
        string RequestId);

    private static async Task<SendResult> SendAsync(
        PluginTestHost host,
        string path,
        string? json,
        string provider = "custom-provider",
        string method = "POST",
        params (string Name, string Value)[] headers)
    {
        using var pipeline = host.Plugins.AcquirePipeline(provider);
        var context = new RequestContext
        {
            RequestId = Guid.NewGuid().ToString("N")[..12],
            ProviderId = provider,
            Method = method,
            Path = path,
            Hook = PluginHooks.OutgoingRequest,
        };
        var message = PluginTestHost.Message(json, headers);
        await pipeline.ApplyOutgoingRequestAsync(message, context, CancellationToken.None);
        return new SendResult(
            message,
            new PluginAnnotations
            {
                SessionId = pipeline.Annotations.SessionId,
                SessionSource = pipeline.Annotations.SessionSource,
                SessionInjected = pipeline.Annotations.SessionInjected,
                BodyModified = pipeline.Annotations.BodyModified,
            },
            pipeline.GetTrace(),
            pipeline.PluginNames.ToList(),
            context.RequestId);
    }

    private static string BodyText(PluginHttpMessage message) =>
        message.Body is null ? string.Empty : Encoding.UTF8.GetString(message.Body);

    [Fact]
    public async Task Defaults_override_user_agent_inject_stream_usage_and_log_the_change()
    {
        using var host = new PluginTestHost(seedHeaderInjection: true);

        var result = await SendAsync(
            host,
            "chat/completions",
            ChatStreamingBody,
            headers: new[] { ("User-Agent", "ClientSdk/1.0") });

        Assert.Equal(new[] { "Header injection 0.1.0" }, result.PluginNames);
        Assert.Equal(DefaultUserAgent, PluginTestHost.Header(result.Message, "User-Agent"));
        using var document = JsonDocument.Parse(result.Message.Body!);
        var root = document.RootElement;
        Assert.True(root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.Equal("glm-5.3", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal("hi", root.GetProperty("messages")[0].GetProperty("content").GetString());

        var invocation = Assert.Single(result.Trace, item => item.PluginId == PluginManager.HeaderInjectionPluginId);
        Assert.Equal(PluginHooks.OutgoingRequest, invocation.Hook);
        Assert.True(invocation.Modified);

        var log = Assert.Single(host.Plugins.Logs.GetEntries(PluginManager.HeaderInjectionPluginId, "debug"));
        Assert.Equal(result.RequestId, log.RequestId);
        Assert.Equal(PluginHooks.OutgoingRequest, log.Hook);
        Assert.Equal("adjusted outgoing request (user-agent, stream usage)", log.Message);
    }

    [Theory]
    [InlineData("""{"model":"m","stream":true,"messages":[]}""", "chat/completions", true)]
    [InlineData("""{"model":"m","stream":true,"stream_options":{"foo":"bar"},"messages":[]}""", "chat/completions", true)]
    [InlineData("""{"model":"m","stream":true,"stream_options":{"include_usage":false},"messages":[]}""", "chat/completions", false)]
    [InlineData("""{"model":"m","stream":false,"messages":[]}""", "chat/completions", false)]
    [InlineData("""{"model":"m","messages":[]}""", "chat/completions", false)]
    [InlineData("""{"model":"m","stream":true,"input":"hi"}""", "responses", false)]
    [InlineData("""{"model":"m","stream":true,"stream_options":"not-an-object"}""", "chat/completions", false)]
    [InlineData("not json", "chat/completions", false)]
    [InlineData("""{"model":"m","stream":true,"messages":[]}""", "chat/completions/extra", false)]
    public async Task Stream_usage_injection_rules_match_the_previous_builtin_behavior(
        string json,
        string path,
        bool shouldModify)
    {
        using var host = new PluginTestHost(seedHeaderInjection: true);

        var result = await SendAsync(
            host,
            path,
            json,
            headers: new[] { ("User-Agent", DefaultUserAgent) });

        if (!shouldModify)
        {
            Assert.Equal(json, BodyText(result.Message));
            Assert.DoesNotContain(result.Trace, item => item.PluginId == PluginManager.HeaderInjectionPluginId && item.Modified);
            return;
        }

        using var document = JsonDocument.Parse(result.Message.Body!);
        Assert.True(document.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        if (json.Contains("\"foo\":\"bar\"", StringComparison.Ordinal))
        {
            Assert.Equal("bar", document.RootElement.GetProperty("stream_options").GetProperty("foo").GetString());
        }

        Assert.Equal("m", document.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task User_agent_options_apply_custom_value_preserve_client_value_and_fallback_when_missing()
    {
        using var host = new PluginTestHost(seedHeaderInjection: true);
        var id = PluginManager.HeaderInjectionPluginId;

        host.Plugins.SetSettings(id, new Dictionary<string, string>
        {
            [HeaderInjectionSettingKeys.OverrideUserAgent] = "true",
            [HeaderInjectionSettingKeys.UserAgent] = "MyAgent/2.0",
        });
        var overridden = await SendAsync(host, "chat/completions", "{}", headers: new[] { ("User-Agent", "ClientSdk/9.0") });
        Assert.Equal("MyAgent/2.0", PluginTestHost.Header(overridden.Message, "User-Agent"));

        host.Plugins.SetSettings(id, new Dictionary<string, string>
        {
            [HeaderInjectionSettingKeys.OverrideUserAgent] = "false",
        });
        var preserved = await SendAsync(host, "chat/completions", "{}", headers: new[] { ("User-Agent", "ClientSdk/9.0") });
        Assert.Equal("ClientSdk/9.0", PluginTestHost.Header(preserved.Message, "User-Agent"));

        var fallback = await SendAsync(host, "chat/completions", "{}");
        Assert.Equal("MyAgent/2.0", PluginTestHost.Header(fallback.Message, "User-Agent"));

        host.Plugins.SetSettings(id, new Dictionary<string, string>
        {
            [HeaderInjectionSettingKeys.OverrideUserAgent] = "false",
            [HeaderInjectionSettingKeys.UserAgent] = string.Empty,
        });
        var noFallback = await SendAsync(host, "chat/completions", "{}");
        Assert.Null(PluginTestHost.Header(noFallback.Message, "User-Agent"));
        var clientStillWins = await SendAsync(host, "chat/completions", "{}", headers: new[] { ("User-Agent", "Client/1.0") });
        Assert.Equal("Client/1.0", PluginTestHost.Header(clientStillWins.Message, "User-Agent"));
    }

    [Fact]
    public async Task Stream_usage_option_can_be_disabled_without_affecting_user_agent()
    {
        using var host = new PluginTestHost(seedHeaderInjection: true);
        host.Plugins.SetSettings(PluginManager.HeaderInjectionPluginId, new Dictionary<string, string>
        {
            [HeaderInjectionSettingKeys.InjectStreamUsage] = "false",
        });

        var result = await SendAsync(
            host,
            "chat/completions",
            ChatStreamingBody,
            headers: new[] { ("User-Agent", "ClientSdk/1.0") });

        Assert.Equal(DefaultUserAgent, PluginTestHost.Header(result.Message, "User-Agent"));
        Assert.Equal(ChatStreamingBody, BodyText(result.Message));
        Assert.DoesNotContain(result.Message.Headers, header => header.Name.Contains("x-opencode-session", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Disabled_or_filtered_plugin_leaves_outgoing_requests_untouched()
    {
        using var host = new PluginTestHost(seedHeaderInjection: true);
        var id = PluginManager.HeaderInjectionPluginId;

        host.Plugins.SetEnabled(id, false);
        var disabled = await SendAsync(
            host,
            "chat/completions",
            ChatStreamingBody,
            headers: new[] { ("User-Agent", "ClientSdk/1.0") });
        Assert.Empty(disabled.PluginNames);
        Assert.Equal("ClientSdk/1.0", PluginTestHost.Header(disabled.Message, "User-Agent"));
        Assert.Equal(ChatStreamingBody, BodyText(disabled.Message));

        host.Plugins.SetEnabled(id, true);
        host.Plugins.SetProviders(id, allProviders: false, new[] { "openrouter" });
        var otherProvider = await SendAsync(
            host,
            "chat/completions",
            ChatStreamingBody,
            provider: "custom-provider",
            headers: new[] { ("User-Agent", "ClientSdk/1.0") });
        Assert.Empty(otherProvider.PluginNames);
        Assert.Equal("ClientSdk/1.0", PluginTestHost.Header(otherProvider.Message, "User-Agent"));
        Assert.Equal(ChatStreamingBody, BodyText(otherProvider.Message));

        var selectedProvider = await SendAsync(
            host,
            "chat/completions",
            ChatStreamingBody,
            provider: "openrouter",
            headers: new[] { ("User-Agent", "ClientSdk/1.0") });
        Assert.Equal(new[] { "Header injection 0.1.0" }, selectedProvider.PluginNames);
        Assert.Equal(DefaultUserAgent, PluginTestHost.Header(selectedProvider.Message, "User-Agent"));
        Assert.Contains("stream_options", BodyText(selectedProvider.Message));
    }
}
