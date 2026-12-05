using System;

namespace DeepSeek_v4_for_VisualStudio.Services.Context
{
    /// <summary>
    /// 装配范围种类。
    /// <para>
    /// scope 只影响两处：历史起始索引（取多少历史）与尾部注入内容，
    /// 其余流水线（稳定前缀 / 动态块 / 压缩判定 / 缓存边界 / 条目转换）完全共用。
    /// </para>
    /// </summary>
    public enum RequestScopeKind
    {
        /// <summary>完整历史（原 BuildApiMessages）。</summary>
        Full = 0,
        /// <summary>仅最近 N 个用户轮（原 BuildApiMessagesRecentTurns）。</summary>
        RecentTurns = 1,
        /// <summary>仅稳定前缀，不含历史与尾部（原 BuildContextPrefix）。</summary>
        PrefixOnly = 2,
        /// <summary>子任务：完整历史 + 尾部注入 user 提示与 system 指令（原 BuildApiMessagesWithSubTaskPrompt）。</summary>
        SubTask = 3
    }

    /// <summary>
    /// 装配范围描述（不可变）。由本类型替代原先散落的「startEntryIdx / maxTurns / 子任务提示」参数组合。
    /// </summary>
    public sealed class RequestScope
    {
        /// <summary>范围种类。</summary>
        public RequestScopeKind Kind { get; }

        /// <summary>RecentTurns 时保留的用户轮数；其余为 0。</summary>
        public int TurnCount { get; }

        /// <summary>SubTask 时追加到末尾的 user 提示；其余为 null。</summary>
        public string? SubTaskUserPrompt { get; }

        /// <summary>SubTask 时放到最末的 system 指令；其余为 null。</summary>
        public string? SubTaskSystemPrompt { get; }

        private RequestScope(RequestScopeKind kind, int turnCount,
                             string? subTaskUserPrompt, string? subTaskSystemPrompt)
        {
            Kind = kind;
            TurnCount = turnCount;
            SubTaskUserPrompt = subTaskUserPrompt;
            SubTaskSystemPrompt = subTaskSystemPrompt;
        }

        /// <summary>完整历史。</summary>
        public static RequestScope Full { get; } = new RequestScope(RequestScopeKind.Full, 0, null, null);

        /// <summary>仅稳定前缀（无历史、无尾部）。</summary>
        public static RequestScope PrefixOnly { get; } = new RequestScope(RequestScopeKind.PrefixOnly, 0, null, null);

        /// <summary>仅最近若干轮。</summary>
        /// <param name="turns">
        /// 保留的用户轮数。允许 0 与负数：与原 <c>BuildApiMessagesRecentTurns</c> 语义一致
        /// （这些取值会退化为全量，不抛异常，既有测试覆盖 <c>maxTurns: 0</c>）。
        /// </param>
        /// <returns>范围实例。</returns>
        public static RequestScope RecentTurns(int turns)
            => new RequestScope(RequestScopeKind.RecentTurns, turns, null, null);

        /// <summary>子任务：完整历史 + 尾部 user/system 注入。</summary>
        /// <param name="userPrompt">追加到末尾的 user 提示。</param>
        /// <param name="systemPrompt">放到最末的 system 指令。</param>
        /// <returns>范围实例。</returns>
        public static RequestScope SubTask(string userPrompt, string systemPrompt)
            => new RequestScope(RequestScopeKind.SubTask, 0, userPrompt ?? string.Empty, systemPrompt ?? string.Empty);
    }
}
