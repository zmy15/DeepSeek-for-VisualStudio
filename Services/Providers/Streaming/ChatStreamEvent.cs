namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Streaming
{
    /// <summary>
    /// 结构化流事件基类。
    /// <para>
    /// 用于替代原先通过字符串伪前缀（[THINKING] / [TOOL_CALL] / [CACHE]）在
    /// <c>IAsyncEnumerable&lt;string&gt;</c> 通道里传递多类信息的做法。
    /// </para>
    /// <para>
    /// 迁移状态：类型已就绪，但 <c>ChatStreamAsync</c> 的对外签名尚未切换
    /// （切换会改变 <c>IChatCompletionProvider</c> 契约并波及 UI 层），
    /// 需与编排层改造同步落地。
    /// </para>
    /// </summary>
    public abstract class ChatStreamEvent
    {
    }

    /// <summary>正文增量。</summary>
    public sealed class ContentDeltaEvent : ChatStreamEvent
    {
        /// <summary>增量正文片段。</summary>
        public string Text { get; }

        /// <summary>构造正文增量事件。</summary>
        /// <param name="text">增量文本，不能为 null。</param>
        public ContentDeltaEvent(string text)
        {
            Text = text ?? string.Empty;
        }
    }

    /// <summary>思维链增量（reasoning_content）。</summary>
    public sealed class ReasoningDeltaEvent : ChatStreamEvent
    {
        /// <summary>增量思维链片段。</summary>
        public string Text { get; }

        /// <summary>构造思维链增量事件。</summary>
        /// <param name="text">增量文本，不能为 null。</param>
        public ReasoningDeltaEvent(string text)
        {
            Text = text ?? string.Empty;
        }
    }

    /// <summary>工具调用增量（按 index 累积）。</summary>
    public sealed class ToolCallDeltaEvent : ChatStreamEvent
    {
        /// <summary>工具调用在本次响应中的序号。</summary>
        public int Index { get; }

        /// <summary>工具调用 id；仅首个增量携带，其余为 null。</summary>
        public string? Id { get; }

        /// <summary>工具名；仅首个增量携带，其余为 null。</summary>
        public string? Name { get; }

        /// <summary>参数 JSON 增量片段。</summary>
        public string? ArgumentsDelta { get; }

        /// <summary>构造工具调用增量事件。</summary>
        /// <param name="index">工具调用序号。</param>
        /// <param name="id">调用 id，可为 null。</param>
        /// <param name="name">工具名，可为 null。</param>
        /// <param name="argumentsDelta">参数增量片段，可为 null。</param>
        public ToolCallDeltaEvent(int index, string? id, string? name, string? argumentsDelta)
        {
            Index = index;
            Id = id;
            Name = name;
            ArgumentsDelta = argumentsDelta;
        }
    }

    /// <summary>流正常结束。</summary>
    public sealed class StreamCompletedEvent : ChatStreamEvent
    {
        /// <summary>结束原因（stop / tool_calls / length 等），可为 null。</summary>
        public string? FinishReason { get; }

        /// <summary>构造流结束事件。</summary>
        /// <param name="finishReason">结束原因，可为 null。</param>
        public StreamCompletedEvent(string? finishReason)
        {
            FinishReason = finishReason;
        }
    }
}
