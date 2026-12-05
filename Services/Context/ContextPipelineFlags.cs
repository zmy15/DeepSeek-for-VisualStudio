namespace DeepSeek_v4_for_VisualStudio.Services.Context
{
    /// <summary>
    /// 上下文管道 V2 的分层开关。
    /// <para>
    /// 设计意图：三层独立，出现问题时可按层回退，互不牵连。三个开关均为静态可写属性，
    /// 默认 <c>true</c>（走新路径），供测试与排障时运行时翻转。
    /// </para>
    /// <para>
    /// <b>回退语义（重要）</b>：回退是「绕过新结构」，不是「恢复旧代码」——
    /// 协议层的 260 行内联清洗已删除，<c>ProtocolV2=false</c> 表示跳过规范化规则集，
    /// 而非回到旧内联实现。因此它们只适用于排障定位，不可作为长期兼容手段。
    /// </para>
    /// </summary>
    public static class ContextPipelineFlags
    {
        /// <summary>
        /// 协议层开关：消息规范化规则集（<c>MessageNormalizer</c>）。
        /// <para>
        /// <c>true</c>（默认）：执行 6 条清洗规则；<c>false</c>：跳过清洗，消息原样上行。
        /// 接线点：<c>OpenAiCompatibleProvider.ChatStreamAsync</c>。
        /// </para>
        /// <para>
        /// 注意：旧的内联清洗代码已删除，关闭开关不会恢复它，仅在排障时用于排除规则集干扰。
        /// </para>
        /// </summary>
        public static bool ProtocolV2 { get; set; } = true;

        /// <summary>
        /// 装配层开关：单一 <c>BuildRequest(RequestScope)</c> 入口。
        /// <para>
        /// <c>true</c>（默认）：经 <c>RequestScope</c> 分派；<c>false</c>：走 <c>BuildLegacy</c>
        /// （逐条复刻改造前四个方法的内联实现）。接线点：<c>ConversationContextManager.BuildRequest</c>。
        /// 两条路径最终都落到 <c>BuildApiMessagesCore</c> / <c>BuildApiMessagesSnapshot</c>，
        /// 因此回退只影响入口层，不改变六层顺序与缓存边界。
        /// </para>
        /// </summary>
        public static bool AssemblyV2 { get; set; } = true;

        /// <summary>
        /// 编排层开关：<c>ToolLoopState</c> 轮次记录与诊断上报。
        /// <para>
        /// <c>true</c>（默认）：每轮 <c>RecordRound</c> 并上报 <c>AgentDiagnosticsSink</c>；
        /// <c>false</c>：完全不记录，等价改造前。接线点：<c>BaseAgent.ToolLoop.CallAiWithToolLoopAsync</c>。
        /// </para>
        /// <para>
        /// 注意：终止判定目前仍由主循环原有分支负责，该开关<b>不影响终止行为</b>。
        /// </para>
        /// </summary>
        public static bool OrchestrationV2 { get; set; } = true;
    }
}
