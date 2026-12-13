using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services.Providers;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// OpenAI Responses 请求体映射测试：校验协议中立消息到 Responses 线上格式的转换。
/// </summary>
public class ResponsesRequestMappingTests
{
    /// <summary>最小可用的 Responses SSE 响应。</summary>
    private const string MinimalSse =
        "data: {\"type\":\"response.output_text.delta\",\"delta\":\"ok\"}\n" +
        "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":5,\"output_tokens\":1}}}\n";

    [Fact]
    public async Task SystemMessage_BecomesInstructions()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage>
        {
            new() { Role = "system", Content = "sys-prompt" },
            new() { Role = "user", Content = "hi" }
        });

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        doc.RootElement.GetProperty("instructions").GetString().Should().Be("sys-prompt");

        bool hasSystemItem = doc.RootElement.GetProperty("input").EnumerateArray()
            .Any(item => item.TryGetProperty("role", out var role) && role.GetString() == "system");
        hasSystemItem.Should().BeFalse("system 消息必须合并进 instructions");
    }

    [Fact]
    public async Task InputItems_UseInputAndOutputTextTypes()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage>
        {
            new() { Role = "user", Content = "question" },
            new() { Role = "assistant", Content = "answer" }
        });

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        var items = doc.RootElement.GetProperty("input").EnumerateArray().ToList();

        items[0].GetProperty("role").GetString().Should().Be("user");
        items[0].GetProperty("content")[0].GetProperty("type").GetString().Should().Be("input_text");
        items[0].GetProperty("content")[0].GetProperty("text").GetString().Should().Be("question");

        items[1].GetProperty("role").GetString().Should().Be("assistant");
        items[1].GetProperty("content")[0].GetProperty("type").GetString().Should().Be("output_text");
    }

    [Fact]
    public async Task ToolCalls_BecomeFunctionCallAndOutputItems()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage>
        {
            new() { Role = "user", Content = "read it" },
            new()
            {
                Role = "assistant",
                ToolCalls = new List<ToolCall>
                {
                    new()
                    {
                        Id = "call_1",
                        Function = new ToolCallFunction { Name = "read_file", Arguments = "{\"path\":\"a.cs\"}" }
                    }
                }
            },
            new() { Role = "tool", ToolCallId = "call_1", Content = "file content" }
        });

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        var items = doc.RootElement.GetProperty("input").EnumerateArray().ToList();

        var call = items.First(i => i.TryGetProperty("type", out var t) && t.GetString() == "function_call");
        call.GetProperty("call_id").GetString().Should().Be("call_1");
        call.GetProperty("name").GetString().Should().Be("read_file");
        call.GetProperty("arguments").GetString().Should().Be("{\"path\":\"a.cs\"}");

        var output = items.First(i => i.TryGetProperty("type", out var t) && t.GetString() == "function_call_output");
        output.GetProperty("call_id").GetString().Should().Be("call_1");
        output.GetProperty("output").GetString().Should().Be("file content");
    }

    [Fact]
    public async Task Tools_AreFlattenedWithoutFunctionWrapper()
    {
        var (provider, handler) = CreateProvider();
        var tools = new List<ToolDefinition>
        {
            new() { Function = new ToolFunction { Name = "read_file", Description = "read a file" } }
        };

        await foreach (var _ in provider.ChatStreamAsync(
            new List<ChatApiMessage> { new() { Role = "user", Content = "hi" } }, tools))
        {
        }

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        var tool = doc.RootElement.GetProperty("tools")[0];

        tool.GetProperty("type").GetString().Should().Be("function");
        tool.GetProperty("name").GetString().Should().Be("read_file");
        tool.TryGetProperty("function", out _).Should().BeFalse("Responses 工具定义是扁平结构");
        tool.GetProperty("strict").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task StoreIsFalse_AndNoPreviousResponseId()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage> { new() { Role = "user", Content = "hi" } });

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        doc.RootElement.GetProperty("store").GetBoolean().Should().BeFalse();
        doc.RootElement.TryGetProperty("previous_response_id", out _)
            .Should().BeFalse("必须维持每轮全量重发，不引入服务端会话状态");
    }

    [Fact]
    public async Task Reasoning_IsEmittedWhenThinkingEnabled()
    {
        var (provider, handler) = CreateProvider();
        provider.ConfigureThinking(true, "low");

        await provider.CompleteAsync(new List<ChatApiMessage> { new() { Role = "user", Content = "hi" } });

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString().Should().Be("low");
        doc.RootElement.GetProperty("reasoning").GetProperty("summary").GetString().Should().Be("auto");
    }

    [Fact]
    public async Task MaxOutputTokens_IsOmittedWhenNotProvided()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage> { new() { Role = "user", Content = "hi" } });

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        doc.RootElement.TryGetProperty("max_output_tokens", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Endpoint_UsesResponsesPath()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage> { new() { Role = "user", Content = "hi" } });

        handler.LastUri.Should().Be("https://api.openai.com/v1/responses");
    }

    private static (ResponsesProvider Provider, CapturingHandler Handler) CreateProvider()
    {
        var handler = new CapturingHandler(MinimalSse);
        var provider = new ResponsesProvider(new HttpClient(handler), "gpt-test");
        return (provider, handler);
    }

    /// <summary>记录请求体、返回固定 SSE 响应的 Mock 处理器。</summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _responseBody;

        public CapturingHandler(string responseBody) => _responseBody = responseBody;

        public string? RequestBody { get; private set; }
        public string? LastUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri?.ToString();
            RequestBody = request.Content == null
                ? null
                : await request.Content.ReadAsStringAsync();

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responseBody, Encoding.UTF8, "text/event-stream"),
            };
        }
    }
}
