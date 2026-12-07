using System;
using System.Collections.Generic;
using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization.Rules
{
    /// <summary>
    /// 规则 2：assistant 消息既无 content 又无 tool_calls 时整条移除。
    /// 对应重构前 OpenAiCompatibleProvider.ChatStreamAsync 的内联规则（原 :564-573）。
    /// </summary>
    public sealed class EmptyAssistantRemovalRule : IMessageNormalizationRule
    {
        /// <inheritdoc />
        public string Name => "EmptyAssistantRemoval";

        /// <inheritdoc />
        public bool AppliesTo(ChatRequestMode mode) => true;

        /// <inheritdoc />
        public bool Apply(List<ChatApiMessage> messages, NormalizationContext context)
        {
            if (messages == null)
                throw new ArgumentNullException(nameof(messages));

            int removed = messages.RemoveAll(m =>
                m.Role == "assistant"
                && string.IsNullOrEmpty(m.Content)
                && (m.ToolCalls == null || m.ToolCalls.Count == 0));

            if (removed > 0)
                context?.OnDiagnostic?.Invoke($"[API] 移除 {removed} 条无效 assistant 消息：无 content 且无 tool_calls");

            return removed > 0;
        }
    }
}
