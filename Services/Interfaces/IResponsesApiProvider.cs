namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// OpenAI Responses API 的协议边界。
    /// 由 <see cref="Providers.ResponsesProvider"/> 实现：请求体映射（instructions + input 数组）、
    /// SSE 事件流解析与 function_call 工具调用适配均已落地，实现类复用
    /// <see cref="Providers.OpenAiCompatibleProvider"/> 的重试与超时骨架。
    /// </summary>
    public interface IResponsesApiProvider : IChatCompletionProvider
    {
    }
}
