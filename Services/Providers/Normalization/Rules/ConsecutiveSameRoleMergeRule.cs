using System;
using System.Collections.Generic;
using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization.Rules
{
    /// <summary>
    /// 规则 4：合并连续相同角色（user / assistant）的消息，而非丢弃。
    /// <para>
    /// 对应重构前 OpenAiCompatibleProvider.ChatStreamAsync 的内联规则（原 :591-640）。
    /// 合并而非丢弃是硬要求：连续 assistant 各自声明的 tool_calls 必须合并，
    /// 否则前一批 tool_call_id 会变成孤儿，对应 tool 消息随后被规则 6 删除。
    /// </para>
    /// </summary>
    public sealed class ConsecutiveSameRoleMergeRule : IMessageNormalizationRule
    {
        /// <summary>
        /// 合并多段文本时使用的分隔线，必须与重构前完全一致（前缀缓存依赖）。
        /// <para>
        /// 提升为 <c>internal</c> 是为了让写入侧（<c>ConversationContextManager</c> 的写时合并）
        /// 复用同一常量，避免两处各写一份字面量后悄悄漂移。
        /// </para>
        /// </summary>
        internal const string MergeSeparator = "\n\n---\n\n";

        /// <inheritdoc />
        public string Name => "ConsecutiveSameRoleMerge";

        /// <inheritdoc />
        public bool AppliesTo(ChatRequestMode mode) => true;

        /// <inheritdoc />
        public bool Apply(List<ChatApiMessage> messages, NormalizationContext context)
        {
            if (messages == null)
                throw new ArgumentNullException(nameof(messages));

            var merged = new List<ChatApiMessage>(messages.Count);
            string? lastRole = null;
            int mergedCount = 0;

            foreach (var clone in messages)
            {
                bool sameRole = lastRole != null
                    && string.Equals(clone.Role, lastRole, StringComparison.Ordinal)
                    && (clone.Role == "user" || clone.Role == "assistant");

                if (sameRole && merged.Count > 0)
                {
                    var lastMessage = merged[merged.Count - 1];
                    string existingContent = lastMessage.Content ?? string.Empty;
                    string newContent = clone.Content ?? string.Empty;

                    // 视觉消息不能按字符串拼接，否则会把图片块丢成纯文本
                    bool isVisual = clone.Role == "user"
                        && (clone.MultimodalContent is { Count: > 0 } || lastMessage.MultimodalContent is { Count: > 0 });

                    if (isVisual)
                    {
                        lastMessage.MultimodalContent = OpenAiCompatibleProvider.MergeUserContentParts(lastMessage, clone);
                        lastMessage.Content = null;
                    }
                    else if (!string.IsNullOrWhiteSpace(newContent))
                    {
                        lastMessage.Content = string.IsNullOrWhiteSpace(existingContent)
                            ? newContent
                            : existingContent + MergeSeparator + newContent;
                    }

                    // 后者有思维链时保留后者（与重构前一致）
                    if (!string.IsNullOrWhiteSpace(clone.ReasoningContent))
                        lastMessage.ReasoningContent = clone.ReasoningContent;

                    OpenAiCompatibleProvider.MergeAssistantToolCalls(lastMessage, clone);

                    mergedCount++;
                    continue;
                }

                merged.Add(clone);
                lastRole = clone.Role;
            }

            if (mergedCount > 0)
            {
                messages.Clear();
                messages.AddRange(merged);
                context?.OnDiagnostic?.Invoke($"[API] 合并了 {mergedCount} 条连续同角色消息，剩余 {messages.Count} 条");
            }

            return mergedCount > 0;
        }
    }
}
