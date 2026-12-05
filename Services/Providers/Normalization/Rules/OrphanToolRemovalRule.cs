using System;
using System.Collections.Generic;
using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization.Rules
{
    /// <summary>
    /// 规则 6：移除孤立的 tool 消息（tool_call_id 找不到任何 assistant 声明）。
    /// <para>
    /// 对应重构前 OpenAiCompatibleProvider.ChatStreamAsync 的内联规则（原 :755-799）。
    /// 场景：子 Agent 内部的 tool 结果泄漏到主上下文，但对应 assistant(tool_calls) 未写入，
    /// 导致 tool 消息的 tool_call_id 没有前置声明 → DeepSeek API 返回 400。
    /// </para>
    /// </summary>
    public sealed class OrphanToolRemovalRule : IMessageNormalizationRule
    {
        /// <inheritdoc />
        public string Name => "OrphanToolRemoval";

        /// <inheritdoc />
        /// <remarks>
        /// 两种请求形态均适用，与重构前一致：孤立 tool 消息同样会让上游 400。
        /// </remarks>
        public bool AppliesTo(ChatRequestMode mode) => true;

        /// <inheritdoc />
        public bool Apply(List<ChatApiMessage> messages, NormalizationContext context)
        {
            if (messages == null)
                throw new ArgumentNullException(nameof(messages));

            // 收集所有 assistant 声明过的 tool_call_id
            var validToolCallIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var message in messages)
            {
                if (message.Role != "assistant" || message.ToolCalls == null)
                    continue;

                foreach (var toolCall in message.ToolCalls)
                {
                    if (!string.IsNullOrEmpty(toolCall.Id))
                        validToolCallIds.Add(toolCall.Id);
                }
            }

            int removed = messages.RemoveAll(m =>
                m.Role == "tool"
                && !string.IsNullOrEmpty(m.ToolCallId)
                && !validToolCallIds.Contains(m.ToolCallId));

            if (removed > 0)
            {
                context?.OnDiagnostic?.Invoke(
                    $"[API] 移除 {removed} 条孤立 tool 消息（tool_call_id 无匹配 assistant），" +
                    $"避免 HTTP 400；剩余 {messages.Count} 条");
            }

            return removed > 0;
        }
    }
}
