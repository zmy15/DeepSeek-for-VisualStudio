using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.EditTools;
using DeepSeek_v4_for_VisualStudio.Settings;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Services.Agents
{
    /// <summary>
    /// Edit Agent — 代码修改执行代理。
    /// 
    /// 职责：
    /// - 按计划逐步执行代码修改
    /// - 通过原生编辑工具直接修改项目文件
    /// - 支持构建/运行验证步骤
    /// - 请求用户权限确认
    /// - 追踪文件变更
    /// 
    /// 文件修改后再次编辑前强制重新读取。
    /// </summary>
    public partial class EditAgent : BaseAgent
    {
        private CancellationTokenSource? _agentCts;
        private ExploreAgent? _exploreAgent;

        // ── 累积展示用推理/思考内容（跨步骤收集，仅供 UI 思考面板）──
        private string? _accumulatedReasoning;

        // ── 用户原始消息（用于检测跳过构建的意图）──
        private string? _lastUserMessage;

        // ── 最近一次构建结果（随 Handoff 交给 Build Agent，避免重复构建）──
        private string? _lastDirectBuildResult;

        // ── 本轮是否实际调用过构建，以及最后一次构建是否成功 ──
        private bool _didAttemptBuild;
        private bool? _lastBuildSucceeded;

        // ── 本轮是否实际调用过测试，以及最后一次测试运行的结果 ──
        // 验证优先级：有可运行的测试项目时先跑 run_tests，跑不过才回退 build_solution。
        private bool _didAttemptTests;
        private bool? _lastTestsPassed;
        private string? _lastDirectTestResult;

        // ── 步骤构建/测试许可的模型判定结果（键为 AgentStep.Index）──
        // null 表示尚未判定或已置为失效；此时 ResolveBuildPermission 回退到
        // IsBuildAllowedForStep 的关键词规则，保证任何情况下都能拿到确定的布尔值。
        private Dictionary<int, bool>? _buildPermissionByStepIndex;

        /// <summary>
        /// 计划步骤数上限：主循环与 update_task_progress 的新增操作共用同一上限，
        /// 防止模型无限追加步骤导致任务不收敛。
        /// </summary>
        private const int MaxPlanSteps = 50;

        // ── 本轮计划开始时刻（UTC）──
        // 用于判定"某步骤的目标文件是否在本轮被前序步骤修改过"：
        // 只有最后写入时间晚于该时刻的文件才算"本轮改的"，避免把上一轮残留的
        // plan.ChangedFiles 误判为"前序步骤已代劳"。
        private DateTime _planStartedUtc;

        // ── 是否已注入过全量步骤清单（每个计划只注入一次）──
        // 步骤提示只承载当前步骤，模型看不到后续步骤标题与 stepId；
        // 首个执行步骤补一条独立 user 消息，之后不再重复，避免历史膨胀与前缀缓存失效。
        private bool _planStepsOverviewInjected;
        private bool _planPreambleInjected;

        // ── Agent 多步编辑 Workspace ──
        private Editing.StagedEditWorkspace? _stagedWorkspace;

        // 本轮是否已初始化 Workspace：多步计划会复用同一 Workspace 累积改动，
        // 只在首个步骤清空残留，避免后续步骤把前面步骤的待处理改动清掉。
        private bool _reviewWorkspaceStarted;

        /// <summary>
        /// ExploreAgent 引用，由 AgentFactory 注入。
        /// 用于在执行代码修改前智能发现相关文件。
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

        /// <summary>当前正在执行的任务计划</summary>
        public AgentTaskPlan? CurrentPlan { get; set; }

        /// <summary>计划/步骤状态变更事件（UI 订阅）</summary>
        public event Action<AgentTaskPlan>? PlanUpdated;

        public EditAgent(IChatCompletionProvider apiService) : base(apiService, AgentType.Edit) { }

        #region Agent Definition

        /// <summary>
        /// Edit Agent 统一步骤工具集。
        /// 所有步骤都使用同一工具循环，由模型根据步骤要求选择读取、编辑、终端、构建或 Git 工具。
        /// request_handoff 由系统统一决策，不暴露给步骤工具循环。
        /// 可见性为 internal：白名单拦截提示需要反查「该工具在哪个 Agent 可用」，
        /// 见 <see cref="BaseAgent.DescribeToolAvailability"/>。
        /// </summary>
        internal static readonly string[] StepTools = new[]
        {
            // 读取与探索工具
            "read_file",
            "web_search",
            "fetch_webpage",
            "capture_window",
            "capture_webpage",
            "file_search",
            "grep_search",
            "symbol_search",
            "get_file_symbols",
            "list_dir",
            "get_errors",
            "get_current_time",
            "runSubagent",
            // 终端、构建与 Git
            "build_solution",
            "run_tests",
            "run_in_terminal",
            "get_terminal_output",
            "git",
            // 编辑工具
            "replace_string_in_file",
            "multi_replace_string_in_file",
            "create_file",
            "delete_file",
            "apply_patch",
            "create_directory",
            // 任务面板进度同步（Edit 专属）
            "update_task_progress",
            // 记忆与用户交互
            "memory",
            "VisualStudio_askQuestions",
        };

        /// <summary>
        /// 允许在「模型被拒后仍坚持调用」时一次性放行的验证工具。
        /// <para>
        /// 用途：阶段级白名单会按步骤条件移除 build_solution / run_tests，
        /// 但模型有时坚持「不验证就没法继续」，反复重试直到撞满连续拒绝阈值。
        /// 这份集合给它一个受控出口：第二次坚持时放行一次。
        /// </para>
        /// <para>
        /// 仅在用户未明确要求跳过构建时启用（见 <see cref="UserPromptSaysSkipBuild"/>）。
        /// </para>
        /// </summary>
        private static readonly string[] EditBuildEscapeTools = { "build_solution", "run_tests" };

        protected override AgentDefinition CreateDefinition(AgentType agentType)
        {
            return new AgentDefinition
            {
                Type = AgentType.Edit,
                Name = "Edit",
                AllowedTools = new List<string>(StepTools),
                SystemPrompt = BuildSystemPrompt(),
            };
        }

        /// <summary>
        /// 构建 Edit Agent 专属系统提示词。
        /// 
        /// 说明：编辑类工具的选择与幂等性细则、Git 验证优先级、Handoff Git 状态信任等
        /// 均已下沉到对应工具的 description（见 tool.apply_patch.desc、
        /// tool.replace_string_in_file.desc、tool.git.desc 等），
        /// 这里只保留角色定义、构建信任与工具执行约束。
        /// </summary>
        private static string BuildSystemPrompt()
        {
            return AiPrompts.EditSystemPromptFragment
                + LocalizationService.Instance["agent.edit.mcpSystemPrompt"]
                + LocalizationService.Instance["system.agent.editBuildTrustRule"]
                + LocalizationService.Instance["system.agent.editPhaseToolOverride"]
                + AiPrompts.AgentConclusionStopRule
                + LocalizationService.Instance["agent.handoff.planExploredFindingsRule"]
                + LocalizationService.Instance["system.agent.editTaskProgressRule"];
        }

        #endregion

        #region Execute

        /// <summary>
        /// Edit Agent 执行入口。
        /// 接收计划并逐步执行代码修改。
        /// </summary>
        public override async Task<AgentResult> ExecuteAsync(string userMessage, AgentContext context)
        {
            // ── 清空上次执行的日志、推理内容和移交状态 ──
            _logs.Clear();
            _accumulatedReasoning = null;
            PendingHandoffRequest = null;
            _lastUserMessage = userMessage;
            _lastDirectBuildResult = null;
            _didAttemptBuild = false;
            _lastBuildSucceeded = null;
            _didAttemptTests = false;
            _lastTestsPassed = null;
            _lastDirectTestResult = null;

            var result = new AgentResult
            {
                Success = true,
            };

            // ── 如果有 ActivePlan 且未完成，执行计划 ──
            // 如果计划已完成（如上一轮 plan→edit 已执行完毕），则视为新任务重新路由
            AgentTaskPlan plan;
            if (context.ActivePlan != null && context.ActivePlan.Steps.Count > 0
                && !context.ActivePlan.IsCompleted)
            {
                plan = context.ActivePlan;
                await ExecutePlanAsync(plan, context);
            }
            else
            {
                // ── 使用首次路由时预分类的 TaskSize，避免对 handoff 长消息重复分类 ──
                var taskSize = context.PreClassifiedTaskSize;
                AddLog("INFO", string.Format(LocalizationService.Instance["agent.log.editTaskSize"], taskSize));

                if (taskSize == TaskSize.Large)
                {
                    if (context.IsExplicitRoute)
                    {
                        // 用户显式 @edit 时尊重其选择，直接按单步执行，不由 Edit 自行拆分。
                        AddLog("INFO", LocalizationService.Instance["agent.log.editExplicitRouteSkipHandoff"]);
                    }
                    else
                    {
                        // ── Large 任务：移交 Plan Agent 进行深入规划 ──
                        AddLog("INFO", LocalizationService.Instance["agent.log.editLargeTaskHandoff"]);
                        return BuildLargeTaskHandoffResult(userMessage);
                    }
                }

                // 多步骤计划统一由 Ask 在 request_handoff.editSteps 中提供；
                // Edit 不再调用模型自行拆分，没有 editSteps 时按单步执行。
                AddLog("INFO", LocalizationService.Instance["agent.log.editNoPlan"]);
                plan = CreateSingleStepPlan(userMessage);
                context.ActivePlan = plan;
                await ExecutePlanAsync(plan, context);
            }

            result.Plan = plan;
            result.FileChanges = plan.ChangedFiles;

            // ── 确定 Handoff 目标（取消后不再启动后续 Agent）──
            bool cancelled = plan.IsCancelled || context.CancellationToken.IsCancellationRequested;
            result.Handoff = cancelled ? null : ResolveHandoff(plan);

            // ── 传递累积的展示用推理内容；API 历史已在工具循环中逐条落库 ──
            if (!string.IsNullOrEmpty(_accumulatedReasoning))
                result.ReasoningContent = _accumulatedReasoning;

            // ── 构建最终回复内容（Content）──
            // 纯只读/终端任务无文件变更时直接沿用 AI 的最终回复（例如“输出代码内容”），
            // 避免后续被“变更总结”形式的 Handoff 覆盖；有文件变更时仍是执行结果摘要。
            result.Content = BuildFinalContent(result.Plan, result.Handoff == null);

            result.Logs.AddRange(_logs);
            return result;
        }

        #endregion


        #region Plan Execution

        /// <summary>
        /// 执行任务计划中的所有步骤。
        /// </summary>
        public async Task ExecutePlanAsync(
            AgentTaskPlan plan,
            AgentContext context)
        {
            CurrentPlan = plan;
            _agentCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);

            // 新一轮编辑开始：允许下一步骤重置 Workspace 残留（多步计划共用同一个 Workspace）。
            _reviewWorkspaceStarted = false;

            // ── 记录本轮计划开始时刻：供"前序步骤已代劳"判定区分本轮改动与上一轮残留 ──
            _planStartedUtc = DateTime.UtcNow;

            // ── 把 update_task_progress 工具桥接到本次计划 ──
            // 工具实例由 BuiltInToolService 长期持有，不在每次执行时重绑则可能写回旧计划。
            InstallTaskProgressHandler(context);

            // 新计划开始：允许在首个执行步骤注入一次全量步骤清单
            _planStepsOverviewInjected = false;
            _planPreambleInjected = false;

            // ── 计划开始时由模型批量判定各步骤是否需要构建/测试验证 ──
            // 一次请求覆盖全部步骤，避免逐步骤调用的累积延迟。
            // 方法内部已含超时与异常回退：判定失败时结果等同关键词规则，不会中断任务。
            _buildPermissionByStepIndex = await DecideBuildPermissionAsync(
                plan, _agentCts?.Token ?? context.CancellationToken);

            // ── P0-6: 新计划开始，重置跨计划状态（防止前一个计划的累积上下文泄漏）──
            context.AccumulatedContext = null;

            // ── v1.1.11: 清理上一次计划的步骤摘要记忆文件，防止新旧摘要混在一起 ──
            await ClearPreviousPlanMemoryAsync(context);

            // Handoff 快照只保护 Plan→Edit 的首次请求前缀。
            // 计划包含多个步骤时必须回到完整上下文，否则第 2 步起看不到第 1 步的工具历史。
            if (plan.Steps.Count > 1
                && context.ContextManager != null
                && !context.ContextManager.IsEmpty)
            {
                context.ForwardedMessages = null;
            }
            context.ContextManager?.ClearCacheSnapshot();

            // ═══════════════════════════════════════════════════════════════
            // 缓存策略：将 BuiltInToolService 已读取的文件同步到 AgentContext
            // 全局缓存，避免后续步骤重复 read_file
            // ═══════════════════════════════════════════════════════════════
            if (context.FileReadCache.Count == 0 && BuiltInTools != null)
            {
                var builtInCache = BuiltInTools.GetFileReadCacheSnapshot();
                if (builtInCache.Count > 0)
                {
                    foreach (var kvp in builtInCache)
                        context.FileReadCache[kvp.Key] = kvp.Value;
                }
            }

            // ── 防重守卫：如果计划已完成，跳过重复执行 ──
            if (plan.IsCompleted)
            {
                AddLog("INFO", LocalizationService.Instance["agent.log.editPlanDone"]);
                return;
            }

            try
            {
                // 位置驱动无法承载运行时增删：i 与重编号后的 step.Index 会脱钩，
                // 插入步骤后 i 会重复指向旧位置，删除步骤后尾部步骤永远执行不到。
                // 改为按状态取下一个 Pending：新增步骤自然被后续轮次捡起，删除步骤自然消失。
                // 计数器兜底防止模型无限追加步骤导致主循环不收敛。
                int executedCount = 0;
                while (executedCount++ < MaxPlanSteps)
                {
                    if (_agentCts.IsCancellationRequested)
                    {
                        plan.IsCancelled = true;
                        break;
                    }

                    // 只取 Pending：已完成/跳过/失败的步骤不再重试，交由 update_task_progress 显式回退
                    var step = plan.Steps.FirstOrDefault(s => s.Status == AgentStepStatus.Pending);
                    if (step == null)
                        break;

                    plan.CurrentStepIndex = step.Index;
                    step.Status = AgentStepStatus.InProgress;
                    NotifyPlanUpdated();

                    var L = LocalizationService.Instance;
                    AddLog("INFO", string.Format(L["agent.log.editStepExec"], step.Index, plan.Steps.Count, step.Title));

                    try
                    {
                        await ExecuteStepAsync(step, plan, context);
                        step.Status = AgentStepStatus.Completed;
                        AddLog("INFO", string.Format(L["agent.log.editStepDone"], step.Index, step.ResultSummary ?? "OK"));
                        // 顶栏进度同步：模型可能已通过 update_task_progress 把后续步骤一并标完成，
                        // 若只依赖循环下一轮赋值，索引会停在旧值上。
                        AdvanceCurrentStepIndexToLastFinished(plan);
                    }
                    catch (OperationCanceledException)
                    {
                        step.Status = AgentStepStatus.Skipped;
                        AddLog("WARN", string.Format(L["agent.log.editStepCancelled"], step.Index));
                        plan.IsCancelled = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        step.Status = AgentStepStatus.Failed;
                        step.ResultSummary = ex.Message;
                        AddLog("ERROR", string.Format(L["agent.log.editStepFailed"], step.Index, ex.Message));
                    }

                    NotifyPlanUpdated();

                    // ── 继承上下文：将刚完成的步骤结果累积（所有模式通用）──
                    if (step.Status == AgentStepStatus.Completed)
                    {
                        string stepResult = string.IsNullOrEmpty(step.ResultSummary)
                            ? string.Format(L["agent.log.editStepContextCompleted"], step.Index, step.Title)
                            : string.Format(L["agent.log.editStepContextWithResult"], step.Index, step.Title, step.ResultSummary);
                        context.AccumulatedContext = (context.AccumulatedContext ?? "") + "\n" + stepResult;
                        if (!string.IsNullOrEmpty(step.AiResponse) && step.AiResponse!.Length < 3000)
                            context.AccumulatedContext += "\n" + step.AiResponse;

                        // ── 截断：保留最近 8000 字符，防止无限增长导致 token 爆炸 ──
                        const int maxAccumulatedChars = 8000;
                        if (context.AccumulatedContext.Length > maxAccumulatedChars)
                        {
                            context.AccumulatedContext = "...(早期上下文已截断)\n"
                                + context.AccumulatedContext.Substring(
                                    context.AccumulatedContext.Length - maxAccumulatedChars);
                        }
                        AddLog("INFO", string.Format(LocalizationService.Instance["agent.log.contextAccumulated"], context.AccumulatedContext.Length));

                        // ── 将步骤摘要写入会话记忆（供 Ask Agent 最终汇总使用）──
                        await SaveStepSummaryToMemoryAsync(step, plan, context);
                    }
                }

                plan.IsCompleted = plan.Steps.All(s =>
                    s.Status is AgentStepStatus.Completed or AgentStepStatus.Skipped);

                // ── 计划完成后，将聚合摘要写入会话记忆 ──
                if (plan.IsCompleted && !plan.IsCancelled)
                {
                    await SaveFinalPlanSummaryToMemoryAsync(plan, context);
                }

                // ── 诊断日志：记录步骤完成情况 ──
                int completedCount = plan.Steps.Count(s => s.Status == AgentStepStatus.Completed);
                int skippedCount = plan.Steps.Count(s => s.Status == AgentStepStatus.Skipped);
                int failedCount = plan.Steps.Count(s => s.Status == AgentStepStatus.Failed);
                int pendingCount = plan.Steps.Count(s => s.Status == AgentStepStatus.Pending);
                AddLog("INFO", string.Format(LocalizationService.Instance["agent.log.editPlanProgress"],
                    plan.Steps.Count, completedCount, skippedCount, failedCount, pendingCount));

                // ── v1.1.10: Plan 级别变更追踪 — 对比计划预期与实际修改 ──
                PerformPlanChangeTracking(plan, context);

                // ── 最终构建不再由 EditAgent 自动触发 ──
                // ResolveHandoff 根据最后一次真实构建结果决定：
                // 未构建、构建失败或构建后又有文件变更 → Build Agent；构建成功或无文件变更 → Ask 总结。
            }
            finally
            {
                NotifyPlanUpdated();

                // ── Toast 通知：任务完成或中断 ──
                NotifyPlanCompletionViaToast(plan);

                // ── 清理 Plan Agent 生成?plan.md ──
                await CleanupPlanMarkdownAsync(plan, context);

                // ── 结束本轮编辑会话：清空备份会话目录（空目录回收）──
                // 此前无调用点，会话目录随进程存活持续累积（见还原点分析报告 P1-1）。
                BackupService.EndSession();
            }
        }

        /// <summary>
        /// 删除 Plan Agent 生成的 plan.md 文件（Edit Agent 执行完毕后清理）。
        /// </summary>
        private async Task CleanupPlanMarkdownAsync(AgentTaskPlan plan, AgentContext context)
        {
            string? planFilePath = plan.PlanFilePath ?? context.PlanFilePath;
            if (string.IsNullOrEmpty(planFilePath))
                return;

            try
            {
                await Task.Run(() =>
                {
                    if (File.Exists(planFilePath))
                    {
                        File.Delete(planFilePath);
                        Logger.Info($"[EditAgent] 已清理 plan.md: {planFilePath}");
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.Warn($"[EditAgent] 清理 plan.md 失败（非致命）: {ex.Message}");
            }
        }

        /// <summary>
        /// 执行单个步骤。
        /// </summary>
        private async Task ExecuteStepAsync(
            AgentStep step, AgentTaskPlan plan, AgentContext context)
        {
            var ct = _agentCts?.Token ?? context.CancellationToken;

            // ── 权限确认 ──
            if (step.RequiresApproval && !string.IsNullOrEmpty(step.PendingCommand))
            {
                step.Status = AgentStepStatus.WaitingApproval;
                NotifyPlanUpdated();

                bool approved = await RequestPermissionAsync(step.Title, step.PendingCommand!, "command");
                if (!approved)
                {
                    step.Status = AgentStepStatus.Skipped;
                    step.ResultSummary = LocalizationService.Instance["agent.log.editStepPermissionDenied"];
                    return;
                }

                step.Status = AgentStepStatus.InProgress;
                NotifyPlanUpdated();
            }

            // ── 所有步骤统一走工具循环，由模型自行选择工具。 ──
            // 步骤推进属于同一 Agent 内部流转，不是移交：必须清掉可能残留的移交前缀
            // （如上一步 build_solution 成功提前终止循环时保存的 ForwardedMessages），
            // 否则 BuildContextAwareMessages 会误走 Handoff 复用分支，
            // 插入身份边界提示 + 移交上下文块，把步骤提示伪装成第二次任务下发。
            if (context.ForwardedMessages != null)
            {
                context.ForwardedMessages = null;
                AddLog("INFO", "[EditAgent] " + LocalizationService.Instance["agent.log.editHandoffPrefixCleared"]);
            }
            context.AllowForwardedMessageReuse = false;

            string stepPrompt = BuildStepPrompt(step, plan, context);
            await ExecuteStepWithToolsAsync(step, plan, context, stepPrompt, ct);
        }

        /// <summary>
        /// 执行单个步骤。所有步骤共用同一工具循环，不再区分代码、构建、验证或只读阶段；
        /// 文件变更、构建状态和工具输出均以真实工具调用记录为准。
        /// </summary>
        private async Task ExecuteStepWithToolsAsync(
            AgentStep step, AgentTaskPlan plan, AgentContext context,
            string stepPrompt, CancellationToken ct)
        {
            string result = string.Empty;
            List<FileChangeSummary> changes = new();

            // ── 解析工作区根目录 ──
            string workspaceRoot = context.SolutionPath ?? string.Empty;
            if (!string.IsNullOrEmpty(workspaceRoot) && System.IO.File.Exists(workspaceRoot))
                workspaceRoot = System.IO.Path.GetDirectoryName(workspaceRoot) ?? workspaceRoot;

            // ── 创建 / 重置 StagedEditWorkspace（须在 AI 工具循环之前！）──
            // 工具循环中的 create_file / apply_patch 等会通过 WriteFile 登记 Baseline，
            // 供 diff 预览和逐块撤销使用。若在此之后才初始化，工具编辑将走 BackupService 直接落盘，
            // 不登记 hunks，导致 diff 无数据可显示。
            _stagedWorkspace ??= new Editing.StagedEditWorkspace();

            // ── 注入已打开文档写入器：已打开文档通过 buffer+编辑器 Save 写入 ──
            // 避免 File.WriteAllText 裸写盘在 dirty buffer 场景触发 VS「文件已在磁盘上修改」弹窗；
            // 未打开的文件 writer 返回 false，自动回退裸写盘。
            _stagedWorkspace.OpenDocumentWriter = EditBufferApplier.TryWriteOpenDocument;
            _stagedWorkspace.OpenDocumentContentProvider = EditBufferApplier.TryGetOpenDocumentContent;

            // 只在首步清空残留；多步计划共用同一 Workspace 累积本轮全部改动，
            // 这样「文件改动列表」能在每个文件改完后立即登记，而不是等整轮结束。
            if (!_reviewWorkspaceStarted)
            {
                _stagedWorkspace.Discard();
                _reviewWorkspaceStarted = true;
            }

            // 登记为本轮 Review Workspace：文件首次写入时触发列表即时刷新。
            EditorDiffMarkerService.Instance.AttachReviewWorkspace(_stagedWorkspace);

            if (BuiltInTools != null)
                BuiltInTools.Workspace = _stagedWorkspace;

            // ── AI 工具循环：编辑必须通过真实工具调用完成 ──
            var messages = BuildContextAwareMessages(Definition.SystemPrompt, stepPrompt);

            // ── 首次执行步骤时注入一次全量步骤清单（独立 user 消息）──
            // 步骤提示只承载当前步骤，模型既看不到后续步骤标题，也拿不到 stepId：
            // 无法判断「顺带完成了哪些后续步骤」，调用 update_task_progress 只能猜 index。
            // 这里补一条独立 user 消息而非拼进步骤提示，是为了不破坏 IsHandoffStepPrompt
            // 对「[当前任务目标] 」前缀的 StartsWith 判定。
            if (!_planStepsOverviewInjected)
            {
                _planStepsOverviewInjected = true;
                string stepsOverview = BuildPlanStepsOverview(plan);
                if (!string.IsNullOrEmpty(stepsOverview))
                {
                    // 插在「当前步骤」消息之前：当前目标仍保持为最后一条 user
                    int insertAt = messages.FindLastIndex(m => m.Role == "user");
                    if (insertAt < 0) insertAt = messages.Count;
                    messages.Insert(insertAt, new ChatApiMessage { Role = "user", Content = stepsOverview });
                    // 工具历史插入点随之右移，否则 assistant/tool 记录会插到清单之前
                    if (Context != null && Context.ToolHistoryInsertIndex > insertAt)
                        Context.ToolHistoryInsertIndex += 1;
                }
            }

            // ── 首次执行步骤时注入一次 plan.md 的“详细步骤”章节之前内容 ──
            // 该 user 消息放在“当前任务目标”前一个位置，使模型先看到计划书中的
            // 用户需求、实现方案、范围与约束，再读取当前步骤目标。
            if (!_planPreambleInjected)
            {
                _planPreambleInjected = true;
                string? planFilePath = context.PlanFilePath ?? plan.PlanFilePath;
                if (!string.IsNullOrWhiteSpace(planFilePath) && File.Exists(planFilePath))
                {
                    try
                    {
                        string planMd = File.ReadAllText(planFilePath);
                        string preamble = ExtractPlanMdPreamble(planMd, plan);
                        if (!string.IsNullOrWhiteSpace(preamble))
                        {
                            int insertAt = messages.FindLastIndex(m => m.Role == "user");
                            if (insertAt < 0) insertAt = messages.Count;
                            messages.Insert(insertAt, new ChatApiMessage
                            {
                                Role = "user",
                                Content = LocalizationService.Instance["agent.step.planPreambleHeader"]
                                    + "\n\n" + preamble,
                            });
                            if (Context != null && Context.ToolHistoryInsertIndex > insertAt)
                                Context.ToolHistoryInsertIndex += 1;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"[EditAgent] 读取 plan.md 前置内容失败: {ex.Message}");
                    }
                }
            }
            var thinkingBuilder = new StringBuilder();
            var stepToolWhitelist = new List<string>(StepTools);

            // ── 保留步骤级验证许可 ──
            // 仅当用户明确要求跳过，或当前步骤未获验证许可时，临时从白名单移除
            // run_tests / build_solution。工具定义仍保持全集以稳定 Prefix Cache。
            // 许可来自计划开始时的模型批量判定结果，缺失时回退关键词规则。
            bool skipVerificationByUser = UserPromptSaysSkipBuild(_lastUserMessage);
            if (skipVerificationByUser
                || !ResolveBuildPermission(step, plan, out string? buildAllowedReason))
            {
                stepToolWhitelist.RemoveAll(t =>
                    string.Equals(t, "build_solution", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t, "run_tests", StringComparison.OrdinalIgnoreCase));
                AddLog("INFO", skipVerificationByUser
                    ? string.Format(
                        LocalizationService.Instance["agent.log.editStepBuildSkippedByUser"],
                        step.Index)
                    : string.Format(
                        LocalizationService.Instance["agent.log.editStepBuildBlocked"],
                        step.Index));
            }
            else
            {
                AddLog("INFO", string.Format(
                    LocalizationService.Instance["agent.log.editStepBuildAllowed"],
                    step.Index, buildAllowedReason));
            }

            var toolLoopMessages = messages;
            int stepToolLoopStart = Math.Max(
                0,
                Context?.ToolHistoryInsertIndex ?? Math.Max(0, messages.Count - 2));
            bool textOnlyRetryUsed = false;
            List<ChatApiMessage> stepMessages = new();
            List<(string FilePath, string ToolName)> toolMadeEdits = new();
            bool hasToolEdits = false;

            async Task<string> RunStepToolLoopAsync(List<ChatApiMessage> loopMessages)
            {
                AddLog("INFO", LocalizationService.Instance["agent.log.callingAiToolLoop"]);
                return await CallAiWithToolLoopAsync(
                    loopMessages,
                    workspaceRoot,
                    ct,
                    toolWhitelist: stepToolWhitelist,
                    // 一次性逃逸阀：模型被步骤级条件挡住构建/测试、却坚持要调时，第二次放行。
                    // 用户明确要求跳过构建时传 null，避免逃逸阀绕过用户的显式意图。
                    oneShotWhitelistEscape: skipVerificationByUser ? null : EditBuildEscapeTools,
                    onThinking: (thinking) =>
                    {
                        thinkingBuilder.Append(thinking);
                        context.OnThinkingChunk?.Invoke(thinking);
                    },
                    onContent: (content) =>
                    {
                        context.OnContentChunk?.Invoke(content);
                    },
                    onToolCall: (toolSummary) =>
                    {
                        AddLog("TOOL", toolSummary);
                    });
            }

            while (true)
            {
                result = await RunStepToolLoopAsync(toolLoopMessages);
                step.AiResponse = result;

                if (thinkingBuilder.Length > 0)
                {
                    if (!string.IsNullOrEmpty(_accumulatedReasoning))
                        _accumulatedReasoning += "\n\n";
                    _accumulatedReasoning += thinkingBuilder.ToString();
                    thinkingBuilder.Clear();
                }

                stepMessages = GetStepToolLoopMessages(toolLoopMessages, stepToolLoopStart);
                TrackBuildStateFromToolMessages(stepMessages);
                toolMadeEdits = ExtractToolMadeEdits(stepMessages);
                hasToolEdits = toolMadeEdits.Count > 0;

                if (hasToolEdits)
                    break;

                bool hasToolCalls = stepMessages.Any(m => m.ToolCalls != null && m.ToolCalls.Count > 0);
                if (hasToolCalls)
                    break;

                // ── 本步骤一个工具调用都没有：区分四种结局（见 ClassifyNoToolCallStep）──
                // ① 明确声明"无需修改" → 成功；
                // ② 目标文件已由前序步骤修改（工作区客观事实）→ 认领为已完成，不再判失败；
                // ③ 真·空响应（无内容、无工具调用）→ 失败，但走专用诊断文案；
                // ④ 仅文字说明、未调用任何工具 → 先纠偏重试一次，仍失败才抛错。
                bool coveredByPreviousSteps = IsStepCoveredByModifiedFiles(
                    step, plan.ChangedFiles, _planStartedUtc, GetFileWriteTimeUtcSafe,
                    out string coveredFiles);

                if (textOnlyRetryUsed && IsExplicitDoneResponse(result))
                {
                    step.ResultSummary = LocalizationService.Instance["agent.step.completed"];
                    AddLog("INFO", LocalizationService.Instance.Format(
                        "agent.log.editDoneConfirmed", step.Index));
                    return;
                }

                switch (ClassifyNoToolCallStep(result, coveredByPreviousSteps))
                {
                    case StepNoToolCallOutcome.ConfirmedNoChange:
                        step.ResultSummary = LocalizationService.Instance["agent.log.editNoChangesConfirmed"];
                        AddLog("INFO", LocalizationService.Instance["agent.log.editNoChange"]);
                        return;

                    case StepNoToolCallOutcome.SatisfiedByPrevious:
                        step.ResultSummary = LocalizationService.Instance.Format(
                            "agent.log.editStepClaimedSummary", coveredFiles);
                        AddLog("INFO", LocalizationService.Instance.Format(
                            "agent.log.editStepClaimedNoTool", step.Index, coveredFiles));
                        return;

                    case StepNoToolCallOutcome.EmptyResponse:
                        throw new InvalidOperationException(
                            LocalizationService.Instance["agent.log.editEmptyResponse"]);

                    case StepNoToolCallOutcome.TextOnlyFailure when !textOnlyRetryUsed:
                        textOnlyRetryUsed = true;
                        AddLog("INFO", LocalizationService.Instance.Format(
                            "agent.log.editTextOnlyRetry", step.Index));

                        var retryMessages = CloneApiMessages(toolLoopMessages);
                        retryMessages.Add(new ChatApiMessage
                        {
                            Role = "assistant",
                            Content = result
                        });
                        retryMessages.Add(new ChatApiMessage
                        {
                            Role = "system",
                            Content = LocalizationService.Instance["agent.edit.textOnlyRetryPrompt"]
                        });
                        if (Context != null)
                            Context.ToolHistoryInsertIndex = retryMessages.Count;
                        toolLoopMessages = retryMessages;
                        continue;

                    default:
                        throw new InvalidOperationException(
                            LocalizationService.Instance["agent.log.editNoEditsProduced"]);
                }
            }

            if (!hasToolEdits)
            {

                // 被白名单拦截的调用不算「调用过」：它没有真的执行。
                // 否则下一步会进入「构建失败 / 测试失败」的摘要分支，
                // 把「没权限」渲染成「构建失败」。
                bool hasBuildCall = stepMessages.Any(m =>
                    m.ToolCalls != null &&
                    m.ToolCalls.Any(tc => string.Equals(
                        tc.Function?.Name,
                        "build_solution",
                        StringComparison.OrdinalIgnoreCase)
                        && !IsBlockedToolCall(stepMessages, tc.Id)));

                bool hasTestCall = stepMessages.Any(m =>
                    m.ToolCalls != null &&
                    m.ToolCalls.Any(tc => string.Equals(
                        tc.Function?.Name,
                        "run_tests",
                        StringComparison.OrdinalIgnoreCase)
                        && !IsBlockedToolCall(stepMessages, tc.Id)));

                step.AiResponse = BuildToolStepContent(
                    result,
                    GetLastUserFacingToolOutput(stepMessages));

                // 测试优先：本步骤跑过测试且拿到明确结论时，以测试结果作为验证结论；
                // 否则（没跑测试、或工作区没有可运行的测试）再退回构建结论。
                if (hasTestCall && _lastTestsPassed != null)
                {
                    bool testsPassed = _lastTestsPassed == true;
                    step.ResultSummary = testsPassed
                        ? LocalizationService.Instance["agent.log.editTestStepPassed"]
                        : LocalizationService.Instance["agent.log.editTestStepFailed"];
                    AddLog(testsPassed ? "INFO" : "WARN",
                        "[EditAgent] " + step.ResultSummary);
                }
                else if (hasBuildCall)
                {
                    bool buildSucceeded = _lastBuildSucceeded == true;
                    step.ResultSummary = buildSucceeded
                        ? LocalizationService.Instance["agent.log.editBuildStepPassed"]
                        : LocalizationService.Instance["agent.log.editBuildStepFailed"];
                    // 保留 [EditAgent] 前缀：FormatLogForThinking 依赖该前缀判定透传，
// 去掉前缀会导致本条日志被过滤器静默丢弃、不再显示在思考气泡中。
                    AddLog(buildSucceeded ? "INFO" : "WARN",
                        "[EditAgent] " + (buildSucceeded
                            ? LocalizationService.Instance["agent.log.editBuildStepPassed"]
                            : LocalizationService.Instance["agent.log.editBuildStepFailed"]));
                }
                else
                {
                    step.ResultSummary = LocalizationService.Instance["agent.step.completed"];
                    AddLog("INFO", "[EditAgent] " + LocalizationService.Instance["agent.log.editToolStepNoChange"]);
                }

                return;
            }

            AddLog("INFO", "[EditAgent] " + LocalizationService.Instance.Format(
                "agent.log.editToolEditsDetected", toolMadeEdits.Count,
                string.Join(", ", toolMadeEdits.Select(e => Path.GetFileName(e.FilePath)).Distinct())));

            // ── 保存原始文件内容（用于最终 diff 比较）──
            var originalContents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var appliedResults = new List<EditApplyResult>();

            await CollectToolMadeEditsAsync(toolMadeEdits, plan, workspaceRoot,
                originalContents, appliedResults, ct);

            // ── 收集所有变更到 changes 列表（使用真实行数差异而非编辑块数量）──
            changes = appliedResults
                .Where(r => r.Success)
                .Select(r =>
                {
                    // 从 originalContents 计算真实行数变化（使用 diff 算法）
                    int realAdded = 0;
                    int realRemoved = 0;
                    string? original = null;
                    bool hasOriginal = originalContents.TryGetValue(r.FilePath, out original);
                    if (!hasOriginal)
                    {
                        // 已存在文件未登记在 originalContents 中：改用 Workspace 的 Baseline，
                        // 避免把「整文件行数」当成新增行数（计数虚高）。
                        var baseline = _stagedWorkspace?.GetBaseline(r.FilePath);
                        if (baseline != null)
                        {
                            original = baseline;
                            hasOriginal = true;
                        }
                    }

                    if (hasOriginal)
                    {
                        string final = File.Exists(r.FilePath)
                            ? FileEncodingHelper.ReadAllText(r.FilePath)
                            : (r.FinalContent ?? string.Empty);
                        CountDiffLines(original ?? string.Empty, final, out realAdded, out realRemoved);
                    }
                    else
                    {
                        // 新文件（未在 originalContents 中）：读取实际文件内容计算行数
                        if (File.Exists(r.FilePath))
                        {
                            string content = FileEncodingHelper.ReadAllText(r.FilePath);
                            realAdded = CountLines(content);
                        }
                        else if (!string.IsNullOrEmpty(r.FinalContent))
                        {
                            realAdded = CountLines(r.FinalContent!);
                        }
                        else
                        {
                            realAdded = r.AppliedEdits.Count > 0 ? r.AppliedEdits.Count : 1;
                        }
                    }

                    return new FileChangeSummary
                    {
                        FilePath = r.FilePath,
                        LinesAdded = realAdded,
                        LinesRemoved = realRemoved,
                        BriefDescription = $"{Path.GetFileName(r.FilePath)} ({r.OperationType})",
                    };
                })
                .Concat(plan.ChangedFiles)
                .GroupBy(c => NormalizePath(c.FilePath), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(c => c.LinesAdded + c.LinesRemoved).First())
                .ToList();

            var L = LocalizationService.Instance;

            // ── 汇总操作类型描述 ──
            const string operationTypeLabel = "tool_edit";

            // ── 使用实际变更文件数（而非仅 appliedResults 中的成功计数）──
            int actualChangedFileCount = changes.Count > 0
                ? changes.Count
                : plan.ChangedFiles.Count;

            step.ResultSummary = actualChangedFileCount > 0
                ? string.Format(L["agent.log.editFilesModified"], actualChangedFileCount, operationTypeLabel)
                : string.Format(L["agent.log.editNoFilesChanged"], operationTypeLabel);

            // ── 修改文件后的构建验证统一交给 Build Agent ──
            // 代码步骤内若已构建，ResolveHandoff 会复用该结果；未构建、构建失败或构建后又有变更时移交 Build Agent。
            // Edit 不再启动第二段验证阶段，避免同一步骤重复构建。

            // ── 编辑后诊断检查 ──
            if (appliedResults.Count > 0)
            {
                foreach (var editResult in appliedResults.Where(r => r.Success))
                {
                    var newDiags = await EditPatchService.CheckNewDiagnosticsAsync(editResult.FilePath);
                    if (newDiags.Count > 0)
                    {
                        editResult.NewDiagnostics = newDiags;
                        AddLog("WARN", string.Format(LocalizationService.Instance["agent.log.newDiagnostics"],
                            Path.GetFileName(editResult.FilePath), newDiags.Count,
                            string.Join("; ", newDiags.Take(5))));
                    }
                }
            }

            // ── 刷新已修改文件的缓存：先移除旧内容，再写入磁盘上的最新快照 ──
            if (BuiltInTools != null && appliedResults.Count > 0)
            {
                var modifiedPaths = appliedResults
                    .Where(r => r.Success)
                    .Select(r => r.FilePath)
                    .Concat(plan.ChangedFiles.Select(c => c.FilePath))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                BuiltInTools.InvalidateFileReadCache(modifiedPaths);

                var latestContents = new List<KeyValuePair<string, string>>();
                foreach (var path in modifiedPaths)
                {
                    if (!File.Exists(path))
                        continue;

                    try
                    {
                        var content = await Task.Run(() => FileEncodingHelper.ReadAllText(path), ct);
                        latestContents.Add(new KeyValuePair<string, string>(path, content));
                    }
                    catch (Exception ex)
                    {
                        AddLog("WARN", string.Format(
                            LocalizationService.Instance["agent.log.editFileCacheRefreshFailed"],
                            Path.GetFileName(path), ex.Message));
                    }
                }

                BuiltInTools.UpdateFileReadCache(latestContents);
            }

            // ── Diff 预览的弹出时机统一交给 EditorDiffMarkerService ──
            // 每个文件写入时会触发 FileTracked：
            //  · 该文件已在 IDE 打开 → 立即自动弹出 Inline Diff 预览（保持既有体验）；
            //  · 未打开 → 只登记到「文件改动列表」，用户点击条目时再打开预览。
            // 这样无需在这里批量创建会话，也不会让未打开的文件被强行打开。
            // 步骤结束时再补一次：同一文件在本步骤被多次写入时，刷新既有预览内容。
            foreach (var change in _stagedWorkspace.ToPreparedChangeBatch().Changes)
            {
                EditorDiffMarkerService.Instance.TryAutoPreviewOpenFile(change.FilePath);
            }

        }

        #region Step Satisfaction — "前序步骤已代劳"判定

        /// <summary>
        /// 步骤/计划描述中出现的文件引用（含常见代码与配置文件扩展名）。
        /// 供步骤完整性自检、计划变更追踪与"前序步骤已代劳"判定共用，避免三处正则各自漂移。
        /// </summary>
        private static readonly System.Text.RegularExpressions.Regex StepFileReferenceRegex = new(
            @"\b(\w+\.(?:cs|ts|js|py|java|cpp|h|hpp|xml|json|yaml|yml|md|csproj|sln|vb|fs|cshtml|razor|css|scss|html|xaml|config|props|targets))\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
                | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// 中文自有动作标记（构建、测试、Git、终端等）。
        /// 中文字面量不会与英文标识符混淆，可直接子串匹配。
        /// </summary>
        private static readonly string[] OwnExecutionMarkersCn = new[]
        {
            "构建", "编译", "测试", "验证", "运行", "终端", "回滚", "提交", "推送",
        };

        /// <summary>
        /// 英文自有动作标记（构建、测试、Git、终端等）。
        /// 必须按整词匹配，否则被标识符子串误伤：例如描述里的 "TestData"/"CacheHelper.restore"
        /// 含 test/restore，会把本可认领的纯改文件步骤判成"需要亲自执行"，令新功能失效。
        /// 命中即为保守执行（照常调用模型），不会造成漏改。
        /// </summary>
        private static readonly System.Text.RegularExpressions.Regex OwnExecutionRegex = new(
            @"\b(?:build|compile|test|verify|validate|run|terminal|git|commit|push|revert|msbuild|dotnet|npm|restore)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
                | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// 从步骤标题与描述中提取被点名的文件名（仅文件名，不含目录）。
        /// 描述未点名任何文件时返回空集合 —— 此时无法用文件覆盖判定"已满足"。
        /// </summary>
        internal static HashSet<string> ExtractDeclaredFiles(AgentStep step)
        {
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (step == null) return files;

            string text = $"{step.Title} {step.Description}";
            foreach (System.Text.RegularExpressions.Match m in StepFileReferenceRegex.Matches(text))
                files.Add(m.Groups[1].Value);

            return files;
        }

        /// <summary>
        /// 本步骤是否必须由模型亲自执行（标题/描述含构建、测试、Git、终端等独立动作）。
        /// </summary>
        internal static bool RequiresOwnExecution(AgentStep step)
        {
            if (step == null) return true;

            string text = $"{step.Title} {step.Description}";
            foreach (var marker in OwnExecutionMarkersCn)
            {
                if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return OwnExecutionRegex.IsMatch(text);
        }

        /// <summary>
        /// 判定"本步骤的目标文件已由本轮的前序步骤修改"。
        /// 该判定驱动两处行为：① 步骤提示词中注入"前序步骤已修改"提醒，避免模型重放已生效的补丁；
        /// ② 该步骤最终一个工具调用都没有时，作为客观依据认定为"已由前序步骤完成"而非失败。
        ///
        /// 双重门槛（缺一不可）：
        /// ① 步骤标题/描述必须点名文件，且这些文件全部出现在 changedFiles 中（有声明文件未改 → 不认领）；
        /// ② 文件在磁盘上的最后写入时间必须晚于本轮计划开始时刻（排除上一轮已落盘的残留改动）。
        ///
        /// 注意：文件级覆盖不能证明语义完成 —— 前序步骤可能只改了同一文件的另一部分。
        /// 因此本判定不用于"跳过模型直接判完成"，只用于提示模型与兜底认定，剩余改动仍由模型补齐。
        /// </summary>
        /// <param name="step">待判定的步骤</param>
        /// <param name="changedFiles">本轮累计变更文件（plan.ChangedFiles）</param>
        /// <param name="planStartedUtc">本轮计划开始时刻（UTC）</param>
        /// <param name="lastWriteTimeUtc">取文件最后写入时间的委托（便于测试注入）</param>
        /// <param name="evidence">命中时输出被覆盖的文件名列表</param>
        internal static bool IsStepCoveredByModifiedFiles(
            AgentStep step,
            IReadOnlyCollection<FileChangeSummary>? changedFiles,
            DateTime planStartedUtc,
            Func<string, DateTime> lastWriteTimeUtc,
            out string evidence)
        {
            evidence = string.Empty;
            if (step == null || changedFiles == null || changedFiles.Count == 0) return false;

            var declared = ExtractDeclaredFiles(step);
            if (declared.Count == 0) return false;      // 描述没点名文件 → 无客观依据
            if (RequiresOwnExecution(step)) return false;

            var covered = new List<string>();
            foreach (var name in declared)
            {
                string? path = changedFiles
                    .FirstOrDefault(c => FileNameMatches(Path.GetFileName(c.FilePath), name))
                    ?.FilePath;
                if (string.IsNullOrEmpty(path)) return false;

                DateTime stamp;
                try { stamp = lastWriteTimeUtc(path); }
                catch { return false; }

                // 允许 2 秒容差：FAT/UNC 等文件系统的最后写入时间精度为 2 秒
                if (stamp == default || stamp < planStartedUtc.AddSeconds(-2)) return false;

                covered.Add(name);
            }

            evidence = string.Join(", ", covered.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
            return true;
        }

        /// <summary>
        /// 文件名匹配（大小写不敏感），并兼容复合扩展名：
        /// 步骤描述里的 "View\DeepSeekChatControl.xaml.cs" 经 <see cref="StepFileReferenceRegex"/>
        /// 只能截到 "DeepSeekChatControl.xaml"（正则首个命中的已知扩展名即 xaml），
        /// 若用严格等值比较会漏判 .xaml.cs / .cshtml / .d.ts 等文件，导致"已代劳"判定失效。
        /// </summary>
        private static bool FileNameMatches(string changedFileName, string declaredName)
        {
            if (string.Equals(changedFileName, declaredName, StringComparison.OrdinalIgnoreCase))
                return true;

            // 仅允许"真实文件名以声明名加一个点号开头"这一方向：
            // 步骤写 a.xaml.cs 时正则只截到 a.xaml，真实文件 a.xaml.cs 需命中。
            // 反向放宽会把 a.cs 误配到 a.cs.bak / a.xaml.csproj 等近似名，故不采用。
            return changedFileName.StartsWith(declaredName + ".", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 读取文件最后写入时间（UTC）。文件不存在或读取失败返回 default，
        /// 由 <see cref="IsStepCoveredByModifiedFiles"/> 判为"未覆盖"（保守）。
        /// </summary>
        private static DateTime GetFileWriteTimeUtcSafe(string path)
        {
            try
            {
                return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
            }
            catch
            {
                return default;
            }
        }

        /// <summary>本步骤一个工具调用都没有时的结局分类。</summary>
        public enum StepNoToolCallOutcome
        {
            /// <summary>模型明确声明无需修改 → 视为已完成（原行为）。</summary>
            ConfirmedNoChange,

            /// <summary>目标文件已由前序步骤修改 → 认领为已完成（新增出口，修复误判失败）。</summary>
            SatisfiedByPrevious,

            /// <summary>真·空响应（无内容、无工具调用）→ 失败，走专用诊断文案。</summary>
            EmptyResponse,

            /// <summary>仅文字说明、未调用任何工具 → 失败。</summary>
            TextOnlyFailure,
        }

        /// <summary>
        /// 分类"本步骤一个工具调用都没有"的结局。
        /// 优先级：客观的"文件已被前序步骤改过"证据 → 明确的"无需修改"声明 → 空响应诊断 → 纯文字失败。
        ///
        /// 客观证据必须优先于声明，原因有二：
        /// ① 模型常以"已由前序步骤完成"收尾，而 <see cref="IsNoChangesResponse"/> 里的"已完成/已经.*完成"
        ///    会先把这类回复误归为 ConfirmedNoChange，使新出口与专用日志永不触发、归因失真；
        /// ② 该函数还包含"已提交/已推送/暂存成功"等 Git 动作模式，若这些回复先被判为 ConfirmedNoChange，
        ///    零工具调用会被静默当作成功 —— 那本是要判失败的场景。
        /// </summary>
        internal static StepNoToolCallOutcome ClassifyNoToolCallStep(
            string? result, bool coveredByPreviousSteps)
        {
            if (coveredByPreviousSteps)
                return StepNoToolCallOutcome.SatisfiedByPrevious;

            if (IsNoChangesResponse(result ?? string.Empty))
                return StepNoToolCallOutcome.ConfirmedNoChange;

            if (string.IsNullOrWhiteSpace(result))
                return StepNoToolCallOutcome.EmptyResponse;

            return StepNoToolCallOutcome.TextOnlyFailure;
        }

        /// <summary>
        /// 纠偏重试后的显式完成确认。仅接受纯文本 DONE，避免把普通完成说明绕过工具执行约束。
        /// </summary>
        internal static bool IsExplicitDoneResponse(string? result)
            => string.Equals(result?.Trim(), "DONE", StringComparison.OrdinalIgnoreCase);

        #endregion

        /// <summary>
        /// 按当前列表顺序重算所有步骤的 <see cref="AgentStep.Index"/>（1 基）。
        /// <para>
        /// 任何增删步骤之后必须调用：面板 DOM id、顶栏进度、构建许可字典都以 Index 为键，
        /// 不重算就会互相漂移（新步骤与旧步骤撞 id、许可命中别人的步骤）。
        /// </para>
        /// </summary>
        /// <param name="plan">要重编号的计划。</param>
        internal static void ReindexSteps(AgentTaskPlan plan)
        {
            if (plan == null) return;

            for (int i = 0; i < plan.Steps.Count; i++)
                plan.Steps[i].Index = i + 1;
        }

        /// <summary>
        /// 把 <see cref="AgentTaskPlan.CurrentStepIndex"/> 推进到最后一个已完成/跳过的连续步骤，
        /// 使任务面板顶栏进度（如 "6/10"）与真实状态保持同步。
        /// <para>
        /// 有两种场景需要它：主循环正常完成某一步，以及模型通过 update_task_progress 主动上报
        /// （可能连带把后续几步一起标完成）。若只在执行前设置索引，进度会停在旧值上。
        /// </para>
        /// </summary>
        /// <param name="plan">要推进进度的计划。</param>
        internal static void AdvanceCurrentStepIndexToLastFinished(AgentTaskPlan plan)
        {
            if (plan == null || plan.Steps.Count == 0) return;

            // 纯位置遍历：不能拿 Index 当起始偏移，否则运行时增删导致 Index≠位置时会从
            // 错误位置起算——这正是本方法此前的隐患（调用方传的是 step.Index）。
            int advanced = 0;
            foreach (var step in plan.Steps)
            {
                if (step.Status is AgentStepStatus.Completed or AgentStepStatus.Skipped)
                    advanced = step.Index;
                else
                    break;
            }

            plan.CurrentStepIndex = advanced;
        }

        /// <summary>
        /// 把任务面板进度同步请求应用到当前计划，并立即刷新 UI。
        /// <para>
        /// 由 update_task_progress 工具经 <c>BuiltInToolService.TaskProgressHandler</c> 回调。
        /// 既支持状态/文本更新，也支持新增与删除步骤：结构变更后必须重编号并重建面板，
        /// 否则 DOM id、构建许可字典与顶栏进度会各自指向不同步骤。
        /// </para>
        /// </summary>
        /// <param name="update">工具解析出的更新项与结构操作集合。</param>
        /// <param name="context">当前执行上下文（回退步骤时需要删对应的会话摘要文件）。</param>
        /// <returns>null 表示已应用；非 null 为拒绝原因，由工具原样回给模型。</returns>
        private async Task<string?> ApplyTaskProgressUpdate(TaskProgressUpdate update, AgentContext context)
        {
            var plan = CurrentPlan;
            if (plan == null || update == null) return null;
            if (update.Items.Count == 0 && update.Ops.Count == 0) return null;

            // ── 1. 全量预校验：通过后才动计划，避免「删了一半、改了一半」的半应用状态 ──
            string? rejection = ValidateTaskProgressUpdate(plan, update);
            if (rejection != null) return rejection;

            bool structureChanged = false;
            bool titleChanged = false;
            bool changed = false;

            // ── 2. 结构操作先执行：按数组顺序，插入位置按锚点解析 ──
            foreach (var op in update.Ops)
            {
                if (op.Kind == TaskStepOpKind.Remove)
                {
                    var target = plan.Steps.FirstOrDefault(s => s.StepId == op.StepId);
                    if (target == null) continue;   // 预校验已覆盖，这里只是防御
                    plan.Steps.Remove(target);
                    structureChanged = true;
                    continue;
                }

                int insertAt = plan.Steps.Count;
                if (!string.IsNullOrEmpty(op.AfterStepId))
                {
                    int anchor = plan.Steps.FindIndex(s => s.StepId == op.AfterStepId);
                    if (anchor >= 0) insertAt = anchor + 1;
                }

                plan.Steps.Insert(insertAt, new AgentStep
                {
                    Title = op.Title ?? string.Empty,
                    Description = op.Description ?? string.Empty,
                    Status = op.Status,
                });
                structureChanged = true;
            }

            if (structureChanged)
            {
                ReindexSteps(plan);
                // 自增修订号而非置布尔标志：UI 只需与自己的「上次渲染修订号」比对即可判断是否重建，
                // 不存在「读后清零」把后续结构变更覆盖掉的窗口
                plan.StructureRevision++;
            }

            // ── 3. 状态与文本更新：stepId 优先于 index（增删后 index 已漂移）──
            var revertedSteps = new List<(AgentStep Step, bool HasSummary)>();
            foreach (var item in update.Items)
            {
                var step = ResolveStepForUpdate(plan, item);
                if (step == null) continue;   // 越界序号静默忽略：模型可能误写计划外的编号

                // 完成态回退为未完成：稍后必须清理该步的完成残留（摘要文件、结果文本）
                if (step.Status is AgentStepStatus.Completed or AgentStepStatus.Skipped or AgentStepStatus.Failed
                    && item.Status is AgentStepStatus.Pending or AgentStepStatus.InProgress)
                {
                    revertedSteps.Add((step, !string.IsNullOrWhiteSpace(item.Summary)));
                }

                step.Status = item.Status;
                if (!string.IsNullOrWhiteSpace(item.Summary))
                    step.ResultSummary = item.Summary;
                if (!string.IsNullOrWhiteSpace(item.Title))
                {
                    // 仅在实际发生变化时记录：模型常在每轮重复上报同一标题，
                    // 无条件重算会让批量判定在长计划中被反复触发。
                    if (!string.Equals(step.Title, item.Title, StringComparison.Ordinal))
                        titleChanged = true;
                    step.Title = item.Title;
                }
                changed = true;
            }

            if (!changed && !structureChanged) return null;

            // ── 4. 回退清理：完成态残留会让最终聚合摘要把已撤销的步骤仍算作完成 ──
            foreach (var (step, hasSummary) in revertedSteps)
            {
                if (!hasSummary) step.ResultSummary = null;
                step.AiResponse = null;   // 旧响应会被后续步骤当作既有成果复用
                await DeleteStepSummaryMemoryAsync(step, context);
            }

            // 回退同样让「已构建成功」的结论失效：后续 ResolveHandoff 依据这些状态
            // 判断是否还要移交 Build，残留旧值会跳过必要的重新验证。
            if (revertedSteps.Count > 0)
            {
                _lastBuildSucceeded = null;
                _lastDirectBuildResult = null;
                _didAttemptBuild = false;
                _didAttemptTests = false;
                _lastTestsPassed = null;
                _lastDirectTestResult = null;
            }

            // 结构或标题变更都会让批量判定失效：旧结论是按旧步骤集/旧标题得出的。
            // 立即重算而非置空，是因为后续步骤的许可也依赖它，惰性重算会逐个查一次反而更贵。
            if (structureChanged || titleChanged)
            {
                _buildPermissionByStepIndex = await DecideBuildPermissionAsync(
                    plan, _agentCts?.Token ?? CancellationToken.None);
            }

            // 结构变更让完成度失真（补一步即应重新变为未完成），这里同步重算。
            plan.IsCompleted = plan.Steps.Count > 0 && plan.Steps.All(s =>
                s.Status is AgentStepStatus.Completed or AgentStepStatus.Skipped);

            // 顶栏进度必须随之推进，否则面板会显示「已完成 N 步」但进度仍停在旧值
            AdvanceCurrentStepIndexToLastFinished(plan);

            // 回填最新清单：模型默认看不到后续步骤标题，只有拿到这张表才能精确引用 stepId
            update.StepsTable = BuildStepsTable(plan);

            NotifyPlanUpdated();
            return null;
        }

        /// <summary>
        /// 校验一次进度同步请求能否完整应用。
        /// <para>
        /// 全部校验前置的原因：结构操作与状态更新混在同一次调用里，若边应用边发现非法项，
        /// 计划会停在「删了一半、改了一半」的状态，面板与模型认知都会错位。
        /// </para>
        /// </summary>
        /// <param name="plan">当前计划。</param>
        /// <param name="update">待应用的请求。</param>
        /// <returns>null 表示可应用；非空为拒绝原因。</returns>
        private string? ValidateTaskProgressUpdate(AgentTaskPlan plan, TaskProgressUpdate update)
        {
            // ── 结构操作：目标存在、不能在执行中删除、标题必填、步数上限 ──
            var removing = new HashSet<string>(StringComparer.Ordinal);
            int projectedCount = plan.Steps.Count;
            int projectedInProgress = plan.Steps.Count(s => s.Status == AgentStepStatus.InProgress);

            foreach (var op in update.Ops)
            {
                if (op.Kind == TaskStepOpKind.Remove)
                {
                    var target = plan.Steps.FirstOrDefault(s => s.StepId == op.StepId);
                    if (target == null)
                        return LocalizationService.Instance.Format(
                            "tool.updateTaskProgress.opRejected.notFound", op.StepId ?? string.Empty);
                    if (target.Status == AgentStepStatus.InProgress)
                        return LocalizationService.Instance["tool.updateTaskProgress.opRejected.inProgress"];

                    // 同一目标重复删除按一次计数，避免影子计数把上限算错
                    if (removing.Add(op.StepId!))
                    {
                        projectedCount--;
                        if (target.Status == AgentStepStatus.InProgress) projectedInProgress--;
                    }
                    continue;
                }

                if (string.IsNullOrWhiteSpace(op.Title))
                    return LocalizationService.Instance["tool.updateTaskProgress.opRejected.missingTitle"];

                projectedCount++;
                if (op.Status == AgentStepStatus.InProgress) projectedInProgress++;
            }

            if (projectedCount > MaxPlanSteps)
                return LocalizationService.Instance.Format(
                    "tool.updateTaskProgress.opRejected.stepLimit", MaxPlanSteps);

            // ── 状态更新：InProgress 全局唯一（否则面板与主循环都无法判定当前步）──
            int requestedInProgress = 0;
            foreach (var item in update.Items)
            {
                var step = ResolveStepForUpdate(plan, item);

                // 目标不存在必须拒绝而不是静默忽略：应用层遇到 null 会 continue，
                // 整批可能一个都没改却仍按「已同步 N 项」返回，模型会误以为更新成功、
                // 不再修正自己的 stepId，面板与实际状态从此长期分叉。
                // index 越界同样走这里：ResolveStepForUpdate 对两者都返回 null。
                if (step == null)
                    return LocalizationService.Instance.Format(
                        "tool.updateTaskProgress.opRejected.notFound",
                        string.IsNullOrEmpty(item.StepId) ? item.Index.ToString() : item.StepId);

                if (item.Status != AgentStepStatus.InProgress) continue;

                requestedInProgress++;
                if (step.Status == AgentStepStatus.InProgress) projectedInProgress--;
            }

            if (requestedInProgress > 1 || projectedInProgress + requestedInProgress > 1)
                return LocalizationService.Instance["tool.updateTaskProgress.opRejected.multipleInProgress"];

            return null;
        }

        /// <summary>
        /// 按 stepId 优先、index 兜底解析要更新的步骤。
        /// </summary>
        /// <param name="plan">当前计划。</param>
        /// <param name="item">更新项。</param>
        /// <returns>命中的步骤；两者都未命中时返回 null。</returns>
        private static AgentStep? ResolveStepForUpdate(AgentTaskPlan plan, TaskProgressItem item)
        {
            if (!string.IsNullOrEmpty(item.StepId))
                return plan.Steps.FirstOrDefault(s => s.StepId == item.StepId);

            return item.Index > 0
                ? plan.Steps.FirstOrDefault(s => s.Index == item.Index)
                : null;
        }

        /// <summary>
        /// 删除某步骤的会话摘要记忆文件（step-NN-summary.md）。
        /// 步骤回退为未完成时必须删除：否则 plan-final-summary.md 仍会把它算作已完成。
        /// </summary>
        /// <param name="step">被回退的步骤。</param>
        /// <param name="context">当前上下文，提供解决方案路径。</param>
        private async Task DeleteStepSummaryMemoryAsync(AgentStep step, AgentContext context)
        {
            if (MemoryService == null || context == null) return;

            string fileName = $"step-{step.Index:D2}-summary.md";
            try
            {
                await MemoryService.DeleteAsync(
                    MemoryScope.Session, fileName,
                    BuiltInTools?.CurrentSessionId, context.SolutionPath);
            }
            catch (FileNotFoundException)
            {
                // 摘要尚未写入（步骤没执行完就被撤销），无需清理
            }
            catch (Exception ex)
            {
                AddLog("WARN", $"[Memory] 删除步骤摘要失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 生成 stepId / index / status / title 清单表，随工具返回体回给模型。
        /// 模型默认看不到后续步骤标题（步骤提示只注入当前步），没有这张表它只能用 index 猜，
        /// 而增删后 index 已漂移，猜错就会被应用层拒绝。
        /// </summary>
        /// <param name="plan">当前计划。</param>
        /// <returns>每行一个步骤的纯文本清单；空计划返回空字符串。</returns>
        private static string BuildStepsTable(AgentTaskPlan plan)
        {
            if (plan == null || plan.Steps.Count == 0) return string.Empty;

            var sb = new StringBuilder();
            foreach (var step in plan.Steps)
                sb.AppendLine($"{step.StepId} | {step.Index} | {step.Status} | {step.Title}");

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// 把 update_task_progress 工具的回调桥接到当前计划。
        /// 在每次计划执行开始时调用：工具实例由 BuiltInToolService 持有，
        /// 不重绑则切换计划后仍会写回旧计划。
        /// </summary>
        /// <param name="context">本次执行上下文；回退步骤时用于定位会话摘要文件。</param>
        private void InstallTaskProgressHandler(AgentContext context)
        {
            if (BuiltInTools == null) return;

            // 直接返回应用结果：非 null 即拒绝原因，由工具原样回给模型
            BuiltInTools.TaskProgressHandler = update => ApplyTaskProgressUpdate(update, context);
        }

        /// <summary>
        /// Plan 级别变更追踪（v1.1.10）。
        /// 对比所有步骤描述中引用的文件与实际修改的文件，
        /// 发现遗漏时在日志中提示，帮助用户判断计划是否执行完整。
        /// </summary>
        private void PerformPlanChangeTracking(AgentTaskPlan plan, AgentContext context)
        {
            if (plan.Steps.Count == 0 || plan.ChangedFiles.Count == 0)
                return;

            // 从所有步骤描述中提取文件引用
            var allMentioned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var step in plan.Steps)
            {
                if (string.IsNullOrWhiteSpace(step.Description)) continue;
                var matches = StepFileReferenceRegex.Matches(step.Description);
                foreach (System.Text.RegularExpressions.Match m in matches)
                {
                    allMentioned.Add(m.Groups[1].Value);
                }
            }

            if (allMentioned.Count == 0) return;

            // 收集所有实际修改的文件名
            var allModified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ch in plan.ChangedFiles)
            {
                allModified.Add(Path.GetFileName(ch.FilePath));
            }

            // 计划中提到但完全没被修改的文件
            var neverTouched = allMentioned
                .Where(f => !allModified.Contains(f))
                .ToList();

            // 实际修改但计划中未提到的文件（额外修改，可能是好事也可能是跑偏）
            var extraModified = allModified
                .Where(f => !allMentioned.Contains(f))
                .ToList();

            if (neverTouched.Count == 0 && extraModified.Count == 0)
            {
                AddLog("INFO", "[EditAgent] " + LocalizationService.Instance.Format(
                    "agent.log.editFileTrackingConsistent", allMentioned.Count));
            }
        }

        /// <summary>
        /// 检测 AI 是否明确表示没有需要更改的内容。
        /// 空响应可能来自 token 截断，不能据此跳过整个编辑步骤。
        /// </summary>
        /// <remarks>
        /// 长度闸门（短回复才算数）是为了挡住「长篇辩解自己为何没干活」——见
        /// <c>ClassifyNoToolCallStep_SplitsEmptySatisfiedAndTextOnly</c> 里那条长文本必须判失败的用例。
        /// 但它会误伤另一类步骤：像「回归风险清单与手动验证」这种<em>以文字交付物为目的</em>的收尾步骤，
        /// 本来就不产生文件修改，回复又长又有结构，于是被冤判 TextOnlyFailure 而整轮失败。
        /// 因此对长回复补一条出口：<em>有结构</em>（标题/列表/表格）且声明了完成即视为已完成；
        /// 纯粹的流水叙述即使很长也不算，闸门对「辩解」仍然有效。
        /// </remarks>
        private static bool IsNoChangesResponse(string aiResult)
        {
            if (string.IsNullOrWhiteSpace(aiResult)) return false;

            string clean = StripDsmlContent(aiResult, removeResidualAttributes: false);
            clean = System.Text.RegularExpressions.Regex.Replace(clean,
                @"```[\s\S]*?```", string.Empty);
            clean = System.Text.RegularExpressions.Regex.Replace(clean,
                @"</?think>", string.Empty);
            clean = System.Text.RegularExpressions.Regex.Replace(clean,
                @"\s*think\s*", string.Empty, System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (string.IsNullOrWhiteSpace(clean)) return false;

            var noChangesPatterns = new[]
            {
                @"不需要修改|无需修改|没有需要更改|无变更|已完成",
                @"无需.*(?:修改|更改|变更|编辑)",
                @"已经.*(?:完成|好了|修改好)",
                @"all\s+changes?\s+(?:are\s+)?done",
                @"no\s+(?:further\s+)?changes?\s+(?:needed|required)",
                @"nothing\s+to\s+(?:change|modify|edit)",
                @"已推送|推送成功|推送完成|push.*(?:success|done|ok)",
                @"已提交|提交成功|commit.*(?:success|done|ok)",
                @"已暂存|已添加|add.*(?:success|done|ok)|暂存.*成功",
                @"stash.*(?:success|done)",
                @"切换.*成功|已切换到|checkout.*success",
                @"(?:git\s+)?操作.*(?:完成|成功|已执行)",
                @"^(?:OK|Done|完成|好了|搞定|成功|已执行|已处理)[。！!.\s]*$",
            };

            bool matched = false;
            foreach (var pattern in noChangesPatterns)
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(clean, pattern,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched) return false;

            // 短回复：维持原判定（含 Git 动作等一次性声明）。
            if (clean.Trim().Length < 200) return true;

            // 长回复：仅当它是「有结构的交付物」时才认，纯叙述仍判失败。
            return IsStructuredDeliverable(clean);
        }

        /// <summary>
        /// 长回复是否为「有结构的交付物」：含 Markdown 标题、有序/无序列表或表格。
        /// 用于把「以文字交付为目的」的收尾步骤（风险清单、验证步骤、后续操作说明）
        /// 与「长篇辩解自己为何没干活」区分开。判定只看结构，不猜语义。
        /// </summary>
        /// <param name="clean">已剥离代码块与思考标记的回复正文。</param>
        private static bool IsStructuredDeliverable(string clean)
        {
            if (string.IsNullOrWhiteSpace(clean)) return false;

            string[] structuralPatterns =
            {
                @"^\s{0,3}#{1,6}\s+\S",          // Markdown 标题
                @"^\s{0,3}[-*+]\s+\S",           // 无序列表
                @"^\s{0,3}\d+[.)]\s+\S",         // 有序列表
                @"^\s{0,3}\|\s*\S.*\|",          // 表格行
            };

            int signals = 0;
            foreach (string line in clean.Split('\n'))
            {
                foreach (string pattern in structuralPatterns)
                {
                    if (System.Text.RegularExpressions.Regex.IsMatch(
                            line, pattern,
                            System.Text.RegularExpressions.RegexOptions.Multiline))
                    {
                        signals++;
                        break;   // 同一行只计一次
                    }
                }
            }

            // 至少两条结构性线索，避免单行「- 无」这类噪声被当成交付物。
            return signals >= 2;
        }

        #region Tool-Made Edit Detection (v1.1.10)

        /// <summary>
        /// 截取当前步骤工具循环期间新增的消息（排除 Handoff/上下文中历史工具调用）。
        /// 防止历史中的 create_file 等调用被误判为本轮“工具编辑”。
        /// </summary>
        private static List<ChatApiMessage> GetStepToolLoopMessages(
            List<ChatApiMessage> messages, int startIndex)
        {
            if (messages == null || messages.Count == 0 || startIndex < 0)
                return new List<ChatApiMessage>();
            if (startIndex >= messages.Count)
                return new List<ChatApiMessage>();

            int count = messages.Count - startIndex;
            var slice = new List<ChatApiMessage>(count);
            for (int i = startIndex; i < messages.Count; i++)
            {
                slice.Add(messages[i]);
            }
            return slice;
        }

        /// <summary>
        /// 从消息列表中提取通过工具调用完成的文件编辑记录。
        /// 解析 tool_calls 中的 JSON 参数，提取目标文件路径。
        /// </summary>
        /// <returns>列表元素: (解析后的绝对路径, 工具名)</returns>
        private static List<(string FilePath, string ToolName)> ExtractToolMadeEdits(
            List<ChatApiMessage> messages)
        {
            var edits = new List<(string FilePath, string ToolName)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var msg in messages)
            {
                if (msg.ToolCalls == null || msg.ToolCalls.Count == 0) continue;

                foreach (var tc in msg.ToolCalls)
                {
                    string name = tc.Function?.Name ?? "";
                    string args = tc.Function?.Arguments ?? "{}";

                    // 仅处理编辑类工具
                    if (name != "replace_string_in_file" &&
                        name != "multi_replace_string_in_file" &&
                        name != "create_file" &&
                        name != "delete_file" &&
                        name != "apply_patch")
                        continue;

                    string? filePath = null;
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(args);
                        var root = doc.RootElement;

                        if (name == "apply_patch"
                            && root.TryGetProperty("patch", out var patchElement))
                        {
                            string patchText = patchElement.GetString() ?? string.Empty;
                            foreach (var patch in Services.EditTools.ApplyPatchTool.ParsePatches(patchText))
                            {
                                string patchPath = string.IsNullOrWhiteSpace(patch.MoveToPath)
                                    ? patch.FilePath
                                    : patch.MoveToPath!;
                                if (!string.IsNullOrEmpty(patchPath) && seen.Add(patchPath))
                                    edits.Add((patchPath, name));
                            }
                            continue;
                        }

                        if (root.TryGetProperty("filePath", out var fp))
                            filePath = fp.GetString();
                        else if (root.TryGetProperty("path", out var p))
                            filePath = p.GetString();
                    }
                    catch
                    {
                        // JSON 解析失败，尝试正则提取 filePath
                        var match = System.Text.RegularExpressions.Regex.Match(args,
                            @"""filePath""\s*:\s*""([^""]+)""");
                        if (match.Success)
                            filePath = match.Groups[1].Value;
                    }

                    if (!string.IsNullOrEmpty(filePath) && seen.Add(filePath!))
                    {
                        edits.Add((filePath!, name));
                    }
                }
            }
            return edits;
        }

        /// <summary>
        /// 收集工具循环中完成的文件编辑，将其转换为 EditApplyResult 并加入 appliedResults。
        /// 同时追踪变更到 plan.ChangedFiles。
        /// </summary>
        private async Task CollectToolMadeEditsAsync(
            List<(string FilePath, string ToolName)> toolEdits,
            AgentTaskPlan plan,
            string workspaceRoot,
            Dictionary<string, string> originalContents,
            List<EditApplyResult> appliedResults,
            CancellationToken ct)
        {
            foreach (var (filePath, toolName) in toolEdits)
            {
                string resolvedPath = EditPatchService.ResolvePath(filePath, workspaceRoot);

                // ── 确定操作类型 ──
                var opType = toolName switch
                {
                    "create_file" => EditOperationType.CreateFile,
                    "delete_file" => EditOperationType.DeleteFile,
                    "apply_patch" => EditOperationType.ApplyPatch,
                    _ => EditOperationType.ApplyPatch, // replace_string_in_file 等归为 Patch 类
                };

                bool fileExists = File.Exists(resolvedPath);
                bool isNewFile = _stagedWorkspace?.GetOperation(resolvedPath) == ProposedFileOperation.Add
                    || (toolName == "create_file" && !fileExists);

                // ── 为新文件设置空原始内容，供变更统计使用 ──
                if (isNewFile)
                {
                    originalContents[resolvedPath] = string.Empty;
                }

                if (toolName == "delete_file")
                {
                    appliedResults.Add(new EditApplyResult
                    {
                        FilePath = resolvedPath,
                        Success = true,
                        OperationType = EditOperationType.DeleteFile,
                    });
                    NotifyFileChange(plan.PlanId, "delete", resolvedPath,
                    LocalizationService.Instance.Format("agent.log.editToolEditNotify", "delete_file"));

                    if (!plan.ChangedFiles.Any(c => string.Equals(c.FilePath, resolvedPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        plan.ChangedFiles.Add(new FileChangeSummary
                        {
                            FilePath = resolvedPath,
                            LinesAdded = 0,
                            LinesRemoved = -1,
                            BriefDescription = $"{Path.GetFileName(resolvedPath)} (delete_file)",
                        });
                    }
                    continue;
                }

                if (!fileExists && !isNewFile)
                {
                    AddLog("WARN", "[EditAgent] " + LocalizationService.Instance.Format(
                    "agent.log.editToolEditTargetMissing", Path.GetFileName(resolvedPath), toolName));
                    appliedResults.Add(new EditApplyResult
                    {
                        FilePath = resolvedPath,
                        Success = false,
                        OperationType = opType,
                        ErrorMessage = "文件不存在",
                    });
                    continue;
                }

                // ── 工具编辑已在磁盘生效；新建文件使用空基线，其余文件由 Workspace 保存原始快照。──

                // ── 新文件处理：添加到项目 ──
                if (isNewFile && fileExists)
                {
                    await AddFileToProjectAsync(resolvedPath, ct);
                }

                // ── 记录编辑结果 ──
                AddLog("INFO", "[EditAgent] " + LocalizationService.Instance.Format(
                    "agent.log.editToolEditApplied", Path.GetFileName(resolvedPath), toolName));

                appliedResults.Add(new EditApplyResult
                {
                    FilePath = resolvedPath,
                    Success = true,
                    OperationType = opType,
                });

                // ── 变更通知 ──
                string changeType = isNewFile ? "create" : "modify";
                NotifyFileChange(plan.PlanId, changeType, resolvedPath,
                    LocalizationService.Instance.Format("agent.log.editToolEditNotify", toolName));

                // ── 更新 plan.ChangedFiles ──
                if (!plan.ChangedFiles.Any(c => string.Equals(c.FilePath, resolvedPath, StringComparison.OrdinalIgnoreCase)))
                {
                    // 用 Workspace 的待处理差异计算真实增删行数：
                    // 旧实现对新文件直接记「整文件行数」、对已存在文件记「最终文件行数」，
                    // 都不是真实变更行数（+366 / +364 就是由此产生的）。
                    int added = 0, removed = 0;
                    var stats = _stagedWorkspace?.GetPendingLineStats(resolvedPath) ?? (0, 0);
                    added = stats.Added;
                    removed = stats.Removed;

                    // Workspace 不可用（旧路径）时回退：新文件按整文件行数，其余按 0 计。
                    if (added == 0 && removed == 0 && (isNewFile || !fileExists))
                    {
                        try
                        {
                            string content = await Task.Run(() => FileEncodingHelper.ReadAllText(resolvedPath), ct);
                            added = CountLines(content);
                        }
                        catch { added = 1; }
                    }

                    plan.ChangedFiles.Add(new FileChangeSummary
                    {
                        FilePath = resolvedPath,
                        LinesAdded = added,
                        LinesRemoved = removed,
                        BriefDescription = $"{Path.GetFileName(resolvedPath)} ({toolName})",
                    });
                }
            }
        }

        #endregion

        #endregion

        #region Build State

        /// <summary>
        /// 按消息顺序追踪本轮 run_tests / build_solution 与文件修改，确保验证状态来自最后一次有效结果。
        /// 文件在验证后又发生变化时，把两种验证结果一并标记为失效。
        /// </summary>
        private void TrackBuildStateFromToolMessages(List<ChatApiMessage> messages)
        {
            if (messages == null || messages.Count == 0)
                return;

            var toolResults = messages
                .Where(m => m.Role == "tool" && !string.IsNullOrEmpty(m.ToolCallId))
                .GroupBy(m => m.ToolCallId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last().Content, StringComparer.Ordinal);

            foreach (var message in messages)
            {
                if (message.ToolCalls == null || message.ToolCalls.Count == 0)
                    continue;

                foreach (var toolCall in message.ToolCalls)
                {
                    string toolName = toolCall.Function?.Name ?? string.Empty;

                    if (IsFileModificationToolName(toolName))
                    {
                        // 文件在验证后发生变化，旧验证结果不再可信。
                        _lastBuildSucceeded = null;
                        _lastTestsPassed = null;
                        continue;
                    }

                    bool isBuild = string.Equals(toolName, "build_solution", StringComparison.OrdinalIgnoreCase);
                    bool isTests = string.Equals(toolName, "run_tests", StringComparison.OrdinalIgnoreCase);
                    if (!isBuild && !isTests)
                        continue;

                    string? toolResult = null;
                    if (!string.IsNullOrEmpty(toolCall.Id))
                        toolResults.TryGetValue(toolCall.Id, out toolResult);

                    // 白名单拦截属于「硬拒绝」，并不代表真的执行过构建/测试。
                    // 若把它计入 _didAttemptBuild / _didAttemptTests，后续会把「没权限」
                    // 误判成「构建失败」，进而触发移交给 Build Agent 的逻辑。
                    if (ToolExecutionOutcome.Classify(toolResult) == ToolResultKind.Blocked)
                    {
                        Logger.Info($"[EditAgent] {toolName} 被白名单拦截，不计入验证尝试");
                        continue;
                    }

                    if (isBuild)
                    {
                        _didAttemptBuild = true;
                        _lastBuildSucceeded = DeepSeek_v4_for_VisualStudio.Services.BuiltInTools.BuildSolutionTool.IsSuccessResult(toolResult);

                        if (!string.IsNullOrWhiteSpace(toolResult))
                            _lastDirectBuildResult = toolResult;
                    }
                    else
                    {
                        _didAttemptTests = true;

                        if (toolResult != null &&
                            (toolResult.StartsWith(
                                 DeepSeek_v4_for_VisualStudio.Services.BuiltInTools.RunTestsTool.NoTestProjectMarker,
                                 StringComparison.Ordinal) ||
                             toolResult.StartsWith(
                                 DeepSeek_v4_for_VisualStudio.Services.BuiltInTools.RunTestsTool.MultipleProjectsMarker,
                                 StringComparison.Ordinal)))
                        {
                            // 没有可执行的测试（或未指定项目）：测试未构成验证，
                            // 置空以要求回退到构建验证，而不是当成"测试通过"。
                            _lastTestsPassed = null;
                        }
                        else if (
                            DeepSeek_v4_for_VisualStudio.Services.BuiltInTools.RunTestsTool
                                .IsTestRunFailure(toolResult))
                        {
                            _lastTestsPassed = false;
                        }
                        else if (
                            DeepSeek_v4_for_VisualStudio.Services.BuiltInTools.RunTestsTool
                                .IsTestRunSuccess(toolResult))
                        {
                            _lastTestsPassed = true;
                        }
                        else
                        {
                            // total=0、无法识别的输出等均不构成有效测试结论，
                            // 由 AI 根据上下文决定是否继续改用 build_solution。
                            _lastTestsPassed = null;
                        }

                        if (!string.IsNullOrWhiteSpace(toolResult))
                            _lastDirectTestResult = toolResult;
                    }
                }
            }
        }

        private static bool IsFileModificationToolName(string toolName)
        {
            return toolName is "create_file"
                or "delete_file"
                or "replace_string_in_file"
                or "multi_replace_string_in_file"
                or "apply_patch"
                or "create_directory";
        }

        /// <summary>
        /// 判断某次工具调用的结果是否被白名单硬拒绝（<c>[BLOCKED] </c> 前缀）。
        /// <para>
        /// 用于把「没权限」与「执行后失败」区分开：被拦截的调用没有真的执行，
        /// 不应计入验证尝试，也不应渲染成「构建失败 / 测试失败」。
        /// </para>
        /// </summary>
        /// <param name="messages">本步骤工具循环的消息列表。</param>
        /// <param name="toolCallId">要检查的工具调用 ID。</param>
        /// <returns>能找到对应结果且被硬拒绝时返回 true；找不到结果时返回 false（维持原判定）。</returns>
        private static bool IsBlockedToolCall(List<ChatApiMessage> messages, string? toolCallId)
        {
            if (messages == null || string.IsNullOrEmpty(toolCallId))
                return false;

            var result = messages
                .LastOrDefault(m => m.Role == "tool"
                    && string.Equals(m.ToolCallId, toolCallId, StringComparison.Ordinal))
                ?.Content;

            return ToolExecutionOutcome.Classify(result) == ToolResultKind.Blocked;
        }

        #endregion

        #region Step Classification & Prompt

        /// <summary>
        /// 步骤标题中表示“本步骤需要验证”的中文关键词。
        /// 命中任一关键词时允许调用 run_tests / build_solution。
        /// </summary>
        private static readonly string[] BuildIntentKeywordsZh = new[]
        {
            "构建", "编译", "生成解决方案", "验证构建", "构建验证", "重新构建",
            "测试", "跑测试", "运行测试", "单元测试", "验证",
        };

        /// <summary>
        /// 步骤标题中表示“本步骤需要验证”的英文关键词。
        /// 按词边界匹配，避免 test 命中 latest 之类的子串误判。
        /// </summary>
        private static readonly string[] BuildIntentKeywordsEn = new[]
        {
            "build", "compile", "rebuild", "msbuild", "dotnet build",
            "test", "tests", "ctest", "verify", "verification",
        };

        /// <summary>
        /// 判断当前步骤是否允许调用验证工具。
        /// 规则：步骤标题明确要求验证，或当前步骤是计划最后一步。
        /// <para>
        /// 这里的结论只是「关键词规则铺底」，最终许可还受模型批量判定修正；
        /// 但最后一步例外——它在 <see cref="ResolveBuildPermission"/> 中被前置强制开放，
        /// 模型判定不得否决它。
        /// </para>
        /// </summary>
        /// <param name="step">当前步骤。</param>
        /// <param name="plan">所属计划。</param>
        /// <param name="reason">允许原因；不允许时为 null。</param>
        /// <returns>允许验证时返回 true。</returns>
        internal static bool IsBuildAllowedForStep(AgentStep step, AgentTaskPlan plan, out string? reason)
        {
            reason = null;
            if (step == null || plan == null)
                return false;

            if (ContainsBuildIntent(step.Title))
            {
                reason = LocalizationService.Instance["agent.step.buildAllowedReasonExplicit"];
                return true;
            }

            if (IsLastPlanStep(step, plan))
            {
                reason = LocalizationService.Instance["agent.step.buildAllowedReasonLastStep"];
                return true;
            }

            return false;
        }

        /// <summary>
        /// 判断指定步骤是否为计划中的最后一步。
        /// <para>
        /// 按 <see cref="AgentStep.Index"/> 与计划末尾步骤比较，而不是用集合下标：
        /// 步骤可能被跳过或重排，下标与 Index 并不等价。
        /// </para>
        /// <para>
        /// 计划没有任何步骤时视为最后一步（保持原有 last-step 分支的语义），
        /// 避免因为空集合而把唯一的执行机会也关掉。
        /// </para>
        /// </summary>
        /// <param name="step">待判定的步骤。</param>
        /// <param name="plan">所属计划。</param>
        /// <returns>是最后一步（或计划无步骤）时返回 true。</returns>
        private static bool IsLastPlanStep(AgentStep step, AgentTaskPlan plan)
        {
            if (step == null || plan == null)
                return false;

            if (plan.Steps.Count == 0)
                return true;

            return step.Index >= plan.Steps[plan.Steps.Count - 1].Index;
        }

        /// <summary>
        /// 由模型批量判定各步骤是否需要构建/测试验证。
        /// <para>
        /// 在计划开始时调用一次：把全部步骤标题一次性发给模型，避免逐步骤调用造成的累积延迟。
        /// 复用当前激活模型但关闭思考模式——这是轻量分类任务，不需要推理过程。
        /// </para>
        /// <para>
        /// 判定结果先由关键词规则铺底，再用模型结论覆盖；模型调用失败、超时或漏判时
        /// 保留兜底值，确保调用方任何情况下都能拿到确定的布尔值。
        /// </para>
        /// </summary>
        /// <param name="plan">待判定的计划。</param>
        /// <param name="ct">取消令牌；被取消时抛出 <see cref="OperationCanceledException"/>。</param>
        /// <returns>以 <see cref="AgentStep.Index"/> 为键的判定结果，覆盖计划内全部步骤。</returns>
        private async Task<Dictionary<int, bool>> DecideBuildPermissionAsync(
            AgentTaskPlan plan, CancellationToken ct)
        {
            var result = new Dictionary<int, bool>();
            if (plan == null || plan.Steps.Count == 0)
                return result;

            // 先用关键词规则铺好底稿：模型不可用、超时或漏判某步时直接复用这份结果，
            // 使降级路径与改造前行为完全一致。
            foreach (var s in plan.Steps)
                result[s.Index] = IsBuildAllowedForStep(s, plan, out _);

            // 已取消时直接返回兜底结果：发起请求只会白等到超时，
            // 且取消语义由主流程的步骤循环统一处理（标记 IsCancelled 并退出）。
            if (ct.IsCancellationRequested)
                return result;

            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("判断下列每个步骤标题在完成后是否需要执行构建或测试验证。");
                sb.AppendLine("判据：标题明确要求构建/编译/测试/验证，或该步骤作为收尾需要确认改动是否可用时返回 true；");
                sb.AppendLine("纯编辑、纯读取、纯输出类步骤返回 false。");
                sb.AppendLine();
                sb.AppendLine($"计划标题：{plan.Title}");
                sb.AppendLine("步骤列表：");
                foreach (var s in plan.Steps)
                    sb.AppendLine($"{s.Index}: {s.Title}");
                sb.AppendLine();
                sb.AppendLine("只输出 JSON 对象，键为步骤序号，值为 true/false，不要附加任何解释。例如：");
                sb.AppendLine("{\"1\":false,\"2\":true}");

                var judgeMessages = new List<ChatApiMessage>
                {
                    new ChatApiMessage { Role = "user", Content = sb.ToString() }
                };

                // 独立超时：判定属于辅助决策，不能让它长时间占用任务主流程。
                using var judgeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                judgeCts.CancelAfter(TimeSpan.FromSeconds(10));

                string reply = await CallAiWithMessagesAsync(
                    judgeMessages,
                    judgeCts.Token,
                    maxTokens: 512,
                    temperature: 0,
                    thinkingEnabled: false,
                    includeTools: false);

                int lastStepIndex = plan.Steps.Count > 0
                    ? plan.Steps[plan.Steps.Count - 1].Index
                    : -1;
                foreach (var (index, allowed) in ParseBuildPermissionJson(reply))
                {
                    // 只接受计划内真实存在的步骤序号，模型臆造的编号直接丢弃
                    if (!result.ContainsKey(index))
                        continue;

                    // 最后一步由 ResolveBuildPermission 强制开放，这里跳过覆盖：
                    // 让缓存内容与最终行为保持一致，避免日志里的理由与实际许可口径分裂。
                    if (index == lastStepIndex)
                        continue;

                    result[index] = allowed;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户取消了整个任务：让取消信号继续向上传播，由主循环处理
                throw;
            }
            catch (Exception ex)
            {
                // 判定失败不能中断任务：保留关键词规则结果继续执行。
                Logger.Warn($"[EditAgent] 模型构建许可判定失败，回退关键词规则: {ex.Message}");
            }

            return result;
        }

        /// <summary>
        /// 解析模型返回的构建许可 JSON。
        /// <para>
        /// 容错要点：模型常违反「只输出 JSON」的要求，在结果外包裹 ```json 代码块
        /// 或附加解释文字，因此先剥离围栏、再截取最外层花括号区间。
        /// 解析失败返回空列表，由调用方保留关键词规则的兜底结果。
        /// </para>
        /// </summary>
        /// <param name="reply">模型原始回复。</param>
        /// <returns>成功解析出的 (步骤序号, 是否需要验证) 列表；无法解析时为空列表。</returns>
        private static List<(int Index, bool Allowed)> ParseBuildPermissionJson(string? reply)
        {
            var parsed = new List<(int Index, bool Allowed)>();
            if (string.IsNullOrWhiteSpace(reply))
                return parsed;

            string text = reply.Trim();

            // 剥离 ```json ... ``` 围栏：保留围栏内的正文
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                int firstNewline = text.IndexOf('\n');
                if (firstNewline >= 0)
                    text = text.Substring(firstNewline + 1);
                text = text.TrimEnd('`', ' ', '\r', '\n');
            }

            // 只截取最外层花括号之间的内容，容忍 JSON 前后的解释性文字
            int start = text.IndexOf('{');
            int end = text.LastIndexOf('}');
            if (start < 0 || end <= start)
                return parsed;

            System.Text.Json.JsonDocument doc;
            try
            {
                doc = System.Text.Json.JsonDocument.Parse(text.Substring(start, end - start + 1));
            }
            catch
            {
                // 解析失败即视为「模型未给出可用结果」，交给兜底逻辑处理
                return parsed;
            }

            using (doc)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!int.TryParse(prop.Name, out int index))
                        continue;

                    bool allowed = prop.Value.ValueKind switch
                    {
                        System.Text.Json.JsonValueKind.True => true,
                        System.Text.Json.JsonValueKind.False => false,
                        // 少数模型会把布尔值写成字符串，这里一并兼容
                        System.Text.Json.JsonValueKind.String =>
                            bool.TryParse(prop.Value.GetString(), out bool b) && b,
                        _ => false,
                    };
                    parsed.Add((index, allowed));
                }
            }

            return parsed;
        }

        /// <summary>
        /// 取指定步骤的构建/测试许可。
        /// <para>
        /// 最后一步恒开放：它不受模型判定影响，避免模型把收尾验证判成 false，
        /// 导致整轮改动没有经过任何编译/测试校验。该判断必须在读取模型缓存之前完成。
        /// </para>
        /// <para>
        /// 其余步骤优先使用计划开始时由模型批量判定的结果；缓存缺失（模型判定失败，
        /// 或计划未经 <see cref="ExecutePlanAsync"/> 而直接调用步骤执行）时回退到关键词规则。
        /// </para>
        /// </summary>
        /// <param name="step">当前步骤。</param>
        /// <param name="plan">所属计划。</param>
        /// <param name="reason">允许原因；不允许或回退失败时为 null。</param>
        /// <returns>允许调用 build_solution / run_tests 时返回 true。</returns>
        private bool ResolveBuildPermission(AgentStep step, AgentTaskPlan plan, out string? reason)
        {
            reason = null;
            if (step == null || plan == null)
                return false;

            // ── 最后一步前置开放（默认开放）──
            // 判据复用 IsLastPlanStep，与 IsBuildAllowedForStep 的 last-step 分支同源，
            // 避免两处规则漂移。必须放在读缓存之前：缓存里的 false 来自模型判定，
            // 不允许它否决最后一步。
            if (IsLastPlanStep(step, plan))
            {
                reason = LocalizationService.Instance["agent.step.buildAllowedReasonLastStep"];
                return true;
            }

            if (_buildPermissionByStepIndex != null
                && _buildPermissionByStepIndex.TryGetValue(step.Index, out bool allowed))
            {
                if (!allowed)
                    return false;

                reason = LocalizationService.Instance["agent.step.buildAllowedReasonModel"];
                return true;
            }

            return IsBuildAllowedForStep(step, plan, out reason);
        }

        /// <summary>
        /// 判断步骤标题是否表达验证意图。
        /// 中文按子串匹配；英文按词边界匹配。
        /// </summary>
        internal static bool ContainsBuildIntent(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            foreach (string keyword in BuildIntentKeywordsZh)
            {
                if (text.Contains(keyword, StringComparison.Ordinal))
                    return true;
            }

            foreach (string keyword in BuildIntentKeywordsEn)
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(
                        text,
                        $@"(?<![A-Za-z]){System.Text.RegularExpressions.Regex.Escape(keyword)}(?![A-Za-z])",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 构建全量步骤清单文本（序号 + 标题 + stepId），作为独立 user 消息注入。
        /// <para>
        /// 模型在步骤提示里只能看到当前步，拿不到后续步骤标题与 stepId，
        /// 这份清单让它能判断「顺带完成了哪些后续步骤」并用 stepId 精确定位。
        /// 单步计划没有「后续步骤」概念，返回空字符串以免无谓占用上下文。
        /// </para>
        /// </summary>
        /// <param name="plan">当前计划。</param>
        /// <returns>清单文本；计划为空或只有一步时返回空字符串。</returns>
        private static string BuildPlanStepsOverview(AgentTaskPlan plan)
        {
            if (plan == null || plan.Steps.Count <= 1) return string.Empty;

            var sb = new StringBuilder();
            sb.AppendLine(string.Format(
                LocalizationService.Instance["agent.step.planStepsOverview"], plan.Steps.Count));
            foreach (var step in plan.Steps)
            {
                sb.AppendLine(string.Format(
                    LocalizationService.Instance["agent.step.planStepsOverviewItem"],
                    step.Index, step.Title, step.StepId));
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// 提取 plan.md 中“详细步骤”章节之前的非步骤内容。
        /// 优先按本地化章节标题定位；标题不一致时回退到首个步骤标题。
        /// </summary>
        /// <param name="planMd">完整 plan.md 文本。</param>
        /// <param name="plan">当前任务计划。</param>
        /// <returns>去除首尾空白后的前置内容；无法定位步骤章节时返回空字符串。</returns>
        internal static string ExtractPlanMdPreamble(string planMd, AgentTaskPlan plan)
        {
            if (string.IsNullOrWhiteSpace(planMd))
                return string.Empty;

            int endIdx = -1;
            string sectionHeading = LocalizationService.Instance["plan.md.section3Title"];
            if (!string.IsNullOrWhiteSpace(sectionHeading))
            {
                endIdx = planMd.IndexOf(sectionHeading, StringComparison.OrdinalIgnoreCase);
            }

            if (endIdx < 0)
            {
                var headingMatch = System.Text.RegularExpressions.Regex.Match(
                    planMd,
                    @"^#{1,6}\s*(?:\d+[\.、\s]*)?(?:详细步骤|实施步骤|Detailed Steps|Implementation Steps)\s*$",
                    System.Text.RegularExpressions.RegexOptions.Multiline |
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (headingMatch.Success)
                    endIdx = headingMatch.Index;
            }

            if (endIdx < 0 && plan?.Steps is { Count: > 0 })
                endIdx = FindPlanMdStepHeadingIndex(planMd, plan.Steps[0]);

            if (endIdx <= 0)
                return string.Empty;

            string preamble = planMd.Substring(0, endIdx).Trim();
            const int maxPreambleChars = 16000;
            if (preamble.Length > maxPreambleChars)
            {
                preamble = preamble.Substring(0, maxPreambleChars).TrimEnd()
                    + "\n\n... (计划前置内容已截断)";
            }

            return preamble;
        }

        private string BuildStepPrompt(AgentStep step, AgentTaskPlan plan,
            AgentContext context)
        {
            var sb = new StringBuilder();

            // ── 步骤推进语义（v1.1.14 精简）──
            // 步骤切换发生在同一 Agent 内部，user 消息只承载"当前该做哪一步"：
            //   1) plan 标题（同计划内恒定，最稳定，利于前缀缓存）
            //   2) 当前步骤标题：当前步骤 (n/N): 标题
            //   3) plan.md 中该步骤对应的章节（若有 plan.md）
            // 任务描述、累积上下文、缓存文件内容等由对话历史（上一步骤的
            // assistant/tool 结果）自然承接，不再逐步重发，避免每次步骤推进重复注入
            // 数十 KB 的冗余上下文。

            // 第1层：Plan 标题（同计划内所有步骤完全相同，最稳定）
            // ── 该 user 消息即「当前任务目标」──
            //   EditAgent 走 BuildContextAwareMessages(..., deduplicateCurrentUser: false)，
            //   步骤提示是**新追加**的 user，不会经过 Handoff 分支的
            //   ApplyCurrentUserQuestionPrefix，也不会经过 AddUserMessage（步骤提示不入 _entries）。
            //   因此必须在此处显式打标：上下文最长、身份刚切换，历史里堆着源 Agent 的
            //   user 轮次与工具记录，没有该标记时模型容易把中间内容误当成本轮目标。
            sb.Append(LocalizationService.Instance["system.agent.handoffTaskGoalPrefix"]);
            sb.AppendLine(string.Format(AiPrompts.EditStepPromptPrefix, plan.Title));
            sb.AppendLine();

            // 第2层：当前步骤标题（每步唯一变化的部分）
            sb.AppendLine(string.Format(
                LocalizationService.Instance["agent.step.currentStepPrompt"],
                step.Index, plan.Steps.Count, step.Title));
            sb.AppendLine();

            // 第3层：plan.md 中当前步骤对应的章节详情
            bool sectionInjected = false;
            string? planFilePath = context.PlanFilePath ?? plan.PlanFilePath;
            if (!string.IsNullOrEmpty(planFilePath) && File.Exists(planFilePath))
            {
                try
                {
                    string planMd = File.ReadAllText(planFilePath);
                    if (planMd.Length > 0)
                    {
                        string stepSection = ExtractPlanMdStepSection(planMd, step);
                        if (!string.IsNullOrEmpty(stepSection))
                        {
                            sb.AppendLine(string.Format(
                                LocalizationService.Instance["agent.step.planMdDetail"], step.Index));
                            sb.AppendLine(stepSection);
                            sb.AppendLine();
                            sectionInjected = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[EditAgent] 读取 plan.md 章节失败: {ex.Message}");
                }
            }

            // 运行时新增的步骤没有 plan.md 章节，Description 是其唯一细节来源：
            // 不注入的话模型只看得到一行标题，等于让它自己编实现细节。
            if (!sectionInjected && !string.IsNullOrWhiteSpace(step.Description))
            {
                sb.AppendLine(LocalizationService.Instance["agent.step.descriptionDetail"]);
                sb.AppendLine(step.Description);
                sb.AppendLine();
            }

            // 第4层：复用对话历史的约束（每步恒定，置于尾部不影响前缀缓存）
            // 代码记忆功能移除后，跨步骤的文件内容只能靠对话历史中的 read_file 结果承接，
            // 显式提示模型优先复用，避免它重新读取未变化的文件。
            sb.AppendLine(LocalizationService.Instance["agent.step.reuseHistoryHint"]);
            sb.AppendLine();

            // 第5层：是否验证由计划开始时模型批量判定的许可 + 用户跳过意图共同决定。
            if (UserPromptSaysSkipBuild(_lastUserMessage))
            {
                sb.AppendLine(LocalizationService.Instance["agent.step.buildSkippedByUserHint"]);
            }
            else if (ResolveBuildPermission(step, plan, out string? buildReason))
            {
                sb.AppendLine(string.Format(
                    LocalizationService.Instance["agent.step.buildAllowedHint"],
                    buildReason));
            }
            else
            {
                sb.AppendLine(LocalizationService.Instance["agent.step.buildBlockedHint"]);
            }

            return sb.ToString();
        }

        /// <summary>
        /// 从 plan.md 中提取当前步骤对应的章节内容。
        /// 匹配策略：按步骤索引号（如 "步骤 1"、"Step 1"、"1."）定位到下一个同级/上级标题。
        /// </summary>
        private static string ExtractPlanMdStepSection(string planMd, AgentStep step)
        {
            int startIdx = FindPlanMdStepHeadingIndex(planMd, step);
            if (startIdx < 0)
                return string.Empty;

            // 从该步骤标题的下一行开始提取
            int contentStart = planMd.IndexOf('\n', startIdx);
            if (contentStart < 0) return string.Empty;
            contentStart++; // 跳过换行符

            // 找到下一个 ## 或 ### 或 #### 标题作为结束边界
            int endIdx = planMd.Length;
            var headerPattern = System.Text.RegularExpressions.Regex.Match(
                planMd, @"^#{2,4}\s", System.Text.RegularExpressions.RegexOptions.Multiline);
            
            // 使用逐行扫描找下一个标题
            int searchStart = contentStart;
            int nextHeader = planMd.IndexOf("\n##", searchStart, StringComparison.Ordinal);
            if (nextHeader < 0) nextHeader = planMd.IndexOf("\r\n##", searchStart, StringComparison.Ordinal);
            if (nextHeader >= 0) endIdx = nextHeader;
            
            // 也检查 ### 和 ####
            int nextH3 = planMd.IndexOf("\n###", searchStart, StringComparison.Ordinal);
            if (nextH3 < 0) nextH3 = planMd.IndexOf("\r\n###", searchStart, StringComparison.Ordinal);
            if (nextH3 >= 0 && nextH3 < endIdx) endIdx = nextH3;
            
            int nextH4 = planMd.IndexOf("\n####", searchStart, StringComparison.Ordinal);
            if (nextH4 < 0) nextH4 = planMd.IndexOf("\r\n####", searchStart, StringComparison.Ordinal);
            if (nextH4 >= 0 && nextH4 < endIdx) endIdx = nextH4;

            string section = planMd.Substring(contentStart, endIdx - contentStart).Trim();
            
            // 截断过长内容
            const int maxSectionChars = 3000;
            if (section.Length > maxSectionChars)
            {
                int boundary = section.LastIndexOf("\n\n", maxSectionChars, StringComparison.Ordinal);
                if (boundary > maxSectionChars / 2)
                    section = section.Substring(0, boundary).TrimEnd() + "\n\n... (章节内容已截断)";
                else
                    section = section.Substring(0, maxSectionChars) + "\n... (章节内容已截断)";
            }

            return section;
        }

        /// <summary>
        /// 定位 plan.md 中某个步骤标题的起始位置。
        /// </summary>
        /// <param name="planMd">完整 plan.md 文本。</param>
        /// <param name="step">待定位步骤。</param>
        /// <returns>标题起始索引；未找到时返回 -1。</returns>
        private static int FindPlanMdStepHeadingIndex(string planMd, AgentStep step)
        {
            if (string.IsNullOrWhiteSpace(planMd) || step == null)
                return -1;

            // 标题优先：运行时增删步骤会让 Index 重排，而 plan.md 里的编号仍是旧顺序。
            if (!string.IsNullOrWhiteSpace(step.Title))
            {
                var titleHeading = System.Text.RegularExpressions.Regex.Match(
                    planMd,
                    @"^#{2,4}\s.*" + System.Text.RegularExpressions.Regex.Escape(step.Title.Trim()),
                    System.Text.RegularExpressions.RegexOptions.Multiline);
                if (titleHeading.Success)
                    return titleHeading.Index;
            }

            var patterns = new[]
            {
                $"#### 步骤 {step.Index}:", $"#### 步骤 {step.Index}：",
                $"#### Step {step.Index}:", $"#### Step {step.Index}.",
                $"#### {step.Index}.", $"#### {step.Index} ",
                $"### 步骤 {step.Index}:", $"### 步骤 {step.Index}：",
                $"### Step {step.Index}:", $"### Step {step.Index}.",
                $"### {step.Index}.", $"### {step.Index} ",
            };

            foreach (string pattern in patterns)
            {
                int idx = planMd.IndexOf(pattern, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                    return idx;
            }

            return -1;
        }

        #endregion

        #region Helpers

        private static AgentTaskPlan CreateSingleStepPlan(string userMessage)
        {
            bool isReadOnlyExecution = IsReadOnlyExecutionRequest(userMessage);
            string stepTitle = isReadOnlyExecution
                ? LocalizationService.Instance["agent.step.executeReadOnlyCommand"]
                : LocalizationService.Instance["agent.step.analyzeAndModify"];

            return new AgentTaskPlan
            {
                Intent = isReadOnlyExecution ? AgentIntent.QandA : AgentIntent.CodeChange,
                Title = isReadOnlyExecution
                    ? LocalizationService.Instance["agent.step.executeReadOnlyCommand"]
                    : LocalizationService.Instance["agent.step.executeCodeChange"],
                Steps = new List<AgentStep>
                {
                    new AgentStep
                    {
                        Index = 1,
                        Title = stepTitle,
                        Description = userMessage,
                        RequiresApproval = false,
                    }
                },
            };
        }

        /// <summary>
        /// 识别“运行命令以读取/输出内容”的只读执行请求。
        /// 这类任务允许执行终端命令，但禁止任何文件写入，避免把输出内容误落地为代码文件。
        /// </summary>
        private static bool IsReadOnlyExecutionRequest(string? message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            string text = message.Trim();

            bool hasExecutionIntent =
                text.Contains("运行", StringComparison.OrdinalIgnoreCase)
                || text.Contains("执行", StringComparison.OrdinalIgnoreCase)
                || text.Contains("终端命令", StringComparison.OrdinalIgnoreCase)
                || text.Contains("python", StringComparison.OrdinalIgnoreCase)
                || text.Contains("powershell", StringComparison.OrdinalIgnoreCase)
                || text.Contains("script", StringComparison.OrdinalIgnoreCase)
                || text.Contains("run ", StringComparison.OrdinalIgnoreCase)
                || text.Contains("execute ", StringComparison.OrdinalIgnoreCase);

            bool hasReadOrOutputIntent =
                text.Contains("读取", StringComparison.OrdinalIgnoreCase)
                || text.Contains("读出", StringComparison.OrdinalIgnoreCase)
                || text.Contains("查看", StringComparison.OrdinalIgnoreCase)
                || text.Contains("显示", StringComparison.OrdinalIgnoreCase)
                || text.Contains("输出", StringComparison.OrdinalIgnoreCase)
                || text.Contains("打印", StringComparison.OrdinalIgnoreCase)
                || text.Contains("read ", StringComparison.OrdinalIgnoreCase)
                || text.Contains("output ", StringComparison.OrdinalIgnoreCase)
                || text.Contains("print ", StringComparison.OrdinalIgnoreCase)
                || text.Contains("show ", StringComparison.OrdinalIgnoreCase);

            bool hasWriteIntent =
                text.Contains("修改", StringComparison.OrdinalIgnoreCase)
                || text.Contains("更改", StringComparison.OrdinalIgnoreCase)
                || text.Contains("创建", StringComparison.OrdinalIgnoreCase)
                || text.Contains("新建", StringComparison.OrdinalIgnoreCase)
                || text.Contains("写入", StringComparison.OrdinalIgnoreCase)
                || text.Contains("保存", StringComparison.OrdinalIgnoreCase)
                || text.Contains("替换", StringComparison.OrdinalIgnoreCase)
                || text.Contains("删除", StringComparison.OrdinalIgnoreCase)
                || text.Contains("实现", StringComparison.OrdinalIgnoreCase)
                || text.Contains("修复", StringComparison.OrdinalIgnoreCase)
                || text.Contains("create", StringComparison.OrdinalIgnoreCase)
                || text.Contains("write", StringComparison.OrdinalIgnoreCase)
                || text.Contains("save", StringComparison.OrdinalIgnoreCase)
                || text.Contains("modify", StringComparison.OrdinalIgnoreCase)
                || text.Contains("change", StringComparison.OrdinalIgnoreCase)
                || text.Contains("update", StringComparison.OrdinalIgnoreCase)
                || text.Contains("delete", StringComparison.OrdinalIgnoreCase)
                || text.Contains("fix", StringComparison.OrdinalIgnoreCase);

            return hasExecutionIntent && hasReadOrOutputIntent && !hasWriteIntent;
        }

        /// <summary>
        /// 获取最近一次适合直接呈现给用户的工具原始输出。
        /// </summary>
        private static string? GetLastUserFacingToolOutput(List<ChatApiMessage> messages)
        {
            return messages
                .LastOrDefault(m => string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(m.Name, "run_in_terminal", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(m.Name, "read_file", StringComparison.OrdinalIgnoreCase)))
                ?.Content;
        }

        /// <summary>
        /// 组装统一工具步骤结果，确保模型摘要没有覆盖或省略用户要求的原始工具输出。
        /// </summary>
        private static string BuildToolStepContent(
            string? aiResult,
            string? rawToolOutput)
        {
            string summary = aiResult?.Trim() ?? string.Empty;
            string raw = rawToolOutput?.Trim() ?? string.Empty;

            if (raw.Length == 0)
                return summary;

            if (summary.Length == 0)
                return raw;

            // 模型已经完整携带原始输出时，不再重复附加。
            if (ContainsNormalized(summary, raw))
                return summary;

            return summary
                + "\n\n--- 完整工具输出 ---\n"
                + raw
                + "\n--- 完整工具输出结束 ---";
        }

        private static bool ContainsNormalized(string haystack, string needle)
        {
            if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle))
                return false;

            string Normalize(string value)
            {
                return value
                    .Replace("\r\n", "\n")
                    .Replace("\r", "\n")
                    .Trim();
            }

            return Normalize(haystack).Contains(
                Normalize(needle),
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 取消当前任务。
        /// </summary>
        public void Cancel()
        {
            _agentCts?.Cancel();
            AddLog("WARN", LocalizationService.Instance["edit.summary.cancelled"]);
        }

        private void NotifyPlanUpdated()
        {
            try
            {
                var plan = CurrentPlan;
                if (plan == null) return;

                // 传快照而非活对象：订阅方（UI）是 fire-and-forget 地切到主线程后才读取步骤，
                // 那一刻后台线程可能仍在增删步骤，共享同一个 List<AgentStep> 会并发读写抛异常，
                // 而 UI 侧的 catch 只记一条警告，最终表现为任务面板静默停更。
                PlanUpdated?.Invoke(CreatePlanSnapshot(plan));
            }
            catch { }
        }

        /// <summary>
        /// 创建当前计划的渲染快照，供订阅方跨线程安全读取。
        /// </summary>
        /// <param name="plan">要复制的计划（后台线程正在修改的活对象）。</param>
        /// <returns>字段已复制、与后续后台写入互不影响的新计划对象。</returns>
        private static AgentTaskPlan CreatePlanSnapshot(AgentTaskPlan plan)
        {
            return new AgentTaskPlan
            {
                PlanId = plan.PlanId,
                // 修订号必须原样带出，否则 UI 无法判断结构是否已变化
                StructureRevision = plan.StructureRevision,
                Intent = plan.Intent,
                Title = plan.Title,
                TaskDescription = plan.TaskDescription,
                CurrentStepIndex = plan.CurrentStepIndex,
                IsCompleted = plan.IsCompleted,
                FinalBuildSucceeded = plan.FinalBuildSucceeded,
                IsCancelled = plan.IsCancelled,
                PlanFilePath = plan.PlanFilePath,
                Source = plan.Source,
                // 步骤与文件变更逐项新建：UI 会遍历这两个列表，共享元素引用等于跨线程读可变状态
                Steps = plan.Steps.Select(s => new AgentStep
                {
                    StepId = s.StepId,
                    Index = s.Index,
                    Title = s.Title,
                    Description = s.Description,
                    Status = s.Status,
                    ResultSummary = s.ResultSummary,
                    RequiresApproval = s.RequiresApproval,
                    PendingCommand = s.PendingCommand,
                    AiResponse = s.AiResponse,
                }).ToList(),
                ChangedFiles = plan.ChangedFiles.Select(f => new FileChangeSummary
                {
                    FilePath = f.FilePath,
                    LinesAdded = f.LinesAdded,
                    LinesRemoved = f.LinesRemoved,
                    BriefDescription = f.BriefDescription,
                    NewContent = f.NewContent,
                    OriginalContent = f.OriginalContent,
                }).ToList(),
            };
        }

        /// <summary>
        /// 通过 Toast 通知用户计划执行结果。
        /// </summary>
        private void NotifyPlanCompletionViaToast(AgentTaskPlan plan)
        {
            try
            {
                var toastService = CompositionRoot.GetServiceOrDefault<ToastNotificationService>();
                if (toastService == null)
                    return;

                int completed = plan.Steps.Count(s => s.Status == AgentStepStatus.Completed);
                int failed = plan.Steps.Count(s => s.Status == AgentStepStatus.Failed);
                int total = plan.Steps.Count;

                if (plan.IsCancelled)
                {
                    toastService.Show(
                        "DeepSeek",
                        string.Format(LocalizationService.Instance["toast.taskCancelled"], completed, total));
                    return;
                }

                // ── 编译存在问题且即将移交 Build 修复：本阶段不通知 ──
                // 完成通知统一由 Ask Agent 在最终总结生成后弹出，避免“任务完成”的误提示。
                if (RequiresBuildRepairToast(HasBuildWarningsInLogs(), ShouldSkipAutoBuild()))
                    return;

                // ── 普通代码任务会继续移交 Ask 出总结：这里不提前通知 ──
                // 只有无 Ask 移交的只读/输出任务（QandA）才在此通知执行结果。
                if (plan.Intent != AgentIntent.QandA)
                    return;

                if (plan.IsCompleted && failed == 0)
                {
                    toastService.Show(
                        "DeepSeek",
                        string.Format(LocalizationService.Instance["toast.taskComplete"], completed, total));
                }
                else if (plan.IsCompleted && failed > 0)
                {
                    toastService.Show(
                        "DeepSeek",
                        string.Format(LocalizationService.Instance["toast.taskPartialComplete"], completed, total, failed));
                }
            }
            catch
            {
                // Toast 通知失败不应影响主流程
            }
        }

        /// <summary>
        /// 判断是否应推迟“任务完成”通知：最终构建存在编译问题且即将移交 Build 修复时，
        /// 只提示“正在修复”，避免给用户已完成的错觉。
        /// </summary>
        internal static bool RequiresBuildRepairToast(bool hasBuildWarnings, bool skipAutoBuild)
        {
            return hasBuildWarnings && !skipAutoBuild;
        }

        /// <summary>
        /// 判断 Edit Agent 结束后是否自动移交 Build Agent。
        ///
        /// 此方法只用于 Edit 收尾的自动 Handoff，不参与初始请求路由；
        /// 用户在开头要求“修复编译错误”时仍可直接进入 Build Agent。
        ///
        /// 是否执行验证由 AI 根据任务自行判断：
        /// - 没有执行验证：尊重 AI 判断，不移交；
        /// - 测试或构建明确失败：移交 Build Agent；
        /// - 测试或构建明确成功：交给 Ask Agent 总结。
        /// 明确失败的测试不能被后续编译成功覆盖。
        /// </summary>
        internal static bool ShouldAutoHandoffToBuildAfterEdit(
            bool hasFileChanges,
            bool didAttemptBuild,
            bool? lastBuildSucceeded,
            bool skipAutoBuild,
            bool didAttemptTests = false,
            bool? lastTestsPassed = null)
        {
            if (skipAutoBuild || !hasFileChanges)
                return false;

            // 只有真实触发且失败的验证才进入 Build 修复。
            // 未调用验证工具、测试无有效结论但 AI 未选择构建，均不算失败。
            bool testsFailed = didAttemptTests && lastTestsPassed == false;
            bool buildFailed = didAttemptBuild && lastBuildSucceeded == false;
            return testsFailed || buildFailed;
        }

        /// <summary>
        /// 确定 Handoff 目标：AI 动态移交优先；文件修改后的构建状态决定是否移交 Build Agent；
        /// 无文件变更时跳过构建和 Build 移交，交给 Ask Agent 总结。
        /// </summary>
        private AgentHandoff ResolveHandoff(AgentTaskPlan plan)
        {
            bool hasFileChanges = plan.ChangedFiles.Count > 0;
            bool skipBuild = ShouldSkipAutoBuild();
            bool shouldHandoffToBuild = ShouldAutoHandoffToBuildAfterEdit(
                hasFileChanges,
                _didAttemptBuild,
                _lastBuildSucceeded,
                skipBuild,
                _didAttemptTests,
                _lastTestsPassed);

            // ── AI 动态移交优先，但 Build 移交仍受最终构建状态约束 ──
            if (PendingHandoffRequest != null)
            {
                var requestedHandoff = ConvertHandoffRequestToHandoff(PendingHandoffRequest);
                if (requestedHandoff.TargetAgent == AgentType.Build && !shouldHandoffToBuild)
                    return BuildSummaryHandoff(plan);

                return requestedHandoff;
            }

            // ── 纯只读/输出任务（QandA 意图、未产生文件变更且无构建警告）：不再移交 Ask ──
            // 直接返回 Edit Agent 的最终回复作为结果（例如用户要求运行命令并输出内容）。
            // 其余任务（包括仅执行 git/终端写操作、无文件变更的 Edit 任务）仍移交 Ask 出总结，
            // AskAgent 已支持基于步骤摘要为空变更场景生成执行结果总结。
            if (ShouldSkipAskSummaryHandoff(plan, HasBuildWarningsInLogs()))
            {
                AddLog("INFO", LocalizationService.Instance["agent.log.editReadOnlyOutputSkippedAsk"]);
                return null;
            }

            if (shouldHandoffToBuild)
                return BuildBuildHandoff();

            if (skipBuild && hasFileChanges)
            {
                AddLog("INFO", LocalizationService.Instance[
                    UserPromptSaysSkipBuild(_lastUserMessage)
                        ? "agent.edit.autoBuildDisabledByUser"
                        : "agent.edit.autoBuildDisabledSkip"]);
            }

            return BuildSummaryHandoff(plan);
        }

        /// <summary>
        /// 判断是否应跳过移交 Ask 生成总结。
        /// 只跳过“纯只读/输出执行任务”（QandA 意图、无文件变更、无构建警告）；
        /// 普通代码修改任务即使因 Git/终端操作导致 ChangedFiles 为空，也必须移交 Ask 出总结。
        /// </summary>
        internal static bool ShouldSkipAskSummaryHandoff(AgentTaskPlan plan, bool hasBuildWarnings)
        {
            return plan != null
                && plan.ChangedFiles.Count == 0
                && !hasBuildWarnings
                && plan.Intent == AgentIntent.QandA;
        }

        /// <summary>
        /// 构建移交 Build Agent 执行编译验证的 Handoff。
        /// </summary>
        private AgentHandoff BuildBuildHandoff()
        {
            var L = LocalizationService.Instance;
            var prompt = new StringBuilder();
            prompt.AppendLine(L["agent.edit.handoffBuildPrompt"]);

            // 把最近的测试结果一并带给 Build Agent：测试失败时它需要据此定位问题，
            // 而不是从零再跑一遍同样的测试。
            if (!string.IsNullOrWhiteSpace(_lastDirectTestResult))
            {
                prompt.AppendLine();
                prompt.AppendLine(L["agent.edit.handoffTestResultHeader"]);
                prompt.AppendLine(TruncateBuildResultForHandoff(_lastDirectTestResult!));
            }

            if (!string.IsNullOrWhiteSpace(_lastDirectBuildResult))
            {
                prompt.AppendLine();
                prompt.AppendLine(L["agent.edit.handoffBuildResultHeader"]);
                prompt.AppendLine(TruncateBuildResultForHandoff(_lastDirectBuildResult!));
                prompt.AppendLine();
                prompt.AppendLine(L["agent.edit.handoffBuildNoRebuildRule"]);
            }

            return new AgentHandoff
            {
                Label = L["agent.edit.handoffBuildLabel"],
                TargetAgent = AgentType.Build,
                Prompt = prompt.ToString().TrimEnd(),
                AutoSend = true,
                ShowContinueOn = false,
            };
        }

        /// <summary>
        /// 截断过长的构建输出，仅保留首尾关键片段，避免把海量编译日志
        /// 写入 Handoff/Ask 总结或 UI。完整输出请查看 VS 构建输出 / Error List。
        /// </summary>
        internal static string TruncateBuildResultForHandoff(string buildResult, int maxChars = 8000)
        {
            string trimmed = buildResult?.Trim() ?? string.Empty;
            if (trimmed.Length <= maxChars)
                return trimmed;

            const int headChars = 3000;
            int tailChars = Math.Max(0, maxChars - headChars);
            string head = trimmed.Substring(0, Math.Min(headChars, trimmed.Length));
            string tail = trimmed.Substring(trimmed.Length - Math.Min(tailChars, trimmed.Length));
            return head
                + "\n\n...(构建输出过长，已截断，完整内容请查看 VS 构建输出 / Error List)...\n\n"
                + tail;
        }

        /// <summary>
        /// 构建移交 Ask Agent 生成总结的 Handoff。
        /// Edit/Build 共用 BuildAgent.CreateAskSummaryHandoff，统一进入 summary-only 终态路径。
        /// </summary>
        private AgentHandoff BuildSummaryHandoff(AgentTaskPlan plan)
        {
            var L = LocalizationService.Instance;
            string prompt = plan.IsCancelled
                ? L["edit.summary.cancelled"]
                : L["agent.summary.handoffUserPrompt"];
            return BuildAgent.CreateAskSummaryHandoff(prompt);
        }

        /// <summary>
        /// 构建执行结果摘要（用于 AgentResult.Content，使 Handoff 合并时 UI 可见执行结果）。
        /// 与 BuildSummaryHandoff 不同，此摘要面向用户展示（而非作为 Agent prompt）。
        /// </summary>
        private string BuildExecutionSummary(AgentTaskPlan? plan)
        {
            if (plan == null) return string.Empty;

            var L = LocalizationService.Instance;
            var sb = new StringBuilder();

            // 步骤完成情况
            if (plan.Steps.Count > 0)
            {
                int completed = plan.Steps.Count(s => s.Status == AgentStepStatus.Completed);
                int failed = plan.Steps.Count(s => s.Status == AgentStepStatus.Failed);
                int skipped = plan.Steps.Count(s => s.Status == AgentStepStatus.Skipped);

                sb.AppendLine(L.Format("edit.summary.executionHeader", plan.Title, 
                    $" {completed} / Error: {failed} /  {skipped}"));
            }

            // 文件变更
            if (plan.ChangedFiles.Count > 0)
            {
                var mergedFiles = plan.ChangedFiles
                    .GroupBy(c => NormalizePath(c.FilePath), StringComparer.OrdinalIgnoreCase)
                    .Select(g => new
                    {
                        FileName = Path.GetFileName(g.First().FilePath),
                        LinesAdded = g.Sum(c => c.LinesAdded),
                        LinesRemoved = g.Sum(c => c.LinesRemoved),
                    })
                    .ToList();

                sb.AppendLine(L.Format("edit.summary.fileCountWithValue",
                    L["edit.summary.fileCount"], mergedFiles.Count.ToString()));
                foreach (var file in mergedFiles)
                {
                    sb.AppendLine($"  - `{file.FileName}` (+{file.LinesAdded} -{file.LinesRemoved})");
                }
            }
            else
            {
                sb.AppendLine(L.Format("edit.summary.fileCountWithValue",
                    L["edit.summary.fileCount"], "0"));
            }

            // 构建结果
            if (HasBuildWarningsInLogs())
            {
                sb.AppendLine(LocalizationService.Instance["agent.log.buildWarningInSummary"]);
            }
            else
            {
                sb.AppendLine(LocalizationService.Instance["agent.log.buildPassInSummary"]);
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// 构建最终回复内容：纯只读/终端任务（无文件变更）直接沿用 AI 的最终回复，
        /// 避免被“变更总结”形式的 Handoff 覆盖；有文件变更时仍使用执行结果摘要。
        /// </summary>
        private string BuildFinalContent(AgentTaskPlan plan, bool hasNoFileChanges)
        {
            if (!hasNoFileChanges)
                return BuildExecutionSummary(plan);

            var completedStep = plan.Steps.LastOrDefault(s => s.Status == AgentStepStatus.Completed);
            if (completedStep != null && !string.IsNullOrWhiteSpace(completedStep.AiResponse))
                return completedStep.AiResponse.Trim();

            return BuildExecutionSummary(plan);
        }

        #endregion

        #region Project Integration Helpers

        /// <summary>
        /// 将新建文件添加到 Visual Studio 解决方案的项目中。
        /// 如果文件已存在于项目中，则跳过。
        /// </summary>
        private static async Task AddFileToProjectAsync(string filePath, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return;
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return;

            await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

            try
            {
                var dteService = Microsoft.VisualStudio.Shell.ServiceProvider.GlobalProvider
                    .GetService(typeof(EnvDTE.DTE));
                if (dteService is not EnvDTE.DTE dte || dte.Solution == null || !dte.Solution.IsOpen)
                    return;

                // 遍历所有项目，找到包含该文件路径的最佳匹配项目
                string? fileDir = Path.GetDirectoryName(filePath);
                EnvDTE.Project? bestProject = null;
                string? bestProjectDir = null;

                foreach (EnvDTE.Project project in dte.Solution.Projects)
                {
                    try
                    {
                        string? projectDir = Path.GetDirectoryName(project.FullName);
                        if (projectDir == null) continue;

                        // 检查文件是否已经在项目中
                        foreach (EnvDTE.ProjectItem item in project.ProjectItems)
                        {
                            try
                            {
                                for (short i = 1; i <= item.FileCount; i++)
                                {
                                    if (string.Equals(item.get_FileNames(i), filePath,
                                        StringComparison.OrdinalIgnoreCase))
                                        return; // 文件已在项目中
                                }
                            }
                            catch { }
                        }

                        // 优先匹配目录更深的项目（更具体的项目）
                        if (fileDir != null && fileDir.StartsWith(projectDir, StringComparison.OrdinalIgnoreCase)
                            && (bestProjectDir == null || projectDir.Length > bestProjectDir.Length))
                        {
                            bestProject = project;
                            bestProjectDir = projectDir;
                        }
                    }
                    catch { }
                }

                if (bestProject != null)
                {
                    bestProject.ProjectItems.AddFromFile(filePath);
                    Logger.Info($"[EditAgent]  已将文件加入项目: {Path.GetFileName(filePath)} → {bestProject.Name}");
                }
                else
                {
                    Logger.Warn($"[EditAgent] 未找到合适的项目来添加文件: {Path.GetFileName(filePath)}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[EditAgent] 添加文件到项目失败: {ex.Message}");
            }
        }

        #endregion

        /// <summary>
        /// 智能检测验证结果中是否真的存在编译/构建失败。
        /// 
        /// 与简单关键词匹配不同，此方法会排除 AI 自然语言中的否定表述
        /// <summary>
        /// 检查执行日志中是否有编译警告或失败信号。
        /// 仅匹配明确的构建失败标记（错误代码、构建摘要行），避免
        /// 因日志中包含 "build"/"Build"/"Error: " 等通用词而产生误判。
        /// 用于判断是否应建议 Handoff 到 Build Agent。
        /// </summary>
        private bool HasBuildWarningsInLogs()
        {
            // 本轮已有明确构建结果时，以最后一次构建为准，避免旧失败记录覆盖后续成功。
            if (_lastBuildSucceeded == true)
                return false;
            if (_lastBuildSucceeded == false)
                return true;

            foreach (var log in _logs)
            {
                // ── 检查 WARN / ERROR 级别日志，以及 INFO 级别中包含构建失败标记的日志 ──
                bool isRelevantLevel = log.Level == "WARN" || log.Level == "ERROR" || log.Level == "INFO";
                if (!isRelevantLevel) continue;

                string msg = log.Message ?? string.Empty;

                // ── 明确的构建/编译失败标记（含 Error: 前缀）──
                if (msg.Contains("Error: 构建失败") || msg.Contains("Error: 编译失败")
                    || msg.Contains("Error: build") || msg.Contains("Error: Build")
                    || msg.Contains("Error: CMake") || msg.Contains("Error: MSBuild"))
                    return true;

                // ── 编译器/MSBuild 错误代码 ──
                if (System.Text.RegularExpressions.Regex.IsMatch(msg,
                    @"\berror\s+(CS|C|LNK|MSB|BC|FS|TS|RUST)\d+\b",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    return true;

                // ── MSBuild 摘要失败模式 ──
                if (msg.Contains("Build FAILED"))
                    return true;

                // ── 本地化构建失败关键词（精确匹配，避免 "build" 误判）──
                if (msg.Contains("构建失败") || msg.Contains("编译失败")
                    || msg.Contains("build failed") || msg.Contains("Build failed"))
                    return true;

                // ── CMake 构建失败 ──
                if (msg.Contains("CMake build failed") || msg.Contains("CMake 构建失败"))
                    return true;

                // ── 非零退出码（构建进程异常退出）──
                if (System.Text.RegularExpressions.Regex.IsMatch(msg,
                    @"exit code:\s*[1-9]\d*",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    return true;

                // ── 最终编译验证的警告日志（中/英文 locale）──
                if (msg.Contains("最终编译存在问题") || msg.Contains("最终编译异常")
                    || msg.Contains("最终编译失败")
                    || msg.Contains("Final build has issues")
                    || msg.Contains("Final build exception")
                    || msg.Contains("Final build failed"))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 判断是否应跳过自动编译（整合设置和用户提示两个维度）。
        /// 1. 用户设置：DeepSeekOptionsPage.Instance.EnableAutoBuild 为 false
        /// 2. 用户提示：原始消息中包含"不要编译""跳过构建""don't build"等短语
        /// </summary>
        private bool ShouldSkipAutoBuild()
        {
            // 维度1：检查用户设置
            if (!(Settings.DeepSeekOptionsPage.Instance?.EnableAutoBuild ?? true))
                return true;

            // 维度2：检查用户提示中的意图
            return UserPromptSaysSkipBuild(_lastUserMessage);
        }

        /// <summary>
        /// 检查用户原始消息中是否包含跳过构建的意图。
        /// 支持中/英文关键词匹配。
        /// </summary>
        internal static bool UserPromptSaysSkipBuild(string? userMessage)
        {
            if (string.IsNullOrWhiteSpace(userMessage))
                return false;

            string msg = userMessage;

            // ── 中文关键词 ──
            if (msg.Contains("不要编译") || msg.Contains("不要构建")
                || msg.Contains("别编译") || msg.Contains("别构建")
                || msg.Contains("跳过编译") || msg.Contains("跳过构建")
                || msg.Contains("不编译") || msg.Contains("不构建")
                || msg.Contains("无需编译") || msg.Contains("无需构建")
                || msg.Contains("不用编译") || msg.Contains("不用构建")
                || msg.Contains("禁止编译") || msg.Contains("禁止构建")
                || msg.Contains("免编译") || msg.Contains("免构建"))
                return true;

            // ── 英文关键词 ──
            string lower = msg.ToLowerInvariant();
            if (lower.Contains("don't build") || lower.Contains("do not build")
                || lower.Contains("skip build") || lower.Contains("skip the build")
                || lower.Contains("no build") || lower.Contains("without build")
                || lower.Contains("without building") || lower.Contains("don't compile")
                || lower.Contains("do not compile") || lower.Contains("skip compile")
                || lower.Contains("no compile") || lower.Contains("without compile")
                || lower.Contains("without compiling") || lower.Contains("don't run build"))
                return true;

            return false;
        }

        #region Memory — 步骤摘要写入会话记忆

        /// <summary>
        /// 将单个步骤的完成摘要写入会话记忆，供 Ask Agent 最终汇总使用。
        /// </summary>
        private async Task SaveStepSummaryToMemoryAsync(AgentStep step, AgentTaskPlan plan, AgentContext context)
        {
            if (MemoryService == null) return;

            try
            {
                string? sessionId = BuiltInTools?.CurrentSessionId;
                string stepSummary = BuildStepSummaryMarkdown(step, plan);
                string fileName = $"step-{step.Index:D2}-summary.md";

                // 先检查文件是否已存在（防止重复写入）
                try
                {
                    await MemoryService.ViewAsync(MemoryScope.Session, fileName, sessionId, context.SolutionPath);
                    // 文件已存在，先删除再重新创建（内容可能已更新）
                    await MemoryService.DeleteAsync(MemoryScope.Session, fileName, sessionId, context.SolutionPath);
                    await MemoryService.CreateAsync(MemoryScope.Session, fileName,
                        stepSummary, sessionId, context.SolutionPath);
                }
                catch (FileNotFoundException)
                {
                    // 文件不存在，创建新文件
                    await MemoryService.CreateAsync(MemoryScope.Session, fileName,
                        stepSummary, sessionId, context.SolutionPath);
                }

                AddLog("INFO", $"[Memory] {LocalizationService.Instance.Format("agent.log.memoryStepSummaryWritten", step.Index, fileName)}");
            }
            catch (Exception ex)
            {
                AddLog("WARN", $"[Memory] {LocalizationService.Instance.Format("agent.log.memoryStepSummaryFailed", ex.Message)}");
            }
        }

        /// <summary>
        /// 计划全部完成后，将聚合摘要写入会话记忆。
        /// </summary>
        private async Task SaveFinalPlanSummaryToMemoryAsync(AgentTaskPlan plan, AgentContext context)
        {
            if (MemoryService == null) return;

            try
            {
                string? sessionId = BuiltInTools?.CurrentSessionId;
                string finalSummary = BuildFinalPlanSummaryMarkdown(plan);
                string fileName = "plan-final-summary.md";

                await MemoryService.CreateAsync(MemoryScope.Session, fileName,
                    finalSummary, sessionId, context.SolutionPath);

                AddLog("INFO", $"[Memory] {LocalizationService.Instance.Format("agent.log.memoryFinalSummaryWritten", fileName)}");
            }
            catch (Exception ex)
            {
                // 文件可能已存在，删除旧文件后重新创建
                try
                {
                    string? sessionId = BuiltInTools?.CurrentSessionId;
                    await MemoryService.DeleteAsync(MemoryScope.Session, "plan-final-summary.md",
                        sessionId, context.SolutionPath);
                    await MemoryService.CreateAsync(MemoryScope.Session, "plan-final-summary.md",
                        BuildFinalPlanSummaryMarkdown(plan),
                        sessionId, context.SolutionPath);
                }
                catch
                {
                    AddLog("WARN", $"[Memory] {LocalizationService.Instance.Format("agent.log.memoryFinalSummaryFailed", ex.Message)}");
                }
            }
        }

        /// <summary>
        /// v1.1.11: 清理上一次计划遗留的步骤摘要和最终摘要记忆文件。
        /// 在 ExecutePlanAsync 开始时调用，防止新旧计划摘要混在一起。
        ///
        /// 优化：改为「枚举一次会话记忆目录 + 只删实际存在的计划摘要」。
        /// 原实现从 step-01 逐名删除到 step-99，靠 FileNotFoundException 探测是否继续；
        /// 每次 Edit Handoff 都要付 4~100 次异步删除与异常展开（异常栈是这里最贵的部分）。
        /// </summary>
        private async Task ClearPreviousPlanMemoryAsync(AgentContext context)
        {
            var memory = MemoryService;
            if (memory == null) return;

            try
            {
                string? sessionId = BuiltInTools?.CurrentSessionId;

                // 一次性枚举，避免「删不存在文件 → 抛异常 → 再探测」的循环。
                var targets = (memory.ListSessionFileNames(sessionId) ?? Array.Empty<string>())
                    .Where(IsPlanSummaryFileName)
                    .ToList();
                if (targets.Count == 0)
                    return;

                // 旧实现串行删除，实测 5 个文件约 20ms；并行后降到 ~4ms。
                // 数量有界（≤100），不会打爆线程池。
                await Task.WhenAll(targets.Select(DeleteOneAsync));

                AddLog("INFO", $"[Memory] {LocalizationService.Instance["agent.log.memoryStepSummariesCleared"]}");

                async Task DeleteOneAsync(string fileName)
                {
                    try
                    {
                        await memory.DeleteAsync(
                            MemoryScope.Session, fileName, sessionId, context.SolutionPath);
                    }
                    catch (FileNotFoundException) { /* 已被并发删除 */ }
                    catch { /* 静默忽略其他错误 */ }
                }
            }
            catch (Exception ex)
            {
                AddLog("WARN", $"[Memory] {LocalizationService.Instance.Format("agent.log.memoryCleanupFailed", ex.Message)}");
            }
        }

        /// <summary>
        /// 判断记忆文件名是否为计划摘要产物：<c>plan-final-summary.md</c>
        /// 或 <c>step-NN-summary.md</c>（两位序号）。
        /// </summary>
        internal static bool IsPlanSummaryFileName(string? fileName)
        {
            if (string.IsNullOrEmpty(fileName))
                return false;

            if (string.Equals(fileName, "plan-final-summary.md", StringComparison.OrdinalIgnoreCase))
                return true;

            return System.Text.RegularExpressions.Regex.IsMatch(
                fileName, @"^step-\d{2}-summary\.md$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        /// <summary>
        /// 构建单个步骤的 Markdown 摘要。
        /// </summary>
        private static string BuildStepSummaryMarkdown(AgentStep step, AgentTaskPlan plan)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# 步骤 {step.Index}/{plan.Steps.Count}: {step.Title}");
            sb.AppendLine();
            sb.AppendLine($"- **状态**: {(step.Status == AgentStepStatus.Completed ? LocalizationService.Instance["agent.step.completed"] : LocalizationService.Instance["agent.step.failed"])}");
            sb.AppendLine($"- **任务**: {plan.Title}");
            if (!string.IsNullOrWhiteSpace(step.ResultSummary))
            {
                sb.AppendLine($"- **结果**: {step.ResultSummary}");
            }
            if (!string.IsNullOrWhiteSpace(step.Description))
            {
                sb.AppendLine($"- **描述**: {step.Description}");
            }
            // 展示当前所有已变更文件
            var allFiles = plan.ChangedFiles
                .GroupBy(c => c.FilePath, StringComparer.OrdinalIgnoreCase)
                .Select(g => new { Name = System.IO.Path.GetFileName(g.Key), Added = g.Sum(c => c.LinesAdded), Removed = g.Sum(c => c.LinesRemoved) })
                .ToList();
            if (allFiles.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 已修改的文件");
                foreach (var file in allFiles)
                {
                    string delta = $"{(file.Added > 0 ? $"+{file.Added}" : "")}"
                        + $"{(file.Removed > 0 ? $" -{file.Removed}" : "")}";
                    sb.AppendLine($"- `{file.Name}` {delta}");
                }
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// 构建最终计划聚合摘要。
        /// </summary>
        private static string BuildFinalPlanSummaryMarkdown(AgentTaskPlan plan)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# 计划完成: {plan.Title}");
            sb.AppendLine();
            int completed = plan.Steps.Count(s => s.Status == AgentStepStatus.Completed);
            int failed = plan.Steps.Count(s => s.Status == AgentStepStatus.Failed);
            int skipped = plan.Steps.Count(s => s.Status == AgentStepStatus.Skipped);
            sb.AppendLine($"- **总步骤**: {plan.Steps.Count}");
            sb.AppendLine($"- **完成**: {completed} | **失败**: {failed} | **跳过**: {skipped}");
            sb.AppendLine();

            // 汇总所有步骤
            sb.AppendLine("## 步骤摘要");
            sb.AppendLine();
            foreach (var step in plan.Steps)
            {
                string icon = step.Status switch
                {
                    AgentStepStatus.Completed => "",
                    AgentStepStatus.Failed => "Error: ",
                    AgentStepStatus.Skipped => "",
                    _ => "",
                };
                string summary = !string.IsNullOrWhiteSpace(step.ResultSummary)
                    ? step.ResultSummary!
                    : "(无详细结果)";
                sb.AppendLine($"- {icon} **{step.Title}**: {summary}");
            }

            // 汇总所有文件变更
            var mergedFiles = plan.ChangedFiles
                .GroupBy(c => c.FilePath, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    Path = System.IO.Path.GetFileName(g.Key),
                    Added = g.Sum(c => c.LinesAdded),
                    Removed = g.Sum(c => c.LinesRemoved),
                })
                .ToList();

            if (mergedFiles.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 文件变更汇总");
                sb.AppendLine();
                sb.AppendLine("| 文件 | 变更 |");
                sb.AppendLine("|------|------|");
                foreach (var f in mergedFiles)
                {
                    string delta = $"{(f.Added > 0 ? $"+{f.Added}" : "")}"
                        + $"{(f.Removed > 0 ? $" -{f.Removed}" : "")}";
                    sb.AppendLine($"| `{f.Path}` | {delta} |");
                }
            }

            return sb.ToString().TrimEnd();
        }

        #endregion

        #region IDisposable

        public override void Dispose()
        {
            _agentCts?.Cancel();
            _agentCts?.Dispose();
            base.Dispose();
        }

        #endregion
    }
}
