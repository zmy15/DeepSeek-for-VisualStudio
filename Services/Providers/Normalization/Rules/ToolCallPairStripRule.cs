using System;
using System.Collections.Generic;
using System.Linq;
using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization.Rules
{
    /// <summary>
    /// 规则 5：assistant-with-tool_calls 的完整性检测。
    /// <para>
    /// 对应重构前 OpenAiCompatibleProvider.ChatStreamAsync 的内联规则（原 :657-753）。
    /// 场景：子 Agent 从上下文拿到父对话的 assistant(tool_calls)，但对应 tool 结果不在历史中，
    /// 导致 assistant(tool_calls) 后直接跟 system/user。DeepSeek API 要求每个 tool_call_id
    /// 都有对应 tool 消息，否则返回 insufficient tool messages。
    /// </para>
    /// <para>
    /// 处理方式：剥离未配对的 tool_calls；若一条都没配上则整组剥离并清空 reasoning_content；
    /// 最后移除因此变成空壳的 assistant（无 content 且无 tool_calls）。
    /// </para>
    /// </summary>
    public sealed class ToolCallPairStripRule : IMessageNormalizationRule
    {
        /// <inheritdoc />
        public string Name => "ToolCallPairStrip";

        /// <inheritdoc />
        /// <remarks>
        /// 两种请求形态均适用，与重构前一致。此前曾限定仅在 ToolEnabled 下生效，
        /// 导致无 tools 的请求把未配对 tool_calls 发给上游（回归用例：
        /// ChatStreamAsync_PartialToolResults_RemovesUnmatchedToolCall）。
        /// </remarks>
        public bool AppliesTo(ChatRequestMode mode) => true;

        /// <inheritdoc />
        public bool Apply(List<ChatApiMessage> messages, NormalizationContext context)
        {
            if (messages == null)
                throw new ArgumentNullException(nameof(messages));

            int strippedCount = 0;

            for (int i = 0; i < messages.Count; i++)
            {
                var message = messages[i];
                if (message.Role != "assistant" || message.ToolCalls == null || message.ToolCalls.Count == 0)
                    continue;

                var expectedIds = new HashSet<string>(
                    message.ToolCalls
                        .Where(tc => !string.IsNullOrEmpty(tc.Id))
                        .Select(tc => tc.Id!),
                    StringComparer.Ordinal);

                var resolvedIds = new HashSet<string>(StringComparer.Ordinal);

                // 只有存在非 tool 消息或已收齐全部结果时才停止扫描
                for (int j = i + 1; j < messages.Count; j++)
                {
                    var next = messages[j];
                    if (next.Role != "tool")
                        break;

                    if (!string.IsNullOrEmpty(next.ToolCallId) && expectedIds.Contains(next.ToolCallId))
                        resolvedIds.Add(next.ToolCallId);

                    if (resolvedIds.Count == expectedIds.Count)
                        break;
                }

                bool hasCompleteChain = expectedIds.Count > 0 && resolvedIds.Count == expectedIds.Count;
                if (hasCompleteChain)
                    continue;

                int originalToolCount = message.ToolCalls.Count;

                if (resolvedIds.Count == 0)
                {
                    // 没有任何 tool 结果：整条 tool_calls 链孤立，全部剥离
                    message.ToolCalls = null;
                    message.ReasoningContent = null;
                    strippedCount += originalToolCount;
                }
                else
                {
                    // 只保留已配对的 tool_calls，避免把缺失结果的 ID 发给上游
                    message.ToolCalls = message.ToolCalls
                        .Where(tc => !string.IsNullOrEmpty(tc.Id) && resolvedIds.Contains(tc.Id))
                        .ToList();
                    strippedCount += originalToolCount - message.ToolCalls.Count;
                }
            }

            // 移除因剥离而变成空壳的 assistant
            int beforeRemove = messages.Count;
            int removedEmpty = messages.RemoveAll(m =>
                m.Role == "assistant"
                && string.IsNullOrEmpty(m.Content)
                && (m.ToolCalls == null || m.ToolCalls.Count == 0));

            if (strippedCount > 0 || removedEmpty > 0)
            {
                context?.OnDiagnostic?.Invoke(
                    $"[API] Rule5 汇总: stripped={strippedCount} removedEmpty={removedEmpty} " +
                    $"before={beforeRemove} remaining={messages.Count}");
            }

            return strippedCount > 0 || removedEmpty > 0;
        }
    }
}
