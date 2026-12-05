# 上下文编排 / 请求发送 / Agent Loop 重写记录

> 计划来源：`context-protocol-orchestration-rewrite`（7 步主计划 + 6 步收尾计划）
> 依据协议：https://api-docs.deepseek.com/zh-cn/guides/multi_round_chat 与 `.../thinking_mode`
> 本文档记录**实际落地状态**，与计划存在差异的部分明确标注，不按计划理想态描述。

## 1. 状态总览

| 层 | 计划项 | 实际状态 |
|---|---|---|
| 协议层 | 6 条清洗规则抽规则集 | **已完成并精简为 3 条**：管道保留 `ReasoningContentBackfill` / `ToolCallPairStrip` / `OrphanToolRemoval`；原「tool 缺 id」「空 assistant」「连续同角色」三条已上移到产出侧（写入不变量 + 写时合并 + 恢复入口规范化） |
| 协议层 | 伪前缀改结构化事件 | **部分完成**：`[CACHE]` 已端到端移除并改遥测；`[THINKING]`/`[TOOL_CALL]` 仅完成**消费侧**事件化（`ChatStreamToSinkAsync`），产侧仍产出字符串前缀 |
| 协议层 | `ChatStreamAsync` 拆四段 | **部分完成**：消息规范化已规则集化；请求构造 / SSE 解析仍内联 |
| 协议层 | 删除 `DeepSeekApiService` | **已完成**（54 个文件改名为 `DeepSeekProvider`，门面文件已删除） |
| 协议层 | 请求参数收敛 | **未执行**（现有 `ReasoningCapabilityConfig` 已覆盖主要分支） |
| 装配层 | 五套构建路径收敛为 `BuildRequest` | **已完成**（`RequestScope` + `BuildRequest(scope)` 唯一入口，4 个公开方法转薄包装；未引入 `RequestExtras`） |
| 装配层 | 对账算法重写 | **已完成**（抽出 `HistoryReconciler.TryMatch`，规则与顺序游标保持等价） |
| 编排层 | `ToolLoopState` + 12 终止策略 | **已完成**（类型、策略、评估器均有单测） |
| 编排层 | 主循环接管状态对象 | **部分完成**：`loopState` 已承载轮次记录（`RecordRound`）；`ToolLoopTerminationEvaluator` 以**兜底**身份接入（`BaseAgent.ToolLoop.cs:1264-1283`），主终止路径仍由原有散落分支负责 |
| 编排层 | 主循环瘦身 ≤200 行 | **未执行** |
| 编排层 | `ToolDispatch` 四段拆分 | **部分完成**：`ToolResultShaper` 已接入裁剪入口、`AgentDiagnosticsSink` 已接入轮次上报；权限门控与分流未拆 |
| 编排层 | `AgentContext` 字段收敛 | **已完成**（Handoff 五项转发至 `HandoffContext`） |

## 2. 已完成项的真实映射

| 旧实现 | 新实现 | 位置 |
|---|---|---|
| `ChatStreamAsync` 内 `:537-799` 的内联清洗（规则 1-6，260 余行） | `MessageNormalizer.Default.Normalize(messages, mode, context)`；管道现只注册规则 3/5/6 三条 | `Services\Providers\Normalization\MessageNormalizer.cs` |
| 规则 1「tool 必须有 tool_call_id」（原 `:555`） | `ToolCallIdRequiredRule`（**已移出 Default 管道**；改由 `ConversationContextManager.TryCreateEntry:508` 写入侧拦截，规则类保留供恢复入口与单测使用） | `Normalization\Rules\ToolCallIdRequiredRule.cs` |
| 规则 2「空 assistant 移除」（原 `:564`） | `EmptyAssistantRemovalRule`（**已移出 Default 管道**；由 `TryCreateEntry:508` 拒绝空壳 assistant） | `Normalization\Rules\EmptyAssistantRemovalRule.cs` |
| 规则 3「补 reasoning_content」（原 `:580`） | `ReasoningContentBackfillRule`（**仍在管道内**） | `Normalization\Rules\ReasoningContentBackfillRule.cs` |
| 规则 4「合并连续同角色」（原 `:591`） | `ConsecutiveSameRoleMergeRule`（**已移出 Default 管道**；由 `AddUserMessage:730` 写时合并与 `NormalizeRestoredEntries:2578` 负责） | `Normalization\Rules\ConsecutiveSameRoleMergeRule.cs` |
| 规则 5「剥离未配对 tool_calls」（原 `:657`） | `ToolCallPairStripRule`（**仍在管道内**） | `Normalization\Rules\ToolCallPairStripRule.cs` |
| 规则 6「移除孤立 tool」（原 `:755`） | `OrphanToolRemovalRule`（**仍在管道内**） | `Normalization\Rules\OrphanToolRemovalRule.cs` |
| 无（原由 tools 是否为空隐含） | `ChatRequestMode.ToolEnabled / ToolDisabled` | `Normalization\ChatRequestMode.cs`（文件位于 `Request\` 目录，命名空间归入 `Normalization`） |
| `[CACHE]` 伪前缀（产出 + 消费侧过滤） | `CacheHitTelemetrySink.Instance.OnCacheStats(...)`；产出侧已删除，消费侧保留防御性过滤 | `Services\Telemetry\CacheHitTelemetrySink.cs` |
| `[THINKING]` / `[TOOL_CALL]` 字符串流（无事件模型） | `ChatStreamAsync` 新增 `StreamSink` 字段，三处产出点在 yield 字符串的同时投递 `ReasoningDeltaEvent` / `ToolCallDeltaEvent`；字符串通道保留（sink 为 null 时行为完全不变） | `Services\Providers\OpenAiCompatibleProvider.cs`、`Providers\Streaming\ChatStreamEvent.cs`、`IChatStreamSink.cs` |
| 预置空壳 `ToolLoopState` / `ToolLoopDecision` / `ToolExecutionSummary`（`BaseAgent.ToolLoop.cs:1371-1401`） | 真实类型 + `ToolLoopTerminationReason` / `PendingToolCall` / `ToolLoopRoundResult` | `Services\Agents\ToolLoop\ToolLoopState.cs` |
| 散落在 `CallAiWithToolLoopAsync` 的 9 类终止分支 | 12 个 `IToolLoopTerminationPolicy` 实现（拆分后逐条保留） | `Services\Agents\ToolLoop\Policies\ToolLoopPolicies.cs` |
| 无 | `ToolLoopTerminationEvaluator`（固定顺序、首个命中即返回、取消优先） | `Services\Agents\ToolLoop\IToolLoopTerminationPolicy.cs` |
| `AgentContext` 上 5 个 Handoff 字段（各自独立存储） | `HandoffContext` 唯一持有；原属性改为转发 | `Models\AgentTypes.cs` |
| `AgentContext.ConversationHistory`（生产零读取） | 已删除字段；`ConversationContextManager.GetConversationHistory()` 保留（它是活代码） | `Models\AgentTypes.cs` |
| 无 | `HistoryReconcilerTests` 锁定对账两类事故（26/27 整段重复、[48][49] 相邻重复）与幂等性 | `Tests\Unit\Services\Context\HistoryReconcilerTests.cs` |
| `CompactToolResultForAgent` 直连 `ToolResultCompactor` | 改走 `ToolResultShaper.Shape(...)`（统一入口，委托同一裁剪器） | `Services\Agents\BaseAgent.Interaction.cs` → `ToolDispatch\ToolResultShaper.cs` |
| 无 | `AgentDiagnosticsSink.OnToolLoopRound(...)` 已接入主循环轮结束点 | `Services\Agents\Diagnostics\AgentDiagnosticsSink.cs` |
| `BuildApiMessages()` / `BuildApiMessagesRecentTurns(int)` / `BuildContextPrefix()` / `BuildApiMessagesWithSubTaskPrompt(user, sys)` 四条独立入口 | `BuildRequest(RequestScope)` 唯一入口；`RequestScope.Full / RecentTurns / PrefixOnly / SubTask` | `Services\Context\RequestScope.cs` + `Services\ConversationContextManager.cs` |
| `BuildApiMessagesRecentTurns` 内联的起始索引计算 | `ResolveRecentTurnsStartIndex(int)` | `Services\ConversationContextManager.cs` |
| `BuildApiMessagesWithSubTaskPrompt` 内联的尾部注入 | `AppendSubTaskTail(messages, user, sys)` | `Services\ConversationContextManager.cs` |
| `FindMatchingEntryIndex` 内联 33 行匹配扫描 | `HistoryReconciler.TryMatch(msg, fromIndex, entryLimit, entries)` | `Services\Context\HistoryReconciler.cs` |
| `DeepSeekApiService`（11 行纯转发，继承 `DeepSeekProvider`） | 已删除；54 个引用文件改用 `DeepSeekProvider` | — |

## 3. 现存偏离与原因

| 项 | 当前实际 | 原因 |
|---|---|---|
| `RequestExtras` 未引入 | `BuildRequest` 只有 `scope` 一个参数 | 当前不存在「同时改历史区间与尾部」的需求，空壳参数是噪音。若后续出现该需求再扩展为 `BuildRequest(scope, extras)`。 |
| 评估器为兜底而非主路径 | 评估器在原有散落分支之后评估，仅当旧逻辑都不触发时生效；阈值全部来自 `ToolLoopState`，因此不会提前终止 | 直接替换 9 处散落分支需逐条核对专用机制（白名单恢复、验证轮分类）的耦合；`ReasoningLoopRetry` 因语义是「注入提示后继续」仍由原分支负责 |
| `ResultRepeat` 需阈值对齐才可用 | 阈值取自 `MaxResultRepeatRounds`（与 `maxRepeatedSameCall` 同源，默认 5） | 旧实现用固定常量 2（连续 3 条），会抢在白名单恢复（阈值 5）之前终止，曾导致 `RepeatedWhitelistRejection_TerminatesToolLoop` 失败 |

以下为**尚未执行**的计划项（与偏离不同，属完全未动）：

| 项 | 原因 |
|---|---|
| 主循环进一步瘦身 | 已迁入 4 个状态标记（探索提示已发 / 无工具提醒 / 未解决测试失败 / 被拒工具名）并接入终止评估兜底；`rejectedToolRounds` / `consecutiveErrorRounds` / `askQuestionsCallCount` / `askDirectExplorationCallCount` 仍留在原地 | 它们与白名单计数、轮次分类判定交织，各自 3-6 处调用点分散在流式解析与工具分发两段，无验证窗口时迁移收益低于风险 |
| `ToolDispatch` 权限门控 / 分流拆分 | `ExecuteToolAsync` 531 行中权限判定与 MCP 分流交织，等价抽离需逐段核对拒绝文案与分流条件。 |
| 请求参数收敛（`top_p` 模型分支） | 现有 `ReasoningCapabilityConfig` 已覆盖主要分支，收益低于改动风险。 |

## 4. 分层回滚开关（已接入）

`Services\Context\ContextPipelineFlags.cs` 定义三个静态可写开关，默认 `true`（走新路径）：

| 开关 | 接线点 | `false` 时的行为 |
|---|---|---|
| `ProtocolV2` | `OpenAiCompatibleProvider.ChatStreamAsync` | 跳过 `MessageNormalizer`，消息原样上行 |
| `AssemblyV2` | `ConversationContextManager.BuildRequest` | 走 `BuildLegacy`（逐条复刻改造前四方法的内联实现） |
| `OrchestrationV2` | `BaseAgent.ToolLoop.CallAiWithToolLoopAsync` | 不记录 `ToolLoopState`、不上报诊断，且**跳过终止评估器兜底** |

**回退语义**：回退是「绕过新结构」，不是「恢复旧代码」。协议层的 260 行内联清洗已删除，因此
`ProtocolV2=false` 只表示不做清洗，不等于回到旧内联实现。三个开关仅用于排障定位，**不可作为长期兼容手段**。

`OrchestrationV2` 控制评估器兜底是否生效：开启时（默认 `true`）在旧分支未终止的情况下追加一层 12 策略评估
（`BaseAgent.ToolLoop.cs:1264-1283`），命中即置 `loopDetected = true` 并跳出循环；关闭则跳过该兜底。
**因此它影响终止行为**——影响的是兜底而非主路径，不等于「无影响」。


## 5. 风险与对策

| 风险 | 等级 | 现状与对策 |
|---|---|---|
| 终止策略拆分 | 最高 | 12 个策略已独立成类，顺序由单测固定（`DefaultEvaluator_OrderIsFixed`）；策略**以兜底身份接入主循环**（`BaseAgent.ToolLoop.cs:1264-1283`，`ReasoningLoopRetry` 排除），命中即终止——**不是零运行时影响**，但主终止路径仍由旧分支负责 |
| 对账语义变更 | 高 | `HistoryReconciler` 与旧实现规则逐条等价（角色 + 工具标识 + 内容 Ordinal 相等、`fromIndex` 起限 `entryLimit`），三条事故防护（压缩中不对账、上界用 `_entries.Count`、system 不补写）留在 `SyncSentMessagesToHistory` 未动；对账路径测试全绿 |
| 装配层 `BuildRequest` 收敛 | 中 | 四入口改为薄包装，核心仍走原 `BuildApiMessagesCore` / `BuildApiMessagesSnapshot`，压缩判定与缓存边界未改；`BuildRequest` 单测与四组上下文测试（112 个用例）通过 |
| `ToolDisabled` 下 reasoning 剥离 | 中 | **未实施**：`ReasoningContentBackfillRule` 两种模式均保持原补空语义，`messages` 与改造前一致 |
| UI 事件契约 | 中 | 零改动（4 个事件签名、`ExecuteHandoffAsync`、`result.Handoff` 链式循环均未触碰） |
| 前缀缓存失效 | 中 | `_fixedSystemPrompt` / `_cachedDynamicBlock` / `_cacheSnapshotEntryIndex` 三重保护未改动；工具 schema 按名排序未改动 |
| 门面删除后的类型漂移 | 低 | 删除 `DeepSeekApiService` 后全部引用指向 `DeepSeekProvider`；`IDeepSeekApiService` 接口未动（正则 `(?<!I)` 保护）；全量测试通过 |
| `HandoffContext` 转发引入 NRE | 低 | `Handoff` 属性以 `= new()` 初始化，转发属性不会因 null 抛异常 |

## 6. 本次不做

- 不改 WebView2 前端（`Resources\Chat\Js`、`Resources\Chat\Css`）。
- 不改持久化格式（`ChatSession` 的 `ApiHistory` / `CompressedSummaries` / `TreeDataJson` 结构不变）。
- 不改对话树分支机制（`Models\ConversationTree.cs` 的 `GetActivePath`）。
- 不改压缩阈值（85% / 95%）。
- 不改多 Agent 角色提示词与技能体系。
- 不改工具集全量发送策略（前缀缓存前提）。
- 不做工具并行执行（保持串行）。

## 7. 验证记录

- 协议层 + 编排层收尾后：`MessageNormalizerTests` / `ToolLoopTests` 共 **31/31 通过**。
- 装配层收敛后：`ConversationContextManager` / `ContextProjection` / `VolatileSnapshotPersistence` / `HandoffBoundaryHint` 四组 **112/112 通过**。
- 删除 `DeepSeekApiService` 后：**全量 2632/2632 通过**（耗时 114s），编译无错误。
- 协议层产侧事件化 + 评估器接管后：**全量 2639/2639 通过**；期间出现 1 个真实回归——`ResultRepeat` 固定阈值（连续 3 条）抢在白名单恢复（阈值 5）之前终止，已通过阈值同源修复。
- 死代码清理与测试类改名后：**全量 2640/2640 通过**（耗时 130s）。
- 已删除的死代码：`ToolTimeoutRunner`（零调用点，普通工具无通用超时配置）、`UsageAccountant`（零使用点）、`AgentContext.ConversationHistory`（生产零读取）。
- 改造前全量基线为 2602 个用例。
- 尚未验证项：旧会话文件加载往返、真实 API 端到端（需人工按根 `README` 的开发流程启动 VSIX 后确认）。
