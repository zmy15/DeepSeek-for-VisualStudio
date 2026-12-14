using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Services.Agents
{
    /// <summary>
    /// Plan Agent — 研究和规划代理。
    /// 
    /// 职责：
    /// - 深入分析用户需求
    /// - 研究代码库（通过调用 Explore 子代理）
    /// - 与用户对齐需求（通过提问澄清）
    /// - 产出详细的、可执行的实现计划
    /// - 将计划 Handoff 给 Edit Agent 执行
    /// - 绝不修改任何文件
    /// 
    /// 参考: VS Code Copilot Chat Plan Agent
    /// </summary>
    public class PlanAgent : BaseAgent
    {
        private ExploreAgent? _exploreAgent;

        /// <summary>计划步骤的硬性上限。即使模型输出更多步骤，也会合并到该数量以内。</summary>
        internal const int MaxPlanStepCount = 8;

        /// <summary>发现阶段工具循环的硬性上限，避免重复探索阻塞后续规划阶段。</summary>
        internal const int DiscoveryMaxToolRounds = 20;

        /// <summary>
        /// Plan 四个阶段共用的历史窗口轮数上限；取 <c>int.MaxValue</c> 表示<b>不设轮数上限</b>。
        /// <para>
        /// 实际窗口范围完全由 <see cref="AgentContext.HistoryWindowStartIndex"/> 决定：
        /// 从本次 Plan 执行起点一直取到当前末尾，因此不会带入用户进入 Plan 之前的主会话轮次，
        /// 也不会因阶段重试次数多而截断前面阶段的内容。
        /// </para>
        /// <para>
        /// 不能用 0：<c>maxRecentTurns &gt; 0</c> 是「注入历史」的前置条件，
        /// 传 0 会直接走只取 system 前缀的分支，等于关闭历史注入，
        /// 与「取执行起点之后的全部历史」正好相反。
        /// </para>
        /// <para>仅 Plan 使用，其他 Agent 不受影响。</para>
        /// </summary>
        internal const int PlanStageRecentTurns = int.MaxValue;

        /// <summary>
        /// 阶段提示词落库时的字符上限。当前轮仍发送完整 prompt，
        /// 历史中只保留足够让后续阶段理解「前一阶段要求了什么」的部分。
        /// </summary>
        internal const int StagePromptHistoryMaxChars = 8000;

        /// <summary>
        /// 上一轮对话结论在阶段提示词中的小节标题。
        /// </summary>
        internal const string LastTurnConclusionHeading = "## 上一轮对话结论";

        /// <summary>
        /// 上一轮对话结论的长度上限（字符）。
        /// </summary>
        /// <remarks>
        /// 取 2000 的原因：Plan 需要的是「结论」而非全文；过长会把阶段提示词顶大并挤占工具结果预算，
        /// 也会让后续阶段的缓存前缀频繁变化。截断只发生在尾部，不影响结论开头的关键判断。
        /// </remarks>
        internal const int LastTurnConclusionMaxChars = 2000;

        /// <summary>可跨 Handoff 复用的只读探索工具。</summary>
        private static readonly HashSet<string> ReusableExplorationTools = new(StringComparer.OrdinalIgnoreCase)
        {
            "runSubagent",
            "read_file",
            "grep_search",
            "file_search",
            "symbol_search",
            "get_file_symbols",
            "list_dir",
        };

        /// <summary>
        /// Plan Agent 的基白名单。
        /// <para>
        /// 从 <see cref="CreateDefinition"/> 的内联列表提取为静态字段，
        /// 目的是让白名单拦截提示能反查「某个工具在哪个 Agent 可用」
        /// （见 <see cref="BaseAgent.DescribeToolAvailability"/>）；
        /// 内联 list 无法被外部按工具名检索。
        /// </para>
        /// Prefix Cache 优化：全会话统一工具集，所有阶段使用相同白名单。
        /// 深度探索通过 runSubagent 委派给 ExploreAgent；快速查阅允许直接使用只读工具。
        /// </summary>
        internal static readonly string[] PlanTools =
        {
            "runSubagent",               // 调用 Explore 子代理进行代码库探索
            "VisualStudio_askQuestions",  // 向用户提问澄清
            "fetch_webpage",              // 用户提供 URL 时获取网页内容
            "web_search",                 // 联网搜索（需在设置中开启）
            "capture_window",             // 捕获窗口截图（仅视觉模型提供）
            "capture_webpage",            // 离屏渲染 URL 截图（仅视觉模型提供）
            "memory",                     // 记忆管理
            "list_dir",                   // 列出目录（对齐阶段快速查阅）
            "read_file",                  // 读取文件（对齐阶段快速查阅）
            "grep_search",                // 文本搜索（对齐阶段快速查阅）
            "file_search",                // 文件搜索（对齐阶段快速查阅）
            "symbol_search",              // 符号搜索（查找类/方法/接口等定义）
            "get_file_symbols",           // 单文件符号定义列表
            "get_current_time",           // 获取当前日期、时间与时区
        };

        /// <summary>
        /// ExploreAgent 引用，由 AgentFactory 注入。
        /// 用于在发现阶段并行探索代码库。
        /// 设置时自动转发 ExploreAgent 的日志和文件变更事件。
        /// </summary>
        public new ExploreAgent? ExploreAgent
        {
            get => _exploreAgent;
            set
            {
                RegisterExploreAgent(value, ref _exploreAgent);
                base.ExploreAgent = value; //  同步到基类属性，确保 ExecuteToolAsync 可见
            }
        }

        public PlanAgent(IChatCompletionProvider apiService) : base(apiService, AgentType.Plan)
        {
            var explore = new ExploreAgent(apiService);
            RegisterExploreAgent(explore, ref _exploreAgent);
            base.ExploreAgent = _exploreAgent; //  同步到基类，确保 ExecuteToolAsync 可见
        }

        #region Agent Definition

        protected override AgentDefinition CreateDefinition(AgentType agentType)
        {
            return new AgentDefinition
            {
                Type = AgentType.Plan,
                Name = "Plan",
                //  Prefix Cache 优化：全会话统一工具集。所有阶段使用相同工具白名单。
                // 深度探索通过 runSubagent 委派给 ExploreAgent；快速查阅允许直接使用只读工具。
                // 具体条目见 PlanTools（提取为静态字段以便白名单拦截提示反查可用位置）。
                AllowedTools = new List<string>(PlanTools),
                SystemPrompt = BuildSystemPrompt(),
            };
        }

        private static string BuildSystemPrompt()
        {
            return LocalizationService.Instance["agent.plan.systemPromptFragment"]
                + "\n\n" + LocalizationService.Instance["agent.plan.stepLimitRule"]
                + "\n\n" + LocalizationService.Instance["agent.plan.verificationScopeRule"]
                + AiPrompts.PlanAgentMcpFragment
                + AiPrompts.AgentConclusionStopRule;
        }

        #endregion

        #region Execute

        /// <summary>
        /// Plan Agent 执行入口。
        /// 执行发现 → 对齐 → 设计循环，产出 AgentTaskPlan。
        /// <para>
        /// 上下文边界：四个阶段共用统一的历史窗口，窗口范围从本次 Plan 执行开始处
        /// （<see cref="AgentContext.HistoryWindowStartIndex"/>）一直到当前末尾、<b>不设轮数上限</b>，
        /// 因此后一阶段能看到前面阶段的提示词、assistant 结论与工具结果。
        /// </para>
        /// <para>
        /// 与其他 Agent 不共享历史窗口与阶段尾部指令：<see cref="AgentContext.ForwardedMessages"/>
        /// 在入口处被阻断；用户进入 Plan 之前的主会话轮次也不在窗口内，
        /// 需要的外部信息一律以字段显式携带
        /// （<see cref="AgentContext.ExploredFindings"/>、
        /// <see cref="AgentContext.PreviousTurnSummary"/>、
        /// <see cref="AgentContext.FileContext"/>）。
        /// 注意：系统前缀并非独占。Plan 复用主会话的 <c>ConversationContextManager</c> 实例，
        /// messages[0]（fixedPrompt + SharedImmutablePrefix）、用户记忆块与动态块与主会话请求逐字节一致，
        /// 因此前缀缓存自 messages[0] 起可命中；分叉点从历史窗口起点开始，而非从 messages[0]。
        /// </para>
        /// </summary>
        public override async Task<AgentResult> ExecuteAsync(string userMessage, AgentContext context)
        {
            // ── 清理上次执行的移交状态，防止跨调用污染 ──
            PendingHandoffRequest = null;

            var L = LocalizationService.Instance;
            // 时间线只显示稳定短句：整段请求/Handoff prompt 属于给模型的输入，
            // 经 AddLog 会渲染进 UI，把内部提示词显示给用户。原文压缩后只写日志文件。
            Logger.Info(string.Format(L["agent.log.planStarted"], SummarizeForLog(userMessage)));
            AddLog("INFO", L["agent.log.planStartedShort"]);

            // ── 阻断移交前缀复用 ──
            //   BaseAgent.Messages 的 Handoff 分支在 ForwardedMessages 非空且允许复用时，
            //   会直接拿源 Agent 的完整消息前缀并提前 return，全程不读取 maxRecentTurns，
            //   使「Plan 只共享自身阶段间上下文」的约束在移交路径失效。
            //   注意：这里阻断的是 ForwardedMessages 前缀复用，不是 _entries 历史窗口；
            //   两者互不影响——历史窗口由下方 HistoryWindowStartIndex 单独约束。
            if (context.ForwardedMessages != null)
            {
                context.ForwardedMessages = null;
                AddLog("INFO", "[PlanAgent] " + L["agent.log.planHandoffPrefixCleared"]);
            }
            context.AllowForwardedMessageReuse = false;

            // ── 历史窗口锚点在整个 Plan 执行期间只写一次 ──
            //   四点约束（缺一不可）：
            //   1) 锚点必须是 _entries 的索引下限，因此只能取真实条目数（GetEntryCount），
            //      不能用 GetFullContext().Count —— 后者是压缩/投影视图，长度会小于真实索引；
            //   2) 四个阶段（含设计重试与 plan.md 重试）共用同一个起点，起点之后只增不减；
            //   3) 因此后续阶段看到的是前面阶段的完整产物，而不是按阶段重算的一段前缀；
            //   4) 同时保证不会把用户进入 Plan 之前的主会话轮次带进 Plan 上下文。
            context.HistoryWindowStartIndex = context.ContextManager?.GetEntryCount() ?? 0;

            // ── 调整模式早退：在写完历史窗口锚点之后、任何阶段提示构建之前分流 ──
            //   IsPlanAdjustment 由 View 层在确认「调整意图命中 且 原计划可得」后置位；
            //   这里再校验一次原计划确实非空，任一条件不满足都会落到下方四阶段全量重跑，
            //   因此调整分支永远不可能在缺少基线的情况下启动。
            if (context.IsPlanAdjustment
                && (context.ExistingPlan != null || !string.IsNullOrWhiteSpace(context.ExistingPlanMarkdown)))
            {
                return await ExecuteAdjustmentAsync(context, context.CancellationToken);
            }

            var result = new AgentResult
            {
                Success = true,
            };

            try
            {
                var ct = context.CancellationToken;

                // ── 阶段 1: 发现 — 通过 runSubagent 工具在 PlanAgent 对话内探索代码库 ──
                AddLog("INFO", L["agent.log.planPhaseDiscover"]);
                var (discoveryContext, messages) = await RunDiscoveryAsync(userMessage, context);

                // ── 阶段 2: 对齐 — 基于阶段 1 的发现结论独立构建上下文，与用户澄清需求
                //     不延续阶段 1 的消息列表：发现阶段的引导语与 DONE-only 约束随其 messages 一起丢弃，
                //     本阶段行为边界由 alignmentSystemPrompt 自行声明。
                AddLog("INFO", L["agent.log.planPhaseAlign"]);
                var (alignmentSummary, _) = await RunAlignmentAsync(userMessage, context);

                // ── 阶段 3: 设计 — 复用同一历史窗口，产出实现计划 ──
                AddLog("INFO", L["agent.log.planPhaseDesign"]);
                var (plan, _) = await CreatePlanAsync(
                    userMessage, discoveryContext, alignmentSummary, context);
                result.Plan = plan;

                if (plan != null && plan.Steps.Count > 0)
                {
                    plan.Source = PlanSource.PlanAgent;  // 标记为由 PlanAgent 产出，UI 层据此创建任务面板
                    AddLog("INFO", string.Format(L["agent.log.planDone"], plan.Steps.Count, plan.Title));
                    result.Content = FormatPlanAsMarkdown(plan);

                    // ── 将对齐阶段的规划概要前置到结果最前面 ──
                    if (!string.IsNullOrWhiteSpace(alignmentSummary))
                    {
                        result.Content = L["plan.format.summaryTitle"] + "\n\n" + alignmentSummary + "\n\n---\n\n" + result.Content;
                    }

                    // ── 生成详细 plan.md 文件 ──
                    try
                    {
                        string planMarkdown = await GenerateDetailedPlanMarkdownAsync(
                            userMessage, discoveryContext, alignmentSummary, plan, context);
                        string planFilePath = await SavePlanMarkdownAsync(planMarkdown, context);
                        plan.PlanFilePath = planFilePath;
                        context.PlanFilePath = planFilePath;
                        AddLog("INFO", string.Format(L["agent.log.planMdSaved"], planFilePath));

                        // ── 回退步骤提取：如果 JSON 解析回退为单步计划，从 plan.md 中提取步骤 ──
                        if (plan.Steps.Count <= 1 && !string.IsNullOrEmpty(planMarkdown))
                        {
                            var extractedSteps = ExtractStepsFromPlanMarkdown(planMarkdown);
                            if (extractedSteps.Count > 1)
                            {
                                extractedSteps = NormalizePlanStepLimit(new AgentTaskPlan
                                {
                                    Steps = extractedSteps,
                                }).Steps;
                                plan.Steps = extractedSteps;
                                plan.Title = plan.Title ?? extractedSteps.FirstOrDefault()?.Title ?? plan.Title ?? "";
                                AddLog("INFO", string.Format(L["agent.log.planStepsExtractedFromMd"],
                                    extractedSteps.Count, planFilePath));
                                // 更新 Handoff prompt 中的步骤数
                                result.Content = FormatPlanAsMarkdown(plan);
                            }
                        }

                        // 在结果内容中附加 plan.md 路径信息
                        result.Content += string.Format(L["agent.log.planMdAppended"], planFilePath);
                    }
                    catch (Exception ex)
                    {
                        AddLog("WARN", string.Format(L["agent.log.planMdGenFailed"], ex.Message));
                    }

                    // ── 设置 Handoff：计划完成后自动建议切换到 Edit Agent 执行 ──
                    result.Handoff = new AgentHandoff
                    {
                        Label = L["plan.handoff.label"],
                        TargetAgent = AgentType.Edit,
                        Prompt = string.Format(L["plan.handoff.promptWithPlan"], plan.Title, plan.Steps.Count),
                        AutoSend = false,
                        ShowContinueOn = true,
                    };
                }
                else
                {
                    result.Content = L["plan.noValidPlan"];
                    AddLog("WARN", L["agent.plan.noValidSteps"]);
                }

                result.Logs.AddRange(_logs);
            }
            catch (OperationCanceledException)
            {
                result.Success = false;
                result.ErrorMessage = L["agent.log.planCancelled"];
                AddLog("WARN", L["agent.log.planCancelled"]);
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = ex.Message;
                AddLog("ERROR", string.Format(L["agent.log.planFailed"], ex.Message));
            }

            return result;
        }

        /// <summary>
        /// 把本阶段的 user 提示词写入上下文历史，供后续阶段通过历史窗口看到。
        /// <para>
        /// 不写库的后果：Plan 只落 assistant/tool 消息而缺 user 一侧，
        /// 「最近 N 轮」按 user 条目切分时就会把窗口起点落到 assistant/tool 上，
        /// 导致上游返回 HTTP 400。
        /// </para>
        /// <para>
        /// 落库版本按 <see cref="StagePromptHistoryMaxChars"/> 截断：当前轮仍用完整 prompt 发射，
        /// 历史中只需保留「前一阶段要求了什么」，截断只控制历史 token 增长，不影响本轮语义。
        /// </para>
        /// </summary>
        /// <param name="context">持有上下文管理器的执行上下文。</param>
        /// <param name="prompt">即将发射的阶段提示词全文。</param>
        private void PersistStagePrompt(AgentContext context, string prompt)
        {
            if (context.ContextManager == null || string.IsNullOrWhiteSpace(prompt)) return;

            try
            {
                string persisted = prompt.Length > StagePromptHistoryMaxChars
                    ? prompt.Substring(0, StagePromptHistoryMaxChars)
                    : prompt;
                context.ContextManager.AddInternalStageMessage(persisted);
            }
            catch (Exception ex)
            {
                // 落库失败不影响当前请求：最坏情况是后续阶段看不到本阶段要求，而不是中断规划。
                AddLog("WARN", string.Format(LocalizationService.Instance["agent.plan.stagePromptPersistFailed"], ex.Message));
            }
        }

        #endregion

        #region Discovery Phase

        /// <summary>
        /// 运行发现阶段：通过 runSubagent 工具在 PlanAgent 对话内探索代码库。
        /// <para>
        /// 上下文边界：本阶段以独立上下文构建请求（<c>maxRecentTurns: 0</c>），不加载会话历史。
        /// 与后续阶段共享的只有稳定的 system 前缀（利于 DeepSeek Prefix Cache 命中）；
        /// 探索结果不靠「复用阶段 1 的整段对话」传递，而是由
        /// <see cref="ExtractDiscoveryContextFromMessages"/> 抽取成文本交给下一阶段。
        /// </para>
        /// AI 自主决定调用几次 runSubagent —— 先扫结构，再深入探索关键区域。
        /// </summary>
        /// <returns>(发现上下文文本, 含本次发现阶段工具消息的列表；仅供调用方诊断，不参与跨阶段传递)</returns>
        private async Task<(string DiscoveryContext, List<ChatApiMessage> Messages)> RunDiscoveryAsync(
            string userMessage, AgentContext context)
        {
            var L = LocalizationService.Instance;

            // ── 构建消息列表：共享 system 前缀 + 历史窗口 + Plan 阶段提示词 ──
            //   先落库再构建：Plan 只落 assistant/tool 时缺 user 一侧，会导致窗口切分落到非 user 边界；
            //   窗口起点由 HistoryWindowStartIndex 约束，不会带入用户进入 Plan 之前的会话。
            string discoveryPrompt = BuildUnifiedDiscoveryPrompt(userMessage, context);
            PersistStagePrompt(context, discoveryPrompt);

            // ── 上一轮对话结论只附加到本次请求的当前 user，不随阶段提示词落库 ──
            //   落库会让后续阶段把它当历史重放：既与本次 user 重复，也会让阶段间的缓存前缀
            //   多出一段可变文本。因此这里只做消息级拼接，不调用任何 Add*Message。
            string? lastTurnConclusion = ExtractLastTurnConclusion(context);
            string currentUserPrompt = string.IsNullOrEmpty(lastTurnConclusion)
                ? discoveryPrompt
                : discoveryPrompt + "\n\n" + lastTurnConclusion;

            var messages = BuildContextAwareMessages(
                L["agent.plan.discoverySystemPrompt"],
                currentUserPrompt,
                maxRecentTurns: PlanStageRecentTurns);

            AddLog("INFO", L["agent.log.explorePhase1"]);

            try
            {
                //  使用统一工具白名单（不再按阶段过滤 tools JSON，由客户端拦截保证安全）
                await CallAiWithToolLoopAsync(
                    messages,
                    workspaceRoot: context.SolutionPath,
                    ct: context.CancellationToken,
                    onThinking: context.OnThinkingChunk,
                    maxToolRounds: DiscoveryMaxToolRounds);
            }
            catch (Exception ex)
            {
                AddLog("WARN", string.Format(L["agent.plan.discoverError"], ex.Message));
            }

            string discoveryContext = ExtractDiscoveryContextFromMessages(messages);
            int toolResultCount = messages.Count(m => m.Role == "tool" && m.Name == "runSubagent");
            AddLog("INFO", string.Format(L["agent.log.planExploreDone"], toolResultCount, toolResultCount));

            return (discoveryContext, messages);
        }

        /// <summary>
        /// 提取进入 Plan 之前最后一轮对话的最终结论，用于在不携带整段历史的前提下保留必要上下文。
        /// </summary>
        /// <param name="context">本次 Plan 执行的上下文，用于访问主会话条目；可为 null。</param>
        /// <returns>
        /// 形如「## 上一轮对话结论 + 内容」的文本；以下情况返回 null：
        /// 上下文为空、已由 View 层带入 <see cref="AgentContext.PreviousTurnSummary"/>（避免重复）、
        /// 历史为空、或窗口内不存在内容非空的 assistant 回复。
        /// </returns>
        private static string? ExtractLastTurnConclusion(AgentContext? context)
        {
            // View 层在「用户直接 @plan」时已把上一轮总结写入 PreviousTurnSummary，
            // 此时发现阶段提示词里已有对应段落，再抽一次会造成重复
            if (context == null || !string.IsNullOrWhiteSpace(context.PreviousTurnSummary)) return null;

            var entries = context.ContextManager?.GetFullContext();
            if (entries == null || entries.Count == 0) return null;

            // 以 Plan 执行起点为右边界：只看向进入 Plan 之前的条目，
            // 避免把上一次 Plan 自身的阶段产物当成「上一轮对话结论」
            int planStart = context.HistoryWindowStartIndex >= 0
                ? Math.Min(context.HistoryWindowStartIndex, entries.Count)
                : entries.Count;

            for (int i = planStart - 1; i >= 0; i--)
            {
                var entry = entries[i];
                // 只看 assistant：tool 结果是代码事实而非对话结论，user 消息是需求而非结论
                if (!string.Equals(entry.Role, "assistant", StringComparison.Ordinal)) continue;
                if (string.IsNullOrWhiteSpace(entry.Content)) continue;

                string content = entry.Content!;
                if (content.Length > LastTurnConclusionMaxChars)
                    content = content.Substring(0, LastTurnConclusionMaxChars) + "\n…（已截断）";

                return LastTurnConclusionHeading + "\n" + content;
            }

            return null;
        }

        /// <summary>
        /// 构建统一探索 prompt：AI 自主判断是否需要探索代码库。
        /// 
        /// 如果用户消息、文件上下文、对话历史中已包含足够信息，AI 应直接回复 DONE 跳过探索。
        /// 如需探索，通过 runSubagent 工具委托 ExploreAgent，所有探索结果作为 tool 消息保留在对话历史中。
        /// </summary>
        private static string BuildUnifiedDiscoveryPrompt(
            string userMessage, AgentContext context)
        {
            var L = LocalizationService.Instance;
            var sb = new StringBuilder();

            sb.AppendLine(L["agent.plan.unifiedDiscoveryHeader"]);
            sb.AppendLine();
            sb.AppendLine($"## {L["plan.userTask"]}");
            sb.AppendLine(userMessage);
            sb.AppendLine();

            // ── 上一轮对话已得出的结论（用户直接 @plan 时由 View 层从会话历史带入）──
            //   单独成段而不并入下方「已探索事实」：两者可信来源不同（对话结论 vs 代码事实），
            //   混在一起会让模型把结论当成代码证据引用，也容易把结论当成已核实过的实现细节。
            bool hasPreviousTurnSummary = !string.IsNullOrWhiteSpace(context.PreviousTurnSummary);
            if (hasPreviousTurnSummary)
            {
                sb.AppendLine(L["agent.plan.previousTurnSummaryHeader"]);
                sb.AppendLine();
                sb.AppendLine(context.PreviousTurnSummary);
                sb.AppendLine();
                sb.AppendLine(L["agent.plan.previousTurnSummaryHint"]);
                sb.AppendLine();
            }

            // ── 用户提供的文件上下文（如果存在，AI 可能无需探索）──
            if (!string.IsNullOrEmpty(context.FileContext))
            {
                sb.AppendLine(L["agent.plan.fileContextHeader"]);
                sb.AppendLine(context.FileContext);
                sb.AppendLine();
            }

            // ── 移交前已探索内容（移交方在 request_handoff 的 exploredFindings 中提供）──
            //   有结论时必须把它作为「已确认事实」前置，并撤掉默认的「先扫结构再深入」引导：
            //   那套引导会把模型推回移交前刚探索过的区域，造成同一处代码在移交前后各查一遍。
            bool hasExploredFindings = !string.IsNullOrWhiteSpace(context.ExploredFindings);
            if (hasExploredFindings)
            {
                sb.AppendLine(L["agent.plan.exploredFindingsHeader"]);
                sb.AppendLine();
                sb.AppendLine(context.ExploredFindings);
                sb.AppendLine();
                sb.AppendLine(L["agent.plan.discoveryReuseFindings"]);
            }
            else
            {
                sb.AppendLine(L["agent.plan.discoveryFirstExplore"]);
            }

            // ── 上下文充足判定 ──
            // 注：是否跳过探索交由 AI 自行判断；探索结论与上一轮总结同样算作充足上下文。
            bool hasSufficientContext = !string.IsNullOrEmpty(context.FileContext)
                || hasExploredFindings
                || hasPreviousTurnSummary;
            if (hasSufficientContext)
            {
                sb.AppendLine();
                sb.AppendLine(L["agent.plan.discoveryNoExploreNeeded"]);
            }

            if (!string.IsNullOrEmpty(context.SolutionPath))
            {
                sb.AppendLine();
                sb.AppendLine($"Workspace root: {context.SolutionPath}");
            }

            sb.AppendLine();
            sb.AppendLine(L["agent.plan.discoveryUnifiedTail"]);

            // ── 并行子代理策略（仅探索时相关）──
            sb.AppendLine();
            sb.AppendLine(L["plan.discovery.strategyBlock"]);
            sb.AppendLine();
            sb.AppendLine(L["plan.discovery.rulesBlock"]);

            return sb.ToString();
        }

        /// <summary>
        /// 从对话消息列表中的 tool 消息提取发现上下文文本。
        /// 覆盖 runSubagent 及直接只读探索结果，确保 Handoff 后不会丢失前序发现。
        /// <para>
        /// 可见性为 internal：除发现阶段自身外，View 层在用户直接 @plan 的路径上
        /// 也需要用同一套规则从会话历史中提取已探索结论（写入 AgentContext.ExploredFindings），
        /// 避免两处各自实现一份判定逻辑而漂移。
        /// </para>
        /// </summary>
        /// <param name="messages">待提取的对话消息列表（通常来自会话上下文管理器）。</param>
        /// <returns>拼接后的探索结论文本；无有效探索结果时返回空字符串。</returns>
        internal static string ExtractDiscoveryContextFromMessages(List<ChatApiMessage> messages)
        {
            var sb = new StringBuilder();
            const int maxTotalChars = 32000;
            const int maxResultChars = 6000;
            bool truncated = false;

            foreach (var msg in messages)
            {
                if (!IsExplorationToolResult(msg))
                    continue;

                string content = msg.Content!.Trim().Truncate(maxResultChars);
                string block = $"### {msg.Name}\n{content}";
                int separatorLength = sb.Length > 0 ? 5 : 0;
                int remaining = maxTotalChars - sb.Length - separatorLength;
                if (remaining <= 0)
                {
                    truncated = true;
                    break;
                }

                if (block.Length > remaining)
                {
                    block = block.Substring(0, remaining);
                    truncated = true;
                }

                if (sb.Length > 0)
                    sb.AppendLine("\n---\n");
                sb.AppendLine(block);

                if (truncated)
                    break;
            }

            if (truncated)
                sb.AppendLine("\n" + LocalizationService.Instance["plan.discovery.truncated"]);

            return sb.ToString().Trim();
        }

        /// <summary>
        /// 判断工具消息是否为成功返回的代码库只读探索结果。
        /// </summary>
        internal static bool IsExplorationToolResult(ChatApiMessage message)
        {
            if (message == null
                || !string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(message.Name)
                || !ReusableExplorationTools.Contains(message.Name!)
                || string.IsNullOrWhiteSpace(message.Content))
            {
                return false;
            }

            return !message.Content!.TrimStart().StartsWith("Error:", StringComparison.OrdinalIgnoreCase);
        }

        #endregion

        #region Alignment Phase

        /// <summary>
        /// 运行对齐阶段：使用工具调用循环让 AI 通过 VisualStudio_askQuestions 向用户提问。
        /// <para>
        /// 上下文边界：本阶段独立重建上下文（<c>maxRecentTurns: 0</c>），不追加在阶段 1 的对话之后。
        /// 与阶段 1 一致的只有稳定 system 前缀，因此 Prefix Cache 仍可命中该前缀；
        /// 阶段 1 的引导语与 DONE-only 约束不会进入本阶段，行为边界由
        /// <c>agent.plan.alignmentSystemPrompt</c> 自行声明。
        /// </para>
        /// </summary>
        /// <returns>(规划概要, 对齐阶段的消息列表；仅供调用方诊断，不参与跨阶段传递)</returns>
        private async Task<(string Summary, List<ChatApiMessage> Messages)> RunAlignmentAsync(
            string userMessage, AgentContext context)
        {
            var L = LocalizationService.Instance;
            var ct = context.CancellationToken;

            try
            {
                // Plan 各阶段共享同一历史窗口：先落库本阶段提示词，后续阶段才能通过窗口看到它。
                // 窗口起点由 HistoryWindowStartIndex 限定，发现阶段之前的会话轮次不会进入。
                string alignmentPrompt = string.Format(AiPrompts.PlanAlignmentUserPrompt, userMessage);
                PersistStagePrompt(context, alignmentPrompt);
                var alignmentMessages = BuildContextAwareMessages(
                    L["agent.plan.alignmentSystemPrompt"],
                    alignmentPrompt,
                    maxRecentTurns: PlanStageRecentTurns);

                // ── 使用 onContent 回调实时捕获 AI 生成的规划概要 ──
                var alignmentContent = new StringBuilder();
                //  使用统一工具白名单（不再按阶段过滤 tools JSON，由客户端拦截保证安全）
                string alignmentResult = await CallAiWithToolLoopAsync(
                    alignmentMessages,
                    context.SolutionPath,
                    ct,
                    onThinking: context.OnThinkingChunk,
                    onContent: (chunk) =>
                    {
                        alignmentContent.Append(chunk);
                    },
                    maxAskQuestionsCalls: 2);

                // 将 AI 在提问前生成的规划概要合并到结果中
                string planSummary = alignmentContent.ToString().Trim();
                string alignmentAnswers = ExtractAlignmentAnswers(alignmentMessages);
                if (!string.IsNullOrWhiteSpace(alignmentAnswers))
                {
                    planSummary = string.IsNullOrWhiteSpace(planSummary)
                        ? alignmentAnswers
                        : planSummary + "\n\n" + alignmentAnswers;
                }

                AddLog("INFO", LocalizationService.Instance.Format("agent.log.planAlignmentDone", alignmentResult));
                return (planSummary, alignmentMessages);
            }
            catch (OperationCanceledException)
            {
                AddLog("WARN", LocalizationService.Instance["agent.log.planAlignmentCancelled"]);
                return (string.Empty, new List<ChatApiMessage>());
            }
            catch (Exception ex)
            {
                AddLog("WARN", LocalizationService.Instance.Format("agent.log.planAlignmentError", ex.Message));
                return (string.Empty, new List<ChatApiMessage>());
            }
        }

        private static string ExtractAlignmentAnswers(List<ChatApiMessage> messages)
        {
            var answers = messages
                .Where(message => message.Role == "tool"
                    && string.Equals(message.Name, "VisualStudio_askQuestions", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(message.Content))
                .Select(message => message.Content!.Trim())
                .ToList();

            if (answers.Count == 0)
                return string.Empty;

            return string.Join("\n\n", answers);
        }

        #endregion

        #region Plan Creation

        /// <summary>
        /// 使用 AI 创建实现计划（JSON 格式）。
        /// 设计阶段使用干净的上下文，只注入代码库研究发现与对齐结论，
        /// 避免复制发现/对齐阶段的 system/user 控制消息造成上下文堆叠。
        /// </summary>
        /// <returns>(计划, 含 AI JSON 回复的完整消息列表供 Phase 3.5 复用)</returns>
        private async Task<(AgentTaskPlan? Plan, List<ChatApiMessage> Messages)> CreatePlanAsync(
            string userMessage, string discoveryContext,
            string alignmentSummary, AgentContext context)
        {
            var L = LocalizationService.Instance;
            var ct = context.CancellationToken;

            // ── 构建额外的 system 消息（发现上下文），放在历史之后、用户消息之前 ──
            // 这样 messages[0]（Agent System Prompt）保持稳定，可被 DeepSeek Prefix Cache 命中
            //
            //  缓存关键：discoveryContext 的包装头必须与 GenerateDetailedPlanMarkdownAsync
            // 使用完全相同的 i18n key（plan.md.codebaseFindings），确保两个 API 调用之间的
            // 发现上下文系统消息前缀完全一致，从而命中 DeepSeek Prefix Cache。
            var extraSystemMessages = new List<ChatApiMessage>();
            if (!string.IsNullOrEmpty(discoveryContext))
            {
                extraSystemMessages.Add(new ChatApiMessage
                {
                    Role = "system",
                    Content = L["plan.md.codebaseFindings"] + "\n\n" + discoveryContext
                });
            }
            if (!string.IsNullOrWhiteSpace(alignmentSummary))
            {
                extraSystemMessages.Add(new ChatApiMessage
                {
                    Role = "system",
                    Content = L["plan.md.alignmentDecisions"] + "\n\n" + alignmentSummary
                });
            }
            if (!string.IsNullOrEmpty(context.FileContext))
            {
                extraSystemMessages.Add(new ChatApiMessage
                {
                    Role = "system",
                    Content = LocalizationService.Instance["agent.plan.fileContextHeader"] + "\n\n" + context.FileContext
                });
            }

            // ── 用户消息保持简洁（只有任务描述 + 指令），不含动态内容 ──
            string planPrompt = BuildPlanCreationPrompt(userMessage, context);
            PersistStagePrompt(context, planPrompt);

            var messages = BuildContextAwareMessages(
                L["agent.plan.designSystemPrompt"],
                planPrompt,
                extraSystemMessages,
                maxRecentTurns: PlanStageRecentTurns);

            AddLog("INFO", L["agent.log.planGeneratingJson"]);
            string json = await CallAiWithToolLoopAsync(
                messages,
                context.SolutionPath,
                ct,
                toolWhitelist: CreateReadOnlyTextPhaseToolWhitelist(),
                temperature: 0.0,
                toolChoiceOverride: "auto",
                noToolsReminderAfterFirstToolRound: L["agent.plan.noMoreToolsAfterToolRound"]);
            AddLog("INFO", L["agent.log.planJsonReceived"]);

            // ── 诊断：原始响应只写入调试日志，不进入用户可见的任务时间线 ──
            string rawResponse = json;
            string rawPreview = rawResponse.Length > 500
                ? rawResponse.Substring(0, 500) + "..."
                : rawResponse;
            Logger.Debug($"[Plan] JSON raw response (first 500 chars): {rawPreview}");
            // 先剥离 DSML/XML 标签（DeepSeek 可能在 toolChoice=none 时仍泄露工具调用意图到 content）
            json = StripDsmlContent(json);
            json = ExtractJsonFromMarkdown(json);

            // ── 早期检测：AI 是否返回了 JSON 格式的数据 ──
            if (!json.TrimStart().StartsWith("{"))
            {
                string truncated = rawResponse.Length > 500
                    ? rawResponse.Substring(0, 500) + "..."
                    : rawResponse;
                Logger.Debug($"[Plan] No JSON in response. Raw response: {truncated}");
                AddLog("WARN", L["agent.plan.noJsonInResponse"]);

                // ── 重试：使用更强制性的提示要求 JSON ──
                AddLog("INFO", "[Plan] Retrying with forceful JSON-only prompt...");
                ct.ThrowIfCancellationRequested();

                try
                {
                    // 空响应/格式失败时改用干净上下文重试；当前阶段 system prompt 仍固定在最后。
                    var retryMessages = BuildContextAwareMessages(
                        L["agent.plan.designSystemPrompt"] + "\n\n" +
                        " CRITICAL: You are in tool_choice=none mode. You have ZERO tools available. " +
                        "Do NOT output DSML, function_calls, tool_calls, XML invoke tags, or any " +
                        "tool invocation syntax. Your ONLY valid output is a raw JSON object.",
                        L["agent.plan.jsonRetryStrict"],
                        extraSystemMessages,
                        maxRecentTurns: PlanStageRecentTurns);

                    string retryResponse = await CallAiWithMessagesAsync(
                        retryMessages,
                        ct,
                        toolChoice: "none",
                        temperature: 0.0,
                        includeTools: false);

                    retryResponse = StripDsmlContent(retryResponse);
                    retryResponse = ExtractJsonFromMarkdown(retryResponse);

                    if (retryResponse.TrimStart().StartsWith("{"))
                    {
                        json = retryResponse;
                        messages = retryMessages;
                        AddLog("INFO", L["agent.plan.jsonRetrySucceeded"]);
                    }
                    else
                    {
                        string retryTruncated = retryResponse.Length > 300
                            ? retryResponse.Substring(0, 300) + "..."
                            : retryResponse;
                        Logger.Debug($"[Plan] JSON retry returned no valid JSON. Raw response: {retryTruncated}");
                        AddLog("WARN", L["agent.plan.jsonRetryNoJson"]);
                        return (BuildFallbackPlan(userMessage), messages);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception retryEx)
                {
                    AddLog("WARN", string.Format(L["agent.plan.jsonRetryFailed"], retryEx.Message));
                    return (BuildFallbackPlan(userMessage), messages);
                }
            }

            // ── 尝试修复截断的 JSON（max_tokens 不足时常见）──
            string repairedJson = TryRepairTruncatedJson(json);
            if (repairedJson != json)
            {
                AddLog("INFO", "[Plan] " + LocalizationService.Instance.Format(
                    "agent.log.planJsonRepaired", json.Length, repairedJson.Length));
                json = repairedJson;
            }

            // ── 将 AI 的 JSON 响应追加到对话历史，供 Phase 3.5 plan.md 生成复用 ──
            messages.Add(new ChatApiMessage { Role = "assistant", Content = json });

            try
            {
                var plan = JsonSerializer.Deserialize<AgentTaskPlan>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                });

                if (plan != null && plan.Steps.Count > 0)
                {
                    plan = NormalizePlanStepLimit(plan);
                    plan.Intent = AgentIntent.CodeChange;
                    return (plan, messages);
                }

                // JSON 解析成功但 steps 为空 → 尝试从原始文本中提取步骤
                if (plan != null && plan.Steps.Count == 0)
                {
                    AddLog("WARN", "[Plan] JSON parsed but steps array is empty. Attempting text-based step extraction...");
                    var extractedSteps = ExtractStepsFromRawAiText(rawResponse);
                    if (extractedSteps.Count > 0)
                    {
                        plan.Steps = extractedSteps;
                        plan.Title = plan.Title ?? extractedSteps[0].Title;
                        plan = NormalizePlanStepLimit(plan);
                        plan.Intent = AgentIntent.CodeChange;
                        AddLog("INFO", $"[Plan] Extracted {extractedSteps.Count} steps from raw AI text (JSON steps were empty).");
                        return (plan, messages);
                    }
                }
            }
            catch (Exception ex)
            {
                // ── 诊断日志：记录原始响应片段以便排查 ──
                string truncated = rawResponse.Length > 500
                    ? rawResponse.Substring(0, 500) + "..."
                    : rawResponse;
                var L2 = LocalizationService.Instance;
                AddLog("WARN", string.Format(L2["agent.plan.jsonParseFailed"], ex.Message));
                Logger.Debug($"[Plan] Raw response for JSON parse failure: {truncated}");

                // ── JSON 解析异常 → 尝试从原始文本中提取步骤作为最后手段 ──
                AddLog("INFO", "[Plan] JSON deserialization threw exception. Attempting text-based step extraction from raw response...");
                var fallbackSteps = ExtractStepsFromRawAiText(rawResponse);
                if (fallbackSteps.Count > 0)
                {
                    AddLog("INFO", $"[Plan] Extracted {fallbackSteps.Count} steps from raw AI text after JSON parse failure.");
                    var fallbackPlan = new AgentTaskPlan
                    {
                        Intent = AgentIntent.CodeChange,
                        Title = fallbackSteps[0].Title,
                        Steps = fallbackSteps,
                    };
                    return (NormalizePlanStepLimit(fallbackPlan), messages);
                }
            }

            // 回退：单步计划
            return (BuildFallbackPlan(userMessage), messages);
        }

        /// <summary>
        /// 将模型生成的步骤数量收敛到硬性上限以内。
        /// 合并而不是丢弃超出上限的步骤，避免遗漏待实现内容。
        /// </summary>
        internal static AgentTaskPlan NormalizePlanStepLimit(AgentTaskPlan? plan)
        {
            if (plan == null || plan.Steps.Count == 0)
                return plan ?? new AgentTaskPlan();

            if (plan.Steps.Count <= MaxPlanStepCount)
            {
                for (int i = 0; i < plan.Steps.Count; i++)
                    plan.Steps[i].Index = i + 1;
                return plan;
            }

            var keptSteps = plan.Steps.Take(MaxPlanStepCount - 1).ToList();
            var overflowSteps = plan.Steps.Skip(MaxPlanStepCount - 1).ToList();
            var overflowDescription = string.Join(
                "\n\n",
                overflowSteps.Select(step => $"#### {step.Title}\n{step.Description}"));
            overflowDescription = overflowDescription.Truncate(12000);

            keptSteps.Add(new AgentStep
            {
                Index = MaxPlanStepCount,
                Title = LocalizationService.Instance["plan.steps.remainingTitle"],
                Description = overflowDescription,
                RequiresApproval = overflowSteps.Any(step => step.RequiresApproval),
            });

            plan.Steps = keptSteps;
            NormalizePlanStepLimit(plan);
            return plan;
        }

        /// <summary>
        /// 构建 JSON 解析失败时的单步回退计划。
        /// </summary>
        private static AgentTaskPlan BuildFallbackPlan(string userMessage)
        {
            return new AgentTaskPlan
            {
                Intent = AgentIntent.CodeChange,
                Title = LocalizationService.Instance["agent.plan.executeChangesLabel"],
                Steps = new List<AgentStep>
                {
                    new AgentStep
                    {
                        Index = 1,
                        Title = LocalizationService.Instance["agent.step.analyzeAndModify"],
                        Description = userMessage,
                        RequiresApproval = false,
                    }
                },
            };
        }

        /// <summary>
        /// 构建计划创建的 user prompt（仅包含任务描述和指令，不含动态发现内容）。
        /// 发现上下文通过 extraSystemMessages 注入，保持 user message 简洁稳定以利于缓存。
        /// </summary>
        private static string BuildPlanCreationPrompt(
            string userMessage, AgentContext context)
        {
            var SB = LocalizationService.Instance;
            var sb = new StringBuilder();
            sb.AppendLine($"## {SB["plan.userTask"]}");
            sb.AppendLine(userMessage);
            sb.AppendLine();

            if (!string.IsNullOrEmpty(context.SolutionPath))
            {
                sb.AppendLine(SB["plan.creation.solutionPath"]);
                sb.AppendLine(context.SolutionPath);
                sb.AppendLine();
            }

            sb.AppendLine(SB["plan.creation.instructions"]);
            sb.AppendLine(SB["plan.creation.instruction1"]);
            sb.AppendLine(SB["plan.creation.instruction2"]);
            sb.AppendLine(SB["plan.creation.stepLimit"]);
            sb.AppendLine();
            sb.AppendLine(SB["plan.creation.instruction3"]);
            sb.AppendLine(SB["plan.creation.instruction4"]);
            sb.AppendLine();
            sb.AppendLine(SB["plan.creation.jsonFormat"]);
            sb.AppendLine("{");
            sb.AppendLine($"  \"title\": \"{SB["plan.creation.jsonExampleTitle"]}\",");
            sb.AppendLine("  \"steps\": [");
            sb.AppendLine($"    {{ \"index\": 1, \"title\": \"{SB["plan.creation.jsonExampleStepTitle"]}\", \"description\": \"{SB["plan.creation.jsonExampleStepDesc"]}\", \"requiresApproval\": false }}");
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine(SB["plan.creation.jsonOnlyHint"]);

            return sb.ToString();
        }

        /// <summary>
        /// 将计划格式化为 Markdown 展示。
        /// </summary>
        private static string FormatPlanAsMarkdown(AgentTaskPlan plan)
        {
            var L = LocalizationService.Instance;
            var sb = new StringBuilder();
            sb.AppendLine(string.Format(L["plan.format.title"], plan.Title));
            sb.AppendLine();
            sb.AppendLine(string.Format(L["plan.format.stepCount"], plan.Steps.Count));
            sb.AppendLine();

            // ── 详细步骤直接展示在对话中 ──
            for (int i = 0; i < plan.Steps.Count; i++)
            {
                var step = plan.Steps[i];
                string prefix = step.RequiresApproval ? "⚠️ " : "";
                sb.AppendLine($"{prefix} " + string.Format(L["plan.format.step"], step.Index, step.Title));

                if (!string.IsNullOrWhiteSpace(step.Description))
                {
                    // 描述过长时截断，避免对话过于冗长
                    string desc = step.Description.Length > 200
                        ? step.Description.Substring(0, 200) + "..."
                        : step.Description;
                    // 将描述转为引用格式，缩进展示
                    sb.AppendLine($"> {desc.Replace("\n", "\n> ")}");
                }
                sb.AppendLine();
            }

            sb.AppendLine("---");
            sb.AppendLine(L["plan.format.readyToExecute"]);

            return sb.ToString();
        }

        /// <summary>
        /// 从 plan.md Markdown 中提取步骤列表（备用方案：JSON 解析失败时使用）。
        /// 支持的格式：
        ///   ### 步骤 N: 标题
        ///   ### Step N: 标题
        ///   ## 步骤 N: 标题
        ///   描述文本跟在标题后的段落中。
        /// </summary>
        private static List<AgentStep> ExtractStepsFromPlanMarkdown(string markdown)
        {
            var steps = new List<AgentStep>();
            if (string.IsNullOrWhiteSpace(markdown)) return steps;

            // 匹配模式: ### 步骤 N: 标题  或  ### Step N: 标题  或  ## 步骤 N: 标题
            var stepPattern = new System.Text.RegularExpressions.Regex(
                @"^(?:#{2,3})\s*(?:步骤|Step)\s*(\d+)[：:]\s*(.+)$",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            var matches = stepPattern.Matches(markdown);
            if (matches.Count == 0)
            {
                // 尝试备用模式: **步骤 N**: 标题  或   N. 标题（编号列表）
                var altPattern = new System.Text.RegularExpressions.Regex(
                    @"(?:\*\*)?(?:步骤|Step)\s*(\d+)(?:\*\*)?[：:]\s*(.+)$",
                    System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                matches = altPattern.Matches(markdown);
            }

            if (matches.Count == 0)
            {
                // 尝试编号列表模式: 1. **标题**  或  - **步骤 1**: 标题
                var listPattern = new System.Text.RegularExpressions.Regex(
                    @"^(?:\d+\.|\-)\s*\*?\*?(?:步骤|Step)?\s*(\d+)[：:.\s]*\*?\*?\s*(.+)$",
                    System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                matches = listPattern.Matches(markdown);
            }

            for (int i = 0; i < matches.Count; i++)
            {
                var match = matches[i];
                if (!int.TryParse(match.Groups[1].Value, out int stepIndex))
                    stepIndex = i + 1;

                string title = match.Groups[2].Value.Trim();
                // 清理标题中的 markdown 格式
                title = System.Text.RegularExpressions.Regex.Replace(title, @"\*+", "").Trim();

                // 提取描述：标题行后到下一个步骤标题之间的第一个非空段落
                int matchEnd = match.Index + match.Length;
                int nextMatchStart = (i + 1 < matches.Count) ? matches[i + 1].Index : markdown.Length;
                string section = markdown.Substring(matchEnd, nextMatchStart - matchEnd);

                // 取第一个非空行作为描述（跳过空行和 markdown 格式符号）
                var descLines = section.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0 && !l.StartsWith("#") && !l.StartsWith("```") && !l.StartsWith("---"))
                    .Take(3)
                    .ToList();

                string description = descLines.Count > 0
                    ? string.Join(" ", descLines)
                    : title;

                // 判断是否需要审批（标题或描述中包含特定关键词）
                bool requiresApproval = title.Contains("权限")
                    || description.Contains("需要确认") || description.Contains("需要审批")
                    || description.Contains("权限") || description.Contains("terminal")
                    || description.Contains("Terminal");

                steps.Add(new AgentStep
                {
                    Index = stepIndex,
                    Title = title,
                    Description = description.Truncate(500),
                    RequiresApproval = requiresApproval,
                });
            }

            // 重新编号确保连续
            for (int i = 0; i < steps.Count; i++)
                steps[i].Index = i + 1;

            return steps;
        }

        /// <summary>
        /// 从 AI 原始文本响应中提取步骤（JSON 解析失败时的兜底方案）。
        /// 支持的格式比 ExtractStepsFromPlanMarkdown 更宽松：
        ///   - "Step 1: ..." 或 "步骤 1: ..."（不要求 Markdown 标题）
        ///   - 编号列表 "1. ..." "2. ..."
        ///   - 破折号列表 "- ..."
        ///   - "### Step N" 或 "## 步骤 N"（Markdown 格式，委托给 ExtractStepsFromPlanMarkdown）
        /// </summary>
        /// <param name="rawText">AI 原始响应文本（含可能的 DSML/XML 污染）</param>
        /// <returns>提取的步骤列表</returns>
        private static List<AgentStep> ExtractStepsFromRawAiText(string rawText)
        {
            var steps = new List<AgentStep>();
            if (string.IsNullOrWhiteSpace(rawText)) return steps;

            // 先尝试用已有的 Markdown 步骤提取器
            steps = ExtractStepsFromPlanMarkdown(rawText);
            if (steps.Count > 0) return steps;

            // ── 宽松模式 1: "Step N: Title" 或 "步骤 N: Title"（纯文本）──
            var stepLinePattern = new System.Text.RegularExpressions.Regex(
                @"(?:步骤|Step)\s*(\d+)[：:]\s*(.+)$",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            var matches = stepLinePattern.Matches(rawText);
            if (matches.Count > 0)
            {
                for (int i = 0; i < matches.Count; i++)
                {
                    var m = matches[i];
                    if (!int.TryParse(m.Groups[1].Value, out int idx))
                        idx = i + 1;
                    string title = m.Groups[2].Value.Trim();
                    title = System.Text.RegularExpressions.Regex.Replace(title, @"[\*\#]+", "").Trim();
                    if (title.Length < 3) continue;

                    steps.Add(new AgentStep
                    {
                        Index = idx,
                        Title = title,
                        Description = title,
                        RequiresApproval = false,
                    });
                }
            }

            // ── 宽松模式 2: 编号列表 "N. Title" ──
            if (steps.Count == 0)
            {
                var numberedPattern = new System.Text.RegularExpressions.Regex(
                    @"^(\d+)[\.\)、]\s*(.+)$",
                    System.Text.RegularExpressions.RegexOptions.Multiline);

                matches = numberedPattern.Matches(rawText);
                // 至少需要 2 个匹配才算有效步骤列表
                if (matches.Count >= 2)
                {
                    for (int i = 0; i < matches.Count; i++)
                    {
                        var m = matches[i];
                        if (!int.TryParse(m.Groups[1].Value, out int idx))
                            idx = i + 1;
                        string title = m.Groups[2].Value.Trim();
                        title = System.Text.RegularExpressions.Regex.Replace(title, @"[\*\#]+", "").Trim();
                        if (title.Length < 5) continue;

                        steps.Add(new AgentStep
                        {
                            Index = idx,
                            Title = title,
                            Description = title,
                            RequiresApproval = false,
                        });
                    }
                }
            }

            // ── 宽松模式 3: 破折号列表 "- Title"（至少 2 个）──
            if (steps.Count == 0)
            {
                var dashPattern = new System.Text.RegularExpressions.Regex(
                    @"^[\-\*]\s+(.+)$",
                    System.Text.RegularExpressions.RegexOptions.Multiline);

                matches = dashPattern.Matches(rawText);
                if (matches.Count >= 2)
                {
                    for (int i = 0; i < matches.Count; i++)
                    {
                        string title = matches[i].Groups[1].Value.Trim();
                        title = System.Text.RegularExpressions.Regex.Replace(title, @"[\*\#]+", "").Trim();
                        if (title.Length < 5) continue;

                        steps.Add(new AgentStep
                        {
                            Index = i + 1,
                            Title = title,
                            Description = title,
                            RequiresApproval = false,
                        });
                    }
                }
            }

            // 重新编号确保连续
            for (int i = 0; i < steps.Count; i++)
                steps[i].Index = i + 1;

            return steps;
        }

        /// <summary>
        /// 使用 AI 将 JSON 计划展开为详细的 Markdown 计划文档（plan.md）。
        /// 包含：要实现的功能、实现方案、详细步骤、涉及文件、类/接口/方法设计、依赖关系、验证步骤。
        /// </summary>
        private async Task<string> GenerateDetailedPlanMarkdownAsync(
            string userMessage, string discoveryContext, string alignmentSummary,
            AgentTaskPlan plan, AgentContext context)
        {
            var ct = context.CancellationToken;
            var L = LocalizationService.Instance;

            // 先将现有计划步骤序列化为 JSON 供 AI 参考
            string planJson = JsonSerializer.Serialize(plan, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                WriteIndented = true,
            });

            var extraSystemMessages = new List<ChatApiMessage>();
            if (!string.IsNullOrWhiteSpace(discoveryContext))
            {
                extraSystemMessages.Add(new ChatApiMessage
                {
                    Role = "system",
                    Content = L["plan.md.codebaseFindings"] + "\n\n" + discoveryContext
                });
            }
            if (!string.IsNullOrWhiteSpace(alignmentSummary))
            {
                extraSystemMessages.Add(new ChatApiMessage
                {
                    Role = "system",
                    Content = L["plan.md.alignmentDecisions"] + "\n\n" + alignmentSummary
                });
            }
            extraSystemMessages.Add(new ChatApiMessage
            {
                Role = "system",
                Content = L["plan.md.jsonPlan"] + "\n```json\n" + planJson + "\n```"
            });

            // ── 用户消息保持简洁 ──
            var prompt = new StringBuilder();
            prompt.AppendLine(L["plan.md.userTask"]);
            prompt.AppendLine(userMessage);
            prompt.AppendLine();
            prompt.AppendLine(L["plan.md.instructions"]);
            prompt.AppendLine(L["plan.md.generatePrompt"]);
            prompt.AppendLine(L["plan.md.mustContainSections"]);
            prompt.AppendLine();
            prompt.AppendLine(L["plan.md.section1Title"]);
            prompt.AppendLine(L["plan.md.section1Desc"]);
            prompt.AppendLine();
            prompt.AppendLine(L["plan.md.section2Title"]);
            prompt.AppendLine(L["plan.md.section2Desc1"]);
            prompt.AppendLine(L["plan.md.section2Desc2"]);
            prompt.AppendLine();
            prompt.AppendLine(L["plan.md.section3Title"]);
            prompt.AppendLine(L["plan.md.section3Intro"]);
            prompt.AppendLine(L["plan.md.section3Goal"]);
            prompt.AppendLine(L["plan.md.section3Files"]);
            prompt.AppendLine(L["plan.md.section3Design"]);
            prompt.AppendLine(L["plan.md.section3Methods"]);
            prompt.AppendLine();
            prompt.AppendLine(L["agent.panel.fileChangeSummary"]);
            prompt.AppendLine(L["plan.md.section4Desc"]);
            prompt.AppendLine();
            prompt.AppendLine(L["agent.panel.dependencies"]);
            prompt.AppendLine(L["plan.md.section5Desc1"]);
            prompt.AppendLine(L["plan.md.section5Desc2"]);
            prompt.AppendLine();
            prompt.AppendLine(L["agent.panel.verification"]);
            prompt.AppendLine(L["plan.md.section6Desc"]);
            prompt.AppendLine();
            prompt.AppendLine(L["plan.md.notes"]);
            prompt.AppendLine(L["plan.md.note1"]);
            prompt.AppendLine(L["plan.md.note2"]);
            prompt.AppendLine(L["plan.md.note3"]);
            prompt.AppendLine(L["plan.md.note4"]);

            string markdownPrompt = prompt.ToString();
            PersistStagePrompt(context, markdownPrompt);

            var mdMessages = BuildContextAwareMessages(
                L["agent.plan.markdownSystemPrompt"],
                markdownPrompt,
                extraSystemMessages,
                maxRecentTurns: PlanStageRecentTurns);

            AddLog("INFO", L["agent.log.planGeneratingMd"]);
            string markdown = await CallAiWithToolLoopAsync(
                mdMessages,
                context.SolutionPath,
                ct,
                toolWhitelist: CreateReadOnlyTextPhaseToolWhitelist(),
                toolChoiceOverride: "auto",
                noToolsReminderAfterFirstToolRound: L["agent.plan.noMoreToolsAfterToolRound"]);
            AddLog("INFO", L["agent.log.planMdGenerated"]);

            // ── 后处理：剥离 DSML/工具调用泄露 ──
            // DeepSeek 即使在 toolChoice=none 时也可能将工具调用意图泄露到 content 字段，
            // 导致 plan.md 内容被 DSML/XML 标签污染。此处先剥离再检测。
            string rawMarkdown = markdown;
            markdown = StripDsmlContent(markdown);
            markdown = markdown.Trim();

            // ── 检测空内容：剥离 DSML 后内容过短 → AI 返回了工具调用而非计划文档 ──
            if (markdown.Length < 200)
            {
                string rawPreview = rawMarkdown.Length > 500
                    ? rawMarkdown.Substring(0, 500) + "..."
                    : rawMarkdown;
                AddLog("WARN", $"[Plan] plan.md content is too short after DSML stripping ({markdown.Length} chars). Raw preview: {rawPreview}");
                AddLog("INFO", "[Plan] Retrying plan.md generation with stricter anti-tool-call prompt...");

                ct.ThrowIfCancellationRequested();
                try
                {
                    // 空响应/格式失败时改用干净上下文重试；当前阶段 system prompt 仍固定在最后。
                    var retryMdMessages = BuildContextAwareMessages(
                        L["agent.plan.markdownSystemPrompt"] + "\n\n" +
                        " CRITICAL: You are in tool_choice=none mode. You have NO tools available. " +
                        "Do NOT output any function calls, DSML tags, XML tags, tool invocations, " +
                        "or code blocks that look like tool usage. Output ONLY the implementation plan " +
                        "in clean Markdown format as instructed below.",
                        " RETRY: Your previous response contained tool call syntax instead of a plan document. " +
                        "Re-read the instructions and output ONLY a clean Markdown implementation plan. " +
                        "No DSML, no XML, no tool calls, no function invocations — just the plan document.",
                        extraSystemMessages,
                        maxRecentTurns: PlanStageRecentTurns);

                    string retryMd = await CallAiWithMessagesAsync(
                        retryMdMessages,
                        ct,
                        toolChoice: "none",
                        includeTools: false);

                    retryMd = StripDsmlContent(retryMd);
                    retryMd = retryMd.Trim();

                    if (retryMd.Length >= 200)
                    {
                        markdown = retryMd;
                        AddLog("INFO", $"[Plan] plan.md retry succeeded ({markdown.Length} chars).");
                    }
                    else
                    {
                        AddLog("WARN", $"[Plan] plan.md retry also returned short content ({retryMd.Length} chars). Using best available.");
                        markdown = retryMd.Length > markdown.Length ? retryMd : markdown;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception retryEx)
                {
                    AddLog("WARN", $"[Plan] plan.md retry failed: {retryEx.Message}. Using original ({markdown.Length} chars).");
                }
            }

            if (markdown.Length < 200)
            {
                markdown = BuildFallbackPlanMarkdown(userMessage, discoveryContext, alignmentSummary, plan);
                AddLog("WARN", $"[Plan] AI plan.md generation failed; using deterministic fallback Markdown ({markdown.Length} chars).");
            }

            // 如果 AI 返回了代码块包裹的内容，去掉包裹
            if (markdown.StartsWith("```markdown") || markdown.StartsWith("```md"))
            {
                int start = markdown.IndexOf('\n') + 1;
                int end = markdown.LastIndexOf("```");
                if (end > start)
                    markdown = markdown.Substring(start, end - start).Trim();
            }
            else if (markdown.StartsWith("```") && markdown.EndsWith("```"))
            {
                markdown = markdown.Substring(3, markdown.Length - 6).Trim();
            }

            return markdown;
        }

        private static string BuildFallbackPlanMarkdown(
            string userMessage, string discoveryContext, string alignmentSummary, AgentTaskPlan plan)
        {
            var L = LocalizationService.Instance;
            var sb = new StringBuilder();

            sb.AppendLine(L["plan.md.userTask"]);
            sb.AppendLine(userMessage);
            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(alignmentSummary))
            {
                sb.AppendLine(L["plan.md.alignmentDecisions"]);
                sb.AppendLine(alignmentSummary.Truncate(12000));
                sb.AppendLine();
            }

            sb.AppendLine(FormatPlanAsMarkdown(plan));

            if (!string.IsNullOrWhiteSpace(discoveryContext))
            {
                sb.AppendLine();
                sb.AppendLine(L["plan.md.codebaseFindings"]);
                sb.AppendLine(discoveryContext.Truncate(20000));
            }

            return sb.ToString().Trim();
        }

        /// <summary>
        /// 调整模式：在既有计划上做增量修订，只产出一份「步骤补丁 + plan.md 章节替换」。
        /// <para>
        /// 与四阶段全量重跑的区别：不执行发现/对齐/设计，只在一次模型调用内基于
        /// 原计划 JSON、原 plan.md 正文与用户调整指令产出差异；可直接调用只读工具
        /// 做定向核对，工具轮数不额外设限，仅受框架全局安全上限约束。
        /// </para>
        /// </summary>
        /// <param name="context">携带 ExistingPlan / ExistingPlanMarkdown / CurrentUserContent 的上下文。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>
        /// 成功时返回带新计划的移交结果；解析失败或合并后无任何变更时，
        /// 返回原计划对应的移交结果且不写盘，保证原计划与原 plan.md 不被清空。
        /// </returns>
        private async Task<AgentResult> ExecuteAdjustmentAsync(AgentContext context, CancellationToken ct)
        {
            var L = LocalizationService.Instance;
            var result = new AgentResult { Success = true };

            // 以原计划为合并基线；缺失时退化为仅修改文档
            var plan = context.ExistingPlan;
            string originalMarkdown = context.ExistingPlanMarkdown ?? string.Empty;

            string adjustmentPrompt = BuildPlanAdjustmentPrompt(context);

            var messages = BuildContextAwareMessages(
                L["agent.plan.adjustmentSystemPrompt"],
                adjustmentPrompt,
                maxRecentTurns: 0);

            AddLog("INFO", L["agent.log.planAdjustStarted"]);

            int appliedSteps = 0;
            int appliedEdits = 0;
            string updatedMarkdown = originalMarkdown;

            try
            {
                string response = await CallAiWithToolLoopAsync(
                    messages,
                    context.SolutionPath,
                    ct,
                    // 调整模式不委派子代理（runSubagent）：只允许直接调用只读工具做定向核对，
                    // 避免为了改一处计划又触发一整个探索流程；这里不限制工具轮数，
                    // 仅由框架全局安全上限兜底，保证核对充分而不至于无限循环。
                    toolWhitelist: CreateReadOnlyFinalTaskToolWhitelist(),
                    temperature: 0.0,
                    toolChoiceOverride: "auto",
                    noToolsReminderAfterFirstToolRound: L["agent.plan.noMoreToolsAfterToolRound"]);

                string json = ExtractJsonFromMarkdown(StripDsmlContent(response));
                if (!json.TrimStart().StartsWith("{"))
                {
                    AddLog("WARN", L["agent.plan.adjustmentParseFailed"]);
                    return BuildAdjustmentHandoffResult(result, plan);
                }

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (plan != null
                    && root.TryGetProperty("steps", out var stepsElement)
                    && stepsElement.ValueKind == JsonValueKind.Array)
                {
                    appliedSteps = ApplyStepPatches(plan, stepsElement);
                }

                if (root.TryGetProperty("markdownEdits", out var editsElement)
                    && editsElement.ValueKind == JsonValueKind.Array)
                {
                    updatedMarkdown = ApplyMarkdownEdits(originalMarkdown, editsElement, out appliedEdits);
                }

                // ── 兑底：只有在所有章节锚点都没命中时才采用模型给的整篇文档 ──
                //   不把它当成优先路径：一旦整篇覆盖，用户在 plan.md 里手工补充的内容会被整段冲掉。
                //   内容与原文档相同时也视为未变更，避开“白复制一遍”的假变更。
                if (appliedEdits == 0
                    && root.TryGetProperty("fullMarkdown", out var fullElement)
                    && fullElement.ValueKind == JsonValueKind.String)
                {
                    string? fullMarkdown = fullElement.GetString();
                    if (ShouldUseFullMarkdownFallback(appliedEdits, fullMarkdown, originalMarkdown))
                    {
                        updatedMarkdown = fullMarkdown!;
                        appliedEdits = 1;
                        Logger.Warn("[Plan] 调整模式的章节锚点全部未命中，改用 fullMarkdown 兑底");
                        AddLog("WARN", L["agent.plan.adjustmentFullMarkdownFallback"]);
                    }
                }
            }
            catch (Exception ex)
            {
                // 解析/合并失败必须保留原计划与原 plan.md：不写盘、不替换面板
                Logger.Warn($"[Plan] 调整模式处理失败: {ex.Message}");
                AddLog("WARN", L["agent.plan.adjustmentParseFailed"]);
                return BuildAdjustmentHandoffResult(result, plan);
            }

            if (appliedSteps == 0 && appliedEdits == 0)
            {
                AddLog("INFO", L["agent.plan.adjustmentNoChange"]);
                result.Content = L["agent.plan.adjustmentNoChange"];
                return BuildAdjustmentHandoffResult(result, plan);
            }

            if (plan != null && appliedEdits > 0 && !string.IsNullOrWhiteSpace(updatedMarkdown))
            {
                string planFilePath = await SavePlanMarkdownAsync(updatedMarkdown, context);
                plan.PlanFilePath = planFilePath;
                context.PlanFilePath = planFilePath;
            }

            if (plan != null)
            {
                plan.Source = PlanSource.PlanAgent;
                result.Plan = plan;
                result.Content = FormatPlanAsMarkdown(plan);

                // 步骤变了但文档没跟上：任务面板与 plan.md 会不一致。
                // 必须明确告知用户，否则他会以为计划书也已同步。
                if (appliedSteps > 0 && appliedEdits == 0)
                {
                    string notSynced = string.Format(L["agent.plan.adjustmentMarkdownNotSynced"], appliedSteps);
                    AddLog("WARN", notSynced);
                    result.Content += "\n\n" + notSynced;
                }
            }
            else
            {
                result.Content = L["agent.plan.adjustmentNoChange"];
            }

            AddLog("INFO", string.Format(L["agent.plan.adjustmentApplied"], appliedSteps, appliedEdits));
            return BuildAdjustmentHandoffResult(result, plan);
        }

        /// <summary>
        /// 构建调整模式的 user 提示：原计划 JSON、原 plan.md 正文、用户调整要求。
        /// <para>
        /// 内容与四阶段提示完全独立：四阶段提示都是「从零设计」口径，
        /// 直接复用会把模型推回「重新发现 → 重新设计」的全量重跑路径。
        /// </para>
        /// </summary>
        /// <param name="context">提供 ExistingPlan / ExistingPlanMarkdown / CurrentUserContent。</param>
        /// <returns>完整提示文本。</returns>
        internal static string BuildPlanAdjustmentPrompt(AgentContext context)
        {
            var L = LocalizationService.Instance;
            var builder = new StringBuilder();

            builder.AppendLine(L["agent.plan.adjustmentUserHeader"]);
            builder.AppendLine();

            if (context.ExistingPlan != null)
            {
                builder.AppendLine(L["agent.plan.adjustmentOriginalPlan"]);
                builder.AppendLine(JsonSerializer.Serialize(context.ExistingPlan, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    // 保留中文字面量：默认编码器会把中文转成 \uXXXX，
                    // 既让模型多读一遍转义序列，也让差异对比难以肉眼核对。
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }));
                builder.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(context.ExistingPlanMarkdown))
            {
                builder.AppendLine(L["agent.plan.adjustmentOriginalMarkdown"]);
                builder.AppendLine(context.ExistingPlanMarkdown);
                builder.AppendLine();
            }

            // 已确认的探索结论：只在有值时出现，用于避免模型为核对同一批代码再跑一遍工具
            if (!string.IsNullOrWhiteSpace(context.ExploredFindings))
            {
                builder.AppendLine(L["agent.plan.adjustmentFindings"]);
                builder.AppendLine();
                builder.AppendLine(context.ExploredFindings);
                builder.AppendLine();
            }

            builder.AppendLine(L["agent.plan.adjustmentUserRequest"]);
            builder.AppendLine(context.CurrentUserContent ?? string.Empty);

            return builder.ToString();
        }

        /// <summary>
        /// 给调整结果挂上「建议执行计划」的移交；无有效计划时不挂，避免空计划进入执行链路。
        /// </summary>
        /// <param name="result">已填充内容的结果对象。</param>
        /// <param name="plan">合并后的计划；为空或没有步骤时不设 Handoff。</param>
        /// <returns>同一个结果对象。</returns>
        private static AgentResult BuildAdjustmentHandoffResult(AgentResult result, AgentTaskPlan? plan)
        {
            var L = LocalizationService.Instance;
            if (plan == null || plan.Steps.Count == 0)
                return result;

            result.Handoff = new AgentHandoff
            {
                Label = L["plan.handoff.label"],
                TargetAgent = AgentType.Edit,
                Prompt = string.Format(L["plan.handoff.promptWithPlan"], plan.Title, plan.Steps.Count),
                AutoSend = false,
                ShowContinueOn = true,
            };
            return result;
        }

        /// <summary>
        /// 以原计划为基础应用步骤补丁。已执行步骤锁定：对其 update/remove 请求降级为保留原样。
        /// </summary>
        /// <param name="plan">原计划，就地修改。</param>
        /// <param name="patches">模型返回的 steps 数组。</param>
        /// <returns>实际产生变更的步骤数。</returns>
        internal int ApplyStepPatches(AgentTaskPlan plan, JsonElement patches)
        {
            var L = LocalizationService.Instance;
            int applied = 0;

            foreach (var patch in patches.EnumerateArray())
            {
                if (patch.ValueKind != JsonValueKind.Object) continue;

                string op = patch.TryGetProperty("op", out var opElement)
                    ? (opElement.GetString() ?? "keep")
                    : "keep";
                string? stepId = patch.TryGetProperty("stepId", out var idElement)
                    ? idElement.GetString()
                    : null;
                string? title = patch.TryGetProperty("title", out var titleElement)
                    ? titleElement.GetString()
                    : null;
                string? description = patch.TryGetProperty("description", out var descElement)
                    ? descElement.GetString()
                    : null;

                if (string.Equals(op, "add", StringComparison.OrdinalIgnoreCase))
                {
                    plan.Steps.Add(new AgentStep
                    {
                        Index = plan.Steps.Count + 1,
                        Title = string.IsNullOrWhiteSpace(title) ? L["agent.plan.adjustmentNoChange"] : title!,
                        Description = string.IsNullOrWhiteSpace(description) ? (title ?? string.Empty) : description!,
                    });
                    applied++;
                    continue;
                }

                var target = plan.Steps.FirstOrDefault(s => string.Equals(s.StepId, stepId, StringComparison.Ordinal));
                if (target == null) continue;

                // 锁定规则：已开始或已结束的步骤不参与增删改，避免推翻已完成的执行结果
                if (target.Status != AgentStepStatus.Pending)
                {
                    if (string.Equals(op, "update", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(op, "remove", StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Warn($"[Plan] 调整请求被锁定规则拒绝: {op} {target.StepId} ({target.Status})");
                        AddLog("WARN", string.Format(L["agent.plan.adjustmentStepLocked"], target.Title));
                    }
                    continue;
                }

                if (string.Equals(op, "remove", StringComparison.OrdinalIgnoreCase))
                {
                    plan.Steps.Remove(target);
                    applied++;
                }
                else if (string.Equals(op, "update", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(title)) target.Title = title!;
                    if (!string.IsNullOrWhiteSpace(description)) target.Description = description!;
                    applied++;
                }
            }

            if (applied > 0)
            {
                // 结构变化必须递增修订号：否则 UI 侧的 _renderedPlanRevisions 仍等于旧值，
                // 增量路径会误判「无变化」而不补出新步骤节点。
                plan.StructureRevision++;

                var normalized = NormalizePlanStepLimit(plan);
                if (!ReferenceEquals(normalized, plan))
                    plan.Steps = normalized.Steps;
            }

            return applied;
        }

        /// <summary>
        /// 判断是否应当启用 fullMarkdown 兑底。
        /// <para>
        /// 只在「章节编辑全部未命中」且「兑底内容与原文档确实不同」时成立：
        /// 前者避免无谓的整篇覆盖（冲掉用户手工补充的内容），后避免把相同内容当作一次变更。
        /// </para>
        /// </summary>
        /// <param name="appliedEdits">已生效的章节替换数量。</param>
        /// <param name="fullMarkdown">模型提供的整篇文档兑底，可为空。</param>
        /// <param name="originalMarkdown">原文档正文。</param>
        /// <returns>应启用兑底时返回 true。</returns>
        internal static bool ShouldUseFullMarkdownFallback(
            int appliedEdits, string? fullMarkdown, string originalMarkdown)
        {
            if (appliedEdits > 0) return false;
            if (string.IsNullOrWhiteSpace(fullMarkdown)) return false;

            return !string.Equals(
                fullMarkdown!.Trim(),
                (originalMarkdown ?? string.Empty).Trim(),
                StringComparison.Ordinal);
        }

        /// <summary>
        /// 对原 plan.md 应用章节级替换：按 anchor 定位标题行，替换到下一个同级标题之前。
        /// 锚点不存在时跳过该条，绝不整篇覆盖。
        /// </summary>
        /// <param name="original">原文档正文。</param>
        /// <param name="edits">模型返回的 markdownEdits 数组。</param>
        /// <param name="appliedCount">输出：实际生效的替换数量。</param>
        /// <returns>替换后的文档；无生效替换时原样返回。</returns>
        internal static string ApplyMarkdownEdits(string original, JsonElement edits, out int appliedCount)
        {
            appliedCount = 0;
            if (string.IsNullOrWhiteSpace(original)) return original;

            string document = original;

            foreach (var edit in edits.EnumerateArray())
            {
                if (edit.ValueKind != JsonValueKind.Object) continue;

                string? anchor = edit.TryGetProperty("anchor", out var anchorElement)
                    ? anchorElement.GetString()
                    : null;
                string? replaceWith = edit.TryGetProperty("replaceWith", out var replaceElement)
                    ? replaceElement.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(anchor) || replaceWith == null) continue;

                int anchorIndex = document.IndexOf(anchor!.Trim(), StringComparison.Ordinal);
                if (anchorIndex < 0)
                {
                    Logger.Warn($"[Plan] 调整模式的文档锚点未找到，已跳过: {anchor}");
                    continue;
                }

                int sectionStart = document.LastIndexOf('\n', Math.Max(0, anchorIndex - 1)) + 1;
                int nextSection = FindNextSectionStart(document, anchorIndex + anchor.Length);

                string prefix = document.Substring(0, sectionStart);
                string suffix = nextSection >= 0 ? document.Substring(nextSection) : string.Empty;
                document = prefix + replaceWith.TrimEnd() + "\n\n" + suffix;
                appliedCount++;
            }

            return document;
        }

        /// <summary>
        /// 自指定位置向后查找下一个二级标题的行首偏移，用于界定章节替换范围。
        /// </summary>
        /// <param name="document">文档正文。</param>
        /// <param name="fromIndex">起始查找位置。</param>
        /// <returns>下一个二级标题的行首索引；不存在时返回 -1，表示替换到文档末尾。</returns>
        internal static int FindNextSectionStart(string document, int fromIndex)
        {
            if (fromIndex >= document.Length) return -1;

            int lineStart = document.IndexOf('\n', fromIndex);
            while (lineStart >= 0 && lineStart + 2 < document.Length)
            {
                int candidate = lineStart + 1;
                if (document[candidate] == '#' && document[candidate + 1] == '#')
                    return candidate;

                lineStart = document.IndexOf('\n', candidate);
            }

            return -1;
        }

        /// <summary>
        /// 将详细计划 Markdown 保存到磁盘。
        /// 存储到 %LocalAppData%\DeepSeekVS\plans\{solution_hash}\plan.md，
        /// 同一解决方案的计划可重复覆盖使用。
        /// </summary>
        /// <param name="markdown">计划文档正文。</param>
        /// <param name="context">提供解决方案路径，用于计算落盘子目录。</param>
        /// <returns>保存的文件绝对路径</returns>
        private static async Task<string> SavePlanMarkdownAsync(string markdown, AgentContext context)
        {
            // 基础目录/子目录规则统一由 StoragePaths 提供（与会话、输入历史保持同一套指纹）。
            string subDir = StoragePaths.PlanDirectory(context.SolutionPath);
            Directory.CreateDirectory(subDir);

            // 文件名：固定为 plan.md（每次覆盖，同一方案可重复使用）
            string filePath = Path.Combine(subDir, "plan.md");

            // 写入文件头
            var L = LocalizationService.Instance;
            var sb = new StringBuilder();
            sb.AppendLine(L["plan.md.savedTitle"]);
            sb.AppendLine();
            sb.AppendLine(string.Format(L["plan.md.savedGeneratedAt"], DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
            sb.AppendLine(string.Format(L["plan.md.savedSolution"], context.SolutionPath ?? L["plan.md.noSolution"]));
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine(markdown);

            string fullContent = sb.ToString();
            await Task.Run(() => File.WriteAllText(filePath, fullContent, Encoding.UTF8));

            return filePath;
        }

        #endregion

        #region IDisposable

        public override void Dispose()
        {
            _exploreAgent?.Dispose();
            base.Dispose();
        }

        #endregion
    }
}
