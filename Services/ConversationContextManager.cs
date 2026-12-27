using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services.Context;
using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization.Rules;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;

namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// 统一上下文管理器 — 负责多轮对话历史的存储、拼接与 Token 预算管理。
    /// 
    /// 核心职责：
    /// 1. 单一数据源：所有 API 调用所需的对话历史由此类统一管理
    /// 2. reasoning_content 回传规则（严格遵守 DeepSeek 思考模式协议）：
    ///    - 所有历史 assistant 消息均逐条原样回传 reasoning_content
    ///    - 不做截断、压缩或跨工具轮次聚合
    ///    - 缺失该字段会让 DeepSeek 思考模式在停止、编辑重发等场景返回 HTTP 400
    /// 3. Token 预算估算与自动压缩（不再直接截断/删除旧消息）
    /// 4. 轮次（Turn）边界追踪
    /// 6. 上下文统计与使用率监控
    /// 
    /// DeepSeek 最大上下文窗口: 1M tokens（1,000,000）
    /// 默认预算: 900K tokens（留 100K 给模型输出）
    /// 
    /// 参考：
    /// - https://api-docs.deepseek.com/zh-cn/guides/multi_round_chat
    /// - https://api-docs.deepseek.com/zh-cn/guides/thinking_mode
    /// </summary>
    public class ConversationContextManager : IConversationContextManager
    {
#pragma warning disable IDE1006 // 过渡期：下列转发属性沿用原私有字段名，避免同时改动数百处引用；收敛为原子方法后移除本抑制
        /// <summary>会话历史的唯一可变存储（条目 / 压缩摘要 / 全部游标均由其持有）</summary>
        private readonly SessionHistory _history = new();

        /// <summary>
        /// 内部对话历史存储（单一数据源）的只读投影。
        /// 写操作一律走 <see cref="SessionHistory"/> 的原子方法
        /// （AppendEntry / InsertEntry / RemoveRange / RemoveAt / ClearEntries），
        /// 由存储侧在同一次调用内完成 Token 记账，避免调用方漏记导致使用率失真。
        /// </summary>
        private IReadOnlyList<ContextEntry> _entries => _history.Entries;

        /// <summary>系统提示词（独立存储，不参与 turn 管理）</summary>
        private string? _systemPrompt;

        /// <summary>
        /// 已冻结的系统提示词（session 初始化时由 SetFixedSystemPrompt() 设置）。
        /// 一旦冻结，整个会话期间不再改变，保障 messages[0] 前缀稳定性，
        /// 使 DeepSeek 的自动前缀缓存可以持续命中。
        /// </summary>
        private string? _fixedSystemPrompt;

        /// <summary>
        /// 隔离上下文的只读系统前缀快照。
        /// <para>
        /// 非 null 时，请求始终从这份快照生成 system 前缀，不再从当前实例的
        /// 固定提示词、记忆与压缩摘要重新拼装；对话历史仍只来自本实例的 <c>_entries</c>。
        /// Plan 用它实现「只共享父会话 system 前缀，完整隔离主会话历史」。
        /// </para>
        /// </summary>
        private List<ChatApiMessage>? _isolatedPrefixMessages;

        /// <summary>IDE 实时态上下文（P1-A：活动文件/光标/选区/符号/诊断摘要，注入 volatile 块最前）</summary>
        private string? _ideContext;

        /// <summary>当前解决方案上下文（注入 volatile 块最前）</summary>
        private string? _solutionContext;

        /// <summary>Skill 发现上下文（独立存储）</summary>
        private string? _skillContext;

        /// <summary>始终注入的技能上下文（独立存储，每次对话均注入完整指令）</summary>
        private string? _alwaysInjectSkillsContext;

        /// <summary>记忆上下文（独立存储，注入为 system 消息）</summary>
        private string? _memoryContext;

        /// <summary>当前工作区根目录（用于 Working Set 摘要相对路径生成）</summary>
        private string? _workspaceRoot;

        /// <summary>
        /// 当前 Token 估算计数器（字符级原始估算，未校准）的只读投影。
        /// 写入只发生在 <see cref="_history"/> 的原子方法内，
        /// 或由 <see cref="RecalculateEstimatedTokens"/> 整体重算，
        /// 从而杜绝散落各处的增量写法漏记 / 重复记账。
        /// </summary>
        private int _estimatedTokens => _history.EstimatedTokens;

        /// <summary>上下文条目单调递增 ID；实际状态由 <see cref="_history"/> 持有。</summary>
        private long _nextEntryId
        {
            get => _history.NextEntryId;
            set => _history.NextEntryId = value;
        }

        /// <summary>已经压缩过的最大条目 ID；实际状态由 <see cref="_history"/> 持有。</summary>
        private long _lastCompressedEntryId
        {
            get => _history.LastCompressedEntryId;
            set => _history.LastCompressedEntryId = value;
        }

        /// <summary>当前真实用户轮次；实际状态由 <see cref="_history"/> 持有。</summary>
        private int _currentTurnIndex
        {
            get => _history.CurrentTurnIndex;
            set => _history.CurrentTurnIndex = value;
        }

        /// <summary>最近一次执行压缩的用户轮次；实际状态由 <see cref="_history"/> 持有。</summary>
        private int _lastCompressedTurnIndex
        {
            get => _history.LastCompressedTurnIndex;
            set => _history.LastCompressedTurnIndex = value;
        }

        /// <summary>是否需要在本次完整对话结束后提示用户切换新对话。</summary>
        private bool _conversationResetNoticePending;

        /// <summary>
        /// Token 估算校准系数（基于 API 实际 usage 的指数移动平均，1.0 = 无校准）。
        /// 实际状态由 <see cref="_history"/> 持有。
        /// </summary>
        private double _calibrationFactor
        {
            get => _history.CalibrationFactor;
            set => _history.CalibrationFactor = value;
        }

        /// <summary>
        /// 上一次已参与校准的 API prompt_tokens；实际状态由 <see cref="_history"/> 持有。
        /// 同一份 usage 会被两条链路各上报一次（BaseAgent 工具循环内按轮上报、
        /// UI 层 RefreshConsumptionDisplay 收尾上报），若不做去重，同一 ratio 会被
        /// EMA 连续叠加两次（α=0.15），导致估算因子被过快拉向单次观测值并在并发下抖动。
        /// </summary>
        private long _lastCalibratedPromptTokens
        {
            get => _history.LastCalibratedPromptTokens;
            set => _history.LastCalibratedPromptTokens = value;
        }
#pragma warning restore IDE1006

        /// <summary>校准样本权重（EMA α 值，0.15 约等于最近 ~7 次调用的加权）</summary>
        private const double CalibrationAlpha = 0.15;

        /// <summary>
        /// 轮次折叠总结条目的内容前缀。
        /// 既是折叠幂等判定（同轮已有该前缀条目即视为已折叠）的依据，
        /// 也让模型能分辨这条消息是上一轮工具循环的概要而非用户原文。
        /// </summary>
        private const string FoldedTurnSummaryPrefix = "[本轮工具调用总结]";

        /// <summary>上下文压缩服务（可选注入）</summary>
        private ContextCompressorService? _compressor;

        /// <summary>压缩标记：是否正在压缩中（供 UI 与状态查询用；互斥由 <see cref="_compressionGate"/> 保证）</summary>
        private bool _isCompressing;

        /// <summary>
        /// 压缩临界区互斥闸门：压缩会移除并重排 _entries，期间不允许折叠等其它写入。
        /// 用信号量而不是布尔标记：布尔标记只能让调用方放弃，折叠总结会被静默丢弃，
        /// 调用方也无法区分「无需折叠」与「稍后重试」。
        /// </summary>
        private readonly SemaphoreSlim _compressionGate = new(1, 1);

        /// <summary>当前持有压缩闸门的线程 ID；0 表示无人持有。用于避免同线程重入自死锁。</summary>
        private int _compressionGateOwnerThreadId;

        /// <summary>折叠等待压缩闸门释放的最长毫秒数；超时则本次折叠放弃并记录告警。</summary>
        private const int CompressionGateWaitTimeoutMs = 30_000;

        /// <summary>
        /// 压缩状态变化事件：参数为“是否正在压缩”和当前上下文使用率（0~100）。
        /// 供 UI 在耗时的 LLM 摘要压缩期间显示进度提示。
        /// </summary>
        public event Action<bool, double>? CompressionStateChanged;

        /// <summary>当前是否正在执行上下文压缩。</summary>
        public bool IsCompressing => _isCompressing;

        /// <summary>活跃文件追踪器（可选注入，用于 Working Set 摘要）</summary>
        private IActiveFileTracker? _activeFileTracker;

        /// <summary>当前使用的模型标识（用于裁剪器的大上下文模型检测）</summary>
        public string CurrentModel { get; set; } = "deepseek-v4";

        /// <summary>Token 预算上限（默认 900K，DeepSeek 上下文窗口为 1M，留 100K 给输出）</summary>
        public int TokenBudget { get; set; } = 900_000;

        /// <summary>当超过 Token 预算时自动压缩的最旧轮次数（此值在压缩模式下仅作用为最小保留轮次）</summary>
        public int AutoTrimTurns { get; set; } = 3;

        // ──  缓存边界快照（v1.1.10）──
        //     Agent Handoff 时，在注入过渡消息前保存 _entries 的快照索引，
        //     目标 Agent 可调用 BuildApiMessagesUpToSnapshot() 仅包含边界前的历史，
        //     使前缀缓存跨 Agent 切换时仍能命中。
        //     null = 未设置快照（正常会话模式）。

        /// <summary>
        /// 已折叠轮次的快速索引：Key = 轮次序号，Value = 该轮折叠总结条目的下标。
        /// 由 <see cref="GetFoldedTurnIndexMap"/> 惰性构建，跟随 <see cref="SessionHistory.Version"/> 失效。
        /// </summary>
        private Dictionary<int, int>? _foldedTurnIndexMap;

        /// <summary>上述索引构建时对应的 <see cref="SessionHistory.Version"/>；不一致即视为失效</summary>
        private int _foldedTurnIndexMapVersion = -1;

        /// <summary>缓存边界快照：应在 Handoff 前由源 Agent 设置</summary>
        private int? _cacheSnapshotEntryIndex;

        /// <summary>
        ///  缓存边界快照时的 dynamicBlock 冻结副本（v1.1.10）。
        /// 快照活跃时，BuildApiMessages 使用此冻结版本替代实时 BuildDynamicContextBlock()，
        /// 防止压缩摘要/搜索/记忆等动态内容变化导致前缀缓存断裂。
        /// null = 无快照或快照时 dynamicBlock 为空。
        /// </summary>
        private string? _cachedDynamicBlock;

        /// <summary>
        /// 保存缓存边界快照：记录当前 _entries 的数量作为缓存前缀边界，
        /// 同时冻结当前的 dynamicBlock 文本，防止动态上下文变化破坏前缀缓存。
        /// Agent Handoff 前调用，确保目标 Agent 可排除过渡消息、复用缓存前缀。
        /// </summary>
        public void SnapshotForCache()
        {
            _cacheSnapshotEntryIndex = _entries.Count;
            _cachedDynamicBlock = BuildDynamicContextBlock();
            Logger.Info($"[ContextManager]  缓存边界快照已保存: entryIndex={_cacheSnapshotEntryIndex}, dynamicBlock={(_cachedDynamicBlock?.Length ?? 0)}chars");
        }

        /// <summary>
        /// 消费并清空缓存边界快照。
        /// 多步骤 Agent 在执行后续步骤前必须回到完整上下文；
        /// 否则 assistant/tool 历史会被 Handoff 边界意外排除。
        /// </summary>
        public void ClearCacheSnapshot()
        {
            if (!_cacheSnapshotEntryIndex.HasValue && _cachedDynamicBlock == null)
                return;

            Logger.Info($"[ContextManager]  缓存边界快照已清除: was at entry {_cacheSnapshotEntryIndex}");
            _cacheSnapshotEntryIndex = null;
            _cachedDynamicBlock = null;
        }

        /// <summary>
        /// 当变化发生在缓存边界快照覆盖的前缀区间内时失效该快照；否则保留。
        /// </summary>
        /// <param name="earliestChangedIndex">
        /// 本次变化受影响的最早条目下标（条目被隐藏、内容被改写、或被插入的位置）。
        /// </param>
        /// <remarks>
        /// <see cref="_cacheSnapshotEntryIndex"/> 的语义是「前 N 条构成冻结前缀」
        /// （见 <see cref="BuildApiMessagesSnapshot"/> 的 entryLimit）。
        /// 只有变化落在 [0, N) 内，前缀内容或下标重排才会改变 → 必须清空；
        /// 落在 N 及之后（尾部追加新轮次、尾部改写）时前 N 条逐字节不变，
        /// 前缀缓存仍能命中，因此保留 —— 无条件清空会白丢本可复用的缓存延续点。
        /// </remarks>
        private void InvalidateCacheSnapshotIfPrefixAffected(int earliestChangedIndex)
        {
            if (!_cacheSnapshotEntryIndex.HasValue)
                return;

            // 变化全在边界之后：冻结前缀未受影响，保留快照以继续复用缓存
            if (earliestChangedIndex >= _cacheSnapshotEntryIndex.Value)
                return;

            Logger.Info($"[ContextManager] 缓存边界内条目发生变化 (earliest={earliestChangedIndex}, boundary={_cacheSnapshotEntryIndex})，清除缓存边界快照");
            _cacheSnapshotEntryIndex = null;
        }

        /// <summary>获取当前对话轮次数（一个真实用户轮次 = 一轮）</summary>
        /// <remarks>
        /// 按「轮次序号去重」计数：同一轮内可能有多条 user 条目
        /// （如 Handoff 任务提示、Edit 步骤提示，它们归属当前轮但不开启新轮），
        /// 只有真实用户提问才会产生新的 TurnIndex。
        /// </remarks>
        public int TurnCount => _entries
            .Where(e => e is not null && e.Role == "user" && e.TurnIndex > 0)
            .Select(e => e.TurnIndex)
            .Distinct()
            .Count();

        /// <summary>获取消息总条数</summary>
        public int MessageCount => _entries.Count;

        /// <summary>获取当前上下文中 assistant 消息携带的工具调用总次数</summary>
        public int ToolCallCount => _entries.Sum(e => e?.ToolCalls?.Count ?? 0);

        /// <summary>获取校准后的估算 Token 数（= 原始估算 × 校准系数）</summary>
        public int EstimatedTokens => (int)(_estimatedTokens * _calibrationFactor);

        /// <summary>获取原始字符级估算 Token 数（未校准），用于内部计算和校准对比</summary>
        public int RawEstimatedTokens => _estimatedTokens;

        /// <summary>上下文是否为空（无任何用户消息）</summary>
        public bool IsEmpty => !_entries.Any(e => e is not null && e.Role == "user");

        /// <summary>获取上下文使用率（0.0 ~ 1.0，基于校准后估算）</summary>
        public double UsageRatio => TokenBudget > 0 ? (double)EstimatedTokens / TokenBudget : 0;

        /// <summary>获取上下文使用百分比</summary>
        public double UsagePercent => UsageRatio * 100;

        /// <summary>获取压缩服务实例</summary>
        public ContextCompressorService? Compressor => _compressor;

        #region Core API — 添加消息

        /// <summary>
        /// 设置系统提示词。
        /// 如果已通过 FreezeSystemPrompt() 冻结，则忽略此次调用并记录警告，
        /// 防止意外覆盖不可变前缀导致 DeepSeek 缓存失效。
        /// </summary>
        public void SetSystemPrompt(string? prompt)
        {
            if (_fixedSystemPrompt != null)
            {
                Logger.Warn($"[ContextManager] SetSystemPrompt() 被调用但 system prompt 已冻结 — 忽略。" +
                    $"当前冻结长度={_fixedSystemPrompt.Length} 字符, 新 prompt 长度={prompt?.Length ?? 0} 字符。" +
                    $"如需更换 system prompt，请先调用 Clear() 然后重新 FreezeSystemPrompt()。");
                return;
            }
            _systemPrompt = prompt;
        }

        /// <summary>
        /// 设置 IDE 实时态上下文（P1-A）。
        /// 由 View 在每次用户消息发送前捕获快照并格式化后传入；传 null 表示禁用或清空。
        /// Token 记账与其他动态上下文一致。
        /// </summary>
        public void SetIdeContext(string? ideContext)
        {
            if (!string.IsNullOrEmpty(_ideContext))
                _history.AddEstimatedTokens(-EstimateTokens(_ideContext));

            _ideContext = ideContext;

            if (!string.IsNullOrEmpty(_ideContext))
                _history.AddEstimatedTokens(EstimateTokens(_ideContext));
        }

        /// <summary>
        /// 设置当前解决方案上下文。解决方案路径是会话元数据，
        /// 与 IDE Context 一起进入 volatile 块，不包装进当前 user 轮次。
        /// </summary>
        public void SetSolutionPath(string? solutionPath)
        {
            string? formatted = string.IsNullOrWhiteSpace(solutionPath)
                ? null
                : LocalizationService.Instance.Format("system.contextSolutionLabel", solutionPath);

            if (!string.IsNullOrEmpty(_solutionContext))
                _history.AddEstimatedTokens(-EstimateTokens(_solutionContext));

            _solutionContext = formatted;

            if (!string.IsNullOrEmpty(_solutionContext))
                _history.AddEstimatedTokens(EstimateTokens(_solutionContext));
        }

        // ── Context Debugger 只读探针（P2，序号 20 数据面）──

        /// <summary>IDE 实时态上下文字符数（0 = 未注入/已禁用）</summary>
        [JsonIgnore]
        public int IdeContextChars => _ideContext?.Length ?? 0;

        /// <summary>Working Set 最近活跃文件 Top-N（P2 Context Debugger 数据面）。</summary>
        public System.Collections.Generic.IReadOnlyList<string> GetWorkingSetTopPaths(int limit = 8)
        {
            try
            {
                var root = !string.IsNullOrWhiteSpace(_workspaceRoot)
                    ? _workspaceRoot!
                    : Environment.CurrentDirectory;
                return _activeFileTracker?.GetTopPaths(root, limit)
                       ?? (System.Collections.Generic.IReadOnlyList<string>)Array.Empty<string>();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>
        /// 设置 Skill 发现上下文。
        /// </summary>
        public void SetSkillContext(string? skillContext)
        {
            _skillContext = skillContext;
        }

        /// <summary>
        /// 设置始终注入的技能上下文（每次对话均加载完整技能指令）。
        /// </summary>
        public void SetAlwaysInjectSkillsContext(string? alwaysInjectSkillsContext)
        {
            _alwaysInjectSkillsContext = alwaysInjectSkillsContext;
        }

        /// <summary>
        /// 设置记忆上下文（注入为 system 消息）。
        /// 会话初始化时由 ChatControl 调用，包含用户记忆。
        /// </summary>
        public void SetMemoryContext(string? memoryContext)
        {
            // 用户记忆是会话级稳定前缀：同一会话内只接受第一次非空快照。
            // 后续记忆文件即使更新，也不能改动已固定的前缀，否则会让整段缓存失效。
            if (!string.IsNullOrWhiteSpace(_memoryContext))
                return;

            if (string.IsNullOrWhiteSpace(memoryContext))
                return;

            _memoryContext = memoryContext.Trim();

            // 迁移旧版本行为：记忆曾被写进每轮 volatile 快照。
            // 恢复历史后把旧记忆段剥离，避免与新固定前缀重复。
            RemoveLegacyMemorySnapshots(_memoryContext);
        }

        /// <summary>当前会话是否拥有固定的用户记忆前缀。</summary>
        public bool HasMemoryContext => !string.IsNullOrWhiteSpace(_memoryContext);

        /// <summary>
        /// 从旧版本的易变快照中剥离用户记忆段。
        /// 旧实现会在每轮把完整记忆固化进历史，迁移后统一改由固定前缀承载。
        /// </summary>
        /// <param name="memoryContext">当前会话固定的用户记忆文本。</param>
        private void RemoveLegacyMemorySnapshots(string memoryContext)
        {
            if (string.IsNullOrWhiteSpace(memoryContext) || _entries.Count == 0)
                return;

            bool changed = false;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var entry = _entries[i];
                if (!string.Equals(entry.Role, "system", StringComparison.Ordinal)
                    || string.IsNullOrEmpty(entry.Content)
                    || !entry.Content!.Contains(memoryContext, StringComparison.Ordinal))
                {
                    continue;
                }

                string cleaned = entry.Content.Replace(memoryContext, string.Empty).Trim();
                while (cleaned.Contains("\n\n\n", StringComparison.Ordinal))
                    cleaned = cleaned.Replace("\n\n\n", "\n\n");

                // 本方法结尾会整体重算估算值，故此处不逐条扣减（传 0 由重算覆盖）。
                if (string.IsNullOrWhiteSpace(cleaned))
                    _history.RemoveAt(i);
                else
                    entry.Content = cleaned;

                changed = true;
            }

            if (changed)
                RecalculateEstimatedTokens();
        }

        /// <summary>
        /// 设置当前工作区根目录（用于 Working Set 摘要的相对路径生成）。
        /// </summary>
        public void SetWorkspaceRoot(string? workspaceRoot)
        {
            _workspaceRoot = workspaceRoot;
        }

        /// <summary>
        /// 注入上下文压缩服务。
        /// <para>
        /// 压缩器本身是无状态策略，只负责「给定条目 → 产出摘要」；
        /// 摘要的存储与生命周期由会话存储统一负责，因此更换实例不会影响已有摘要，
        /// 也不再需要在换实例时克隆迁移。
        /// </para>
        /// </summary>
        public void SetCompressor(ContextCompressorService? compressor)
        {
            _compressor = compressor;
        }

        /// <summary>
        /// 获取当前压缩摘要的持久化快照（深拷贝，调用方可安全持有与修改）。
        /// </summary>
        public List<CompressedTurnSummary> GetCompressedSummariesSnapshot()
        {
            return _history.CompressedSummaries.Select(CloneCompressedSummary).ToList();
        }

        /// <summary>
        /// 从会话持久化恢复压缩摘要。
        /// 摘要直接写入会话存储，不再依赖压缩器实例是否已初始化。
        /// </summary>
        public void RestoreCompressedSummaries(IEnumerable<CompressedTurnSummary>? summaries)
        {
            _history.ReplaceSummaries(summaries?.Select(CloneCompressedSummary));
            _cachedDynamicBlock = null;
        }

        private static CompressedTurnSummary CloneCompressedSummary(CompressedTurnSummary summary)
        {
            return new CompressedTurnSummary
            {
                Summary = summary.Summary,
                FromTurn = summary.FromTurn,
                ToTurn = summary.ToTurn,
                OriginalTokens = summary.OriginalTokens,
                CompressedTokens = summary.CompressedTokens,
                CompressedAt = summary.CompressedAt,
            };
        }

        private ContextEntry CreateEntry(
            string Role,
            string? Content = null,
            List<ChatContentPart>? MultimodalContent = null,
            string? ReasoningContent = null,
            List<ToolCall>? ToolCalls = null,
            bool HasToolCalls = false,
            string? ToolCallId = null,
            string? Name = null,
            int TurnIndex = -1,
            bool IsVolatileSnapshot = false,
            bool Replay = true,
            ContextEntryKind Kind = ContextEntryKind.Unknown,
            bool PreserveOnFold = false)
        {
            return new ContextEntry
            {
                EntryId = ++_nextEntryId,
                Role = Role,
                Content = Content,
                MultimodalContent = MultimodalContent,
                // assistant 的思维链字段永不写 null：带 tools 的请求要求历史 assistant 全量回传
                // reasoning_content，字段为 null 会被序列化成缺字段 → 上游 HTTP 400。
                // 统一归一化为空串后，发送前的规范化管道不再需要补写这一步。
                ReasoningContent = Role == "assistant" ? ReasoningContent ?? string.Empty : ReasoningContent,
                ToolCalls = ToolCalls,
                HasToolCalls = HasToolCalls,
                ToolCallId = ToolCallId,
                Name = Name,
                TurnIndex = TurnIndex,
                IsVolatileSnapshot = IsVolatileSnapshot,
                Replay = Replay,
                PreserveOnFold = PreserveOnFold,
                // 未显式指定时在写入侧推断一次：读取侧的折叠/注入判定只消费 Kind，
                // 不再反复解释内容（哨兵字符串与 UI 文案都会随版本变化）。
                Kind = Kind != ContextEntryKind.Unknown
                    ? Kind
                    : ResolveEntryKind(Role, Content, MultimodalContent, IsVolatileSnapshot),
            };
        }

        /// <summary>
        /// 尝试构造条目并校验写入不变量；违反则不分配 EntryId、不写入历史。
        /// <para>
        /// 两条不变量对应上游协议的硬要求（违反即 HTTP 400）：
        /// ① tool 消息必须携带 tool_call_id；
        /// ② assistant 消息 content 与 tool_calls 不能同时为空。
        /// 在写入侧拦住它们，发送前的规范化管道就不必再清理这两类消息。
        /// </para>
        /// </summary>
        /// <param name="Entry">成功时返回新条目；被拒绝时为 null。</param>
        /// <param name="Role">消息角色。</param>
        /// <param name="Content">文本内容。</param>
        /// <param name="MultimodalContent">多模态内容块。</param>
        /// <param name="ReasoningContent">思维链内容。</param>
        /// <param name="ToolCalls">工具调用声明。</param>
        /// <param name="HasToolCalls">是否声明了工具调用。</param>
        /// <param name="ToolCallId">tool 消息对应的调用 id。</param>
        /// <param name="Name">工具名。</param>
        /// <param name="TurnIndex">归属轮次。</param>
        /// <param name="IsVolatileSnapshot">是否为易变上下文快照。</param>
        /// <param name="Replay">是否参与历史重放。</param>
        /// <param name="Kind">条目结构标记；未知时由写入侧按角色与内容推断。</param>
        /// <param name="PreserveOnFold">同一轮次后续折叠时是否保留该阶段最终输出。</param>
        /// <returns>条目合法并已构造时返回 <c>true</c>；被不变量拒绝时返回 <c>false</c>。</returns>
        private bool TryCreateEntry(out ContextEntry? Entry,
            string Role,
            string? Content = null,
            List<ChatContentPart>? MultimodalContent = null,
            string? ReasoningContent = null,
            List<ToolCall>? ToolCalls = null,
            bool HasToolCalls = false,
            string? ToolCallId = null,
            string? Name = null,
            int TurnIndex = -1,
            bool IsVolatileSnapshot = false,
            bool Replay = true,
            ContextEntryKind Kind = ContextEntryKind.Unknown,
            bool PreserveOnFold = false)
        {
            Entry = null;

            // 不变量 ①：tool 消息没有 tool_call_id 无法与任何 assistant 声明配对
            if (string.Equals(Role, "tool", StringComparison.Ordinal) && string.IsNullOrEmpty(ToolCallId))
            {
                Logger.Warn("[ContextManager] 拒绝写入 tool 消息：缺少 tool_call_id（上游会返回 HTTP 400）");
                return false;
            }

            // 不变量 ②：assistant 既无正文也无工具调用时是空壳消息，上游会拒绝
            bool hasBody = !string.IsNullOrEmpty(Content) || MultimodalContent is { Count: > 0 };
            bool declaresToolCalls = HasToolCalls || ToolCalls is { Count: > 0 };
            if (string.Equals(Role, "assistant", StringComparison.Ordinal) && !hasBody && !declaresToolCalls)
            {
                Logger.Warn("[ContextManager] 拒绝写入 assistant 消息：content 与 tool_calls 同时为空（上游会返回 HTTP 400）");
                return false;
            }

            Entry = CreateEntry(
                Role: Role,
                Content: Content,
                MultimodalContent: MultimodalContent,
                ReasoningContent: ReasoningContent,
                ToolCalls: ToolCalls,
                HasToolCalls: HasToolCalls,
                ToolCallId: ToolCallId,
                Name: Name,
                TurnIndex: TurnIndex,
                IsVolatileSnapshot: IsVolatileSnapshot,
                Replay: Replay,
                Kind: Kind,
                PreserveOnFold: PreserveOnFold);

            return true;
        }

        /// <summary>
        /// 在写入时一次性推断条目的结构角色标记。
        /// </summary>
        /// <param name="Role">消息角色。</param>
        /// <param name="Content">文本内容。</param>
        /// <param name="MultimodalContent">多模态内容块（内容为空时取首个文本块）。</param>
        /// <param name="IsVolatileSnapshot">调用方是否已声明该条目为易变快照。</param>
        /// <returns>该条目应带的结构标记；无法归类（如无文本的空壳条目）时返回 <see cref="ContextEntryKind.Unknown"/>。</returns>
        /// <remarks>
        /// 判定集中在这一处，读取侧只消费结果。原先注入/折叠判定散落在读取路径上，
        /// 每条请求都要重新解释内容，且依赖「本轮用户需求」这类本地化文案 ——
        /// 文案一改或资源缺失，判定就静默失效，折叠后的回放里会残留轮内注入。
        /// </remarks>
        private ContextEntryKind ResolveEntryKind(
            string Role,
            string? Content,
            List<ChatContentPart>? MultimodalContent,
            bool IsVolatileSnapshot)
        {
            if (IsVolatileSnapshot)
                return ContextEntryKind.VolatileSnapshot;

            string? text = Content;
            if (string.IsNullOrEmpty(text) && MultimodalContent is { Count: > 0 })
                text = MultimodalContent.FirstOrDefault(p => p.Type == "text")?.Text;
            if ((string.Equals(Role, "system", StringComparison.Ordinal)
                    || string.Equals(Role, "user", StringComparison.Ordinal))
                && !string.IsNullOrWhiteSpace(text)
                && text!.Contains(FoldedTurnSummaryPrefix, StringComparison.Ordinal))
            {
                return ContextEntryKind.FoldedTurnSummary;
            }

            if (string.Equals(Role, "assistant", StringComparison.Ordinal))
                return ContextEntryKind.Assistant;

            if (string.Equals(Role, "tool", StringComparison.Ordinal))
                return ContextEntryKind.ToolResult;

            if (string.Equals(Role, "system", StringComparison.Ordinal))
            {
                // volatile 快照除显式声明外还会以内容形态出现（对账补写的易变块），
                // 这类必须与「轮内注入」区分：它要在历史里占位以保护前缀缓存。
                return IsVolatileSnapshotContent(Content)
                    ? ContextEntryKind.VolatileSnapshot
                    : ContextEntryKind.SystemPrompt;
            }

            if (string.Equals(Role, "user", StringComparison.Ordinal))
            {
                // 空壳条目由回放构建时统一跳过，不归类
                if (string.IsNullOrWhiteSpace(text))
                    return ContextEntryKind.Unknown;

                // 真实用户原文在落库时就带「本轮用户需求」前缀（AddUserMessage 写入），
                // 无前缀者只能是 Agent 注入的步骤清单/步骤提示/总结指令等。
                string prefix = LocalizationService.Instance["system.agent.currentUserQuestionPrefix"];
                if (string.IsNullOrWhiteSpace(prefix))
                    return ContextEntryKind.UserInput;

                return text!.Trim().StartsWith(prefix, StringComparison.Ordinal)
                    ? ContextEntryKind.UserInput
                    : ContextEntryKind.TurnInjection;
            }

            return ContextEntryKind.Unknown;
        }

        /// <summary>
        /// 判断条目是否为折叠轮次的总结条目。
        /// </summary>
        /// <param name="entry">待判定的条目。</param>
        /// <returns>true 表示该条目是折叠总结。</returns>
        private static bool IsFoldedSummaryEntry(ContextEntry entry)
        {
            if (entry.Kind == ContextEntryKind.FoldedTurnSummary)
                return true;

            if (entry.Kind != ContextEntryKind.Unknown)
                return false;

            // 未标 Kind 的历史条目（旧快照刚恢复、尚未补标）退化为内容判定。
            // 用 Contains 而非 StartsWith：恢复时相邻 user 会被合并成一条，
            // 总结前缀不再位于开头；若坚持 StartsWith，该轮会被判成未折叠。
            return !string.IsNullOrEmpty(entry.Content)
                && entry.Content!.Contains(FoldedTurnSummaryPrefix, StringComparison.Ordinal);
        }

        /// <summary>
        /// 合并相邻同角色条目的结构标记：取语义更保守的一侧。
        /// </summary>
        /// <param name="first">前一条目的标记。</param>
        /// <param name="second">被并入条目的标记。</param>
        /// <returns>合并后的标记。</returns>
        /// <remarks>
        /// 「原文 + 总结」合并后必须仍被识别为折叠总结（回放保留且按总结对待）；
        /// 「原文 + 注入」合并后必须仍被识别为真实用户输入 —— 与原 StartsWith 判定的结果一致。
        /// </remarks>
        private static ContextEntryKind MergeEntryKind(ContextEntryKind first, ContextEntryKind second)
        {
            if (first == second) return first;
            if (first == ContextEntryKind.FoldedTurnSummary || second == ContextEntryKind.FoldedTurnSummary)
                return ContextEntryKind.FoldedTurnSummary;
            if (first == ContextEntryKind.VolatileSnapshot || second == ContextEntryKind.VolatileSnapshot)
                return ContextEntryKind.VolatileSnapshot;
            if (first == ContextEntryKind.UserInput || second == ContextEntryKind.UserInput)
                return ContextEntryKind.UserInput;
            if (first == ContextEntryKind.TurnInjection || second == ContextEntryKind.TurnInjection)
                return ContextEntryKind.TurnInjection;
            return first != ContextEntryKind.Unknown ? first : second;
        }

        /// <summary>
        /// 判断待压缩边界内是否还有从未压缩过的对话条目。
        /// </summary>
        private bool HasNewCompressibleEntries(int compressionStart)
        {
            if (compressionStart <= 0)
                return false;

            for (int i = 0; i < compressionStart && i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry.TurnIndex > 0 && entry.EntryId > _lastCompressedEntryId)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 判断不可再压缩的固定 system[0] 与已生成压缩摘要是否已经占满 Token 预算。
        /// 只有这部分本身达到上限时，才真正需要用户切换新对话。
        /// </summary>
        private bool IsSystemAndCompressedContextAtBudget()
        {
            if (TokenBudget <= 0)
                return false;

            string? systemPrompt = _fixedSystemPrompt ?? BuildFinalSystemPrompt();
            int systemTokens = EstimateTokens(systemPrompt);
            int compressedTokens = EstimateTokens(
                ContextCompressorService.BuildCompressedContextText(_history.CompressedSummaries));
            int irreducibleTokens = (int)((systemTokens + compressedTokens) * _calibrationFactor);
            return irreducibleTokens >= TokenBudget;
        }

        /// <summary>
        /// 标记需要在当前 Agent 工作流结束后提示用户切换新对话。
        /// </summary>
        private void MarkConversationResetNeeded(string reason)
        {
            if (_conversationResetNoticePending)
                return;

            _conversationResetNoticePending = true;
            Logger.Warn($"[ContextManager] 没有新的可压缩对话内容，已停止压缩并要求切换新对话: {reason}");
        }

        /// <summary>
        /// 消费“需要切换新对话”通知。返回 true 表示本次完整对话结束后应提示用户。
        /// </summary>
        public bool ConsumeConversationResetNotice()
        {
            bool pending = _conversationResetNoticePending;
            _conversationResetNoticePending = false;
            return pending;
        }

        /// <summary>
        /// 清除待处理的“切换新对话”通知，不修改对话历史。
        /// </summary>
        public void ClearConversationResetNotice()
        {
            _conversationResetNoticePending = false;
        }

        /// <summary>
        /// 注入前缀缓存管理器。
        /// 设置后，BuildApiMessages 时会自动检查前缀稳定性并记录漂移事件。
        /// <summary>
        /// 注入活跃文件追踪器。
        /// 设置后，BuildVolatileContextBlock 将注入 Working Set 摘要。
        /// </summary>
        public void SetActiveFileTracker(IActiveFileTracker? tracker)
        {
            _activeFileTracker = tracker;
        }

        /// <summary>
        /// 冻结系统提示词为不可变前缀。
        /// 应在会话初始化时调用一次。冻结后整个会话期间不应再调用 SetSystemPrompt()。
        /// 
        /// 这是前缀缓存优化的核心：messages[0] 的内容在冻结后永远不会改变，
        /// 确保 DeepSeek 的自动前缀缓存在每次请求时都能命中。
        /// 
        /// 冻结内容 = systemPrompt + skillContext（若存在则以换行连接）
        /// </summary>
        public void FreezeSystemPrompt()
        {
            _fixedSystemPrompt = BuildFinalSystemPrompt();
            Logger.Info($"[ContextManager] System prompt 已冻结为不可变前缀 ({_fixedSystemPrompt?.Length ?? 0} 字符)");
        }

        /// <summary>
        /// 解除系统提示词的冻结状态（只置空固定前缀，不动其他会话状态）。
        /// 场景：会话恢复（<see cref="Restore"/>）会带回旧固定前缀，但快照并不保存 system prompt 原文，
        /// 重新初始化时若不先解冻，<see cref="SetSystemPrompt"/> 会被冻结守卫忽略，
        /// 紧接着的 <see cref="FreezeSystemPrompt"/> 就会用空的 system prompt 重建出残缺前缀。
        /// </summary>
        public void ResetFrozenSystemPrompt()
        {
            _fixedSystemPrompt = null;
            Logger.Info("[ContextManager] System prompt 冻结已解除");
        }

        /// <summary>
        /// 获取已冻结的系统提示词（null = 尚未冻结）。
        /// </summary>
        public string? GetFixedSystemPrompt() => _fixedSystemPrompt;

        /// <summary>
        /// 给用户输入加上「本轮用户需求」前缀（幂等）。
        /// 前缀文案取自本地化键，未配置时原样返回。
        /// </summary>
        private static string ApplyUserRequirementPrefix(string content)
        {
            string prefix = LocalizationService.Instance["system.agent.currentUserQuestionPrefix"];
            if (string.IsNullOrWhiteSpace(prefix))
                return content;

            return content.StartsWith(prefix, StringComparison.Ordinal)
                ? content
                : prefix + content;
        }

        /// <summary>
        /// 添加用户消息。
        /// 当 Token 超出预算时触发压缩而非直接删除。
        /// </summary>
        public void AddUserMessage(string content)
            => AddUserMessage(content, null);

        /// <summary>
        /// 添加用户消息。视觉模型轮次中可以携带 <paramref name="multimodalContent"/>，
        /// 即使文本为空也仍应作为有效 user 轮次保存，避免重启后 ContextManager 被判定为空。
        /// </summary>
        public void AddUserMessage(string content, List<ChatContentPart>? multimodalContent)
        {
            bool hasText = !string.IsNullOrEmpty(content);
            bool hasMultimodal = multimodalContent is { Count: > 0 };
            if (!hasText && !hasMultimodal) return;

            // ── 安全净化：防止工具注入标记进入上下文 ──
            if (hasText)
                content = StringExtensions.SanitizeUserInput(content);

            // ── 落库时写入「本轮用户需求」前缀 ──
            //   前缀此前只在发出请求时临时加到消息副本上，_entries 里始终是裸文本。
            //   一旦同一轮内发生 Agent 移交（Handoff 走独立分支、不经过前缀逻辑），
            //   目标 Agent 就会看到一条没有任何「这是用户需求」标记的历史 user，
            //   与上一请求不一致，模型容易把中间内容或旧需求误当成本轮目标。
            //   改为落库时写入：前缀成为持久化事实，任何后续请求（含移交）自动继承，
            //   无需在每条路径上重复补写。幂等保护避免重复保存时二次叠加。
            if (hasText)
                content = ApplyUserRequirementPrefix(content);

            var normalizedMultimodalContent = CloneContentParts(multimodalContent);
            if (hasText
                && normalizedMultimodalContent is { Count: > 0 }
                && !normalizedMultimodalContent.Any(p =>
                    p.Type == "text" && string.Equals(p.Text, content, StringComparison.Ordinal)))
            {
                // 多模态消息序列化时 content 数组优先于纯文本字段。
                // 调用方通常只传图片块，因此必须把文本显式放回数组，避免文字丢失。
                normalizedMultimodalContent.Insert(0, new ChatContentPart
                {
                    Type = "text",
                    Text = content,
                });
            }

            // ──  缓存边界快照：新用户消息意味着新对话轮次，清除旧快照 ──
            if (_cacheSnapshotEntryIndex.HasValue)
            {
                Logger.Info($"[ContextManager]  新用户消息，清除缓存边界快照 (was at entry {_cacheSnapshotEntryIndex})");
                _cacheSnapshotEntryIndex = null;
            }

            // ── 写时合并连续 user 消息（仅纯文本）──
            //    连续 user 会让发送前的规则 4 不得不合并，改变消息内容并影响前缀缓存；
            //    在写入侧就直接合并，保证 _entries 里不存在相邻同角色。
            //    含多模态的轮次保持独立：视觉块需要字节级去重，这里不重复实现一套合并逻辑。
            if (hasText
                && !hasMultimodal
                && _entries.Count > 0
                && string.Equals(_entries[_entries.Count - 1].Role, "user", StringComparison.Ordinal)
                && _entries[_entries.Count - 1].MultimodalContent is not { Count: > 0 }
                && _entries[_entries.Count - 1].Kind != ContextEntryKind.TurnInjection
                && _entries[_entries.Count - 1].Kind != ContextEntryKind.FoldedTurnSummary)
            {
                var lastUserEntry = _entries[_entries.Count - 1];
                lastUserEntry.Content = string.IsNullOrWhiteSpace(lastUserEntry.Content)
                    ? content
                    : lastUserEntry.Content + ConsecutiveSameRoleMergeRule.MergeSeparator + content;
                // 合并后仍须是「真实用户输入」：上一条可能是注入型提示，被并入后不应再被折叠隐藏
                lastUserEntry.Kind = MergeEntryKind(lastUserEntry.Kind, ContextEntryKind.UserInput);

                _history.AddEstimatedTokens(EstimateTokens(content));
                _cachedDynamicBlock = BuildDynamicContextBlock();
                return;
            }

            _currentTurnIndex = Math.Max(_currentTurnIndex, TurnCount) + 1;
            // 记账口径沿用原有参数 multimodalContent（而非归一化后的副本）：
            // 归一化只补一个文本块，图片块数量一致，两者估算结果相同，故不改动既有数值口径。
            _history.AppendEntry(
                CreateEntry(
                    Role: "user",
                    Content: content,
                    MultimodalContent: normalizedMultimodalContent,
                    TurnIndex: _currentTurnIndex,
                    // 真实用户输入由本方法统一落库，无需按内容前缀反推
                    Kind: ContextEntryKind.UserInput),
                EstimateTokens(content) + EstimateMultimodalTokens(multimodalContent));

            // ──  v1.1.11：冻结动态上下文块，确保同轮次内后续API调用
            //     messages[2] 内容不变 → DeepSeek前缀缓存可持续命中。──
            _cachedDynamicBlock = BuildDynamicContextBlock();
        }

        /// <summary>
        /// 添加助手消息。
        /// </summary>
        /// <param name="content">回复内容</param>
        /// <param name="reasoningContent">思维链内容（思考模式下）</param>
        /// <param name="toolCalls">工具调用列表（可为 null）</param>
        /// <param name="preserveOnFold">
        /// 同一用户轮次后续再次折叠时是否保留该 assistant 输出。
        /// 用于保留 Plan 调整/规划的最终输出，避免进入 Edit 执行后被当作中间过程隐藏。
        /// </param>
        public void AddAssistantMessage(string? content, string? reasoningContent = null, List<ToolCall>? toolCalls = null)
            => AddAssistantMessage(content, reasoningContent, toolCalls, preserveOnFold: false);

        /// <inheritdoc cref="AddAssistantMessage(string?, string?, List{ToolCall}?)"/>
        public void AddAssistantMessage(
            string? content,
            string? reasoningContent,
            List<ToolCall>? toolCalls,
            bool preserveOnFold)
        {
            // 不裁剪：官方要求思考模式下后续请求继续回传历史 reasoning_content。
            // 落库/落内存时截断会违反该要求，仅做超限告警，便于观察实际体量。
            ReasoningTextPolicy.WarnIfOversized(reasoningContent);

            // ──  前缀缓存优化：写时合并连续 assistant 消息 ──
            //     如果上一条也是 assistant，合并内容而非新增条目，
            //     避免 BuildApiMessages 产生连续 assistant 消息，进而触发 ChatStreamAsync
            //     的合并逻辑修改消息内容 → 破坏 DeepSeek Prefix Cache 前缀。
            //
            //     覆盖两种场景：
            //     A. 两条纯文本 assistant（均无 tool_calls）→ 合并文本
            //     B. 前条有 tool_calls + 本条纯文本 → 合并文本到前条（保留 tool_calls）
            //        这是 Agent 工具调用循环中的常见模式：AI 先发起工具调用，再输出文本响应
            if (_entries.Count > 0)
            {
                var last = _entries[_entries.Count - 1];
                if (last.Role == "assistant")
                {
                    bool lastHasTc = last.ToolCalls != null && last.ToolCalls.Count > 0;
                    bool currHasTc = toolCalls != null && toolCalls.Count > 0;

                    // 场景 A：两条都是纯文本 assistant → 合并
                    // 场景 B：前条有 tool_calls，本条是纯文本 → 合并文本到前条（保留 tool_calls 结构）
                    if (!currHasTc)
                    {
                        // ── 幂等保护：完全相同的正文不重复追加 ──
                        //   工具循环终止时已把最终答复写入 _entries，UI 收尾
                        //   （SyncAgentResponseToTreeAndContextAsync）会再写一次同样的正文。
                        //   若不拦截，同一段回答会被拼接成 "正文\n\n---\n\n正文"，
                        //   既浪费 token 又让下一轮看到重复内容。
                        if (!string.IsNullOrWhiteSpace(content)
                            && string.Equals(last.Content, content, StringComparison.Ordinal))
                        {
                            last.PreserveOnFold = last.PreserveOnFold || preserveOnFold;
                            if (!string.IsNullOrWhiteSpace(reasoningContent))
                                last.ReasoningContent = reasoningContent;
                            return;
                        }

                        last.PreserveOnFold = last.PreserveOnFold || preserveOnFold;

                        // 合并文本内容到前条 assistant
                        if (!string.IsNullOrWhiteSpace(content))
                        {
                            last.Content = string.IsNullOrWhiteSpace(last.Content)
                                ? content
                                : last.Content + "\n\n---\n\n" + content;
                        }
                        // 如果后者有 reasoning_content，保留后者
                        if (!string.IsNullOrWhiteSpace(reasoningContent))
                            last.ReasoningContent = reasoningContent;
                        _history.AddEstimatedTokens(EstimateTokens(content));
                        if (!string.IsNullOrEmpty(reasoningContent))
                            _history.AddEstimatedTokens(EstimateTokens(reasoningContent));

                        // ── 诊断：记录非标准合并场景 ──
                        if (lastHasTc)
                        {
                            Logger.Info($"[ContextManager] 写时合并 assistant: 前条有 tool_calls({last.ToolCalls!.Count}个), " +
                                $"本条纯文本({content?.Length ?? 0}chars) → 合并到前条");
                        }
                        return;
                    }
                    // 场景 C：前条纯文本 + 本条有 tool_calls → 不应合并（语义上 tool_calls 不应在文本之后）
                    // 保持独立条目，由 BuildApiMessages 自然处理
                }
            }

            if (!TryCreateEntry(out var assistantEntry,
                Role: "assistant",
                Content: content,
                ReasoningContent: reasoningContent,
                ToolCalls: toolCalls,
                HasToolCalls: toolCalls != null && toolCalls.Count > 0,
                TurnIndex: _currentTurnIndex > 0 ? _currentTurnIndex : TurnCount,
                PreserveOnFold: preserveOnFold))
            {
                // 空壳 assistant 不落库：这正是发送前规则 2 原本要清理的消息
                return;
            }

            _history.AppendEntry(
                assistantEntry!,
                EstimateTokens(content)
                    + (string.IsNullOrEmpty(reasoningContent) ? 0 : EstimateTokens(reasoningContent)));
        }

        /// <summary>
        /// 添加纯文本工具调用结果（tool 角色消息）。
        /// </summary>
        public void AddToolResult(string toolCallId, string toolName, string result)
            => AddToolResult(toolCallId, toolName, result, null);

        /// <summary>
        /// 添加工具调用结果；视觉工具返回的图片必须与文本一起写入历史，
        /// 否则下一次从 ContextManager 重建请求时 content 数组会退化成字符串，
        /// 既丢失图片，也会破坏后续请求的稳定前缀缓存。
        /// </summary>
        public void AddToolResult(
            string toolCallId,
            string toolName,
            string result,
            List<ChatContentPart>? multimodalContent)
        {
            var normalizedMultimodalContent = CloneContentParts(multimodalContent);
            if (!string.IsNullOrEmpty(result)
                && normalizedMultimodalContent is { Count: > 0 }
                && !normalizedMultimodalContent.Any(p =>
                    p.Type == "text" && string.Equals(p.Text, result, StringComparison.Ordinal)))
            {
                // 调用方只传图片块时补回文本，保证工具结果在 UI、日志与 API 三处语义一致。
                normalizedMultimodalContent.Insert(0, new ChatContentPart
                {
                    Type = "text",
                    Text = result,
                });
            }

            if (!TryCreateEntry(out var toolEntry,
                Role: "tool",
                Content: result,
                MultimodalContent: normalizedMultimodalContent,
                ToolCallId: toolCallId,
                Name: toolName,
                TurnIndex: _currentTurnIndex > 0 ? _currentTurnIndex : TurnCount))
            {
                // 缺 tool_call_id 的工具结果无法与 assistant 声明配对，落库只会让上游 400
                return;
            }

            _history.AppendEntry(
                toolEntry!,
                EstimateTokens(result) + EstimateMultimodalTokens(normalizedMultimodalContent));
        }

        /// <summary>
        /// 添加自定义角色消息（如 skill 指令注入的 system 消息）。
        /// 这些消息不计入 turn 管理。
        /// </summary>
        /// <param name="role">消息角色。</param>
        /// <param name="content">消息内容。</param>
        /// <param name="turnIndex">
        /// 归属轮次；默认 -1（不属于任何轮次）。
        /// 传入具体轮次时该条目会随该轮一起参与压缩/裁剪，但仍不计入 <see cref="TurnCount"/>。
        /// </param>
        public void AddCustomMessage(string role, string content, int turnIndex = -1)
        {
            if (string.IsNullOrEmpty(content)) return;

            _history.AppendEntry(
                CreateEntry(
                    Role: role,
                    Content: content,
                    TurnIndex: turnIndex),
                EstimateTokens(content));
        }

        /// <summary>
        /// 把 Agent 内部阶段提示词（如 Plan 的发现/对齐/设计提示词）写入历史条目。
        /// <para>
        /// 写入后 role 为 <c>user</c>，因此能参与 <see cref="ResolveRecentTurnsStartIndex"/> 的 user 边界计数，
        /// 使后续阶段可以按「最近 N 轮」取到前面阶段提出的要求与工具结果；
        /// 同时用 <see cref="ContextEntry.IsInternalStagePrompt"/> 与真实用户输入区分。
        /// </para>
        /// <para>
        /// 注意：TurnIndex 固定为 -1，不增加 <see cref="TurnCount"/>，避免污染轮次计数与压缩边界。
        /// </para>
        /// </summary>
        /// <param name="content">阶段提示词文本；为空或全空白时直接忽略。</param>
        public void AddInternalStageMessage(string content)
        {
            if (string.IsNullOrWhiteSpace(content)) return;

            // 复用既有写入路径（role=user、TurnIndex=-1），再把刚追加的条目标记为内部阶段提示词。
            AddCustomMessage("user", content, -1);

            if (_entries.Count > 0)
                _entries[_entries.Count - 1].IsInternalStagePrompt = true;
        }

        /// <summary>
        /// 当前轮次序号（最后一条真实 user 的 TurnIndex）；无真实轮次时返回 -1。
        /// 供轮次收尾的折叠调度等外部只读消费。
        /// </summary>
        public int CurrentTurnIndex
        {
            get
            {
                if (_currentTurnIndex > 0)
                    return _currentTurnIndex;

                for (int i = _entries.Count - 1; i >= 0; i--)
                {
                    if (_entries[i].Role == "user" && _entries[i].TurnIndex > 0)
                        return _entries[i].TurnIndex;
                }
                return -1;
            }
        }

        #endregion

        #region Core API — 构建 API 消息

        /// <summary>
        /// 构建发送给 DeepSeek API 的完整消息列表。
        /// 委托给 BuildApiMessagesCore(0)。
        /// </summary>
        public List<ChatApiMessage> BuildApiMessages()
        {
            return BuildRequest(RequestScope.Full);
        }

        /// <summary>
        /// 构建「完整 API 消息历史 + 子任务尾部」的消息数组，供记忆总结等 UI 侧子任务复用主对话完整上下文。
        /// 结构：[0] 稳定前缀 + [1] 动态块（记忆注入）+ [2..] 完整历史 + [user 子任务提示] + [system 子任务指令]。
        /// 末尾原为 system 时以新对象整体替换，否则直接追加，保证尾部签名恒为 [user][system]。
        /// </summary>
        /// <param name="userPrompt">追加到末尾的 user 提示（子任务指令正文）。</param>
        /// <param name="systemPrompt">子任务 system 指令；替换或追加到消息数组最末。</param>
        /// <returns>新构建的消息列表；不修改内部历史条目对象，也不影响后续主对话请求。</returns>
        /// <remarks>
        /// <b>子任务尾提示一律不落库</b>：记忆判定、总结润色等属于主流程之外的一次性脚手架，
        /// 其提示词与返回结果都不应进入 <c>_entries</c>，否则会污染下一轮主对话历史
        /// （模型会把「记忆管理助手」的问答当成本轮对话的一部分）。
        /// 因此本方法只构建请求，绝不写历史。
        /// </remarks>
        public List<ChatApiMessage> BuildApiMessagesWithSubTaskPrompt(string userPrompt, string systemPrompt)
        {
            return BuildRequest(RequestScope.SubTask(userPrompt, systemPrompt));
        }

        /// <summary>
        /// 构建子任务共享前缀：完整 API 历史，但不含任何子任务尾部提示。
        /// <para>
        /// 供多个并发子任务复用同一份上下文（只构建一次），各自再追加不同的尾部提示，
        /// 从而命中同一 Prefix Cache 并避免重复构建长历史。
        /// </para>
        /// <para>与 <see cref="BuildApiMessages"/> 等价，同样不写历史、不落库。</para>
        /// </summary>
        /// <returns>新的消息列表（[稳定 system][动态块][完整历史]）；不修改内部历史条目。</returns>
        public List<ChatApiMessage> BuildSubTaskSharedPrefix()
        {
            return BuildApiMessages();
        }

        /// <summary>
        /// 基于共享前缀深拷贝后追加子任务尾部 [user][system]，语义与
        /// <see cref="BuildApiMessagesWithSubTaskPrompt"/> 的尾部签名保持一致。
        /// <para>
        /// 深拷贝保证并发子任务之间互不干扰：各自持有独立的消息对象，
        /// 修改一方的尾部不会影响另一方或原始前缀。
        /// </para>
        /// </summary>
        /// <param name="prefix">共享前缀消息（由 <see cref="BuildSubTaskSharedPrefix"/> 构建）。</param>
        /// <param name="userPrompt">追加到尾部的 user 提示。</param>
        /// <param name="systemPrompt">放到最末的 system 指令。</param>
        /// <returns>新的消息列表；不修改 <paramref name="prefix"/> 中的任何对象。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="prefix"/> 为 null。</exception>
        public List<ChatApiMessage> BuildSubTaskMessagesFromPrefix(
            List<ChatApiMessage> prefix, string userPrompt, string systemPrompt)
        {
            if (prefix == null)
                throw new ArgumentNullException(nameof(prefix));

            var messages = ChatMessageCloner.CloneAll(prefix);
            AppendSubTaskTail(messages, userPrompt ?? string.Empty, systemPrompt ?? string.Empty);
            return messages;
        }

        /// <summary>
        /// 将「本次实际发出的消息列表」与内部历史对账，把**主流程**脱节消息补写进 <c>_entries</c>。
        ///
        /// ── 不变量 ──
        /// <c>_entries</c> 必须完整包含主流程发出过的每一条消息（任何一条都不能缺），
        /// 且必须**完全不含**一次性子任务（记忆判定、总结润色、路由）的提示词与返回结果。
        ///
        /// ── 为什么需要它 ──
        /// 正常请求由 <see cref="BuildApiMessages"/> 从 <c>_entries</c> 重建，但有几类主流程内容
        /// 只在请求副本上临时存在、从不落库：
        ///   1. Handoff 分支插入的 volatile 上下文块（当前解决方案 / Git / IDE 快照）；
        ///   2. Handoff 目标 Agent 的任务提示（「[当前任务目标] 你是一个 Edit Agent…」）；
        ///   3. Agent 专属行为指令（末尾 system）。
        /// 这些一旦不入库，从 <c>_entries</c> 重建历史的链路（子任务、会话持久化、重启恢复）
        /// 就会看到一份「缺了几条」的历史：既丢上下文，也让前缀缓存从缺失点断裂。
        ///
        /// ── 对账算法 ──
        /// 以「角色 + 内容（assistant 另比 tool_calls id 集合、tool 另比 tool_call_id）」做
        /// 贪心顺序匹配：为每条已发出消息找到匹配条目即前移；找不到匹配的即为脱节消息。
        /// 补写前先向后寻找仍能在 <c>_entries</c> 中命中的发送消息：存在后续锚点时就插到该条目之前，
        /// 不存在时才追加到末尾。这样既维持发送顺序，也不会因游标跳到末尾而把后续历史整段重复补写。
        /// 结构性前缀（稳定 system / 动态块）不参与条目匹配，天然被跳过。
        ///
        /// 幂等：同一条消息重复对账不会重复写入（第二次会匹配到已补写的条目）。
        /// </summary>
        /// <param name="sentMessages">实际发送给 API 的消息列表（清洗后的最终版本）。</param>
        /// <returns>补写的条目数。</returns>
        public int SyncSentMessagesToHistory(IReadOnlyList<ChatApiMessage>? sentMessages)
        {
            if (sentMessages == null || sentMessages.Count == 0)
                return 0;

            // ── 正在压缩时不对账：压缩会重排 _entries，此时写入会与压缩边界冲突 ──
            if (_isCompressing)
                return 0;

            // ── 匹配范围必须覆盖全部条目 ──
            //     不能用 _cacheSnapshotEntryIndex 截断：缓存边界快照只约束"本次渲染哪些条目"，
            //     而 Handoff 分支恰好会在快照之后把身份边界提示等写入 _entries。
            //     若用快照下标当上界，刚写下的那条就落在快照范围外、匹配不到，
            //     于是被判为"脱节内容"再补一份 —— 这正是 152 号请求 [48][49] 相邻重复的成因。
            int entryLimit = _entries.Count;
            int appended = 0;
            int multimodalUpgraded = 0;
            int cursor = 0;      // _entries 扫描游标：已匹配到的条目下标

            // ── 跳过结构性前缀（[0] 稳定系统提示词、[1] 动态上下文块）──
            //     这两条由 BuildApiMessagesSnapshot 每次从字段重新生成，不是历史条目；
            //     若把它们当脱节消息补写，下一轮就会在历史里重放一遍，与前缀重复。
            string? stablePrompt = BuildStableSystemPrompt();
            string? dynamicBlockForMatch = _cachedDynamicBlock ?? BuildDynamicContextBlock();
            int structuralSkip = 0;
            foreach (var msg in sentMessages)
            {
                if (msg?.Role != "system")
                    break;
                bool isStable = !string.IsNullOrEmpty(stablePrompt)
                    && string.Equals(msg.Content, stablePrompt, StringComparison.Ordinal);
                bool isDynamic = !string.IsNullOrEmpty(dynamicBlockForMatch)
                    && string.Equals(msg.Content, dynamicBlockForMatch, StringComparison.Ordinal);
                if (!isStable && !isDynamic)
                    break;
                structuralSkip++;
            }

            // ── 兜底：前缀已漂移时，跳过「起始处未匹配的 system」──
            //     动态块内容在本轮内可能被重建（记忆刷新、语言守卫、压缩摘要、新用户消息落库），
            //     于是发送列表里的那份与当前字段不再逐字相等。若把它当成脱节内容补写，
            //     游标会跳到 _entries 末尾，导致其后所有历史消息都匹配不到而被整段复制
            //     （线上 26/27：Ask 阶段 [3..15] 与 [21..33] 逐字节重复）。
            //     system 前缀永远由字段重建，绝不作为历史补写。
            while (structuralSkip < sentMessages.Count
                && string.Equals(sentMessages[structuralSkip]?.Role, "system", StringComparison.Ordinal))
            {
                structuralSkip++;
            }

            // 当前轮次：补写条目归属最近一条真实 user 的轮次，避免凭空造轮
            int currentTurn = CurrentTurnIndex;

            // 最后一条 user 的位置：用于区分「历史内容」与「请求尾部提示」。
            // 尾部 system（Agent 行为指令、路由边界）在每次请求都会重新生成，
            // 若参与重放会随请求数无限累积，故只登记不重放。
            int lastUserSentIndex = -1;
            for (int i = sentMessages.Count - 1; i >= 0; i--)
            {
                if (string.Equals(sentMessages[i]?.Role, "user", StringComparison.Ordinal))
                {
                    lastUserSentIndex = i;
                    break;
                }
            }

            for (int i = structuralSkip; i < sentMessages.Count; i++)
            {
                var msg = sentMessages[i];
                if (msg == null || string.IsNullOrEmpty(msg.Role))
                    continue;

                // ── 空壳消息（无内容、无工具调用）不落库，与 BuildApiMessagesSnapshot 的跳过规则一致 ──
                //    用 IsNullOrWhiteSpace：仅含空格/换行的占位 user 同样不落库，
                //    否则会在历史中留下空白 user，干扰同角色合并与轮次统计。
                bool hasBody = HasMessageBody(msg);
                if (!hasBody)
                    continue;

                // ── 在条目中寻找匹配（限界内、顺序前移）──
                int matched = FindMatchingEntryIndex(
                    msg,
                    cursor,
                    entryLimit,
                    out bool matchedWholeEntry);
                if (matched >= 0)
                {
                    // 兼容旧历史：此前工具结果只落文本，实际请求却携带了图片块。
                    // 同一 tool_call 已被匹配时不要追加重复消息，而是用发送快照补齐缺失的多模态内容。
                    var matchedEntry = _entries[matched];
                    if (string.Equals(matchedEntry.Role, "tool", StringComparison.Ordinal)
                        && msg.MultimodalContent is { Count: > 0 }
                        && matchedEntry.MultimodalContent is not { Count: > 0 })
                    {
                        matchedEntry.MultimodalContent = CloneContentParts(msg.MultimodalContent);
                        multimodalUpgraded++;
                    }

                    cursor = matchedWholeEntry ? matched + 1 : matched;
                    continue;
                }

                // ── user 提示去重（尾部 + 注入型）──
                //     ① 尾部：Edit 步骤推进等路径（BuildContextAwareMessages 的
                //        deduplicateCurrentUser=false）每轮工具循环请求都会在发送列表尾部重新追加
                //        同一条「当前任务目标」提示；对账游标此时已越过历史中的同内容条目，
                //        不跳过就会反复补写（线上请求曾出现 12 份相同步骤提示，占整个请求约 25%）。
                //     ② 注入型：步骤清单 / 步骤提示等一次性提示插在最后一条 user 之前（非尾部），
                //        游标错位时同样会被每步重新补写一份（曾出现 3 份「本计划共 4 步」）。
                //        它们不带「本轮用户需求」前缀，据此与真实用户原文区分。
                //     命中即视为已登记：不新增条目、不做同角色合并、cursor 不动。
                if ((i == lastUserSentIndex || IsInjectedUserPrompt(msg))
                    && IsDuplicateUserPromptEntry(msg))
                    continue;

                // ── 同内容 system 提示不重复补写 ──
                //    Handoff 身份边界提示先由 AddCustomMessage 落库一份、发送列表再带一份；
                //    匹配游标错位时会被当作脱节消息再补一份，形成相邻重复。
                //    system 提示是固定指令，同内容重复几乎必为重复注入，故历史已有即跳过。
                if (string.Equals(msg.Role, "system", StringComparison.Ordinal)
                    && HasSystemMessage(msg.Content))
                    continue;

                // ── 未匹配 → 主流程脱节内容，补写（不变量：主流程消息一条都不能缺）──
                //     · user（Handoff 任务提示、Edit 步骤提示）归属当前轮次，不新开轮次；
                //     · volatile 快照（当前解决方案 + Git/IDE）参与重放，并标记 IsVolatileSnapshot，
                //       使 PersistCurrentVolatileSnapshot 的同轮幂等判断能识别它、不再重复固化；
                //     · 尾部 system（Agent 行为指令、路由边界）只登记不重放：
                //       它们每次请求都会在尾部重新生成，重放会随请求数无限累积。
                bool isTailSystem = string.Equals(msg.Role, "system", StringComparison.Ordinal)
                    && i > lastUserSentIndex;
                bool isVolatile = IsVolatileSnapshotContent(msg.Content);

                // ── 同轮只保留一份 volatile 快照 ──
                //     易变块内含 Active File / Cursor / Git HEAD，每次请求文本都不同，
                //     逐字匹配无法命中，若仍补写则会在历史中段堆出多份内容各异的 system 块，
                //     使前缀缓存从其后全部失效。故同轮已有任一份 volatile 快照时不再补写。
                if (isVolatile && HasVolatileSnapshotInCurrentTurn(msg.Content))
                    continue;

                // ── 折叠轮次：轮内注入补写应插到该轮总结之前 ──
                //     折叠只把工具循环收成一条总结，之后步骤推进才补写的轮内注入
                //     （步骤清单、步骤提示、volatile 快照）若照常追加到末尾就会落在总结之后，
                //     回放呈现「总结 → 后续注入」的错序。此处插到总结条目之前，
                //     维持「注入 → 总结 → 最终输出」，并跳过同角色合并以免注入内容并入总结文本。
                //     工具循环的 assistant/tool 脱节消息不参与：折叠隐藏条目仍在 _entries 中
                //     参与匹配，不会走到这里。
                bool isInjectionCandidate = string.Equals(msg.Role, "user", StringComparison.Ordinal)
                    || string.Equals(msg.Role, "system", StringComparison.Ordinal);
                int foldedSummaryIndex = isInjectionCandidate
                    ? FindFoldedTurnSummaryIndex(currentTurn)
                    : -1;
                if (foldedSummaryIndex >= 0)
                {
                    if (TryCreateEntry(out var foldedTurnEntry,
                        Role: msg.Role,
                        Content: msg.Content,
                        MultimodalContent: CloneContentParts(msg.MultimodalContent),
                        ReasoningContent: msg.ReasoningContent,
                        ToolCalls: CloneToolCalls(msg.ToolCalls),
                        HasToolCalls: msg.ToolCalls is { Count: > 0 },
                        ToolCallId: msg.ToolCallId,
                        Name: msg.Name,
                        TurnIndex: currentTurn,
                        IsVolatileSnapshot: isVolatile,
                        Replay: !isTailSystem))
                    {
                        // 本路径结尾会用 RecalculateEstimatedTokens 整体重算，因此不传增量
                        _history.InsertEntry(foldedSummaryIndex, foldedTurnEntry!);
                        // 插入后总结及其后条目整体后移一位。游标停在插入条目之后，
                        // 后续已存在的历史仍可继续顺序匹配，不能直接跳到末尾。
                        entryLimit++;
                        cursor = foldedSummaryIndex + 1;
                        appended++;
                    }
                    continue;
                }

                // ── 后续仍有已落库消息时，按锚点插入而不是追加到末尾 ──
                //     对账扫描游标只能前进，不能因某条脱节消息补写而越过后面尚未核对的现有条目。
                //     否则本次请求余下消息都会被误判为缺失并重复写入，且下一轮会复制更长的尾巴。
                int insertionAnchor = FindNextMatchingAnchor(
                    sentMessages,
                    i + 1,
                    cursor,
                    entryLimit);

                // tool 结果写入历史前必须确实属于插入点之前紧邻的 assistant(tool_calls) 声明链。
                // 对账失配时宁可拒绝补写，也不能把旧工具结果追加到 user/重复声明之后。
                int toolDeclarationBoundary = insertionAnchor >= 0 ? insertionAnchor : _entries.Count;
                if (string.Equals(msg.Role, "tool", StringComparison.Ordinal)
                    && !HasActiveToolCallDeclaration(msg.ToolCallId, toolDeclarationBoundary))
                {
                    Logger.Warn(
                        $"[ContextManager] 对账拒绝补写错序 tool 消息: tool_call_id={msg.ToolCallId ?? "<null>"}");
                    continue;
                }

                if (insertionAnchor >= 0)
                {
                    if (TryCreateEntry(out var anchoredEntry,
                        Role: msg.Role,
                        Content: msg.Content,
                        MultimodalContent: CloneContentParts(msg.MultimodalContent),
                        ReasoningContent: msg.ReasoningContent,
                        ToolCalls: CloneToolCalls(msg.ToolCalls),
                        HasToolCalls: msg.ToolCalls is { Count: > 0 },
                        ToolCallId: msg.ToolCallId,
                        Name: msg.Name,
                        TurnIndex: currentTurn,
                        IsVolatileSnapshot: isVolatile,
                        Replay: !isTailSystem))
                    {
                        // 本路径结尾会用 RecalculateEstimatedTokens 整体重算，因此不传增量
                        _history.InsertEntry(insertionAnchor, anchoredEntry!);
                        entryLimit++;
                        cursor = insertionAnchor + 1;
                        appended++;
                    }
                    continue;
                }

                // ── 同角色合并：历史里不能出现相邻 user/assistant ──
                //    tool 角色连续是正常的（多个工具结果相邻），不参与合并。
                //    任一方含多模态时保持独立：视觉块需要字节级去重，此处不重复实现一套合并逻辑。
                bool mergeableRole = string.Equals(msg.Role, "user", StringComparison.Ordinal)
                    || string.Equals(msg.Role, "assistant", StringComparison.Ordinal);
                // TurnInjection user（步骤清单、步骤提示等）必须保持独立：它们在同一步骤首轮请求中
                // 就是两条相邻 user，合并后会让下一步从历史重建时在合并位置改变前缀，导致缓存全断。
                ContextEntryKind? incomingKind = null;
                bool keepInjectedUsersSeparate = false;
                if (mergeableRole
                    && string.Equals(msg.Role, "user", StringComparison.Ordinal)
                    && _entries.Count > 0)
                {
                    incomingKind = ResolveEntryKind(
                        msg.Role,
                        msg.Content,
                        msg.MultimodalContent,
                        isVolatile);
                    keepInjectedUsersSeparate =
                        _entries[_entries.Count - 1].Kind == ContextEntryKind.TurnInjection
                        || incomingKind == ContextEntryKind.TurnInjection
                        || _entries[_entries.Count - 1].Kind == ContextEntryKind.FoldedTurnSummary
                        || incomingKind == ContextEntryKind.FoldedTurnSummary;
                }
                if (mergeableRole
                    && !keepInjectedUsersSeparate
                    && _entries.Count > 0
                    && string.Equals(_entries[_entries.Count - 1].Role, msg.Role, StringComparison.Ordinal)
                    && msg.MultimodalContent is not { Count: > 0 }
                    && _entries[_entries.Count - 1].MultimodalContent is not { Count: > 0 })
                {
                    var lastSameRoleEntry = _entries[_entries.Count - 1];
                    lastSameRoleEntry.Kind = MergeEntryKind(
                        lastSameRoleEntry.Kind,
                        incomingKind ?? ResolveEntryKind(msg.Role, msg.Content, msg.MultimodalContent, isVolatile));

                    if (!string.IsNullOrWhiteSpace(msg.Content))
                    {
                        lastSameRoleEntry.Content = string.IsNullOrWhiteSpace(lastSameRoleEntry.Content)
                            ? msg.Content
                            : lastSameRoleEntry.Content + ConsecutiveSameRoleMergeRule.MergeSeparator + msg.Content;
                    }

                    // assistant 的 tool_calls 取并集：连续同角色常由「纯文本 + 工具调用」分两次写入造成，
                    // 取并集才能保住两份声明的 tool_call_id，否则其后的 tool 消息会变成孤儿。
                    if (msg.ToolCalls is { Count: > 0 })
                    {
                        lastSameRoleEntry.ToolCalls ??= new List<ToolCall>();
                        foreach (var incomingCall in msg.ToolCalls)
                        {
                            bool alreadyDeclared = lastSameRoleEntry.ToolCalls
                                .Any(existing => string.Equals(existing.Id, incomingCall.Id, StringComparison.Ordinal));
                            if (!alreadyDeclared)
                                lastSameRoleEntry.ToolCalls.Add(incomingCall);
                        }
                        lastSameRoleEntry.HasToolCalls = true;
                    }

                    if (!string.IsNullOrWhiteSpace(msg.ReasoningContent))
                        lastSameRoleEntry.ReasoningContent = msg.ReasoningContent;

                    cursor = _entries.Count;
                    continue;
                }

                if (!TryCreateEntry(out var syncedEntry,
                    Role: msg.Role,
                    Content: msg.Content,
                    MultimodalContent: CloneContentParts(msg.MultimodalContent),
                    ReasoningContent: msg.ReasoningContent,
                    ToolCalls: CloneToolCalls(msg.ToolCalls),
                    HasToolCalls: msg.ToolCalls is { Count: > 0 },
                    ToolCallId: msg.ToolCallId,
                    Name: msg.Name,
                    TurnIndex: currentTurn,
                    IsVolatileSnapshot: isVolatile,
                    Replay: !isTailSystem))
                {
                    continue;
                }

                // 本路径结尾会用 RecalculateEstimatedTokens 整体重算，
                // 因此不传增量，避免与重算重复记账。
                _history.AppendEntry(syncedEntry!);

                cursor = _entries.Count;
                appended++;
            }

            if (appended > 0 || multimodalUpgraded > 0)
            {
                RecalculateEstimatedTokens();

                if (appended > 0)
                {
                    Logger.Info($"[ContextManager] 主流程对账：补写 {appended} 条脱节消息进 _entries（当前 {MessageCount} 条 / {TurnCount} 轮）");
                }

                if (multimodalUpgraded > 0)
                {
                    Logger.Info($"[ContextManager] 主流程对账：为 {multimodalUpgraded} 条工具结果补齐多模态内容");
                }
            }

            return appended;
        }

        /// <summary>
        /// 判断发送消息是否有可供对账落库的正文或工具结构。
        /// </summary>
        private static bool HasMessageBody(ChatApiMessage msg)
        {
            return !string.IsNullOrWhiteSpace(msg.Content)
                || msg.MultimodalContent is { Count: > 0 }
                || msg.ToolCalls is { Count: > 0 }
                || (string.Equals(msg.Role, "tool", StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(msg.ToolCallId));
        }

        /// <summary>
        /// 从发送列表当前位置向后查找第一个能在历史中命中的条目，作为脱节消息的插入锚点。
        /// </summary>
        /// <param name="sentMessages">本次实际发送的完整消息列表。</param>
        /// <param name="startSentIndex">从该发送消息下标（含）开始向后查找。</param>
        /// <param name="fromEntryIndex">历史扫描起始下标。</param>
        /// <param name="entryLimit">参与匹配的历史上界（不含）。</param>
        /// <returns>命中条目下标；后续已无已落库消息时返回 -1。</returns>
        private int FindNextMatchingAnchor(
            IReadOnlyList<ChatApiMessage> sentMessages,
            int startSentIndex,
            int fromEntryIndex,
            int entryLimit)
        {
            for (int sentIndex = startSentIndex; sentIndex < sentMessages.Count; sentIndex++)
            {
                var candidate = sentMessages[sentIndex];
                if (candidate == null
                    || string.IsNullOrEmpty(candidate.Role)
                    || !HasMessageBody(candidate))
                {
                    continue;
                }

                int matched = FindMatchingEntryIndex(
                    candidate,
                    fromEntryIndex,
                    entryLimit,
                    out _);
                if (matched >= 0)
                    return matched;
            }

            return -1;
        }

        #region Core API — 轮次工具循环折叠

        /// <summary>
        /// 判断指定轮次是否包含可折叠的工具循环记录（存在于回放中的 assistant 携带 ToolCalls 的条目）。
        /// </summary>
        /// <param name="turnIndex">轮次序号（1-based，对应 <see cref="ContextEntry.TurnIndex"/>）。</param>
        /// <returns>true 表示该轮仍有参与回放的工具循环，需要触发总结与折叠；纯文本轮或已折叠且无新增时返回 false。</returns>
        /// <remarks>
        /// 只统计 <c>Replay == true</c> 的条目：折叠后被隐藏的记录不再算数，
        /// 但 Handoff 后续阶段在同一 TurnIndex 追加的新工具循环仍会返回 true，
        /// 从而能触发「增量折叠」。
        /// </remarks>
        public bool TurnHasToolLoop(int turnIndex)
        {
            if (turnIndex <= 0) return false;

            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry == null || entry.TurnIndex != turnIndex || !entry.Replay)
                    continue;

                if (entry.HasToolCalls || entry.ToolCalls is { Count: > 0 })
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 取得所有仍包含可折叠工具循环记录的轮次序号（升序去重）。
        /// </summary>
        /// <returns>待折叠轮次序号列表；无待折叠轮次时返回空列表。</returns>
        /// <remarks>
        /// 判定口径与 <see cref="TurnHasToolLoop"/> 一致：只统计 <c>Replay == true</c> 的条目。
        /// 用于轮次收尾时一次性折叠「被用户引导打断而新开轮次」遗留的旧轮次工具循环，
        /// 避免旧轮次的工具记录因新轮次开启而失去唯一的折叠时机。
        /// </remarks>
        public List<int> GetTurnIndexesPendingFold()
        {
            // 用 SortedSet 顺带完成去重与升序，多轮折叠按轮次顺序串行执行
            var pending = new SortedSet<int>();

            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry == null || !entry.Replay || entry.TurnIndex <= 0)
                    continue;

                if (entry.HasToolCalls || entry.ToolCalls is { Count: > 0 })
                    pending.Add(entry.TurnIndex);
            }

            return new List<int>(pending);
        }

        /// <summary>
        /// 取得「已折叠轮次 → 折叠总结条目下标」的映射，按需构建并随历史写入版本失效。
        /// </summary>
        /// <returns>映射实例（只读消费，调用方不得修改）。</returns>
        /// <remarks>
        /// 折叠判定原本每次调用都要全表扫描，而压缩路径在循环里逐条调用
        /// （<see cref="IsFoldedTurnEntry"/>），长会话下退化成 O(n²)。
        /// 映射每个历史版本只重建一次；同一轮取首条命中，
        /// 与原先 <see cref="FindFoldedTurnSummaryIndex"/> 的返回语义保持一致。
        /// </remarks>
        private Dictionary<int, int> GetFoldedTurnIndexMap()
        {
            int version = _history.Version;
            if (_foldedTurnIndexMap != null && _foldedTurnIndexMapVersion == version)
                return _foldedTurnIndexMap;

            var map = new Dictionary<int, int>();
            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry == null || !entry.Replay || entry.TurnIndex <= 0)
                    continue;

                if (!IsFoldedSummaryEntry(entry))
                    continue;

                // 同一轮只取首条命中：与原 FindFoldedTurnSummaryIndex 的首个匹配语义一致
                if (!map.ContainsKey(entry.TurnIndex))
                    map[entry.TurnIndex] = i;
            }

            _foldedTurnIndexMap = map;
            _foldedTurnIndexMapVersion = version;
            return map;
        }

        /// <summary>
        /// 查找指定轮次折叠总结条目在 <c>_entries</c> 中的下标。
        /// </summary>
        /// <param name="turnIndex">轮次序号（1-based）。</param>
        /// <returns>总结条目的下标；该轮未折叠时返回 -1。</returns>
        private int FindFoldedTurnSummaryIndex(int turnIndex)
        {
            if (turnIndex <= 0)
                return -1;

            return GetFoldedTurnIndexMap().TryGetValue(turnIndex, out int index) ? index : -1;
        }

        /// <summary>
        /// 判断指定轮次是否已经被折叠（该轮已存在折叠总结条目）。
        /// </summary>
        /// <param name="turnIndex">轮次序号（1-based）。</param>
        /// <returns>true 表示已折叠，调用方应跳过重复总结与折叠。</returns>
        public bool IsTurnFolded(int turnIndex)
        {
            if (turnIndex <= 0) return false;

            // 只认「参与回放」的总结条目（由 GetFoldedTurnIndexMap 统一过滤）：
            // 折叠后被隐藏的旧记录不带总结标记，且要求 Replay 可防止残留的不可见条目被误判为已折叠。
            return GetFoldedTurnIndexMap().ContainsKey(turnIndex);
        }

        /// <summary>
        /// 判断条目是否属于「已折叠轮次」中被隐藏的工具循环记录。
        /// </summary>
        /// <param name="entry">待判定的条目。</param>
        /// <returns>true 表示该条目已被轮次折叠隐藏，压缩等区间操作应跳过它。</returns>
        /// <remarks>
        /// 以「所属轮次已存在折叠总结条目」为前提判定，而不是单看 Replay == false：
        /// 对账补写的尾部 system 同样是 Replay == false，若不看轮次会被误伤。
        /// 这些折叠隐藏条目只在运行期内存中保留用于对账匹配，不随 <see cref="ExportSnapshot"/> 落盘 ——
        /// 因此不会跨会话累积（导出即过滤，恢复后不再存在）。
        /// 运行期也不做主动清理：<see cref="SyncSentMessagesToHistory"/> 的顺序匹配依赖它们留在原位，
        /// 删掉会让后续对账把同一段内容当作脱节消息再补写一份，并使已记录的下标（如缓存快照）整体漂移。
        /// </remarks>
        private bool IsFoldedTurnEntry(ContextEntry? entry)
        {
            if (entry == null || entry.Replay || entry.TurnIndex <= 0)
                return false;

            return IsTurnFolded(entry.TurnIndex);
        }

        /// <summary>
        /// 获取指定轮次中需要折叠的条目索引（assistant 带 ToolCalls、tool 结果、本轮中间 assistant 输出、
        /// 以及同轮注入的临时提示），统一置为不参与回放。
        /// </summary>
        /// <param name="turnIndex">轮次序号（1-based）。</param>
        /// <returns>满足折叠条件的条目在 <c>_entries</c> 中的下标集合；无工具循环时返回空集合。</returns>
        private List<int> GetTurnToolLoopEntryIndexes(int turnIndex)
        {
            var result = new List<int>();
            if (turnIndex <= 0) return result;

            // 先定位该轮最后一条 assistant：它是本轮最终输出，必须保留 Replay == true。
            int lastAssistantIndex = -1;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var entry = _entries[i];
                if (entry != null
                    && entry.TurnIndex == turnIndex
                    && string.Equals(entry.Role, "assistant", StringComparison.Ordinal))
                {
                    lastAssistantIndex = i;
                    break;
                }
            }

            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry == null || entry.TurnIndex != turnIndex)
                    continue;
                // 已经退出回放的条目不再重复收集，保证集合只包含本次真正要隐藏的记录。
                if (!entry.Replay)
                    continue;

                bool declaresToolCalls = entry.HasToolCalls || entry.ToolCalls is { Count: > 0 };
                bool isToolResult = string.Equals(entry.Role, "tool", StringComparison.Ordinal);
                // 中间 assistant 输出：同一轮内除「最终 assistant」之外的 assistant 都属工具循环过程。
                // PreserveOnFold 标记的是前序 Agent 阶段的最终输出（如 Plan 调整后的计划），
                // 后续 Edit 在同一轮继续执行并再次折叠时不能把它当中间过程隐藏。
                bool isIntermediateAssistant = i != lastAssistantIndex
                    && string.Equals(entry.Role, "assistant", StringComparison.Ordinal)
                    && !entry.PreserveOnFold;

                // 同轮注入提示（步骤清单、步骤提示、身份边界提示、总结指令等）也必须退出回放：
                // 它们是 Agent 内部临时指令，只在本轮运行期有效。不隐藏则折叠后的该轮仍残留
                // 多条注入，违背「跨轮回放仅呈现 user 原文 → 总结 → 最终输出」的设计目标。
                if (declaresToolCalls || isToolResult || isIntermediateAssistant || IsTurnInjectionEntry(entry))
                    result.Add(i);
            }

            return result;
        }

        /// <summary>
        /// 判断条目是否为折叠轮次中应一并隐藏的「轮内注入」（步骤清单、步骤提示、身份边界提示等）。
        /// </summary>
        /// <param name="entry">同轮条目。</param>
        /// <returns>true 表示是注入型提示条目，折叠时应退出回放。</returns>
        private bool IsTurnInjectionEntry(ContextEntry entry)
        {
            // ── 结构标记优先 ──
            //     注入与否在写入时已一次性确定（ResolveEntryKind），读取侧不再解释内容：
            //     UI 文案或哨兵字符串随版本变化时，基于内容的判定会静默失效。
            if (entry.Kind == ContextEntryKind.TurnInjection)
                return true;

            if (entry.Kind == ContextEntryKind.FoldedTurnSummary
                || entry.Kind == ContextEntryKind.UserInput
                || entry.Kind == ContextEntryKind.VolatileSnapshot)
                return false;

            // ── 以下为 Kind 未补标的历史数据退化路径（语义与旧实现一致）──
            //     注入型 user 提示：不带「本轮用户需求」前缀
            //     真实用户原文在落库时就带该前缀（AddUserMessage 写入），无前缀者只能是
            //     Agent 注入的步骤清单/步骤提示/总结指令等。
            if (string.Equals(entry.Role, "user", StringComparison.Ordinal))
            {
                string? text = entry.Content;
                if (string.IsNullOrEmpty(text) && entry.MultimodalContent is { Count: > 0 })
                    text = entry.MultimodalContent.FirstOrDefault(p => p.Type == "text")?.Text;

                // 空壳条目（无任何文本）由回放构建时统一跳过，不在此处理
                if (string.IsNullOrWhiteSpace(text))
                    return false;

                // 折叠总结条目本身不是注入：增量折叠时它已存在且参与回放，必须保留
                if (text!.Contains(FoldedTurnSummaryPrefix, StringComparison.Ordinal))
                    return false;

                string prefix = LocalizationService.Instance["system.agent.currentUserQuestionPrefix"];
                if (string.IsNullOrWhiteSpace(prefix))
                    return false;

                return !text!.Trim().StartsWith(prefix, StringComparison.Ordinal);
            }

            // ── 非 volatile 的 system 提示（身份边界提示、路由边界等）同样属于轮内注入 ──
            //     volatile 快照保留：它需要在历史里占位，避免前缀缓存从旧快照位置断裂
            if (string.Equals(entry.Role, "system", StringComparison.Ordinal))
            {
                if (entry.IsVolatileSnapshot || IsVolatileSnapshotContent(entry.Content))
                    return false;

                return true;
            }

            return false;
        }

        /// <summary>
        /// 把指定轮次的工具循环记录折叠为一条 AI 总结，仅作用于 API 历史回放。
        /// </summary>
        /// <param name="turnIndex">轮次序号（1-based）。</param>
        /// <param name="summaryText">由外部 LLM 生成的本轮工具循环总结文本，必须非空白。</param>
        /// <returns>
        /// true 表示已完成折叠；false 表示无需折叠（该轮无可折叠条目）或等待压缩超时（已记录告警）。
        /// </returns>
        /// <exception cref="ArgumentException"><paramref name="summaryText"/> 为 null 或空白时抛出。</exception>
        /// <remarks>
        /// 折叠不物理删除内存条目：把该轮的工具循环条目与轮内注入提示（步骤清单、步骤提示、
        /// 身份边界提示、总结指令等，见 <see cref="IsTurnInjectionEntry"/>）置 <c>Replay = false</c>
        /// （保留原文仅用于运行期 <see cref="SyncSentMessagesToHistory"/> 对账匹配命中，
        /// <see cref="ExportSnapshot"/> 导出/落盘时会过滤，不占会话主文件体积），
        /// 并在该轮 user 原文之后插入一条总结条目。这样 <c>TurnIndex</c> / 条目下标 / user 计数保持不变，
        /// <see cref="BuildApiMessagesSnapshot"/> 回放时会跳过被隐藏条目，
        /// 跨轮请求该轮自然呈现为「user 原文 → 总结 → 最终输出」。
        /// </remarks>
        public bool FoldTurnToolLoop(int turnIndex, string summaryText)
        {
            if (string.IsNullOrWhiteSpace(summaryText))
                throw new ArgumentException("轮次折叠的总结文本不能为空白。", nameof(summaryText));

            // ── 与压缩互斥：压缩会重排 _entries 下标，折叠必须等压缩结束再动 ──
            //     旧实现遇压缩中直接 return false，调用方无法区分「无需折叠」与「稍后重试」，
            //     折叠总结被静默丢弃；改为等闸门释放后继续，超时才放弃并告警。
            //     同线程重入要单独挡：SemaphoreSlim 不可重入，同线程 Wait 会自死锁。
            if (_compressionGateOwnerThreadId == Environment.CurrentManagedThreadId)
            {
                Logger.Warn($"[ContextManager] 当前线程正持有压缩闸门，第 {turnIndex} 轮折叠本次跳过以免自死锁");
                return false;
            }

            if (!_compressionGate.Wait(CompressionGateWaitTimeoutMs))
            {
                Logger.Warn($"[ContextManager] 压缩长时间未结束，第 {turnIndex} 轮折叠本次放弃（总结未写入历史）");
                return false;
            }

            _compressionGateOwnerThreadId = Environment.CurrentManagedThreadId;
            try
            {
                return FoldTurnToolLoopCore(turnIndex, summaryText);
            }
            finally
            {
                _compressionGateOwnerThreadId = 0;
                _compressionGate.Release();
            }
        }

        /// <summary>
        /// <see cref="FoldTurnToolLoop"/> 的核心实现。
        /// </summary>
        /// <param name="turnIndex">轮次序号（1-based）。</param>
        /// <param name="summaryText">本轮工具循环总结文本，必须非空白。</param>
        /// <returns>true 表示已完成折叠；false 表示该轮无可折叠条目。</returns>
        /// <remarks>调用方必须已持有 <see cref="_compressionGate"/>。</remarks>
        private bool FoldTurnToolLoopCore(int turnIndex, string summaryText)
        {
            // ── 增量折叠：已折叠轮次仍可再次折叠 ──
            //     Handoff 链的后续阶段（如 Edit 步骤）会在同一 TurnIndex 继续追加工具循环与
            //     注入条目（BeginAgentTurn 只换 UI turn id，不调用 AddUserMessage）。
            //     这些条目同样必须被隐藏，否则折叠后的回放会残留整段工具循环。
            //     增量折叠不插入第二条总结，而是把新总结并入既有总结条目，
            //     保证回放恒为「user 原文 → 总结 → 最终输出」。
            int existingSummaryIndex = FindFoldedTurnSummaryIndex(turnIndex);

            var targetIndexes = GetTurnToolLoopEntryIndexes(turnIndex);
            if (targetIndexes.Count == 0)
                return false;

            // ── 1. 隐藏工具循环记录（退出回放，保留原文）──
            //     退出重放的条目不再进入请求序列，必须同步从预算中扣除；
            //     记账与修改绑在 SessionHistory 的同一次调用内，
            //     绕过封装直接写字段会漏记，导致 token 预算永久偏高、压缩迟迟不触发。
            // 本次折叠中最早受影响的条目下标（隐藏条目与后续改写/插入位置的最小者），
            // 用于判断是否落在缓存边界快照内（见 InvalidateCacheSnapshotIfPrefixAffected）。
            int earliestAffectedIndex = int.MaxValue;
            foreach (int idx in targetIndexes)
            {
                _history.SetReplayEnabled(idx, false, -EstimateEntryTokens(_entries[idx]));
                if (idx < earliestAffectedIndex)
                    earliestAffectedIndex = idx;
            }

            if (existingSummaryIndex >= 0)
            {
                var existingSummary = _entries[existingSummaryIndex];
                string incrementSection = FoldedTurnSummaryPrefix + "\n" + summaryText.Trim();
                string mergedContent = string.IsNullOrWhiteSpace(existingSummary.Content)
                    ? incrementSection
                    : existingSummary.Content + "\n\n" + incrementSection;

                // 内容变长会改变预算：增量随改写一起记账，不再依赖事后整体重算兜底
                int contentDelta = EstimateTokens(mergedContent) - EstimateTokens(existingSummary.Content);
                _history.UpdateEntryContent(existingSummaryIndex, mergedContent, contentDelta);

                // 内容改写落在边界内才失效快照；边界之后的尾部改写不影响冻结前缀
                InvalidateCacheSnapshotIfPrefixAffected(Math.Min(earliestAffectedIndex, existingSummaryIndex));

                Logger.Info($"[ContextManager] 第 {turnIndex} 轮已增量折叠：隐藏 {targetIndexes.Count} 条新增记录，并入总结 {incrementSection.Length} 字");
                return true;
            }

            // ── 2. 定位总结插入点：该轮最后一条 user 条目之后 ──
            //     一轮 TurnIndex 内往往不止一条 user：用户需求之后还有 Handoff 目标提示、
            //     步骤提示、总结指令等注入内容（同轮对账补写）。若插在「第一条 user 之后」，
            //     总结就会排在这些注入之前，回放呈现「总结 → 后续注入」的错序。
            //     因此取该轮最后一条可回放的 user 条目之后插入，保证恒为
            //     「本轮全部 user 注入 → 总结 → 最终输出」。
            int insertIndex = -1;
            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry != null
                    && entry.TurnIndex == turnIndex
                    && entry.Replay
                    && string.Equals(entry.Role, "user", StringComparison.Ordinal))
                {
                    // 不 break：持续取最后一个命中，覆盖同轮的多条 user 注入
                    insertIndex = i + 1;
                }
            }
            if (insertIndex < 0)
            {
                // 退化路径：该轮没有 user 原文（理论不会发生，轮次恒由 AddUserMessage 开启），
                // 就插在首个折叠条目位置，保证总结仍落在该轮区间内而不是历史最前。
                insertIndex = targetIndexes[0];
            }

            string content = FoldedTurnSummaryPrefix + "\n" + summaryText.Trim();

            // 折叠总结由助手侧生成，不是用户输入。使用独立 system 条目承载，
            // 既不会在恢复时被连续 user 合并规则拼进原用户消息，也不会伪装成
            // user 或与最终 assistant 输出合并；回放顺序保持
            // 「user 原文 → 折叠总结 → 最终输出」。
            var summaryEntry = CreateEntry(
                Role: "system",
                Content: content,
                TurnIndex: turnIndex,
                Kind: ContextEntryKind.FoldedTurnSummary);

            // 插入的总结条目要占预算：增量随插入一起记账（被隐藏的条目已在上面按条扣除）。
            _history.InsertEntry(insertIndex, summaryEntry, EstimateTokens(content));

            // ── 3. 同步派生状态 ──
            //     插入使该位置之后的条目下标整体后移：只有插入点（或更早的隐藏条目）落在
            //     缓存边界之内才会破坏冻结前缀，落在边界之后时前 N 条逐字节不变，快照仍可复用。
            InvalidateCacheSnapshotIfPrefixAffected(Math.Min(earliestAffectedIndex, insertIndex));

            Logger.Info($"[ContextManager] 第 {turnIndex} 轮工具循环已折叠：隐藏 {targetIndexes.Count} 条工具记录，插入总结 {content.Length} 字");
            return true;
        }

        #endregion

        /// <summary>
        /// 判断给定文本是否为「volatile 上下文快照」（当前解决方案 + IDE/Git 等易变块）。
        /// 这类内容每轮由 <see cref="PersistCurrentVolatileSnapshot"/> 重新固化，
        /// 若把已固化的那份再参与重放，同一块会在历史里叠成两份。
        /// </summary>
        private bool IsVolatileSnapshotContent(string? content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return false;

            // 用户记忆本身也可能成为独立的 volatile 快照（无解决方案/IDE 时），
            // 必须能识别它，避免对账时把同一份记忆再次写回历史。
            if (!string.IsNullOrWhiteSpace(_memoryContext)
                && content.Contains(_memoryContext.Trim(), StringComparison.Ordinal))
            {
                return true;
            }

            // 易变块以「[当前解决方案: 」或「[Git Context]」开头（见 BuildVolatileContextBlock 的拼装顺序）
            string solutionLabel = LocalizationService.Instance["system.contextSolutionLabel"];
            string prefix = string.IsNullOrWhiteSpace(solutionLabel)
                ? "[当前解决方案"
                : solutionLabel.Split('{')[0];

            return (!string.IsNullOrEmpty(prefix) && content.StartsWith(prefix, StringComparison.Ordinal))
                || content.StartsWith("[Git Context]", StringComparison.Ordinal);
        }

        /// <summary>
        /// 判断给定文本是否为 Handoff 身份边界提示（<see cref="AiPrompts.HandoffRoleBoundaryPrompt"/>）。
        /// 仅用于存量兜底：精准剔除残留历史中段的该提示，避免误伤自定义 system 消息与旧版 volatile 快照。
        /// </summary>
        /// <param name="content">待判定的 system 条目内容</param>
        /// <returns>是 Handoff 身份边界提示返回 true，否则返回 false</returns>
        private static bool IsHandoffBoundaryHintContent(string? content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return false;

            string prompt = AiPrompts.HandoffRoleBoundaryPrompt;
            if (string.IsNullOrWhiteSpace(prompt))
                return false;

            string trimmed = content.Trim();
            string promptTrimmed = prompt.Trim();
            if (string.Equals(trimmed, promptTrimmed, StringComparison.Ordinal))
                return true;

            // 存量历史里该提示可能被裁剪或改写过后缀（如只保留首句），
            // 但开头的「>  **身份边界提示**：」标识段不变，改用该标识段做前缀匹配。
            int colonIndex = promptTrimmed.IndexOfAny(new[] { '：', ':' });
            string marker = colonIndex > 0
                ? promptTrimmed.Substring(0, colonIndex).TrimEnd()
                : promptTrimmed;

            return marker.Length >= 8
                && trimmed.StartsWith(marker, StringComparison.Ordinal);
        }

        /// <summary>
        /// 在 <c>_entries</c> 的 <paramref name="fromIndex"/>~<paramref name="entryLimit"/> 区间内
        /// 顺序查找与 <paramref name="msg"/> 对应的条目，返回下标；未找到返回 -1。
        ///
        /// 匹配规则：角色一致 + 内容一致，合并 user 允许按原始分隔段匹配；
        /// assistant 还需 tool_calls 的 id 集合一致，tool 还需 tool_call_id 一致。
        /// <paramref name="matchedWholeEntry"/> 为 false 时调用方不得推进游标。
        /// </summary>
        private int FindMatchingEntryIndex(
            ChatApiMessage msg,
            int fromIndex,
            int entryLimit,
            out bool matchedWholeEntry)
        {
            return HistoryReconciler.TryMatch(
                msg,
                fromIndex,
                entryLimit,
                _entries,
                out matchedWholeEntry);
        }

        /// <summary>
        /// 判断 tool_call_id 是否属于指定插入位置之前紧邻的 assistant(tool_calls) 声明链。
        /// 非重放条目不进入 API 历史，扫描时跳过；遇到 tool 继续向前，
        /// 遇到第一条可重放的 assistant 时只认其声明的 ID，遇到其他角色即判定为孤立。
        /// </summary>
        /// <param name="toolCallId">待校验的工具调用 ID。</param>
        /// <param name="beforeIndexExclusive">向前扫描的边界（不含）；尾追加时传 <c>_entries.Count</c>。</param>
        private bool HasActiveToolCallDeclaration(string? toolCallId, int beforeIndexExclusive)
        {
            if (string.IsNullOrEmpty(toolCallId))
                return false;

            int startIndex = Math.Min(beforeIndexExclusive, _entries.Count) - 1;
            for (int i = startIndex; i >= 0; i--)
            {
                var entry = _entries[i];
                if (entry == null || !entry.Replay)
                    continue;

                if (string.Equals(entry.Role, "tool", StringComparison.Ordinal))
                    continue;

                if (!string.Equals(entry.Role, "assistant", StringComparison.Ordinal)
                    || entry.ToolCalls == null)
                {
                    return false;
                }

                return entry.ToolCalls.Any(tc =>
                    string.Equals(tc.Id, toolCallId, StringComparison.Ordinal));
            }

            return false;
        }

        /// <summary>
        /// 判断 user 消息是否为「注入型提示」（步骤清单、步骤提示等），而非真实用户需求原文。
        /// </summary>
        /// <param name="msg">发送列表中的消息。</param>
        /// <returns>
        /// true 表示 user 角色且不带「本轮用户需求」前缀（注入型提示）；
        /// false 表示真实用户原文或非 user 角色。
        /// </returns>
        private static bool IsInjectedUserPrompt(ChatApiMessage msg)
        {
            if (!string.Equals(msg.Role, "user", StringComparison.Ordinal))
                return false;

            // 真实用户原文在落库与发送时都带「本轮用户需求」前缀，无前缀者只可能是注入型提示
            string prefix = LocalizationService.Instance["system.agent.currentUserQuestionPrefix"];
            if (string.IsNullOrWhiteSpace(prefix))
                return false;

            string? text = msg.Content;
            if (string.IsNullOrEmpty(text) && msg.MultimodalContent is { Count: > 0 })
                text = msg.MultimodalContent.FirstOrDefault(p => p.Type == "text")?.Text;

            if (string.IsNullOrWhiteSpace(text))
                return false;

            return !text!.Trim().StartsWith(prefix, StringComparison.Ordinal);
        }

        /// <summary>
        /// 判断 user 提示是否已存在于历史中（同角色 + 归一化内容一致）。
        /// 用于阻止同一提示在每轮工具循环请求中被反复补写，不参与历史匹配游标推进。
        /// </summary>
        /// <param name="msg">发送列表中的 user 消息（尾部提示或注入型提示）。</param>
        /// <returns>true 表示历史中已有同内容 user 条目，对账时不应再补写。</returns>
        private bool IsDuplicateUserPromptEntry(ChatApiMessage msg)
        {
            if (!string.Equals(msg.Role, "user", StringComparison.Ordinal)) return false;

            string normalized = NormalizeUserPromptForDedupe(msg.Content);
            if (normalized.Length == 0) return false;

            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry == null) continue;
                if (!string.Equals(entry.Role, "user", StringComparison.Ordinal)) continue;

                if (string.Equals(NormalizeUserPromptForDedupe(entry.Content), normalized, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 判断历史中是否已存在同内容的 system 条目。
        /// 供对账补写与 Handoff 边界提示落库前做去重，避免固定 system 指令被重复写入。
        /// </summary>
        /// <param name="content">system 消息文本。</param>
        /// <returns>true 表示历史中已有同内容 system 条目。</returns>
        public bool HasSystemMessage(string? content)
        {
            if (string.IsNullOrWhiteSpace(content)) return false;

            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry == null) continue;
                if (!string.Equals(entry.Role, "system", StringComparison.Ordinal)) continue;
                if (string.Equals(entry.Content, content, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 归一化 user 提示文本用于去重比较：裁剪空白并剥离「本轮用户需求」「当前任务目标」前缀。
        /// 这些前缀只加在发送副本上（ApplyCurrentUserQuestionPrefix 不写回历史），
        /// 若不剥离，带前缀的尾部提示永远无法与历史原文匹配。
        /// </summary>
        /// <param name="content">user 消息文本。</param>
        /// <returns>归一化后的文本；内容为空或仅空白时返回空串。</returns>
        private static string NormalizeUserPromptForDedupe(string? content)
        {
            if (string.IsNullOrWhiteSpace(content)) return string.Empty;

            string text = content.Trim();

            // 两个已知前缀：主对话「本轮用户需求」、Handoff/子 Agent「当前任务目标」
            string currentPrefix = LocalizationService.Instance["system.agent.currentUserQuestionPrefix"];
            if (!string.IsNullOrWhiteSpace(currentPrefix)
                && text.StartsWith(currentPrefix, StringComparison.Ordinal))
            {
                text = text.Substring(currentPrefix.Length).TrimStart();
            }
            else
            {
                string handoffPrefix = LocalizationService.Instance["system.agent.handoffTaskGoalPrefix"];
                if (!string.IsNullOrWhiteSpace(handoffPrefix)
                    && text.StartsWith(handoffPrefix, StringComparison.Ordinal))
                {
                    text = text.Substring(handoffPrefix.Length).TrimStart();
                }
            }

            return text.Trim();
        }

        /// <summary>
        /// 重新累计 <c>_entries</c> 的估算 Token（含思维链与多模态开销）。
        /// 仅在对账补写等低频路径调用。
        /// </summary>
        /// <remarks>
        /// 排除 <c>Replay == false</c> 的条目：它们不进入请求序列，
        /// 因此不应计入上下文预算（否则会虚高使用率、提前触发压缩）。
        /// </remarks>
        private int RecalculateEstimatedTokens()
        {
            int total = 0;
            foreach (var entry in _entries)
            {
                if (!entry.Replay)
                    continue;

                total += EstimateTokens(entry.Content);
                total += EstimateMultimodalTokens(entry.MultimodalContent);
                if (!string.IsNullOrEmpty(entry.ReasoningContent))
                    total += EstimateTokens(entry.ReasoningContent);
            }

            // 重算即覆盖：估算值的整体写入只允许发生在这里，
            // 调用方不再手工赋值，避免与增量记账混用后出现双算或漏算。
            _history.EstimatedTokens = total;
            return total;
        }

        /// <summary>
        /// 克隆工具调用列表，避免调用方（Provider 侧快照）与内部历史共享可变对象。
        /// </summary>
        private static List<ToolCall>? CloneToolCalls(List<ToolCall>? toolCalls)
            => ChatMessageCloner.CloneToolCalls(toolCalls);

        /// <summary>
        /// 判断指定轮次是否已存在 volatile 快照条目（固化快照或对账补写）。
        /// </summary>
        /// <param name="turnIndex">轮次序号（1-based）。</param>
        /// <returns>true 表示该轮已有 volatile 快照条目。</returns>
        private bool HasVolatileSnapshotInTurn(int turnIndex)
        {
            if (turnIndex < 0)
                return false;

            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var entry = _entries[i];
                if (entry == null || entry.TurnIndex != turnIndex)
                    continue;
                // 按「是否属于 volatile 快照」判重，而非逐字相等：IDE Context 含 Active File/Cursor、
                // Git Context 含 HEAD，每次请求文本都不同，逐字比较恒为不等，
                // 同一轮会反复固化多份内容各异的 system 块。
                if (entry.IsVolatileSnapshot || IsVolatileSnapshotContent(entry.Content))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 判断当前轮次（最近一条真实 user 所在轮）是否已存在 volatile 快照条目
        /// （含固化快照与对账补写）。
        ///
        /// 供请求构建器在「临时注入易变块」前做去重：同一轮内的多次请求
        /// （如 Edit 多步骤推进）不应把易变块重复叠加，否则既浪费 token，
        /// 也让从 _entries 重建的链路与线上请求在这一点上前缀分叉。
        /// </summary>
        /// <param name="volatileBlock">待注入的易变块文本；仅用于空值判定。</param>
        /// <returns>true 表示当前轮已有 volatile 快照条目，无需再注入或补写。</returns>
        public bool HasVolatileSnapshotInCurrentTurn(string? volatileBlock)
        {
            if (string.IsNullOrWhiteSpace(volatileBlock))
                return false;

            int currentTurn = CurrentTurnIndex;
            if (currentTurn < 0)
                return false;

            return HasVolatileSnapshotInTurn(currentTurn);
        }

        /// <summary>
        /// 构建仅包含稳定缓存前缀的 API 消息列表（固定 system prompt + 动态上下文块）。
        /// 不包含任何对话历史，供需要隔离历史的 Agent 阶段复用同一前缀，避免缓存失效。
        /// </summary>
        public List<ChatApiMessage> BuildContextPrefix()
        {
            return BuildRequest(RequestScope.PrefixOnly);
        }

        /// <summary>
        /// 创建只共享当前 system 前缀、完全隔离对话历史的上下文管理器。
        /// <para>
        /// 克隆的是 <see cref="BuildContextPrefix"/> 生成的完整 system 前缀
        /// （稳定 system、用户记忆与压缩摘要块），不包含任何 user/assistant/tool 历史。
        /// 新实例之后追加的阶段提示与工具循环消息只存在于自身，不会回写当前会话。
        /// </para>
        /// </summary>
        /// <returns>带独立历史与只读前缀快照的新上下文管理器。</returns>
        public ConversationContextManager CreatePrefixIsolatedContext()
        {
            return new ConversationContextManager
            {
                TokenBudget = TokenBudget,
                AutoTrimTurns = AutoTrimTurns,
                CurrentModel = CurrentModel,
                _isolatedPrefixMessages = ChatMessageCloner.CloneAll(BuildContextPrefix()),
            };
        }

        /// <summary>
        /// 获取当前上下文条目的真实数量。
        /// </summary>
        /// <remarks>
        /// 该值专用于需要「<c>_entries</c> 索引」的场景（如 Plan 的历史窗口锚点），属「存储坐标系」。
        /// 不要用 <see cref="GetFullContext"/> / <see cref="GetConversationHistory"/> 返回列表的长度代替：
        /// 它们返回的是「回放视图」（已按 <c>Replay == true</c> 过滤，折叠隐藏条目与对账脚手架被剔除），
        /// 与 <c>_entries</c> 不是同一坐标系，用它做索引下限会导致窗口起点越界。
        /// </remarks>
        /// <returns>内部条目列表的当前条数；上下文为空时返回 0。</returns>
        public int GetEntryCount()
        {
            // 直接返回内部条目数，绕过任何压缩/投影视图，保证索引语义唯一
            return _entries?.Count ?? 0;
        }

        /// <summary>
        /// 统一的消息列表构建核心。BuildApiMessages() 和 BuildApiMessagesRecentTurns()
        /// 共享相同的前缀构建、预算压缩和条目转换逻辑，仅起始索引不同。
        /// </summary>
        /// <param name="startEntryIdx">_entries 中开始包含的起始索引</param>
        private List<ChatApiMessage> BuildApiMessagesCore(int startEntryIdx)
        {
            string? dynamicBlock = _cachedDynamicBlock ?? BuildDynamicContextBlock();

            // ── 压缩必须在构建正常请求前完成 ──
            //     压缩请求从对话开头截取到待压缩区间末尾，最后只追加压缩指令，
            //     保证待压缩内容既完整出现，又不会破坏这段缓存前缀。
            if (!_cacheSnapshotEntryIndex.HasValue
                && HasNewUserTurnSinceLastCompression())
            {
                int compressionStart = ResolveCompressionStartIndex(
                    startEntryIdx,
                    out string compressionReason,
                    out int targetSummaryTokens);

                if (compressionStart > startEntryIdx)
                {
                    if (!HasNewCompressibleEntries(compressionStart))
                    {
                        if (IsSystemAndCompressedContextAtBudget())
                            MarkConversationResetNeeded(compressionReason);
                    }
                    else
                    {
                        string? compressionDynamicBlock = BuildCompressionPrefixDynamicBlock();
                        // 压缩请求只发送到“待压缩区间末尾”为止的完整对话前缀，
                        // 不包含之后要继续保留的历史，也不重复追加待压缩内容。
                        var compressionPrefix = BuildApiMessagesSnapshot(
                            startEntryIdx: 0,
                            compressionDynamicBlock,
                            entryLimitOverride: compressionStart);
                        Logger.Info($"[ContextCompression] 触发压缩: {compressionReason}, 压缩前保留 {TurnCount} 轮");
                        CompressEntriesBefore(
                            compressionStart,
                            compressionPrefix,
                            targetSummaryTokens);

                        // 压缩摘要已生成，立即刷新动态块，确保本轮正常请求就能注入结果。
                        dynamicBlock = _cachedDynamicBlock ?? BuildDynamicContextBlock();
                        startEntryIdx = 0;
                    }
                }
                else if (startEntryIdx > 0)
                {
                    Logger.Info($"[ContextCompression] 未触发压缩: 调用方限制(startEntry={startEntryIdx}), 当前{TurnCount}轮");
                }
            }

            return BuildApiMessagesSnapshot(startEntryIdx, dynamicBlock);
        }

        /// <summary>
        /// 解析当前应当压缩到哪个条目边界。
        /// 供正常请求构建和同一用户请求内的工具循环共用，确保触发条件一致。
        /// </summary>
        private int ResolveCompressionStartIndex(
            int startEntryIdx,
            out string compressionReason,
            out int targetSummaryTokens)
        {
            int compressionStart = startEntryIdx;
            compressionReason = "none";
            targetSummaryTokens = 0;

            if (_compressor != null && _compressor.Config.AutoCompressEnabled)
            {
                var config = _compressor.Config;
                if (EstimatedTokens > TokenBudget * config.CompressionThreshold)
                {
                    bool severe = EstimatedTokens > TokenBudget * config.AggressiveThreshold;
                    double targetRatio = severe
                        ? config.AggressiveCompressionTargetRatio
                        : config.CompressionTargetRatio;
                    targetRatio = Math.Max(0.05, Math.Min(0.95, targetRatio));
                    int targetTokens = (int)(TokenBudget * targetRatio);
                    targetSummaryTokens = targetTokens;
                    int budgetStart = FindTokenTargetStartIndex(targetTokens);
                    if (budgetStart > compressionStart)
                    {
                        compressionStart = budgetStart;
                        compressionReason = severe
                            ? $"usage>{config.AggressiveThreshold:P0}->{targetRatio:P0}"
                            : $"usage>{config.CompressionThreshold:P0}->{targetRatio:P0}";
                    }
                }
            }
            else
            {
                AutoTrimIfNeeded();
            }

            return compressionStart;
        }

        /// <summary>
        /// 同一用户轮只允许压缩一次。即使压缩移除了该轮的 user 条目，
        /// 也必须等到出现 TurnIndex 更大的真实 user 轮次后才允许再次压缩。
        /// </summary>
        private bool HasNewUserTurnSinceLastCompression()
        {
            if (_lastCompressedTurnIndex < 0)
                return true;

            return _entries.Any(e =>
                e.Role == "user"
                && e.TurnIndex > _lastCompressedTurnIndex);
        }

        /// <summary>
        /// 同一用户请求的 Agent 工具循环中，在工具结果写回后检查并执行压缩。
        /// 返回的消息数量用于同步裁剪本地 messages，避免下一轮仍发送旧历史。
        /// </summary>
        public bool TryCompressForToolLoop(
            out int staticPrefixMessageCount,
            out int removedMessageCount,
            out string? dynamicBlock)
        {
            staticPrefixMessageCount = 0;
            removedMessageCount = 0;
            dynamicBlock = null;

            if (_cacheSnapshotEntryIndex.HasValue)
                return false;

            if (!HasNewUserTurnSinceLastCompression())
            {
                if (IsSystemAndCompressedContextAtBudget())
                    MarkConversationResetNeeded("same-turn-compression-cooldown");
                return false;
            }

            int compressionStart = ResolveCompressionStartIndex(
                0,
                out string compressionReason,
                out int targetSummaryTokens);
            if (compressionStart <= 0)
                return false;

            if (!HasNewCompressibleEntries(compressionStart))
            {
                if (IsSystemAndCompressedContextAtBudget())
                    MarkConversationResetNeeded(compressionReason);
                return false;
            }

            string? currentDynamicBlock = BuildCompressionPrefixDynamicBlock();
            var staticPrefix = BuildApiMessagesSnapshot(
                startEntryIdx: 0,
                currentDynamicBlock,
                entryLimitOverride: 0);
            var compressionPrefix = BuildApiMessagesSnapshot(
                startEntryIdx: 0,
                currentDynamicBlock,
                entryLimitOverride: compressionStart);

            staticPrefixMessageCount = staticPrefix.Count;
            removedMessageCount = Math.Max(0, compressionPrefix.Count - staticPrefix.Count);
            if (removedMessageCount <= 0)
                return false;

            Logger.Info($"[ToolLoopCompression] 触发压缩: {compressionReason}, " +
                $"待压缩消息={removedMessageCount}, 当前={EstimatedTokens:N0}/{TokenBudget:N0}");

            CompressEntriesBefore(
                compressionStart,
                compressionPrefix,
                targetSummaryTokens);
            dynamicBlock = _cachedDynamicBlock ?? BuildDynamicContextBlock();
            return true;
        }

        /// <summary>
        /// 构建压缩请求使用的动态块。始终优先使用包含最新压缩摘要的实时内容，
        /// 防止缓存的旧动态块漏掉已生成的 [对话历史摘要]。
        /// </summary>
        private string? BuildCompressionPrefixDynamicBlock()
        {
            string? liveDynamicBlock = BuildDynamicContextBlock();
            if (!string.IsNullOrWhiteSpace(liveDynamicBlock))
                return liveDynamicBlock;

            return _cachedDynamicBlock;
        }

        /// <summary>
        /// 构建未压缩的 API 消息快照，不修改任何历史条目。
        /// 该快照既是正常对话前缀，也是压缩请求复用的前缀。
        /// </summary>
        private List<ChatApiMessage> BuildApiMessagesSnapshot(
            int startEntryIdx,
            string? dynamicBlock,
            int? entryLimitOverride = null)
        {
            var messages = new List<ChatApiMessage>();

            if (_isolatedPrefixMessages != null)
            {
                // ── 隔离上下文：只复用父会话的 system 前缀，不读取父会话历史或实时字段 ──
                messages.AddRange(ChatMessageCloner.CloneAll(_isolatedPrefixMessages));
            }
            else
            {
                // ── [0] 稳定系统提示词（共享前缀 + 固定提示词）──
                string stableSystemPrompt = BuildStableSystemPrompt();
                if (!string.IsNullOrWhiteSpace(stableSystemPrompt))
                    messages.Add(new ChatApiMessage { Role = "system", Content = stableSystemPrompt });

                // ── [1] 用户记忆：会话级固定前缀，单次会话内逐字节不变 ──
                if (!string.IsNullOrWhiteSpace(_memoryContext))
                    messages.Add(new ChatApiMessage { Role = "system", Content = _memoryContext });

                // ── [2] 动态上下文块（仅在非空时注入）──
                if (!string.IsNullOrWhiteSpace(dynamicBlock))
                    messages.Add(new ChatApiMessage { Role = "system", Content = dynamicBlock });
            }

            // ── [3..] 对话历史 ──
            int entryLimit = entryLimitOverride ?? _cacheSnapshotEntryIndex ?? _entries.Count;

            // ── 最后一个「可回放且非空壳」的条目下标 ──
            //    用于区分「历史中段残留」与「当次请求的尾部提示」：
            //    尾部那条 TurnIndex<=0 的非 volatile system 就是本次 Handoff 的边界提示 /
            //    行为指令，必须保留；只有其后还有历史内容时它才算中段残留。
            int lastReplayableIndex = -1;
            for (int k = Math.Min(_entries.Count, entryLimit) - 1; k >= startEntryIdx; k--)
            {
                var tailCandidate = _entries[k];
                if (tailCandidate == null || !tailCandidate.Replay)
                    continue;
                if (string.IsNullOrEmpty(tailCandidate.Content)
                    && (tailCandidate.ToolCalls == null || tailCandidate.ToolCalls.Count == 0)
                    && (tailCandidate.MultimodalContent == null || tailCandidate.MultimodalContent.Count == 0))
                    continue;
                lastReplayableIndex = k;
                break;
            }

            for (int i = startEntryIdx; i < _entries.Count && i < entryLimit; i++)
            {
                var entry = _entries[i];

                // ── 对账补写的「不重放」条目不进入请求序列 ──
                //     它们保留在 _entries 中供持久化 / 调试 / 子任务可见，
                //     但对应内容由构建器按需重新生成，重放会造成重复。
                if (!entry.Replay)
                    continue;

                // ── 存量兜底：残留历史中段的 Handoff 身份边界提示不参与回放 ──
                //     Handoff 身份边界提示早期按默认 turnIndex=-1 落库时会永久 Replay=true，
                //     被后续轮次推到历史中段长期残留。这里只精准剔除该提示本身，
                //     不能按「所有 TurnIndex<=0 的非 volatile system」一刀切——那会误伤
                //     用户自定义 system 消息和旧版 volatile 快照迁移后遗留的 [IDE Context] 块。
                if (string.Equals(entry.Role, "system", StringComparison.Ordinal)
                    && entry.TurnIndex <= 0
                    && !entry.IsVolatileSnapshot
                    && IsHandoffBoundaryHintContent(entry.Content)
                    && i < lastReplayableIndex)
                    continue;

                if (string.IsNullOrEmpty(entry.Content)
                    && (entry.ToolCalls == null || entry.ToolCalls.Count == 0)
                    && (entry.MultimodalContent == null || entry.MultimodalContent.Count == 0))
                    continue;

                var apiMsg = new ChatApiMessage
                {
                    Role = entry.Role,
                    Content = entry.Content,
                    MultimodalContent = CloneContentParts(entry.MultimodalContent),
                };

                if (entry.Role == "assistant")
                {
                    // DeepSeek 思考模式要求每个后续请求都继续回传历史 reasoning_content。
                    // 必须逐条原样回放，不能截断、聚合或按轮次丢弃，否则会返回 HTTP 400。
                    apiMsg.ReasoningContent = entry.ReasoningContent;
                }

                if (entry.Role == "assistant" && entry.ToolCalls != null && entry.ToolCalls.Count > 0)
                    apiMsg.ToolCalls = entry.ToolCalls;

                if (entry.Role == "tool")
                {
                    if (!string.IsNullOrEmpty(entry.ToolCallId))
                        apiMsg.ToolCallId = entry.ToolCallId;
                    if (!string.IsNullOrEmpty(entry.Name))
                        apiMsg.Name = entry.Name;
                }

                messages.Add(apiMsg);
            }

            return messages;
        }

        /// <summary>
        /// 构建动态上下文块：只包含版本化压缩摘要。
        /// 该块作为单条 system 消息注入，并保持逐字节稳定以保护前缀缓存。
        /// 这样将可变内容隔离在一个位置，保护 messages[0] 和对话历史前缀的缓存稳定性。
        /// </summary>
        private string? BuildDynamicContextBlock()
        {
            // 压缩摘要的唯一来源是会话存储；此处只做纯投影拼接，不持有任何副本。
            string compressedText = ContextCompressorService.BuildCompressedContextText(_history.CompressedSummaries);
            return string.IsNullOrWhiteSpace(compressedText) ? null : compressedText;
        }

        /// <summary>
        /// 构建易变上下文块：Active Working Set 与 IDE 实时态。
        /// 这些内容在同一会话内可能每轮都变，应从消息数组末尾注入以保护前缀缓存。
        /// </summary>
        public string? BuildVolatileContextBlock()
        {
            var parts = new List<string>();

            // ── 解决方案与 IDE 实时态快照（置于易变块最前，不进入 user 轮次）──
            if (!string.IsNullOrWhiteSpace(_solutionContext))
                parts.Add(_solutionContext!);

            if (!string.IsNullOrWhiteSpace(_ideContext))
                parts.Add(_ideContext!);

            // ── 活跃文件 Working Set ──
            if (_activeFileTracker != null)
            {
                string wsRoot = !string.IsNullOrWhiteSpace(_workspaceRoot)
                    ? _workspaceRoot!
                    : Environment.CurrentDirectory;
                string activeFileSummary = _activeFileTracker.GetActiveFileSummary(wsRoot);
                if (!string.IsNullOrWhiteSpace(activeFileSummary))
                    parts.Add(activeFileSummary);
            }

            if (parts.Count == 0)
                return null;

            return string.Join("\n\n", parts);
        }

        /// <summary>
        /// 将当前 volatile 块固化到标准历史中当前 user 之前。
        /// 下一轮请求会保留上一轮快照，避免 DeepSeek 前缀缓存在旧快照位置断裂。
        /// </summary>
        public bool PersistCurrentVolatileSnapshot()
        {
            string? snapshot = BuildVolatileContextBlock();
            if (string.IsNullOrWhiteSpace(snapshot))
                return false;

            int lastUserIndex = -1;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].Role == "user")
                {
                    lastUserIndex = i;
                    break;
                }
            }

            if (lastUserIndex < 0)
                return false;

            int turnIndex = _entries[lastUserIndex].TurnIndex;
            // ── 同轮已有 volatile 快照即不再新增 ──
            //     原实现只看「最后一个 user 的前一条」是否相邻的 volatile 同轮条目，
            //     但步骤推进时中间会插入 user 注入（步骤清单 / 步骤提示），相邻关系被打破，
            //     同轮就会重复固化出多份快照。改为按轮次整体判重，与对账路径共用同一语义。
            if (HasVolatileSnapshotInTurn(turnIndex))
                return false;

            var snapshotEntry = CreateEntry(
                Role: "system",
                Content: snapshot,
                TurnIndex: turnIndex,
                IsVolatileSnapshot: true,
                Kind: ContextEntryKind.VolatileSnapshot);

            _history.InsertEntry(lastUserIndex, snapshotEntry, EstimateTokens(snapshot));
            return true;
        }

        /// <summary>
        /// 按目标 Token 数选择需要保留的历史起点，并对齐到 user 轮次边界。
        /// 如果最近一轮本身已超过目标，则至少保留这一轮。
        /// </summary>
        private int FindTokenTargetStartIndex(int targetTokens)
        {
            if (_entries.Count == 0 || targetTokens <= 0)
                return 0;

            var turnStarts = new List<int>();
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Role == "user" && _entries[i].TurnIndex > 0)
                    turnStarts.Add(i);
            }

            if (turnStarts.Count == 0)
                return 0;

            int totalEntryTokens = _entries.Sum(EstimateEntryTokens);
            double calibrationFactor = _calibrationFactor > 0 ? _calibrationFactor : 1.0;
            int targetRawTokens = (int)(targetTokens / calibrationFactor);
            int overheadTokens = Math.Max(0, _estimatedTokens - totalEntryTokens);
            int allowedEntryTokens = Math.Max(0, targetRawTokens - overheadTokens);

            int candidateStart = turnStarts[turnStarts.Count - 1];
            int retainedTokens = EstimateRangeTokens(candidateStart, _entries.Count);

            for (int i = turnStarts.Count - 2; i >= 0; i--)
            {
                int previousTurnStart = turnStarts[i];
                int previousTurnTokens = EstimateRangeTokens(previousTurnStart, candidateStart);
                if (retainedTokens + previousTurnTokens > allowedEntryTokens)
                    break;

                retainedTokens += previousTurnTokens;
                candidateStart = previousTurnStart;
            }

            return candidateStart;
        }

        private static int EstimateEntryTokens(ContextEntry entry)
        {
            int tokens = EstimateTokens(entry.Content)
                + EstimateMultimodalTokens(entry.MultimodalContent);
            if (!string.IsNullOrEmpty(entry.ReasoningContent))
                tokens += EstimateTokens(entry.ReasoningContent);
            return tokens;
        }

        private int EstimateRangeTokens(int startIndex, int endExclusive)
        {
            int tokens = 0;
            for (int i = startIndex; i < endExclusive && i < _entries.Count; i++)
                tokens += EstimateEntryTokens(_entries[i]);
            return tokens;
        }

        /// <summary>
        /// 将指定索引之前的条目移出会话存储，可选压缩为摘要。
        /// 即使没有压缩服务，也会移除旧条目以控制上下文大小。
        /// <para>
        /// <b>volatile 上下文快照会被一并移除（有意为之）</b>：落在压缩区间内的
        /// <c>IsVolatileSnapshot</c> 条目（由 <see cref="PersistCurrentVolatileSnapshot"/> 插入，
        /// 内容为「当前解决方案 + IDE 实时态 + Working Set 摘要」）不享受豁免，
        /// 会随区间整体移除，其信息只能由随后的摘要间接承载。
        /// </para>
        /// <para>
        /// 为什么不做豁免：这类内容每轮都由 <see cref="BuildVolatileContextBlock"/> 从 VS 实时状态
        /// 重新捕获，快照体积远大于其信息密度（符号名、光标位置、诊断行号），
        /// 保留旧快照既会占用预算，又会让模型看到早已失效的光标/选区，反而误导；
        /// 而摘要里保留的「做过什么」这类结论才是压缩后仍有价值的部分。
        /// 若将来确需保留，应在「选取压缩起点」（<c>ResolveCompressionStartIndex</c> /
        /// <c>FindTokenTargetStartIndex</c>）处把快照条目的下标纳入边界计算，
        /// 而不是在此处做区间过滤 —— 因为本方法的区间是由调用方给定的连续区间，
        /// 跳过后重新插回会破坏条目顺序与前缀缓存的稳定性。
        /// </para>
        /// </summary>
        /// <param name="entryStartIdx">压缩边界：下标小于该值的条目都会被移出存储。</param>
        /// <param name="compressionPrefix">
        /// 从对话开头截取到压缩边界末尾的完整消息前缀，供摘要调用复用前缀缓存；可为 null。
        /// </param>
        /// <param name="targetSummaryTokens">摘要的目标 Token 预算，供摘要器控制输出长度。</param>
        private void CompressEntriesBefore(
            int entryStartIdx,
            IReadOnlyList<ChatApiMessage>? compressionPrefix,
            int targetSummaryTokens)
        {
            if (entryStartIdx <= 0)
                return;

            // ── 与折叠互斥：压缩会移除并重排 _entries（下标漂移），期间不允许其它写入 ──
            if (!_compressionGate.Wait(CompressionGateWaitTimeoutMs))
            {
                Logger.Warn("[ContextCompression] 等待压缩闸门超时，本次跳过压缩");
                return;
            }

            _compressionGateOwnerThreadId = Environment.CurrentManagedThreadId;
            try
            {
                CompressEntriesBeforeCore(entryStartIdx, compressionPrefix, targetSummaryTokens);
            }
            finally
            {
                _compressionGateOwnerThreadId = 0;
                _compressionGate.Release();
            }
        }

        /// <summary>
        /// <see cref="CompressEntriesBefore"/> 的核心实现。
        /// </summary>
        /// <param name="entryStartIdx">压缩边界：下标小于该值的条目都会被移出存储。</param>
        /// <param name="compressionPrefix">压缩请求复用的完整消息前缀；可为 null。</param>
        /// <param name="targetSummaryTokens">摘要的目标 Token 预算。</param>
        /// <remarks>
        /// 调用方必须已持有 <see cref="_compressionGate"/>：本方法移除条目并追加摘要，
        /// 与折叠等历史写入互斥，否则下标会漂移。
        /// </remarks>
        private void CompressEntriesBeforeCore(
            int entryStartIdx,
            IReadOnlyList<ChatApiMessage>? compressionPrefix,
            int targetSummaryTokens)
        {
            var entriesToCompress = new List<ContextEntry>();
            // 需要从存储中移除的条目下标（= 区间内除「已折叠条目」外的全部条目）。
            // 折叠条目跳过但原位保留，因此不能用 RemoveRange 整段删除。
            var removeIndexes = new List<int>();
            int removedTokens = 0;

            for (int i = 0; i < entryStartIdx; i++)
            {
                var entry = _entries[i];

                // 已折叠轮次里的工具循环条目已由该轮总结代表，压缩时有意跳过：
                // 既不送入摘要器（避免双重概括），也不随区间从存储移除（避免压缩把总结事实抹掉）。
                // 它们本就是 Replay == false、不参与回放，跳过不会造成 tool_call_id 配对问题。
                if (IsFoldedTurnEntry(entry))
                    continue;

                entriesToCompress.Add(entry);
                removeIndexes.Add(i);
                removedTokens += EstimateTokens(entry.Content);
                removedTokens += EstimateMultimodalTokens(entry.MultimodalContent);
                if (!string.IsNullOrEmpty(entry.ReasoningContent))
                    removedTokens += EstimateTokens(entry.ReasoningContent);
            }

            // 过滤后若没有任何可压缩条目则提前返回，避免无意义的 LLM 调用与空白摘要。
            if (entriesToCompress.Count == 0) return;

            long lastCompressedEntryId = entriesToCompress.Max(e => e.EntryId);
            _lastCompressedEntryId = Math.Max(_lastCompressedEntryId, lastCompressedEntryId);
            int currentTurn = CurrentTurnIndex;
            if (currentTurn >= 0)
                _lastCompressedTurnIndex = Math.Max(_lastCompressedTurnIndex, currentTurn);

            // 确定压缩的轮次范围
            int fromTurn = entriesToCompress.Where(e => e.TurnIndex > 0).Select(e => e.TurnIndex).DefaultIfEmpty(1).First();
            int toTurn = entriesToCompress.Where(e => e.TurnIndex > 0).Select(e => e.TurnIndex).DefaultIfEmpty(fromTurn).Last();

            // ── 始终从会话存储中移除（无论有无 compressor）──
            //     注意：此区间内的 volatile 上下文快照（IsVolatileSnapshot）也会随之被移除，
            //     其原文由随后的摘要承载，属有意为之 —— 详见方法注释。
            //     已折叠条目（IsFoldedTurnEntry）不在此列：它们被有意跳过并原位保留。
            //     倒序逐条移除保证下标不漂移；Token 记账一次性扣减本区间累计的 removedTokens。
            for (int k = removeIndexes.Count - 1; k >= 0; k--)
                _history.RemoveAt(removeIndexes[k]);
            _history.AddEstimatedTokens(-removedTokens);
            _cachedDynamicBlock = null;

            // ── 同步完成摘要，确保同一轮后续消息构建立即包含压缩结果 ──
            if (_compressor != null)
            {
                _isCompressing = true;
                RaiseCompressionStateChanged(true);
                try
                {
                    var summary = WaitCompressionTask(() =>
                        _compressor.CompressTurnsAsync(
                            entriesToCompress,
                            fromTurn,
                            toTurn,
                            compressionPrefix,
                            CancellationToken.None,
                            targetSummaryTokens,
                            _history.CompressedSummaries.Count > 0));

                    // 摘要的唯一写入点是会话存储；压缩器只负责产出。
                    _history.AppendSummary(summary);
                    _cachedDynamicBlock = BuildDynamicContextBlock();
                    Logger.Info($"[ContextCompression] 压缩第 {fromTurn}-{toTurn} 轮: " +
                        $"{removedTokens} → {summary.CompressedTokens} tokens (摘要)");
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[ContextCompression] 压缩失败: {ex.Message}");
                    _cachedDynamicBlock = BuildDynamicContextBlock();
                }
                finally
                {
                    _isCompressing = false;
                    RaiseCompressionStateChanged(false);
                }
            }

            Logger.Info($"[ContextCompression] 裁剪 {entriesToCompress.Count} 条旧消息 " +
                $"(第 {fromTurn}-{toTurn} 轮, {removedTokens} tokens)，" +
                $"保留最近 {TurnCount} 轮" +
                (_compressor == null ? " (无压缩器，直接丢弃)" : ""));
        }

        /// <summary>
        /// 在同步调用链上等待压缩摘要任务完成。
        /// </summary>
        /// <param name="factory">创建摘要任务的委托；只应被调用一次。</param>
        /// <returns>摘要任务的返回值。</returns>
        /// <remarks>
        /// 请求构建链路是同步 API（<see cref="BuildApiMessagesSnapshot"/> 等），无法整体改为 async，
        /// 因此摘要生成处必须同步等待。直接在 UI 线程 <c>GetAwaiter().GetResult()</c> 会阻塞消息泵：
        /// 若异步续体需要回到该线程就会死锁。
        /// VS 宿主内改用 JoinableTaskFactory.Run —— 它把同步等待变成可泵消息的等待；
        /// 无 VS 宿主（单元测试 / 工具进程）时 JoinableTaskFactory 不可用，退回线程池执行：
        /// 线程池线程没有 SynchronizationContext，内部 await 的续体不会排队回调用线程，
        /// 因此等待不会形成死锁。
        /// </remarks>
        private static CompressedTurnSummary WaitCompressionTask(
            Func<System.Threading.Tasks.Task<CompressedTurnSummary>> factory)
        {
            Microsoft.VisualStudio.Threading.JoinableTaskFactory? jtf = null;
            try
            {
                jtf = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory;
            }
            catch (Exception ex)
            {
                // 非 VS 宿主：ThreadHelper 未初始化，取不到 JTF，退回线程池
                Logger.Info($"[ContextCompression] JoinableTaskFactory 不可用，压缩改在线程池执行: {ex.GetType().Name}");
            }

            if (jtf != null)
            {
                // 请求构建链路整体是同步 API（BuildApiMessagesSnapshot 等），无法在本方法内换成 await；
                // 这里是「必须同步」的边界调用（与项目内其他 ThreadHelper.JoinableTaskFactory.Run 用法一致）。
                return jtf.Run(factory);
            }

            // 此分支仅在无 VS 宿主的进程里走到（单元测试 / 工具进程）：
            // Task.Run 的目标线程没有 SynchronizationContext，内部 await 的续体不会排队回调用线程，
            // 同步等待不会形成经典死锁，因此无需 VSTHRD002 限制。
#pragma warning disable VSTHRD002
            return System.Threading.Tasks.Task.Run(factory).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        }

        private void RaiseCompressionStateChanged(bool isCompressing)
        {
            try
            {
                CompressionStateChanged?.Invoke(isCompressing, UsagePercent);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[ContextManager] 压缩状态通知失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 构建仅包含最近 N 轮的 API 消息列表（用于 Agent 子调用）。
        /// 委托给 BuildApiMessagesCore()，先按轮次计算起始索引。
        /// </summary>
        /// <param name="maxTurns">保留的最大轮次数</param>
        public List<ChatApiMessage> BuildApiMessagesRecentTurns(int maxTurns)
        {
            return BuildRequest(RequestScope.RecentTurns(maxTurns));
        }

        /// <summary>
        /// 统一的请求消息构建入口。
        /// <para>
        /// 历史构建路径（全量 / 最近 N 轮 / 仅前缀 / 子任务）全部经由本方法；
        /// scope 只决定「历史起始索引」与「尾部注入内容」，
        /// 稳定前缀、动态块、压缩判定、缓存边界与条目转换由既有核心共用，行为与拆分前一致。
        /// </para>
        /// <para>
        /// 说明：当前没有额外的装配开关，因此未引入 extras 参数；
        /// 若后续出现「同时改历史区间与尾部」的需求，再扩展为 BuildRequest(scope, extras)。
        /// </para>
        /// </summary>
        /// <param name="scope">装配范围，不能为 null。</param>
        /// <returns>构建好的消息列表。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="scope"/> 为 null。</exception>
        public List<ChatApiMessage> BuildRequest(RequestScope scope)
        {
            if (scope == null)
                throw new ArgumentNullException(nameof(scope));

            // ── 分层回退：关闭装配层 V2 时走改造前的内联路径 ──
            //    BuildLegacy 逐条复刻改造前四个方法体（不经 RequestScope 抽象），
            //    用于定位「统一入口」本身引入的问题。
            if (!ContextPipelineFlags.AssemblyV2)
                return BuildLegacy(scope);

            switch (scope.Kind)
            {
                case RequestScopeKind.PrefixOnly:
                {
                    string? dynamicBlock = _cachedDynamicBlock ?? BuildDynamicContextBlock();
                    return BuildApiMessagesSnapshot(
                        startEntryIdx: 0,
                        dynamicBlock,
                        entryLimitOverride: 0);
                }

                case RequestScopeKind.RecentTurns:
                {
                    int startEntryIdx = ResolveRecentTurnsStartIndex(scope.TurnCount);
                    return BuildApiMessagesCore(startEntryIdx < 0 ? 0 : startEntryIdx);
                }

                case RequestScopeKind.SubTask:
                {
                    var messages = BuildApiMessagesCore(0);
                    AppendSubTaskTail(
                        messages,
                        scope.SubTaskUserPrompt ?? string.Empty,
                        scope.SubTaskSystemPrompt ?? string.Empty);
                    return messages;
                }

                default:
                    return BuildApiMessagesCore(0);
            }
        }

        /// <summary>
        /// 装配层 V2 关闭时的旧路径：逐条复刻改造前四个公开方法的内联实现。
        /// <para>
        /// 与 <see cref="BuildRequest"/> 的差别仅在于「不经 scope 抽象直接分派」，
        /// 两者最终都落到 <c>BuildApiMessagesCore</c> / <c>BuildApiMessagesSnapshot</c>，
        /// 因此回退只影响入口层，不改变六层顺序与缓存边界。
        /// </para>
        /// </summary>
        /// <param name="scope">装配范围，不能为 null。</param>
        /// <returns>构建好的消息列表。</returns>
        private List<ChatApiMessage> BuildLegacy(RequestScope scope)
        {
            switch (scope.Kind)
            {
                case RequestScopeKind.PrefixOnly:
                {
                    string? dynamicBlock = _cachedDynamicBlock ?? BuildDynamicContextBlock();
                    return BuildApiMessagesSnapshot(0, dynamicBlock, 0);
                }

                case RequestScopeKind.RecentTurns:
                {
                    if (TurnCount <= scope.TurnCount)
                        return BuildApiMessagesCore(0);

                    int turnsToSkip = TurnCount - scope.TurnCount;
                    int userCount = 0;
                    int startEntryIdx = 0;
                    for (int i = 0; i < _entries.Count; i++)
                    {
                        if (_entries[i].Role == "user")
                        {
                            userCount++;
                            if (userCount > turnsToSkip)
                            {
                                startEntryIdx = i;
                                break;
                            }
                        }
                    }

                    return BuildApiMessagesCore(startEntryIdx);
                }

                case RequestScopeKind.SubTask:
                {
                    var messages = BuildApiMessagesCore(0);
                    AppendSubTaskTail(
                        messages,
                        scope.SubTaskUserPrompt ?? string.Empty,
                        scope.SubTaskSystemPrompt ?? string.Empty);
                    return messages;
                }

                default:
                    return BuildApiMessagesCore(0);
            }
        }

        /// <summary>
        /// 计算「最近 N 轮」的起始条目索引。
        /// </summary>
        /// <param name="maxTurns">保留的用户轮数。</param>
        /// <returns>起始索引；返回 -1 表示现有轮数未超出，可走全量。</returns>
        private int ResolveRecentTurnsStartIndex(int maxTurns)
        {
            if (TurnCount <= maxTurns)
                return -1;

            int turnsToSkip = TurnCount - maxTurns;
            int userCount = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Role == "user")
                {
                    userCount++;
                    if (userCount > turnsToSkip)
                        return i;
                }
            }

            return 0;
        }

        /// <summary>
        /// 计算「最近 N 轮」的起始条目索引，并把起点下限约束到指定执行起始位置。
        /// <para>
        /// 与 <see cref="ResolveRecentTurnsStartIndex"/> 的差异：后者的起点可能早于本次执行开始处，
        /// 把调用方不打算携带的更早轮次也带进来。本方法保证起点不早于
        /// <paramref name="minEntryIndex"/>，且必定落在一条 <c>role == "user"</c> 的条目上，
        /// 避免窗口以 assistant/tool 开头导致上游返回 HTTP 400。
        /// </para>
        /// </summary>
        /// <param name="maxTurns">窗口内最多保留的 user 轮次数；&lt;= 0 表示不限制。</param>
        /// <param name="minEntryIndex">本次执行开始时的条目数，作为窗口下限。</param>
        /// <returns>起点索引（必定 &gt;= <paramref name="minEntryIndex"/> 且为 user 条目）；无法满足时返回 -1。</returns>
        public int ResolveRecentTurnsStartIndexFromUser(int maxTurns, int minEntryIndex)
        {
            if (maxTurns <= 0) return -1;

            int floor = minEntryIndex < 0 ? 0 : Math.Min(minEntryIndex, _entries.Count);
            int floorUser = FindNextUserIndex(floor);

            // baseIdx < 0 表示总轮数未超过 N，无需按 N 截断；此时仍不能越过本次执行起点。
            int baseIdx = ResolveRecentTurnsStartIndex(maxTurns);
            int start = (baseIdx < 0 || baseIdx < floorUser) ? floorUser : baseIdx;

            // 兜底回退到最近的 user：写入路径可能让起点落在非 user 边界上。
            for (int i = start; i >= floor && i < _entries.Count; i--)
            {
                if (string.Equals(_entries[i].Role, "user", StringComparison.Ordinal))
                    return i;
            }

            // 未找到合格起点时返回 -1，由调用方改用 floor 对应的 user 边界；
            // 绝不返回小于 floor 的索引，否则窗口会越过本次执行起点
            return -1;
        }

        /// <summary>
        /// 自指定索引向后查找第一条 user 条目。
        /// </summary>
        /// <param name="fromIndex">起始索引（含）。</param>
        /// <returns>命中的索引；未找到时返回修正后的 <paramref name="fromIndex"/>，由调用方按兜底处理。</returns>
        private int FindNextUserIndex(int fromIndex)
        {
            if (fromIndex < 0) fromIndex = 0;

            for (int i = fromIndex; i < _entries.Count; i++)
            {
                if (string.Equals(_entries[i].Role, "user", StringComparison.Ordinal))
                    return i;
            }

            return fromIndex;
        }

        /// <summary>
        /// 构建 Plan 专用的历史窗口：起点由 <see cref="ResolveRecentTurnsStartIndexFromUser"/> 决定。
        /// <para>
        /// 与 <see cref="BuildApiMessagesRecentTurns"/> 的差异是起点受执行起始位置约束，
        /// 且起点必定落在 user 边界上——「tool 无对应 assistant 声明」或「assistant 无前置 user」
        /// 都会让上游直接返回 HTTP 400，因此不从非 user 条目开始切窗。
        /// </para>
        /// <para>
        /// 已知边界：<see cref="BuildApiMessagesCore"/> 在触发上下文压缩时会把起点重置为 0，
        /// 此时窗口退化为全量历史；压缩已移除前段内容，语义等价，但调用方不应假设返回值一定从指定索引起。
        /// </para>
        /// </summary>
        /// <param name="maxTurns">窗口内最多保留的 user 轮次数。</param>
        /// <param name="minEntryIndex">本次执行开始时的条目数。</param>
        /// <returns>含 system 前缀的历史消息列表；不含当前 user 提示词，且历史起点不早于 <paramref name="minEntryIndex"/>。</returns>
        public List<ChatApiMessage> BuildApiMessagesPlanWindow(int maxTurns, int minEntryIndex)
        {
            // floor 必须夹在 [0, _entries.Count]，防止调用方传入越界锚点导致后续索引访问异常
            int floor = minEntryIndex < 0 ? 0 : Math.Min(minEntryIndex, _entries.Count);

            // floor 对应的 user 边界只解析一次：下方两条兜底路径用的是同一个结果
            int floorUser = FindNextUserIndex(floor);

            int start = ResolveRecentTurnsStartIndexFromUser(maxTurns, minEntryIndex);
            if (start < 0) start = floorUser;

            // ── 兜底：当前契约下理论不可达 ──
            //   ResolveRecentTurnsStartIndexFromUser 的非负返回值必定 >= floor（其兜底循环以 floor 为界，
            //   起点表达式在 baseIdx 更小时取 floorUser），而 floorUser 由 FindNextUserIndex(floor) 得到、
            //   同样 >= floor。因此本分支只会在上述契约被改坏时生效，用于防止越界把进入 Plan 前的
            //   主会话轮次带回来；不要据此推断上游真的会返回越界值。
            if (start < floor) start = floorUser;

            // ── 最后一道防线：起点必须是「会被真正重放的 user」──
            //   BuildApiMessagesSnapshot 会跳过 Replay==false 与空壳条目；
            //   若起点处的 user 恰好被跳过，历史首条就会变成 assistant/tool，
            //   上游会以「assistant 无前置 user」或「tool 无对应声明」直接返回 HTTP 400。
            //   未找到合格起点时保持原 start：Plan 场景下阶段提示词已落库，必然命中。
            for (int i = start; i < _entries.Count; i++)
            {
                var candidate = _entries[i];
                if (candidate.Replay
                    && string.Equals(candidate.Role, "user", StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(candidate.Content))
                {
                    start = i;
                    break;
                }
            }

            return BuildApiMessagesCore(start);
        }

        /// <summary>
        /// 在消息尾部追加子任务提示，保证尾部签名恒为 [user][system]。
        /// <para>
        /// 末尾原为 system 时以新对象替换（不修改原对象），否则直接追加两条。
        /// 这些提示与子任务返回结果一律不落库，避免污染下一轮主对话历史。
        /// </para>
        /// </summary>
        /// <param name="messages">待修改的消息列表，不能为 null。</param>
        /// <param name="userPrompt">子任务 user 提示。</param>
        /// <param name="systemPrompt">子任务 system 指令。</param>
        /// <exception cref="ArgumentNullException"><paramref name="messages"/> 为 null。</exception>
        private static void AppendSubTaskTail(
            List<ChatApiMessage> messages, string userPrompt, string systemPrompt)
        {
            if (messages == null)
                throw new ArgumentNullException(nameof(messages));

            if (messages.Count > 0 && messages[messages.Count - 1].Role == "system")
            {
                int last = messages.Count - 1;
                messages.Insert(last, new ChatApiMessage { Role = "user", Content = userPrompt });
                messages[last + 1] = new ChatApiMessage { Role = "system", Content = systemPrompt };
            }
            else
            {
                messages.Add(new ChatApiMessage { Role = "user", Content = userPrompt });
                messages.Add(new ChatApiMessage { Role = "system", Content = systemPrompt });
            }
        }

        /// <summary>
        /// 移除指定索引之后的所有消息（用于重试/编辑场景）。
        /// </summary>
        public void TrimAfter(int entryIndex)
        {
            if (entryIndex < 0 || entryIndex >= _entries.Count) return;

            int removeCount = _entries.Count - entryIndex;

            // 先算出被移除区间占用的 token，再连同结构变更一次性交给存储侧扣减：
            // 两步分开写时，循环条件写错会让估算值与实际条目长期偏离却无人察觉。
            int removedTokens = 0;
            for (int i = entryIndex; i < _entries.Count; i++)
            {
                removedTokens += EstimateTokens(_entries[i].Content);
                removedTokens += EstimateMultimodalTokens(_entries[i].MultimodalContent);
                if (!string.IsNullOrEmpty(_entries[i].ReasoningContent))
                    removedTokens += EstimateTokens(_entries[i].ReasoningContent);
            }

            _history.RemoveRange(entryIndex, removeCount, -removedTokens);
        }

        /// <summary>
        /// 移除最后一个 user 消息及其之后的所有条目，同时清除不属于任何轮次的 custom 消息
        /// （如 skill 指令）。用于重试/编辑回退场景。
        /// </summary>
        /// <summary>
        /// 移除最后一条助手消息（用于流式取消时不保存不完整回复）。
        /// </summary>
        public void RemoveLastAssistantMessage()
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].Role == "assistant")
                {
                    // 口径与原实现保持一致：只扣正文与思维链，不扣多模态
                    //（assistant 条目不含图片块，多扣会把估算值扣成负数）。
                    int removedTokens = EstimateTokens(_entries[i].Content);
                    if (!string.IsNullOrEmpty(_entries[i].ReasoningContent))
                        removedTokens += EstimateTokens(_entries[i].ReasoningContent);
                    _history.RemoveAt(i, -removedTokens);
                    return;
                }
            }
        }

        #endregion

        #region Core API — Token 管理

        /// <summary>
        /// 估算文本的 Token 数。
        /// 改进版：1 英文字符 ≈ 0.3 token，1 中文字符 ≈ 0.6 token，
        /// 1 数字/符号 ≈ 0.3 token，CJK 标点 ≈ 0.6 token。
        /// </summary>
        public static int EstimateTokens(string? text)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            int chineseChars = 0;
            int otherChars = 0;
            foreach (char c in text!)
            {
                // CJK 统一表意文字 + CJK 扩展
                if ((c >= 0x4E00 && c <= 0x9FFF) ||
                    (c >= 0x3400 && c <= 0x4DBF) ||
                    (c >= 0x20000 && c <= 0x2A6DF))
                {
                    chineseChars++;
                }
                // CJK 标点符号
                else if ((c >= 0x3000 && c <= 0x303F) ||
                         (c >= 0xFF00 && c <= 0xFFEF))
                {
                    chineseChars++;
                }
                else if (!char.IsWhiteSpace(c))
                {
                    otherChars++;
                }
            }
            // 1 中文 ≈ 0.6 token, 1 英文/数字 ≈ 0.3 token
            return (int)(chineseChars * 0.6 + otherChars * 0.3) + 1;
        }

        /// <summary>
        /// 估算消息列表的 Token 数。与持久化统计不同，这里包含
        /// tool_calls 的函数名和参数，适用于 Handoff 转发快照。
        /// </summary>
        public static int EstimateMessageTokens(IEnumerable<ChatApiMessage>? messages)
        {
            if (messages == null) return 0;

            int tokens = 0;
            foreach (var message in messages)
            {
                if (message == null) continue;

                tokens += EstimateTokens(message.Content);
                tokens += EstimateMultimodalTokens(message.MultimodalContent);
                tokens += EstimateTokens(message.ReasoningContent);
                if (message.ToolCalls == null) continue;

                foreach (var toolCall in message.ToolCalls)
                {
                    tokens += EstimateTokens(toolCall.Function?.Name);
                    tokens += EstimateTokens(toolCall.Function?.Arguments);
                }
            }

            return tokens;
        }

        private static int EstimateMultimodalTokens(List<ChatContentPart>? parts)
        {
            if (parts == null || parts.Count == 0)
                return 0;

            int tokens = 0;
            foreach (var part in parts)
            {
                if (part.Type == "text")
                {
                    tokens += EstimateTokens(part.Text);
                }
                else if (part.Type == "image_url")
                {
                    // 图片按尺寸/张数估算，绝不把 base64 data URI 当文本字符计数
                    tokens += EstimateImageTokens(part.ImageUrl?.Url);
                }
                else if (part.Type == "file")
                {
                    // file_id 引用极小；file_data 是 base64 数据，同样不能当文本计数
                    tokens += EstimateTokens(part.File?.FileId);
                    if (part.File?.FileData != null)
                        tokens += EstimateImageTokens(part.File.FileData);
                    tokens += EstimateTokens(part.File?.Filename);
                }
                else
                {
                    // 未知类型兜底
                    tokens += EstimateTokens(part.Text);
                }
            }
            return tokens;
        }

        /// <summary>
        /// 估算单张图片的 token 数，依据 DeepSeek Vision 文档的尺寸换算规则：
        /// 推理前会缩放，使有效面积落在约 [384×384, 800×800] 之间，上限约 384 token/张。
        /// https://api-docs.deepseek.com/guides/vision/#token-usage
        /// </summary>
        private static int EstimateImageTokens(string? imageUrl)
        {
            if (string.IsNullOrWhiteSpace(imageUrl))
                return 0;

            const int tokMin = 85;
            const int tokMax = 384;
            const double minArea = 384.0 * 384.0;
            const double maxArea = 800.0 * 800.0;
            const double pixelsPerToken = 1667.0;

            // 外链 http(s) URL：拿不到本地尺寸，按中等图片估算
            if (!imageUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return 256;

            int comma = imageUrl.IndexOf(',');
            if (comma < 0 || comma + 1 >= imageUrl.Length)
                return 256;

            try
            {
                byte[] bytes = Convert.FromBase64String(imageUrl.Substring(comma + 1));
                if (TryGetImageDimensions(bytes, out int width, out int height))
                {
                    double area = (double)width * height;
                    double effectiveArea = Math.Min(maxArea, Math.Max(minArea, area));
                    int tok = (int)Math.Round(effectiveArea / pixelsPerToken);
                    return Math.Max(tokMin, Math.Min(tokMax, tok));
                }
            }
            catch
            {
                // 解析失败按中等图片兜底，避免计数异常
            }

            return 256;
        }

        /// <summary>
        /// 从图像字节中解析宽高。支持 PNG / JPEG / GIF / WebP(VP8X/VP8L)；失败返回 false。
        /// </summary>
        private static bool TryGetImageDimensions(byte[] b, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (b == null || b.Length < 24) return false;

            // PNG：签名 + IHDR，宽高在 offset 16/20（大端）
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
            {
                width = (b[16] << 24) | (b[17] << 16) | (b[18] << 8) | b[19];
                height = (b[20] << 24) | (b[21] << 16) | (b[22] << 8) | b[23];
                return width > 0 && height > 0;
            }

            // GIF：宽高在 offset 6/8（小端）
            if (b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b.Length >= 10)
            {
                width = b[6] | (b[7] << 8);
                height = b[8] | (b[9] << 8);
                return width > 0 && height > 0;
            }

            // JPEG：FF D8 FF，扫描 SOF 标记
            if (b[0] == 0xFF && b[1] == 0xD8)
                return TryGetJpegDimensions(b, out width, out height);

            // WebP：RIFF .... WEBP
            if (b.Length >= 30
                && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'
                && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P')
                return TryGetWebPDimensions(b, out width, out height);

            return false;
        }

        private static bool TryGetJpegDimensions(byte[] b, out int width, out int height)
        {
            width = 0;
            height = 0;
            int i = 2;
            while (i + 9 < b.Length)
            {
                if (b[i] != 0xFF)
                {
                    i++;
                    continue;
                }

                int marker = b[i + 1];
                if (marker == 0xFF) { i++; continue; }            // 填充字节
                if (marker == 0xD9) break;                        // EOI
                if (marker == 0xD8 || marker == 0x01) { i += 2; continue; }
                if (marker >= 0xD0 && marker <= 0xD7) { i += 2; continue; } // RSTn

                int segLen = (b[i + 2] << 8) | b[i + 3];
                if (segLen < 2) break;

                // SOF0~SOF15，排除 DHT(0xC4)/JPG(0xC8)/DAC(0xCC)
                bool isSof = marker >= 0xC0 && marker <= 0xCF
                    && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                if (isSof)
                {
                    height = (b[i + 5] << 8) | b[i + 6];
                    width = (b[i + 7] << 8) | b[i + 8];
                    return width > 0 && height > 0;
                }

                i += 2 + segLen;
            }
            return false;
        }

        private static bool TryGetWebPDimensions(byte[] b, out int width, out int height)
        {
            width = 0;
            height = 0;

            // VP8X（扩展）：canvas 尺寸在 offset 24/27（24 位小端，值为尺寸-1）
            if (b[12] == 'V' && b[13] == 'P' && b[14] == '8' && b[15] == 'X')
            {
                width = 1 + (b[24] | (b[25] << 8) | (b[26] << 16));
                height = 1 + (b[27] | (b[28] << 8) | (b[29] << 16));
                return width > 0 && height > 0;
            }

            // VP8L（无损）：chunk payload 首字节 0x2F，随后 4 字节小端含 14bit 宽-1 / 高-1
            if (b.Length >= 26 && b[12] == 'V' && b[13] == 'P' && b[14] == '8' && b[15] == 'L')
            {
                int v = b[21] | (b[22] << 8) | (b[23] << 16) | (b[24] << 24);
                width = (v & 0x3FFF) + 1;
                height = ((v >> 14) & 0x3FFF) + 1;
                return width > 0 && height > 0;
            }

            return false;
        }

        private static List<ChatContentPart>? CloneContentParts(List<ChatContentPart>? parts)
            => ChatMessageCloner.CloneContentParts(parts);

        /// <summary>
        /// 当估算 Token 超过预算时，自动修剪最旧的轮次（旧行为，无压缩服务时使用）。
        /// 使用校准后估算值作为阈值比较，确保在 API 真实 token 消耗接近预算时触发。
        /// </summary>
        public void AutoTrimIfNeeded()
        {
            while (EstimatedTokens > TokenBudget && TurnCount > AutoTrimTurns + 1)
            {
                TrimOldestTurn();
            }
        }

        /// <summary>
        /// 移除最旧的一轮对话（一个 user 消息 + 其后续的 assistant/tool 消息）。
        /// 仅在无压缩服务时作为回退使用。
        /// </summary>
        public void TrimOldestTurn()
        {
            // 找到第一个 user 消息
            int startIdx = -1;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Role == "user" && _entries[i].TurnIndex > 0)
                {
                    startIdx = i;
                    break;
                }
            }

            if (startIdx < 0) return;

            int firstTurnIndex = _entries[startIdx].TurnIndex;

            // 移除从 startIdx 到下一个 user 消息（不含）之间的所有条目
            int endIdx = _entries.Count;
            for (int i = startIdx + 1; i < _entries.Count; i++)
            {
                if (_entries[i].Role == "user")
                {
                    endIdx = i;
                    break;
                }
            }

            // 先算出被移除区间的 token，再连同结构变更一次性交给存储侧扣减
            int removedTokens = 0;
            for (int i = startIdx; i < endIdx; i++)
            {
                removedTokens += EstimateTokens(_entries[i].Content);
                removedTokens += EstimateMultimodalTokens(_entries[i].MultimodalContent);
                if (!string.IsNullOrEmpty(_entries[i].ReasoningContent))
                    removedTokens += EstimateTokens(_entries[i].ReasoningContent);
            }

            _history.RemoveRange(startIdx, endIdx - startIdx, -removedTokens);
        }

        /// <summary>
        /// 获取上下文统计信息。
        /// </summary>
        public ContextStats GetStats()
        {
            // 后台 Agent 写入与 UI 统计读取可能并发发生。List<T>.ToArray() 不做版本枚举，
            // 但扩容瞬间仍可能复制到未初始化槽位；统计属于只读诊断数据，跳过空槽位即可。
            var entries = _entries
                .ToArray()
                .Where(e => e is not null)
                .ToArray();

            var stats = new ContextStats
            {
                EstimatedTokens = EstimatedTokens,
                TokenBudget = TokenBudget,
                MessageCount = entries.Length,
                TurnCount = entries
                    .Where(e => e.Role == "user" && e.TurnIndex > 0)
                    .Select(e => e.TurnIndex)
                    .Distinct()
                    .Count(),
                ToolCallCount = entries.Sum(e => e.ToolCalls?.Count ?? 0),
                SystemPromptTokens = EstimateTokens(_systemPrompt),
                CompressedTurns = _history.CompressedSummaries.Count,
                CompressedSummaryTokens = ContextCompressorService.SumCompressedTokens(_history.CompressedSummaries),
            };

            // 统计工具调用结果 token
            stats.ToolResultTokens = entries
                .Where(e => e.Role == "tool")
                .Sum(e => EstimateTokens(e.Content));

            return stats;
        }

        /// <summary>
        /// 使用 API 返回的实际 prompt_tokens 校准本地字符级估算。
        /// 使用指数移动平均 (EMA) 平滑校准系数，避免单次波动。
        /// 应在每次 Chat API 调用完成后调用。
        ///
        /// 幂等保护：同一份 usage 常被两条链路各上报一次（BaseAgent 工具循环内按轮
        /// 上报、UI 层 RefreshConsumptionDisplay 收尾上报），二者共享 _apiService.LastUsage。
        /// 若不去重，同一 ratio 会被 EMA 连乘两次，估算因子被过度拉向单次观测值。
        /// 故此处以 prompt_tokens 作为「同一次 API 调用」的标识，重复值直接忽略。
        /// 说明：不同调用的 prompt_tokens 相同属于极小概率（上下文逐轮增长），
        /// 即使偶发碰撞也只是少校准一次，远优于重复叠加。
        /// </summary>
        /// <param name="actualPromptTokens">API usage 中的实际 prompt_tokens</param>
        public void CalibrateFromApiUsage(long actualPromptTokens)
        {
            if (actualPromptTokens <= 0 || _estimatedTokens <= 0) return;

            // ── 同一份 usage 去重（多链路重复上报）──
            if (actualPromptTokens == _lastCalibratedPromptTokens) return;

            // 计算本次调用的实际/估算比率
            double ratio = (double)actualPromptTokens / _estimatedTokens;

            // 合理性检查：比率在 0.2 ~ 10 之间才参与校准（过滤异常值）
            if (ratio < 0.2 || ratio > 10.0) return;

            // 记录已校准的 usage 标识；放在合理性检查之后，确保被过滤的异常值
            // 不会占用该标识而误挡掉后续同值的合法校准
            _lastCalibratedPromptTokens = actualPromptTokens;

            // 指数移动平均：newFactor = oldFactor * (1 - α) + ratio * α
            _calibrationFactor = _calibrationFactor * (1 - CalibrationAlpha) + ratio * CalibrationAlpha;

            Logger.Info($"[ContextCalibration] API prompt_tokens={actualPromptTokens}, " +
                        $"rawEstimate={_estimatedTokens}, ratio={ratio:F3}, " +
                        $"newFactor={_calibrationFactor:F3}");
        }

        #endregion

        #region Core API — 查询与序列化

        /// <summary>
        /// 获取所有 user/assistant 角色的原始消息列表（用于持久化和 UI）。
        /// </summary>
        /// <remarks>
        /// 排除 <c>Replay == false</c> 的对账补写条目（子任务提示等脚手架），
        /// 使 UI 展示与轮次语义保持一致；这类内容仍保留在 <c>_entries</c> 中可追溯。
        /// <para>
        /// 返回的是「回放视图」，与 <c>_entries</c> 不是同一套下标坐标系：
        /// 本列表下标不可回代 <c>_entries</c>，需要条目总数时请用 <see cref="GetEntryCount"/>。
        /// </para>
        /// </remarks>
        public List<ChatApiMessage> GetConversationHistory()
        {
            return _entries
                .Where(e => e.Replay && (e.Role == "user" || e.Role == "assistant"))
                .Select(e => new ChatApiMessage
                {
                    Role = e.Role,
                    Content = e.Content,
                    MultimodalContent = CloneContentParts(e.MultimodalContent),
                    ReasoningContent = e.ReasoningContent,
                })
                .ToList();
        }

        /// <summary>
        /// 获取包含所有角色（含 tool）的完整消息列表，用于完整持久化。
        /// 恢复时使用 RestoreFullContext()。
        /// </summary>
        /// <remarks>
        /// 排除 <c>Replay == false</c> 的脚手架条目（子任务尾提示、Agent 行为指令、volatile 块）：
        /// 它们由请求构建器在每次请求时按需重新生成，语义不会丢失；
        /// 若写入持久化，恢复时无法区分其「不重放」属性，会被当成历史重放，反而污染后续请求。
        /// 这类内容在本次会话内仍完整保留在 <c>_entries</c> 中，可经 <see cref="GetDebugSummary"/> 追溯。
        /// <para>
        /// 返回的是「回放视图」，与 <c>_entries</c> 不是同一套下标坐标系：
        /// 本列表长度小于 <see cref="GetEntryCount"/>（隐藏条目已剔除），
        /// 不可用本列表下标回代 <c>_entries</c>。
        /// </para>
        /// </remarks>
        public List<ChatApiMessage> GetFullContext()
        {
            return _entries
                .Where(e => e.Replay)
                .Select(e => new ChatApiMessage
                {
                    Role = e.Role,
                    Content = e.Content,
                    MultimodalContent = CloneContentParts(e.MultimodalContent),
                    ReasoningContent = e.ReasoningContent,
                    ToolCalls = CloneToolCalls(e.ToolCalls),
                    ToolCallId = e.ToolCallId,
                    Name = e.Name,
                })
                .ToList();
        }

        /// <summary>
        /// 从完整消息列表恢复上下文（含 tool 消息）。
        /// <para>
        /// 兼容入口：内部复用旧格式迁移逻辑，先转成快照再一次性恢复，
        /// 从而与「从旧会话文件迁移」采用完全相同的映射口径（system 归入冻结提示词、
        /// tool 消息按相邻 assistant.tool_calls 关联、TurnIndex 逐 user 递增）。
        /// </para>
        /// </summary>
        /// <param name="fullHistory">旧格式的消息列表；null 或空表示清空上下文。</param>
        public void RestoreFullContext(List<ChatApiMessage> fullHistory)
        {
            if (fullHistory == null || fullHistory.Count == 0)
            {
                Reset();
                return;
            }

            var legacySession = new ChatSession { ApiHistory = fullHistory };
            var snapshot = legacySession.UpgradeLegacyHistory();
            if (snapshot == null)
            {
                Reset();
                return;
            }

            Restore(snapshot);
        }

        /// <summary>
        /// 清空所有上下文。
        /// 单点转发到 <see cref="Reset"/>，避免逐字段手工清理时遗漏新增状态。
        /// </summary>
        public void Clear()
        {
            Reset();
        }

        /// <summary>
        /// 导出当前会话的完整快照：存储状态（条目 / 摘要 / 游标）+ 会话级上下文配置。
        /// 快照是持久化与跨会话恢复的唯一载体，一次导出即包含全部权威状态。
        /// <para>
        /// 已折叠轮次中被隐藏的工具循环条目（<c>Replay=false</c>）不会进入快照：
        /// 它们只在运行期内存中保留供 <see cref="SyncSentMessagesToHistory"/> 对账匹配，
        /// 不随快照落盘，从而减小会话主文件体积；界面的完整过程记录由独立 UI 文件的
        /// <c>treeDataJson</c> 承载。
        /// </para>
        /// </summary>
        /// <param name="treeDataJson">对话分支树的序列化 JSON；由界面层传入，保证树与历史来自同一次导出。</param>
        /// <returns>可持久化的快照实例。</returns>
        public SessionHistorySnapshot ExportSnapshot(string? treeDataJson = null)
        {
            var snapshot = new SessionHistorySnapshot
            {
                NextEntryId = _history.NextEntryId,
                LastCompressedEntryId = _history.LastCompressedEntryId,
                CurrentTurnIndex = _history.CurrentTurnIndex,
                LastCompressedTurnIndex = _history.LastCompressedTurnIndex,
                EstimatedTokens = _history.EstimatedTokens,
                CalibrationFactor = _history.CalibrationFactor,
                LastCalibratedPromptTokens = _history.LastCalibratedPromptTokens,
                FixedSystemPrompt = _fixedSystemPrompt,
                MemoryContext = _memoryContext,
                SkillContext = _skillContext,
                AlwaysInjectSkillsContext = _alwaysInjectSkillsContext,
                IdeContext = _ideContext,
                SolutionContext = _solutionContext,
                WorkspaceRoot = _workspaceRoot,
                TreeDataJson = treeDataJson,
                Usage = _history.Usage.Clone(),
            };

            // 先一次性收集已折叠轮次号，避免在导出循环里逐条调用 O(n) 的 IsTurnFolded。
            var foldedTurns = new HashSet<int>();
            foreach (var entry in _history.Entries)
            {
                if (entry == null || !entry.Replay || entry.TurnIndex <= 0) continue;
                if (IsFoldedSummaryEntry(entry))
                    foldedTurns.Add(entry.TurnIndex);
            }

            foreach (var entry in _history.Entries)
            {
                if (entry == null) continue;

                // 折叠隐藏条目只在运行期内存保留用于对账匹配，不写入快照/主文件：
                // 主文件不再携带被折叠的完整工具调用与思考内容，体积显著减小；
                // 条件限定在「已折叠轮次」内，保留其它非折叠 Replay=false 脚手架条目的原有行为。
                if (!entry.Replay
                    && entry.TurnIndex > 0
                    && foldedTurns.Contains(entry.TurnIndex))
                {
                    continue;
                }

                snapshot.Entries.Add(ContextEntryDto.FromEntry(entry));
            }

            foreach (var summary in _history.CompressedSummaries)
                snapshot.CompressedSummaries.Add(summary);

            return snapshot;
        }

        /// <summary>
        /// 用快照整体恢复会话状态：条目、压缩摘要、全部游标与会话级上下文配置。
        /// 条目按快照原样还原，保留 <c>EntryId</c> / <c>TurnIndex</c> / <c>Replay</c> 语义，
        /// 因此恢复时无需再依据内容前缀猜测「是否真实用户轮次」。
        /// </summary>
        /// <param name="snapshot">由 <see cref="ExportSnapshot"/> 或老数据迁移产出的快照。</param>
        /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> 为 null。</exception>
        public void Restore(SessionHistorySnapshot snapshot)
        {
            if (snapshot == null)
                throw new ArgumentNullException(nameof(snapshot));

            var entries = new List<ContextEntry>(snapshot.Entries.Count);
            foreach (var dto in snapshot.Entries)
                entries.Add(dto.ToEntry());

            // ── 旧数据入口的一次性结构规范化 ──
            //    发送前的规范化管道已不再处理这四类问题（改由写入不变量与写时合并保证），
            //    但持久化数据可能是旧版本写下的，必须在这里补齐，否则打开旧会话后首个请求即 400。
            // 旧快照不携带 Kind：按内容一次性补标，此后读取侧判定不再解释内容。
            ResolveRestoredEntryKinds(entries);
            NormalizeRestoredEntries(entries);

            _history.ReplaceEntries(entries);
            _history.ReplaceSummaries(snapshot.CompressedSummaries);

            _history.NextEntryId = snapshot.NextEntryId;
            _history.LastCompressedEntryId = snapshot.LastCompressedEntryId;
            _history.CurrentTurnIndex = snapshot.CurrentTurnIndex;
            _history.LastCompressedTurnIndex = snapshot.LastCompressedTurnIndex;
            _history.EstimatedTokens = snapshot.EstimatedTokens;
            _history.CalibrationFactor = snapshot.CalibrationFactor;
            _history.LastCalibratedPromptTokens = snapshot.LastCalibratedPromptTokens;

            _fixedSystemPrompt = snapshot.FixedSystemPrompt;
            _memoryContext = snapshot.MemoryContext;
            _skillContext = snapshot.SkillContext;
            _alwaysInjectSkillsContext = snapshot.AlwaysInjectSkillsContext;
            _ideContext = snapshot.IdeContext;
            _solutionContext = snapshot.SolutionContext;
            _workspaceRoot = snapshot.WorkspaceRoot;

            _history.ReplaceUsage(snapshot.Usage);

            _cacheSnapshotEntryIndex = null;
            _cachedDynamicBlock = null;
        }

        /// <summary>
        /// 对「从持久化数据恢复」的条目做一次性结构规范化。
        /// <para>
        /// 覆盖四类历史遗留缺陷：tool 缺 <c>tool_call_id</c>、assistant 无正文且无工具调用、
        /// assistant 缺 <c>reasoning_content</c>、相邻同角色。
        /// 运行时路径由 <see cref="TryCreateEntry"/> 的写入不变量与写时合并保证不再产生这些问题，
        /// 因此该规范化只在恢复入口执行一次，发送前不再重复清洗。
        /// </para>
        /// </summary>
        /// <param name="entries">恢复出的条目列表，就地修改。</param>
        private static void NormalizeRestoredEntries(List<ContextEntry> entries)
        {
            if (entries == null || entries.Count == 0)
                return;

            // 注意：本方法不会删除 user 条目（仅删除无 tool_call_id 的 tool 与空壳 assistant，
            //       相邻同角色则合并），因此恢复后不会出现「Plan 阶段历史里 user 全丢、只剩 assistant/tool」的情况。
            //       Plan 历史窗口的 user 边界由 ResolveRecentTurnsStartIndexFromUser 与
            //       BuildApiMessagesPlanWindow 的可重放 user 兜底共同保证，此处无需额外剔除逻辑。

            int removed = 0;
            int backfilled = 0;
            int mergedCount = 0;

            // ① tool 缺 tool_call_id：无法与任何 assistant 声明配对
            removed += entries.RemoveAll(entry =>
                string.Equals(entry.Role, "tool", StringComparison.Ordinal)
                && string.IsNullOrEmpty(entry.ToolCallId));

            // ② assistant 既无正文也无工具调用：空壳消息
            removed += entries.RemoveAll(entry =>
                string.Equals(entry.Role, "assistant", StringComparison.Ordinal)
                && string.IsNullOrEmpty(entry.Content)
                && entry.MultimodalContent is not { Count: > 0 }
                && entry.ToolCalls is not { Count: > 0 });

            // ③ assistant 缺 reasoning_content：归一化为空串（带 tools 的请求要求全量回传该字段）
            foreach (var entry in entries)
            {
                if (string.Equals(entry.Role, "assistant", StringComparison.Ordinal)
                    && entry.ReasoningContent == null)
                {
                    entry.ReasoningContent = string.Empty;
                    backfilled++;
                }
            }

            // ④ 相邻同角色（user / assistant）：合并而非保留，tool 连续是合法的
            for (int i = entries.Count - 1; i > 0; i--)
            {
                var current = entries[i];
                var previous = entries[i - 1];

                bool sameMergeableRole =
                    (string.Equals(current.Role, "user", StringComparison.Ordinal)
                     && string.Equals(previous.Role, "user", StringComparison.Ordinal))
                    || (string.Equals(current.Role, "assistant", StringComparison.Ordinal)
                        && string.Equals(previous.Role, "assistant", StringComparison.Ordinal));
                if (!sameMergeableRole)
                    continue;

                // 步骤清单与当前任务目标是独立的轮内注入 user，恢复时不得再次合并，
                // 否则旧会话步进后会在该位置改变请求前缀、打断 Prefix Cache。
                if (string.Equals(current.Role, "user", StringComparison.Ordinal)
                    && (current.Kind == ContextEntryKind.TurnInjection
                        || previous.Kind == ContextEntryKind.TurnInjection
                        || current.Kind == ContextEntryKind.FoldedTurnSummary
                        || previous.Kind == ContextEntryKind.FoldedTurnSummary))
                {
                    continue;
                }

                // 视觉块需要字节级去重，复用发送侧的同一实现，避免两套合并语义
                if (current.MultimodalContent is { Count: > 0 } || previous.MultimodalContent is { Count: > 0 })
                {
                    previous.MultimodalContent = OpenAiCompatibleProvider.MergeUserContentParts(
                        new ChatApiMessage
                        {
                            Role = previous.Role,
                            Content = previous.Content,
                            MultimodalContent = previous.MultimodalContent,
                        },
                        new ChatApiMessage
                        {
                            Role = current.Role,
                            Content = current.Content,
                            MultimodalContent = current.MultimodalContent,
                        });
                    previous.Content = null;
                }
                else if (!string.IsNullOrWhiteSpace(current.Content))
                {
                    previous.Content = string.IsNullOrWhiteSpace(previous.Content)
                        ? current.Content
                        : previous.Content + ConsecutiveSameRoleMergeRule.MergeSeparator + current.Content;
                }

                if (!string.IsNullOrWhiteSpace(current.ReasoningContent))
                    previous.ReasoningContent = current.ReasoningContent;

                // tool_calls 取并集：否则并入的那一方声明的 tool_call_id 会变成孤儿
                if (current.ToolCalls is { Count: > 0 })
                {
                    previous.ToolCalls ??= new List<ToolCall>();
                    foreach (var incomingCall in current.ToolCalls)
                    {
                        bool alreadyDeclared = previous.ToolCalls
                            .Any(existing => string.Equals(existing.Id, incomingCall.Id, StringComparison.Ordinal));
                        if (!alreadyDeclared)
                            previous.ToolCalls.Add(incomingCall);
                    }
                    previous.HasToolCalls = true;
                }

                // 保留更宽松的语义：任一方参与重放 / 是易变快照，则合并后仍保留该属性
                previous.Replay = previous.Replay || current.Replay;
                previous.IsVolatileSnapshot = previous.IsVolatileSnapshot || current.IsVolatileSnapshot;
                previous.PreserveOnFold = previous.PreserveOnFold || current.PreserveOnFold;
                // 结构标记同样合并：「原文 + 总结」合并后仍须被识别为折叠总结，
                // 「原文 + 注入」合并后仍须被识别为真实用户输入。
                previous.Kind = MergeEntryKind(previous.Kind, current.Kind);

                entries.RemoveAt(i);
                mergedCount++;
            }

            if (removed > 0 || backfilled > 0 || mergedCount > 0)
            {
                Logger.Info(
                    $"[ContextManager] 旧数据规范化：移除 {removed} 条无效条目、" +
                    $"补 {backfilled} 条 reasoning_content、合并 {mergedCount} 组相邻同角色");
            }
        }

        /// <summary>
        /// 为从持久化数据恢复的条目补写结构标记。
        /// </summary>
        /// <param name="entries">已规范化的恢复条目，就地补标。</param>
        /// <remarks>
        /// 老快照的 DTO 不携带 Kind，只能按角色与内容推断一次；补齐之后，
        /// 折叠/注入等读取侧判定只读标记，不再依赖可能随版本变化的内容特征。
        /// </remarks>
        private void ResolveRestoredEntryKinds(List<ContextEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (entry == null || entry.Kind != ContextEntryKind.Unknown)
                    continue;

                entry.Kind = ResolveEntryKind(entry.Role, entry.Content, entry.MultimodalContent, entry.IsVolatileSnapshot);
            }
        }

        /// <summary>
        /// 一次性重置会话状态。
        /// 与 <see cref="Clear"/> 行为一致，但存储侧状态由 <see cref="SessionHistory.Reset"/> 统一归零，
        /// 避免新增字段时遗漏手工清理。
        /// </summary>
        public void Reset()
        {
            _history.Reset();
            _systemPrompt = null;
            _fixedSystemPrompt = null;
            _ideContext = null;
            _solutionContext = null;
            _skillContext = null;
            _alwaysInjectSkillsContext = null;
            _memoryContext = null;
            _cacheSnapshotEntryIndex = null;
            _cachedDynamicBlock = null;
            _conversationResetNoticePending = false;
        }

        /// <summary>
        /// 把一次调用的用量增量累加进会话级计数器。
        /// </summary>
        /// <param name="delta">本次增量；null 时不做任何修改。</param>
        public void ApplyUsageDelta(SessionUsageCounters? delta)
        {
            if (delta == null)
                return;

            var usage = _history.Usage;
            usage.CacheHitTokens += delta.CacheHitTokens;
            usage.CacheMissTokens += delta.CacheMissTokens;
            usage.PromptTokens += delta.PromptTokens;
            usage.CompletionTokens += delta.CompletionTokens;
            usage.CostYuan += delta.CostYuan;
            usage.CostUsd += delta.CostUsd;
            usage.OfficialSearchCount += delta.OfficialSearchCount;
            usage.OfficialFetchCount += delta.OfficialFetchCount;
            usage.OfficialOcrPageCount += delta.OfficialOcrPageCount;
        }

        /// <summary>
        /// 用外部权威快照整体覆盖会话级用量计数器。
        /// 用于界面层把服务端累计值同步进会话，避免逐字段分别写入造成不一致。
        /// </summary>
        /// <param name="snapshot">最新累计值；null 时忽略。</param>
        public void AbsorbUsageSnapshot(SessionUsageCounters? snapshot)
        {
            if (snapshot == null)
                return;

            _history.ReplaceUsage(snapshot.Clone());
        }

        /// <summary>
        /// 丢弃对话历史与压缩摘要，但保留 system prompt、记忆、IDE 等系统级上下文。
        /// 用于用户忽略“切换新对话”提示后继续发送消息的场景。
        /// </summary>
        public void ClearConversationHistory()
        {
            _history.ClearEntries();
            _history.ClearSummaries();
            _cacheSnapshotEntryIndex = null;
            _cachedDynamicBlock = null;
            _nextEntryId = 0;
            _lastCompressedEntryId = 0;
            _lastCompressedTurnIndex = -1;
            _currentTurnIndex = 0;
            _conversationResetNoticePending = false;
        }

        /// <summary>
        /// 获取对话历史的调试摘要。
        /// </summary>
        public string GetDebugSummary()
        {
            var sb = new StringBuilder();
            var stats = GetStats();
            sb.AppendLine($"=== 上下文管理器状态 ===");
            sb.AppendLine($"消息总数: {MessageCount}");
            sb.AppendLine($"轮次数: {TurnCount}");
            sb.AppendLine($"估算 Token: {_estimatedTokens:N0}/{TokenBudget:N0} ({UsagePercent:F1}%)");
            sb.AppendLine($"系统提示词: {(_systemPrompt != null ? $"{_systemPrompt.Length} 字符 ({stats.SystemPromptTokens} tokens)" : "无")}");
            sb.AppendLine($"Skill 上下文: {(_skillContext != null ? $"{_skillContext.Length} 字符" : "无")}");
            sb.AppendLine($"始终注入 Skill: {(_alwaysInjectSkillsContext != null ? $"{_alwaysInjectSkillsContext.Length} 字符" : "无")}");
            sb.AppendLine($"压缩摘要: {stats.CompressedTurns} 组 ({stats.CompressedSummaryTokens} tokens)");
            sb.AppendLine();
            foreach (var entry in _entries)
            {
                string preview = (entry.Content ?? "").Length > 80
                    ? (entry.Content ?? "").Substring(0, 80) + "..."
                    : (entry.Content ?? "");
                string reasoning = !string.IsNullOrEmpty(entry.ReasoningContent) ? " [含思维链]" : "";
                string tools = entry.HasToolCalls ? $" [工具调用:{entry.ToolCalls?.Count}]" : "";
                sb.AppendLine($"[T{entry.TurnIndex}] {entry.Role}: {preview}{reasoning}{tools}");
            }
            return sb.ToString();
        }

        #endregion

        #region Internal Helpers

        /// <summary>
        /// 构建完整稳定 system prompt（冻结的用户/Skill 提示词 + 共享前缀）。
        /// 所有 API 构建路径必须通过此方法获取 messages[0]，避免前缀漂移。
        /// </summary>
        private string BuildStableSystemPrompt()
        {
            string sharedPrefix = AiPrompts.SharedImmutablePrefix;
            string? fixedPrompt = _fixedSystemPrompt
                ?? (string.IsNullOrWhiteSpace(_systemPrompt) && string.IsNullOrWhiteSpace(_skillContext)
                    ? null
                    : BuildFinalSystemPrompt());
            return CombineSystemParts(fixedPrompt, sharedPrefix) ?? string.Empty;
        }

        /// <summary>
        /// 组装最终的系统提示词（用户自定义 + Skill 上下文）。
        /// </summary>
        private string? BuildFinalSystemPrompt()
        {
            if (string.IsNullOrWhiteSpace(_systemPrompt) && string.IsNullOrWhiteSpace(_skillContext) && string.IsNullOrWhiteSpace(_alwaysInjectSkillsContext))
                return null;

            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(_systemPrompt))
                parts.Add(_systemPrompt);
            if (!string.IsNullOrWhiteSpace(_skillContext))
                parts.Add(_skillContext);
            if (!string.IsNullOrWhiteSpace(_alwaysInjectSkillsContext))
                parts.Add(_alwaysInjectSkillsContext);

            return string.Join("\n\n", parts);
        }

        private static string? CombineSystemParts(string? first, string? second)
        {
            if (string.IsNullOrWhiteSpace(first)) return second;
            if (string.IsNullOrWhiteSpace(second)) return first;
            return first + "\n\n" + second;
        }

        #endregion

        #region Inner Types

        /// <summary>
        /// 上下文条目 — 内部存储单元，比 ChatApiMessage 更丰富。
        /// 对 ContextCompressorService 可见以支持压缩操作。
        /// </summary>
        internal class ContextEntry
        {
            /// <summary>单调递增条目 ID，用于判断压缩边界中的新内容</summary>
            public long EntryId { get; set; }
            public string Role { get; set; } = "user";
            public string? Content { get; set; }
            public List<ChatContentPart>? MultimodalContent { get; set; }
            public string? ReasoningContent { get; set; }
            public List<ToolCall>? ToolCalls { get; set; }
            public bool HasToolCalls { get; set; }
            public string? ToolCallId { get; set; }
            public string? Name { get; set; }
            /// <summary>所属轮次（1-based），-1 表示不属于任何轮次</summary>
            public int TurnIndex { get; set; } = -1;
            /// <summary>是否为固化到历史中的 volatile 上下文快照</summary>
            public bool IsVolatileSnapshot { get; set; }
            /// <summary>
            /// 是否参与后续请求的历史重放。
            /// 仅「对账补写」的条目会置 false：它们只用于持久化与子任务上下文可见性，
            /// 不进入 <see cref="BuildApiMessagesSnapshot"/> 的重放序列 ——
            /// 因为这类内容（子任务尾提示、Agent 行为指令、volatile 块）由请求构建器按需重新生成，
            /// 重放会与重新生成的那份重复，反而破坏前缀。
            /// </summary>
            public bool Replay { get; set; } = true;

            /// <summary>
            /// 同一用户轮次后续再次折叠时是否保留该 assistant 输出。
            /// 例如 Ask 判断调整计划后，Plan 的最终计划必须保留到 Edit 执行阶段。
            /// </summary>
            public bool PreserveOnFold { get; set; }

            /// <summary>
            /// 是否为 Agent 内部阶段提示词（如 Plan 的发现/对齐/设计提示词）。
            /// 这类条目以 user 角色写入，目的是参与「最近 N 轮」的 user 边界切分，
            /// 使后续阶段能取到前面阶段的要求；但它们并非真实用户输入，
            /// 因此需要独立标记，供 UI 历史、标题生成与压缩统计按需排除。
            /// </summary>
            public bool IsInternalStagePrompt { get; set; }

            /// <summary>
            /// 条目的结构角色标记，在写入时一次性确定。
            /// 折叠/注入/易变快照等判定只读本字段，不再解释内容 ——
            /// 内容哨兵字符串与本地化 UI 文案都可能随版本变化，判定会静默失效。
            /// </summary>
            public ContextEntryKind Kind { get; set; }
        }

        /// <summary>
        /// 上下文条目的结构角色标记。
        /// </summary>
        internal enum ContextEntryKind
        {
            /// <summary>未归类：空壳条目或尚未补标的历史数据</summary>
            Unknown = 0,
            /// <summary>Agent 轮内注入的 user 提示（步骤清单、步骤提示、总结指令等）</summary>
            TurnInjection = 1,
            /// <summary>真实用户输入（落库时带「本轮用户需求」前缀）</summary>
            UserInput = 2,
            /// <summary>折叠轮次生成并插入历史的 AI 总结条目</summary>
            FoldedTurnSummary = 3,
            /// <summary>固化到历史中的易变上下文快照（解决方案 / IDE / Git 易变块）</summary>
            VolatileSnapshot = 4,
            /// <summary>普通 system 提示（身份边界提示、路由边界等）</summary>
            SystemPrompt = 5,
            /// <summary>assistant 输出</summary>
            Assistant = 6,
            /// <summary>工具调用结果</summary>
            ToolResult = 7,
        }

        #endregion
    }
}
