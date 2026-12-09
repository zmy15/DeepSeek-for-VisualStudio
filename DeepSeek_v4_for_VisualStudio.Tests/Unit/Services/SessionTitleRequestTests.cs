using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using DeepSeek_v4_for_VisualStudio.Services.BuiltInTools;
using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.View;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// 自定义端点生成会话标题时必须走纯文本请求，不能携带任何工具定义。
/// </summary>
public class SessionTitleRequestTests
{
    [Fact]
    public async Task CallSessionTitleCompletionAsync_OmitsToolsAndToolChoice()
    {
        var handler = new CapturingHttpMessageHandler(
            "data: {\"id\":\"chatcmpl-title-1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"修复标题请求\"}}]}\n\n" +
            "data: [DONE]\n\n");
        var apiService = new DeepSeekProvider(new HttpClient(handler));
        var agent = new TitleRequestTestAgent(apiService)
        {
            BuiltInTools = new BuiltInToolService(),
        };

        string title = await DeepSeekChatControl.CallSessionTitleCompletionAsync(
            agent,
            new List<ChatApiMessage>
            {
                new() { Role = "user", Content = "生成一个简洁标题" },
            },
            CancellationToken.None,
            model: "custom-title-model");

        title.Should().Be("修复标题请求");

        var body = handler.RequestBodies.Should().ContainSingle().Subject;
        body.Should().NotContain("\"tools\":");
        body.Should().NotContain("\"tool_choice\":");
        body.Should().Contain("\"max_tokens\":128");
        body.Should().Contain("\"model\":\"custom-title-model\"");
        body.Should().Contain("\"thinking\":{\"type\":\"disabled\"}");
    }

    private sealed class TitleRequestTestAgent : BaseAgent
    {
        public TitleRequestTestAgent(DeepSeekProvider apiService)
            : base(apiService, AgentType.Ask)
        {
        }

        protected override AgentDefinition CreateDefinition(AgentType agentType)
        {
            return new AgentDefinition
            {
                Type = AgentType.Ask,
                Name = "TitleRequestTest",
                AllowedTools = new List<string>(),
                SystemPrompt = "test",
            };
        }

        public override Task<AgentResult> ExecuteAsync(
            string userMessage,
            AgentContext context)
        {
            return Task.FromResult(new AgentResult { Content = userMessage });
        }
    }

    private sealed class CapturingHttpMessageHandler : HttpMessageHandler
    {
        private readonly string _sse;

        public CapturingHttpMessageHandler(string sse)
        {
            _sse = sse;
        }

        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string body = request.Content == null
                ? string.Empty
                : await request.Content.ReadAsStringAsync();
            RequestBodies.Add(body);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    _sse,
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        }
    }
}
