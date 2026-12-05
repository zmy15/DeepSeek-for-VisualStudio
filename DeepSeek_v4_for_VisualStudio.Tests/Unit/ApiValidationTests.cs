using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using FluentAssertions;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using System.Collections.Generic;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit
{
    public class ApiValidationTests
    {
        private class CaptureHandler : DelegatingHandler
        {
            public string? LastRequestBody { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Content != null)
                    LastRequestBody = await request.Content.ReadAsStringAsync();

                var responseJson = JsonSerializer.Serialize(new DeepSeekChatResponse
                {
                    Id = "test",
                    Choices = new List<DeepSeekChoice> { new DeepSeekChoice { Index = 0, Message = new DeepSeekMessage { Role = "assistant", Content = "ok" } } }
                });

                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
                };
                return resp;
            }
        }

        [Fact]
        public void ConversationContextManager_BuildApiMessages_Includes_ReasoningContent_When_ToolCalls()
        {
            var mgr = new ConversationContextManager();
            var toolCall = new ToolCall { Id = "1", Type = "function", Function = new ToolCallFunction { Name = "f", Arguments = "{}" } };
            // 添加 assistant 消息，toolCalls 非空，但 reasoningContent 为 null
            mgr.AddAssistantMessage(content: "partial", reasoningContent: null, toolCalls: new List<ToolCall> { toolCall });

            var msgs = mgr.BuildApiMessages();
            msgs.Should().NotBeNull();
            msgs.Should().ContainSingle(m => m.Role == "assistant");
            var assistant = msgs.Find(m => m.Role == "assistant");
            assistant.Should().NotBeNull();
            // 写入侧不变量：assistant 的 reasoning_content 永不写 null，一律归一化为空串。
            // 带 tools 的请求要求历史 assistant 全量回传该字段，缺字段即 HTTP 400；
            // 归一化后该字段「恒存在且取值稳定」，前缀缓存仍可持续命中（稳定性取决于一致性，而非字段数量）。
            assistant!.ReasoningContent.Should().BeEmpty();
        }

        [Fact]
        public async Task DeepSeekProvider_CompleteAsync_Includes_ReasoningContent_When_ToolCalls()
        {
            var handler = new CaptureHandler();
            var http = new HttpClient(handler) { BaseAddress = new System.Uri("https://api.deepseek.com") };
            var svc = new DeepSeekProvider(http, model: "test-model");

            var assistantMsg = new ChatApiMessage
            {
                Role = "assistant",
                Content = "partial",
                ToolCalls = new List<ToolCall> { new ToolCall { Id = "1", Function = new ToolCallFunction { Name = "f", Arguments = "{}" } } }
                // ReasoningContent intentionally null
            };

            var result = await svc.CompleteAsync(new[] { assistantMsg });

            handler.LastRequestBody.Should().NotBeNullOrEmpty();
            // 请求体应当包含 "reasoning_content": "" for the assistant message
            handler.LastRequestBody!.Should().Contain("\"reasoning_content\":\"\"");
        }

        [Fact]
        public async Task DeepSeekProvider_ValidateApiKeyAsync_GlmFlash_SendsLowEffortInsteadOfDisabled()
        {
            var handler = new CaptureHandler();
            var http = new HttpClient(handler) { BaseAddress = new System.Uri("https://relay.example.com/v1/") };
            var svc = new DeepSeekProvider(
                http,
                model: "glm-5.3-flash-kingsoft",
                baseUrl: "https://relay.example.com/v1");

            await svc.ValidateApiKeyAsync();

            handler.LastRequestBody.Should().NotBeNullOrEmpty();
            handler.LastRequestBody!.Should().Contain("\"reasoning_effort\":\"low\"");
            handler.LastRequestBody.Should().NotContain("\"thinking\"");
        }
    }
}
