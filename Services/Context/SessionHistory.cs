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

        /// <summary>全部条目的只读视图。</summary>
        internal IReadOnlyList<ConversationContextManager.ContextEntry> Entries => _entries;

        /// <summary>
        /// 追加一条对话条目，并在同一次调用内完成 Token 记账。
        /// <para>
        /// 为什么把「结构变更」与「Token 记账」绑成一个操作：过去两者由调用方分别执行，
        /// 新增写入路径一旦忘记累加估算值，使用率就会偏低、压缩迟迟不触发；
        /// 忘记扣减则会让使用率虚高、提前压缩并丢掉本应保留的历史。
        /// 收敛为单一入口后，这类遗漏不会再出现（条目列表已无法从外部直接增删）。
        /// </para>
        /// </summary>
        /// <param name="entry">要追加的条目；调用方应已通过写入不变量校验。</param>
        /// <param name="tokenDelta">
        /// 该条目占用的估算 Token 增量（正数）。
        /// 传 0 表示调用方随后会用整体重算覆盖本值，此时不要传真实值，否则会重复记账。
        /// </param>
        /// <exception cref="System.ArgumentNullException"><paramref name="entry"/> 为 null。</exception>
        internal void AppendEntry(ConversationContextManager.ContextEntry entry, int tokenDelta = 0)
        {
            if (entry == null)
                throw new System.ArgumentNullException(nameof(entry));

            _entries.Add(entry);
            Version++;
            EstimatedTokens += tokenDelta;
        }

        /// <summary>
        /// 在指定位置插入一条对话条目，并同步完成 Token 记账。
        /// 用于 volatile 上下文快照：它必须落在「当前 user 之前」，
        /// 否则下一轮前缀缓存会在旧快照位置断裂。
        /// </summary>
        /// <param name="index">插入位置（0 基）。</param>
        /// <param name="entry">要插入的条目。</param>
        /// <param name="tokenDelta">该条目占用的估算 Token 增量（正数）。</param>
        /// <exception cref="System.ArgumentNullException"><paramref name="entry"/> 为 null。</exception>
        internal void InsertEntry(int index, ConversationContextManager.ContextEntry entry, int tokenDelta = 0)
        {
            if (entry == null)
                throw new System.ArgumentNullException(nameof(entry));

            _entries.Insert(index, entry);
            Version++;
            EstimatedTokens += tokenDelta;
        }

        /// <summary>
        /// 移除指定区间的条目，并同步完成 Token 记账。
        /// </summary>
        /// <param name="index">起始下标（0 基）。</param>
        /// <param name="count">要移除的条目数；小于等于 0 时不做任何事（也不记账）。</param>
        /// <param name="tokenDelta">
        /// 被移除条目占用的估算 Token 增量的相反数（即负数）。
        /// 传 0 表示调用方随后会用整体重算覆盖本值。
        /// </param>
        internal void RemoveRange(int index, int count, int tokenDelta = 0)
        {
            if (count <= 0)
                return;

            _entries.RemoveRange(index, count);
            Version++;
            EstimatedTokens += tokenDelta;
        }

        /// <summary>
        /// 移除单条对话条目，并同步完成 Token 记账。
        /// </summary>
        /// <param name="index">要移除的下标（0 基）。</param>
        /// <param name="tokenDelta">该条目占用的估算 Token 增量的相反数（即负数）；0 表示随后整体重算。</param>
        internal void RemoveAt(int index, int tokenDelta = 0)
        {
            _entries.RemoveAt(index);
            Version++;
            EstimatedTokens += tokenDelta;
        }

        /// <summary>
        /// 清空全部对话条目，并把 Token 估算归零。
        /// 两者必须同进同退：只清列表不归零，
        /// 会让新会话的使用率凭空继承旧值而立即触发压缩。
        /// </summary>
        internal void ClearEntries()
        {
            _entries.Clear();
            Version++;
            EstimatedTokens = 0;
        }

        /// <summary>
        /// 就地调整 Token 估算值，用于「条目内容被改写但列表结构不变」的场景
        /// （如连续 user 消息的写时合并），这类操作没有对应的列表增删方法可承载记账。
        /// </summary>
        /// <param name="delta">增量；追加内容为正，截断内容为负。</param>
        internal void AddEstimatedTokens(int delta) => EstimatedTokens += delta;

        /// <summary>
        /// 开启或关闭指定条目的历史重放，并同步完成 Token 记账。
        /// </summary>
        /// <param name="index">目标条目下标（0 基）。</param>
        /// <param name="replay">true 表示参与重放；false 表示退出重放（折叠隐藏、对账脚手架等）。</param>
        /// <param name="tokenDelta">
        /// Token 增量：退出重放时传该条目估算值的相反数，重新进入重放时传正值。
        /// 传 0 表示调用方随后会用整体重算覆盖本值。
        /// </param>
        /// <exception cref="System.ArgumentOutOfRangeException"><paramref name="index"/> 越界。</exception>
        /// <remarks>
        /// Replay 决定条目是否进入请求序列，改变它必须同步预算：
        /// 退出重放却不扣减会让使用率虚高、提前触发压缩；漏加则低估、压缩迟迟不触发。
        /// </remarks>
        internal void SetReplayEnabled(int index, bool replay, int tokenDelta = 0)
        {
            if (index < 0 || index >= _entries.Count)
                throw new System.ArgumentOutOfRangeException(nameof(index));

            var entry = _entries[index];
            // 已是目标状态时不再记账：同一条目被重复处理时会传入相同增量，不去重会重复扣减
            if (entry.Replay == replay)
                return;

            entry.Replay = replay;
            Version++;
            EstimatedTokens += tokenDelta;
        }

        /// <summary>
        /// 改写指定条目的文本内容，并同步完成 Token 记账。
        /// </summary>
        /// <param name="index">目标条目下标（0 基）。</param>
        /// <param name="content">新的文本内容。</param>
        /// <param name="tokenDelta">
        /// 本次改写带来的 Token 增量（新内容估算值 - 旧内容估算值）。
        /// 传 0 表示调用方随后会用整体重算覆盖本值。
        /// </param>
        /// <exception cref="System.ArgumentOutOfRangeException"><paramref name="index"/> 越界。</exception>
        /// <remarks>
        /// 用于「条目内容被改写、列表结构不变」的场景（如增量折叠把新总结并入既有总结条目）：
        /// 内容变长会改变预算，绕过本方法直接写 <c>Content</c> 会留下错误的估算值。
        /// </remarks>
        internal void UpdateEntryContent(int index, string? content, int tokenDelta = 0)
        {
            if (index < 0 || index >= _entries.Count)
                throw new System.ArgumentOutOfRangeException(nameof(index));

            _entries[index].Content = content;
            Version++;
            EstimatedTokens += tokenDelta;
        }

        /// <summary>全部压缩摘要的只读视图。</summary>
        internal IReadOnlyList<CompressedTurnSummary> CompressedSummaries => _summaries;

        /// <summary>条目总数。</summary>
        internal int EntryCount => _entries.Count;

        /// <summary>
        /// 条目集合的写入版本号：结构或内容一旦变化就自增。
        /// 供调用方的派生索引（如已折叠轮次表）判断缓存是否失效，
        /// 避免为了确认失效而逐条扫描整个历史。
        /// </summary>
        internal int Version { get; private set; }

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
            Version++;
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
            Version++;
            NextEntryId = 0;
            LastCompressedEntryId = 0;
            CurrentTurnIndex = 0;
            LastCompressedTurnIndex = -1;
            EstimatedTokens = 0;
            LastCalibratedPromptTokens = 0;
        }
    }
}
