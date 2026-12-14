using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Models
{
    // ========================================================================
    // 多 Agent 类型定义
    // 参考: VS Code Copilot Chat Multi-Agent Architecture
    // ========================================================================

    /// <summary>
    /// Agent 类型枚举。
    /// 每个 Agent 有明确的职责边界，通过 handoff 机制流转。
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum AgentType
    {
        /// <summary>纯问答，不修改项目代码</summary>
        Ask,

        /// <summary>只读代码库探索，专注于搜索和分析</summary>
        Explore,

        /// <summary>研究和规划，禁止修改代码</summary>
        Plan,

        /// <summary>代码修改执行</summary>
        Edit,

        /// <summary>构建修复，专注于编译错误诊断与修复</summary>
        Build,
    }

    /// <summary>
    /// Agent 元数据定义。
    /// </summary>
    public class AgentDefinition
    {
        /// <summary>Agent 类型</summary>
        public AgentType Type { get; set; }

        /// <summary>Agent 名称（1-64 字符）</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>允许使用的工具列表</summary>
        public List<string> AllowedTools { get; set; } = new();

        /// <summary>Agent 系统提示词</summary>
        public string SystemPrompt { get; set; } = string.Empty;
    }

    /// <summary>
    /// Agent 之间的 Handoff 定义。
    /// 当一个 Agent 完成其工作后，可以将控制权移交给另一个 Agent。
    /// 例如：Plan Agent → Edit Agent。
    /// </summary>
    public class AgentHandoff
    {
        /// <summary>Handoff 显示标签</summary>
        public string Label { get; set; } = string.Empty;

        /// <summary>目标 Agent 类型</summary>
        public AgentType TargetAgent { get; set; }

        /// <summary>Handoff 时注入的 prompt</summary>
        public string Prompt { get; set; } = string.Empty;

        /// <summary>是否自动发送（不等待用户确认）</summary>
        public bool AutoSend { get; set; } = false;

        /// <summary>是否显示"继续"按钮</summary>
        public bool ShowContinueOn { get; set; } = true;

        /// <summary>
        /// 移交 Edit Agent 时携带的规划步骤（≤4 步），仅 TargetAgent == AgentType.Edit 时生效。
        /// 用于 Edit 执行时按「执行步骤 x/y: 标题」显示进度；不生成 JSON 计划与 plan.md。
        /// </summary>
        public List<AgentStep>? EditSteps { get; set; }

        /// <summary>
        /// 移交方已核实的 Git 状态快照（可选）。携带时目标 Agent 直接信任使用，
        /// 仅在有 fetch 等刷新远端引用的需求时才重新核实。
        /// </summary>
        public AgentGitStateSnapshot? GitState { get; set; }

        /// <summary>
        /// 移交前已完成的代码库探索结论（可选）。
        /// 仅对 Plan 目标有意义：PlanAgent 探索阶段据此跳过重复探索，只补齐未覆盖的空白点。
        /// 为空表示移交方未做探索。
        /// </summary>
        public string? ExploredFindings { get; set; }

        /// <summary>
        /// 是否为只读终态总结移交。目标 Agent 只能生成最终回复，不能调用工具或再次移交。
        /// </summary>
        public bool IsSummaryOnly { get; set; }

        /// <summary>
        /// 发起当前 Handoff 的源 Agent。ChainBack=true 时用于完成后返回。
        /// </summary>
        public AgentType? SourceAgent { get; set; }

        /// <summary>
        /// 目标 Agent 完成后是否自动链回源 Agent，继续处理原用户请求中尚未完成的部分。
        /// </summary>
        public bool ChainBack { get; set; }

        /// <summary>
        /// 当前 Handoff 是否由 ChainBack 自动生成。仅用于运行时区分，不参与持久化。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsChainBackContinuation { get; set; }

        /// <summary>
        /// 源 Agent 在当前 Handoff 前实际缓存的消息前缀。
        /// 仅在同一进程内的 Handoff 链/按钮执行时使用，不随 HandoffJson 持久化。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public List<ChatApiMessage>? ForwardedMessages { get; set; }
    }

    /// <summary>
    /// 移交方已核实的 Git 状态快照。
    /// 目标 Agent 可直接信任该状态，避免为同一仓库状态重复执行 status/branch/log/rev-parse。
    /// </summary>
    public class AgentGitStateSnapshot
    {
        /// <summary>当前分支（detached HEAD 等无分支场景可为 null）</summary>
        public string? Branch { get; set; }

        /// <summary>HEAD 提交 SHA（建议使用短 SHA）</summary>
        public string? HeadSha { get; set; }

        /// <summary>工作区 / 暂存区是否干净</summary>
        public bool IsClean { get; set; } = true;

        /// <summary>相关 ref（如 master、origin/master、fix/xxx）→ SHA 快照</summary>
        public Dictionary<string, string>? Refs { get; set; }

        /// <summary>快照时间（UTC）</summary>
        public DateTime? CapturedAtUtc { get; set; }
    }

    /// <summary>
    /// Agent 路由结果。
        /// 由界面层根据用户意图和当前上下文决定路由到哪个 Agent。
    /// </summary>
    public class AgentRoutingResult
    {
        /// <summary>路由目标 Agent 类型</summary>
        public AgentType TargetAgent { get; set; } = AgentType.Ask;

        /// <summary>匹配置信度</summary>
        public string Confidence { get; set; } = "medium"; // high / medium / low

        /// <summary>是否需要先经过 Plan Agent 规划</summary>
        public bool NeedsPlanning { get; set; }

        /// <summary>任务规模分类（Small / Medium / Large），用于决定路由策略</summary>
        public TaskSize TaskSize { get; set; } = TaskSize.Small;

        /// <summary>路由是否是用户显式指定的</summary>
        public bool IsExplicit { get; set; }
    }

    /// <summary>
    /// Agent 执行上下文：包含当前会话状态和工作目录信息。
    /// </summary>
    public class AgentContext
    {
        /// <summary>解决方案路径</summary>
        public string? SolutionPath { get; set; }

        /// <summary>文件上下文（用户上传的附件内容）</summary>
        public string? FileContext { get; set; }

        /// <summary>当前计划（Plan Agent 产出，Edit Agent 消费）</summary>
        public AgentTaskPlan? ActivePlan { get; set; }

        /// <summary>会话上下文管理器引用（用于 Agent 内部构建带历史的 API 消息，优化缓存命中率）</summary>
        [JsonIgnore]
        public Services.ConversationContextManager? ContextManager { get; set; }

        /// <summary>
        /// 父会话稳定缓存前缀的只读快照（由 <c>ConversationContextManager.BuildContextPrefix()</c> 生成）。
        /// 存储的消息依次为：稳定 system（固定提示词 + 共享前缀）、可选用户记忆块、可选动态上下文块，
        /// 不含任何对话历史。供不允许共享 <see cref="ContextManager"/> 实例的子代理（如 Explore）
        /// 复用父会话的前缀，使其请求自 messages[0] 起与主会话逐字节一致，从而命中 DeepSeek 前缀缓存。
        /// 该快照生成后不再修改，子代理只读消费，绝不回写父上下文管理器。
        /// </summary>
        [JsonIgnore]
        public List<ChatApiMessage>? SharedPrefixMessages { get; set; }

        /// <summary>
        /// 当前用户消息附带的视觉内容块（仅 deepseek-v4-flash-vision-exp 使用）。
        /// BaseAgent 会把它们和当前用户文本合成为 content 数组。
        /// </summary>
        [JsonIgnore]
        public List<ChatContentPart>? VisionContent { get; set; }

        /// <summary>
        /// 是否在本次 Agent 工作流的第一条主对话请求中启用 DeepSeek 官方会话标题。
        /// 只在会话标题尚未生成时由界面层设置，且仅官方 DeepSeek 端点会实际发送。
        /// </summary>
        [JsonIgnore]
        public bool RequestConversationTitle { get; set; }

        /// <summary>DeepSeek 官方接口返回流式 title 时触发。</summary>
        [JsonIgnore]
        public Action<string>? OnConversationTitleReceived { get; set; }

        /// <summary>
        /// 首条主对话请求已结束但未返回 title 时触发，由界面层执行本地兜底。
        /// </summary>
        [JsonIgnore]
        public Action? OnConversationTitleRequestCompleted { get; set; }

        /// <summary>文件读取回调</summary>
        [JsonIgnore]
        public Func<string, Task<string?>>? ReadFileAsync { get; set; }

        /// <summary>CancellationToken</summary>
        [JsonIgnore]
        public CancellationToken CancellationToken { get; set; } = CancellationToken.None;

        /// <summary>是否处于 Planning 模式（多步骤计划执行中）。为 true 时跳过每步编译，最后统一构建。</summary>
        public bool IsPlanningMode { get; set; }

        /// <summary>首次路由时预分类的任务规模。EditAgent 应使用此值而非对 handoff 消息重复分类。</summary>
        [JsonIgnore]
        public TaskSize PreClassifiedTaskSize { get; set; } = TaskSize.Small;

        /// <summary>是否由用户 @agent 显式路由。为 true 时从指定 Agent 开始，但后续正常流程仍可继续。</summary>
        public bool IsExplicitRoute { get; set; }

        /// <summary>用户显式选择的目标 Agent。下游 Handoff Agent 不继承该节点的显式路由优先级。</summary>
        [JsonIgnore]
        public AgentType? ExplicitRouteTarget { get; set; }

        /// <summary>子 Agent 调用深度。根 Agent 为 0，runSubagent 子 Agent 每次递增。</summary>
        public int ExecutionDepth { get; set; }

        /// <summary>Planning 模式下累积的上下文（前面步骤的结果和文件变更信息，供后续步骤继承）。</summary>
        public string? AccumulatedContext { get; set; }

        /// <summary>Plan Agent 生成的 plan.md 文件绝对路径（供 Edit Agent 执行完毕后清理）。</summary>
        [JsonIgnore]
        public string? PlanFilePath { get; set; }

        // ═══════════════════════════════════════════════════════════════
        // ═══════════════════════════════════════════════════════════════

        /// <summary>
        /// 全局文件读取缓存（文件路径 → 文件内容）。
        /// 跨 Agent 共享：PlanAgent 读取的文件 EditAgent 可直接复用，避免重复 read_file。
        /// 注意：已被修改的文件应从缓存中移除。
        /// </summary>
        [JsonIgnore]
        public Dictionary<string, string> FileReadCache { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        ///  Handoff 时源 Agent 的最终工具循环消息列表（v1.1.10 缓存优化）。
        /// 设置后，目标 Agent 的 BuildContextAwareMessages 将复用此列表作为前缀，
        /// 而非从 ContextManager 重建，确保 Handoff 前后消息结构一致，
        /// DeepSeek Prefix Cache 可直接命中。
        /// Handoff 完成后由目标 Agent 首次 BuildContextAwareMessages 消费并清空。
        /// </summary>
        [JsonIgnore]
        public List<ChatApiMessage>? ForwardedMessages
        {
            get => Handoff.ForwardedMessages;
            set => Handoff.ForwardedMessages = value;
        }

        /// <summary>
        /// 是否允许 BuildContextAwareMessages 走 Handoff 复用分支（复用 ForwardedMessages 前缀）。
        /// 仅真正的跨 Agent 移交应置 true；同一 Agent 内部（如 Edit 计划推进到下一步骤）
        /// 必须为 false，否则会误走移交分支插入身份边界提示与移交上下文块。
        /// 一次性语义：消费后由 BaseAgent 复位为 false。
        /// </summary>
        [JsonIgnore]
        public bool AllowForwardedMessageReuse
        {
            get => Handoff.AllowForwardedMessageReuse;
            set => Handoff.AllowForwardedMessageReuse = value;
        }

        /// <summary>
        /// 已消费的 Handoff 转发消息诊断副本。
        /// 转发列表不进入 ContextManager，但上下文面板需要显示它，
        /// 否则 Handoff 请求的实际规模会被显著低估。
        /// </summary>
        [JsonIgnore]
        public List<ChatApiMessage>? ConsumedForwardedMessages
        {
            get => Handoff.ConsumedForwardedMessages;
            set => Handoff.ConsumedForwardedMessages = value;
        }

        /// <summary>
        /// 当前 Handoff 是否只允许目标 Agent 生成终态总结。
        /// 用于阻止 Build→Ask 总结阶段再次反向 Handoff，形成跨 Agent 循环。
        /// </summary>
        [JsonIgnore]
        public bool IsSummaryOnlyHandoff
        {
            get => Handoff.IsSummaryOnlyHandoff;
            set => Handoff.IsSummaryOnlyHandoff = value;
        }

        /// <summary>
        /// 当前调用是否由 request_handoff 的 chainBack 生成，用于让 AskAgent
        /// 跳过“已完成计划总结”分支，改按原始问题进行普通回答。
        /// </summary>
        [JsonIgnore]
        public bool IsChainBackContinuation
        {
            get => Handoff.IsChainBackContinuation;
            set => Handoff.IsChainBackContinuation = value;
        }

        /// <summary>
        /// 移交方在 request_handoff 中填写的「移交前已完成的代码库探索结论」。
        /// PlanAgent 的探索阶段据此判断是否还需继续探索：非空时直接复用这些结论，
        /// 只针对其未覆盖的空白点调用 runSubagent，避免移交前后重复探索同一区域。
        /// 为空表示移交方未做探索，Plan 需自行从零开始。
        /// <para>
        /// 生效边界：用户直接 @plan 路径下 _entries 中没有 Plan 阶段历史，仍需由 View 层
        /// 从会话历史提取并写入本字段；移交路径则由 request_handoff 自带。
        /// 历史窗口可用后本字段仍保留：它承载的是「移交前的探索结论摘要」，
        /// 与逐条历史不等价，且能避免模型在历史中反复翻阅已确认的内容。
        /// </para>
        /// </summary>
        [JsonIgnore]
        public string? ExploredFindings { get; set; }

        /// <summary>
        /// 本次 Plan 调用是否只是对既有计划做增量修订。
        /// 为 true 时 PlanAgent 跳过发现/对齐/设计三阶段，直接进入单次受限修订；
        /// 为 false 时行为与四阶段全量重跑完全一致。
        /// 由 View 层在确认「调整意图命中 且 原计划可得」后置位。
        /// </summary>
        [JsonIgnore]
        public bool IsPlanAdjustment { get; set; }

        /// <summary>
        /// 待调整的原计划（结构化步骤表，含 StepId 与执行状态）。
        /// 优先来自会话历史中的 PlanJson；缺少时由 plan.md 的步骤行尽力重建。
        /// 与 <see cref="ActivePlan"/> 分开保存，避免污染 Edit 路径恢复的计划对象。
        /// </summary>
        [JsonIgnore]
        public AgentTaskPlan? ExistingPlan { get; set; }

        /// <summary>
        /// 待调整的原 plan.md 正文，作为章节级局部替换的对照基线。
        /// 为空表示磁盘上没有计划文档，此时只能更新任务列表。
        /// </summary>
        [JsonIgnore]
        public string? ExistingPlanMarkdown { get; set; }

        /// <summary>
        /// 用户直接 @plan 时从会话历史取到的「上一轮 assistant 最终结论」。
        /// PlanAgent 的探索阶段据此承接已有结论：不重新询问用户已确认过的内容，
        /// 也不为这些结论再做一次探索；为空表示没有可承接的上一轮结论。
        /// <para>
        /// 与 <see cref="ExploredFindings"/> 语义不同，不可混用：本字段是对话结论，
        /// 后者是代码库探索事实；且后者在 request_handoff 移交时会被无条件重置，
        /// 本字段只服务用户直接 @plan 路径，不参与任何移交重置。
        /// </para>
        /// <para>
        /// 定位：PlanAgent 只把它作为隔离上下文的 system 种子写入一次；
        /// 四个阶段共享该私有上下文，因此都能看到这份结论，主会话历史不会随之进入 Plan。
        /// </para>
        /// </summary>
        [JsonIgnore]
        public string? PreviousTurnSummary { get; set; }

        /// <summary>
        /// 待执行计划对应的 Plan Agent 最终输出。
        /// 仅在计划尚未执行时的后续 Ask 回合注入，供 Ask 判断用户要修改计划、执行计划还是正常提问。
        /// </summary>
        [JsonIgnore]
        public string? PendingPlanOutput { get; set; }

        /// <summary>
        /// Ask 是否已通过 abandon_plan 工具判定用户放弃当前待执行计划。
        /// </summary>
        [JsonIgnore]
        public bool PlanAbandoned { get; set; }

        /// <summary>
        /// 历史窗口起点下限（_entries 条目索引）。
        /// 取值 &gt;= 0 时，<see cref="BaseAgent.BuildContextAwareMessages"/> 构建请求会改用
        /// Plan 专用窗口（起点不早于该索引，且落在 user 边界上）；取值 -1（默认）表示不启用，
        /// 走原有 <c>BuildApiMessagesRecentTurns</c> 行为。
        /// <para>
        /// 该能力保留给仍需要按会话历史局部窗口构建请求的调用方；
        /// PlanAgent 现已改用完全隔离的私有上下文，不再依赖此字段。
        /// </para>
        /// </summary>
        [JsonIgnore]
        public int HistoryWindowStartIndex { get; set; } = -1;

        /// <summary>
        /// UI 层已写入 ContextManager 的当前轮原始 user 内容。
        /// Agent 构建请求时用它确认当前 user 已在标准多轮历史中，避免重复包装。
        /// </summary>
        [JsonIgnore]
        public string? CurrentUserContent { get; set; }

        /// <summary>
        /// 当前请求中工具历史的安全插入点：位于当前 user 之后、Agent 提示词之前。
        /// BuildContextAwareMessages 写入，工具循环消费；保证 assistant/tool
        /// 与触发它的当前 user 保持标准多轮顺序。
        /// </summary>
        [JsonIgnore]
        public int? ToolHistoryInsertIndex { get; set; }

        /// <summary>
        /// 当前会话的生成中追加消息协调器。
        /// 引导模式在工具循环轮次边界消费；排队模式由 UI 在工作流完全结束后发。
        /// </summary>
        [JsonIgnore]
        public PendingAppendMessageStore? PendingAppendMessages { get; set; }

        /// <summary>
        /// 引导消息被 Agent 循环消费时调用。视图层据此结束当前助手气泡、
        /// 添加引导问题气泡，并把后续流式输出切换到新的助手气泡。
        /// </summary>
        [JsonIgnore]
        public Func<PendingAppendMessage, Task>? OnGuidanceTurnRequested { get; set; }

        /// <summary>
        /// 实时推理流回调。Agent 内部每收到一个 thinking chunk 时调用，
        /// 供 UI 层实时流式更新思考面板。
        /// </summary>
        [JsonIgnore]
        public Action<string>? OnThinkingChunk { get; set; }

        /// <summary>
        /// 实时内容流回调。Agent 内部每收到一个 content chunk 时调用，
        /// 供 UI 层实时流式更新消息正文。
        /// </summary>
        [JsonIgnore]
        public Action<string>? OnContentChunk { get; set; }

        /// <summary>
        /// 会话级指标采集器（P0 可观测性）。
        /// View 层在创建 AgentContext 时注入，BaseAgent 工具循环通过 Context?.Metrics 写入
        /// 逐轮 TTFT/耗时/token/工具调用数据；完成后由 View 导出 JSON。
        /// </summary>
        [JsonIgnore]
        public Services.Telemetry.AgentMetricsCollector? Metrics { get; set; }

        /// <summary>
        /// Handoff 专用状态容器（唯一真实存储）。
        /// 原散落在本类的转发消息、复用开关、诊断副本、总结模式与链式回传标记统一收敛到此，
        /// 本类上的同名属性仅做转发，避免同一事实存两份。
        /// </summary>
        [JsonIgnore]
        public HandoffContext Handoff { get; } = new();
    }

    /// <summary>
    /// Handoff 专用上下文。生命周期与所属 <see cref="AgentContext"/> 一致。
    /// </summary>
    public class HandoffContext
    {
        /// <summary>
        /// 源 Agent 的最终工具循环消息列表，用于目标 Agent 复用前缀以命中 Prefix Cache。
        /// 目标 Agent 首次构建请求时消费并清空。
        /// </summary>
        public List<ChatApiMessage>? ForwardedMessages { get; set; }

        /// <summary>
        /// 是否允许构建请求时复用 <see cref="ForwardedMessages"/> 作为前缀。
        /// 一次性语义：消费后复位为 false。
        /// </summary>
        public bool AllowForwardedMessageReuse { get; set; }

        /// <summary>
        /// 已消费的转发消息诊断副本。转发列表不进入上下文管理器，
        /// 但上下文面板需要显示它，否则 Handoff 请求的实际规模会被显著低估。
        /// </summary>
        public List<ChatApiMessage>? ConsumedForwardedMessages { get; set; }

        /// <summary>是否只允许目标 Agent 生成终态总结，用于阻止跨 Agent 反向循环。</summary>
        public bool IsSummaryOnlyHandoff { get; set; }

        /// <summary>是否由 chainBack 生成，用于让 AskAgent 走普通回答分支。</summary>
        public bool IsChainBackContinuation { get; set; }
    }

    /// <summary>
    /// Agent 执行结果。
    /// </summary>
    public class AgentResult
    {
        /// <summary>是否成功</summary>
        public bool Success { get; set; } = true;

        /// <summary>错误信息（失败时）</summary>
        public string? ErrorMessage { get; set; }

        /// <summary>生成的消息内容（Markdown 格式）</summary>
        public string? Content { get; set; }

        /// <summary>
        /// 跨工具轮次/Handoff 聚合后的推理内容，仅用于渲染思考面板。
        /// 它不是某一次 API 响应的原始 reasoning_content，禁止写入 API 历史。
        /// </summary>
        public string? ReasoningContent { get; set; }

        /// <summary>文件变更列表（Edit Agent 产出）</summary>
        public List<FileChangeSummary> FileChanges { get; set; } = new();

        /// <summary>任务计划（Plan Agent 产出）</summary>
        public AgentTaskPlan? Plan { get; set; }

        /// <summary>是否需要 Handoff 到另一个 Agent</summary>
        public AgentHandoff? Handoff { get; set; }

        /// <summary>日志条目</summary>
        public List<AgentLogEntry> Logs { get; set; } = new();
    }

    // ========================================================================
    // Handoff 请求 — 专用 JSON 格式的 Agent 间移交协议
    // ========================================================================

    /// <summary>
    /// Agent 间移交请求的专用 JSON 格式。
    /// 当 Agent 需要将任务移交给另一个 Agent 时，通过此结构声明移交意图。
    /// 
    /// 使用场景：
    /// - AskAgent/EditAgent/BuildAgent 需要代码库探索 → 移交给 ExploreAgent
    /// - PlanAgent 完成规划 → 移交给 EditAgent
    /// - EditAgent 完成修改遇到编译错误 → 移交给 BuildAgent
    /// 
    /// 移交流程：
    /// 1. 源 Agent 输出 HandoffRequest JSON
    /// 2. BaseAgent 接收并转换为 AgentHandoff
    /// 3. 目标 Agent 接收完整上下文（含计划、文件缓存等）
    /// 4. 目标 Agent 执行完毕后，可选择链回源 Agent 或 AskAgent（生成总结）
    /// </summary>
    public class HandoffRequest
    {
        /// <summary>源 Agent 类型</summary>
        public AgentType SourceAgent { get; set; }

        /// <summary>目标 Agent 类型</summary>
        public AgentType TargetAgent { get; set; }

        /// <summary>移交原因（简短说明为什么要移交）</summary>
        public string Reason { get; set; } = string.Empty;

        /// <summary>委派给目标 Agent 的任务描述</summary>
        public string TaskDescription { get; set; } = string.Empty;

        /// <summary>
        /// 移交前已完成的代码库探索结论（可选，由 request_handoff 的 exploredFindings 传入）。
        /// 仅当目标为 Plan 时有意义：PlanAgent 用它跳过重复探索，直接进入规划。
        /// </summary>
        public string? ExploredFindings { get; set; }

        /// <summary>是否自动执行（不等待用户确认）</summary>
        public bool AutoSend { get; set; }

        /// <summary>
        /// 目标 Agent 完成后是否自动链回源 Agent，继续处理原用户请求中尚未完成的部分。
        /// </summary>
        public bool ChainBack { get; set; }

        /// <summary>
        /// 移交 Edit Agent 时携带的规划步骤（≤4 步），仅 TargetAgent == AgentType.Edit 时生效。
        /// 用于 Edit 执行时按「执行步骤 x/y: 标题」显示进度；不生成 JSON 计划与 plan.md。
        /// </summary>
        public List<AgentStep>? EditSteps { get; set; }

        /// <summary>移交方已核实的 Git 状态快照（可选，透传到 AgentHandoff.GitState）。</summary>
        public AgentGitStateSnapshot? GitState { get; set; }
    }
}
