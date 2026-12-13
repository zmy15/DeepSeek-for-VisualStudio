namespace DeepSeek_v4_for_VisualStudio.Models
{
    /// <summary>
    /// 单条 SSE 数据行解析后的中立结果。
    /// 各协议 Provider 在 <c>TryParseStreamLine</c> 钩子中填充本对象，
    /// 由基类 <c>ChatStreamAsync</c> 统一转换为字符串前缀产出，
    /// 从而让 Anthropic / Responses 等异构协议复用同一套骨架逻辑。
    /// </summary>
    public sealed class StreamParseResult
    {
        /// <summary>本行产生的思考内容增量，可为 null。</summary>
        public string? ReasoningDelta { get; set; }

        /// <summary>本行产生的正文字符增量，可为 null。</summary>
        public string? ContentDelta { get; set; }

        /// <summary>会话标题（仅 DeepSeek 官方端点使用），可为 null。</summary>
        public string? Title { get; set; }

        /// <summary>
        /// 已完整闭合的工具调用 JSON 数组（OpenAI 兼容形
        /// <c>[{id,type:"function",function:{name,arguments}}]</c>），可为 null。
        /// 必须保持该形状，因为 BaseAgent 的工具调用累积逻辑按此解析。
        /// </summary>
        public string? ToolCallJson { get; set; }

        /// <summary>结束原因，映射为上游统一的 stop / length / tool_calls。</summary>
        public string? FinishReason { get; set; }

        /// <summary>本行得到的最新用量快照（可为部分字段，随后续事件补全）。</summary>
        public DeepSeekUsage? Usage { get; set; }

        /// <summary>是否为协议终止事件（如 message_stop / response.completed）。</summary>
        public bool IsTerminal { get; set; }

        /// <summary>终止事件名，仅用于诊断日志。</summary>
        public string? TerminalEventName { get; set; }

        /// <summary>
        /// 清空所有字段，供行循环复用同一实例以减少分配。
        /// </summary>
        public void Reset()
        {
            ReasoningDelta = null;
            ContentDelta = null;
            Title = null;
            ToolCallJson = null;
            FinishReason = null;
            Usage = null;
            IsTerminal = false;
            TerminalEventName = null;
        }
    }
}
