namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// Anthropic Messages API 的协议边界。
    /// 由 <see cref="Providers.AnthropicProvider"/> 实现：请求体映射、SSE 事件解析与
    /// 工具调用（tool_use / tool_result）适配均已落地，实现类复用
    /// <see cref="Providers.OpenAiCompatibleProvider"/> 的重试与超时骨架。
    /// </summary>
    public interface IAnthropicProvider : IChatCompletionProvider
    {
    }
}
