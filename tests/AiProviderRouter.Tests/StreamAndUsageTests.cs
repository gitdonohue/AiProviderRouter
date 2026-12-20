using System.Text;
using System.Text.Json;
using AiProviderRouter.Core.Models;
using AiProviderRouter.Core.Proxy;
using AiProviderRouter.Core.Sessions;

namespace AiProviderRouter.Tests;

public class StreamAndUsageTests
{
    [Fact]
    public void Sse_accumulator_handles_split_chunks_crlf_and_multiline_data()
    {
        var sse = new SseEventAccumulator();
        var events = new List<string>();
        var raw = Encoding.UTF8.GetBytes("event: message\r\ndata: {\"a\":1}\r\n\r\ndata: line one\ndata: line two\n\ndata: [DONE]\n\n");
        var splitPoints = new[] { 1, 7, 14, 15, 31, 42, 43, 60, raw.Length };

        var previous = 0;
        foreach (var point in splitPoints)
        {
            if (point <= raw.Length && point > previous)
            {
                sse.Feed(raw.AsSpan(previous, point - previous), events.Add);
                previous = point;
            }
        }

        if (previous < raw.Length)
        {
            sse.Feed(raw.AsSpan(previous), events.Add);
        }

        sse.Complete(events.Add);

        Assert.Equal(new[] { "{\"a\":1}", "line one\nline two", "[DONE]" }, events);
    }

    [Fact]
    public void Usage_accumulator_reads_chat_completion_sse_usage()
    {
        var accumulator = new UsageAccumulator();
        accumulator.Consume("""{"id":"chatcmpl-1","choices":[{"delta":{"content":"hi"}}],"usage":null}""");
        accumulator.Consume("""{"id":"chatcmpl-1","choices":[],"usage":{"prompt_tokens":120,"completion_tokens":30,"total_tokens":150,"prompt_tokens_details":{"cached_tokens":64}}}""");

        var record = new RequestRecord();
        accumulator.ApplyTo(record);

        Assert.Equal(120, record.PromptTokens);
        Assert.Equal(30, record.CompletionTokens);
        Assert.Equal(150, record.TotalTokens);
        Assert.Equal(64, record.CachedTokens);
    }

    [Fact]
    public void Usage_accumulator_reads_responses_sse_events_and_id()
    {
        var accumulator = new UsageAccumulator();
        accumulator.Consume("""{"type":"response.created","response":{"id":"resp_abc","status":"in_progress"}}""");
        accumulator.Consume("""{"type":"response.output_text.delta","delta":"Hello"}""");
        accumulator.Consume("""{"type":"response.completed","response":{"id":"resp_abc","usage":{"input_tokens":200,"output_tokens":40,"total_tokens":240,"input_tokens_details":{"cached_tokens":128}}}}""");

        var record = new RequestRecord();
        accumulator.ApplyTo(record);

        Assert.Equal("resp_abc", accumulator.ResponseId);
        Assert.Equal(200, record.PromptTokens);
        Assert.Equal(40, record.CompletionTokens);
        Assert.Equal(240, record.TotalTokens);
        Assert.Equal(128, record.CachedTokens);
    }

    [Fact]
    public void Usage_accumulator_reads_anthropic_style_stream_events()
    {
        var accumulator = new UsageAccumulator();
        accumulator.Consume("""{"type":"message_start","message":{"id":"msg_1","usage":{"input_tokens":300,"output_tokens":1,"cache_read_input_tokens":100}}}""");
        accumulator.Consume("""{"type":"message_delta","usage":{"output_tokens":77}}""");

        var record = new RequestRecord();
        accumulator.ApplyTo(record);

        Assert.Equal(300, record.PromptTokens);
        Assert.Equal(77, record.CompletionTokens);
        Assert.Equal(377, record.TotalTokens);
        Assert.Equal(100, record.CachedTokens);
    }

    [Fact]
    public void Non_streaming_json_usage_and_response_id_are_extracted()
    {
        var json = Encoding.UTF8.GetBytes("""{"id":"resp_xyz","object":"response","usage":{"input_tokens":10,"output_tokens":4,"total_tokens":14}}""");
        var record = new RequestRecord();

        var responseId = UsageParser.ApplyJson(json, record);

        Assert.Equal("resp_xyz", responseId);
        Assert.Equal(10, record.PromptTokens);
        Assert.Equal(4, record.CompletionTokens);
        Assert.Equal(14, record.TotalTokens);
    }
}
