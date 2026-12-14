using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using DeepSeek_v4_for_VisualStudio.Utils;
using Microsoft.VisualStudio.Shell;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.View
{
    /// <summary>
    /// 计划上下文后续路由：存在待执行计划时，普通输入统一交给 Ask 自主判断。
    /// </summary>
    public partial class DeepSeekChatControl
    {
        #region Plan Contextual Intent Detection

        /// <summary>
        /// 待执行计划的后续普通输入统一交给 Ask。
        /// Ask 会携带 Plan 最终输出和判断提示，自行决定修改计划、执行计划或正常回答。
        /// 用户显式 @Agent 时仍尊重显式路由；点击“开始执行”按钮不经过本方法。
        /// </summary>
        private AgentRoutingResult OverrideRoutingForPlanContext(string userText, AgentRoutingResult originalRouting)
        {
            // 用户显式指定 Agent（如 @plan / @edit），尊重用户意图，不覆盖
            if (originalRouting.IsExplicit)
                return originalRouting;

            // 没有待处理计划时，尝试从持久化的 HandoffJson 恢复
            if (_pendingHandoff == null || !_pendingHandoff.ShowContinueOn)
            {
                _pendingHandoff = TryRestorePendingHandoffFromMessages();
            }

            // 仍未找到待处理计划，不覆盖路由
            if (!ShouldRoutePlanFollowUpToAsk(
                    originalRouting.IsExplicit,
                    _pendingHandoff?.ShowContinueOn == true))
            {
                return originalRouting;
            }

            Logger.Info($"[PlanContext] 待执行计划的后续输入交给 Ask 判断: \"{userText.Truncate(50)}\"");
            return new AgentRoutingResult
            {
                TargetAgent = AgentType.Ask,
                Confidence = "high",
                NeedsPlanning = false,
                IsExplicit = false,
                TaskSize = originalRouting.TaskSize,
            };
        }

        /// <summary>
        /// 判断后续输入是否应进入 Ask 的待执行计划判断路径。
        /// </summary>
        /// <param name="isExplicit">用户是否显式指定了 Agent。</param>
        /// <param name="hasPendingPlan">是否存在待执行计划。</param>
        /// <returns>非显式路由且存在待执行计划时返回 true。</returns>
        internal static bool ShouldRoutePlanFollowUpToAsk(bool isExplicit, bool hasPendingPlan)
            => !isExplicit && hasPendingPlan;

        /// <summary>
        /// 从消息列表的 HandoffJson 中恢复 _pendingHandoff（用于会话切换后的上下文感知路由）。
        /// </summary>
        private AgentHandoff? TryRestorePendingHandoffFromMessages()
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
                            var handoff = JsonSerializer.Deserialize<AgentHandoff>(
                                msg.HandoffJson,
                                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                            if (handoff != null && handoff.ShowContinueOn)
                            {
                                Logger.Info("[PlanContext] 从 HandoffJson 恢复 _pendingHandoff");
                                return handoff;
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"[PlanContext] 反序列化 HandoffJson 失败: {ex.Message}");
                        }
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// 为待执行计划的后续 Ask 回合准备上下文：
        /// 装载 Plan 最终输出与原计划，让 Ask 自行判断用户意图。
        /// </summary>
        /// <param name="context">本轮 Agent 执行上下文。</param>
        internal void PreparePendingPlanFollowUpContext(AgentContext context)
        {
            if (context == null) return;

            string? planOutput = TryGetPendingPlanOutput();
            if (string.IsNullOrWhiteSpace(planOutput))
                return;

            context.PendingPlanOutput = planOutput.Trim();
            if (TryLoadExistingPlanForAdjustment(context))
            {
                // 只预置“可调整”能力，不强制 Ask 移交；最终由 Ask 根据用户输入自行判断。
                context.IsPlanAdjustment = true;
                Logger.Info($"[PlanContext] 已为 Ask 装载待执行计划输出与原计划（{planOutput.Length} 字符）");
            }
            else
            {
                Logger.Warn("[PlanContext] 已找到 Plan 最终输出，但未装载到结构化计划或 plan.md");
            }
        }

        /// <summary>
        /// 查找尚未执行计划对应的 Plan Agent 最终 assistant 输出。
        /// </summary>
        /// <returns>Plan 最终输出；不存在待执行计划输出时返回 null。</returns>
        private string? TryGetPendingPlanOutput()
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            };

            lock (_lock)
            {
                for (int i = _messages.Count - 1; i >= 0; i--)
                {
                    var msg = _messages[i];
                    if (msg.Role != "assistant"
                        || string.IsNullOrWhiteSpace(msg.Content)
                        || string.IsNullOrWhiteSpace(msg.HandoffJson))
                    {
                        continue;
                    }

                    try
                    {
                        var handoff = JsonSerializer.Deserialize<AgentHandoff>(msg.HandoffJson, options);
                        if (handoff?.ShowContinueOn == true
                            && handoff.TargetAgent == AgentType.Edit)
                        {
                            return msg.Content;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"[PlanContext] 查找待执行计划输出时解析 HandoffJson 失败: {ex.Message}");
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// 放弃待执行计划：清除 PlanJson / HandoffJson、活动计划与后续判断上下文。
        /// 面板关闭按钮和 Ask 的 abandon_plan 工具共用此清理入口。
        /// </summary>
        /// <param name="planId">要放弃的计划 ID；null 表示放弃当前待执行计划。</param>
        /// <param name="context">触发放弃的当前上下文；面板关闭时可传 null。</param>
        /// <param name="stopGeneration">是否同时停止正在执行的 Agent。</param>
        /// <returns>受影响的消息数量。</returns>
        internal async Task<int> AbandonPendingPlanAsync(
            string? planId,
            AgentContext? context,
            bool stopGeneration)
        {
            var abandonedPlanIds = new HashSet<string>(StringComparer.Ordinal);
            int affectedMessages = 0;
            bool shouldStop = false;
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            };

            lock (_lock)
            {
                for (int i = 0; i < _messages.Count; i++)
                {
                    var msg = _messages[i];
                    bool planMatches = false;
                    string? parsedPlanId = null;

                    if (!string.IsNullOrWhiteSpace(msg.PlanJson))
                    {
                        try
                        {
                            var plan = JsonSerializer.Deserialize<AgentTaskPlan>(msg.PlanJson, options);
                            if (plan != null)
                            {
                                parsedPlanId = plan.PlanId;
                                planMatches = !string.IsNullOrWhiteSpace(planId)
                                    && string.Equals(plan.PlanId, planId, StringComparison.Ordinal);
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"[PlanContext] 放弃计划时解析 PlanJson 失败: {ex.Message}");
                        }
                    }

                    bool pendingHandoff = false;
                    if (!string.IsNullOrWhiteSpace(msg.HandoffJson))
                    {
                        try
                        {
                            var handoff = JsonSerializer.Deserialize<AgentHandoff>(msg.HandoffJson, options);
                            pendingHandoff = handoff?.ShowContinueOn == true;
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"[PlanContext] 放弃计划时解析 HandoffJson 失败: {ex.Message}");
                        }
                    }

                    // 用户文本触发放弃时没有 PlanId，只处理仍带待执行 Handoff 的那份计划；
                    // 不能把历史里已完成/已关闭的计划面板一起清掉。
                    if (string.IsNullOrWhiteSpace(planId))
                        planMatches = pendingHandoff;

                    bool matchesRequest = planMatches
                        || (string.IsNullOrWhiteSpace(planId) && pendingHandoff);
                    if (!matchesRequest)
                        continue;

                    if (!string.IsNullOrWhiteSpace(parsedPlanId))
                        abandonedPlanIds.Add(parsedPlanId!);
                    msg.PlanJson = null;
                    if (pendingHandoff || planMatches)
                        msg.HandoffJson = null;
                    affectedMessages++;
                }

                foreach (string abandonedId in abandonedPlanIds)
                {
                    _createdPlanIds.Remove(abandonedId);
                    _renderedPlanRevisions.Remove(abandonedId);
                }

                shouldStop = stopGeneration && _isGenerating;
                _pendingHandoff = null;
                _activePlan = null;
            }

            if (context != null)
            {
                context.PendingPlanOutput = null;
                context.ExistingPlan = null;
                context.ExistingPlanMarkdown = null;
                context.ActivePlan = null;
                context.IsPlanAdjustment = false;
                context.PlanAbandoned = false;
            }

            if (affectedMessages > 0)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (shouldStop)
                    StopGeneration();

                SaveCurrentSession();
                Logger.Info(
                    $"[PlanContext] 已放弃待执行计划: planId={planId ?? "<current>"}, messages={affectedMessages}");

                if (ChatWebView?.CoreWebView2 != null)
                {
                    try
                    {
                        await ChatWebView.CoreWebView2.ExecuteScriptAsync(
                            ChatHtmlService.BuildRemoveHandoffButtonsJs());
                    }
                    catch { }

                    foreach (string abandonedId in abandonedPlanIds)
                    {
                        try
                        {
                            await ChatWebView.CoreWebView2.ExecuteScriptAsync(
                                ChatHtmlService.BuildRemoveElementJs("agent-task-panel-" + abandonedId));
                        }
                        catch { }
                    }
                }
            }

            return affectedMessages;
        }

        /// <summary>
        /// 从消息列表的 PlanJson 中恢复 ActivePlan 到当前 AgentContext。
        /// 用于"开始执行"文本输入直接路由到 Edit 时，确保 EditAgent 按步骤执行而非单步回退。
        /// </summary>
        private void RestoreActivePlanIfNeeded(AgentContext context)
        {
            if (_agentFactory == null) return;

            // 已有 ActivePlan，无需恢复
            if (_activePlan != null && _activePlan.Steps.Count > 0)
                return;

            lock (_lock)
            {
                for (int i = _messages.Count - 1; i >= 0; i--)
                {
                    var msg = _messages[i];
                    if (!string.IsNullOrEmpty(msg.PlanJson))
                    {
                        try
                        {
                            var plan = JsonSerializer.Deserialize<AgentTaskPlan>(
                                msg.PlanJson,
                                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                            if (plan != null && plan.Steps.Count > 0 && !plan.IsCompleted && !plan.IsCancelled)
                            {
                                _activePlan = plan;
                                context.ActivePlan = plan;
                                context.IsPlanningMode = true;

                                // 重建 PlanFilePath（路径规则统一由 StoragePaths 提供）
                                context.PlanFilePath = StoragePaths.PlanFilePath(_solutionPath);

                                Logger.Info($"[PlanContext] 从 PlanJson 恢复 ActivePlan: {plan.Steps.Count} 个步骤 (PlanId={plan.PlanId})");
                                return;
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"[PlanContext] 反序列化 PlanJson 失败: {ex.Message}");
                        }
                    }
                }
            }
        }

        /// <summary>
        /// 为「调整已有计划」场景装载原计划上下文。
        /// <para>
        /// 优先从会话历史中反序列化最近一条 PlanJson（可保留 StepId 与执行状态）；
        /// 历史缺失（如重启后消息被裁剪）时回退读取磁盘上的 plan.md，
        /// 并在能解析出步骤标题时重建最小 <see cref="AgentTaskPlan"/>。
        /// </para>
        /// 与 <see cref="RestoreActivePlanIfNeeded"/> 的区别：本方法面向 Plan 路由，
        /// 只填上下文、不做 Edit 路径的 ActivePlan 恢复，也不修改 IsPlanningMode。
        /// </summary>
        /// <param name="context">当前轮次 Agent 上下文；成功时写入 ExistingPlan / ExistingPlanMarkdown / PlanFilePath。</param>
        /// <returns>只要拿到 PlanJson 或 plan.md 任一来源即返回 true；两者皆无返回 false，调用方应回退到全量重跑。</returns>
        internal bool TryLoadExistingPlanForAdjustment(AgentContext context)
        {
            if (context == null) return false;

            bool loaded = false;

            // ① 结构化来源：会话历史中最近一条 PlanJson，保留步骤身份与执行状态
            lock (_lock)
            {
                for (int i = _messages.Count - 1; i >= 0; i--)
                {
                    var msg = _messages[i];
                    if (string.IsNullOrEmpty(msg.PlanJson)) continue;

                    try
                    {
                        var plan = JsonSerializer.Deserialize<AgentTaskPlan>(
                            msg.PlanJson,
                            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                        if (plan != null && plan.Steps.Count > 0)
                        {
                            context.ExistingPlan = plan;
                            _activePlan = plan;
                            loaded = true;
                            Logger.Info($"[PlanContext] 调整模式：从 PlanJson 装载原计划 {plan.Steps.Count} 个步骤 (PlanId={plan.PlanId})");
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        // 旧版本序列化格式可能反序列化失败：视同没有 JSON，继续向下找更早的消息
                        Logger.Warn($"[PlanContext] 调整模式反序列化 PlanJson 失败: {ex.Message}");
                    }
                }
            }

            // ② 文档来源：无论 JSON 是否命中都读取 plan.md，作为章节级替换的基线
            try
            {
                string planFilePath = StoragePaths.PlanFilePath(_solutionPath);
                if (File.Exists(planFilePath))
                {
                    context.ExistingPlanMarkdown = FileEncodingHelper.ReadAllText(planFilePath);
                    loaded = true;
                    Logger.Info($"[PlanContext] 调整模式：已读取原 plan.md（{context.ExistingPlanMarkdown?.Length ?? 0} 字符）");

                    // 仅在缺少结构化计划时才尝试从文档重建；解析不出步骤就只保留 Markdown
                    if (context.ExistingPlan == null)
                        context.ExistingPlan = TryRebuildPlanFromMarkdown(context.ExistingPlanMarkdown);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[PlanContext] 调整模式读取 plan.md 失败: {ex.Message}");
            }

            if (!loaded)
                return false;

            context.PlanFilePath = StoragePaths.PlanFilePath(_solutionPath);
            return true;
        }

        /// <summary>
        /// 从 plan.md 正文尽力重建最小计划：只提取形如「1. 标题」「## 1 标题」「第一列步骤行」的步骤标题。
        /// 用于历史已被裁剪、只剩文档的降级场景；解析不出任何步骤时返回 null。
        /// </summary>
        /// <param name="markdown">plan.md 正文，可为空。</param>
        /// <returns>解析出至少一个步骤时返回计划对象；否则返回 null（调用方只保留文档文本）。</returns>
        private static AgentTaskPlan? TryRebuildPlanFromMarkdown(string? markdown)
        {
            if (string.IsNullOrWhiteSpace(markdown)) return null;

            var steps = new List<AgentStep>();
            var regex = new System.Text.RegularExpressions.Regex(
                @"^\s*(?:#{1,6}\s*)?(?:第\s*)?(\d+)\s*[\.、\):：]\s*(.+)$",
                System.Text.RegularExpressions.RegexOptions.Multiline);

            foreach (System.Text.RegularExpressions.Match match in regex.Matches(markdown))
            {
                string title = match.Groups[2].Value.Trim();
                if (title.Length == 0) continue;

                steps.Add(new AgentStep
                {
                    Index = steps.Count + 1,
                    Title = title,
                    Description = title,
                });
            }

            if (steps.Count == 0) return null;

            Logger.Info($"[PlanContext] 调整模式：从 plan.md 重建 {steps.Count} 个步骤（无 StepId，按新增步骤处理）");
            return new AgentTaskPlan { Steps = steps };
        }

        #endregion
    }
}
