using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services.Providers;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// OpenAI Responses SSE 事件解析测试：校验正文、推理摘要、并行工具调用与用量。
/// </summary>
public class ResponsesSseParsingTests
{
    [Fact]
    public async Task OutputTextDelta_YieldsContent()
    {
        var provider = CreateProvider(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"hello\"}\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n");

        var chunks = await CollectAsync(provider);

        chunks.Should().Contain("hello");
    }

    [Fact]
    public async Task ReasoningSummaryDelta_YieldsThinkingPrefix()
    {
        var provider = CreateProvider(
            "data: {\"type\":\"response.reasoning_summary_text.delta\",\"delta\":\"plan\"}\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n");

        var chunks = await CollectAsync(provider);

        chunks.Should().Contain("[THINKING]plan");
    }

    [Fact]
    public async Task ParallelFunctionCalls_AreAccumulatedPerOutputIndex()
    {
        var provider = CreateProvider(
            "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"type\":\"function_call\",\"id\":\"item_0\",\"call_id\":\"call_0\",\"name\":\"read_file\"}}\n" +
            "data: {\"type\":\"response.function_call_arguments.delta\",\"output_index\":0,\"item_id\":\"item_0\",\"delta\":\"{\\\"path\\\":\"}\n" +
            "data: {\"type\":\"response.output_item.added\",\"output_index\":1,\"item\":{\"type\":\"function_call\",\"id\":\"item_1\",\"call_id\":\"call_1\",\"name\":\"write_file\"}}\n" +
            "data: {\"type\":\"response.function_call_arguments.delta\",\"output_index\":1,\"item_id\":\"item_1\",\"delta\":\"{\\\"path\\\":\\\"b\\\"}\"}\n" +
            "data: {\"type\":\"response.function_call_arguments.delta\",\"output_index\":0,\"item_id\":\"item_0\",\"delta\":\"\\\"a\\\"}\"}\n" +
            "data: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"type\":\"function_call\",\"call_id\":\"call_0\",\"name\":\"read_file\"}}\n" +
            "data: {\"type\":\"response.output_item.done\",\"output_index\":1,\"item\":{\"type\":\"function_call\",\"call_id\":\"call_1\",\"name\":\"write_file\"}}\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n");

        var chunks = await CollectAsync(provider);
        var toolChunks = chunks.Where(c => c.StartsWith("[TOOL_CALL]", StringComparison.Ordinal)).ToList();

        toolChunks.Should().HaveCount(2);

        using var first = JsonDocument.Parse(toolChunks[0].Substring("[TOOL_CALL]".Length));
        using var second = JsonDocument.Parse(toolChunks[1].Substring("[TOOL_CALL]".Length));

        var firstCall = first.RootElement[0];
        var secondCall = second.RootElement[0];

        firstCall.GetProperty("id").GetString().Should().Be("call_0");
        firstCall.GetProperty("function").GetProperty("name").GetString().Should().Be("read_file");
        firstCall.GetProperty("function").GetProperty("arguments").GetString()
            .Should().Be("{\"path\":\"a\"}", "并行工具调用的参数分片不能相互串台");

        secondCall.GetProperty("id").GetString().Should().Be("call_1");
        secondCall.GetProperty("function").GetProperty("name").GetString().Should().Be("write_file");
        secondCall.GetProperty("function").GetProperty("arguments").GetString()
            .Should().Be("{\"path\":\"b\"}");
    }

    [Fact]
    public async Task ResponseCompleted_WritesUsageAndFinishReason()
    {
        var provider = CreateProvider(
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":10,\"output_tokens\":2,\"input_tokens_details\":{\"cached_tokens\":4}}}}\n");

        await CollectAsync(provider);

        provider.LastFinishReason.Should().Be("stop");
        provider.LastUsage.Should().NotBeNull();
        provider.LastUsage!.PromptTokens.Should().Be(10);
        provider.LastUsage.CompletionTokens.Should().Be(2);
        provider.LastUsage.PromptCacheHitTokens.Should().Be(4);
        provider.LastUsage.PromptCacheMissTokens.Should().Be(6);
    }

    [Fact]
    public async Task IncompleteResponse_MapsToLengthFinishReason()
    {
        var provider = CreateProvider(
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"incomplete\",\"usage\":{\"input_tokens\":3,\"output_tokens\":1}}}\n");

        await CollectAsync(provider);

        provider.LastFinishReason.Should().Be("length");
    }

    [Fact]
    public async Task FailedEvent_Throws()
    {
        var provider = CreateProvider(
            "data: {\"type\":\"response.failed\",\"error\":{\"message\":\"boom\"}}\n");

        var act = async () => await CollectAsync(provider);

        await act.Should().ThrowAsync<StreamProtocolException>().WithMessage("*boom*");
    }

    private static ResponsesProvider CreateProvider(string sseText)
    {
        var handler = new SseHandler(sseText);
        return new ResponsesProvider(new HttpClient(handler), "gpt-test");
    }

    private static async Task<List<string>> CollectAsync(ResponsesProvider provider)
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
