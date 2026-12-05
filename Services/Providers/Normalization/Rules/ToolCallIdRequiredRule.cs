using System;
using System.Collections.Generic;
using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization.Rules
{
    /// <summary>
    /// 规则 1：tool 消息必须携带 tool_call_id，缺失则整条移除。
    /// 对应重构前 OpenAiCompatibleProvider.ChatStreamAsync 的内联规则（原 :555-562）。
    /// </summary>
    public sealed class ToolCallIdRequiredRule : IMessageNormalizationRule
    {
        /// <inheritdoc />
        public string Name => "ToolCallIdRequired";

        /// <inheritdoc />
        /// <remarks>
        /// 两种请求形态均适用，与重构前一致：无论是否携带 tools，缺少 tool_call_id 的 tool 消息
        /// 都会导致上游 400，因此在规范化阶段无条件清理。
        /// </remarks>
        public bool AppliesTo(ChatRequestMode mode) => true;

        /// <inheritdoc />
        public bool Apply(List<ChatApiMessage> messages, NormalizationContext context)
        {
            if (messages == null)
                throw new ArgumentNullException(nameof(messages));

            int removed = messages.RemoveAll(m => m.Role == "tool" && string.IsNullOrEmpty(m.ToolCallId));
            if (removed > 0)
                context?.OnDiagnostic?.Invoke($"[API] 移除 {removed} 条无效 tool 消息：缺少 tool_call_id");

            return removed > 0;
        }
    }
}
