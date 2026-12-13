using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Providers;
using System.Net;
using System.Net.Http;
using System.Text;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

public class ProviderArchitectureTests
{
    [Fact]
    public void DeepSeekProvider_DelegatesThroughProviderAbstraction()
    {
        using var service = new DeepSeekProvider("test-key");

        service.Should().BeAssignableTo<IChatCompletionProvider>();
        service.ProviderId.Should().Be("DeepSeek");
    }

    [Fact]
    public void ReservedProviderInterfaces_InheritChatCompletionContract()
    {
        typeof(IChatCompletionProvider).IsAssignableFrom(typeof(IAnthropicProvider))
            .Should().BeTrue();
        typeof(IChatCompletionProvider).IsAssignableFrom(typeof(IResponsesApiProvider))
            .Should().BeTrue();
    }

    [Fact]
    public async Task OpenAiCompatibleProvider_UsesGenericChatPathWithoutDeepSeekCosting()
    {
        const string responseJson =
            """{"choices":[{"message":{"role":"assistant","content":"ok"}}],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3}}""";
        var handler = new RecordingHandler(responseJson);
        using var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler),
            model: "gpt-test",
            baseUrl: "https://relay.example.com/v1");

        var result = await provider.CompleteAsync(new List<ChatApiMessage>
        {
            new() { Role = "user", Content = "hi" }
        });

        result.Should().Be("ok");
        provider.ProviderId.Should().Be("OpenAI-compatible");
        provider.TotalPromptTokens.Should().Be(2);
        provider.TotalSessionCostYuan.Should().Be(0);
        provider.TotalSessionCostUsd.Should().Be(0);
        handler.RequestUri.Should().Be("https://relay.example.com/v1/chat/completions");
        handler.HasDeepSeekClientHeader.Should().BeFalse();
    }

    [Fact]
    public void AnthropicAndResponsesProviders_ReportCorrectProtocol()
    {
        using var anthropic = new AnthropicProvider("test-key", "claude-test");
        using var responses = new ResponsesProvider("test-key", "gpt-test");

        anthropic.Should().BeAssignableTo<IChatCompletionProvider>();
        anthropic.Protocol.Should().Be(ApiProtocol.AnthropicMessages);
        anthropic.ProviderId.Should().Be("Anthropic");

        responses.Should().BeAssignableTo<IChatCompletionProvider>();
        responses.Protocol.Should().Be(ApiProtocol.OpenAiResponses);
        responses.ProviderId.Should().Be("OpenAI-Responses");
    }

    [Fact]
    public async Task ChatStreamAsync_IsDispatchableThroughInterface()
    {
        // 主调用路径持有 IChatCompletionProvider 引用，钩子分派必须在接口派发下依然生效
        const string sse =
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"hi\"}}\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n";

        IChatCompletionProvider provider = new AnthropicProvider(new HttpClient(new SseHandler(sse)), "claude-test");
        var chunks = new List<string>();
        await foreach (var chunk in provider.ChatStreamAsync(new List<ChatApiMessage>
        {
            new() { Role = "user", Content = "hello" }
        }))
        {
            chunks.Add(chunk);
        }

        chunks.Should().Contain("hi");
    }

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

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly string _responseJson;

        public RecordingHandler(string responseJson)
        {
            _responseJson = responseJson;
        }

        public string? RequestUri { get; private set; }
        public bool HasDeepSeekClientHeader { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri?.ToString();
            HasDeepSeekClientHeader = request.Headers.Contains("X-Client-Instance-Id");

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responseJson, Encoding.UTF8, "application/json"),
            });
        }
    }
}
