using System.Text;
using System.Text.RegularExpressions;
using AiProviderRouter.Core.Plugins;

namespace AiProviderRouter.Tests;

public class OpenCodePluginTests
{
    private sealed record OutgoingResult(PluginHttpMessage Message, PluginAnnotations Annotations);

    private static async Task<OutgoingResult> RunOutgoingAsync(
        PluginManager plugins,
        string body,
        string method = "POST",
        string path = "chat/completions",
        string provider = "opencode-go",
        params (string Name, string Value)[] headers)
    {
        using var pipeline = plugins.AcquirePipeline(provider);
        var context = PluginTestHost.NewContext(provider, method, path);
        var message = PluginTestHost.Message(body, headers);
        await pipeline.ApplyOutgoingRequestAsync(message, context, CancellationToken.None);
        var annotations = pipeline.Annotations;
        return new OutgoingResult(
            message,
            new PluginAnnotations
            {
                SessionId = annotations.SessionId,
                SessionSource = annotations.SessionSource,
                SessionInjected = annotations.SessionInjected,
                BodyModified = annotations.BodyModified,
            });
    }

    [Fact]
    public async Task Existing_header_is_preserved_exactly()
    {
        using var host = new PluginTestHost();
        var result = await RunOutgoingAsync(
            host.Plugins,
            """{"model":"glm-5.3","messages":[{"role":"user","content":"hello"}]}""",
            headers: new[] { ("x-opencode-session", "  ses_client_123  ") });

        Assert.Equal("ses_client_123", PluginTestHost.Header(result.Message, "x-opencode-session"));
        Assert.Equal("ses_client_123", result.Annotations.SessionId);
        Assert.Equal("preserved", result.Annotations.SessionSource);
        Assert.False(result.Annotations.SessionInjected);
    }

    [Fact]
    public async Task Derives_stable_session_from_first_user_message_across_turns()
    {
        using var host = new PluginTestHost();
        var turn1 = await RunOutgoingAsync(host.Plugins, """
        {
          "model": "deepseek-v4.1-flash",
          "messages": [
            {"role": "system", "content": "System prompt A"},
            {"role": "user", "content": "Fix the LoginButton contrast bug"}
          ]
        }
        """);

        var turn2 = await RunOutgoingAsync(host.Plugins, """
        {
          "model": "deepseek-v4.1-flash",
          "messages": [
            {"role": "system", "content": "System prompt B, now with git status"},
            {"role": "user", "content": "Fix the LoginButton contrast bug"},
            {"role": "assistant", "content": "On it."},
            {"role": "user", "content": "Also add a hover state"}
          ]
        }
        """);

        var expected = TestSession.MakeId("conversation:Fix the LoginButton contrast bug");
        Assert.Equal(expected, PluginTestHost.Header(turn1.Message, "x-opencode-session"));
        Assert.Equal(expected, PluginTestHost.Header(turn2.Message, "x-opencode-session"));
        Assert.Equal(expected, turn1.Annotations.SessionId);
        Assert.Equal("derived-conversation", turn1.Annotations.SessionSource);
        Assert.True(turn1.Annotations.SessionInjected);
        Assert.Matches(new Regex("^ses_[0-9a-f]{32}$"), expected);
    }

    [Fact]
    public async Task Different_first_user_messages_get_different_sessions()
    {
        using var host = new PluginTestHost();
        var a = await RunOutgoingAsync(host.Plugins, """{"messages":[{"role":"user","content":"Question A"}]}""");
        var b = await RunOutgoingAsync(host.Plugins, """{"messages":[{"role":"user","content":"Question B"}]}""");

        Assert.NotEqual(PluginTestHost.Header(a.Message, "x-opencode-session"), PluginTestHost.Header(b.Message, "x-opencode-session"));
    }

    [Fact]
    public async Task Handles_multimodal_content_arrays()
    {
        using var host = new PluginTestHost();
        var result = await RunOutgoingAsync(host.Plugins, """
        {
          "messages": [
            {"role": "system", "content": "You are helpful."},
            {"role": "user", "content": [
              {"type": "text", "text": "What is in this screenshot?"},
              {"type": "image_url", "image_url": {"url": "data:image/png;base64,AAAA"}}
            ]}
          ]
        }
        """);

        Assert.Equal(
            TestSession.MakeId("conversation:What is in this screenshot?[image_url]"),
            PluginTestHost.Header(result.Message, "x-opencode-session"));
        Assert.Equal("derived-conversation", result.Annotations.SessionSource);
    }

    [Fact]
    public async Task Uses_explicit_body_keys_before_conversation_fingerprint()
    {
        using var host = new PluginTestHost();
        var fromCacheKey = await RunOutgoingAsync(host.Plugins, """{"prompt_cache_key":"cache-key-7","messages":[{"role":"user","content":"hi"}]}""");
        var fromSessionId = await RunOutgoingAsync(host.Plugins, """{"session_id":"sess-body","messages":[{"role":"user","content":"hi"}]}""");
        var fromMetadata = await RunOutgoingAsync(host.Plugins, """{"metadata":{"session_id":"conv-42"},"messages":[{"role":"user","content":"hi"}]}""");

        Assert.Equal(TestSession.MakeId("field:prompt_cache_key:cache-key-7"), fromCacheKey.Annotations.SessionId);
        Assert.Equal("derived-key", fromCacheKey.Annotations.SessionSource);
        Assert.Equal(TestSession.MakeId("field:session_id:sess-body"), fromSessionId.Annotations.SessionId);
        Assert.Equal(TestSession.MakeId("metadata:session_id:conv-42"), fromMetadata.Annotations.SessionId);
        Assert.Equal("derived-key", fromMetadata.Annotations.SessionSource);
    }

    [Fact]
    public async Task Responses_api_string_and_array_inputs_are_supported()
    {
        using var host = new PluginTestHost();
        var stringInput = await RunOutgoingAsync(
            host.Plugins,
            """{"model":"gpt-6-luna","input":"Summarize this PR"}""",
            path: "responses");
        var arrayInput = await RunOutgoingAsync(host.Plugins, """
        {
          "model": "gpt-6-luna",
          "instructions": "Be terse",
          "input": [
            {"role": "user", "content": [{"type": "input_text", "text": "Summarize this PR"}]}
          ]
        }
        """, path: "responses");

        var expected = TestSession.MakeId("conversation:Summarize this PR");
        Assert.Equal(expected, stringInput.Annotations.SessionId);
        Assert.Equal(expected, arrayInput.Annotations.SessionId);
    }

    [Fact]
    public async Task Buffered_response_records_previous_response_affinity()
    {
        using var host = new PluginTestHost();
        string firstSession;
        using (var firstPipeline = host.Plugins.AcquirePipeline("opencode-go"))
        {
            var ctx = PluginTestHost.NewContext(path: "responses");
            var request = PluginTestHost.Message("""{"model":"gpt-6-luna","input":"Start a refactor"}""");
            await firstPipeline.ApplyOutgoingRequestAsync(request, ctx, CancellationToken.None);
            firstSession = firstPipeline.Annotations.SessionId!;
            Assert.NotEmpty(firstSession);

            var response = new PluginHttpMessage
            {
                Status = 200,
                Headers = new List<PluginHeader> { new("Content-Type", "application/json") },
                Body = Encoding.UTF8.GetBytes("""{"id":"resp_abc123","object":"response","output":[]}"""),
            };
            await firstPipeline.ApplyIncomingResponseAsync(response, ctx, streaming: false, CancellationToken.None);
            var flushed = await firstPipeline.FlushIncomingResponseAsync(ctx, CancellationToken.None);
            Assert.Empty(flushed);
        }

        var followUp = await RunOutgoingAsync(
            host.Plugins,
            """{"model":"gpt-6-luna","previous_response_id":"resp_abc123","input":"Now continue"}""",
            path: "responses");

        Assert.Equal(firstSession, followUp.Annotations.SessionId);
        Assert.Equal("derived-previous-response", followUp.Annotations.SessionSource);
        Assert.True(followUp.Annotations.SessionInjected);
    }

    [Fact]
    public async Task Preserved_client_session_is_used_for_previous_response_affinity()
    {
        using var host = new PluginTestHost();
        using (var firstPipeline = host.Plugins.AcquirePipeline("opencode-go"))
        {
            var context = PluginTestHost.NewContext(path: "responses");
            var request = PluginTestHost.Message(
                """{"model":"gpt-6-luna","input":"Client owns this chat"}""",
                ("x-opencode-session", "ses_client_owned"));
            await firstPipeline.ApplyOutgoingRequestAsync(request, context, CancellationToken.None);
            Assert.Equal("preserved", firstPipeline.Annotations.SessionSource);
            Assert.False(firstPipeline.Annotations.SessionInjected);

            var response = new PluginHttpMessage
            {
                Status = 200,
                Headers = new List<PluginHeader> { new("Content-Type", "application/json") },
                Body = Encoding.UTF8.GetBytes("""{"id":"resp_preserved","object":"response","output":[]}"""),
            };
            await firstPipeline.ApplyIncomingResponseAsync(response, context, streaming: false, CancellationToken.None);
            await firstPipeline.FlushIncomingResponseAsync(context, CancellationToken.None);
        }

        var followUp = await RunOutgoingAsync(
            host.Plugins,
            """{"model":"gpt-6-luna","previous_response_id":"resp_preserved","input":"Continue"}""",
            path: "responses");

        Assert.Equal("ses_client_owned", PluginTestHost.Header(followUp.Message, "x-opencode-session"));
        Assert.Equal("ses_client_owned", followUp.Annotations.SessionId);
        Assert.Equal("derived-previous-response", followUp.Annotations.SessionSource);
        Assert.True(followUp.Annotations.SessionInjected);
    }

    [Fact]
    public async Task Sse_response_chunks_record_previous_response_affinity_across_arbitrary_splits()
    {
        using var host = new PluginTestHost();
        string firstSession;
        using (var firstPipeline = host.Plugins.AcquirePipeline("opencode-go"))
        {
            var ctx = PluginTestHost.NewContext(path: "responses");
            var request = PluginTestHost.Message("""{"model":"gpt-6-luna","input":"Stream a refactor"}""");
            await firstPipeline.ApplyOutgoingRequestAsync(request, ctx, CancellationToken.None);
            firstSession = firstPipeline.Annotations.SessionId!;

            var response = new PluginHttpMessage
            {
                Status = 200,
                Headers = new List<PluginHeader> { new("Content-Type", "text/event-stream") },
            };
            await firstPipeline.ApplyIncomingResponseAsync(response, ctx, streaming: true, CancellationToken.None);

            var raw = Encoding.UTF8.GetBytes(
                "event: response.created\r\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_sse42\"}}\r\n\r\n" +
                "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hi\"}\n\n");
            foreach (var size in new[] { 1, 7, 3, 19, 5, 43 })
            {
                if (raw.Length == 0) break;
                var take = Math.Min(size, raw.Length);
                var chunk = raw[..take];
                raw = raw[take..];
                var transformed = await firstPipeline.ApplyIncomingChunkAsync(chunk, ctx, CancellationToken.None);
                Assert.Equal(chunk, transformed);
            }

            if (raw.Length > 0)
            {
                await firstPipeline.ApplyIncomingChunkAsync(raw, ctx, CancellationToken.None);
            }

            await firstPipeline.FlushIncomingResponseAsync(ctx, CancellationToken.None);
        }

        var followUp = await RunOutgoingAsync(
            host.Plugins,
            """{"model":"gpt-6-luna","previous_response_id":"resp_sse42","input":"Continue"}""",
            path: "responses");

        Assert.Equal(firstSession, followUp.Annotations.SessionId);
        Assert.Equal("derived-previous-response", followUp.Annotations.SessionSource);
    }

    [Theory]
    [InlineData("GET", "models")]
    [InlineData("HEAD", "models/deepseek-v4.1-flash")]
    [InlineData("POST", "embeddings")]
    [InlineData("POST", "systemone/v1/systemone")]
    public async Task Exempt_endpoints_do_not_get_a_session_header(string method, string path)
    {
        using var host = new PluginTestHost();
        var result = await RunOutgoingAsync(
            host.Plugins,
            """{"model":"text-embedding-3-small","input":"hello"}""",
            method,
            path);

        Assert.Null(PluginTestHost.Header(result.Message, "x-opencode-session"));
        Assert.Null(result.Annotations.SessionId);
        Assert.Null(result.Annotations.SessionSource);
    }

    [Fact]
    public async Task Empty_header_is_replaced_and_invalid_json_still_gets_a_random_id()
    {
        using var host = new PluginTestHost();
        var result = await RunOutgoingAsync(host.Plugins, "not json", headers: new[] { ("x-opencode-session", "   ") });

        var session = PluginTestHost.Header(result.Message, "x-opencode-session");
        Assert.Matches(new Regex("^ses_[0-9a-f]{32}$"), session);
        Assert.Equal("generated", result.Annotations.SessionSource);
        Assert.True(result.Annotations.SessionInjected);
    }

    [Fact]
    public async Task Anthropic_style_messages_and_other_provider_filter_work()
    {
        using var host = new PluginTestHost();
        var anthropic = await RunOutgoingAsync(
            host.Plugins,
            """{"system":"sys","messages":[{"role":"user","content":"Hello Claude"}]}""",
            path: "messages");
        Assert.Equal(TestSession.MakeId("conversation:Hello Claude"), anthropic.Annotations.SessionId);

        var otherProvider = await RunOutgoingAsync(
            host.Plugins,
            """{"messages":[{"role":"user","content":"Hello other"}]}""",
            provider: "other-provider");
        Assert.Null(PluginTestHost.Header(otherProvider.Message, "x-opencode-session"));
        Assert.Null(otherProvider.Annotations.SessionId);
    }

    [Fact]
    public async Task Credentials_hidden_from_the_plugin_are_preserved_when_headers_are_rewritten()
    {
        using var host = new PluginTestHost();
        var result = await RunOutgoingAsync(
            host.Plugins,
            """{"messages":[{"role":"user","content":"use client key"}]}""",
            headers: new[] { ("Authorization", "Bearer client-secret"), ("x-opencode-session", "ses_keep_me") });

        Assert.Equal("Bearer client-secret", PluginTestHost.Header(result.Message, "Authorization"));
        Assert.Equal("ses_keep_me", PluginTestHost.Header(result.Message, "x-opencode-session"));
    }
}
