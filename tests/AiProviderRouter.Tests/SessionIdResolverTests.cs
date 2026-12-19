using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiProviderRouter.Core.Models;
using AiProviderRouter.Core.Sessions;
using Microsoft.AspNetCore.Http;

namespace AiProviderRouter.Tests;

public class SessionIdResolverTests
{
    private static SessionResolution Resolve(string body, string method = "POST", string path = "chat/completions", string? header = null)
    {
        using var document = JsonDocument.Parse(body);
        var headers = new HeaderDictionary();
        if (header is not null)
        {
            headers["x-opencode-session"] = header;
        }

        return SessionIdResolver.Resolve(method, path, headers, document, new SessionAffinityStore());
    }

    [Fact]
    public void Existing_header_is_preserved_exactly()
    {
        var result = Resolve("""{"model":"glm-5.3","messages":[{"role":"user","content":"hello"}]}""", header: "  ses_client_123  ");

        Assert.Equal("ses_client_123", result.SessionId);
        Assert.Equal(SessionSource.Preserved, result.Source);
        Assert.False(result.WasInjected);
        Assert.False(result.IsExempt);
    }

    [Fact]
    public void Derives_stable_session_from_first_user_message_across_turns()
    {
        var turn1 = Resolve("""
        {
          "model": "deepseek-v4.1-flash",
          "messages": [
            {"role": "system", "content": "System prompt A"},
            {"role": "user", "content": "Fix the LoginButton contrast bug"}
          ]
        }
        """);

        // System prompt changes on the next turn and a follow-up is appended; the session must not change.
        var turn2 = Resolve("""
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

        Assert.Equal(turn1.SessionId, turn2.SessionId);
        Assert.Equal(SessionSource.DerivedFromConversation, turn1.Source);
        Assert.True(turn1.WasInjected);
        Assert.Matches(new Regex("^ses_[0-9a-f]{32}$"), turn1.SessionId);
        Assert.Equal(SessionIdResolver.MakeSessionId("conversation:Fix the LoginButton contrast bug"), turn1.SessionId);
    }

    [Fact]
    public void Different_first_user_messages_get_different_sessions()
    {
        var a = Resolve("""{"messages":[{"role":"user","content":"Question A"}]}""");
        var b = Resolve("""{"messages":[{"role":"user","content":"Question B"}]}""");

        Assert.NotEqual(a.SessionId, b.SessionId);
    }

    [Fact]
    public void Handles_multimodal_content_arrays()
    {
        var result = Resolve("""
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

        Assert.Equal(SessionIdResolver.MakeSessionId("conversation:What is in this screenshot?[image_url]"), result.SessionId);
        Assert.Equal(SessionSource.DerivedFromConversation, result.Source);
    }

    [Fact]
    public void Uses_explicit_body_keys_before_conversation_fingerprint()
    {
        var fromCacheKey = Resolve("""{"prompt_cache_key":"cache-key-7","messages":[{"role":"user","content":"hi"}]}""");
        var fromMetadata = Resolve("""{"metadata":{"session_id":"conv-42"},"messages":[{"role":"user","content":"hi"}]}""");

        Assert.Equal(SessionIdResolver.MakeSessionId("field:prompt_cache_key:cache-key-7"), fromCacheKey.SessionId);
        Assert.Equal(SessionSource.DerivedFromKey, fromCacheKey.Source);
        Assert.Equal(SessionIdResolver.MakeSessionId("metadata:session_id:conv-42"), fromMetadata.SessionId);
        Assert.Equal(SessionSource.DerivedFromKey, fromMetadata.Source);
    }

    [Fact]
    public void Responses_api_string_and_array_inputs_are_supported()
    {
        var stringInput = Resolve("""{"model":"gpt-6-luna","input":"Summarize this PR"}""", path: "responses");
        var arrayInput = Resolve("""
        {
          "model": "gpt-6-luna",
          "instructions": "Be terse",
          "input": [
            {"role": "user", "content": [{"type": "input_text", "text": "Summarize this PR"}]}
          ]
        }
        """, path: "responses");

        Assert.Equal(SessionIdResolver.MakeSessionId("conversation:Summarize this PR"), stringInput.SessionId);
        Assert.Equal(stringInput.SessionId, arrayInput.SessionId);
    }

    [Fact]
    public void Previous_response_id_reuses_affinity_session()
    {
        var affinity = new SessionAffinityStore();
        var first = SessionIdResolver.Resolve(
            "POST",
            "responses",
            new HeaderDictionary(),
            JsonDocument.Parse("""{"model":"gpt-6-luna","input":"Start a refactor"}"""),
            affinity);
        affinity.Set("resp_abc123", first.SessionId!);

        using var followUpDoc = JsonDocument.Parse("""{"model":"gpt-6-luna","previous_response_id":"resp_abc123","input":"Now continue"}""");
        var followUp = SessionIdResolver.Resolve("POST", "responses", new HeaderDictionary(), followUpDoc, affinity);

        Assert.Equal(first.SessionId, followUp.SessionId);
        Assert.Equal(SessionSource.DerivedFromPreviousResponse, followUp.Source);
        Assert.True(followUp.WasInjected);
    }

    [Fact]
    public void Falls_back_to_random_id_when_no_conversation_content_exists()
    {
        var a = Resolve("""{"model":"glm-5.3","messages":[]}""");
        var b = Resolve("""{"model":"glm-5.3","messages":[]}""");

        Assert.Equal(SessionSource.Generated, a.Source);
        Assert.StartsWith("ses_", a.SessionId);
        Assert.NotEqual(a.SessionId, b.SessionId);
    }

    [Theory]
    [InlineData("GET", "models")]
    [InlineData("HEAD", "models/deepseek-v4.1-flash")]
    [InlineData("POST", "embeddings")]
    [InlineData("POST", "systemone/v1/systemone")]
    public void Exempt_endpoints_do_not_need_a_session(string method, string path)
    {
        using var document = JsonDocument.Parse("""{"model":"text-embedding-3-small","input":"hello"}""");
        var result = SessionIdResolver.Resolve(method, path, new HeaderDictionary(), document, new SessionAffinityStore());

        Assert.True(result.IsExempt);
        Assert.Null(result.SessionId);
        Assert.Equal(SessionSource.None, result.Source);
        Assert.False(result.WasInjected);
    }

    [Fact]
    public void Empty_existing_header_is_replaced()
    {
        var result = Resolve("""{"messages":[{"role":"user","content":"hello"}]}""", header: "   ");

        Assert.NotEqual(SessionSource.Preserved, result.Source);
        Assert.Equal(SessionSource.DerivedFromConversation, result.Source);
        Assert.StartsWith("ses_", result.SessionId);
    }

    [Fact]
    public void Invalid_json_still_gets_a_header_value()
    {
        using var document = JsonDocument.Parse("""{"model":"x"}""");
        var result = SessionIdResolver.Resolve("POST", "chat/completions", new HeaderDictionary(), document, new SessionAffinityStore());

        Assert.Equal(SessionSource.Generated, result.Source);
        Assert.Equal(36, result.SessionId!.Length);
    }

    [Fact]
    public void Anthropic_style_messages_work_too()
    {
        using var document = JsonDocument.Parse("""{"system":"sys","messages":[{"role":"user","content":"Hello Claude"}]}""");
        var result = SessionIdResolver.Resolve("POST", "messages", new HeaderDictionary(), document, new SessionAffinityStore());

        Assert.Equal(SessionIdResolver.MakeSessionId("conversation:Hello Claude"), result.SessionId);
    }
}
