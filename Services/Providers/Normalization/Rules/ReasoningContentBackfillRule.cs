using System;
using System.Collections.Generic;
using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization.Rules
{
    /// <summary>
    /// 规则 3：assistant 缺少 reasoning_content 时补空串。
    /// <para>
    /// 触发条件与重构前完全一致（原 :580-589）：
    /// 该 assistant 携带 tool_calls，或当前 Provider 要求全量回传思维链（严格思考模式）。
    /// 补空是为了兼容旧会话/异常中断留下的不完整历史，同时保证带工具请求不会因缺字段返回 HTTP 400。
    /// </para>
    /// </summary>
    public sealed class ReasoningContentBackfillRule : IMessageNormalizationRule
    {
        /// <inheritdoc />
        public string Name => "ReasoningContentBackfill";

        /// <inheritdoc />
        /// <remarks>
        /// 两种请求形态均适用：补齐 raw 字段不会改变「无工具模式下服务端忽略该字段」的语义，
        /// 但能让历史在后续切换为带工具请求时依然合法。
        /// </remarks>
        public bool AppliesTo(ChatRequestMode mode) => true;

        /// <inheritdoc />
        public bool Apply(List<ChatApiMessage> messages, NormalizationContext context)
        {
            if (messages == null)
                throw new ArgumentNullException(nameof(messages));

            bool requiresReplay = context?.RequiresReasoningReplay == true;
            bool changed = false;

            foreach (var message in messages)
            {
                if (message.Role != "assistant" || message.ReasoningContent != null)
                    continue;

                bool hasToolCalls = message.ToolCalls != null && message.ToolCalls.Count > 0;
                if (!hasToolCalls && !requiresReplay)
                    continue;

                message.ReasoningContent = string.Empty;
                changed = true;
            }

            return changed;
        }
    }
}
