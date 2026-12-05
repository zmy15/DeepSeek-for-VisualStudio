using System.Collections.Generic;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;

namespace DeepSeek_v4_for_VisualStudio.Services.Context
{
    /// <summary>
    /// 会话历史的唯一可变存储（single source of truth）。
    /// <para>
    /// 职责：持有对话条目、压缩摘要与全部派生计数（条目 ID / 轮次游标 / token 估算 / 校准系数）。
    /// 其它一切（API 消息装配、持久化快照、调试摘要）都从本类型只读派生，不得持有副本。
    /// </para>
    /// <para>
    /// 迁移说明：条目类型复用 <c>ConversationContextManager.ContextEntry</c>，暂不迁出，
    /// 以免同时改动全部既有引用点；待本阶段结构稳定后可再独立搬移。
    /// </para>
    /// </summary>
    internal sealed class SessionHistory
    {
        /// <summary>对话条目，按时间顺序排列。唯一权威实例。</summary>
        private readonly List<ConversationContextManager.ContextEntry> _entries = new();

        /// <summary>压缩摘要，按压缩先后排列。唯一权威实例。</summary>
        private readonly List<CompressedTurnSummary> _summaries = new();

        /// <summary>
        /// 条目的可变列表（过渡期入口）。
        /// 仅供 <c>ConversationContextManager</c> 在收敛为原子方法之前使用，
        /// 后续阶段应改为 AppendEntry / RemoveRangeBefore 等原子变更方法。
        /// </summary>
        internal List<ConversationContextManager.ContextEntry> MutableEntries => _entries;

        /// <summary>全部条目的只读视图。</summary>
        internal IReadOnlyList<ConversationContextManager.ContextEntry> Entries => _entries;

        /// <summary>全部压缩摘要的只读视图。</summary>
        internal IReadOnlyList<CompressedTurnSummary> CompressedSummaries => _summaries;

        /// <summary>条目总数。</summary>
        internal int EntryCount => _entries.Count;

        /// <summary>下一个待分配的条目 ID，单调递增。</summary>
        internal long NextEntryId { get; set; }

        /// <summary>已压缩过的最大条目 ID，用于判断压缩边界内是否仍有新内容。</summary>
        internal long LastCompressedEntryId { get; set; }

        /// <summary>当前真实用户轮次序号；压缩移除旧 user 后仍保持单调递增。</summary>
        internal int CurrentTurnIndex { get; set; }

        /// <summary>最近一次执行压缩的轮次；-1 表示从未压缩。</summary>
        internal int LastCompressedTurnIndex { get; set; } = -1;

        /// <summary>字符级 token 估算值（未校准）。</summary>
        internal int EstimatedTokens { get; set; }

        /// <summary>token 估算校准系数（EMA；1.0 表示无校准）。</summary>
        internal double CalibrationFactor { get; set; } = 1.0;

        /// <summary>上一次已参与校准的 API prompt_tokens，用于同一份 usage 去重。</summary>
        internal long LastCalibratedPromptTokens { get; set; }

        /// <summary>
        /// 会话级用量累计计数器（token / cache / 费用 / 官方调用次数）。
        /// 作为会话元数据的一部分由本存储持有，避免散落在多个组件中重复维护。
        /// </summary>
        internal SessionUsageCounters Usage { get; private set; } = new();

        /// <summary>
        /// 追加一条压缩摘要。
        /// 摘要的唯一写入入口；<c>ContextCompressorService</c> 只产出摘要，不保存摘要。
        /// </summary>
        /// <param name="summary">新产生的摘要，不能为 null。</param>
        /// <exception cref="System.ArgumentNullException"><paramref name="summary"/> 为 null。</exception>
        internal void AppendSummary(CompressedTurnSummary summary)
        {
            if (summary == null)
                throw new System.ArgumentNullException(nameof(summary));

            _summaries.Add(summary);
        }

        /// <summary>整批替换用量计数器（供会话恢复使用）。</summary>
        /// <param name="usage">新的计数器；null 时重置为空计数器。</param>
        internal void ReplaceUsage(SessionUsageCounters? usage)
        {
            Usage = usage ?? new SessionUsageCounters();
        }

        /// <summary>整批替换压缩摘要集合（供会话恢复与老数据迁移使用）。</summary>
        /// <param name="summaries">新的摘要集合；null 视为空集合。</param>
        internal void ReplaceSummaries(IEnumerable<CompressedTurnSummary>? summaries)
        {
            _summaries.Clear();
            if (summaries != null)
                _summaries.AddRange(summaries);
        }

        /// <summary>清空全部压缩摘要。</summary>
        internal void ClearSummaries() => _summaries.Clear();

        /// <summary>整批替换对话条目（供会话恢复与老数据迁移使用）。</summary>
        /// <param name="entries">新的条目集合；null 视为空集合。</param>
        internal void ReplaceEntries(IEnumerable<ConversationContextManager.ContextEntry>? entries)
        {
            _entries.Clear();
            if (entries != null)
                _entries.AddRange(entries);
        }

        /// <summary>
        /// 把全部字段一次性归零，避免逐字段手工清空时遗漏新增状态。
        /// <para>
        /// 注意：<see cref="CalibrationFactor"/> 刻意不复位 —— 与原 <c>ConversationContextManager.Clear()</c>
        /// 的既有行为保持一致（校准系数跨会话延续），避免本次结构迁移改变估算口径。
        /// </para>
        /// </summary>
        internal void Reset()
        {
            _entries.Clear();
            _summaries.Clear();
            NextEntryId = 0;
            LastCompressedEntryId = 0;
            CurrentTurnIndex = 0;
            LastCompressedTurnIndex = -1;
            EstimatedTokens = 0;
            LastCalibratedPromptTokens = 0;
        }
    }
}
