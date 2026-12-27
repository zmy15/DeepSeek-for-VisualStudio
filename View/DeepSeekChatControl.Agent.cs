using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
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
using System.Net.Http;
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
    /// Agent 工作流 + 重试/编辑/版本导航。
    /// </summary>
    public partial class DeepSeekChatControl
    {
        #region Coding Agent Workflow

        /// <summary>
        /// 为新一轮 Agent 任务分配唯一的轮次标识。任务开始时调用一次，
        /// 该轮内的过程消息与最终总结共享同一 TurnId，供前端聚合为同一折叠分组。
        /// </summary>
        /// <returns>新生成的轮次标识（8 位十六进制串）。</returns>
        private string BeginAgentTurn()
        {
            _currentAgentTurnId = Guid.NewGuid().ToString("N").Substring(0, 8);
            // 新轮次默认尚未产生过程；待本轮真正跑了工具/步骤后再置位。
            // 该标记跟随轮次而非消息，因此 Handoff 链上任意一棒（含末尾的 Ask 总结）
            // 都能正确判断「这一轮到底有没有过程可折叠」。
            _currentAgentTurnProducedProcess = false;
            // 工具调用计数与轮次同生命周期，避免 Handoff 链上把上一棒的调用数带进新一轮
            _agentTurnToolCallCount = 0;
            return _currentAgentTurnId;
        }

        /// <summary>
        /// 将当前轮次标识与「过程消息」标记写入助理消息，
        /// 作为前端识别「哪些内容属于可折叠中间过程」的唯一判定依据。
        /// 仅 Agent 协作模式调用；Ask 模式不调用，字段保持 null / false。
        /// </summary>
        /// <param name="message">待打标的助理消息。</param>
        /// <param name="isProcess">
        /// 是否为过程消息（工具调用行、每步预告文本、工具返回结果），
        /// 由调用方依据本轮是否产生了时间线内容判定。
        /// </param>
        private void TagMessageForWebView(ChatMessage message, bool isProcess)
        {
            // 仅标记属于当前轮次的过程消息；Ask 模式不会调用此处，字段保持默认值
            message.TurnId = _currentAgentTurnId;
            message.IsProcessMessage = isProcess;

            // 流式锚点跟着消息一起补上轮次标识，便于诊断与兜底定位
            if (ReferenceEquals(message, _agentStreamingMessage))
                _agentStreamingTurnId = message.TurnId;
        }

        /// <summary>
        /// 获取最近几轮对话文本作为 Discover 的附加上下文，帮助 ExploreAgent 生成更精准的关键词。
        /// </summary>
        private string GetConversationContextForDiscovery()
        {
            try
            {
                var history = _contextManager?.GetConversationHistory();
                if (history == null || history.Count == 0)
                    return string.Empty;

                var recentTurns = new List<string>();
                int turnCount = 0;
                for (int i = history.Count - 1; i >= 0 && turnCount < 3; i--)
                {
                    var entry = history[i];
                    if (entry.Role == "user" || entry.Role == "assistant")
                    {
                        string text = entry.Content ?? string.Empty;
                        recentTurns.Insert(0, $"[{entry.Role}]: {text}");
                        turnCount++;
                    }
                }
                return recentTurns.Count > 0
                    ? "近期对话:\n" + string.Join("\n", recentTurns)
                    : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// 构建重试/编辑重发时实际发送的 user 内容。
        /// 编辑重发必须保持纯文本，不得再拼接任何历史摘要。
        /// </summary>
        /// <param name="currentContent">用户当前修改后的问题。</param>
        /// <param name="isEditResend">是否为编辑后重发。</param>
        /// <param name="conversationContextProvider">仅在普通重试时读取历史摘要。</param>
        /// <returns>最终发送的 user 文本。</returns>
        internal static string BuildResendPromptContent(
            string currentContent,
            bool isEditResend,
            Func<string> conversationContextProvider)
        {
            if (isEditResend)
                return currentContent;

            var sb = new StringBuilder();

            string conversationCtx = conversationContextProvider();
            if (!string.IsNullOrEmpty(conversationCtx))
            {
                sb.AppendLine("【对话历史】");
                sb.AppendLine(conversationCtx);
                sb.AppendLine();
            }

            sb.AppendLine("【当前修改后的问题】");
            sb.AppendLine(currentContent);

            return sb.ToString();
        }

        /// <summary>
        /// 获取用于重试/编辑的对话历史上下文摘要（比 Discovery 版本更详细）。
        /// </summary>
        private string GetConversationContextForRetry()
        {
            try
            {
                var history = _contextManager?.GetConversationHistory();
                if (history == null || history.Count == 0)
                    return string.Empty;

                var recentTurns = new List<string>();
                int turnCount = 0;
                for (int i = history.Count - 1; i >= 0 && turnCount < 5; i--)
                {
                    var entry = history[i];
                    if (entry.Role == "user" || entry.Role == "assistant")
                    {
                        string text = entry.Content ?? string.Empty;
                        string prefix = entry.Role == "user" ? LocalizationService.Instance["chat.role.user"] : LocalizationService.Instance["chat.role.ai"];
                        recentTurns.Insert(0, $"[{prefix}]: {text}");
                        turnCount++;
                    }
                }
                return recentTurns.Count > 0
                    ? string.Join("\n\n", recentTurns)
                    : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// 确保系统提示词已初始化（幂等）。
        /// 新会话首次 Agent 调用时 _fixedSystemPrompt 尚未冻结，此处补做初始化。
        /// Session 恢复和 Retry 流程中 RestoreSystemContextAsync 已处理，此方法直接返回。
        /// </summary>
        private async Task EnsureSystemPromptInitializedAsync()
        {
            if (!string.IsNullOrEmpty(_contextManager?.GetFixedSystemPrompt()))
                return;

            await RestoreSystemContextAsync();
        }

        /// <summary>
        /// 共享系统上下文初始化：组装 system prompt、发现 skill、冻结前缀、注入记忆。
        /// 新会话首次进入 Agent 工作流和会话恢复/重试共用此逻辑。
        /// 搜索上下文属于易变上下文，需要在具体发送路径中单独更新。
        /// </summary>
        private async Task InitializeSystemContextAsync()
        {
            if (_solutionPath == null)
                await ResolveSolutionPathAsync();

            string systemPrompt = _options?.GetEffectiveSystemPrompt() ?? string.Empty;
            if (_agentFactory != null)
                systemPrompt += "\n\n" + AiPrompts.MultiAgentSystemPromptFragment;
            systemPrompt += "\n\n" + AiPrompts.MemoryInstructionsFragment;

            string workspaceRoot = _solutionPath ?? string.Empty;
            if (!string.IsNullOrEmpty(workspaceRoot))
            {
                try
                {
                    if (File.Exists(workspaceRoot) && Path.GetExtension(workspaceRoot).StartsWith(".sln", StringComparison.OrdinalIgnoreCase))
                        workspaceRoot = Path.GetDirectoryName(workspaceRoot) ?? workspaceRoot;
                }
                catch { }
                systemPrompt += string.Format(LocalizationService.Instance["system.workspaceInfo"], workspaceRoot);
            }

            // ── 会话恢复场景：Restore 会带回旧的 _fixedSystemPrompt，但快照不存 system prompt 原文，
            //    _systemPrompt 仍是 null。若不解冻，下面的 SetSystemPrompt 会被冻结守卫忽略，
            //    随后的 FreezeSystemPrompt 就会用空的 _systemPrompt 重建出残缺前缀
            //    （丢失角色提示词 / 多 Agent / 持久化记忆 / 工作区信息段）。
            _contextManager.ResetFrozenSystemPrompt();

            _contextManager.SetSystemPrompt(string.IsNullOrWhiteSpace(systemPrompt) ? null : systemPrompt);

            try
            {
                await DiscoverSkillsForCurrentSolutionAsync();
                ApplySkillContextFromDiscovery();
            }
            catch (Exception ex) { Logger.Warn($"[Skill] 上下文初始化失败: {ex.Message}"); }

            _contextManager.FreezeSystemPrompt();

            try
            {
                if (_memoryService != null)
                {
                    string userMemory = _memoryService.GetMemoryContext(MemoryScope.User);
                    string combined = userMemory?.Trim() ?? string.Empty;
                    _contextManager.SetMemoryContext(string.IsNullOrWhiteSpace(combined) ? null : combined);
                }
            }
            catch (Exception ex) { Logger.Warn($"[Memory] 上下文初始化失败: {ex.Message}"); }
        }

        /// <summary>应用当前 Skill 发现结果到主 Agent 的固定系统上下文。</summary>
        private void ApplySkillContextFromDiscovery()
        {
            if (_contextManager == null || _skillDiscoveryResult == null) return;

            string discoveryContext = SkillService.Instance.GenerateSkillsDiscoveryContext(_skillDiscoveryResult);
            string? skillContext = null;
            if (!string.IsNullOrWhiteSpace(discoveryContext))
            {
                skillContext = AiPrompts.BuildSkillSystemPromptFragment(discoveryContext);
                string toolInstructions = LocalizationService.Instance["system.skillToolInstructions"];
                if (!string.IsNullOrWhiteSpace(toolInstructions))
                    skillContext += "\n\n" + toolInstructions;
            }

            _contextManager.SetSkillContext(skillContext);

            string alwaysInjectContext = SkillService.Instance.GenerateAlwaysInjectSkillsContext(_skillDiscoveryResult);
            _contextManager.SetAlwaysInjectSkillsContext(
                string.IsNullOrWhiteSpace(alwaysInjectContext) ? null : alwaysInjectContext);

            if (skillContext == null)
            {
                Logger.Info($"[Skill] 无可按需加载技能；始终注入技能: {_skillDiscoveryResult.AlwaysInjectSkills.Count} 个");
            }
            else
            {
                var skillNames = string.Join(", ", _skillDiscoveryResult.AutoLoadableSkills.ConvertAll(s => s.Name));
                Logger.Info($"[Skill] 上下文已刷新: {_skillDiscoveryResult.AutoLoadableSkills.Count} 个可选 + " +
                    $"{_skillDiscoveryResult.AlwaysInjectSkills.Count} 个始终激活 → 可选: {skillNames}");
            }
        }

        /// <summary>技能刷新后，若系统提示已经冻结，则同步重建固定前缀。</summary>
        private void RefreshSkillContextIfInitialized()
        {
            if (_contextManager == null ||
                string.IsNullOrEmpty(_contextManager.GetFixedSystemPrompt()))
                return;

            ApplySkillContextFromDiscovery();
            _contextManager.FreezeSystemPrompt();
            Logger.Info("[Skill] 当前会话的 Skill 系统上下文已热刷新");
        }

        /// <summary>
        /// 恢复系统级上下文（system prompt / memory / skill）。
        /// 在 RebuildContextFromTree() 后调用，因为 Clear() 会清空这些字段。
        /// </summary>
        private async Task RestoreSystemContextAsync()
        {
            try
            {
                await InitializeSystemContextAsync();
                Logger.Info("[SystemContext] 系统级上下文已恢复 (systemPrompt + skill + memory)");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[SystemContext] RestoreSystemContextAsync 异常: {ex.Message}");
            }
        }

        /// <summary>
        /// Reset the active agent back to Ask for a new conversation.
        /// </summary>
        private void ResetActiveAgentToAsk()
        {
            if (_agentFactory == null) return;

            if (_activeAgent != null && _activeAgent.Definition.Type == AgentType.Ask)
            {
                UpdateAgentModeBadge();
                return;
            }

            if (_activeAgent != null)
                UnbindAgentEvents(_activeAgent);

            _activeAgent = _agentFactory.AskAgent;
            _activeAgent.PermissionRequested -= OnAgentPermissionRequested;
            _activeAgent.PermissionRequested += OnAgentPermissionRequested;
            _activeAgent.QuestionsRequested -= OnAgentQuestionsRequested;
            _activeAgent.QuestionsRequested += OnAgentQuestionsRequested;
            UpdateAgentModeBadge();
            Logger.Info("[Session] active agent reset to AskAgent");
        }

        /// <summary>
        /// Bind the active agent's events to the UI handlers.
        /// </summary>
        private void BindAgentEvents(BaseAgent agent)
        {
            if (agent == null) return;
            agent.LogEntryAdded -= OnAgentLogEntryAdded;
            agent.LogEntryAdded += OnAgentLogEntryAdded;
            agent.FileChangeNotified -= OnAgentFileChangeNotified;
            agent.FileChangeNotified += OnAgentFileChangeNotified;
            agent.PermissionRequested -= OnAgentPermissionRequested;
            agent.PermissionRequested += OnAgentPermissionRequested;
            agent.QuestionsRequested -= OnAgentQuestionsRequested;
            agent.QuestionsRequested += OnAgentQuestionsRequested;
            Logger.Info($"[Agent] 事件已绑定 → {agent.Definition.Type} (QuestionsRequested 订阅数: {agent.QuestionsRequestedHandlerCount})");
        }

        /// <summary>
        /// 解绑活跃 Agent 的事件。
        /// </summary>
        private void UnbindAgentEvents(BaseAgent agent)
        {
            if (agent == null) return;
            agent.LogEntryAdded -= OnAgentLogEntryAdded;
            agent.FileChangeNotified -= OnAgentFileChangeNotified;
            agent.PermissionRequested -= OnAgentPermissionRequested;
            agent.QuestionsRequested -= OnAgentQuestionsRequested;
        }

        /// <summary>
        /// 异步更新「已切换到 X Agent」状态栏。
        /// 交接关键路径上不再 await UI 线程：源 Agent 刚结束时 UI 线程通常正忙（终态渲染、
        /// WebView 合成），同步切过去会白等几十毫秒（实测一次 Ask→Edit 为 80ms）。
        /// </summary>
        private void SetAgentSwitchedStatus(AgentType targetAgent)
        {
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    StatusLabel.Text = string.Format(
                        LocalizationService.Instance["status.agentSwitched"], targetAgent);
                }
                catch (Exception ex)
                {
                    Logger.Debug($"[Agent] 更新切换状态失败: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// 切换到新的活跃 Agent：解绑旧 Agent 事件，绑定新 Agent 事件，更新上下文。
        /// </summary>
        private void SwitchActiveAgent(BaseAgent newAgent, AgentContext context)
        {
            var oldType = _activeAgent?.Definition.Type.ToString() ?? "null";
            if (_activeAgent != null)
                UnbindAgentEvents(_activeAgent);

            _activeAgent = newAgent;
            _activeAgent.Context = context;

            BindAgentEvents(_activeAgent);
            Logger.Info($"[Agent] 切换活跃 Agent: {oldType} → {_activeAgent.Definition.Type} (QuestionsRequested 订阅数: {_activeAgent.QuestionsRequestedHandlerCount})");
        }

        /// <summary>
        /// Agent 工作流主入口：分解任务 → 显示步骤计划 → 逐步执行 → 显示变更摘要。
        /// 注意：此方法在后台线程中调用，访问 UI 前必须切换到主线程。
        /// </summary>
        /// <summary>IDE 实时态追踪器（P1-A，惰性创建；仅 UI 线程使用）</summary>
        private Services.IdeContext.IdeContextTracker? _ideContextTracker;
        private readonly Services.IdeContext.GitContextProvider _gitContextProvider = new();
        private Models.AgentTurnMetrics? _latestTurnMetrics;
        private string? _latestCompletedTelemetryJson;

        /// <summary>
        /// 构建会话开始时的上下文构成快照（P2 Context Debugger 数据面）。
        /// 随遥测 JSON 导出，用于失败复盘时回答"模型当时看到了什么、为什么"。
        /// </summary>
        private string? BuildContextDebugJson()
        {
            try
            {
                var stats = _contextManager.GetStats();
                var ide = _ideContextTracker?.Current;
                var agentContext = _activeAgent?.Context;
                var forwardedMessages = agentContext?.ForwardedMessages
                    ?? agentContext?.ConsumedForwardedMessages;
                var forwardedTokens = ConversationContextManager.EstimateMessageTokens(forwardedMessages);

                var payload = new
                {
                    tokens = new
                    {
                        estimated = stats.EstimatedTokens,
                        budget = stats.TokenBudget,
                        percent = Math.Round(stats.UsagePercent, 1),
                    },
                    turns = stats.TurnCount,
                    messages = stats.MessageCount,
                    toolCalls = stats.ToolCallCount,
                    compressedTurns = stats.CompressedTurns,
                    forwarded = forwardedMessages == null ? null : new
                    {
                        messages = forwardedMessages.Count,
                        toolCalls = forwardedMessages.Sum(m => m.ToolCalls?.Count ?? 0),
                        estimatedTokens = forwardedTokens,
                    },
                    injected = new
                    {
                        ide = ide != null,
                        ideChars = _contextManager.IdeContextChars,
                    },
                    tokensPerSecond = _latestTurnMetrics == null ? null : new
                    {
                        turn = _latestTurnMetrics.Turn,
                        outputTokens = _latestTurnMetrics.OutputTokens,
                        decodeDurationMs = _latestTurnMetrics.DecodeDurationMs,
                        decode = _latestTurnMetrics.DecodeTokensPerSecond,
                        endToEnd = _latestTurnMetrics.EndToEndTokensPerSecond,
                    },
                    workingSet = _contextManager.GetWorkingSetTopPaths(6),
                    ideSnapshot = ide == null ? null : new
                    {
                        file = ide.FilePath,
                        hasSelection = ide.HasSelection,
                        selectionStartLine = ide.SelectionStartLine,
                        selectionEndLine = ide.SelectionEndLine,
                        cursorLine = ide.CursorLine,
                        symbol = ide.SymbolAtCursor,
                        errors = ide.ErrorCount,
                        warnings = ide.WarningCount,
                    },
                    capturedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                };
                return JsonSerializer.Serialize(payload,
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            }
            catch (Exception ex)
            {
                Logger.Warn($"[ContextDebug] 构建快照失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 捕获 IDE 上下文并发布当前上下文统计，供普通 Agent 与冷启动 Handoff 共用。
        /// 必须在 UI 线程调用。
        /// </summary>
        private void CaptureAndPublishAgentExecutionContext()
        {
            // ── P1-A IDE Context：捕获编辑器实时态并注入 volatile 块（设置开关控制）──
            try
            {
                _contextManager.SetSolutionPath(_solutionPath);
                if (_options?.EnableIdeContextInjection == true)
                {
                    _ideContextTracker ??= new Services.IdeContext.IdeContextTracker();
                    _ideContextTracker.CaptureFromActiveView();
                    string? ideBlock = _ideContextTracker.Current?.ToPromptBlock(_solutionPath);
                    _contextManager.SetIdeContext(MergeGitContext(ideBlock, _solutionPath));
                    if (_ideContextTracker.Current != null)
                        Logger.Info($"[IdeContext] 已注入: {_ideContextTracker.Current.FilePath} " +
                                    $"(选区={_ideContextTracker.Current.HasSelection}, " +
                                    $"诊断={_ideContextTracker.Current.Diagnostics.Count})");
                }
                else
                {
                    _contextManager.SetIdeContext(null);
                }
            }
            catch (Exception ideEx)
            {
                Logger.Warn($"[IdeContext] 注入失败: {ideEx.Message}");
            }

            // ── P2 Context Debugger：一行日志 + 聊天面板推送（设置开关复用 ShowContextStats）──
            if (_options?.ShowContextStats == true)
            {
                try
                {
                    var dbgStats = _contextManager.GetStats();
                    var ideCur = _ideContextTracker?.Current;
                    Logger.Info($"[ContextDebug] IDE={(ideCur != null ? ideCur.FilePath : "off")}" +
                        $"(sel={ideCur?.HasSelection == true}, diag={ideCur?.ErrorCount ?? 0}e/{ideCur?.WarningCount ?? 0}w) " +
                        $"WS={_contextManager.GetWorkingSetTopPaths(6).Count} " +
                        $"Tokens={dbgStats.EstimatedTokens:N0}/{dbgStats.TokenBudget:N0}");

                    PublishContextDebugSnapshot();
                }
                catch { }
            }
        }

        private void PublishContextDebugSnapshot()
        {
            if (_options?.ShowContextStats != true)
                return;

            string? ctxJson = BuildContextDebugJson();
            if (!string.IsNullOrEmpty(ctxJson))
                ChatWebView.CoreWebView2?.PostWebMessageAsString(
                    "{\"type\":\"contextDebug\",\"d\":" + ctxJson + "}");
        }

        private void OnTelemetryTurnMetricsUpdated(Models.AgentTurnMetrics turn)
        {
            _latestTurnMetrics = turn;
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    PublishContextDebugSnapshot();
                }
                catch { }
            });
        }

        /// <summary>
        /// 将当前 Git 状态（分支 / 最新提交 / 仓库不存在）合并进 IDE 活动文本注入块。
        /// Git 采集失败时静默降级，只注入 IDE 文本；两者都无内容时返回 null。
        /// </summary>
        /// <remarks>
        /// 调用方位于 UI 线程，因此这里只读 <c>GitContextProvider</c> 的缓存，不触发同步 git 子进程；
        /// 首次调用或工作区刚切换时可能暂时没有 Git 块，下一轮问答会自动补上。
        /// </remarks>
        private string? MergeGitContext(string? ideBlock, string? solutionPath)
        {
            try
            {
                // 非阻塞获取：命中缓存立即返回，过期时由 GitContextProvider 在后台刷新，
                // 避免每轮提问在 UI 线程等待 git 子进程（issue #139 同类问题）。
                string? gitBlock = _gitContextProvider.GetGitContextBlock(solutionPath);

                if (string.IsNullOrWhiteSpace(ideBlock)) return gitBlock;
                if (string.IsNullOrWhiteSpace(gitBlock)) return ideBlock;
                return ideBlock + Environment.NewLine + Environment.NewLine + gitBlock;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[IdeContext] Git 上下文注入失败: {ex.Message}");
                return ideBlock;
            }
        }

        /// <summary>
        /// 构造 chainBack 续接 Handoff：把目标 Agent 的执行结果和原始用户请求交还源 Agent，
        /// 让源 Agent 继续回答同一条消息中尚未处理的问题。
        /// </summary>
        private static AgentHandoff BuildChainBackHandoff(
            AgentHandoff completedHandoff,
            AgentResult targetResult,
            string originalUserRequest)
        {
            AgentType source = completedHandoff.SourceAgent ?? AgentType.Ask;
            string outcome = targetResult.Content?.Trim() ?? string.Empty;
            if (outcome.Length > 12000)
                outcome = outcome.Substring(0, 12000) + "\n\n...(目标 Agent 输出已截断)";

            var L = LocalizationService.Instance;
            return new AgentHandoff
            {
                Label = L.Format("agent.chainback.label", source),
                TargetAgent = source,
                SourceAgent = completedHandoff.TargetAgent,
                Prompt = L.Format(
                    "agent.chainback.prompt",
                    completedHandoff.TargetAgent,
                    string.IsNullOrWhiteSpace(outcome) ? "(目标 Agent 未返回正文)" : outcome,
                    originalUserRequest ?? string.Empty),
                AutoSend = true,
                ShowContinueOn = false,
                ChainBack = false,
                IsChainBackContinuation = true,
            };
        }

        /// <summary>
        /// 在切换 Agent 前捕获源 Agent 最近一次实际发送的消息前缀。
        /// 所有 Handoff 路径（自动链、按钮触发、链回）必须共用同一入口，否则目标 Agent
        /// 会改从 ContextManager 重建历史，导致当前请求的 tool_calls/tool 结果与缓存前缀脱节。
        /// </summary>
        private void CaptureHandoffForwardedMessages(
            AgentHandoff handoff,
            AgentResult? completedSourceResult = null)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            if (handoff.ForwardedMessages == null)
            {
                handoff.ForwardedMessages = completedSourceResult == null
                    ? _activeAgent?.SnapshotHandoffCacheMessages()
                    : _activeAgent?.SnapshotHandoffCacheMessages(completedSourceResult);
            }
            else
            {
                // 已有快照也必须补入源 Agent 最终回答；例如 build_solution 成功时
                // Context.ForwardedMessages 会先被保存，此时 Handoff 不是 null 但还缺最终 assistant。
                BaseAgent.EnsureCompletedAssistantInHandoffPrefix(
                    handoff.ForwardedMessages,
                    completedSourceResult);
            }

            // 只在明显偏慢时记录，避免每次 Handoff 都刷一行日志。
            if (stopwatch.ElapsedMilliseconds >= 5)
            {
                Logger.Info($"[HandoffTiming] capture={stopwatch.ElapsedMilliseconds}ms " +
                    $"(prefix={handoff.ForwardedMessages?.Count ?? 0} msgs)");
            }
        }

        /// <summary>
        /// 将链回要求合并到现有 Handoff。
        /// Ask 链回不再把源 Agent 执行结果和原始请求重新拼进 user 消息：
        /// 执行结果已作为 assistant 前缀存在，原始请求也在历史中；这里只追加纯续接指令。
        /// </summary>
        private static void MergeChainBackIntoHandoff(AgentHandoff handoff, AgentHandoff chainBack)
        {
            if (handoff.TargetAgent == AgentType.Ask)
            {
                handoff.Prompt = (handoff.Prompt ?? string.Empty).TrimEnd()
                    + "\n\n"
                    + LocalizationService.Instance["agent.chainback.summaryContinuationPrompt"];
            }
            else
            {
                handoff.Prompt = (handoff.Prompt ?? string.Empty)
                    + "\n\n" + chainBack.Prompt;
            }

            handoff.IsChainBackContinuation = true;
        }

        private async Task<AgentRun?> RunAgentWorkflowAsync(
            string userText,
            string fileContext = "",
            AgentRoutingResult? routing = null,
            List<ChatContentPart>? visionContent = null,
            string? currentUserContent = null)
        {
            if (_activeAgent == null || _agentFactory == null) return null;
            string? workflowSessionId = _activeSession?.Id;
            ChatSession? workflowSession = _activeSession;
            string? titleFirstUserMessage = _pendingAiTitle ? _firstUserMessageForTitle : null;
            bool requestOfficialConversationTitle =
                workflowSession != null &&
                !string.IsNullOrWhiteSpace(titleFirstUserMessage) &&
                workflowSession.HasEmptyTitle &&
                _apiService?.IsDeepSeekEndpoint == true &&
                !_apiService.CurrentIsCustom;
            bool parallelMemoryExtractionStarted = false;
            bool executingPlanFromText = routing?.TargetAgent == AgentType.Edit
                && _pendingHandoff?.TargetAgent == AgentType.Edit;
            AgentRun? registeredRun = null;

            // ── 单轮 Cache 统计快照：本次问答开始时的累计值 ──
            _apiService?.TakeCacheSnapshot();

            // ── P0 Telemetry：会话指标采集器（设置开关控制，创建失败静默降级）──
            Services.Telemetry.AgentMetricsCollector? telemetry = null;
            _latestTurnMetrics = null;
            _latestCompletedTelemetryJson = null;
            bool collectMetrics = _options?.EnableTelemetryExport != false
                || _options?.ShowContextStats == true;
            if (collectMetrics)
            {
                try
                {
                    telemetry = new Services.Telemetry.AgentMetricsCollector();
                    telemetry.ExportEnabled = _options?.EnableTelemetryExport != false;
                    telemetry.TurnMetricsUpdated += OnTelemetryTurnMetricsUpdated;
                }
                catch (Exception tex) { Logger.Warn($"[Telemetry] 采集器创建失败: {tex.Message}"); }
            }

            try
            {
                StartConversationElapsedTimer();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                // Start each ordinary user turn back at Ask instead of keeping the
                // Plan/Edit agent left over from the previous turn's workflow.
                if (routing == null || (!routing.IsExplicit && routing.TargetAgent == AgentType.Ask))
                {
                    ResetActiveAgentToAsk();
                }

                if (executingPlanFromText && ChatWebView.CoreWebView2 != null)
                {
                    // 输入“开始”不走按钮点击路径，这里主动同步按钮视觉状态并防止重复触发。
                    string executingJs = ChatHtmlService.BuildSetHandoffButtonsExecutingJs(
                        LocalizationService.Instance["chat.html.executing"]);
                    await ChatWebView.CoreWebView2.ExecuteScriptAsync(executingJs);
                }

                StatusLabel.Text = LocalizationService.Instance["agent.status.analyzing"];

                CaptureAndPublishAgentExecutionContext();

                // ── 清理上一轮 Agent 执行的追踪状态 ──
                lock (_lock)
                {
                    _createdPlanIds.Clear();
                    _renderedPlanRevisions.Clear();
                    _presentedQuestionRequests.Clear();
                    _pendingQuestionRequests.Clear();
                    _questionCardRenderInFlight.Clear();
                    _pendingLogEntries.Clear();
                    _agentTimelineContent.Clear();
                    _streamingContent.Clear();
                    _streamingReasoning.Clear();
                    _pendingContentDelta.Clear();
                    _pendingReasoningDelta.Clear();
                    _reasoningFlushedLength = 0;
                    _agentTurnToolCallCount = 0;
                }
                ClearAgentStreamingTarget();
                _lastReportedStepIndex = 0;
                _lastReportedStepStatus = string.Empty;
                _pendingHandoff = null;

                // ── 为本轮分配轮次标识：必须早于消息创建，该轮过程与最终总结共用此值，
                //    否则 TurnId 恒为 null，收尾时的过程折叠会因无标识而静默跳过 ──
                BeginAgentTurn();

                var context = new AgentContext
                {
                    SolutionPath = _solutionPath,
                    FileContext = fileContext,
                    VisionContent = visionContent,
                    CurrentUserContent = currentUserContent,
                    ContextManager = _contextManager,
                    PendingAppendMessages = _pendingAppendMessages,
                    IsPlanningMode = routing?.NeedsPlanning == true || routing?.TargetAgent == AgentType.Plan,
                    IsExplicitRoute = routing?.IsExplicit == true,
                    ExplicitRouteTarget = routing?.IsExplicit == true ? routing.TargetAgent : null,
                    RequestConversationTitle = requestOfficialConversationTitle,
                    CancellationToken = GetStreamingToken(),
                    ReadFileAsync = async (path) =>
                    {
                        if (File.Exists(path))
                            return await Task.Run(() => FileEncodingHelper.ReadAllText(path));
                        return null;
                    },
                };
                // ── 待执行计划的后续输入 ──
                //   普通输入先交给 Ask，由 Ask 携带 Plan 最终输出自主判断；
                //   用户显式 @plan 时也预载原计划，使目标 Plan 直接进入增量调整。
                if ((routing?.TargetAgent == AgentType.Ask && routing?.IsExplicit != true)
                    || routing?.TargetAgent == AgentType.Plan)
                {
                    PreparePendingPlanFollowUpContext(context);
                }

                // ── 用户直接 @plan：把两类「已有信息」带入 Plan 的独立上下文 ──
                //   ① ExploredFindings：历史里探索类工具产出的代码事实
                //   ② PreviousTurnSummary：上一轮 assistant 的最终结论
                //   Plan 各阶段均以 maxRecentTurns: 0 构建请求，看不到会话历史，
                //   因此这里只把它们提取成字符串字段注入，不注入任何对话消息。
                //   有移交方的路径由 request_handoff 自带 exploredFindings，此处不介入。
                if (routing?.TargetAgent == AgentType.Plan && _contextManager != null)
                {
                    var historyForPlan = _contextManager.GetFullContext();
                    if (historyForPlan != null && historyForPlan.Count > 0)
                    {
                        string exploredFindings =
                            Services.Agents.PlanAgent.ExtractDiscoveryContextFromMessages(historyForPlan);
                        // 空结果不赋值：保持 null 让 Plan 明确知道“未做过探索”而从零开始。
                        if (!string.IsNullOrWhiteSpace(exploredFindings))
                            context.ExploredFindings = exploredFindings;

                        // 上一轮最终结论：只取最后一条不带 tool_calls 的非空 assistant 答复，
                        // 排除工具循环的中间输出。不做长度截断，避免丢失结论、后续建议与遗留问题。
                        var lastAssistant = historyForPlan.LastOrDefault(
                            m => m.Role == "assistant"
                                && m.ToolCalls is not { Count: > 0 }
                                && !string.IsNullOrWhiteSpace(m.Content));
                        string? previousTurnSummary = lastAssistant?.Content?.Trim();
                        if (!string.IsNullOrEmpty(previousTurnSummary))
                            context.PreviousTurnSummary = previousTurnSummary;
                    }
                }

                if (requestOfficialConversationTitle)
                {
                    ChatSession titleTargetSession = workflowSession!;
                    string titleFallbackMessage = titleFirstUserMessage!;
                    context.OnConversationTitleReceived = title =>
                        ApplyOfficialConversationTitle(titleTargetSession, title);
                    context.OnConversationTitleRequestCompleted = () =>
                        ApplyOfficialConversationTitleFallback(titleTargetSession, titleFallbackMessage);
                }

                // ── 上下文感知执行：路由到 Edit 且存在待处理计划时，恢复 ActivePlan ──
                // 场景：用户输入"开始执行"后 OverrideRoutingForPlanContext 路由到 Edit，
                // 但 ActivePlan 未被恢复，EditAgent 会回退到单步执行。
                if (routing?.TargetAgent == AgentType.Edit
                    && !(routing?.NeedsPlanning == true))
                {
                    RestoreActivePlanIfNeeded(context);
                }

                // ── 记录 Token 用量日志 ──
                var stats = _contextManager.GetStats();
                Logger.Info($"[TokenUsage] 当前对话 Token: {stats.EstimatedTokens:N0}/{stats.TokenBudget:N0} ({stats.UsagePercent:F1}%) | 轮次: {stats.TurnCount} | 消息: {stats.MessageCount}");

                await TaskScheduler.Default;

                // ── 创建实时思考气泡（AI 回答流式输出）──
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _agentTimelineContent.Clear();
                _streamingContent.Clear();
                _pendingContentDelta.Clear();
                _pendingReasoningDelta.Clear();
                _agentTurnToolCallCount = 0;

                // ── 检查是否已有 retry fork 占位，有则复用，避免产生多余气泡 ──
                bool reusedPlaceholder = false;
                lock (_lock)
                {
                    if (_tree != null)
                    {
                        var treePath = _tree.GetActivePath();
                        var lastNode = treePath.Count > 0 ? treePath[treePath.Count - 1] : null;
                        if (lastNode?.Message != null
                            && lastNode.Message.Role == "assistant"
                            && lastNode.Message.IsStreaming
                            && string.IsNullOrEmpty(lastNode.Message.Content))
                        {
                            // 复用占位，更新内容为 Agent 分析状态
                            lastNode.Message.Content = LocalizationService.Instance["agent.status.analyzing"];
                            SetAgentStreamingTarget(_messages.Count - 1);
                            reusedPlaceholder = true;
                            Logger.Info($"[Agent] 复用 retry fork 占位 (idx={_agentStreamingMsgIndex})");
                        }
                    }
                }

                if (!reusedPlaceholder)
                {
                    var thinkingMsg = new ChatMessage
                    {
                        Role = "assistant",
                        Content = LocalizationService.Instance["agent.status.analyzing"],
                        ReasoningContent = string.Empty,
                        Timestamp = DateTime.Now,
                        IsStreaming = true,
                        IsRendered = false,
                        AgentType = routing?.TargetAgent ?? _activeAgent?.Definition.Type ?? AgentType.Ask,
                    };
                    lock (_lock)
                    {
                        _messages.Add(thinkingMsg);
                    }
                    SetAgentStreamingTarget(_messages.Count - 1);
                    AddMessagesHtml("assistant", thinkingMsg.Content);
                }
                else
                {
                    AddMessagesHtml("assistant", LocalizationService.Instance["agent.status.analyzing"]);
                }
                // ── 注册本次执行的运行态（方案 A 的核心接入点）──
                // 必须在设置流式回调之前注册：SetAgentStreamingTarget 依赖注册表把流式写入绑定到 run，
                // 否则切走会话时既无法转存缓冲，也无法按会话定位落盘目标（所有写入会退回旧路径）。
                ChatMessage? runMessage = null;
                lock (_lock)
                {
                    int runIndex = _agentStreamingMsgIndex;
                    if (runIndex >= 0 && runIndex < _messages.Count)
                        runMessage = _messages[runIndex];
                }

                if (runMessage != null && _activeSession != null)
                {
                    var newRun = new AgentRun(
                        _activeSession.Id,
                        _activeSession,
                        runMessage,
                        routing?.TargetAgent ?? _activeAgent?.Definition.Type ?? AgentType.Ask);

                    // 轮次标识随运行态一起保存：切走后控件级 _currentAgentTurnId 会被新任务覆盖，
                    // 切回时必须能从 run 上取回本轮标识，否则过程折叠块无法正确归属。
                    newRun.TurnId = _currentAgentTurnId;

                    if (!TryRegisterRun(newRun))
                    {
                        // A 阶段单任务上限的防御性兜底：入口处已拦截，这里防止并发路径绕过。
                        // 必须复位生成状态，否则界面会永久停在「生成中」且按钮不可用。
                        StatusLabel.Text = LocalizationService.Instance["agent.status.otherSessionBusy"];
                        lock (_lock) { _isGenerating = false; }
                        UpdateButtonsState();
                        Logger.Warn("[AgentRun] 已有任务在执行，拒绝启动第二个任务");
                        return null;
                    }
                    registeredRun = newRun;

                    // 停止按钮/清空按钮的判据是运行态注册表（IsActiveSessionGenerating），
                    // 而发送入口那次刷新发生在 run 注册之前，判据必然为 false；注册成功后
                    // 必须再刷一次，否则整个生成期间停止按钮会一直停在 Collapsed。
                    UpdateButtonsState();

                    // 重新绑定流式目标：此时注册表已有该 run，锚点才能绑定到它。
                    SetAgentStreamingTarget(_agentStreamingMsgIndex);
                }

                var streamingTarget = new AgentStreamingTarget
                {
                    MessageIndex = _agentStreamingMsgIndex,
                    TurnId = _agentStreamingTurnId,
                };
                context.OnGuidanceTurnRequested = item =>
                    BeginGuidanceTurnAsync(item, streamingTarget);
                UpdateBrowser();
                await TaskScheduler.Default;

                // ── 设置实时推理流回调：每个 thinking chunk 增量推送到 WebView2 思考面板 ──
                // ── P3: 流式增量累积的节流局部状态。正文与 BatchStreamingUpdate 的 60ms 窗对齐，
                //    思考单独用 30ms 窗；将"每 chunk 一次 O(n) 全量拷贝/ToString/线程切换"
                //    降为每窗口一次，长输出时整体字符搬运从 O(n²) 降为近似 O(n)；
                //    最终完整性由收尾的 FinalizeAgentMessage(isComplete) 全量推送兜底 ──
                const long StreamFlushSyncIntervalTicks = 60 * TimeSpan.TicksPerMillisecond;
                // 思考用更短的刷新窗（30ms）：思考是纯追加的小文本，且 UI 侧批处理已单独为
                // 思考放宽到 30ms；两处保持一致，否则 Agent 层的 60ms 门会成为唯一瓶颈。
                // 改用 Stopwatch 单调时钟，避免 DateTime.UtcNow 受系统时间校准影响而节流失准。
                long reasoningFlushIntervalTicks =
                    (long)(System.Diagnostics.Stopwatch.Frequency * 0.030);
                long lastContentFlushTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                long lastThinkingFlushTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                // 节流缓冲用字段而非局部变量：工具调用把正文并入时间线时，
                // 必须在同一把锁里丢弃这段尚未推送的尾巴（见 FlushStreamingContentToTimeline）。
                lock (_lock)
                {
                    _pendingReasoningDelta.Clear();
                    _pendingContentDelta.Clear();
                }

                context.OnThinkingChunk = (chunk) =>
                {
                    // 锁内增量累积（StringBuilder.Append 均摊 O(1)）；按 60ms 节流后
                    // 只推送本窗口的 reasoning delta，避免反复序列化完整 thinking。
                    bool syncDue = false;
                    string delta = string.Empty;
                    int messageIndex;
                    lock (_lock)
                    {
                        // 后台执行（run 已不属于当前会话）时只累积到运行态缓冲：
                        // 切走后 _messages 已换成别的会话，按下标写入会污染别人的对话。
                        if (!IsStreamingTargetForeground())
                        {
                            var backgroundRun = _streamingRun!;
                            backgroundRun.StreamingReasoning.Append(chunk);
                            backgroundRun.PendingReasoningDelta.Append(chunk);
                            backgroundRun.NeedsUiSync = true;
                            return;
                        }

                        messageIndex = streamingTarget.MessageIndex;
                        _streamingReasoning.Append(chunk);
                        _pendingReasoningDelta.Append(chunk);
                        long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                        syncDue = nowTicks - lastThinkingFlushTicks >= reasoningFlushIntervalTicks;
                        if (!syncDue) return;
                        lastThinkingFlushTicks = nowTicks;
                        delta = _pendingReasoningDelta.ToString();
                        _pendingReasoningDelta.Clear();
                    }
                    _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        if (ChatWebView.CoreWebView2 == null || messageIndex < 0) return;
                        try
                        {
                            BatchStreamingUpdate(messageIndex, reasoningDelta: delta);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"[Agent] OnThinkingChunk BatchStreamingUpdate 异常: {ex.Message}");
                        }
                    });
                };

                // ── 设置实时内容流回调：每个 content chunk 立即推送到 WebView2 消息正文 ──
                context.OnContentChunk = (chunk) =>
                {
                    // 锁内单次临界区：StringBuilder 增量累积（均摊 O(1)），按 60ms
                    // 节流只推送本窗口的正文 delta，避免反复复制整段内容。
                    bool syncDue = false;
                    string contentDelta = string.Empty;
                    int messageIndex;
                    lock (_lock)
                    {
                        // 后台执行只写模型：切走期间写当前 messages 会把别人的会话写脏，
                        // 而且流式气泡根本不在页面上，推送也无处可去。
                        if (!IsStreamingTargetForeground())
                        {
                            var backgroundRun = _streamingRun!;
                            backgroundRun.StreamingContent.Append(chunk);
                            backgroundRun.PendingContentDelta.Append(chunk);
                            backgroundRun.NeedsUiSync = true;
                            return;
                        }

                        messageIndex = streamingTarget.MessageIndex;
                        if (messageIndex < 0 || messageIndex >= _messages.Count) return;
                        _streamingContent.Append(chunk);
                        _pendingContentDelta.Append(chunk);

                        long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                        syncDue = nowTicks - lastContentFlushTicks >= StreamFlushSyncIntervalTicks;
                        if (!syncDue) return;

                        lastContentFlushTicks = nowTicks;
                        contentDelta = _pendingContentDelta.ToString();
                        _pendingContentDelta.Clear();
                    }
                    _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        if (ChatWebView.CoreWebView2 == null || messageIndex < 0) return;
                        try
                        {
                            BatchStreamingUpdate(messageIndex, contentDelta: contentDelta);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"[Agent] OnContentChunk BatchStreamingUpdate 异常: {ex.Message}");
                        }
                    });
                };

                // ── 显式路由 Agent 切换：@agent 时切换到目标 Agent ──
                //    修复：此前仅当 targetAgent != Ask 时才切换，导致 @ask 无法从
                //         PlanAgent 切回 AskAgent。现在任意 @agent 均正确切换。
                if (routing != null && routing.IsExplicit
                    && _activeAgent.Definition.Type != routing.TargetAgent)
                {
                    var targetAgent = _agentFactory.GetAgent(routing.TargetAgent);
                    SwitchActiveAgent(targetAgent, context);
                }
                else
                {
                    // ── 绑定事件到活跃 Agent，并同步 Context（显式路由拦截依赖此值）──
                    _activeAgent.Context = context;
                    BindAgentEvents(_activeAgent);
                }
                // 仅当本轮真正执行的是 Edit 时才订阅：无条件订阅会在 handoff 到 Edit 时
                // 再注册一次同一委托，一次计划通知触发两遍渲染（一遍创建、一遍增量，
                // 两个 ExecuteScriptAsync 互不排序，增量可能先跑而全部落空）。
                if (_activeAgent is EditAgent editAgent)
                    editAgent.PlanUpdated += OnAgentPlanUpdated;

                AgentResult agentResult;
                try
                {
                    // ── P0 Telemetry：路由确定后挂载采集器并标记会话开始（附上下文构成快照）──
                    if (telemetry != null)
                    {
                        context.Metrics = telemetry;
                        telemetry.BeginSession(GetEffectiveModel(),
                            _activeAgent.Definition.Type.ToString(), userText,
                            BuildContextDebugJson());
                    }

                    agentResult = await _activeAgent.ExecuteAsync(userText, context);
                }
                finally
                {
                    UnbindAgentEvents(_activeAgent);
                    if (_agentFactory.EditAgent is EditAgent ea)
                        ea.PlanUpdated -= OnAgentPlanUpdated;
                }

                if (context.PlanAbandoned)
                {
                    await AbandonPendingPlanAsync(
                        planId: null,
                        context,
                        stopGeneration: false);
                    agentResult.Handoff = null;
                }

                // ── Handoff 链式执行：自动跟进 AutoSend 移交，最多 10 层防止无限循环 ──
                // ShowContinueOn 移交保存到 _pendingHandoff，稍后渲染时注入按钮等待用户点击。
                const int maxHandoffChainDepth = 10;
                int handoffChainDepth = 0;
                bool handoffChainCompleted = false;
                string mergedReasoning = agentResult.ReasoningContent ?? string.Empty;
                string originalUserRequest = context.CurrentUserContent ?? userText;
                AgentHandoff? pendingChainBack = null;

                while (agentResult.Handoff != null
                    && !handoffChainCompleted
                    && !context.CancellationToken.IsCancellationRequested
                    && agentResult.Plan?.IsCancelled != true)
                {
                    var incomingHandoff = agentResult.Handoff;
                    if (incomingHandoff.ChainBack && incomingHandoff.SourceAgent.HasValue)
                        pendingChainBack = incomingHandoff;
                    handoffChainDepth++;
                    var chainPrepWatch = System.Diagnostics.Stopwatch.StartNew();
                    CaptureHandoffForwardedMessages(incomingHandoff, agentResult);

                    if (handoffChainDepth > maxHandoffChainDepth)
                    {
                        Logger.Warn($"[Agent] Handoff 链达到最大深度 {maxHandoffChainDepth}，强制终止");
                        break;
                    }

                    if (incomingHandoff.ShowContinueOn)
                    {
                        // ── 需要用户确认：保存引用，注入按钮，中断链 ──
                        _pendingHandoff = incomingHandoff;
                        Logger.Info($"[Agent] Handoff 链中断 (ShowContinueOn)，等待用户点击 → {incomingHandoff.TargetAgent}");
                        handoffChainCompleted = true;
                        break;
                    }

                    if (!incomingHandoff.AutoSend)
                    {
                        // ── 既非 AutoSend 也非 ShowContinueOn：静默终止 ──
                        break;
                    }

                    // ── AutoSend：自动链式移交 ──
                    Logger.Info($"[Agent] Handoff 链 #{handoffChainDepth}: → {incomingHandoff.TargetAgent} ({incomingHandoff.Label})");

                    // 状态栏异步更新：不阻塞交接（源 Agent 刚结束时 UI 线程往往正忙）。
                    SetAgentSwitchedStatus(incomingHandoff.TargetAgent);
                    await TaskScheduler.Default;

                    if (!parallelMemoryExtractionStarted && incomingHandoff.IsSummaryOnly)
                    {
                        parallelMemoryExtractionStarted =
                            TryStartParallelMemoryExtraction(incomingHandoff, agentResult);
                    }

                    var nextAgent = _agentFactory.GetAgent(incomingHandoff.TargetAgent);
                    SwitchActiveAgent(nextAgent, context);
                    context.Metrics?.SwitchAgent(incomingHandoff.TargetAgent.ToString());
                    if (_agentFactory.EditAgent is EditAgent ea2)
                    {
                        // 先退订再加：外层可能已经订阅过（首轮就是 Edit 的情形），
                        // 直接加会让同一 handler 注册两次，造成重复渲染。
                        ea2.PlanUpdated -= OnAgentPlanUpdated;
                        ea2.PlanUpdated += OnAgentPlanUpdated;
                    }
                    context.IsChainBackContinuation = incomingHandoff.IsChainBackContinuation;
                    if (chainPrepWatch.ElapsedMilliseconds >= 20)
                    {
                        Logger.Info($"[HandoffTiming] chain-prep={chainPrepWatch.ElapsedMilliseconds}ms " +
                            "(capture+status+switch)");
                    }
                    try
                    {
                        agentResult = await _activeAgent.ExecuteHandoffAsync(incomingHandoff, context, _activePlan, _agentFactory);
                    }
                    finally
                    {
                        if (incomingHandoff.IsChainBackContinuation)
                            context.IsChainBackContinuation = false;
                        if (_agentFactory.EditAgent is EditAgent ea3)
                            ea3.PlanUpdated -= OnAgentPlanUpdated;
                    }

                    // ── 链回不能在目标 Agent 刚返回时立刻插入；先让其 AutoSend 链自然结束
                    //    （例如 Edit→Build→Ask），避免跳过 Build 修复阶段。 ──
                    if (pendingChainBack != null)
                    {
                        AgentHandoff chainBack = BuildChainBackHandoff(pendingChainBack, agentResult, originalUserRequest);
                        if (agentResult.Handoff == null)
                        {
                            agentResult.Handoff = chainBack;
                            pendingChainBack = null;
                            Logger.Info($"[Agent] Handoff 链回: → {agentResult.Handoff.TargetAgent} ({agentResult.Handoff.Label})");
                        }
                        else if (agentResult.Handoff.AutoSend
                            && agentResult.Handoff.TargetAgent == chainBack.TargetAgent)
                        {
                            // 目标 Agent 已准备移交回源 Agent；合并纯续接要求，不额外增加一次调用。
                            MergeChainBackIntoHandoff(agentResult.Handoff, chainBack);
                            pendingChainBack = null;
                            Logger.Info($"[Agent] Handoff 链回并入: → {agentResult.Handoff.TargetAgent} ({agentResult.Handoff.Label})");
                        }
                    }

                    // ── 合并推理内容 ──
                    if (!string.IsNullOrEmpty(agentResult.ReasoningContent))
                        mergedReasoning = mergedReasoning + "\n\n" + agentResult.ReasoningContent;
                }

                agentResult.ReasoningContent = mergedReasoning;

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                // ── 收尾前刷新流式锚点 ──
                // 消息列表若在任务期间被整体替换（从磁盘重载/切换会话），旧下标会指向别的消息。
                // 这里把 _agentStreamingMsgIndex 修正为有效值或 -1；下面的收尾逻辑全部带
                // bounds 检查，-1 会自然跳过写回，避免把别的消息改成最终答复。
                ResolveAgentStreamingIndex();

                if (agentResult.Success && agentResult.Plan != null)
                {
                    var plan = agentResult.Plan;

                    // ── 创建或更新任务面板（仅本分支独有逻辑）──
                    bool anyStepExecuted = plan.Steps.Any(s => s.Status != AgentStepStatus.Pending);
                    if (plan.Steps.Count > 0)
                    {
                        try
                        {
                            if (plan.Source != PlanSource.None)
                            {
                                bool firstCreation;
                                lock (_lock)
                                {
                                    firstCreation = _createdPlanIds.Add(plan.PlanId);
                                }

                                // 始终执行一次创建/更新：事件回调可能已创建面板，也可能仍在异步注入。
                                // BuildAgentTaskPanelCreateJs 对已存在面板是幂等更新，可消除收尾竞态。
                                string createJs = ChatHtmlService.BuildAgentTaskPanelCreateJs(plan);
                                await ChatWebView.CoreWebView2.ExecuteScriptAsync(createJs);
                                lock (_lock) { _renderedPlanRevisions[plan.PlanId] = plan.StructureRevision; }
                                if (firstCreation)
                                    Logger.Info($"[Agent] 任务面板已创建: PlanId={plan.PlanId}, Source={plan.Source}, Steps={plan.Steps.Count}");

                                if (anyStepExecuted || plan.IsCompleted || plan.IsCancelled)
                                {
                                    // Edit 自拆分计划在执行完成前没有独立创建入口，收尾时补创建并立即刷新为完成态。
                                    string completeJs = ChatHtmlService.BuildAgentTaskPanelCompleteJs(plan);
                                    await ChatWebView.CoreWebView2.ExecuteScriptAsync(completeJs);
                                }
                            }
                            else
                            {
                                // 无计划来源也无已执行步骤 → 不创建面板，但记录日志
                                Logger.Info($"[Agent] 跳过面板创建: Source={plan.Source}, anyStepExecuted={anyStepExecuted}, Steps={plan.Steps.Count}");
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Error($"[Agent] 任务面板创建失败: {ex.Message}", ex);
                        }
                    }

                    // ── 构建最终摘要并更新思考气泡为完成状态 ──
                    var summaryBuilder = new StringBuilder();

                    if (!string.IsNullOrWhiteSpace(agentResult.Content))
                    {
                        summaryBuilder.Append(agentResult.Content);
                    }
                    else
                    {
                        int completed = plan.Steps.Count(s => s.Status == AgentStepStatus.Completed);
                        int failed = plan.Steps.Count(s => s.Status == AgentStepStatus.Failed);
                        summaryBuilder.AppendLine(plan.IsCancelled
                            ? LocalizationService.Instance["agent.result.taskCancelled"]
                            : failed > 0
                                ? string.Format(LocalizationService.Instance["agent.result.taskCompletedPartial"], completed, plan.Steps.Count, failed)
                                : string.Format(LocalizationService.Instance["agent.result.taskCompletedSuccess"], completed, plan.Steps.Count));
                        summaryBuilder.AppendLine();

                        if (plan.ChangedFiles.Count > 0)
                        {
                            summaryBuilder.AppendLine(
                                $"**{LocalizationService.Instance["agent.panel.fileChanges"]}**: "
                                + string.Format(LocalizationService.Instance["agent.panel.fileCount"], plan.ChangedFiles.Count));
                            foreach (var f in plan.ChangedFiles)
                            {
                                string fname = System.IO.Path.GetFileName(f.FilePath);
                                summaryBuilder.AppendLine($"- `{fname}` (+{f.LinesAdded} -{f.LinesRemoved})");
                            }
                            summaryBuilder.AppendLine();
                        }
                    }

                    string finalContent = summaryBuilder.ToString().TrimEnd();

                    // ── 持久化任务计划 / Handoff JSON（重启后可重建任务面板与"开始执行"按钮）──
                    lock (_lock)
                    {
                        // 写入目标优先取运行态持有的消息对象：会话切换会让下标失效，
                        // 沿用旧下标会把最终计划写到别人的消息上，或直接丢弃。
                        var planTargetMsg = _streamingRun?.AssistantMessage;
                        if (planTargetMsg == null
                            && _agentStreamingMsgIndex >= 0 && _agentStreamingMsgIndex < _messages.Count)
                        {
                            planTargetMsg = _messages[_agentStreamingMsgIndex];
                        }

                        if (planTargetMsg != null)
                        {
                            try
                            {
                                string planJson = JsonSerializer.Serialize(plan, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                                planTargetMsg.PlanJson = planJson;
                                // 同步节流快照，避免随后一次进度事件重复序列化同一份计划。
                                if (_streamingRun != null) _streamingRun.LastPersistedPlanSnapshot = planJson;
                            }
                            catch { }
                            if (_pendingHandoff != null)
                            {
                                try { planTargetMsg.HandoffJson = JsonSerializer.Serialize(_pendingHandoff, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }); } catch { }
                            }
                        }
                    }

                    // ── 收尾（共用 helper）：Cache footer + 最终化消息推送（含执行过程 HTML）──
                    string reasoningForRender;
                    lock (_lock)
                    {
                        // 不裁剪：该值经 FinalizeAgentMessage 写入消息对象并被持久化/回传。
                        reasoningForRender = _streamingReasoning.ToString();
                    }
                    string cacheFooter = BuildCacheFooterAndPersist(_agentStreamingMsgIndex);
                    FinalizeAgentMessage(_agentStreamingMsgIndex, finalContent, reasoningForRender, cacheFooter,
                        run: registeredRun);

                    StatusLabel.Text = plan.IsCancelled
                        ? LocalizationService.Instance["agent.taskCancelled"]
                        : plan.ChangedFiles.Count > 0
                            ? string.Format(LocalizationService.Instance["agent.taskCompletedFiles"], plan.ChangedFiles.Count)
                            : string.Format(LocalizationService.Instance["agent.planCompletedSteps"], plan.Steps.Count);

                    // ── P0 Telemetry：计划执行完成（取消视为 Cancelled）──
                    if (plan.IsCancelled || context.CancellationToken.IsCancellationRequested)
                        telemetry?.CompleteCancelled();
                    else
                        telemetry?.CompleteSuccess();
 
                    // ── 未完成轮标记：计划取消/关联轮取消 → 标记；正常完成 → 防御性清除 ──
                    if (plan.IsCancelled || context.CancellationToken.IsCancellationRequested)
                        MarkAssistantMessageIncomplete(_agentStreamingMsgIndex);
                    else
                        ClearAssistantMessageIncomplete(_agentStreamingMsgIndex);

                    // ── 如果有待处理的 Handoff（如 Plan→Edit），注入“执行当前计划”按钮 ──
                    await InjectPendingHandoffButtonAsync();

                    if (plan.ChangedFiles.Count > 0)
                    {
                        _pendingAgentFileChanges = new List<FileChangeSummary>(plan.ChangedFiles);
                    }

                    // ── 计划已写入 PlanJson：刷新文件改动列表 ──
                    RefreshChangeSummary();
                }
                else if (agentResult.Success && !string.IsNullOrWhiteSpace(agentResult.Content))
                {
                    // ── 持久化 Handoff JSON，会话切换后可重建"开始执行"按钮 ──
                    lock (_lock)
                    {
                        if (_agentStreamingMsgIndex >= 0 && _agentStreamingMsgIndex < _messages.Count)
                        {
                            if (_pendingHandoff != null)
                            {
                                try { _messages[_agentStreamingMsgIndex].HandoffJson = JsonSerializer.Serialize(_pendingHandoff, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }); } catch { }
                            }
                        }
                    }

                    // ── 收尾（共用 helper）：Cache footer + 最终化消息推送 ──
                    string reasoningForRender;
                    lock (_lock)
                    {
                        // 不裁剪：该值经 FinalizeAgentMessage 写入消息对象并被持久化/回传。
                        reasoningForRender = _streamingReasoning.ToString();
                    }
                    string cacheFooter = BuildCacheFooterAndPersist(_agentStreamingMsgIndex);
                    FinalizeAgentMessage(_agentStreamingMsgIndex, agentResult.Content, reasoningForRender, cacheFooter,
                        run: registeredRun);
                    StatusLabel.Text = LocalizationService.Instance["status.ready"];

                    // ── P0 Telemetry：问答完成（流中取消视为 Cancelled）──
                    if (context.CancellationToken.IsCancellationRequested)
                        telemetry?.CompleteCancelled();
                    else
                        telemetry?.CompleteSuccess();
 
                    // ── 未完成轮标记：取消或正文命中中断哨兵 → 标记；正常完成 → 防御性清除 ──
                    if (context.CancellationToken.IsCancellationRequested || LooksInterrupted(agentResult.Content))
                        MarkAssistantMessageIncomplete(_agentStreamingMsgIndex);
                    else
                        ClearAssistantMessageIncomplete(_agentStreamingMsgIndex);

                    // ── 如果有待处理的 Handoff，注入按钮 ──
                    await InjectPendingHandoffButtonAsync();
                }
                else if (!agentResult.Success)
                {
                    string errorContent = string.Format(LocalizationService.Instance["agent.executionFailed"], agentResult.ErrorMessage);

                    // ── 收尾（共用 helper）：Cache footer + 最终化错误消息推送 ──
                    string cacheFooter = BuildCacheFooterAndPersist(_agentStreamingMsgIndex);
                    FinalizeAgentMessage(_agentStreamingMsgIndex, errorContent, string.Empty, cacheFooter,
                        run: registeredRun);
                    StatusLabel.Text = string.Format(LocalizationService.Instance["status.agentError"], agentResult.ErrorMessage);

                    // ── P0 Telemetry：会话失败（取消 → Cancelled；其余 category 留待人工标注 Model/Context/Host）──
                    if (context.CancellationToken.IsCancellationRequested)
                        telemetry?.CompleteCancelled();
                    else
                        telemetry?.CompleteFailure(AgentFailureCategory.None, agentResult.ErrorMessage);
 
                    // ── 未完成轮标记：失败轮一律标记（含 AskAgent「回答已取消」）──
                    MarkAssistantMessageIncomplete(_agentStreamingMsgIndex);
                }

                // ── 兜底收尾：确保「模型已产出正文」却因分支未命中而丢失 ──
                // 上面三个分支各自调用 FinalizeAgentMessage，条件分别要求
                // Plan != null / Content 非空 / Success == false。当 Agent 返回了非空正文、
                // 但既没有 Plan 也没走到对应分支时（实测：计划含失败步骤导致摘要路径被跳过，
                // 节点 content 为空、最终总结整体丢失），气泡会永远停留在流式中间态。
                // 这里以「消息仍是流式态 且 已有可展示正文」为准做一次兜底，保证正文必达。
                await EnsureAssistantMessageFinalizedAsync(agentResult);
            }
            catch (Exception ex)
            {
                Logger.Error($"[AgentFlow] 工作流异常: {ex.Message}", ex);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                StatusLabel.Text = string.Format(LocalizationService.Instance["status.agentError"], ex.Message);

                // ── P0 Telemetry：未捕获异常归类为 System 故障 ──
                try { telemetry?.CompleteFailure(AgentFailureCategory.System, ex.ToString()); } catch { }
 
                // ── 未完成轮标记：工作流异常中断 → 标记 ──
                MarkAssistantMessageIncomplete(_agentStreamingMsgIndex);
            }
            finally
            {
                if (executingPlanFromText && ChatWebView.CoreWebView2 != null)
                {
                    try
                    {
                        await ChatWebView.CoreWebView2.ExecuteScriptAsync(
                            ChatHtmlService.BuildRemoveHandoffButtonsJs());
                    }
                    catch { }
                }

                StopConversationElapsedTimer();
                _activePlan = null;
                if (telemetry != null)
                {
                    try
                    {
                        _latestCompletedTelemetryJson = telemetry.BuildJson();
                        RecordSessionEvaluationTelemetry(
                            workflowSession,
                            _latestCompletedTelemetryJson);
                    }
                    catch (Exception tex)
                    {
                        Logger.Warn($"[Telemetry] 完整会话快照导出失败: {tex.Message}");
                    }
                    telemetry.TurnMetricsUpdated -= OnTelemetryTurnMetricsUpdated;
                }

                // ── P1-A：会话结束后清除 IDE 快照，避免过期上下文泄漏到非 Agent 的聊天轮次 ──
                try { _contextManager.SetIdeContext(null); }
                catch { }

                // ── 追踪器内部快照同步清空（含未截断的原始 SelectionText，避免跨会话常驻内存）──
                try { _ideContextTracker?.Clear(); }
                catch { }
            }

            // ── 将 Agent 响应同步到树和上下文管理器（修复上下文丢失问题）──
            try
            {
                await SyncAgentResponseToTreeAndContextAsync();
            }
            catch (Exception ex)
            {
                Logger.Error($"[AgentFlow] SyncAgentResponseToTreeAndContextAsync 失败: {ex.Message}", ex);
            }

            // ── 轮次结束：构建一份共享上下文前缀，并发发起「工具循环总结折叠」与「自动记忆提取」──
            //    历史已定稿（SyncAgentResponseToTreeAndContextAsync 已调用 AddAssistantMessage），
            //    此处以 fire-and-forget 发起；两路失败/超时在内部静默降级。
            ScheduleTurnEndSubTasks(
                _activeAgent,
                _contextManager,
                _contextManager.CurrentTurnIndex,
                allowMemoryExtraction: !parallelMemoryExtractionStarted);

            // ── 上下文已无可继续压缩的新内容：等本次完整对话结束后提示切换新对话。──
            if (_activeSession?.Id == workflowSessionId
                && _contextManager.ConsumeConversationResetNotice())
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                string title = LocalizationService.Instance["agent.contextCompressionExhausted.title"];
                string message = LocalizationService.Instance["agent.contextCompressionExhausted.message"];
                StatusLabel.Text = message;
                AddMessagesHtml("assistant", $"**{title}**\n\n{message}");
                UpdateBrowser();
                _discardContextOnNextSend = true;
            }

            // ── 会话标题收尾 ──
            // 官方端点在首条主对话请求中已顺带生成 title，并会在流结束前即时写回；
            // 自定义端点仍沿用独立 AI 摘要，本地兜底始终只写入发起本轮请求的会话。
            try
            {
                if (workflowSession != null
                    && !string.IsNullOrWhiteSpace(titleFirstUserMessage)
                    && workflowSession.HasEmptyTitle)
                {
                    if (requestOfficialConversationTitle)
                    {
                        // 正常路径已由首个响应回调处理；这里覆盖 Agent 尚未发起流式请求的异常路径。
                        ApplyOfficialConversationTitleFallback(workflowSession, titleFirstUserMessage);
                    }
                    else
                    {
                        // 从 Agent 响应消息中获取第一条助手回复作为标题生成的上下文
                        string firstAssistantReply = string.Empty;
                        lock (_lock)
                        {
                            if (_agentStreamingMsgIndex >= 0 && _agentStreamingMsgIndex < _messages.Count)
                            {
                                firstAssistantReply = _messages[_agentStreamingMsgIndex].Content ?? string.Empty;
                            }
                        }
                        BaseAgent titleAgent = _activeAgent!;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await GenerateAiTitleAsync(
                                    titleAgent,
                                    workflowSession,
                                    titleFirstUserMessage,
                                    firstAssistantReply);
                            }
                            catch (Exception ex)
                            {
                                Logger.Warn($"[AI标题] Agent 工作流标题生成异常: {ex.Message}");
                                FallbackAutoTitle(workflowSession, titleFirstUserMessage);
                            }
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"[AI标题] 标题生成初始化失败: {ex.Message}", ex);
            }

            // ── 记录 Cache 命中率 ──
            CacheUsageLogger.Log(_apiService?.LastUsage);

            // 任务真正结束后立即退出全局运行态注册表；如果一直保留 IsActive=true，
            // 下一轮发送会被 HasAnyActiveRun() 拦截，表现为状态栏“就绪”但无法发消息。
            FinishAgentRun(registeredRun);
            return registeredRun;
        }

        /// <summary>
        /// Merge one completed user-turn telemetry snapshot into the persistent chat-session aggregate.
        /// </summary>
        private void RecordSessionEvaluationTelemetry(
            ChatSession? targetSession,
            string? telemetryJson)
        {
            if (targetSession == null || string.IsNullOrWhiteSpace(telemetryJson))
                return;

            try
            {
                AgentSessionMetrics? run = JsonSerializer.Deserialize<AgentSessionMetrics>(
                    telemetryJson,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (run == null) return;

                lock (_lock)
                {
                    targetSession.EvaluationTelemetry ??= new SessionEvaluationTelemetry();
                    if (targetSession.EvaluationTelemetry.TryAddRun(run))
                    {
                        Logger.Info(
                            $"[Telemetry] 会话累计遥测已更新: " +
                            $"userTurns={targetSession.EvaluationTelemetry.TurnCount}, " +
                            $"modelTurns={targetSession.EvaluationTelemetry.ModelTurnCount}, " +
                            $"tools={targetSession.EvaluationTelemetry.ToolCallCount}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Telemetry] 累计会话遥测合并失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 计算本次问答的 Cache 命中率增量 footer（非 Session 累计），并持久化到消息。
        /// 无增量数据时返回空字符串。Agent 结果三分支收尾共用，避免重复实现。
        /// </summary>
        /// <param name="msgIndex">当前流式消息下标。</param>
        /// <returns>Cache footer HTML；无数据时为空字符串。</returns>
        private string BuildCacheFooterAndPersist(int msgIndex)
        {
            try
            {
                var delta = _apiService?.GetCacheDelta() ?? (0, 0, 0, 0);
                if (delta.Hit + delta.Miss <= 0) return string.Empty;

                string footer = ChatHtmlService.BuildCacheHitFooterHtml(
                    delta.Hit, delta.Miss, delta.Prompt, delta.Completion, roundCount: 1);
                lock (_lock)
                {
                    if (msgIndex >= 0 && msgIndex < _messages.Count)
                        _messages[msgIndex].CacheFooterHtml = footer;
                }
                return footer;
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// 最终化一条 Agent 流式消息（结果三分支收尾共用）：
        /// 锁内更新消息为完成态 → 同步批处理缓冲并强制刷新 → PostWebMessage 发送最终渲染。
        /// Plan 分支的"执行过程"HTML 通过 extraFooterHtml 传入，拼接在 Cache footer 之前。
        /// </summary>
        /// <param name="msgIndex">当前流式消息下标。</param>
        /// <param name="content">最终正文。</param>
        /// <param name="reasoning">最终推理内容。</param>
        /// <param name="footerHtml">Cache footer HTML（可为空字符串）。</param>
        /// <param name="extraFooterHtml">额外页脚 HTML（如执行过程详情），拼在 footer 前（可为空）。</param>
        /// <param name="run">
        /// 本次执行所属的运行态；为 null 时退回控件锚点绑定的 run。
        /// 会话切走时控件级锚点会被清空，必须靠它定位最终内容的写入目标。
        /// </param>
        private void FinalizeAgentMessage(int msgIndex, string content, string reasoning,
            string footerHtml, string? extraFooterHtml = null, AgentRun? run = null)
        {
            // 不裁剪：reasoning 最终会写入消息对象（_messages[idx] 是 ConversationTree 的活引用），
            // 并持久化供后续 API 请求逐条原样回传。

            // 运行态引用决定锚点失效时写到哪：调用方传入优先，未传则用控件锚点绑定的 run。
            var ownerRun = run ?? _streamingRun;

            // ── 更新消息状态为最终完成态（下标无效时改写运行态消息，页面渲染留到切回重建）──
            string timelineContent;
            ChatMessage? finalizedMessage = null;
            // 收尾前补一次思考入线：本轮若没有工具调用，思考此前从未被 flush 过，
            // 不补这一次它就只能躺在 ReasoningContent 里，界面上完全不显示
            FlushStreamingReasoningToTimeline(msgIndex);
            lock (_lock)
            {
                // 时间线以控件缓冲为准（前台执行时的权威来源）；切走后控件缓冲已被清空，
                // 退回运行态缓冲，否则会把本轮时间线覆盖成空。
                timelineContent = _agentTimelineContent.Length > 0
                    ? _agentTimelineContent.ToString().Trim()
                    : ownerRun?.TimelineContent.ToString().Trim() ?? string.Empty;

                // ── 锚点失效时改为写入运行态持有的消息对象 ──
                // 切走会话后 _messages 已换成别的会话，按下标写入会污染别人的对话；
                // 但最终正文必须落到本 run 的消息上，否则会话数据停在旧内容，
                // 再切回时整页重建只能带出「上一次切回时」的旧正文。
                ChatMessage? target = null;
                if (msgIndex >= 0 && msgIndex < _messages.Count)
                    target = _messages[msgIndex];
                else if (ownerRun?.AssistantMessage != null)
                    target = ownerRun.AssistantMessage;

                if (target != null)
                {
                    finalizedMessage = target;
                    // content 是权威最终正文，始终写入；时间线与推理只在有内容时覆盖，
                    // 避免后台收尾把已回填的内容清空。
                    target.Content = content;
                    if (timelineContent.Length > 0)
                        target.TimelineContent = timelineContent;
                    if (_agentTurnToolCallCount > 0)
                        target.ToolCallCount = _agentTurnToolCallCount;
                    if (!string.IsNullOrEmpty(reasoning))
                        target.ReasoningContent = reasoning;
                    target.IsStreaming = false;
                    target.IsRendered = true;

                    // ── 判定本轮是否产生「可折叠过程」──
                    // 关键：不能用「收尾 Agent 是不是 Ask」来判定。Handoff 链（如 Ask→Edit→Ask）
                    // 全程共用一个气泡，真正干活的 Edit 阶段结束后会移交 Ask 生成变更总结，
                    // 此时 msg.AgentType 已是 Ask，过程会被整轮误判为「纯问答」而不折叠——
                    // 这正是「LeetCode 22」那轮时间线长达 5790 字符却始终不折叠的原因。
                    // 正确依据是本轮是否真的跑过工具/步骤（由轮次标识记录），
                    // 而非哪一棒收尾；Ask 纯问答没有轮次标识，天然保持原样。
                    // 切走期间控件级标记会被别的任务重置，运行态的非空时间线同样可作证据。
                    bool hasAgentProcess = !string.IsNullOrEmpty(target.TimelineContent)
                        && (_currentAgentTurnProducedProcess || (ownerRun?.TimelineContent.Length ?? 0) > 0);
                    TagMessageForWebView(target, isProcess: hasAgentProcess);
                    // 控件级轮次标识可能已被切走后的新任务覆盖，必须改回运行态自己的标识，
                    // 否则过程折叠块会挂到别的轮次上。
                    if (!string.IsNullOrEmpty(ownerRun?.TurnId))
                        target.TurnId = ownerRun.TurnId;
                }
            }

            // ── 下标失效说明当前页面展示的不是本 run 所属会话 ──
            // 只更新数据模型即可：页面渲染留给切回时的整页重建（此处强行推送会写进别人的气泡）。
            if (msgIndex < 0)
            {
                Logger.Info("[Render] 收尾时流式锚点已失效，最终内容仅写入运行态消息"
                    + $" (turn={ownerRun?.TurnId ?? "-"}, node={finalizedMessage?.NodeId ?? "-"})");
                return;
            }

            // ── 同步批处理缓冲并强制刷新，确保增量内容已推送 ──
            string combinedFooter = (extraFooterHtml ?? string.Empty) + footerHtml;
            // 收尾帧分通道：c 只带过程时间线（折叠块内），fc 带最终答复（折叠块外）
            BatchStreamingUpdate(msgIndex, timelineContent, reasoning, isComplete: true, finalContent: content);

            // ── 使用非阻塞 PostWebMessageAsString 发送最终渲染 ──
            PostStreamEnd(msgIndex, content, reasoning, combinedFooter, finalizedMessage);
        }

        /// <summary>
        /// 兜底收尾：若本轮消息仍处于流式态且已有可展示正文，则补一次最终化。
        /// </summary>
        /// <remarks>
        /// 存在的意义是「正文必达」：正常路径由调用方的分支各自 finalize，但分支条件是
        /// Plan != null / Content 非空 / !Success 的组合，存在都命中不了的缝隙。
        /// 实测一次 Ask 收尾（计划第 6 步失败）即落进该缝隙：
        /// 节点 <c>content</c> 为空、<c>timelineContent</c> 只留下提示词回显，
        /// 用户看到的就是「总结被吞了」。此处只做补齐，不改变任何既有分支行为。
        /// </remarks>
        /// <param name="agentResult">本轮 Agent 结果，用于取最终正文。</param>
        private async Task EnsureAssistantMessageFinalizedAsync(AgentResult agentResult)
        {
            try
            {
                int msgIndex = ResolveAgentStreamingIndex();
                if (msgIndex < 0)
                    return;

                // 已 finalize 的气泡不再是流式态，直接跳过，避免覆盖正常收尾结果
                bool stillStreaming;
                lock (_lock)
                {
                    stillStreaming = _messages[msgIndex].IsStreaming;
                }
                if (!stillStreaming)
                    return;

                // 正文优先级：消息已有 content > agentResult.Content > 时间线
                string body;
                lock (_lock)
                {
                    body = _messages[msgIndex].Content ?? string.Empty;
                }
                if (string.IsNullOrWhiteSpace(body))
                    body = agentResult.Content ?? string.Empty;
                if (string.IsNullOrWhiteSpace(body))
                    body = _agentTimelineContent.ToString().Trim();
                if (string.IsNullOrWhiteSpace(body))
                    return;

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                Logger.Warn($"[AgentFlow] 兜底收尾：消息 #{msgIndex} 仍为流式态，"
                    + $"以 {body.Length} 字符正文补做最终化（可能命中收尾分支缝隙）");

                string reasoning;
                lock (_lock)
                {
                    // 不裁剪：该值经 FinalizeAgentMessage 写入消息对象后被持久化与回传。
                    reasoning = _streamingReasoning.ToString();
                }
                string cacheFooter = BuildCacheFooterAndPersist(msgIndex);
                FinalizeAgentMessage(msgIndex, body, reasoning, cacheFooter);
                StatusLabel.Text = LocalizationService.Instance["status.ready"];
            }
            catch (Exception ex)
            {
                Logger.Error($"[AgentFlow] 兜底收尾失败: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 若存在等待用户确认的 Handoff（ShowContinueOn），在其消息气泡下注入"开始执行"按钮。
        /// Agent 结果分支收尾共用。
        /// </summary>
        private async Task InjectPendingHandoffButtonAsync()
        {
            if (_pendingHandoff == null) return;

            int msgIndex = ResolveAgentStreamingIndex();
            if (msgIndex < 0) return;

            try
            {
                string targetAgentStr = _pendingHandoff.TargetAgent.ToString();
                string handoffBtnJs = ChatHtmlService.BuildHandoffButtonJs(
                    msgIndex, targetAgentStr, _pendingHandoff.Label);
                await ChatWebView.CoreWebView2.ExecuteScriptAsync(handoffBtnJs);
            }
            catch
            {
            }
        }

        /// <summary>
        /// 从 AI 原始响应中提取 JSON 数组。
        /// DeepSeek JSON Output 模式下仍可能包裹在 markdown 代码块、标题或其他文本中。
        /// </summary>
        private static string ExtractJsonArray(string rawResponse)
        {
            if (string.IsNullOrWhiteSpace(rawResponse)) return string.Empty;

            string text = rawResponse.Trim();

            // 1) 去掉 markdown 代码块包裹 (```json ... ``` 或 ``` ... ```)
            var codeBlockMatch = System.Text.RegularExpressions.Regex.Match(
                text, @"```(?:json)?\s*\n?([\s\S]*?)\n?```",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            if (codeBlockMatch.Success)
            {
                text = codeBlockMatch.Groups[1].Value.Trim();
            }

            // 2) 尝试直接找到 JSON 数组（以 [ 开头，匹配到配对的 ]）
            if (text.StartsWith("["))
            {
                int depth = 0;
                int endIdx = -1;
                for (int i = 0; i < text.Length; i++)
                {
                    if (text[i] == '[') depth++;
                    else if (text[i] == ']') { depth--; if (depth == 0) { endIdx = i; break; } }
                }
                if (endIdx > 0)
                    return text.Substring(0, endIdx + 1);
            }

            // 3) 搜索文本中第一个出现的 JSON 数组
            var arrayMatch = System.Text.RegularExpressions.Regex.Match(
                text, @"\[\s*\{[\s\S]*?\}\s*\]|\[\s*\]",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            if (arrayMatch.Success)
                return arrayMatch.Value;

            // 4) 回退：去掉常见的非 JSON 前缀（# 标题、- 列表、普通文本行）
            text = System.Text.RegularExpressions.Regex.Replace(
                text, @"^(?:#+?\s+.*?\n|(?:\w[\w\s]*?[：:]\s*?\n))*", "",
                System.Text.RegularExpressions.RegexOptions.Multiline);
            text = text.Trim();
            if (text.StartsWith("["))
            {
                int depth = 0, endIdx = -1;
                for (int i = 0; i < text.Length; i++)
                {
                    if (text[i] == '[') depth++;
                    else if (text[i] == ']') { depth--; if (depth == 0) { endIdx = i; break; } }
                }
                if (endIdx > 0) return text.Substring(0, endIdx + 1);
            }

            return string.Empty;
        }

        /// <summary>
        /// 兼容模型偶发返回单对象 {…}（而非协议要求的 JSON 数组）的情况：
        /// 定位文本中第一个 JSON 对象的起止（括号深度配对，跳过字符串字面量），包装为单元素数组。
        /// 仅在 ExtractJsonArray 解析失败时调用，不影响正常数组响应路径。
        /// </summary>
        /// <param name="rawResponse">AI 原始响应文本。</param>
        /// <param name="jsonArray">输出：包装后的单元素 JSON 数组；失败时为空字符串。</param>
        /// <returns>是否成功提取并包装为数组。</returns>
        private static bool TryWrapSingleMemoryObjectAsArray(string rawResponse, out string jsonArray)
        {
            jsonArray = string.Empty;
            if (string.IsNullOrWhiteSpace(rawResponse)) return false;

            // 与 ExtractJsonArray 一致：先剥离 markdown 代码块包裹
            string text = rawResponse.Trim();
            var codeBlockMatch = System.Text.RegularExpressions.Regex.Match(
                text, @"```(?:json)?\s*\n?([\s\S]*?)\n?```",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            if (codeBlockMatch.Success)
                text = codeBlockMatch.Groups[1].Value.Trim();

            int startIdx = text.IndexOf('{');
            if (startIdx < 0) return false;

            // 括号深度配对：跳过字符串字面量内的 { }，避免 content 字段含花括号时配对错乱
            int depth = 0;
            bool inString = false;
            bool escaped = false;
            for (int i = startIdx; i < text.Length; i++)
            {
                char c = text[i];
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') inString = true;
                else if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        jsonArray = "[" + text.Substring(startIdx, i - startIdx + 1) + "]";
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// 轮次收尾统一入口：构建一次共享上下文前缀，并发发起「内部会话记录整理（TurnFold）」
        /// 与「自动记忆提取」两路子任务。
        /// <para>
        /// 两路各自 clone 共享前缀后追加不同尾提示，命中同一 Prefix Cache；
        /// 且各自使用独立 API 客户端，避免并发争用 LastUsage / LastSentMessages / 本地 PrefixCache。
        /// 任一子任务失败/超时均静默降级，不影响另一路，也不阻塞轮次收尾。
        /// </para>
        /// </summary>
        /// <param name="agent">本轮 Agent 实例（用于类型判定与无法隔离时的回退通道）。</param>
        /// <param name="manager">该会话的上下文管理器；为 null 时直接返回。</param>
        /// <param name="turnIndex">本轮轮次序号（1-based）。</param>
        /// <param name="allowMemoryExtraction">
        /// 是否允许自动记忆提取；调用方以 parallelMemoryExtractionStarted 判定，
        /// 避免与 Handoff 路径的并行记忆提取重复触发。
        /// </param>
        private void ScheduleTurnEndSubTasks(
            BaseAgent? agent,
            ConversationContextManager? manager,
            int turnIndex,
            bool allowMemoryExtraction)
        {
            try
            {
                if (agent == null || manager == null || turnIndex <= 0) return;

                // ── 判定两路子任务是否需要执行（全部在调用线程完成，避免后台线程读 _entries 竞态）──
                //     ShowContinueOn 只表示等待用户点击执行，当前规划/调整阶段已经完整结束，
                //     必须先折叠，否则外层 Ask 的查询过程会一直原样带入后续 Edit 请求。
                //     Plan 最终输出通过 PreserveOnFold 保留，后续点击执行的增量折叠不会隐藏它；
                //     待折轮次取「全部仍含工具循环的轮次」而不只当前 turnIndex：
                //     用户在任务执行中追加引导会开启新轮次，旧轮次若只按当前轮折叠就会永久残留整段工具记录。
                //     用户关闭「启用轮次工具折叠」时保留完整工具/思考历史，不创建折叠子任务。
                bool enableTurnFold =
                    _options?.EnableTurnFold ?? true;
                var foldTargets = new List<(int TurnIndex, string Transcript)>();
                if (enableTurnFold)
                {
                    foreach (int pendingTurn in manager.GetTurnIndexesPendingFold())
                    {
                        string transcript = BuildTurnToolLoopTranscript(manager, pendingTurn);
                        if (!string.IsNullOrWhiteSpace(transcript))
                            foldTargets.Add((pendingTurn, transcript));
                    }
                }
                bool runFold = foldTargets.Count > 0;

                // 记忆提取守卫：Plan 不提取、无记忆服务不提取、纯图片轮次/无回答内容不提取
                bool runMemory = allowMemoryExtraction
                    && ShouldRunAutoMemoryExtraction(agent.Definition.Type)
                    && _memoryService != null
                    && HasAutoMemoryRecordCandidate();

                if (!runFold && !runMemory) return;

                // ── 共享上下文前缀：只构建一次，两路各自 clone 后追加不同尾提示 ──
                var sharedPrefix = manager.BuildSubTaskSharedPrefix();
                if (sharedPrefix == null || sharedPrefix.Count == 0) return;

                // ── 每轮各建一份子任务消息：把该轮自己的工具记录附到 user 提示之后 ──
                //     当前提示词只认「最新一条[本轮用户需求]到对话末尾」，被引导打断的旧轮次
                //     必须显式带上自己的记录，否则模型只会重复总结最后一轮（总结串台）。
                var foldJobs = new List<(int TurnIndex, List<ChatApiMessage> Messages)>();
                foreach (var target in foldTargets)
                {
                    string foldUserPrompt = AiPrompts.TurnToolLoopSummaryUserPrompt
                        + "\n\n本次只整理第 " + target.TurnIndex + " 轮（该轮可能被用户中途引导打断过），不要整理其它轮次。\n"
                        + "该轮工具交互记录如下：\n"
                        + target.Transcript;
                    foldJobs.Add((target.TurnIndex, manager.BuildSubTaskMessagesFromPrefix(
                        sharedPrefix, foldUserPrompt, AiPrompts.TurnToolLoopSummarySystemPrompt)));
                }
                var memoryMessages = runMemory
                    ? manager.BuildSubTaskMessagesFromPrefix(
                        sharedPrefix, AiPrompts.MemoryAutoRecordUserPrompt, AiPrompts.MemoryAutoRecordSystemPrompt)
                    : null;

                // 在调用线程捕获记忆归属信息，避免后台线程读取易变字段
                var memoryService = _memoryService;
                string? sessionId = _activeSession?.Id;
                string? solutionPath = _solutionPath;

                // ── 为每一路创建独立 API 客户端：并发调用不共用同一 provider 实例 ──
                var foldApi = runFold ? CreateIsolatedSubTaskApiService() : null;
                var memoryApi = runMemory ? CreateIsolatedSubTaskApiService() : null;

                // 任一路无法建立隔离客户端时，退回「同一后台任务内串行执行」：
                // 避免两路并发共用同一个 provider 争用状态（仅在缺少配置/API Key 时发生）
                if ((runFold && foldApi == null) || (runMemory && memoryApi == null))
                {
                    foldApi?.Dispose();
                    memoryApi?.Dispose();
                    _ = Task.Run(async () =>
                    {
                        // 多轮折叠串行执行：FoldTurnToolLoop 走压缩闸门互斥，避免并发写历史
                        foreach (var job in foldJobs)
                            await RunTurnFoldSubTaskAsync(agent, job.Messages, manager, job.TurnIndex).ConfigureAwait(false);
                        if (runMemory && memoryMessages != null)
                            await RunMemoryExtractionSubTaskAsync(agent, memoryMessages, memoryService, sessionId, solutionPath).ConfigureAwait(false);
                    });
                    return;
                }

                // ── 并发发起：两路各自用独立客户端，互不阻塞 ──
                if (runFold && foldApi != null && foldJobs.Count > 0)
                {
                    var foldAgent = CreateIsolatedSubTaskAgent(foldApi, memoryService);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            // 多轮折叠串行执行：共用同一隔离客户端，避免并发写历史争夺压缩闸门
                            foreach (var job in foldJobs)
                                await RunTurnFoldSubTaskAsync(foldAgent, job.Messages, manager, job.TurnIndex).ConfigureAwait(false);
                        }
                        finally
                        {
                            foldApi.Dispose();
                        }
                    });
                }

                if (runMemory && memoryApi != null && memoryMessages != null)
                {
                    var memoryAgent = CreateIsolatedSubTaskAgent(memoryApi, memoryService);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await RunMemoryExtractionSubTaskAsync(memoryAgent, memoryMessages, memoryService, sessionId, solutionPath).ConfigureAwait(false);
                        }
                        finally
                        {
                            memoryApi.Dispose();
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[SubTask] 调度轮次收尾子任务失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 执行内部会话记录整理（TurnFold）子任务：调用总结模型，成功后回到主线程折叠本轮工具循环。
        /// </summary>
        /// <param name="foldAgent">提供 LLM 通道的 Agent（隔离或回退主通道）。</param>
        /// <param name="messages">预构建的子任务消息（共享前缀 + TurnFold 尾提示）。</param>
        /// <param name="manager">该会话的上下文管理器。</param>
        /// <param name="turnIndex">本轮轮次序号（1-based）。</param>
        private async Task RunTurnFoldSubTaskAsync(
            BaseAgent foldAgent,
            List<ChatApiMessage> messages,
            ConversationContextManager manager,
            int turnIndex)
        {
            try
            {
                if (foldAgent == null || messages == null || messages.Count == 0) return;

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                string? summary = await CallTurnToolLoopSummaryAsync(foldAgent, messages, cts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(summary)) return; // 失败降级：不折叠

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (!manager.FoldTurnToolLoop(turnIndex, summary)) return;

                // 折叠后立即更新会话快照并后台落盘；仅当 manager 仍是当前会话的上下文管理器时保存
                if (ReferenceEquals(_contextManager, manager))
                    SaveCurrentSession();
            }
            catch (Exception ex)
            {
                // 任何异常都只放弃折叠，保留完整工具记录（退化为不折叠）
                Logger.Warn($"[TurnFold] 轮次工具循环折叠异常（保留完整工具记录）: {ex.Message}");
            }
        }

        /// <summary>
        /// 执行自动记忆提取子任务：调用判定模型并解析执行记忆操作指令。
        /// </summary>
        /// <param name="memoryAgent">提供 LLM 通道的 Agent（隔离或回退主通道）。</param>
        /// <param name="messages">预构建的子任务消息（共享前缀 + 记忆提取尾提示）。</param>
        /// <param name="memoryService">持久化记忆服务；为 null 时直接返回。</param>
        /// <param name="sessionId">当前会话 Id（记忆归属）。</param>
        /// <param name="solutionPath">当前解决方案路径（记忆归属）。</param>
        private async Task RunMemoryExtractionSubTaskAsync(
            BaseAgent memoryAgent,
            List<ChatApiMessage> messages,
            IMemoryService? memoryService,
            string? sessionId,
            string? solutionPath)
        {
            try
            {
                if (memoryAgent == null || messages == null || messages.Count == 0) return;
                if (memoryService == null) return;

                string rawResponse = await memoryAgent.CallAiWithReadOnlyToolLoopAsync(
                    messages,
                    CancellationToken.None,
                    reminderAfterFirstToolRound: LocalizationService.Instance["agent.memoryAutoRecordNoMoreToolsAfterToolRound"],
                    persistToHistory: false).ConfigureAwait(false);

                await ProcessMemoryDecisionAsync(rawResponse, memoryService, sessionId, solutionPath).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Memory] 自动记忆提取异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 判定本轮是否存在可提取记忆的问答内容：最近一条 user 与当前回答正文均非空。
        /// <para>纯图片/附件轮次的 user 消息 Content 为空，此时跳过，避免无意义 AI 调用。</para>
        /// </summary>
        /// <returns>两段正文均非空时返回 true；否则返回 false。</returns>
        private bool HasAutoMemoryRecordCandidate()
        {
            lock (_lock)
            {
                string? lastAssistantMsg = null;
                string? lastUserMsg = null;

                if (_agentStreamingMsgIndex >= 0 && _agentStreamingMsgIndex < _messages.Count)
                    lastAssistantMsg = _messages[_agentStreamingMsgIndex].Content;

                // 向前查找最近的用户消息：只按 Role 判断、找到即停。
                // 纯图片/附件轮次的 user 消息 Content 为空，若按非空过滤会跳到更早的旧消息，
                // 造成「旧问题 + 新回答」错配记录，故不能用 Content 非空作为继续条件。
                for (int i = _agentStreamingMsgIndex - 1; i >= 0; i--)
                {
                    if (_messages[i].Role == "user")
                    {
                        lastUserMsg = _messages[i].Content;
                        break;
                    }
                }

                return !string.IsNullOrEmpty(lastUserMsg) && !string.IsNullOrEmpty(lastAssistantMsg);
            }
        }

        /// <summary>
        /// 为并发子任务创建独立 Agent：绑定传入的隔离 API 客户端，并配置与主流程一致的只读工具集。
        /// </summary>
        /// <param name="api">隔离的 API 客户端（由调用方负责释放）。</param>
        /// <param name="memoryService">记忆服务；两路子任务均保持与主流程一致的注入。</param>
        /// <returns>配置好的 AskAgent 实例。</returns>
        private AskAgent CreateIsolatedSubTaskAgent(DeepSeekProvider api, IMemoryService? memoryService)
        {
            return new AskAgent(api)
            {
                BuiltInTools = _builtInToolService,
                McpManager = _mcpManager,
                MemoryService = memoryService,
                Context = new AgentContext
                {
                    SolutionPath = _solutionPath,
                    CancellationToken = CancellationToken.None,
                },
            };
        }

        /// <summary>
        /// 基于总结 Handoff 的同一份 ForwardedMessages 前缀并行执行记忆提取。
        /// 结构：源历史 → assistant 最终回答 → user 记忆指令 → system 记忆助手。
        /// </summary>
        private bool TryStartParallelMemoryExtraction(AgentHandoff summaryHandoff, AgentResult sourceResult)
        {
            if (!ShouldRunAutoMemoryExtraction(
                    summaryHandoff.SourceAgent ?? _activeAgent?.Definition.Type))
            {
                return false;
            }

            if (!summaryHandoff.IsSummaryOnly
                || _memoryService == null
                || summaryHandoff.ForwardedMessages is not { Count: > 0 })
            {
                return false;
            }

            var messages = BuildMemoryExtractionMessages(summaryHandoff, sourceResult);
            if (messages.Count == 0)
                return false;

            var memoryService = _memoryService;
            var memoryApi = CreateIsolatedSubTaskApiService();
            if (memoryApi == null)
            {
                Logger.Warn("[Memory] 并行记忆提取跳过：无法创建独立 API 服务");
                return false;
            }

            var builtInTools = _builtInToolService;
            var mcpManager = _mcpManager;
            string? sessionId = _activeSession?.Id;
            string? solutionPath = _solutionPath;

            _ = Task.Run(async () =>
            {
                try
                {
                    using (memoryApi)
                    {
                        var memoryAgent = new AskAgent(memoryApi)
                        {
                            BuiltInTools = builtInTools,
                            McpManager = mcpManager,
                            MemoryService = memoryService,
                            Context = new AgentContext
                            {
                                SolutionPath = solutionPath,
                                CancellationToken = CancellationToken.None,
                            },
                        };

                        string rawResponse = await memoryAgent.CallAiWithReadOnlyToolLoopAsync(
                            messages,
                            CancellationToken.None,
                            reminderAfterFirstToolRound: LocalizationService.Instance["agent.memoryAutoRecordNoMoreToolsAfterToolRound"],
                            persistToHistory: false);

                        await ProcessMemoryDecisionAsync(rawResponse, memoryService, sessionId, solutionPath);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[Memory] 并行记忆提取异常: {ex.Message}");
                }
            });

            return true;
        }

        /// <summary>
        /// 判断某种 Agent 完成后是否允许执行自动记忆提取。
        /// Plan 的产物是待执行计划而非对话结论，不进入记忆提取链路。
        /// </summary>
        /// <param name="agentType">完成本轮工作的 Agent 类型；空值按允许处理。</param>
        /// <returns>允许自动提取时返回 true；Plan 返回 false。</returns>
        internal static bool ShouldRunAutoMemoryExtraction(AgentType? agentType)
            => agentType != AgentType.Plan;

        /// <summary>
        /// 使用总结 Handoff 的精确前缀构建记忆提取消息，确保复用相同缓存前缀。
        /// </summary>
        internal static List<ChatApiMessage> BuildMemoryExtractionMessages(
            AgentHandoff summaryHandoff,
            AgentResult sourceResult)
        {
            var messages = summaryHandoff.ForwardedMessages == null
                ? new List<ChatApiMessage>()
                : ChatMessageCloner.CloneAll(summaryHandoff.ForwardedMessages).ToList();

            BaseAgent.EnsureCompletedAssistantInHandoffPrefix(messages, sourceResult);
            if (messages.Count > 0
                && string.Equals(messages[messages.Count - 1].Role, "system", StringComparison.Ordinal))
            {
                messages.RemoveAt(messages.Count - 1);
            }

            messages.Add(new ChatApiMessage
            {
                Role = "user",
                Content = AiPrompts.MemoryAutoRecordUserPrompt,
            });
            messages.Add(new ChatApiMessage
            {
                Role = "system",
                Content = AiPrompts.MemoryAutoRecordSystemPrompt,
            });
            return messages;
        }

        /// <summary>
        /// 为并发子任务创建独立 API 客户端，避免与主请求或其他子任务竞争 LastUsage / LastSentMessages。
        /// </summary>
        /// <returns>新建的独立客户端；缺少配置或 API Key 时返回 null。</returns>
        private DeepSeekProvider? CreateIsolatedSubTaskApiService()
        {
            if (_options == null)
                return null;

            var config = DeepSeekEndpointResolver.Resolve(_options);
            if (string.IsNullOrWhiteSpace(config.ApiKey))
                return null;

            var api = new DeepSeekProvider(
                config.ApiKey,
                config.Model,
                baseUrl: config.BaseUrl,
                isVision: config.IsVision,
                isCustom: config.IsCustom);
            api.ConfigureThinking(_options.IsThinkingEnabled, _options.ReasoningEffort);
            api.PrefixCache = new PrefixCacheManager();
            return api;
        }

        /// <summary>
        /// 解析并执行记忆管理助手的 JSON 结果。
        /// </summary>
        private async Task ProcessMemoryDecisionAsync(
            string? rawResponse,
            IMemoryService memoryService,
            string? sessionId,
            string? solutionPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(rawResponse))
                {
                    Logger.Info("[Memory] 自动记忆判断：AI 无响应，跳过");
                    return;
                }

                // ── 解析 JSON（DeepSeek JSON Output 模式下仍可能包裹 markdown 或前缀文本）──
                // 先按协议要求解析数组；模型可能偶发返回单对象 {…}，
                // 需兼容包装为单元素数组，否则会被误判为"无需记录"而静默丢失用户偏好数据。
                string json = ExtractJsonArray(rawResponse);
                if (string.IsNullOrWhiteSpace(json)
                    && TryWrapSingleMemoryObjectAsArray(rawResponse, out var wrappedJson))
                {
                    json = wrappedJson;
                }
                if (string.IsNullOrWhiteSpace(json))
                {
                    // 格式异常（既非数组也非对象）意味着可能丢数据，升级 Warn 以便追踪模型输出问题
                    Logger.Warn($"[Memory] 自动记忆判断：响应格式异常无法解析（可能丢数据），原文: {rawResponse.Truncate(200)}");
                    return;
                }

                if (json == "[]")
                {
                    Logger.Info("[Memory] 自动记忆判断：无需记录");
                    return;
                }

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    Logger.Warn($"[Memory] 自动记忆判断：AI 返回了非数组格式: {json.Truncate(200)}");
                    return;
                }


                int recordedCount = 0;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    try
                    {
                        string? scopeStr = item.TryGetProperty("scope", out var s) ? s.GetString() : null;
                        string? path = item.TryGetProperty("path", out var p) ? p.GetString() : null;
                        string? content = item.TryGetProperty("content", out var c) ? c.GetString() : null;

                        if (string.IsNullOrWhiteSpace(scopeStr) || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(content))
                            continue;

                        var scope = scopeStr.ToLowerInvariant() switch
                        {
                            "session" => MemoryScope.Session,
                            "repo" => MemoryScope.Repo,
                            _ => MemoryScope.User,
                        };

                        // 确保路径以 .md 结尾
                        if (!path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                            path += ".md";

                        // 构建完整日志路径
                        string scopeLabel = scope switch
                        {
                            MemoryScope.Session => "/memories/session/",
                            MemoryScope.Repo => "/memories/repo/",
                            _ => "/memories/",
                        };
                        string fullPath = scopeLabel + path.TrimStart('/');

                        // 检查是否已有同名文件，避免重复记录完全重复的内容
                        string? existingContent = null;
                        try
                        {
                            var viewResult = await memoryService.ViewAsync(scope, path, sessionId, solutionPath);
                            existingContent = viewResult?.Content;
                        }
                        catch
                        {
                            // 文件不存在或读取失败，视为无已有内容
                        }

                        if (!string.IsNullOrWhiteSpace(existingContent))
                        {
                            if (existingContent.Contains(content.Trim()))
                            {
                                Logger.Info($"[Memory] 跳过重复内容: {fullPath}");
                                continue;
                            }

                            // ── 追加到已有文件末尾 ──
                            await memoryService.InsertAsync(scope, path, int.MaxValue, "\n\n" + content.Trim(), sessionId, solutionPath);
                        }
                        else
                        {
                            // ── 创建新文件 ──
                            await memoryService.CreateAsync(scope, path, content, sessionId, solutionPath);
                        }

                        recordedCount++;
                        Logger.Info($"[Memory] 自动记录: {fullPath} ({content.Length} 字符)");
                    }
                    catch (Exception itemEx)
                    {
                        Logger.Warn($"[Memory] 单条记忆记录失败: {itemEx.Message}");
                    }
                }

                if (recordedCount > 0)
                    Logger.Info($"[Memory] 自动记忆记录完成: 共 {recordedCount} 条");
            }
            catch (JsonException jex)
            {
                Logger.Warn($"[Memory] 自动记忆判断 JSON 解析失败: {jex.Message}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Memory] 自动记忆判断异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 将 Agent 的最终响应消息同步到对话树和上下文管理器。
        /// 修复 Agent 执行后上下文丢失的问题：此前 Agent 响应仅写入 _messages 列表，
        /// 导致树结构缺少该节点、apiHistory 不完整，重新加载会话后上下文断裂。
        /// </summary>
        private async Task SyncAgentResponseToTreeAndContextAsync()
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                lock (_lock)
                {
                    int streamingIndex = ResolveAgentStreamingIndex();
                    if (streamingIndex < 0)
                    {
                        Logger.Warn($"[Agent→Tree] 流式气泡锚点已失效（_messages.Count={_messages.Count}），" +
                            "本轮最终答复未写回树/上下文");
                        return;
                    }

                    var agentResponseMsg = _messages[streamingIndex];

                    // 确保消息状态正确
                    agentResponseMsg.IsStreaming = false;
                    agentResponseMsg.IsRendered = true;

                    // ── 添加到对话树（如果尚未在树中）──
                    if (_tree != null && string.IsNullOrEmpty(agentResponseMsg.NodeId))
                    {
                        _tree.AddChildMessage(agentResponseMsg);
                        Logger.Info($"[Agent→Tree] Agent 响应已添加到树 (nodeId={agentResponseMsg.NodeId}, role={agentResponseMsg.Role})");
                    }
                    else if (_tree == null)
                    {
                        Logger.Warn("[Agent→Tree] _tree 为 null，无法将 Agent 响应添加到树");
                    }
                    else if (!string.IsNullOrEmpty(agentResponseMsg.NodeId))
                    {
                        Logger.Info($"[Agent→Tree] Agent 响应已在树中 (nodeId={agentResponseMsg.NodeId})，跳过重复添加");
                    }

                    // ── 添加到上下文管理器（供后续 API 调用使用）──
                    // Agent 工具循环已经按每次 API 响应把各自的 reasoning_content
                    // 写入 ContextManager。这里只补 UI 气泡正文；气泡上的 ReasoningContent
                    // 是跨工具轮次/Handoff 聚合后的展示值，不能再写回 API 历史。
                    string content = agentResponseMsg.Content ?? string.Empty;
                    string reasoning = agentResponseMsg.ReasoningContent;
                    if (!string.IsNullOrWhiteSpace(content) || !string.IsNullOrWhiteSpace(reasoning))
                    {
                        // Plan→Edit 需要用户点击“开始执行”：先标记 Plan 最终计划为阶段输出。
                        // 本回合立即折叠时它作为最后 assistant 保留；点击后 Edit 增量折叠同一轮，
                        // 该标记保证 Plan 最终输出不会被当作中间工具过程隐藏。
                        bool preservePlanOutput =
                            _activeAgent?.Definition.Type == AgentType.Plan
                            && _pendingHandoff?.ShowContinueOn == true
                            && _pendingHandoff.TargetAgent == AgentType.Edit;
                        _contextManager.AddAssistantMessage(
                            string.IsNullOrWhiteSpace(content) ? null : content,
                            reasoningContent: null,
                            toolCalls: null,
                            preserveOnFold: preservePlanOutput);
                        Logger.Info($"[Agent→Context] Agent 响应已添加到上下文 " +
                            $"(contentLen={content.Length}, displayReasoningChars={reasoning?.Length ?? 0}, " +
                            $"apiReasoningWritten=false, preserveOnFold={preservePlanOutput})");
                    }
                }

                // 最终回复已写回树与上下文；持久化统一由紧随其后的
                // CompleteActiveRunMarker 在清除执行中标记时提交，避免重复序列化整份会话。
            }
            catch (Exception ex)
            {
                Logger.Error($"[Agent] 同步响应到树/上下文失败: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 引导消息进入当前 Agent 循环时，结束当前助手输出气泡，
        /// 插入引导问题气泡，并把后续流式输出切换到新的助手气泡。
        /// </summary>
        private async Task BeginGuidanceTurnAsync(
            PendingAppendMessage item,
            AgentStreamingTarget streamingTarget)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            int previousIndex;
            int userIndex;
            int assistantIndex;
            string previousContent;
            string previousReasoning;
            ChatMessage assistantMessage;

            // ── 附件回显：为引导 user 气泡准备附件引用与图片缩略图 ──
            var guidanceAttachedPaths = item.AttachedFilePaths;
            List<string> guidanceAttachedFileNames = new();
            List<FileParseResult> guidanceAttachedFiles = new();
            List<string> guidanceImageDataUris = new();
            List<string> guidanceImageFileNames = new();
            List<string> guidanceImagePaths = new();
            List<string> guidancePdfPaths = new();
            List<string> guidancePresentationPaths = new();
            if (guidanceAttachedPaths.Count > 0)
            {
                guidanceAttachedFileNames = guidanceAttachedPaths
                    .Select(path => Path.GetFileName(path))
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Cast<string>()
                    .ToList();
                // 附件正文由模型按需 read_file 读取，这里只为气泡回显建立路径引用
                guidanceAttachedFiles = FileParserService.CreateFileReferences(guidanceAttachedPaths);

                // 缩略图需要解码 + 重编码，下沉线程池避免卡 UI（与普通发送路径一致）
                var imageCandidates = guidanceAttachedPaths.Where(OcrService.IsImageFile).ToList();
                var thumbnailResults = await Task.Run(() => imageCandidates
                    .Select(path => (Path: path, DataUri: CreateImageThumbnailDataUri(path)))
                    .ToList());
                foreach (var (imagePath, dataUri) in thumbnailResults)
                {
                    if (string.IsNullOrWhiteSpace(dataUri))
                    {
                        Logger.Warn($"[AppendMessage] 引导消息图片缩略图生成失败，跳过: {Path.GetFileName(imagePath)}");
                        continue;
                    }
                    guidanceImageDataUris.Add(dataUri!);
                    guidanceImageFileNames.Add(Path.GetFileName(imagePath));
                    guidanceImagePaths.Add(imagePath);
                }

                guidancePdfPaths = guidanceAttachedPaths.Where(IsPdfFile).ToList();
                guidancePresentationPaths = guidanceAttachedPaths
                    .Where(PresentationRenderService.IsPresentationFile)
                    .ToList();
            }

            lock (_lock)
            {
                previousIndex = streamingTarget.MessageIndex;
                if (previousIndex < 0 || previousIndex >= _messages.Count)
                {
                    // 消息列表可能已被整体替换（加载会话/解决方案重载），捕获的下标随之失效：
                    // 回退到当前流式锚点，仍定位不到就安全放弃这次引导轮，避免改错消息。
                    previousIndex = ResolveAgentStreamingIndex();
                    if (previousIndex < 0) return;
                    streamingTarget.MessageIndex = previousIndex;
                }

                var previousMessage = _messages[previousIndex];
                previousContent = _streamingContent.ToString().Trim();
                // 不裁剪：下面会写入 previousMessage（ConversationTree 活引用），需完整回传。
                previousReasoning = _streamingReasoning.ToString();

                previousMessage.Content = previousContent;
                previousMessage.ReasoningContent = previousReasoning;
                previousMessage.TimelineContent = _agentTimelineContent.ToString().Trim();
                previousMessage.IsStreaming = false;
                previousMessage.IsRendered = true;

                // ── 同轮补充指令（guidance）：上一气泡在此就地定稿，
                //    与 FinalizeAgentMessage 用同一判定（本轮是否产生过过程），
                //    不能用「AgentType != Ask」——Handoff 链末尾由 Ask 收尾会误判 ──
                TagMessageForWebView(previousMessage,
                    isProcess: previousMessage.TimelineContent.Length > 0
                        && _currentAgentTurnProducedProcess);

                if (_tree != null && string.IsNullOrEmpty(previousMessage.NodeId))
                    _tree.AddChildMessage(previousMessage);

                var userMessage = new ChatMessage
                {
                    Role = "user",
                    Content = item.Text,
                    AttachedFileNames = guidanceAttachedFileNames,
                    AttachedFiles = guidanceAttachedFiles,
                    AttachedImageDataUris = guidanceImageDataUris,
                    AttachedImageFileNames = guidanceImageFileNames,
                    AttachedImagePaths = guidanceImagePaths,
                    AttachedPdfPaths = guidancePdfPaths,
                    AttachedPresentationPaths = guidancePresentationPaths,
                    Timestamp = DateTime.Now,
                    AgentType = previousMessage.AgentType,
                };
                if (_tree != null)
                    _tree.AddChildMessage(userMessage);
                _messages.Add(userMessage);
                userIndex = _messages.Count - 1;

                assistantMessage = new ChatMessage
                {
                    Role = "assistant",
                    Content = LocalizationService.Instance["agent.status.analyzing"],
                    ReasoningContent = string.Empty,
                    Timestamp = DateTime.Now,
                    IsStreaming = true,
                    IsRendered = false,
                    AgentType = previousMessage.AgentType,
                };
                _messages.Add(assistantMessage);
                assistantIndex = _messages.Count - 1;

                _agentStreamingMsgIndex = assistantIndex;
                _agentStreamingMessage = assistantMessage;
                _agentStreamingTurnId = assistantMessage.TurnId;
                _currentStreamingMsgIndex = assistantIndex;
                streamingTarget.MessageIndex = assistantIndex;
                streamingTarget.TurnId = assistantMessage.TurnId;

                _agentTimelineContent.Clear();
                _streamingContent.Clear();
                _streamingReasoning.Clear();
                _pendingContentDelta.Clear();
                _pendingReasoningDelta.Clear();
                _reasoningFlushedLength = 0;
                _agentTurnToolCallCount = 0;
            }

            PostStreamEnd(previousIndex, previousContent, previousReasoning);
            _messagesHtml.Append(ChatHtmlService.BuildUserMessageHtml(
                item.Text,
                guidanceAttachedFiles,
                userIndex,
                guidanceImageDataUris,
                guidanceImageFileNames,
                guidanceImagePaths));
            _messagesHtml.Append(ChatHtmlService.BuildAssistantMessageHtml(
                assistantMessage,
                assistantIndex));
            RefreshAppendQueuePanel();
            UpdateBrowser();
        }

        /// <summary>
        /// Agent 步骤状态变更回调：更新 WebView 中的步骤进度。
        /// 仅更新已存在的计划面板（由 RunAgentWorkflowAsync / ExecuteAgentHandoffAsync 创建）。
        /// 无 Plan 路由的独立 Edit 不创建下方面板，只输出步骤状态到思考气泡。
        /// </summary>
        private void OnAgentPlanUpdated(AgentTaskPlan plan)
        {
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (ChatWebView.CoreWebView2 == null) return;

                try
                {
                    // ── 先落模型、后刷 DOM ──
                    // 进度必须先进数据模型（消息 PlanJson）：切走期间 DOM 不可用，
                    // 若只刷页面，切回/重启后没有任何数据可供重建任务面板，进度会整体丢失。
                    var run = GetRunBySessionId(_activeSession?.Id) ?? GetAnyActiveRun();
                    if (run != null)
                    {
                        run.ActivePlan = plan;
                        PersistRunPlanSnapshot(run, plan);

                        // 后台任务（run 属于其它会话）不得改写当前页面：只更新模型后退出。
                        if (!IsRunBelongsToActiveSession(run))
                        {
                            run.NeedsUiSync = true;
                            return;
                        }
                    }

                    string pid = plan.PlanId;

                    // ── 任务面板渲染入口 ──
                    // 有来源的计划（PlanAgent 产出、或 handoff 携带多步的轻量 Edit 计划）照旧渲染；
                    // 单步 Edit 计划由 CreateSingleStepPlan 构建、Source 为 None，但代码变更类任务
                    // 同样需要让用户看到当前步进度，故按 Intent 一并纳入。
                    // 只放开实时渲染：持久化重建（RebuildPersistedTaskPanelsAsync :2421）仍只认非 None
                    // 来源，否则重启后每条历史单步消息都会重建面板、互相覆盖只剩最后一个。
                    // 只读执行类单步任务 Intent 为 QandA，不在此列，保持无面板。
                    if (plan.Source != PlanSource.None || plan.Intent == AgentIntent.CodeChange)
                    {
                        bool shouldCreate;
                        lock (_lock)
                        {
                            shouldCreate = _createdPlanIds.Add(pid);

                            // 结构变更（增删步骤）后计划与 DOM 节点数不一致，增量 JS 补不出新节点，
                            // 必须整块重建；CreateJs 对已存在面板是幂等覆盖，可安全重复调用。
                            // 判定依据是修订号是否落后，而不是「读后清零的布尔标志」：
                            // 清零会覆盖渲染期间新产生的结构变更，之后只走增量而彻底不更新。
                            if (!_renderedPlanRevisions.TryGetValue(pid, out int renderedRevision)
                                || renderedRevision != plan.StructureRevision)
                            {
                                shouldCreate = true;
                            }
                        }

                        if (shouldCreate)
                        {
                            string createJs = ChatHtmlService.BuildAgentTaskPanelCreateJs(plan);
                            await ChatWebView.CoreWebView2.ExecuteScriptAsync(createJs);
                            Logger.Info($"[Agent] 任务面板已创建: PlanId={pid}, Source={plan.Source}, Steps={plan.Steps.Count}");
                        }
                        else
                        {
                            string updateJs = ChatHtmlService.BuildAgentTaskPanelUpdateJs(plan);
                            await ChatWebView.CoreWebView2.ExecuteScriptAsync(updateJs);
                        }

                        // CreateJs 会移除其它 PlanId 的任务面板（避免面板堆积），因此「已创建」
                        // 与「已渲染修订号」两份记录必须同步裁剪到只剩当前计划：
                        // 否则被移除面板的 PlanId 仍在集合里，后续通知只走增量更新，
                        // 而节点早已不在 DOM，面板从此永久不再出现。
                        lock (_lock)
                        {
                            if (shouldCreate)
                            {
                                _createdPlanIds.Clear();
                                _renderedPlanRevisions.Clear();
                                _createdPlanIds.Add(pid);
                            }
                            _renderedPlanRevisions[pid] = plan.StructureRevision;
                        }
                    }

                    // ── 输出步骤状态变更到思考气泡 ──
                    // Index 与列表位置在运行时增删后可能脱钩：优先按执行中状态定位，
                    // 退回按 Index 精确匹配，避免取错步骤导致思考气泡输出别人的标题。
                    var currentStep = plan.Steps.FirstOrDefault(s => s.Status == AgentStepStatus.InProgress)
                        ?? plan.Steps.FirstOrDefault(s => s.Index == plan.CurrentStepIndex);

                    if (currentStep != null)
                    {
                        var step = currentStep;
                        string statusKey = $"{step.Index}:{step.Status}";
                        if (step.Index != _lastReportedStepIndex || statusKey != _lastReportedStepStatus)
                        {
                            _lastReportedStepIndex = step.Index;
                            _lastReportedStepStatus = statusKey;
                            if (step.Status == AgentStepStatus.Completed)
                                AppendAgentThinking(string.Format(LocalizationService.Instance["agent.step.completedWithTitle"], step.Index, step.Title));
                            else if (step.Status == AgentStepStatus.Failed)
                                AppendAgentThinking(string.Format(LocalizationService.Instance["agent.step.failedWithTitle"], step.Index, step.ResultSummary ?? step.Title));
                            else if (step.Status == AgentStepStatus.InProgress)
                                AppendAgentThinking(string.Format(LocalizationService.Instance["agent.step.inProgressWithTitle"], step.Index, step.Title));
                        }
                    }

                    StatusLabel.Text = string.Format(LocalizationService.Instance["status.agentStepProgress"], plan.CurrentStepIndex, plan.Steps.Count);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[Agent] UI 更新失败: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// 把最新计划序列化写入运行态所属消息的 <c>PlanJson</c>，并按内容变化节流。
        /// <para>
        /// 为什么必须写模型：切走会话后页面不可用，进度若只刷 DOM，切回/重启时
        /// <see cref="RebuildPersistedTaskPanelsAsync"/> 没有 PlanJson 可读，任务面板会整体丢失。
        /// </para>
        /// <para>
        /// 为什么节流：进度事件可能每秒触发多次，每次都序列化整份计划会明显拖慢执行；
        /// 计划内容未变时跳过写入即可，面板更新仍走 DOM 增量。
        /// </para>
        /// </summary>
        /// <param name="run">目标运行态，为 null 时直接返回。</param>
        /// <param name="plan">最新计划对象，为 null 时直接返回。</param>
        private void PersistRunPlanSnapshot(AgentRun run, AgentTaskPlan plan)
        {
            if (run == null || plan == null) return;

            string json;
            try
            {
                json = JsonSerializer.Serialize(plan, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                });
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Agent] 计划序列化失败，本次不落模型: {ex.Message}");
                return;
            }

            if (string.Equals(json, run.LastPersistedPlanSnapshot, StringComparison.Ordinal))
                return;

            run.LastPersistedPlanSnapshot = json;
            lock (_lock)
            {
                run.AssistantMessage.PlanJson = json;
            }
        }

        /// <summary>
        /// 从活跃会话恢复累计 Cache 统计到 ApiService。
        /// 重启 VS 后保留之前的命中率数据。
        /// </summary>
        private void RestoreCacheStatsFromSession()
        {
            if (_activeSession == null) return;

            try
            {
                OcrService.RestoreOfficialOcrStats(_activeSession.CumulativeOfficialOcrPageCount);
                Logger.Info($"[OCR] 从会话恢复官方 OCR 成功页数: {_activeSession.CumulativeOfficialOcrPageCount}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[OCR] 恢复官方 OCR 计费统计失败: {ex.Message}");
            }

            if (_apiService == null) return;

            try
            {
                _apiService.RestoreAccumulatedStats(
                    _activeSession.CumulativeCacheHitTokens,
                    _activeSession.CumulativeCacheMissTokens,
                    _activeSession.CumulativePromptTokens,
                    _activeSession.CumulativeCompletionTokens,
                    _activeSession.CumulativeCostYuan,
                    _activeSession.CumulativeCostUsd);
                Logger.Info($"[Cache] 从会话恢复累计统计: hit={_activeSession.CumulativeCacheHitTokens}, miss={_activeSession.CumulativeCacheMissTokens}, cost=¥{_activeSession.CumulativeCostYuan:F4}/${_activeSession.CumulativeCostUsd:F4}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Cache] 恢复统计失败: {ex.Message}");
            }

            // ── 恢复官方 Search / Fetch 调用次数（与 token 统计同一时机）──
            try
            {
                _webSearchService?.RestoreOfficialToolStats(
                    _activeSession.CumulativeOfficialSearchCount,
                    _activeSession.CumulativeOfficialFetchCount);
                Logger.Info($"[Search] 从会话恢复官方工具调用次数: search={_activeSession.CumulativeOfficialSearchCount}, fetch={_activeSession.CumulativeOfficialFetchCount}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Search] 恢复官方工具调用次数失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 重启后遍历消息中的持久化计划 JSON，重建任务面板。
        /// 已完成的计划渲染为完成状态面板。
        /// 同时重建待处理的 Handoff 按钮（如 Plan→Edit 的"开始执行"按钮）。
        /// </summary>
        private async Task RebuildPersistedTaskPanelsAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (ChatWebView.CoreWebView2 == null) return;

            try
            {
                var opts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

                // ── 页面重灌自愈：丢弃与实际 DOM 不一致的去重记录 ──
                // _createdPlanIds 只反映 C# 侧的「已创建过」，无法感知页面是否被重新导航过。
                // 若页面里一个任务面板都没有、集合却非空，说明某条重灌路径漏清了集合
                // （历史上主题切换、会话切换、控件重建都各自补过清理，容易再次遗漏）。
                // 此时必须丢弃集合，否则面板会永久不再重建。
                // 该 await 必须在 lock 之外执行：锁内禁止异步让出。
                int stalePlanIdCount;
                lock (_lock) { stalePlanIdCount = _createdPlanIds.Count; }

                if (stalePlanIdCount > 0 && !await HasAnyTaskPanelInDomAsync())
                {
                    Logger.Warn($"[Panel] 页面已无可显示的任务面板但去重集合仍有 {stalePlanIdCount} 条记录，清空后重新重建");
                    lock (_lock) { _createdPlanIds.Clear(); _renderedPlanRevisions.Clear(); }
                }

                // ── 从锁中收集需要重建的计划（async 操作不能在锁内执行）──
                var plansToRebuild = new List<(AgentTaskPlan Plan, bool NeedsTwoPass)>();
                var handoffsToRebuild = new List<(int MessageIndex, AgentHandoff Handoff)>();

                lock (_lock)
                {
                    for (int i = 0; i < _messages.Count; i++)
                    {
                        var msg = _messages[i];

                        // ── 重建任务面板 ──
                        if (!string.IsNullOrEmpty(msg.PlanJson))
                        {
                            try
                            {
                                var plan = JsonSerializer.Deserialize<AgentTaskPlan>(msg.PlanJson, opts);
                                if (plan != null && plan.Source != PlanSource.None && plan.Steps.Count > 0)
                                {
                                    string pid = plan.PlanId;
                                    if (!_createdPlanIds.Contains(pid))
                                    {
                                        _createdPlanIds.Add(pid);

                                        bool needsTwoPass = !plan.IsCompleted
                                            && !plan.IsCancelled
                                            && !plan.Steps.All(s => s.Status == AgentStepStatus.Completed || s.Status == AgentStepStatus.Skipped)
                                            && plan.CurrentStepIndex > 0;

                                        plansToRebuild.Add((plan, needsTwoPass));
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                Logger.Warn($"[Panel] 反序列化 PlanJson 失败: {ex.Message}");
                            }
                        }

                        // ── 重建 Handoff 按钮 ──
                        if (!string.IsNullOrEmpty(msg.HandoffJson))
                        {
                            try
                            {
                                var handoff = JsonSerializer.Deserialize<AgentHandoff>(msg.HandoffJson, opts);
                                if (handoff != null && handoff.ShowContinueOn)
                                {
                                    handoffsToRebuild.Add((i, handoff));
                                }
                            }
                            catch (Exception ex)
                            {
                                Logger.Warn($"[Panel] 反序列化 HandoffJson 失败: {ex.Message}");
                            }
                        }
                    }
                }

                // ── 在锁外执行 JS 注入：任务面板 ──
                foreach (var (plan, needsTwoPass) in plansToRebuild)
                {
                    string pid = plan.PlanId;
                    string createJs = ChatHtmlService.BuildAgentTaskPanelCreateJs(plan);
                    await ChatWebView.CoreWebView2.ExecuteScriptAsync(createJs);

                    // 持久化重建同样是「全量创建」，CreateJs 会清掉其它面板，
                    // 因此这里直接把两份追踪集合收敛到当前计划，并记录已渲染修订号，
                    // 使后续增量通知与 DOM 实际状态保持一致。
                    lock (_lock)
                    {
                        _createdPlanIds.Clear();
                        _renderedPlanRevisions.Clear();
                        _createdPlanIds.Add(pid);
                        _renderedPlanRevisions[pid] = plan.StructureRevision;
                    }

                    bool isFinished = plan.IsCompleted || plan.IsCancelled
                        || plan.Steps.All(s => s.Status == AgentStepStatus.Completed || s.Status == AgentStepStatus.Skipped);
                    if (isFinished)
                    {
                        string completeJs = ChatHtmlService.BuildAgentTaskPanelCompleteJs(plan);
                        await ChatWebView.CoreWebView2.ExecuteScriptAsync(completeJs);
                    }
                    else if (needsTwoPass)
                    {
                        await Task.Delay(100);
                        string updateJs = ChatHtmlService.BuildAgentTaskPanelUpdateJs(plan);
                        await ChatWebView.CoreWebView2.ExecuteScriptAsync(updateJs);
                    }

                    Logger.Info($"[Panel] 重建持久化任务面板: {plan.Title} (PlanId={pid}, Steps={plan.Steps.Count})");
                }

                // ── 在锁外执行 JS 注入：Handoff 按钮 ──
                // 任务执行中不注入：按钮此刻没有意义，且一旦被恢复成可点击状态，
                // 用户点下去就是第二个并发任务（ExecuteAgentHandoffAsync 的守卫也会拒绝，但不应给出假入口）。
                bool runInProgress = IsRunInProgress();
                foreach (var (msgIndex, handoff) in handoffsToRebuild)
                {
                    if (runInProgress)
                    {
                        Logger.Warn($"[Panel] 任务执行中，跳过 Handoff 按钮注入: msgIdx={msgIndex}, target={handoff.TargetAgent}");
                        continue;
                    }

                    try
                    {
                        string targetAgentStr = handoff.TargetAgent.ToString();
                        string handoffBtnJs = ChatHtmlService.BuildHandoffButtonJs(
                            msgIndex, targetAgentStr, handoff.Label);
                        await ChatWebView.CoreWebView2.ExecuteScriptAsync(handoffBtnJs);
                        Logger.Info($"[Panel] 重建 Handoff 按钮: msgIdx={msgIndex}, target={targetAgentStr}, label={handoff.Label}");
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"[Panel] 重建 Handoff 按钮失败: {ex.Message}");
                    }
                }

                // ── 恢复 _pendingHandoff，使重启后点击按钮不会因 null 而直接返回 ──
                // 任务执行中绝不恢复：消息上的 HandoffJson 只代表"最近一次规划产出的待执行按钮"，
                // 一旦已经开始执行却还没走完，恢复它等于把“执行当前计划”重新变成可点击状态，
                // 用户再点一次就会对同一批文件并发启动第二个 Agent。
                if (handoffsToRebuild.Count > 0 && !IsRunInProgress())
                {
                    _pendingHandoff = handoffsToRebuild[handoffsToRebuild.Count - 1].Handoff;
                    Logger.Info($"[Panel] 恢复 _pendingHandoff: target={_pendingHandoff.TargetAgent}, label={_pendingHandoff.Label}");
                }
                else if (handoffsToRebuild.Count > 0)
                {
                    Logger.Warn("[Panel] 任务执行中，跳过恢复 Handoff 按钮，避免并发触发第二个任务");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Panel] 重建持久化任务面板异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 探测当前页面 DOM 中是否还存在任一任务面板元素。
        /// 用于区分「面板确实还在页面上」与「C# 侧集合记着已创建、但页面已被整体重灌」两种情况。
        /// </summary>
        /// <returns>DOM 中存在至少一个 agent-task-panel 元素返回 true；控件不可用或脚本执行失败返回 false。</returns>
        private async Task<bool> HasAnyTaskPanelInDomAsync()
        {
            try
            {
                var core = ChatWebView?.CoreWebView2;
                if (core == null)
                    return false;

                // ExecuteScriptAsync 返回的是 JSON 字面量，布尔值即 "true" / "false" 字符串
                string result = await core.ExecuteScriptAsync(
                    "document.querySelectorAll('[id^=\"agent-task-panel-\"]').length>0?true:false");
                return string.Equals(result, "true", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Panel] 探测页面任务面板失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 等待 WebView 页面就绪后重建持久化任务面板（最多等待 10 秒）。
        /// </summary>
        private async Task RebuildPanelsWhenPageReadyAsync()
        {
            try
            {
                // 等待 _pageReady 标志（最多 10 秒）
                for (int i = 0; i < 100; i++)
                {
                    if (_pageReady) break;
                    await Task.Delay(100);
                }
                if (_pageReady)
                {
                    await ReplayDynamicPanelsAfterPageReadyAsync();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Panel] RebuildPanelsWhenPageReady 异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 向同一个 Agent 气泡的执行时间线追加一行内容，并更新 DOM。
        /// 时间线与最终答复分开存储，渲染时按顺序合并。
        /// </summary>
        private void AppendAgentThinking(string line)
        {
            int msgIndex;
            string timelineContent;
            string finalContent;
            lock (_lock)
            {
                // 后台执行时只写运行态缓冲：_agentTimelineContent 是「当前页面」的临时载体，
                // 切走期间往这里写会串到别的会话，且切回后无法归属到正确的消息。
                if (!IsStreamingTargetForeground())
                {
                    var backgroundRun = _streamingRun!;
                    if (backgroundRun.TimelineContent.Length > 0)
                        backgroundRun.TimelineContent.Append('\n');
                    backgroundRun.TimelineContent.Append(line.Trim());
                    backgroundRun.NeedsUiSync = true;
                    return;
                }

                msgIndex = ResolveAgentStreamingIndex();
                if (msgIndex < 0)
                    return;

                if (_agentTimelineContent.Length > 0)
                    _agentTimelineContent.Append('\n');
                _agentTimelineContent.Append(line.Trim());

                // 本轮确实产生了过程内容（步骤预告 / 工具调用行 / 工具返回），
                // 以此作为「该轮可折叠」的依据，而非收尾 Agent 的类型
                if (!string.IsNullOrWhiteSpace(line))
                    _currentAgentTurnProducedProcess = true;

                var msg = _messages[msgIndex];
                msg.TimelineContent = _agentTimelineContent.ToString();
                // 过程与答复分通道下发：时间线只进折叠块，答复只进折叠块外的答复区。
                // 二者合并（旧 displayContent）会让工具调用行随答复一起流出折叠块。
                timelineContent = msg.TimelineContent;
                // 占位文案（「Agent 正在分析任务…」）语义是「还没有答复」，
                // 当作 fc 下发会把占位词粘在答复区开头，与后续正文拼成断裂的句子。
                finalContent = IsAgentStatusPlaceholder(msg.Content)
                    ? string.Empty
                    : msg.Content;
            }

            QueueAgentDisplayUpdate(msgIndex, timelineContent, finalContent);
        }

        /// <summary>
        /// 工具调用发生前，把当前轮次已经流出的中间文本按顺序并入时间线。
        /// 这样工具调用、工具之间的文本和下一条模型文本都保留在同一个气泡中。
        /// </summary>
        private void FlushStreamingContentToTimeline()
        {
            lock (_lock)
            {
                int index = ResolveAgentStreamingIndex();
                if (index < 0)
                    return;

                string segment = _streamingContent.ToString().Trim();
                _streamingContent.Clear();
                // 尚未推送的节流尾巴必须一起丢弃：这些字符已经随本次并入进了时间线，
                // 若继续留在缓冲里，下一个窗口会把它们当成答复增量推到折叠块之外，
                // 形成「答复区开头冒出半截过程文本」的错觉。
                _pendingContentDelta.Clear();

                var msg = _messages[index];
                msg.Content = string.Empty;

                if (!string.IsNullOrWhiteSpace(segment) && !IsAgentStatusPlaceholder(segment))
                {
                    if (_agentTimelineContent.Length > 0)
                        _agentTimelineContent.Append('\n');
                    _agentTimelineContent.Append(segment);
                    msg.TimelineContent = _agentTimelineContent.ToString();
                }
            }

            // 中间文本入线后紧接着把当前思考片段也并入：工具调用即将发生，
            // 思考必须排在它之前，才能还原「思考 → 工具调用」的真实顺序
            FlushStreamingReasoningToTimeline();
        }

        /// <summary>
        /// 把流式思考内容按发生时刻并入执行时间线：只追加尚未并入的增量，
        /// 并用 think 片段标记包裹，渲染时成为默认折叠的单行思考块。
        /// </summary>
        /// <remarks>
        /// 用游标而非清空 <see cref="_streamingReasoning"/>：该字段还要作为消息的
        /// ReasoningContent 持久化并回传落盘，清空会让历史会话丢失思考原文。
        /// </remarks>
        /// <param name="targetMessageIndex">
        /// 指定要写入的消息下标；为 null 时回退到当前流式锚点。
        /// 收尾路径必须显式传入，避免锚点已失效时写错消息。
        /// </param>
        private void FlushStreamingReasoningToTimeline(int? targetMessageIndex = null)
        {
            lock (_lock)
            {
                int msgIndex = targetMessageIndex ?? ResolveAgentStreamingIndex();
                if (msgIndex < 0 || msgIndex >= _messages.Count)
                    return;

                string all = _streamingReasoning.ToString();
                if (all.Length <= _reasoningFlushedLength)
                    return;

                string segment = all.Substring(_reasoningFlushedLength).Trim();
                // 游标按原文长度推进：Trim 只会去掉首尾空白，不能因此重发未变化的内容
                _reasoningFlushedLength = all.Length;
                // 已并入时间线的思考不能再以增量重发，否则思考行会出现重复片段
                _pendingReasoningDelta.Clear();
                if (segment.Length == 0)
                    return;

                if (_agentTimelineContent.Length > 0)
                    _agentTimelineContent.Append('\n');
                _agentTimelineContent
                    .Append(ChatHtmlService.ThinkSegmentOpen)
                    .Append(segment)
                    .Append(ChatHtmlService.ThinkSegmentClose);

                // 思考本身也是过程内容：置位后该轮才会被判定为可折叠
                _currentAgentTurnProducedProcess = true;

                _messages[msgIndex].TimelineContent = _agentTimelineContent.ToString();
            }
        }

        private static bool IsAgentStatusPlaceholder(string text)
        {
            string normalized = text.Trim();
            if (normalized.Length == 0) return true;

            string analyzing = LocalizationService.Instance["agent.status.analyzing"].Trim();
            return string.Equals(normalized, analyzing, StringComparison.Ordinal)
                || string.Equals(normalized, "Thinking...", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "Thinking…", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 排队一次过程区刷新：<paramref name="timelineContent"/> 只进折叠块，
        /// <paramref name="finalContent"/> 只进折叠块外的答复区。
        /// </summary>
        private void QueueAgentDisplayUpdate(int messageIndex, string timelineContent, string? finalContent = null)
        {
            // 后台执行时不入队：messageIndex 指向的可能是其它会话的消息，
            // 入队会把内容刷到当前页面。内容已写入运行态缓冲，切回时统一重建。
            if (!IsStreamingTargetForeground())
            {
                if (_streamingRun != null) _streamingRun.NeedsUiSync = true;
                return;
            }

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (ChatWebView.CoreWebView2 == null || messageIndex < 0) return;
                try
                {
                    BatchStreamingUpdate(messageIndex, timelineContent, string.Empty, finalContent: finalContent);
                }
                catch { }
            });
        }

        /// <summary>
        /// 将日志条目格式化为思考气泡中的可读行。
        /// 过滤掉过于技术性的日志，保留用户关心的信息。
        /// 支持中英文双语匹配，确保两种 locale 下都能正确展示进度。
        /// </summary>
        private static string FormatLogForThinking(AgentLogEntry entry)
        {
            string msg = entry.Message ?? string.Empty;

            // 工具调用摘要由 BaseAgent 显式标记，始终作为用户可见的过程输出展示。
            if (entry.Level == "TOOL")
                return msg;
            // 工具结果摘要（如 web_search 的网页列表）：同样作为过程行展示。
            if (entry.Level == "TOOLRESULT")
                return msg;

            // ── 过滤纯内部日志（中英文双语匹配）──
            if (msg.StartsWith("[TokenUsage]") || msg.StartsWith("[Retry") || msg.StartsWith("[AgentFlow]"))
                return string.Empty;
            if (msg.Contains("上下文已累积") || msg.Contains("Planning 模式")
                || msg.Contains("context accumulated") || msg.Contains("Planning mode"))
                return string.Empty;

            // ── 格式化为可读的思考内容 ──

            // 结果标记行（文本前缀，locale 无关）与文件读取状态原样保留
            if (msg.StartsWith("Error: ") || msg.StartsWith("Timeout: ") || msg.StartsWith("[BLOCKED] "))
                return msg;
            if (msg.Contains("已读取") || msg.Contains("read file"))
                return msg;

            // Phase 进度指示（中英文通用：包含 "/3:" 的模式）
            if (msg.StartsWith("阶段") || msg.StartsWith("Phase") || msg.Contains("/3:"))
                return $" {msg}";

            // Plan Agent 开始（中英文）
            if (msg.StartsWith("Plan Agent 开始规划") || msg.StartsWith("Plan Agent started planning"))
                return LocalizationService.Instance["status.analyzing"];

            // Plan Agent 完成 / 探索路由 / 发现完成（中英文）
            if (msg.StartsWith("计划创建完成") || msg.StartsWith("Plan created")
                || msg.StartsWith("探索路由") || msg.StartsWith("Explore routing")
                || msg.StartsWith("发现阶段完成") || msg.StartsWith("Discovery phase complete"))
                return msg;

            // 无计划 / 单步（中英文）
            if (msg.StartsWith("无计划") || msg.StartsWith("No plan"))
                return LocalizationService.Instance["status.singleStepTask"];

            // 编译结果（中英文）
            if (msg.Contains("编译通过") || msg.Contains("build passed") || msg.Contains("Build succeeded"))
                return LocalizationService.Instance["status.buildVerified"];
            if ((msg.Contains("编译") || msg.Contains("build") || msg.Contains("Build"))
                && (msg.Contains("失败") || msg.Contains("错误") || msg.Contains("failed") || msg.Contains("error")))
                return $" {msg}";

            // Edit Agent 步骤前缀（使用 i18n）
            var L = LocalizationService.Instance;
            if (msg.StartsWith(L["agent.log.editStepPrefix"]) || msg.Contains(L["agent.log.planStepsPlannedSuffix"]))
                return msg;

            // ── ExploreAgent 委托和发现日志 ──
            if (msg.StartsWith("[EditAgent] 委托 ExploreAgent") || msg.StartsWith("[EditAgent] delegated ExploreAgent"))
                return $" {msg.Replace("[EditAgent] ", "")}";
            if (msg.StartsWith("[EditAgent] ExploreAgent 返回") || msg.StartsWith("[EditAgent] ExploreAgent returned"))
                return $" {msg.Replace("[EditAgent] ", "")}";
            if (msg.StartsWith("[EditAgent]"))
                return $" {msg.Replace("[EditAgent] ", "")}";

            // ── Plan Agent 转发的 Explore 日志 ──
            if (msg.StartsWith("[Explore] [Discover]"))
                return string.Empty; // Explore 内部发现日志不展示
            if (msg.StartsWith("[Explore]"))
                return $" {msg.Replace("[Explore] ", "")}";

            // ── Plan Agent 自身进度日志（[Plan] 前缀）──
            if (msg.StartsWith("[Plan]"))
                return $" {msg.Replace("[Plan] ", "")}";

            // ── Plan Agent 关键日志（中英文通用匹配）──
            // 匹配模式: "Phase X/Y:", "步骤 X/Y:", "step X/Y:", " plan.md"
            if (msg.Contains(" plan.md") || msg.Contains(": 成功") || msg.Contains(": succeeded"))
                return msg;

            // 其他日志：以 ERROR/WARN 级别展示简要信息
            if (entry.Level == "ERROR")
                return $"Error: {msg}";
            if (entry.Level == "WARN")
                return $" {msg}";

            // ── Plan/Explore Agent 的 INFO 日志：展示进度给用户 ──
            // 包含这些关键词的 INFO 日志对用户有意义，不应过滤
            if (entry.Level == "INFO")
            {
                if (msg.Contains("/3:") || msg.Contains("Phase") || msg.Contains("阶段")
                    || msg.StartsWith("Plan Agent") || msg.StartsWith("Plan created")
                    || msg.StartsWith("计划创建完成") || msg.StartsWith("探索路由")
                    || msg.StartsWith("Explore routing") || msg.StartsWith("发现阶段完成")
                    || msg.StartsWith("Discovery phase"))
                    return msg;
            }

            return string.Empty; // 其余 INFO 级别默认不展示，避免刷屏
        }

        /// <summary>
        /// Agent 日志条目回调：仅更新实时思考气泡。
        /// </summary>
        private void OnAgentLogEntryAdded(AgentLogEntry entry)
        {
            // ── 更新实时思考气泡 ──
            string thinkingLine = FormatLogForThinking(entry);
            if (!string.IsNullOrEmpty(thinkingLine))
            {
                if (entry.Level == "TOOL")
                {
                    FlushStreamingContentToTimeline();
                    // ── 工具调用计数：摘要文案的唯一口径 ──
                    // 只在 TOOL 级别累加，与时间线行数解耦；失败/超时的工具调用同样计入，
                    // 因为它们确实发生了一次调用（与「已执行 N 次」的语义一致）。
                    lock (_lock)
                    {
                        _agentTurnToolCallCount++;
                        if (_agentStreamingMsgIndex >= 0 && _agentStreamingMsgIndex < _messages.Count)
                            _messages[_agentStreamingMsgIndex].ToolCallCount = _agentTurnToolCallCount;
                    }
                }
                AppendAgentThinking(thinkingLine);
            }
        }

        /// <summary>
        /// Agent 权限请求回调：在 WebView 中注入确认/拒绝按钮。
        /// 根据当前审批模式决定是否直接放行：
        /// - AllowAll：全部自动放行
        /// - BlockAll：全部拦截询问
        /// - SmartBlock：检测危险命令，仅拦截危险操作
        /// </summary>

        /// <summary>
        /// 发送 Toast 通知，提醒用户 VS 中有需要操作的事项（审批/回答问题）。
        /// </summary>
        private static void NotifyUserActionRequired(string title, string detail)
        {
            try
            {
                if (IsCurrentProcessForeground())
                    return;

                var toastService = CompositionRoot.GetServiceOrDefault<ToastNotificationService>();
                if (toastService == null) return;

                string message = string.IsNullOrWhiteSpace(detail)
                    ? LocalizationService.Instance["notification.answerNeededFallback"]
                    : detail;
                toastService.Show(title, message);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Agent] 发送操作提醒 Toast 失败: {ex.Message}");
            }
        }

        private static bool IsCurrentProcessForeground()
        {
            try
            {
                IntPtr foregroundWindow = GetForegroundWindow();
                if (foregroundWindow == IntPtr.Zero)
                    return false;

                GetWindowThreadProcessId(foregroundWindow, out uint foregroundProcessId);
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                return foregroundProcessId == (uint)process.Id;
            }
            catch
            {
                return false;
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        private void OnAgentPermissionRequested(AgentPermissionRequest request)
        {
            // ── 后台线程快速路径：全部放行不需要等 UI 线程，避免 UI 繁忙时审批卡住 ──
            if (_cachedApprovalMode == Models.ApprovalMode.AllowAll)
            {
                Logger.Info($"[Agent] 审批模式=全部放行（后台快速批准）: {request.Title}");
                var permAgent = _agentFactory?.FindAgentWithPendingPermission(request.RequestId) ?? _activeAgent;
                permAgent?.RespondToPermission(request.RequestId, true);
                return;
            }

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (ChatWebView.CoreWebView2 == null)
                {
                    Logger.Warn($"[Agent] CoreWebView2 未就绪，自动拒绝权限请求: {request.Title}");
                    var permAgent = _agentFactory?.FindAgentWithPendingPermission(request.RequestId) ?? _activeAgent;
                    permAgent?.RespondToPermission(request.RequestId, false);
                    return;
                }

                // ── 审批模式检查：全部放行 → 自动批准 ──
                var approvalMode = GetCurrentApprovalMode();
                if (approvalMode == Models.ApprovalMode.AllowAll)
                {
                    Logger.Info($"[Agent] 审批模式=全部放行，自动批准: {request.Title}");
                    var permAgent = _agentFactory?.FindAgentWithPendingPermission(request.RequestId) ?? _activeAgent;
                    permAgent?.RespondToPermission(request.RequestId, true);
                    return;
                }

                // ── 审批模式检查：智能拦截 → 危险命令与包安装需要审批 ──
                if (approvalMode == Models.ApprovalMode.SmartBlock)
                {
                    bool needsApproval = RequiresApproval(request.Command, request.ActionType);
                    if (!needsApproval)
                    {
                        Logger.Info($"[Agent] 审批模式=智能拦截，安全命令自动放行: {request.Title}");
                        var permAgent = _agentFactory?.FindAgentWithPendingPermission(request.RequestId) ?? _activeAgent;
                        permAgent?.RespondToPermission(request.RequestId, true);
                        return;
                    }
                    Logger.Info($"[Agent] 审批模式=智能拦截，命令需要审批: {request.Command}");
                }

                // ── 审批 UI 串行化：入队后由队列决定何时显示 ──
                // 一轮工具调用是并行执行的，多个审批会同时到达；此处不再各自注入卡片，
                // 否则卡片会在聊天区堆叠。当前卡片处理完成后由 AdvanceApprovalQueue 显示下一个。
                EnqueueApprovalRequest(request);
            });
        }

        /// <summary>
        /// 审批请求入队：同一时刻只显示一个审批卡片，处理完再显示下一个。
        /// </summary>
        private void EnqueueApprovalRequest(AgentPermissionRequest request)
        {
            if (!_approvalQueue.Enqueue(request))
            {
                Logger.Warn($"[Agent] 忽略重复的审批请求: RequestId={request.RequestId}");
                return;
            }

            ShowNextApprovalIfIdle();
        }

        /// <summary>
        /// 若当前没有正在显示的审批卡片，则取队首请求注入 UI。
        /// 排队期间已失效（取消/已响应）的请求由队列自动跳过。
        /// </summary>
        private void ShowNextApprovalIfIdle()
        {
            var next = _approvalQueue.TakeNext();
            if (next == null)
            {
                StopApprovalWatchdog();
                return;
            }

            EnsureApprovalWatchdog();
            _ = InjectApprovalCardAsync(next);
        }

        /// <summary>
        /// 注入单个审批卡片（Toast + 卡片 + 状态栏提示）。
        /// </summary>
        private async Task InjectApprovalCardAsync(
            AgentPermissionRequest request,
            bool notifyUser = true)
        {
            lock (_lock)
            {
                if (!_approvalCardRenderInFlight.Add(request.RequestId))
                    return;
            }

            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                // 调试启动/停止期间 WebView 会短暂重建，等待页面就绪后重放，不能直接拒绝。
                for (int i = 0; i < 150; i++)
                {
                    if (_disposed)
                        return;
                    if (_pageReady && ChatWebView?.CoreWebView2 != null)
                        break;
                    await Task.Delay(100);
                }

                bool stillCurrent = ReferenceEquals(_approvalQueue.Current, request)
                    && ApprovalRequestQueue.IsStillPending(request);
                if (!stillCurrent)
                    return;

                if (!_pageReady || ChatWebView?.CoreWebView2 == null)
                {
                    Logger.Warn($"[Agent] WebView2 页面在等待后仍未就绪，自动拒绝权限请求: {request.Title}");
                    var timeoutAgent = _agentFactory?.FindAgentWithPendingPermission(request.RequestId) ?? _activeAgent;
                    timeoutAgent?.RespondToPermission(request.RequestId, false);
                    AdvanceApprovalQueue(request.RequestId, removeCard: true);
                    return;
                }

                // Toast 在卡片真正显示时才提醒：页面重建重放时不重复弹通知。
                if (notifyUser)
                    NotifyUserActionRequired(request.Title, request.Command);

                string js;
                if (request.ActionType == "file_delete")
                {
                    js = ChatHtmlService.BuildFileDeleteConfirmationJs(request);
                    StatusLabel.Text = string.Format(LocalizationService.Instance["status.deleteWaitingConfirm"], request.Title);
                }
                else if (request.ActionType == "terminal_command")
                {
                    js = ChatHtmlService.BuildTerminalApprovalJs(request);
                    StatusLabel.Text = string.Format(LocalizationService.Instance["status.terminalWaitingApproval"], request.Command);
                }
                else
                {
                    js = ChatHtmlService.BuildPermissionRequestJs(request);
                    StatusLabel.Text = string.Format(LocalizationService.Instance["status.waitingConfirm"], request.Title);
                }

                await ChatWebView.CoreWebView2.ExecuteScriptAsync(js);
                AppendPendingApprovalCountToStatus();
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Agent] 权限 UI 注入失败: {ex.Message}");
                var permAgent = _agentFactory?.FindAgentWithPendingPermission(request.RequestId) ?? _activeAgent;
                permAgent?.RespondToPermission(request.RequestId, false);
                AdvanceApprovalQueue(request.RequestId, removeCard: true);
            }
            finally
            {
                lock (_lock) { _approvalCardRenderInFlight.Remove(request.RequestId); }
            }
        }

        /// <summary>
        /// 状态栏补充「还有 N 项待审批」，让用户知道当前卡片之后仍有排队项。
        /// </summary>
        private void AppendPendingApprovalCountToStatus()
        {
            int pending = _approvalQueue.PendingCount;
            if (pending <= 0)
                return;

            StatusLabel.Text = StatusLabel.Text + " " +
                LocalizationService.Instance.Format("status.approvalQueuePending", pending);
        }

        /// <summary>
        /// 审批请求已结束（用户响应 / 取消 / 超时）：清除当前显示项，并显示队列中的下一个。
        /// </summary>
        /// <param name="requestId">已结束的请求 ID。</param>
        /// <param name="removeCard">是否由本方法移除卡片（UI 点击路径已自行移除时传 false）。</param>
        private void AdvanceApprovalQueue(string requestId, bool removeCard = false)
        {
            var completed = _approvalQueue.Complete(requestId);

            // 未显示过的排队项：留在队列中，后续由 TakeNext 依据失效状态自动跳过
            if (!removeCard || completed == null)
            {
                ShowNextApprovalIfIdle();
                return;
            }

            string cardId = ChatHtmlService.GetApprovalCardId(completed);
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                await RemoveApprovalCardAsync(cardId);
                ShowNextApprovalIfIdle();
            });
        }

        /// <summary>
        /// 清空审批显示队列并移除当前残留卡片（停止生成 / 清空会话 / 切换会话）。
        /// </summary>
        private void ResetApprovalQueue()
        {
            var displayed = _approvalQueue.Reset();
            StopApprovalWatchdog();

            if (displayed == null)
                return;

            string cardId = ChatHtmlService.GetApprovalCardId(displayed);
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                await RemoveApprovalCardAsync(cardId);
            });
        }

        /// <summary>
        /// 从聊天区移除指定审批卡片（元素不存在时无副作用）。
        /// </summary>
        private async Task RemoveApprovalCardAsync(string cardId)
        {
            if (string.IsNullOrEmpty(cardId) || ChatWebView.CoreWebView2 == null)
                return;

            try
            {
                await ChatWebView.CoreWebView2.ExecuteScriptAsync(ChatHtmlService.BuildRemoveElementJs(cardId));
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Agent] 移除审批卡片失败 {cardId}: {ex.Message}");
            }
        }

        /// <summary>
        /// 启动审批看门狗：仅在有待显示/正在显示的审批时运行。
        /// </summary>
        private void EnsureApprovalWatchdog()
        {
            if (_approvalQueueWatchdog != null)
                return;

            // DispatcherTimer 必须在 UI 线程创建（调用方可能来自后台线程，如停止生成的路径）
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(EnsureApprovalWatchdog));
                return;
            }

            var timer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(800),
            };
            timer.Tick += (_, __) => OnApprovalWatchdogTick();
            _approvalQueueWatchdog = timer;
            timer.Start();
        }

        /// <summary>
        /// 停止审批看门狗。
        /// </summary>
        private void StopApprovalWatchdog()
        {
            if (_approvalQueueWatchdog == null)
                return;

            // DispatcherTimer 只能在 UI 线程停止（清空会话/停止生成可能来自后台线程）
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(StopApprovalWatchdog));
                return;
            }

            var timer = _approvalQueueWatchdog;
            _approvalQueueWatchdog = null;
            timer?.Stop();
        }

        /// <summary>
        /// 看门狗：当前卡片的请求可能因超时/取消/Agent 异常结束而不再等待用户响应
        /// （此类路径不会产生 UI 点击事件）。此时必须让位给队列中的下一个，
        /// 否则审批会被永久阻塞、后续审批永远不显示。
        /// </summary>
        private void OnApprovalWatchdogTick()
        {
            var current = _approvalQueue.Current;
            if (current == null)
            {
                StopApprovalWatchdog();
                return;
            }

            if (ApprovalRequestQueue.IsStillPending(current))
                return;

            Logger.Info($"[Agent] 审批请求已结束（取消/超时），显示下一个: RequestId={current.RequestId}");
            AdvanceApprovalQueue(current.RequestId, removeCard: true);
        }

        /// <summary>
        /// Agent 向用户提问回调（VisualStudio_askQuestions 工具）。
        /// 在 WebView 中注入问题 UI，等待用户回答后回调 AgentFlow。
        /// </summary>
        private void OnAgentQuestionsRequested(AgentQuestionRequest request)
        {
            if (!TrackPendingQuestionForPresentation(request))
                return;
            _ = RenderQuestionCardWhenReadyAsync(request, notifyUser: true);
        }

        /// <summary>
        /// 登记待回答的提问，供 WebView 重建后的页面就绪回调重放。
        /// </summary>
        internal bool TrackPendingQuestionForPresentation(AgentQuestionRequest request)
        {
            if (request == null || request.ResponseTcs?.Task.IsCompleted == true)
                return false;

            lock (_lock)
            {
                if (!_presentedQuestionRequests.Add(request.RequestId))
                    return false;
                _pendingQuestionRequests[request.RequestId] = request;
                return true;
            }
        }

        /// <summary>返回最近一个仍待回答的提问，供 `__pageReady__` 后恢复卡片。</summary>
        internal AgentQuestionRequest? GetLatestPendingQuestionForReplay()
        {
            lock (_lock)
            {
                var staleIds = _pendingQuestionRequests
                    .Where(pair => pair.Value.ResponseTcs?.Task.IsCompleted != false)
                    .Select(pair => pair.Key)
                    .ToList();
                foreach (string staleId in staleIds)
                {
                    _pendingQuestionRequests.Remove(staleId);
                    _presentedQuestionRequests.Remove(staleId);
                }

                return _pendingQuestionRequests.Values.LastOrDefault();
            }
        }

        /// <summary>用户已提交/关闭提问，或请求已取消时，清理重放登记。</summary>
        internal void CompletePendingQuestionForPresentation(string requestId)
        {
            lock (_lock)
            {
                _pendingQuestionRequests.Remove(requestId);
                _presentedQuestionRequests.Remove(requestId);
            }
        }

        /// <summary>
        /// 等页面就绪后注入提问卡片。WebView 调试重载期间只等待，不再把请求自动跳过。
        /// </summary>
        private async Task RenderQuestionCardWhenReadyAsync(
            AgentQuestionRequest request,
            bool notifyUser)
        {
            lock (_lock)
            {
                if (!_questionCardRenderInFlight.Add(request.RequestId))
                    return;
            }

            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                // 调试启动/停止会短暂重建 WebView。等待页面就绪后重放，避免向旧 DOM 注入。
                for (int i = 0; i < 150; i++)
                {
                    if (_disposed)
                        return;
                    if (_pageReady && ChatWebView?.CoreWebView2 != null)
                        break;
                    await Task.Delay(100);
                }

                bool stillPending;
                lock (_lock)
                {
                    stillPending = _pendingQuestionRequests.ContainsKey(request.RequestId)
                        && request.ResponseTcs?.Task.IsCompleted != true;
                }
                if (!stillPending)
                    return;

                if (!_pageReady || ChatWebView?.CoreWebView2 == null)
                {
                    Logger.Warn($"[Agent] WebView2 页面在等待后仍未就绪，自动跳过问题请求: {request.RequestId}");
                    CompletePendingQuestionForPresentation(request.RequestId);
                    var timeoutAgent = _agentFactory?.FindAgentWithPendingQuestion(request.RequestId) ?? _activeAgent;
                    timeoutAgent?.RespondToQuestions(request.RequestId, "[]");
                    return;
                }

                try
                {
                    var questionHeaders = request.Questions.Select(q => q.Header.Truncate(50));
                    Logger.Info($"[Agent] 准备注入问题 UI: RequestId={request.RequestId}, "
                        + $"问题数={request.Questions.Count}, 标题=[{string.Join(", ", questionHeaders)}]");
                }
                catch { }

                if (notifyUser)
                {
                    string questionSummary = request.Questions.Count == 1
                        ? request.Questions[0].Header.Truncate(80)
                        : LocalizationService.Instance.Format("notification.questionsNeedAnswer", request.Questions.Count);
                    NotifyUserActionRequired(LocalizationService.Instance["notification.answerNeededTitle"], questionSummary);
                }

                string js = ChatHtmlService.BuildAskQuestionsJs(request);
                StatusLabel.Text = string.Format(LocalizationService.Instance["status.questionsWaiting"],
                    request.Questions.Count);

                string result = await ChatWebView.CoreWebView2.ExecuteScriptAsync(js);
                Logger.Info($"[Agent] 问题 UI JS 执行完成, 返回: {result?.Truncate(200) ?? "(null)"}");

                string verifyJs = "document.getElementById('agent-questions') ? 'EXISTS' : 'MISSING';";
                string verifyResult = await ChatWebView.CoreWebView2.ExecuteScriptAsync(verifyJs);
                if (verifyResult?.Contains("MISSING") == true)
                {
                    Logger.Warn("[Agent] 问题 UI 注入后验证失败: DOM 中未找到 #agent-questions 元素!");
                }
                else
                {
                    Logger.Info($"[Agent] 问题 UI 已成功注入 DOM (verify={verifyResult})");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Agent] 问题 UI 注入失败: {ex.Message}\n{ex.StackTrace}");
                CompletePendingQuestionForPresentation(request.RequestId);
                var questionAgent = _agentFactory?.FindAgentWithPendingQuestion(request.RequestId) ?? _activeAgent;
                questionAgent?.RespondToQuestions(request.RequestId, "{}");
            }
            finally
            {
                lock (_lock) { _questionCardRenderInFlight.Remove(request.RequestId); }
            }
        }

        /// <summary>WebView 页面重建完成后重放仍待回答的提问卡片。</summary>
        private async Task ReplayPendingQuestionCardAsync()
        {
            var request = GetLatestPendingQuestionForReplay();
            if (request != null)
                await RenderQuestionCardWhenReadyAsync(request, notifyUser: false);
        }

        /// <summary>页面就绪后统一恢复所有非静态交互面板。</summary>
        private async Task ReplayDynamicPanelsAfterPageReadyAsync()
        {
            Task? inFlight;
            lock (_lock)
            {
                inFlight = _dynamicPanelsReplayTask;
                if (inFlight == null)
                {
                    inFlight = ReplayDynamicPanelsCoreAsync();
                    _dynamicPanelsReplayTask = inFlight;
                }
            }

            try
            {
                await inFlight;
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_dynamicPanelsReplayTask, inFlight))
                        _dynamicPanelsReplayTask = null;
                }
            }
        }

        private async Task ReplayDynamicPanelsCoreAsync()
        {
            if (!_pageReady || ChatWebView?.CoreWebView2 == null)
                return;

            try
            {
                await RebuildPersistedTaskPanelsAsync();
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Panel] 页面就绪后重建任务面板失败: {ex.Message}");
            }

            await ReplayPendingQuestionCardAsync();

            var currentApproval = GetCurrentApprovalForReplay();
            if (currentApproval != null)
                await InjectApprovalCardAsync(currentApproval, notifyUser: false);

            await ReplayPendingInlineEditAsync();
        }

        /// <summary>返回仍需页面重放的当前审批项；已响应或已失效时返回 null。</summary>
        internal AgentPermissionRequest? GetCurrentApprovalForReplay()
        {
            var current = _approvalQueue.Current;
            return current != null && ApprovalRequestQueue.IsStillPending(current)
                ? current
                : null;
        }

        /// <summary>
        /// Agent 文件变更实时通知回调：仅更新实时思考气泡。
        /// </summary>
        private void OnAgentFileChangeNotified(AgentFileChangeEventArgs args)
        {
            // ── 更新实时思考气泡（标签随 i18n；此前硬编码中文在英文界面泄漏）──
            string icon = args.ChangeType.ToLowerInvariant() switch
            {
                "create" => LocalizationService.Instance["agent.fileChange.create"],
                "delete" => LocalizationService.Instance["agent.fileChange.delete"],
                _ => LocalizationService.Instance["agent.fileChange.modify"],
            };
            string fileName = System.IO.Path.GetFileName(args.FilePath);
            AppendAgentThinking($"{icon} `{fileName}` ({args.Detail})");
        }

        #endregion
    }
}
