using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services.Providers;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// Anthropic Messages SSE 事件解析测试：校验正文、思考、工具调用与用量合并。
/// </summary>
public class AnthropicSseParsingTests
{
    [Fact]
    public async Task TextDelta_YieldsContent()
    {
        var provider = CreateProvider(
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"hello\"}}\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n");

        var chunks = await CollectAsync(provider);

        chunks.Should().Contain("hello");
    }

    [Fact]
    public async Task ThinkingDelta_YieldsThinkingPrefix()
    {
        var provider = CreateProvider(
            "event: content_block_start\n" +
            "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\"}}\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"plan\"}}\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n");

        var chunks = await CollectAsync(provider);

        chunks.Should().Contain("[THINKING]plan");
    }

    [Fact]
    public async Task InputJsonDelta_AccumulatesIntoSingleToolCall()
    {
        var provider = CreateProvider(
            "event: content_block_start\n" +
            "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"call_1\",\"name\":\"read_file\"}}\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"path\\\":\"}}\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"\\\"a.cs\\\"}\"}}\n" +
            "event: content_block_stop\n" +
            "data: {\"type\":\"content_block_stop\",\"index\":1}\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n");

        var chunks = await CollectAsync(provider);

        var toolCallChunk = chunks.Single(c => c.StartsWith("[TOOL_CALL]", StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(toolCallChunk.Substring("[TOOL_CALL]".Length));

        doc.RootElement.ValueKind.Should().Be(JsonValueKind.Array);
        var call = doc.RootElement[0];
        call.GetProperty("id").GetString().Should().Be("call_1");
        call.GetProperty("type").GetString().Should().Be("function");
        call.GetProperty("function").GetProperty("name").GetString().Should().Be("read_file");

        // 跨事件累积的参数必须是完整 JSON 字符串
        var arguments = call.GetProperty("function").GetProperty("arguments").GetString();
        using var argsDoc = JsonDocument.Parse(arguments!);
        argsDoc.RootElement.GetProperty("path").GetString().Should().Be("a.cs");
    }

    [Fact]
    public async Task TwoStageUsage_IsMergedIntoLastUsage()
    {
        var provider = CreateProvider(
            "event: message_start\n" +
            "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":100,\"cache_read_input_tokens\":60,\"cache_creation_input_tokens\":10}}}\n" +
            "event: message_delta\n" +
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":20}}\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n");

        await CollectAsync(provider);

        provider.LastUsage.Should().NotBeNull();
        // 总输入 = input + cache_read + cache_creation
        provider.LastUsage!.PromptTokens.Should().Be(170);
        provider.LastUsage.CompletionTokens.Should().Be(20);
        provider.LastUsage.PromptCacheHitTokens.Should().Be(60);
        provider.LastUsage.PromptCacheMissTokens.Should().Be(110);
        provider.TotalPromptTokens.Should().Be(170);
    }

    [Theory]
    [InlineData("end_turn", "stop")]
    [InlineData("tool_use", "tool_calls")]
    [InlineData("max_tokens", "length")]
    public async Task StopReason_IsMappedToUnifiedFinishReason(string stopReason, string expected)
    {
        var provider = CreateProvider(
            "event: message_delta\n" +
            $"data: {{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":\"{stopReason}\"}},\"usage\":{{\"output_tokens\":1}}}}\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n");

        await CollectAsync(provider);

        provider.LastFinishReason.Should().Be(expected);
    }

    [Fact]
    public async Task ErrorEvent_Throws()
    {
        var provider = CreateProvider(
            "event: error\n" +
            "data: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"overloaded\"}}\n");

        var act = async () => await CollectAsync(provider);

        await act.Should().ThrowAsync<StreamProtocolException>().WithMessage("*overloaded*");
    }

    private static AnthropicProvider CreateProvider(string sseText)
    {
        var handler = new SseHandler(sseText);
        return new AnthropicProvider(new HttpClient(handler), "claude-test");
    }

    private static async Task<List<string>> CollectAsync(AnthropicProvider provider)
    {
        var chunks = new List<string>();
        await foreach (var chunk in provider.ChatStreamAsync(
            new List<ChatApiMessage> { new() { Role = "user", Content = "hi" } }))
        {
            chunks.Add(chunk);
        }

        return chunks;
    }

    /// <summary>返回固定 SSE 文本的 Mock 处理器。</summary>
    private sealed class SseHandler : HttpMessageHandler
    {
        private readonly string _sseText;

        public SseHandler(string sseText) => _sseText = sseText;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_sseText, Encoding.UTF8, "text/event-stream"),
            });
    }
}
