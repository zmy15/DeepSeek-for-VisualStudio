using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using DeepSeek_v4_for_VisualStudio.Services.EditTools;
using DeepSeek_v4_for_VisualStudio.Utils;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Threading;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace DeepSeek_v4_for_VisualStudio.View
{
    /// <summary>
    /// 重试/编辑/版本导航：消息重试、内联编辑、分支导航、文件变更回退。
    /// </summary>
    public partial class DeepSeekChatControl
    {
        #region Retry / Edit / Version Navigation

        /// <summary>
        /// 记录一轮对话中的文件变更，用于后续重试/编辑时的回退判断。
        /// </summary>
        internal void RecordFileChangesForTurn(int userMsgIndex, List<FileChangeSummary> changedFiles)
        {
            if (changedFiles == null || changedFiles.Count == 0) return;

            lock (_lock)
            {
                var merged = changedFiles
                    .GroupBy(c => c.FilePath, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.Last())
                    .ToList();

                _fileChangeHistory[userMsgIndex] = merged;

                // ── 同步写入对应消息，随会话持久化；任务面板关闭清除 PlanJson 后
                //    文件改动列表仍能还原（列表不依赖计划数据）──
                if (userMsgIndex >= 0 && userMsgIndex < _messages.Count)
                {
                    var target = _messages[userMsgIndex];
                    // 同一轮可能被记录多次（多步编辑/内联编辑），按路径合并而非覆盖
                    var byPath = new Dictionary<string, FileChangeSummary>(StringComparer.OrdinalIgnoreCase);
                    foreach (var existing in target.ChangedFiles)
                    {
                        if (!string.IsNullOrWhiteSpace(existing.FilePath))
                            byPath[existing.FilePath] = existing;
                    }
                    foreach (var change in merged)
                    {
                        if (string.IsNullOrWhiteSpace(change.FilePath)) continue;
                        byPath[change.FilePath] = new FileChangeSummary
                        {
                            FilePath = change.FilePath,
                            LinesAdded = Math.Max(0, change.LinesAdded),
                            LinesRemoved = Math.Max(0, change.LinesRemoved),
                            BriefDescription = change.BriefDescription,
                        };
                    }
                    target.ChangedFiles = byPath.Values.ToList();
                }

                Logger.Info($"[FileHistory] 记录第 {userMsgIndex} 轮文件变更: {merged.Count} 个文件");
            }

            // 文件改动列表与回退历史同源，记录后立即刷新
            RefreshChangeSummary();
        }

        /// <summary>
        /// 清空仅属于当前会话的编辑瞬态状态。
        /// _fileChangeHistory 以消息索引为键，切换/新建/清空会话后索引会被复用；
        /// 不清空会让新会话在重试/编辑消息时误弹上一轮的文件回退提示。
        /// 方法内部自行加锁，调用方无需先持有 _lock。
        /// </summary>
        /// <param name="clearPendingTracking">
        /// 是否同时清空待处理改动追踪。调用方若已在同一路径清过（例如新建对话先调
        /// <c>ResetFileChangeTrackingForConversationSwitch</c>），传 false 可避免重复关闭
        /// Diff 宿主、释放会话并重建待处理工作区——那一步包含真实的编辑器操作与读盘开销。
        /// </param>
        private void ClearEditTransientState(bool clearPendingTracking = true)
        {
            lock (_lock)
            {
                _fileChangeHistory.Clear();
                _pendingEditMsgIndex = -1;
            }

            // 同时丢弃上一会话残留的待处理改动追踪（不修改磁盘内容）。
            if (clearPendingTracking)
                EditorDiffMarkerService.Instance.ClearPendingTracking();
        }

        /// <summary>
        /// 从 _pendingAgentFileChanges 中消费并记录最近一次 Agent 的文件变更。
        /// </summary>
        private void RecordAgentFileChanges(int userMsgIndex)
        {
            List<FileChangeSummary>? changes = _pendingAgentFileChanges;
            _pendingAgentFileChanges = null;
            if (changes != null && changes.Count > 0)
            {
                RecordFileChangesForTurn(userMsgIndex, changes);
            }
        }

        /// <summary>
        /// 执行 Agent Handoff（从 Plan → Edit）。
        /// 由计划面板中的"执行当前计划"按钮触发。
        /// </summary>
        /// <param name="targetAgent">目标 Agent 类型字符串（如 "Edit"）</param>
        /// <param name="label">按钮标签（用于日志）</param>
        private async Task ExecuteAgentHandoffAsync(string targetAgent, string label)
        {
            if (_activeAgent == null || _agentFactory == null) return;

            // ── 并发守卫 ──
            // 历史上解决方案重载会把 UI 重建成"任务未执行"的样子，并重新注入"执行当前计划"按钮；
            // 此时后台任务其实还在跑，再点一次就会对同一批文件并发启动第二个 Agent。
            if (IsRunInProgress())
            {
                Logger.Warn($"[AgentHandoff] 已有任务在执行，忽略重复的 Handoff 触发 (target={targetAgent})");
                return;
            }
            FinishStaleActiveSessionRunIfIdle();
            if (IsRunInProgress() || HasAnyActiveRun())
            {
                Logger.Warn($"[AgentHandoff] 运行态仍被占用，忽略 Handoff 触发 (target={targetAgent})");
                UpdateButtonsState();
                return;
            }

            // ── 单轮 Cache 统计快照：本次 Handoff 执行开始时的累计值 ──
            _apiService?.TakeCacheSnapshot();

            // ── 重启恢复: _pendingHandoff 在 VS 重启/会话切换后为 null，
            // 但 HandoffJson 已持久化到 ChatMessage 中，需从此恢复。 ──
            if (_pendingHandoff == null)
            {
                lock (_lock)
                {
                    for (int i = _messages.Count - 1; i >= 0; i--)
                    {
                        var msg = _messages[i];
                        if (!string.IsNullOrEmpty(msg.HandoffJson))
                        {
                            try
                            {
                                _pendingHandoff = JsonSerializer.Deserialize<AgentHandoff>(
                                    msg.HandoffJson,
                                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                                if (_pendingHandoff != null)
                                {
                                    Logger.Info("[AgentHandoff] 从 HandoffJson 恢复了待处理 Handoff");
                                    break;
                                }
                            }
                            catch (Exception ex)
                            {
                                Logger.Warn($"[AgentHandoff] 反序列化 HandoffJson 失败: {ex.Message}");
                            }
                        }
                    }
                }
                if (_pendingHandoff == null) return;
            }

            // ── 切换按钮状态为停止 ──
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            lock (_lock) { _isGenerating = true; }
            UpdateButtonsState();

            CancellationTokenSource? handoffCts = null;
            AgentRun? handoffRun = null;
            try
            {
                // ── 立即消费持久化的 Handoff ──
                // 必须在任务开始时清掉消息上的 HandoffJson：否则任务执行期间一旦 VS 重载解决方案
                // 或重建窗口，恢复逻辑会从磁盘把"执行当前计划"按钮重新注入，用户再点一次就是并发第二个任务。
                ClearPersistedHandoffJson();

                // ── 记录"本轮执行中"标记（崩溃/强杀后可从磁盘识别未收尾任务）──
                BeginActiveRunMarker();

                handoffCts = CreateNewStreamingCts();
                StartConversationElapsedTimer();

                StatusLabel.Text = string.Format(LocalizationService.Instance["status.agentHandoff"], targetAgent);

                // ── 隐藏 handoff 按钮（防止重复点击）──
                if (ChatWebView.CoreWebView2 != null)
                {
                    try
                    {
                        await ChatWebView.CoreWebView2.ExecuteScriptAsync(
                            ChatHtmlService.BuildSetHandoffButtonsExecutingJs(
                                LocalizationService.Instance["chat.html.executing"]));
                    }
                    catch { }
                }

                // ── 重置思考内容，为 Edit 阶段准备新的实时气泡 ──
                lock (_lock)
                {
                    _agentTimelineContent.Clear();
                    _streamingContent.Clear();
                    _streamingReasoning.Clear();
                    _reasoningFlushedLength = 0;
                }
                _lastReportedStepIndex = 0;
                _lastReportedStepStatus = string.Empty;

                // ── 本轮同样分配独立轮次标识：迁移到 Edit 阶段后不能复用旧轮次，
                //    否则新过程会被并入上一轮已折叠的块，收尾时无法单独收起 ──
                BeginAgentTurn();

                // ── 创建新的流式思考气泡（重启后 _agentStreamingMsgIndex 为 -1）──
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var thinkingMsg = new ChatMessage
                {
                    Role = "assistant",
                    Content = $" {LocalizationService.Instance["agent.status.analyzing"]}",
                    ReasoningContent = string.Empty,
                    Timestamp = DateTime.Now,
                    IsStreaming = true,
                    IsRendered = false,
                    AgentType = AgentType.Edit,
                };
                lock (_lock)
                {
                    _messages.Add(thinkingMsg);
                }
                var newRun = new AgentRun(
                    _activeSession!.Id,
                    _activeSession,
                    thinkingMsg,
                    AgentType.Edit);
                // 同 Agent 主流程：本轮标识落到运行态，供会话切换切回时回填消息使用。
                newRun.TurnId = _currentAgentTurnId;
                if (!TryRegisterRun(newRun))
                {
                    lock (_lock)
                    {
                        _isGenerating = false;
                        thinkingMsg.IsStreaming = false;
                    }
                    StatusLabel.Text = LocalizationService.Instance["agent.status.otherSessionBusy"];
                    UpdateButtonsState();
                    return;
                }
                handoffRun = newRun;
                // 按钮判据是运行态注册表（IsActiveSessionGenerating），冷启动路径不经过
                // SendMessageCoreAsync，没有发送入口的那次刷新；注册成功后必须补刷一次，
                // 否则整个生成期间停止按钮会一直停在 Collapsed。
                UpdateButtonsState();
                // 锚定到消息对象本身：消息列表若被整体替换（加载会话/解决方案重载），
                // 下标会失效，锚点可让后续写回安全失败而不是改错消息。
                SetAgentStreamingTarget(_messages.Count - 1);
                AddMessagesHtml("assistant", thinkingMsg.Content);
                UpdateBrowser();

                // 冷启动路径没有经过 SendMessageCoreAsync，必须在这里恢复固定
                // system prompt、skill 和 memory 上下文。
                await EnsureSystemPromptInitializedAsync();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (TryCompleteCancelledGeneration(handoffCts))
                    return;

                CaptureAndPublishAgentExecutionContext();
                await TaskScheduler.Default;

                // ── 构建包含 _pendingHandoff 上下文的 AgentContext ──
                var context = new AgentContext
                {
                    SolutionPath = _solutionPath,
                    ContextManager = _contextManager,
                    CurrentUserContent = _pendingHandoff.Prompt,
                    IsPlanningMode = true,
                    PreClassifiedTaskSize = TaskSize.Medium,
                    IsExplicitRoute = true,
                    ExplicitRouteTarget = _pendingHandoff.TargetAgent,
                    CancellationToken = handoffCts.Token,
                    ReadFileAsync = async (path) =>
                    {
                        if (File.Exists(path))
                            return await Task.Run(() => FileEncodingHelper.ReadAllText(path));
                        return null;
                    },
                };

                // ── 设置实时推理流回调 ──
                // Handoff 路径同样做增量聚合，避免每个 token 都切换一次 UI 线程造成任务堆积。
                // 思考用 30ms 窗（与 UI 批处理的思考窗一致），比正文的 60ms 更密。
                var capturedRetryMsgIdx = _agentStreamingMsgIndex;
                long reasoningFlushIntervalTicks =
                    (long)(System.Diagnostics.Stopwatch.Frequency * 0.030);
                long lastThinkingFlushTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                var streamingReasoningDeltaSb = new StringBuilder();

                context.OnThinkingChunk = (chunk) =>
                {
                    bool syncDue;
                    string delta;
                    lock (_lock)
                    {
                        _streamingReasoning.Append(chunk);
                        streamingReasoningDeltaSb.Append(chunk);

                        long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                        syncDue = nowTicks - lastThinkingFlushTicks >= reasoningFlushIntervalTicks;
                        if (!syncDue)
                            return;

                        lastThinkingFlushTicks = nowTicks;
                        delta = streamingReasoningDeltaSb.ToString();
                        streamingReasoningDeltaSb.Clear();
                    }

                    _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        if (ChatWebView.CoreWebView2 == null || capturedRetryMsgIdx < 0) return;
                        try
                        {
                            BatchStreamingUpdate(capturedRetryMsgIdx, reasoningDelta: delta);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"[AgentHandoff] OnThinkingChunk BatchStreamingUpdate 异常: {ex.Message}");
                        }
                    });
                };

                // ── 恢复 Plan: 从持久化的 PlanJson 中重建 ActivePlan ──
                // PlanAgent 执行完毕后 _activePlan 已在 RunAgentWorkflowAsync 的
                // finally 块中被清空，但计划 JSON 已持久化到 ChatMessage.PlanJson 中。
                // 必须在 Handoff 前恢复，否则 EditAgent 将回退到单步计划。
                AgentTaskPlan? restoredPlan = null;
                lock (_lock)
                {
                    // 查找最近一条包含 PlanJson 的消息（通常为 PlanAgent 的响应消息）
                    for (int i = _messages.Count - 1; i >= 0; i--)
                    {
                        var msg = _messages[i];
                        if (!string.IsNullOrEmpty(msg.PlanJson))
                        {
                            try
                            {
                                restoredPlan = JsonSerializer.Deserialize<AgentTaskPlan>(
                                    msg.PlanJson,
                                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                                if (restoredPlan != null && restoredPlan.Steps.Count > 0)
                                    break;
                            }
                            catch (Exception ex)
                            {
                                Logger.Warn($"[AgentHandoff] 反序列化 PlanJson 失败: {ex.Message}");
                            }
                        }
                    }
                }

                if (restoredPlan != null)
                {
                    _activePlan = restoredPlan;
                    Logger.Info($"[AgentHandoff] 从 PlanJson 恢复了计划: {restoredPlan.Steps.Count} 个步骤 (PlanId={restoredPlan.PlanId}, IsFromPlanAgent={restoredPlan.IsFromPlanAgent})");

                    // 重建 PlanFilePath（与 PlanAgent.SavePlanMarkdownAsync 共用同一套路径规则）
                    context.PlanFilePath = StoragePaths.PlanFilePath(_solutionPath);

                    Logger.Info($"[AgentHandoff] 从 PlanJson 恢复了计划: {restoredPlan.Steps.Count} 个步骤 (PlanId={restoredPlan.PlanId}, Source={restoredPlan.Source})");
                }
                else
                {
                    Logger.Warn("[AgentHandoff] 未找到有效的 PlanJson，EditAgent 将回退到单步执行");
                }

                // ── 切换前先捕获源 Agent 的缓存前缀 ──
                //     重启恢复等情况下 HandoffJson 不包含 ForwardedMessages；若运行期仍能取到
                //     最近发送快照，应在这里补齐，避免按钮 Handoff 退化为全量历史重建。
                CaptureHandoffForwardedMessages(_pendingHandoff);

                // ── 切换到目标 Agent 并绑定事件 ──
                var handoffTargetAgent = _agentFactory.GetAgent(_pendingHandoff.TargetAgent);
                SwitchActiveAgent(handoffTargetAgent, context);
                if (handoffTargetAgent is EditAgent targetEditAgent)
                {
                    // 先退订再加：活跃 Agent 本身就可能是同一个 Edit 实例（已订阅过），
                    // 直接加会重复注册，使一次计划通知触发两遍渲染。
                    targetEditAgent.PlanUpdated -= OnAgentPlanUpdated;
                    targetEditAgent.PlanUpdated += OnAgentPlanUpdated;
                }

                AgentResult agentResult;
                try
                {
                    agentResult = await _activeAgent.ExecuteHandoffAsync(_pendingHandoff, context, _activePlan, _agentFactory);
                }
                finally
                {
                    if (handoffTargetAgent is EditAgent ea)
                        ea.PlanUpdated -= OnAgentPlanUpdated;
                }

                AgentTaskPlan? latestPlan = agentResult.Plan;
                string originalUserRequest = context.CurrentUserContent ?? _pendingHandoff.Prompt;
                _pendingHandoff = null; // 消费后清空原始 Handoff（Plan→Edit）

                // ── AutoSend 链式处理：EditAgent 返回的 Handoff（如 Edit→Build、Edit→Ask）
                //    需要自动跟进执行。RunAgentWorkflowAsync 有同样的逻辑处理 Plan→Edit 链，
                //    此处补充 Handoff 场景下的多层 AutoSend 链。 ──
                int chainDepth = 0;
                const int maxChainDepth = 10;
                AgentHandoff? pendingChainBack = null;
                bool parallelMemoryExtractionStarted = false;
                while (agentResult.Handoff != null
                    && agentResult.Handoff.AutoSend
                    && !context.CancellationToken.IsCancellationRequested
                    && agentResult.Plan?.IsCancelled != true)
                {
                    chainDepth++;
                    if (chainDepth > maxChainDepth)
                    {
                        Logger.Warn($"[AgentHandoff] AutoSend 链达到最大深度 {maxChainDepth}，强制终止");
                        break;
                    }
                    var nextHandoff = agentResult.Handoff;
                    if (nextHandoff.ChainBack && nextHandoff.SourceAgent.HasValue)
                        pendingChainBack = nextHandoff;
                    Logger.Info($"[AgentHandoff] AutoSend 链式跟进: → {nextHandoff.TargetAgent} ({nextHandoff.Label})");

                    // ── 保存当前展示用推理内容，防止链式 Handoff 覆盖 ──
                    // 该值只供 UI 思考面板使用；API 历史由 BaseAgent 按响应逐条维护。
                    string chainPreReasoning = agentResult.ReasoningContent ?? string.Empty;

                    var chainPrepWatch = System.Diagnostics.Stopwatch.StartNew();
                    SetAgentSwitchedStatus(nextHandoff.TargetAgent);
                    await TaskScheduler.Default;

                    // ── 切换并执行链式 Handoff ──
                    //     RetryEdit 的链式路径此前遗漏了 ForwardedMessages 捕获，导致
                    //     Edit→Build、Edit→Ask、Build→Ask 等切换每次都可能从 canonical history
                    //     重建前缀。必须在 SwitchActiveAgent 之前、_activeAgent 仍指向源 Agent 时捕获。
                    CaptureHandoffForwardedMessages(nextHandoff, agentResult);

                    if (!parallelMemoryExtractionStarted && nextHandoff.IsSummaryOnly)
                    {
                        parallelMemoryExtractionStarted =
                            TryStartParallelMemoryExtraction(nextHandoff, agentResult);
                    }

                    var chainAgent = _agentFactory.GetAgent(nextHandoff.TargetAgent);
                    SwitchActiveAgent(chainAgent, context);
                    context.IsChainBackContinuation = nextHandoff.IsChainBackContinuation;
                    if (chainPrepWatch.ElapsedMilliseconds >= 20)
                    {
                        Logger.Info($"[HandoffTiming] chain-prep={chainPrepWatch.ElapsedMilliseconds}ms " +
                            "(capture+status+switch)");
                    }
                    try
                    {
                        agentResult = await _activeAgent.ExecuteHandoffAsync(nextHandoff, context, _activePlan, _agentFactory);
                        if (agentResult.Plan != null)
                            latestPlan = agentResult.Plan;
                    }
                    finally
                    {
                        if (nextHandoff.IsChainBackContinuation)
                            context.IsChainBackContinuation = false;
                        // 事件已在 SwitchActiveAgent 中解绑旧 Agent
                    }

                    if (pendingChainBack != null)
                    {
                        AgentHandoff chainBack = BuildChainBackHandoff(pendingChainBack, agentResult, originalUserRequest);
                        if (agentResult.Handoff == null)
                        {
                            agentResult.Handoff = chainBack;
                            pendingChainBack = null;
                            Logger.Info($"[AgentHandoff] Handoff 链回: → {agentResult.Handoff.TargetAgent} ({agentResult.Handoff.Label})");
                        }
                        else if (agentResult.Handoff.AutoSend
                            && agentResult.Handoff.TargetAgent == chainBack.TargetAgent)
                        {
                            // 合并纯续接要求；源 Agent 执行结果已作为 assistant 前缀存在。
                            MergeChainBackIntoHandoff(agentResult.Handoff, chainBack);
                            pendingChainBack = null;
                            Logger.Info($"[AgentHandoff] Handoff 链回并入: → {agentResult.Handoff.TargetAgent} ({agentResult.Handoff.Label})");
                        }
                    }

                    // ── 合并链式 Handoff 前后的展示用推理内容 ──
                    if (!string.IsNullOrEmpty(chainPreReasoning))
                    {
                        agentResult.ReasoningContent = string.IsNullOrEmpty(agentResult.ReasoningContent)
                            ? chainPreReasoning
                            : chainPreReasoning + "\n\n" + agentResult.ReasoningContent;
                    }
                }

                // Edit 完成计划后会 AutoSend 到 Ask 生成总结，最终 agentResult.Plan 为空。
                // 在链式收尾前把链中最近的计划快照写回消息，避免面板已完成但 PlanJson
                // 仍停留在最后一个未完成进度快照。
                if (latestPlan != null && handoffRun != null)
                {
                    PersistRunPlanSnapshot(handoffRun, latestPlan);
                    Logger.Info(
                        $"[PlanContext] 最终计划快照已回写: PlanId={latestPlan.PlanId}, " +
                        $"IsCompleted={latestPlan.IsCompleted}, IsCancelled={latestPlan.IsCancelled}");
                }

                // ── 链式处理完毕后，如有非自动 Handoff，保存供 UI 按钮触发 ──
                if (agentResult.Handoff != null && agentResult.Handoff.ShowContinueOn)
                {
                    _pendingHandoff = agentResult.Handoff;
                }

                // ── 收尾前刷新流式气泡锚点 ──
                // 任务期间消息列表若被整体替换，旧下标会指向别的消息；这里修正为有效值或 -1，
                // 后续带 bounds 检查的收尾逻辑便不会把结果写到无关消息上。
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                ResolveAgentStreamingIndex();

                // ── 清除所有消息中的 HandoffJson，避免后续消息误触发 Plan 上下文覆盖 ──
                // 此前仅清除 _agentStreamingMsgIndex（当前 Edit 响应消息），但 HandoffJson
                // 实际保存在 Plan Agent 的原始响应消息上。Edit Handoff 消费后必须清除全部
                // 残留的 HandoffJson，否则下一轮对话中 TryRestorePendingHandoffFromMessages()
                // 会重新恢复旧的 Handoff 并触发 OverrideRoutingForPlanContext 覆盖路由，
                // 导致 Plan 面板再次出现。
                //
                // 同时清除同一 PlanId 的旧 PlanJson（PlanAgent 原始响应的未完成版本），
                // 防止 RestoreActivePlanIfNeeded 在后续 @edit 调用时恢复已执行完毕的计划。
                string? completedPlanId = agentResult.Plan?.PlanId;
                lock (_lock)
                {
                    foreach (var msg in _messages)
                    {
                        if (!string.IsNullOrEmpty(msg.HandoffJson))
                        {
                            msg.HandoffJson = null;
                        }

                        // 清除与已完成计划同 PlanId 的旧 PlanJson（IsCompleted=false 的残留版本）
                        if (!string.IsNullOrEmpty(completedPlanId) && !string.IsNullOrEmpty(msg.PlanJson))
                        {
                            try
                            {
                                var oldPlan = JsonSerializer.Deserialize<AgentTaskPlan>(
                                    msg.PlanJson,
                                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                                if (oldPlan != null && oldPlan.PlanId == completedPlanId && !oldPlan.IsCompleted)
                                {
                                    msg.PlanJson = null;
                                    Logger.Info($"[AgentHandoff] 清除残留的旧 PlanJson: PlanId={completedPlanId}");
                                }
                            }
                            catch { }
                        }
                    }
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                if (agentResult.Success && agentResult.Plan != null)
                {
                    var plan = agentResult.Plan;
                    if (plan.Steps.Count > 0)
                    {
                        try
                        {
                            bool anyStepExecuted = plan.Steps.Any(s => s.Status != AgentStepStatus.Pending);
                            if (plan.Source != PlanSource.None)
                            {
                                // CreateJs 会移除其它 PlanId 的面板，因此把两份追踪集合收敛到当前计划，
                                // 并记录已渲染修订号；否则残留旧 PlanId 后续只会走增量更新，
                                // 节点已不存在，面板从此不再出现。
                                lock (_lock)
                                {
                                    _createdPlanIds.Clear();
                                    _renderedPlanRevisions.Clear();
                                    _createdPlanIds.Add(plan.PlanId);
                                    _renderedPlanRevisions[plan.PlanId] = plan.StructureRevision;
                                }

                                // 始终幂等创建/更新，确保 Edit 自动拆分计划也能生成面板。
                                string createJs = ChatHtmlService.BuildAgentTaskPanelCreateJs(plan);
                                await ChatWebView.CoreWebView2.ExecuteScriptAsync(createJs);

                                if (anyStepExecuted || plan.IsCompleted || plan.IsCancelled)
                                {
                                    string completeJs = ChatHtmlService.BuildAgentTaskPanelCompleteJs(plan);
                                    await ChatWebView.CoreWebView2.ExecuteScriptAsync(completeJs);
                                }
                            }
                        }
                        catch { }
                    }

                    // ── 最终内容仅包含 Markdown 总结，不混入 HTML（避免 double-escape）──
                    string finalContent = agentResult.Content
                        ?? string.Format(LocalizationService.Instance["agent.result.taskCompletedSuccess"],
                            plan.Steps.Count(s => s.Status == AgentStepStatus.Completed), plan.Steps.Count);

                    // ── 追加 Cache 命中率统计（本次 Handoff 增量，非 Session 累计）──
                    string cacheFooter = string.Empty;
                    try
                    {
                        var delta = _apiService?.GetCacheDelta() ?? (0, 0, 0, 0);
                        if (delta.Hit + delta.Miss > 0)
                        {
                            cacheFooter = ChatHtmlService.BuildCacheHitFooterHtml(
                                delta.Hit, delta.Miss, delta.Prompt, delta.Completion, roundCount: 1);
                        }
                    }
                    catch { }

                    // ── Cache 统计 HTML 以纯 footer 形式下发，不嵌入 msg.Content（Markdown 渲染会转义）──

                    // ── 只做 FinalizeAgentMessage 不负责的三项持久化，正文/时间线/推理与渲染统一交给它 ──
                    lock (_lock)
                    {
                        if (_agentStreamingMsgIndex >= 0 && _agentStreamingMsgIndex < _messages.Count)
                        {
                            var msg = _messages[_agentStreamingMsgIndex];
                            // ── 持久化任务计划 JSON，重启后可重建任务面板 ──
                            try { msg.PlanJson = JsonSerializer.Serialize(plan, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }); } catch { }
                            // ── 持久化 Handoff JSON，会话切换后可重建"开始执行"按钮 ──
                            if (_pendingHandoff != null)
                            {
                                try { msg.HandoffJson = JsonSerializer.Serialize(_pendingHandoff, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }); } catch { }
                            }
                            // ── 持久化缓存统计 HTML，重启后可恢复显示 ──
                            if (!string.IsNullOrEmpty(cacheFooter))
                                msg.CacheFooterHtml = cacheFooter;
                        }
                    }

                    // ── 收尾必须复用主链路 FinalizeAgentMessage ──
                    // 它会写入 Content/TimelineContent/ReasoningContent、调用 TagMessageForWebView 打上
                    // TurnId + IsProcessMessage 标记、渲染 streamEnd，并收起本轮过程块。
                    // 此前这里手写字段赋值后直接 PostStreamEnd，导致 Handoff（Plan→Edit）路径的消息
                    // 既无 TurnId 也无 IsProcessMessage，前端根本不生成「过程折叠块」，
                    // 工具调用过程便一直平铺展开；而 Ask→Edit 走 RunAgentWorkflowAsync 的正规收尾，故正常。
                    // 不裁剪：FinalizeAgentMessage 会把它写入消息对象并最终被持久化/回传。
                    string finalReasoning = _streamingReasoning.ToString();
                    FinalizeAgentMessage(_agentStreamingMsgIndex, finalContent, finalReasoning, cacheFooter,
                        run: handoffRun);

                    StatusLabel.Text = plan.IsCancelled
                        ? LocalizationService.Instance["status.stopped"]
                        : plan.ChangedFiles.Count > 0
                            ? string.Format(LocalizationService.Instance["agent.result.completed"], plan.ChangedFiles.Count)
                            : LocalizationService.Instance["agent.result.planCompleted"];

                    if (plan.ChangedFiles.Count > 0)
                        _pendingAgentFileChanges = new List<FileChangeSummary>(plan.ChangedFiles);

                    // 待处理改动归属本轮（Handoff 执行）用户消息。
                    EditorDiffMarkerService.Instance.SetReviewTurn(_pendingEditMsgIndex);

                    // ── 计划已写入 PlanJson：刷新文件改动列表 ──
                    RefreshChangeSummary();
                }
                else if (ShouldFinalizeHandoffContent(agentResult))
                {
                    // 链式 Handoff 的最后一棒可能是不带 Plan 的 Ask 总结。
                    // 这里必须和普通 Agent 回答一样完成消息收尾，
                    // 否则模型虽然生成了总结，气泡和会话树仍会停留在空白流式态。
                    string finalReasoning = _streamingReasoning.ToString();
                    string cacheFooter = BuildCacheFooterAndPersist(_agentStreamingMsgIndex);
                    FinalizeAgentMessage(
                        _agentStreamingMsgIndex,
                        agentResult.Content!,
                        finalReasoning,
                        cacheFooter,
                        run: handoffRun);
                    StatusLabel.Text = LocalizationService.Instance["status.ready"];
                }
                else
                {
                    StatusLabel.Text = LocalizationService.Instance["status.ready"];
                }

                // ── 同步 Agent 响应到树和上下文管理器，持久化保存 ──
                // 修复 Plan→Edit 切换后变更总结和 Token 统计丢失的问题。
                // RunAgentWorkflowAsync 有相同的调用，ExecuteAgentHandoffAsync 此前缺失。
                await SyncAgentResponseToTreeAndContextAsync();

                // ── 轮次结束：与 RunAgentWorkflowAsync 收尾点对称，构建共享上下文前缀后
                //    并发发起「工具循环总结折叠」与「自动记忆提取」；两路失败/超时静默降级。──
                ScheduleTurnEndSubTasks(
                    _activeAgent,
                    _contextManager,
                    _contextManager.CurrentTurnIndex,
                    allowMemoryExtraction: !parallelMemoryExtractionStarted);

                // ── 刷新右下角余额/Token 显示 ──
                RefreshConsumptionDisplay();
            }
            catch (OperationCanceledException)
            {
                Logger.Info("[AgentHandoff] 用户停止生成");
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                StatusLabel.Text = LocalizationService.Instance["status.stopped"];
            }
            catch (Exception ex)
            {
                Logger.Error($"[AgentHandoff] 执行失败: {ex.Message}", ex);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                StatusLabel.Text = string.Format(LocalizationService.Instance["agent.status.handoffError"], ex.Message);
            }
            finally
            {
                // ── 恢复按钮状态：移除已失效的 handoff 按钮 ──
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                try
                {
                    if (ChatWebView.CoreWebView2 != null)
                    {
                        await ChatWebView.CoreWebView2.ExecuteScriptAsync(
                            ChatHtmlService.BuildRemoveHandoffButtonsJs());
                    }
                }
                catch { }
                var runToFinish = handoffRun;
                FinishAgentRun(runToFinish);
                lock (_lock) { _isGenerating = false; }
                if (handoffCts != null)
                    DisposeStreamingCts(handoffCts);
                StopConversationElapsedTimer();

                // ── 收尾执行中标记（取消/异常同样要清，否则下次加载会误报"中断"）──
                // 显式传入当前 run：后台执行时 _activeSession 可能已是别的会话，
                // 不传会让标记留在错误的会话上。
                CompleteActiveRunMarker(runToFinish);
                await ApplyPendingSolutionChangeIfAnyAsync();

                if (!TryStartQueuedAppend())
                    UpdateButtonsState();
            }

            // ── 在 finally 清理完毕后，如有新 Handoff 则注入按钮 ──
            //    注意：finally 块会先移除旧的 handoff 按钮，新按钮在清理完后注入
            if (_pendingHandoff != null && _agentStreamingMsgIndex >= 0)
            {
                try
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (ChatWebView.CoreWebView2 != null)
                    {
                        string targetAgentStr = _pendingHandoff.TargetAgent.ToString();
                        string handoffBtnJs = ChatHtmlService.BuildHandoffButtonJs(
                            _agentStreamingMsgIndex, targetAgentStr, _pendingHandoff.Label);
                        await ChatWebView.CoreWebView2.ExecuteScriptAsync(handoffBtnJs);
                    }
                }
                catch { }
            }
        }

        /// <summary>
        /// 判断 Handoff 链的最终结果是否需要写入流式消息。
        /// 终态 Ask 总结通常没有 Plan，但有正文，仍必须完成消息收尾。
        /// </summary>
        /// <param name="result">链式 Handoff 的最终 Agent 结果。</param>
        /// <returns>需要写入最终正文时返回 true。</returns>
        internal static bool ShouldFinalizeHandoffContent(AgentResult? result)
            => result?.Success == true && !string.IsNullOrWhiteSpace(result.Content);

        /// <summary>
        /// 关闭任务面板：未完成计划视为放弃；已完成或已取消计划只关闭展示并清理持久化数据。
        /// </summary>
        /// <param name="planId">被关闭面板的 PlanId。</param>
        private void DismissTaskPanel(string planId)
        {
            AgentTaskPlan? taskPlan = null;
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            };

            lock (_lock)
            {
                var livePlan = _activePlan;
                if (livePlan != null
                    && string.Equals(livePlan.PlanId, planId, StringComparison.Ordinal))
                {
                    taskPlan = livePlan;
                }

                foreach (var msg in _messages)
                {
                    if (string.IsNullOrWhiteSpace(msg.PlanJson))
                        continue;

                    try
                    {
                        var plan = JsonSerializer.Deserialize<AgentTaskPlan>(msg.PlanJson, options);
                        if (plan != null && string.Equals(plan.PlanId, planId, StringComparison.Ordinal))
                        {
                            // 活跃计划是内存中的权威对象；消息 PlanJson 可能仍是节流后的旧快照。
                            if (taskPlan == null)
                                taskPlan = plan;
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"[Panel] 关闭面板时解析 PlanJson 失败: {ex.Message}");
                    }
                }
            }

            if (taskPlan != null
                && !ShouldAbandonPlanOnPanelClose(taskPlan))
            {
                DismissFinishedTaskPanel(planId);
                return;
            }

            _ = AbandonPendingPlanAsync(
                planId,
                context: null,
                stopGeneration: true);
        }

        /// <summary>
        /// 判断面板关闭是否应解释为放弃计划。已完成或已取消的计划只关闭面板。
        /// </summary>
        /// <param name="plan">当前面板对应的计划。</param>
        /// <returns>计划仍未完成时返回 true。</returns>
        internal static bool ShouldAbandonPlanOnPanelClose(AgentTaskPlan? plan)
            => plan != null && !plan.IsCompleted && !plan.IsCancelled;

        /// <summary>
        /// 关闭已完成/已取消计划面板：只清理展示持久化数据，不记录为放弃。
        /// </summary>
        /// <param name="planId">对应 PlanId。</param>
        private void DismissFinishedTaskPanel(string planId)
        {
            int clearedCount = 0;
            lock (_lock)
            {
                foreach (var msg in _messages)
                {
                    if (string.IsNullOrWhiteSpace(msg.PlanJson))
                        continue;

                    try
                    {
                        var plan = JsonSerializer.Deserialize<AgentTaskPlan>(
                            msg.PlanJson,
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        if (plan != null && string.Equals(plan.PlanId, planId, StringComparison.Ordinal))
                        {
                            msg.PlanJson = null;
                            msg.HandoffJson = null;
                            clearedCount++;
                        }
                    }
                    catch { }
                }

                _createdPlanIds.Remove(planId);
                _renderedPlanRevisions.Remove(planId);
                _pendingHandoff = null;
                if (string.Equals(_activePlan?.PlanId, planId, StringComparison.Ordinal))
                    _activePlan = null;
            }

            if (clearedCount > 0)
            {
                // 关闭已完成面板只影响 UI 展示，不立即序列化整份会话；
                // 下一次正常保存（切换会话、关闭解决方案、退出）会一并落盘，避免重复写盘。
                Logger.Info($"[Panel] 已关闭完成任务面板: PlanId={planId}, 清除 {clearedCount} 条展示数据（延迟落盘）");
            }
        }

        /// <summary>
        /// 检查指定轮次是否有文件变更，如果有则询问用户是否回退。
        /// </summary>
        /// <param name="userMsgIndex">用户消息索引</param>
        /// <returns>true 表示可以继续；false 表示用户取消</returns>
        private async Task<bool> CheckAndRevertFileChangesAsync(int userMsgIndex)
        {
            List<FileChangeSummary>? changes;
            lock (_lock)
            {
                if (!_fileChangeHistory.TryGetValue(userMsgIndex, out changes) || changes.Count == 0)
                    return true;
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            var fileList = string.Join("\n", changes.Select(c =>
                $"  • {Path.GetFileName(c.FilePath)} (+{c.LinesAdded} -{c.LinesRemoved})"));

            var L = LocalizationService.Instance;
            var result = MessageBox.Show(
                string.Format(L["agent.revert.message"], changes.Count, fileList),
                L["agent.revert.title"],
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            if (result == MessageBoxResult.Cancel)
            {
                StatusLabel.Text = L["agent.revert.cancelled"];
                return false;
            }

            if (result == MessageBoxResult.Yes)
            {
                StatusLabel.Text = L["agent.revert.reverting"];
                int revertedCount = 0;
                int failedCount = 0;

                foreach (var change in changes)
                {
                    try
                    {
                        // ── 情况1：有原始内容 → 写回原始内容 ──
                        if (!string.IsNullOrEmpty(change.OriginalContent))
                        {
                            // 优先通过已打开文档 buffer+编辑器 Save 回退（纳入 Undo 栈，不触发外部更改弹窗）
                            bool revertedViaVS = await EditBufferApplier.TryWriteOpenDocumentAsync(
                                change.FilePath, change.OriginalContent);
                            if (!revertedViaVS)
                            {
                                // 回退：文件未在编辑器中打开，直接写磁盘
                                string? dir = Path.GetDirectoryName(change.FilePath);
                                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                                    Directory.CreateDirectory(dir);
                                await Task.Run(() =>
                                    File.WriteAllText(change.FilePath, change.OriginalContent, Encoding.UTF8));
                            }
                            revertedCount++;
                            Logger.Info($"[FileHistory]  已回退: {Path.GetFileName(change.FilePath)}");
                        }
                        // ── 情况2：纯新建文件 → 删除文件 ──
                        else if (change.LinesAdded > 0 && change.LinesRemoved == 0)
                        {
                            if (File.Exists(change.FilePath))
                            {
                                await Task.Run(() => File.Delete(change.FilePath));
                                revertedCount++;
                                Logger.Info($"[FileHistory]  已删除新建文件: {Path.GetFileName(change.FilePath)}");
                            }
                        }
                        // ── 情况3：文件被删除 → 从 OriginalContent 恢复（若已捕获）──
                        else if (change.LinesRemoved < 0)
                        {
                            if (!string.IsNullOrEmpty(change.OriginalContent))
                            {
                                string? dir = Path.GetDirectoryName(change.FilePath);
                                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                                    Directory.CreateDirectory(dir);

                                // 已打开文档 → buffer+编辑器 Save；未打开 → 裸写盘
                                bool restoredViaBuffer = await EditBufferApplier.TryWriteOpenDocumentAsync(
                                    change.FilePath, change.OriginalContent);
                                if (!restoredViaBuffer)
                                    await Task.Run(() =>
                                        File.WriteAllText(change.FilePath, change.OriginalContent, Encoding.UTF8));

                                revertedCount++;
                                Logger.Info($"[FileHistory]  已恢复删除的文件: {Path.GetFileName(change.FilePath)}");
                            }
                            else
                            {
                                Logger.Warn($"[FileHistory] 无法恢复删除的文件（缺少原始内容）: {Path.GetFileName(change.FilePath)}");
                                failedCount++;
                            }
                        }
                        else
                        {
                            Logger.Warn($"[FileHistory] 无法回退（缺少原始内容）: {Path.GetFileName(change.FilePath)}");
                            failedCount++;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"[FileHistory] 回退失败: {change.FilePath} - {ex.Message}", ex);
                        failedCount++;
                    }
                }

                lock (_lock) { _fileChangeHistory.Remove(userMsgIndex); }

                // 本轮改动已被回退，同步清理消息上登记的文件改动
                ClearRecordedFileChanges(userMsgIndex);

                StatusLabel.Text = revertedCount > 0
                    ? (failedCount > 0
                        ? string.Format(L["agent.revert.revertedCountFailed"], revertedCount, failedCount)
                        : string.Format(L["agent.revert.revertedCount"], revertedCount))
                    : L["agent.revert.revertedNone"];
                Logger.Info($"[FileHistory] 回退完成: {revertedCount} 成功, {failedCount} 失败");

                RefreshChangeSummary();
            }
            else
            {
                // ── 用户选择了「否」：保留文件，注入提示让 AI 以磁盘最新文件为准 ──
                lock (_lock) { _fileChangeHistory.Remove(userMsgIndex); }

                // 注入系统提示：告知 AI 对话历史中的代码可能已过时，应以磁盘最新文件为准
                _contextManager.AddCustomMessage("system", LocalizationService.Instance["agent.revert.staleCodeHint"]);

                StatusLabel.Text = L["agent.revert.keepChanges"];
                Logger.Info($"[FileHistory] {L["agent.revert.keepChanges"]}");
            }

            return true;
        }

        /// <summary>
        /// 将指定索引的助手消息标记为「未完成」（用户停止/异常中断），
        /// 并同步对话树中对应节点（树为权威源），随后触发会话持久化。
        /// 末尾未完成轮的重试/编辑据此走原地路径（不产生分支）。
        /// </summary>
        /// <param name="msgIndex">_messages 集合中的消息索引；越界/非助手消息时静默忽略。</param>
        private void MarkAssistantMessageIncomplete(int msgIndex)
        {
            ChatMessage? msg = null;
            lock (_lock)
            {
                if (msgIndex >= 0 && msgIndex < _messages.Count)
                    msg = _messages[msgIndex];
            }
            if (msg == null || msg.Role != "assistant") return;

            msg.IsIncomplete = true;

            // 树为权威源：按 NodeId 定位节点；若节点消息与列表对象非同一引用则补偿同步
            var node = string.IsNullOrEmpty(msg.NodeId) ? null : EnsureTree().FindNode(msg.NodeId);
            if (node?.Message != null && !ReferenceEquals(node.Message, msg))
                node.Message.IsIncomplete = true;

            // 触发会话持久化，确保标记随 TreeDataJson 落盘（重启/切会话后仍生效）
            try { SaveCurrentSession(); }
            catch (Exception ex) { Logger.Warn($"[Incomplete] 保存未完成标记失败: {ex.Message}"); }
        }

        /// <summary>
        /// 清除指定索引助手消息的「未完成」标记（正常完成或原地重发成功后调用）。
        /// </summary>
        /// <param name="msgIndex">_messages 集合中的消息索引；越界/非助手消息时静默忽略。</param>
        private void ClearAssistantMessageIncomplete(int msgIndex)
        {
            ChatMessage? msg = null;
            lock (_lock)
            {
                if (msgIndex >= 0 && msgIndex < _messages.Count)
                    msg = _messages[msgIndex];
            }
            if (msg == null || msg.Role != "assistant") return;

            msg.IsIncomplete = false;
            var node = string.IsNullOrEmpty(msg.NodeId) ? null : EnsureTree().FindNode(msg.NodeId);
            if (node?.Message != null && !ReferenceEquals(node.Message, msg))
                node.Message.IsIncomplete = false;
        }

        /// <summary>
        /// 按内容级信号判定助手消息是否以「非正常完成」收尾：
        /// 用户取消（BaseAgent 流取消 catch 写入）、推理循环自动停止、流断点续传彻底失败。
        /// 哨兵文案与 BaseAgent 侧集中维护，改动其一必须同步另一处。
        /// </summary>
        /// <param name="content">助手消息最终正文。</param>
        /// <returns>true 表示该消息应被标记为未完成。</returns>
        private static bool LooksInterrupted(string? content)
        {
            if (string.IsNullOrEmpty(content)) return false;
            return content.Contains("操作已被取消")
                || content.Contains("已自动停止本轮生成")
                || (content.Contains("网络连接在") && content.Contains("次重试后仍未恢复"));
        }

        /// <summary>
        /// 重试某个助手消息：EditAgent 原地替换，其他 Agent 产生分叉。
        /// </summary>
        private async Task RetryMessageAsync(int assistantMsgIndex)
        {
            ChatMessage assistantMsg;
            lock (_lock)
            {
                if (IsActiveSessionGenerating())
                {
                    _ = Task.Run(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        StatusLabel.Text = LocalizationService.Instance["agent.status.busyRetry"];
                    });
                    return;
                }
                if (assistantMsgIndex < 0 || assistantMsgIndex >= _messages.Count) return;
                assistantMsg = _messages[assistantMsgIndex];
                if (assistantMsg.Role != "assistant") return;
            }

            try
            {
                // ── 通过消息索引找到对应的助手 ConvNode ──
                ConvNode? assistantNode = GetConvNodeByMessageIndex(assistantMsgIndex);
                if (assistantNode == null || !assistantNode.IsAssistantMessage) return;

                var tree = EnsureTree();

                // ── 优先使用助手回复创建时记录的用户锚点 ──
                // Role=="user" 只表示协议角色，不能用来反推 UI 中真正触发本轮的用户消息；
                // Agent 引导、恢复提示和 Handoff 都可能产生额外的 user 角色消息。
                ConvNode? retryUserNode = null;
                if (!string.IsNullOrEmpty(assistantMsg.RetryAnchorNodeId))
                {
                    var anchorNode = tree.FindNode(assistantMsg.RetryAnchorNodeId);
                    if (anchorNode != null && anchorNode.IsUserMessage)
                        retryUserNode = anchorNode;
                }

                // 兼容旧会话：没有锚点时按树祖先关系回退查找。
                retryUserNode ??= tree.FindNearestUserAncestor(assistantNode);
                if (retryUserNode == null)
                {
                    Logger.Warn($"[Retry] 无法为助手节点找到所属用户节点 (nodeId={assistantNode.Id})");
                    return;
                }

                int userMsgIndex = GetMessageIndexByNodeId(retryUserNode.Id);

                if (userMsgIndex < 0) return;
                assistantMsg.RetryAnchorNodeId = retryUserNode.Id;

                bool canProceed = await CheckAndRevertFileChangesAsync(userMsgIndex);
                if (!canProceed) return;

                // ── 原地路径门控：EditAgent（原有行为）或「活跃路径末尾的未完成轮」（未完成轮改造新增）──
                // 二者都走「移除节点后重新生成」，不调用 ForkAt、不写 ForkReason、不产生分支。
                bool isEditAgent = assistantMsg.AgentType == AgentType.Edit;
                bool useInPlace = isEditAgent || tree.IsTrailingIncompleteTurn(assistantNode);

                if (useInPlace)
                {
                    // ── 原地路径：移除旧助手节点及其后代，重置到用户节点，重新生成 ──
                    tree.ClearIncomplete(assistantNode); // 防御：清除即将移除节点的残留标记
                    tree.RemoveNodeFromTree(assistantNode);
                    Logger.Info($"[{(isEditAgent ? "EditAgent" : "IncompleteRetry")}] 重试消息：移除旧助手节点 (nodeId={assistantNode.Id})，不产生分支");
                }
                else
                {
                    // ── 其他 Agent：树状分叉 ──
                    var newAssistantMsg = new ChatMessage
                    {
                        Role = "assistant",
                        Content = string.Empty,
                        ReasoningContent = string.Empty,
                        Timestamp = DateTime.Now,
                        IsStreaming = true,
                        IsRendered = false,
                        ForkReason = "retry",
                        AgentType = assistantMsg.AgentType,
                        RetryAnchorNodeId = retryUserNode.Id,
                    };
                    tree.ForkAt(assistantNode, newAssistantMsg, "retry");
                    Logger.Info($"[Tree] 重试消息：树状分叉 (nodeId={assistantNode.Id})");
                }

                // ── 同步消息列表并重建上下文 ──
                RebuildFromTree();
                RebuildContextFromTree();
                TouchCurrentSessionLastActive();

                // ── 恢复系统级上下文（Clear() 会清空 system prompt / memory / skill）──
                await RestoreSystemContextAsync();

                // ── 重新发送用户消息生成新的助手回复 ──
                ChatMessage? userMsg = null;
                int newUserMsgIndex = GetMessageIndexByNodeId(retryUserNode.Id);
                lock (_lock)
                {
                    if (newUserMsgIndex >= 0 && newUserMsgIndex < _messages.Count)
                        userMsg = _messages[newUserMsgIndex];
                }

                if (userMsg != null)
                    await ResendUserMessageAsync(newUserMsgIndex, userMsg);
            }
            catch (Exception ex)
            {
                Logger.Error($"RetryMessageAsync 异常: {ex.Message}", ex);
                lock (_lock) { _isGenerating = false; }
                UpdateButtonsState();
            }
        }

        /// <summary>
        /// 按对话树节点 ID 查找当前扁平消息列表中的索引。
        /// </summary>
        private int GetMessageIndexByNodeId(string nodeId)
        {
            if (string.IsNullOrEmpty(nodeId)) return -1;

            lock (_lock)
            {
                for (int i = 0; i < _messages.Count; i++)
                {
                    if (string.Equals(_messages[i].NodeId, nodeId, StringComparison.Ordinal))
                        return i;
                }
            }

            return -1;
        }

        /// <summary>
        /// 编辑某条用户消息后重新发送。
        /// </summary>
        private async Task EditMessageAsync(int userMsgIndex)
        {
            lock (_lock)
            {
                if (IsActiveSessionGenerating())
                {
                    _ = Task.Run(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        StatusLabel.Text = LocalizationService.Instance["agent.status.busyEdit"];
                    });
                    return;
                }
                if (userMsgIndex < 0 || userMsgIndex >= _messages.Count) return;
                var msg = _messages[userMsgIndex];
                if (msg.Role != "user") return;
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            // 确保输入框可编辑
            UpdateButtonsState();

            string? originalContent = null;
            lock (_lock)
            {
                var uMsg = _messages[userMsgIndex];
                originalContent = uMsg.Content;
            }

            // ── 在用户气泡处显示内联编辑区 ──
            string inlineEditJs = ChatHtmlService.BuildInlineEditJs(userMsgIndex, originalContent ?? string.Empty);
            try
            {
                await ChatWebView.CoreWebView2.ExecuteScriptAsync(inlineEditJs);
            }
            catch { }

            _pendingEditMsgIndex = userMsgIndex;

            // ── 编辑仅在上方内联编辑区进行，不同步填充下方输入框 ──

            StatusLabel.Text = LocalizationService.Instance["status.editMessageHint"];
        }

        /// <summary>
        /// 待编辑的用户消息索引，-1 表示无。
        /// </summary>
        private int _pendingEditMsgIndex = -1;

        /// <summary>WebView 重建后重新显示尚未提交的内联编辑区。</summary>
        private async Task ReplayPendingInlineEditAsync()
        {
            if (!TryGetPendingInlineEditState(out int msgIndex, out string originalContent))
                return;

            if (ChatWebView?.CoreWebView2 == null || !_pageReady)
                return;

            try
            {
                string inlineEditJs = ChatHtmlService.BuildInlineEditJs(msgIndex, originalContent);
                await ChatWebView.CoreWebView2.ExecuteScriptAsync(inlineEditJs);
                StatusLabel.Text = LocalizationService.Instance["status.editMessageHint"];
                Logger.Info($"[WebViewLifecycle] 页面重建后已恢复内联编辑区: msgIdx={msgIndex}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[WebViewLifecycle] 恢复内联编辑区失败: {ex.Message}");
            }
        }

        internal bool TryGetPendingInlineEditState(out int msgIndex, out string originalContent)
        {
            lock (_lock)
            {
                msgIndex = _pendingEditMsgIndex;
                originalContent = string.Empty;
                if (msgIndex < 0 || msgIndex >= _messages.Count
                    || !string.Equals(_messages[msgIndex].Role, "user", StringComparison.Ordinal))
                {
                    return false;
                }

                originalContent = _messages[msgIndex].Content ?? string.Empty;
                return true;
            }
        }

        /// <summary>
        /// 处理编辑后重新发送：在用户节点处产生分叉（新 User），切换到新分支后重新生成。
        /// </summary>
        private async Task HandleEditResendAsync(int userMsgIndex, string newContent)
        {
            _pendingEditMsgIndex = -1;

            CancellationTokenSource editCts;
            lock (_lock)
            {
                // 重入保护按「当前会话是否在跑」判断：别的会话在后台执行时，
                // 当前会话应当仍可正常编辑重发，否则一个后台任务会锁死整个界面。
                if (IsActiveSessionGenerating()) return;
                editCts = CreateNewStreamingCts();
                _isGenerating = true;
            }
            UpdateButtonsState();
            InputTextBox.Text = string.Empty;
            // 编辑重发不消费附件，只清空文本；同步草稿缓存避免切走再切回时把这段文本填回输入框
            SaveActiveSessionInputDraft();
            StatusLabel.Text = LocalizationService.Instance["agent.status.regenerating"];

            bool canProceed = await CheckAndRevertFileChangesAsync(userMsgIndex);
            if (TryCompleteCancelledGeneration(editCts))
                return;

            if (!canProceed)
            {
                lock (_lock) { _isGenerating = false; }
                UpdateButtonsState();
                StatusLabel.Text = LocalizationService.Instance["status.ready"];
                return;
            }

            try
            {
                // ── 通过消息索引找到对应的用户 ConvNode ──
                ConvNode? userNode = GetConvNodeByMessageIndex(userMsgIndex);
                if (userNode == null || !userNode.IsUserMessage)
                {
                    lock (_lock) { _isGenerating = false; }
                    UpdateButtonsState();
                    StatusLabel.Text = LocalizationService.Instance["status.ready"];
                    return;
                }

                ChatMessage? originalUserMsg = null;
                lock (_lock)
                {
                    if (userMsgIndex >= 0 && userMsgIndex < _messages.Count)
                        originalUserMsg = _messages[userMsgIndex];
                }

                var tree = EnsureTree();
                var editedUserMsg = new ChatMessage
                {
                    Role = "user",
                    Content = newContent,
                    AttachedFileNames = originalUserMsg?.AttachedFileNames ?? new List<string>(),
                    AttachedFiles = originalUserMsg?.AttachedFiles ?? new List<FileParseResult>(),
                    AttachedImageDataUris = originalUserMsg?.AttachedImageDataUris ?? new List<string>(),
                    AttachedImageFileNames = originalUserMsg?.AttachedImageFileNames ?? new List<string>(),
                    AttachedImagePaths = originalUserMsg?.AttachedImagePaths ?? new List<string>(),
                    AttachedPdfPaths = originalUserMsg?.AttachedPdfPaths ?? new List<string>(),
                    AttachedPresentationPaths = originalUserMsg?.AttachedPresentationPaths ?? new List<string>(),
                    Timestamp = DateTime.Now,
                    AgentType = originalUserMsg?.AgentType, // 保留原 Agent 类型
                };

                // ── 编辑重发门控：末尾未完成轮原地替换（不产生分支），其余保持原有分支行为 ──
                if (tree.IsTrailingIncompleteUserTurn(userNode))
                {
                    // 末尾未完成轮：原地替换用户消息。
                    // ReplaceInPlace 会剪枝该节点下所有子节点（含未完成助手回复），
                    // 并将 ForkReason 置 null（分支导航不渲染）。
                    tree.ReplaceInPlace(userNode, editedUserMsg);
                    Logger.Info($"[Tree] 编辑消息：末尾未完成轮原地替换 (nodeId={userNode.Id})");
                }
                else
                {
                    // 新增一个 user 轮次并建立分支，保留原始提问，形成标准的多轮对话历史。
                    editedUserMsg.ForkReason = "edit";
                    tree.ForkAt(userNode, editedUserMsg, "edit");
                    Logger.Info($"[Tree] 编辑消息：新增用户分支 (nodeId={userNode.Id})");
                }

                // ── 同步消息列表并重建上下文 ──
                RebuildFromTree();
                // 编辑是一条全新的替代分支：只能继承编辑点之前的树路径，
                // 不能再从旧 ApiHistory 补回被编辑回合或其分支的 tool/system 记录。
                RebuildContextFromTree(includeApiHistory: false);
                SynchronizeActiveSessionApiHistory();

                // ── 恢复系统级上下文（Clear() 会清空 system prompt / memory / skill）──
                await RestoreSystemContextAsync();
                if (TryCompleteCancelledGeneration(editCts))
                    return;

                // ── 重新发送 ──
                int newUserMsgIndex = -1;
                ChatMessage? newUserMsg = null;
                lock (_lock)
                {
                    for (int i = _messages.Count - 1; i >= 0; i--)
                    {
                        if (_messages[i].Role == "user")
                        {
                            newUserMsg = _messages[i];
                            newUserMsgIndex = i;
                            break;
                        }
                    }
                }

                if (newUserMsg != null)
                    await ResendUserMessageAsync(newUserMsgIndex, newUserMsg, editCts, isEditResend: true);
            }
            catch (Exception ex)
            {
                Logger.Error($"HandleEditResendAsync 异常: {ex.Message}", ex);
                lock (_lock) { _isGenerating = false; }
                UpdateButtonsState();
                StatusLabel.Text = LocalizationService.Instance["status.ready"];
            }
        }

        /// <summary>
        /// 在兄弟分支间导航（树状分叉切换）。
        /// </summary>
        private async Task NavigateBranchAsync(string nodeId, int direction)
        {
            try
            {
                var tree = EnsureTree();
                var node = tree.FindNode(nodeId);
                if (node == null) return;

                var newLeaf = tree.NavigateSibling(node, direction);
                if (newLeaf == null) return; // 边界，无法切换

                // ── 同步消息列表并重建上下文 ──
                RebuildFromTree();
                RebuildContextFromTree();

                // ── 恢复系统级上下文（Clear() 会清空 system prompt / memory / skill）──
                await RestoreSystemContextAsync();

                // ── 更新浏览器 ──
                UpdateBrowser();

                await Task.CompletedTask;
            }
            catch (Exception ex)
            {
                Logger.Error($"NavigateBranchAsync 异常: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 从树活跃路径重建上下文管理器（用于分支切换后同步，或作为 RestoreFullContext 的回退路径）。
        /// 树节点不包含 tool_calls / tool / system 角色，这些信息从 ApiHistory 补充。
        /// 注意：此方法仅在 ApiHistory 为空或 RestoreFullContext 失败时作为回退使用；
        /// 正常情况下优先使用 RestoreFullContext（完整数据源）。
        /// </summary>
        /// <param name="includeApiHistory">
        /// 是否允许从旧的 ApiHistory 补充 tool/system/tool_calls。编辑消息时必须为 false，
        /// 否则被编辑分支的历史会重新进入上下文。
        /// </param>
        private void RebuildContextFromTree(bool includeApiHistory = true)
        {
            if (_tree == null) return;

            lock (_lock)
            {
                _contextManager.Clear();
                var path = _tree.GetActivePath();
                foreach (var node in path)
                {
                    if (node.Message == null) continue;
                    var msg = node.Message;
                    string content = msg.Content ?? string.Empty;

                    if (msg.Role == "user")
                    {
                        // 用户消息：附加文件内容（如有）
                        if (msg.AttachedFiles.Count > 0)
                        {
                            string fileContext = FileParserService.FormatParseResultsForContext(msg.AttachedFiles);
                            if (!string.IsNullOrEmpty(fileContext))
                                content = fileContext + "\n" + content;
                        }
                        // 视觉轮次在树中的 Content 可能为空，图片只存在于附件字段中。
                        // 必须重建 MultimodalContent，否则重启后 ContextManager 会一直被判定为空。
                        List<ChatContentPart>? visualParts = BuildStoredVisionContent(msg);
                        _contextManager.AddUserMessage(content, visualParts);
                    }
                    else if (msg.Role == "assistant")
                    {
                        // 编辑分支不使用旧 ApiHistory，树节点是唯一的可用来源。
                        // 思考模式下 DeepSeek 要求历史 assistant 继续携带 reasoning_content；
                        // 丢掉该字段会让停止后编辑重发直接返回 HTTP 400。
                        string? reasoning = string.IsNullOrEmpty(msg.ReasoningContent)
                            ? null
                            : msg.ReasoningContent;
                        _contextManager.AddAssistantMessage(content, reasoning);
                    }
                }

                // ── 从 ApiHistory 补充 tool / system / 含tool_calls的assistant 消息 ──
                if (includeApiHistory
                    && _activeSession?.ApiHistory != null
                    && _activeSession.ApiHistory.Count > 0)
                {
                    foreach (var apiMsg in _activeSession.ApiHistory)
                    {
                        if (apiMsg.Role == "tool" && !string.IsNullOrEmpty(apiMsg.ToolCallId))
                        {
                            _contextManager.AddToolResult(apiMsg.ToolCallId,
                                apiMsg.Name ?? "unknown", apiMsg.Content ?? string.Empty,
                                apiMsg.MultimodalContent);
                        }
                        else if (apiMsg.Role == "system")
                        {
                            _contextManager.AddCustomMessage("system", apiMsg.Content ?? string.Empty);
                        }
                        else if (apiMsg.Role == "assistant" && apiMsg.ToolCalls != null && apiMsg.ToolCalls.Count > 0)
                        {
                            // 补充含 tool_calls 的 assistant 消息（树节点不包含此字段）
                            _contextManager.AddAssistantMessage(apiMsg.Content, apiMsg.ReasoningContent, apiMsg.ToolCalls);
                        }
                    }
                }

                string historyStatus = !includeApiHistory
                    ? "（编辑分支：未使用旧 ApiHistory）"
                    : _activeSession?.ApiHistory?.Count > 0
                        ? $" (+ {_activeSession.ApiHistory.Count} 条 ApiHistory 补充)"
                        : "（旧 ApiHistory 为空）";
                Logger.Info($"[Tree→Context] 已从 {path.Count} 个节点重建上下文{historyStatus}");
            }

            // 分支切换同步：分支身份取活动叶子 Id；变化时由服务层归零分支内轮次
            SyncBranchToBuiltInTools();
        }

        /// <summary>
        /// 把当前对话分支键同步给内置工具服务。分支变化时由 EnterBranch 归零分支内轮次；
        /// 分支未变化时不产生副作用（幂等）。
        /// </summary>
        private void SyncBranchToBuiltInTools()
        {
            if (_builtInToolService == null) return;

            // 分支身份取活动叶子节点 Id：ForkAt / ReplaceInPlace / NavigateSibling 都会改写 ActiveLeaf
            string? branchKey = _tree?.ActiveLeaf?.Id;
            // 与上次同步值一致时直接返回，避免连续重建上下文把分支内轮次反复清零
            if (string.Equals(_lastSyncedBranchKey, branchKey, StringComparison.Ordinal)) return;

            _lastSyncedBranchKey = branchKey;
            _builtInToolService.EnterBranch(branchKey);   // null → 服务内回退，不改动轮次
        }

        /// <summary>
        /// 清空控件侧记录的分支键。会话切换/新建会话/清空会话时调用，
        /// 与服务侧 ResetConversationState 清空 _currentBranchKey 保持一致。
        /// </summary>
        private void ResetSyncedBranchKey()
        {
            _lastSyncedBranchKey = null;
        }

        /// <summary>
        /// 将当前上下文同步回活跃会话，立即截断已经离开活跃分支的旧 ApiHistory。
        /// 用于编辑/分支切换后，避免下一次从 ApiHistory 恢复时把旧分支重新带回来。
        /// </summary>
        private void SynchronizeActiveSessionApiHistory()
        {
            if (_activeSession == null)
                return;

            _activeSession.ApiHistory = _contextManager.GetFullContext();

            // 截断结果只停留在内存：不同步落盘的话，进程异常退出后磁盘上还是截断前的旧分支。
            // 后台通道自带内容哈希去重，没有变化时不会重复写盘。
            if (_sessionsContainer != null)
                ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
        }

        /// <summary>
        /// 重新发送用户消息的核心逻辑。
        /// </summary>
        private async Task ResendUserMessageAsync(
            int userMsgIndex,
            ChatMessage userMsg,
            CancellationTokenSource? existingCts = null,
            bool isEditResend = false)
        {
            if (_options == null || string.IsNullOrEmpty(_options.ApiKey))
            {
                StatusLabel.Text = LocalizationService.Instance["status.apiKeyMissing"];
                lock (_lock) { _isGenerating = false; }
                UpdateButtonsState();
                return;
            }

            if (!EnsureApiServiceInitialized())
                return;

            if (existingCts?.IsCancellationRequested == true)
            {
                TryCompleteCancelledGeneration(existingCts);
                return;
            }

            var retryCts = existingCts ?? CreateNewStreamingCts();
            lock (_lock) { _isGenerating = true; }
            UpdateButtonsState();

            // ── 记录 Token 用量日志 ──
            var tokenStats = _contextManager.GetStats();
            Logger.Info($"[TokenUsage] 当前对话 Token: {tokenStats.EstimatedTokens:N0}/{tokenStats.TokenBudget:N0} ({tokenStats.UsagePercent:F1}%) | 轮次: {tokenStats.TurnCount} | 消息: {tokenStats.MessageCount}");

            // ── 树状结构：不再需要裁剪 _messages（分支切换时已由 SyncMessagesFromTree 处理）──
            // ── 树状结构：上下文已由 RebuildContextFromTree 重建，无需手动检查 userExistsInHistory ──

            ChatMessage? assistantMsg = null;
            int newAssistantIdx = -1;

            try
            {
                StatusLabel.Text = LocalizationService.Instance["status.thinking"];

                string userContent = userMsg.Content ?? string.Empty;
                // 编辑后的消息只以当前文本作为本轮问题。普通重试才额外拼接历史摘要，
                // 避免旧问题、旧回答或半截回复再次进入当前 user 消息。
                string enrichedContent = BuildResendPromptContent(
                    userContent,
                    isEditResend,
                    GetConversationContextForRetry);

                if (_activeAgent != null && _agentFactory != null && !string.IsNullOrEmpty(userContent) && !userContent.StartsWith("/"))
                {
                    // ── 保留原始 @agent 显式路由，避免重试时重新判断 ──
                    AgentRoutingResult routing;
                    if (userMsg.AgentType != null && userMsg.AgentType != AgentType.Ask)
                    {
                        routing = new AgentRoutingResult
                        {
                            TargetAgent = userMsg.AgentType.Value,
                            Confidence = "high",
                            NeedsPlanning = userMsg.AgentType == AgentType.Plan,
                            IsExplicit = true,
                        };
                        Logger.Info($"[Retry] 使用原始 AgentType: {userMsg.AgentType.Value}，跳过重新路由");
                    }
                    else
                    {
                        routing = new AgentRoutingResult { TargetAgent = AgentType.Ask, Confidence = "high", NeedsPlanning = false };
                    }

                    // ── 统一通过 Agent 路径重试（移除旧的 needsAgent 分支）──
                    Logger.Info($"[Retry] 重新路由到 Agent: {routing.TargetAgent}" +
                        $", NeedsPlanning={routing.NeedsPlanning}");

                    string fileContext = string.Empty;
                    if (userMsg.AttachedFiles.Count > 0)
                        fileContext = FileParserService.FormatParseResultsForContext(userMsg.AttachedFiles);

                    if (!isEditResend)
                    {
                        string conversationContext = GetConversationContextForRetry();
                        if (!string.IsNullOrEmpty(conversationContext))
                        {
                            fileContext = string.IsNullOrEmpty(fileContext)
                                ? conversationContext
                                : conversationContext + "\n\n" + fileContext;
                        }
                    }

                    TryReuseRetryPlaceholder(out assistantMsg, out newAssistantIdx);

                    await RunAgentWorkflowAsync(enrichedContent, fileContext, routing);
                    RecordAgentFileChanges(userMsgIndex);

                    lock (_lock) { _isGenerating = false; }
                    UpdateButtonsState();
                    StatusLabel.Text = LocalizationService.Instance["status.ready"];
                    return;
                }

                // ── Agent 系统不可用时拒绝重试，避免静默回退到已移除的非 Agent 路径 ──
                Logger.Error("[Retry] Agent 系统未初始化，无法重试");
                lock (_lock) { _isGenerating = false; }
                UpdateButtonsState();
                StatusLabel.Text = LocalizationService.Instance["status.ready"];
            }
            catch (OperationCanceledException)
            {
                Logger.Info("[Retry] 用户停止生成");
                if (assistantMsg != null)
                {
                    assistantMsg.Content += "\n\n*[已停止]*";
                    assistantMsg.IsStreaming = false;
                    BatchStreamingUpdate(newAssistantIdx, assistantMsg.TimelineContent, assistantMsg.ReasoningContent, isComplete: true, finalContent: assistantMsg.Content);
                    PostStreamEnd(newAssistantIdx, assistantMsg.Content, assistantMsg.ReasoningContent,
                        expectedMessage: assistantMsg);
                    MarkAssistantMessageIncomplete(newAssistantIdx); // 标记未完成：后续重试/编辑走原地路径
                }
            }
            catch (ObjectDisposedException) when (retryCts?.IsCancellationRequested == true)
            {
                // 用户点击停止导致 SslStream 释放，兜底处理为停止
                Logger.Info("[Retry] 用户停止生成 (ObjectDisposed)");
                if (assistantMsg != null)
                {
                    assistantMsg.Content += "\n\n*[已停止]*";
                    assistantMsg.IsStreaming = false;
                    BatchStreamingUpdate(newAssistantIdx, assistantMsg.TimelineContent, assistantMsg.ReasoningContent, isComplete: true, finalContent: assistantMsg.Content);
                    PostStreamEnd(newAssistantIdx, assistantMsg.Content, assistantMsg.ReasoningContent,
                        expectedMessage: assistantMsg);
                    MarkAssistantMessageIncomplete(newAssistantIdx); // 标记未完成：后续重试/编辑走原地路径
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"[Retry] API 出错", ex);
                if (assistantMsg != null)
                {
                    assistantMsg.Content = $"抱歉，发生了错误，请重试。\n\n```\n{ex.Message}\n```";
                    assistantMsg.IsStreaming = false;
                    BatchStreamingUpdate(newAssistantIdx, assistantMsg.TimelineContent, assistantMsg.ReasoningContent, isComplete: true, finalContent: assistantMsg.Content);
                    PostStreamEnd(newAssistantIdx,
                        assistantMsg.Content, assistantMsg.ReasoningContent, expectedMessage: assistantMsg);
                    MarkAssistantMessageIncomplete(newAssistantIdx); // 标记未完成：后续重试/编辑走原地路径
                }
            }
            finally
            {
                if (assistantMsg != null)
                    assistantMsg.IsStreaming = false;
                lock (_lock) { _isGenerating = false; }
                StatusLabel.Text = string.Empty;
                DisposeStreamingCts(retryCts);
                UpdateButtonsState();
            }
        }

        /// <summary>
        /// 检查树活跃路径末尾是否已有 retry fork 产生的空 streaming assistant 占位。
        /// 有则复用（避免重试时出现两个"思考中…"气泡），返回 true；
        /// 无则返回 false，调用方需自行创建新 assistant。
        /// </summary>
        private bool TryReuseRetryPlaceholder(out ChatMessage? assistantMsg, out int newAssistantIdx)
        {
            assistantMsg = null;
            newAssistantIdx = -1;

            lock (_lock)
            {
                if (_tree != null)
                {
                    var path = _tree.GetActivePath();
                    var lastNode = path.Count > 0 ? path[path.Count - 1] : null;
                    if (lastNode?.Message != null
                        && lastNode.Message.Role == "assistant"
                        && lastNode.Message.IsStreaming
                        && string.IsNullOrEmpty(lastNode.Message.Content))
                    {
                        assistantMsg = lastNode.Message;
                        newAssistantIdx = _messages.Count - 1;
                        // 更新占位文本，准备接收流式内容
                        assistantMsg.Content = string.Empty;
                        assistantMsg.ReasoningContent = string.Empty;
                        Logger.Info($"[Retry] 复用 retry fork 占位 assistant (idx={newAssistantIdx}), nodeId={lastNode.Id}");
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// 内联编辑确认：接收用户在气泡中编辑后的新文本，处理重新发送。
        /// </summary>
        private async Task HandleEditConfirmAsync(int userMsgIndex, string newContent)
        {
            lock (_lock)
            {
                if (IsActiveSessionGenerating())
                {
                    _ = Task.Run(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        StatusLabel.Text = LocalizationService.Instance["agent.status.busyConfirm"];
                    });
                    return;
                }
                if (_pendingEditMsgIndex < 0) return;
            }

            _pendingEditMsgIndex = -1;

            // 移除内联编辑区 UI（以编辑按钮为锚点，与 BuildInlineEditJs 保持一致）
            try
            {
                if (ChatWebView.CoreWebView2 != null)
                {
                    await ChatWebView.CoreWebView2.ExecuteScriptAsync(
                        $"(function(){{" +
                        $"var eb=document.getElementById('edit-btn-{userMsgIndex}');if(!eb)return;" +
                        $"var bubble=eb.closest('.msg-bubble');if(!bubble)return;" +
                        $"var editArea=bubble.querySelector('.inline-edit-area');if(editArea)editArea.remove();" +
                        $"eb.style.display='';" +
                        $"}})();");
                }
            }
            catch { }

            await HandleEditResendAsync(userMsgIndex, newContent);
        }

        /// <summary>
        /// 内联编辑取消：恢复用户消息原样，清除编辑状态。
        /// </summary>
        private async Task HandleEditCancelAsync(int userMsgIndex)
        {
            _pendingEditMsgIndex = -1;

            // 恢复消息正文为原始内容
            string? originalText = null;
            lock (_lock)
            {
                if (userMsgIndex >= 0 && userMsgIndex < _messages.Count)
                {
                    var msg = _messages[userMsgIndex];
                    if (msg.Role == "user")
                        originalText = msg.Content;
                }
            }

            try
            {
                if (ChatWebView.CoreWebView2 != null)
                {
                    string restoreJs = ChatHtmlService.BuildRestoreMessageJs(userMsgIndex, originalText ?? string.Empty);
                    await ChatWebView.CoreWebView2.ExecuteScriptAsync(restoreJs);
                }
            }
            catch { }

            StatusLabel.Text = LocalizationService.Instance["status.ready"];
        }

        #endregion
    }
}
