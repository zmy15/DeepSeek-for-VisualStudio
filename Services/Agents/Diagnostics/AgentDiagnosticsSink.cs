using DeepSeek_v4_for_VisualStudio.Services.Agents.ToolLoop;
using DeepSeek_v4_for_VisualStudio.Utils;

namespace DeepSeek_v4_for_VisualStudio.Services.Agents.Diagnostics
{
    /// <summary>
    /// Agent 诊断事件接收端。
    /// <para>
    /// 把工具循环的轮次进度、终止原因与缓存命中统计从 Agent 主体中解耦出来，
    /// 便于单测注入替身、也避免诊断逻辑散落在执行路径里。
    /// </para>
    /// </summary>
    public interface IAgentDiagnosticsSink
    {
        /// <summary>记录一轮工具循环。</summary>
        /// <param name="agentName">Agent 名称。</param>
        /// <param name="round">轮次序号。</param>
        /// <param name="toolCallCount">本轮工具调用数。</param>
        /// <param name="tokens">本轮消耗 token 数。</param>
        void OnToolLoopRound(string agentName, int round, int toolCallCount, long tokens);

        /// <summary>记录循环终止。</summary>
        /// <param name="agentName">Agent 名称。</param>
        /// <param name="reason">终止原因。</param>
        /// <param name="detail">补充说明，可为 null。</param>
        void OnTermination(string agentName, ToolLoopTerminationReason reason, string? detail);

        /// <summary>记录前缀缓存命中统计。</summary>
        /// <param name="cachedTokens">命中缓存 token 数。</param>
        /// <param name="promptTokens">prompt 总 token 数。</param>
        void OnCacheStats(int cachedTokens, int promptTokens);
    }

    /// <summary>默认实现：写入 Logger，供诊断面板与日志查看。</summary>
    public sealed class AgentDiagnosticsSink : IAgentDiagnosticsSink
    {
        /// <summary>共享实例（无状态）。</summary>
        public static AgentDiagnosticsSink Instance { get; } = new AgentDiagnosticsSink();

        /// <inheritdoc />
        public void OnToolLoopRound(string agentName, int round, int toolCallCount, long tokens)
        {
            Logger.Info($"[ToolLoop] {agentName} 第 {round} 轮: 工具={toolCallCount}, tokens={tokens}");
        }

        /// <inheritdoc />
        public void OnTermination(string agentName, ToolLoopTerminationReason reason, string? detail)
        {
            if (reason == ToolLoopTerminationReason.NaturalCompletion)
                Logger.Info($"[ToolLoop] {agentName} 正常结束");
            else
                Logger.Warn($"[ToolLoop] {agentName} 终止: {reason}" + (string.IsNullOrEmpty(detail) ? string.Empty : $" — {detail}"));
        }

        /// <inheritdoc />
        public void OnCacheStats(int cachedTokens, int promptTokens)
        {
            if (promptTokens <= 0)
                return;

            Logger.Info($"[Cache] 命中 {cachedTokens}/{promptTokens} tokens ({(double)cachedTokens / promptTokens:P0})");
        }
    }
}
