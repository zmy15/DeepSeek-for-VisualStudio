using System;
using System.Collections.Generic;
using System.Linq;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization.Rules;

namespace DeepSeek_v4_for_VisualStudio.Services.Context
{
    /// <summary>
    /// 主流程对账的唯一键匹配器。
    /// <para>
    /// 职责：在 <c>_entries</c> 的指定区间内，为一条已发送消息找到对应历史条目。
    /// 匹配键由三段组成——角色、工具标识（tool 的 <c>tool_call_id</c> 或 assistant 的
    /// <c>tool_calls</c> id 集合）、内容（逐字符 Ordinal 相等；合并 user 可按分隔段匹配）。
    /// </para>
    /// <para>
    /// 单调游标：调用方传入 <paramref name="fromIndex"/>，完整命中后从命中位置之后继续；
    /// 合并 user 条目按原始段命中时游标停在该条目上，直到后续消息完成消化。
    /// 因此对账整体仍是 O(n) 的单向扫描，不做全局搜索、不回退。
    /// 「允许跳过区间内更早的条目」是有意保留的：乱序/并发写入的历史（工具结果先于
    /// assistant 落库）也能正确对齐，代价是跳过即放弃该次匹配机会。
    /// </para>
    /// <para>
    /// 独立成类的目的：对账是本项目历史上两次线上事故（26/27 整段重复、[48][49] 相邻重复）
    /// 的发生地，把匹配规则收在一个可单独断言的类型里，避免它继续和补写逻辑混在 2400 行文件中。
    /// </para>
    /// </summary>
    internal static class HistoryReconciler
    {
        /// <summary>
        /// 在 <paramref name="fromIndex"/>~<paramref name="entryLimit"/> 区间内顺序查找匹配条目。
        /// </summary>
        /// <param name="msg">已发送给 API 的消息。</param>
        /// <param name="fromIndex">扫描起始下标（游标），小于 0 时按 0 处理。</param>
        /// <param name="entryLimit">扫描上界（不含）；调用方必须传 <c>_entries.Count</c>，
        /// 不能用缓存快照下标，否则快照之后写入的条目会匹配不到而被重复补写。</param>
        /// <param name="entries">内部历史条目集合。</param>
        /// <param name="matchedWholeEntry">
        /// 命中是否消费了整条历史条目。合并 user 条目可由发送列表中的多条原始消息分别命中，
        /// 此时为 <c>false</c>，调用方必须保留游标直到该条目的所有原始段都已匹配。
        /// </param>
        /// <returns>命中条目下标；未命中返回 -1。</returns>
        public static int TryMatch(
            ChatApiMessage msg,
            int fromIndex,
            int entryLimit,
            IReadOnlyList<ConversationContextManager.ContextEntry> entries,
            out bool matchedWholeEntry)
        {
            matchedWholeEntry = true;

            if (msg == null || entries == null || string.IsNullOrEmpty(msg.Role))
                return -1;

            int limit = Math.Min(entryLimit, entries.Count);
            for (int i = Math.Max(0, fromIndex); i < limit; i++)
            {
                var entry = entries[i];

                if (!string.Equals(entry.Role, msg.Role, StringComparison.Ordinal))
                    continue;

                // tool 条目以 tool_call_id 为唯一键：同一工具可能被调用多次且结果文本相同，
                // 仅比内容会把第 2 次的结果错配到第 1 次的条目上。
                if (string.Equals(entry.Role, "tool", StringComparison.Ordinal))
                {
                    if (!string.Equals(entry.ToolCallId, msg.ToolCallId, StringComparison.Ordinal))
                        continue;
                }
                else if (string.Equals(entry.Role, "assistant", StringComparison.Ordinal)
                         && msg.ToolCalls is { Count: > 0 })
                {
                    // assistant 的正文可能为空（纯工具调用轮），此时 id 集合就是它的身份。
                    if (!ToolCallIdsEqual(entry.ToolCalls, msg.ToolCalls))
                        continue;
                }

                if (string.Equals(entry.Content ?? string.Empty, msg.Content ?? string.Empty, StringComparison.Ordinal))
                    return i;

                // 写时合并会把连续 user 存成 "A\n\n---\n\nB"，而实际请求仍可能逐条发送 A、B。
                // 必须识别合并前的完整段并保留游标，否则后续 assistant/tool 会因游标跳到末尾
                // 而全部失配并重复补写，最终把旧工具结果排到重复声明之后。
                if (string.Equals(entry.Role, "user", StringComparison.Ordinal)
                    && IsMergedUserSegment(entry.Content, msg.Content))
                {
                    matchedWholeEntry = false;
                    return i;
                }

                continue;
            }

            return -1;
        }

        /// <summary>
        /// 判断发送消息是否等于合并 user 条目中的一个原始段。
        /// </summary>
        private static bool IsMergedUserSegment(string? entryContent, string? messageContent)
        {
            if (string.IsNullOrEmpty(entryContent) || string.IsNullOrEmpty(messageContent))
                return false;

            if (entryContent.IndexOf(
                    ConsecutiveSameRoleMergeRule.MergeSeparator,
                    StringComparison.Ordinal) < 0)
            {
                return false;
            }

            string[] segments = entryContent.Split(
                new[] { ConsecutiveSameRoleMergeRule.MergeSeparator },
                StringSplitOptions.None);
            for (int i = 0; i < segments.Length; i++)
            {
                if (string.Equals(segments[i], messageContent, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 比较两组工具调用的 id 集合是否一致（忽略顺序、忽略空 id）。
        /// </summary>
        /// <param name="entryCalls">历史条目上的工具调用。</param>
        /// <param name="msgCalls">发送消息上的工具调用。</param>
        /// <returns>集合一致时返回 <c>true</c>。</returns>
        private static bool ToolCallIdsEqual(IReadOnlyList<ToolCall>? entryCalls, IReadOnlyList<ToolCall> msgCalls)
        {
            var entryIds = entryCalls?
                .Select(tc => tc.Id)
                .Where(id => !string.IsNullOrEmpty(id))
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList()
                ?? new List<string?>();

            var msgIds = msgCalls
                .Select(tc => tc.Id)
                .Where(id => !string.IsNullOrEmpty(id))
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();

            return entryIds.SequenceEqual(msgIds, StringComparer.Ordinal);
        }
    }
}
