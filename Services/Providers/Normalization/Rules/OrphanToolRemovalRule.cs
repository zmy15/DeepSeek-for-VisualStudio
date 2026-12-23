using System;
using System.Collections.Generic;
using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization.Rules
{
    /// <summary>
    /// 规则 6：移除孤立的 tool 消息（tool_call_id 不是紧邻此前 assistant(tool_calls) 的声明）。
    /// <para>
    /// 对应重构前 OpenAiCompatibleProvider.ChatStreamAsync 的内联规则（原 :755-799）。
    /// 场景：子 Agent 内部的 tool 结果泄漏到主上下文，但对应 assistant(tool_calls) 未写入，
    /// 导致 tool 消息的 tool_call_id 没有前置声明 → DeepSeek API 返回 400。
    /// </para>
    /// <para>
    /// 校验必须按消息顺序进行：只看整份列表是否存在相同 ID 会漏掉「tool 在前、assistant 声明在后」
    /// 的错序历史。上游要求 tool 消息响应的是一条此前出现的 assistant(tool_calls)，且两者之间
    /// 只能有同批次的 tool 消息；一旦遇到其他角色，当前声明链即结束。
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

            var kept = new List<ChatApiMessage>(messages.Count);
            var activeToolCallIds = new HashSet<string>(StringComparer.Ordinal);
            int removed = 0;

            foreach (var message in messages)
            {
                if (message.Role == "assistant")
                {
                    // 新一条 assistant 会开启新的工具调用链；前一条链到此结束。
                    activeToolCallIds.Clear();
                    if (message.ToolCalls != null)
                    {
                        foreach (var toolCall in message.ToolCalls)
                        {
                            if (!string.IsNullOrEmpty(toolCall.Id))
                                activeToolCallIds.Add(toolCall.Id!);
                        }
                    }

                    kept.Add(message);
                    continue;
                }

                if (message.Role == "tool")
                {
                    if (!string.IsNullOrEmpty(message.ToolCallId)
                        && activeToolCallIds.Contains(message.ToolCallId!))
                    {
                        kept.Add(message);
                    }
                    else
                    {
                        removed++;
                    }

                    continue;
                }

                // user / system 等非工具角色会截断当前工具结果块。
                activeToolCallIds.Clear();
                kept.Add(message);
            }

            if (removed > 0)
            {
                messages.Clear();
                messages.AddRange(kept);
                context?.OnDiagnostic?.Invoke(
                    $"[API] 移除 {removed} 条孤立 tool 消息（tool_call_id 无紧邻的前置 assistant 声明），" +
                    $"避免 HTTP 400；剩余 {messages.Count} 条");
            }

            return removed > 0;
        }
    }
}
