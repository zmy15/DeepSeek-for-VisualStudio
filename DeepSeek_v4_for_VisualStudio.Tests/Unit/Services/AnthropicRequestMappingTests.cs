using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services.Providers;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// Anthropic Messages 请求体映射测试：校验协议中立消息到 Anthropic 线上格式的转换。
/// </summary>
public class AnthropicRequestMappingTests
{
    /// <summary>最小可用的 Anthropic SSE 响应，只需让请求跑通。</summary>
    private const string MinimalSse =
        "event: message_start\n" +
        "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5}}}\n" +
        "event: content_block_delta\n" +
        "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"ok\"}}\n" +
        "event: message_delta\n" +
        "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":1}}\n" +
        "event: message_stop\n" +
        "data: {\"type\":\"message_stop\"}\n";

    [Fact]
    public async Task SystemMessage_IsHoistedToTopLevelField()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage>
        {
            new() { Role = "system", Content = "sys-prompt" },
            new() { Role = "user", Content = "hi" }
        });

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        doc.RootElement.GetProperty("system").GetString().Should().Be("sys-prompt");

        bool hasSystemRole = doc.RootElement.GetProperty("messages").EnumerateArray()
            .Any(m => m.GetProperty("role").GetString() == "system");
        hasSystemRole.Should().BeFalse("system 消息必须抽取为顶层字段而非留在 messages 中");
    }

    [Fact]
    public async Task MaxTokens_DefaultsTo4096_WhenNotProvided()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage> { new() { Role = "user", Content = "hi" } });

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        doc.RootElement.GetProperty("max_tokens").GetInt32().Should().Be(4096);
    }

    [Fact]
    public async Task AssistantToolCalls_MapToToolUseBlocksWithObjectInput()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage>
        {
            new() { Role = "user", Content = "read it" },
            new()
            {
                Role = "assistant",
                Content = "calling",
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
        var assistant = doc.RootElement.GetProperty("messages").EnumerateArray()
            .First(m => m.GetProperty("role").GetString() == "assistant");

        var toolUse = assistant.GetProperty("content").EnumerateArray()
            .First(b => b.GetProperty("type").GetString() == "tool_use");

        toolUse.GetProperty("id").GetString().Should().Be("call_1");
        toolUse.GetProperty("name").GetString().Should().Be("read_file");
        // input 必须是 JSON 对象，而不是被转义的字符串
        toolUse.GetProperty("input").ValueKind.Should().Be(JsonValueKind.Object);
        toolUse.GetProperty("input").GetProperty("path").GetString().Should().Be("a.cs");
    }

    [Fact]
    public async Task ConsecutiveToolMessages_MergeIntoSingleUserToolResult()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage>
        {
            new() { Role = "user", Content = "do both" },
            // 必须带 assistant 的 tool_calls：否则规范化管道会把孤立的 tool 消息剥离
            new()
            {
                Role = "assistant",
                ToolCalls = new List<ToolCall>
                {
                    new() { Id = "call_1", Function = new ToolCallFunction { Name = "read_file", Arguments = "{}" } },
                    new() { Id = "call_2", Function = new ToolCallFunction { Name = "write_file", Arguments = "{}" } }
                }
            },
            new() { Role = "tool", ToolCallId = "call_1", Content = "r1" },
            new() { Role = "tool", ToolCallId = "call_2", Content = "r2" }
        });

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();

        // user + assistant + 合并后的 tool_result carrier
        messages.Count.Should().Be(3);
        messages[2].GetProperty("role").GetString().Should().Be("user");

        var results = messages[2].GetProperty("content").EnumerateArray()
            .Where(b => b.GetProperty("type").GetString() == "tool_result")
            .ToList();
        results.Should().HaveCount(2);
        results[0].GetProperty("tool_use_id").GetString().Should().Be("call_1");
        results[1].GetProperty("tool_use_id").GetString().Should().Be("call_2");
    }

    [Fact]
    public async Task DataUrlImage_IsConvertedToBase64Source()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage>
        {
            new()
            {
                Role = "user",
                MultimodalContent = new List<ChatContentPart>
                {
                    new() { Type = "text", Text = "what is this" },
                    new()
                    {
                        Type = "image_url",
                        ImageUrl = new ChatImageUrl { Url = "data:image/png;base64,QUJD" }
                    }
                }
            }
        });

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        var user = doc.RootElement.GetProperty("messages").EnumerateArray().First();
        var image = user.GetProperty("content").EnumerateArray()
            .First(b => b.GetProperty("type").GetString() == "image");

        image.GetProperty("source").GetProperty("type").GetString().Should().Be("base64");
        image.GetProperty("source").GetProperty("media_type").GetString().Should().Be("image/png");
        image.GetProperty("source").GetProperty("data").GetString().Should().Be("QUJD");
    }

    [Theory]
    [InlineData("auto", "auto")]
    [InlineData("required", "any")]
    [InlineData("none", "none")]
    [InlineData("read_file", "tool")]
    public async Task ToolChoice_IsMappedToAnthropicObject(string input, string expectedType)
    {
        var (provider, handler) = CreateProvider();
        var tools = new List<ToolDefinition>
        {
            new() { Function = new ToolFunction { Name = "read_file", Description = "read" } }
        };

        await provider.CompleteAsync(new List<ChatApiMessage> { new() { Role = "user", Content = "hi" } });

        // CompleteAsync 不暴露 toolChoice 参数，改用流式入口验证
        await foreach (var _ in provider.ChatStreamAsync(
            new List<ChatApiMessage> { new() { Role = "user", Content = "hi" } },
            tools,
            toolChoice: input))
        {
        }

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        doc.RootElement.GetProperty("tool_choice").GetProperty("type").GetString().Should().Be(expectedType);
    }

    [Fact]
    public async Task ThinkingEnabled_OmitsTemperatureAndCarriesBudget()
    {
        var (provider, handler) = CreateProvider();
        provider.ConfigureThinking(true, "medium");

        await foreach (var _ in provider.ChatStreamAsync(
            new List<ChatApiMessage> { new() { Role = "user", Content = "hi" } },
            temperature: 0.7))
        {
        }

        using var doc = JsonDocument.Parse(handler.RequestBody!);
        doc.RootElement.TryGetProperty("temperature", out _)
            .Should().BeFalse("Anthropic 的 thinking 与 temperature 互斥");
        doc.RootElement.GetProperty("thinking").GetProperty("budget_tokens").GetInt32().Should().Be(4096);
    }

    [Fact]
    public async Task Endpoint_UsesMessagesPathAndApiKeyHeader()
    {
        var (provider, handler) = CreateProvider();

        await provider.CompleteAsync(new List<ChatApiMessage> { new() { Role = "user", Content = "hi" } });

        handler.LastUri.Should().Be("https://api.anthropic.com/v1/messages");
        handler.Headers.Should().ContainKey("x-api-key");
        handler.Headers.Should().ContainKey("anthropic-version");
        handler.Headers.ContainsKey("Authorization").Should().BeFalse("Anthropic 不使用 Bearer 认证");
    }

    private static (AnthropicProvider Provider, CapturingHandler Handler) CreateProvider()
    {
        var handler = new CapturingHandler(MinimalSse);
        var provider = new AnthropicProvider(new HttpClient(handler), "claude-test");
        return (provider, handler);
    }

    /// <summary>记录请求体与请求头、并返回固定 SSE 响应的 Mock 处理器。</summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _responseBody;

        public CapturingHandler(string responseBody) => _responseBody = responseBody;

        public string? RequestBody { get; private set; }
        public string? LastUri { get; private set; }
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri?.ToString();
            RequestBody = request.Content == null
                ? null
                : await request.Content.ReadAsStringAsync();
            foreach (var header in request.Headers)
                Headers[header.Key] = string.Join(",", header.Value);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responseBody, Encoding.UTF8, "text/event-stream"),
            };
        }
    }
}
