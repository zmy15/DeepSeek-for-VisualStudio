using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using DeepSeek_v4_for_VisualStudio.Settings;
using DeepSeek_v4_for_VisualStudio.Utils;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Events;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeepSeek_v4_for_VisualStudio.View
{
    /// <summary>
    /// 初始化相关方法：API/上下文/搜索/OCR/MCP/Skills 服务初始化。
    /// </summary>
    public partial class DeepSeekChatControl
    {
        #region Private Methods - Initialization

        private void InitializeApiService()
        {
            // 官方 / 自定义端点配置分离：按模型来源与多端点配置解析生效端点。
            // Resolver 内部已做 Unprotect，禁止把 "dpapi1:..." 密文发给 API。
            var config = DeepSeekEndpointResolver.Resolve(_options);
            if (string.IsNullOrEmpty(config.ApiKey))
            {
                // ── 无 Key：释放旧服务，避免残留旧 Key 继续发送请求 ──
                OcrService.ConfigureDeepSeekOfficial(null, isOfficialEndpoint: false);
                OcrService.VisionModelActive = false;
                SubscribeApiRequestCompletion(null);
                // 同一实例可能同时被 _chatProvider 与 _apiService 引用，只释放一次
                _chatProvider?.Dispose();
                _chatProvider = null;
                _apiService = null;
                UpdateEndpointCapabilityControls();
                return;
            }

            SubscribeApiRequestCompletion(null);
            // 同一实例可能同时被 _chatProvider 与 _apiService 引用，只释放一次
            _chatProvider?.Dispose();
            // 按端点声明的协议创建 Provider：OpenAI Chat 仍为 DeepSeekProvider，其余协议为对应实现。
            _chatProvider = ChatProviderFactory.Create(config, _options.LlmTimeoutSeconds);
            // DeepSeek 专有能力（余额/计价/FIM）仅在 OpenAI Chat 协议下可用。
            _apiService = _chatProvider as DeepSeekProvider;
            ConfigureOcrRuntimeFromSettings();
            SubscribeApiRequestCompletion(_chatProvider);
            _chatProvider.ConfigureThinking(_options.IsThinkingEnabled, _options.ReasoningEffort);

            // ── 注入前缀缓存管理器（修复：直接 new 的 ApiService 缺少 DI 注入的 PrefixCache）──
            _chatProvider.PrefixCache = new PrefixCacheManager();

            // ── 初始化/重建 Agent 工厂（ApiService 重建时必须同步重建）──
            if (_agentFactory != null)
            {
                _agentFactory.Dispose();
            }

            // ── 创建内置工具服务 ──
            var buildService = new BuildService();
            _memoryService = new MemoryService();
            // 测试服务与构建服务并列注入：漏传会让 run_tests 永久返回"测试服务未初始化"。
            _builtInToolService = new BuiltInToolService(
                _mcpManager, _webSearchService, buildService, _memoryService,
                skillService: null, testService: new TestService());
            _builtInToolService.CurrentSolutionPath = _solutionPath;
            _builtInToolService.ApiService = _apiService; // 注入 API 服务以启用 apply_patch Healing
            // 联网搜索开关只决定 web_search 工具是否加入工具集，此处按当前开关状态同步。
            _builtInToolService.WebSearchEnabled = _webSearchEngine != "Off";

            _agentFactory = new AgentFactory(_chatProvider, _builtInToolService, _mcpManager, _memoryService,
                deepSeekSpecific: _apiService);
            // 默认活跃 Agent 为 AskAgent
            _activeAgent = _agentFactory.AskAgent;
            _activeAgent.PermissionRequested -= OnAgentPermissionRequested;
            _activeAgent.PermissionRequested += OnAgentPermissionRequested;
            _activeAgent.QuestionsRequested -= OnAgentQuestionsRequested;
            _activeAgent.QuestionsRequested += OnAgentQuestionsRequested;
            Logger.Info("Agent 工厂初始化成功（多 Agent 模式：Ask / Plan / Explore / Edit / Build）");

            // 初始化 Agent 模式徽章（默认隐藏 Ask 模式）
            UpdateAgentModeBadge();

            // ── 初始化官方端点能力控件与余额查询定时器 ──
            UpdateEndpointCapabilityControls();

            Logger.Info("API 服务初始化成功");
        }

        /// <summary>
        /// 获取当前生效的模型名称。
        /// 自定义端点模式下优先自定义模型名（空则回退接口模型列表），
        /// 官方模式使用下拉框选择。
        /// </summary>
        internal string GetEffectiveModel() => DeepSeekEndpointResolver.Resolve(_options).Model;

        /// <summary>
        /// 初始化上下文压缩服务。
        /// 在 API 服务就绪后调用。
        /// </summary>
        private void InitializeContextServices()
        {
            if (_options == null) return;

            string effectiveModel = GetEffectiveModel();
            int effectiveTokenBudget = _options.GetEffectiveTokenBudget(effectiveModel);
            _contextManager.CurrentModel = effectiveModel;

            // ── 初始化上下文压缩服务 ──
            if (_options.EnableAutoCompression)
            {
                var compressionConfig = new CompressionConfig
                {
                    CompressionThreshold = _options.CompressionThreshold / 100.0,
                    PreserveRecentTurns = _options.PreserveRecentTurns,
                    AutoCompressEnabled = _options.EnableAutoCompression,
                };

                // 当 Agent 可用时，使用 LLM 摘要；否则使用本地规则提取
                if (_activeAgent != null)
                {
                    var agent = _activeAgent; // 捕获引用，避免后续变更
                    _compressorService = new ContextCompressorService(
                        async (messages, ct) =>
                        {
                            try
                            {
                                // 压缩摘要目标可达数万 token（默认约为预算的 20%），
                                // 传 null 表示不发送 max_tokens，交由模型/端点自行决定输出长度，
                                // 避免摘要被固定输出上限截断。
                                return await agent.CallAiWithMessagesAsync(messages.ToList(), ct, maxTokens: null);
                            }
                            catch (Exception ex)
                            {
                                Logger.Warn($"[ContextCompressor] LLM 摘要失败，回退到本地提取: {ex.Message}");
                                return string.Empty;
                            }
                        },
                        compressionConfig);
                }
                else
                {
                    _compressorService = new ContextCompressorService(null, compressionConfig);
                }

                _contextManager.SetCompressor(_compressorService);
                _contextManager.TokenBudget = effectiveTokenBudget;

                Logger.Info($"[ContextServices] 上下文压缩已启用: " +
                    $"模型={effectiveModel}, 预算={effectiveTokenBudget:N0}/{_options.GetModelMaxTokens(effectiveModel):N0} ({_options.TokenBudget}%), " +
                    $"阈值={_options.CompressionThreshold}%, 保留轮次={_options.PreserveRecentTurns}");
            }
            else
            {
                _compressorService = null;
                _contextManager.SetCompressor(null);
                _contextManager.TokenBudget = effectiveTokenBudget;
                _contextManager.AutoTrimTurns = _options.PreserveRecentTurns;

                Logger.Info($"[ContextServices] 上下文压缩已禁用，使用旧版截断: " +
                    $"模型={effectiveModel}, 预算={effectiveTokenBudget:N0}/{_options.GetModelMaxTokens(effectiveModel):N0} ({_options.TokenBudget}%), " +
                    $"保留轮次={_options.PreserveRecentTurns}");
            }

            // ── 注入 ActiveFileTracker 到 ContextManager（Working Set 追踪）──
            if (_builtInToolService?.ActiveFileTracker != null)
            {
                _contextManager.SetActiveFileTracker(_builtInToolService.ActiveFileTracker);
            }

            // ── 注入工作区根目录（用于 Working Set 相对路径生成）──
            if (!string.IsNullOrWhiteSpace(_solutionPath))
            {
                string wsRoot = _solutionPath;
                try
                {
                    if (File.Exists(wsRoot) && Path.GetExtension(wsRoot).StartsWith(".sln", StringComparison.OrdinalIgnoreCase))
                        wsRoot = Path.GetDirectoryName(wsRoot) ?? wsRoot;
                }
                catch { }
                _contextManager.SetWorkspaceRoot(wsRoot);
            }
        }

        /// <summary>
        /// 初始化联网搜索服务。从选项页读取默认搜索引擎。
        /// </summary>
        private void InitializeWebSearchService()
        {
            _webSearchService?.Dispose();
            _webSearchService = new WebSearchService();

            RefreshWebSearchFromSettings();
            Logger.Info($"联网搜索服务初始化成功 (默认引擎: {ResolveWebSearchEngineFromOptions()})");
        }

        /// <summary>
        /// 初始化 OCR 服务，从选项页读取用户选择的引擎和模型路径。
        /// 此方法内部捕获所有异常，确保 OCR 初始化失败不会影响聊天核心功能。
        /// </summary>
        private void InitializeOcrService()
        {
            try
            {
                if (_options == null)
                {
                    Logger.Info("[OCR] 跳过初始化: _options 为 null");
                    return;
                }

                Logger.Info($"[OCR] 开始初始化，用户选择引擎: {_options.OcrEngine}");
                ConfigureOcrRuntimeFromSettings();
                Logger.Info($"[OCR] 引擎类型已设置: {OcrService.CurrentEngine}");

                // 检查引擎状态
                string status = OcrService.GetEngineStatus();
                bool ready = OcrService.IsEngineReady();
                Logger.Info($"[OCR] 引擎状态: {status}, 就绪={ready}");
            }
            catch (Exception ex)
            {
                //  关键：OCR 初始化失败绝不能影响聊天核心功能
                Logger.Error($"[OCR] Error: 初始化失败（已降级，不影响聊天）: {ex.GetType().Name} - {ex.Message}", ex);
                OcrService.CurrentEngine = OcrEngineType.WindowsBuiltIn;
            }
        }

        private void ConfigureOcrRuntimeFromSettings()
        {
            if (_options == null) return;

            var config = DeepSeekEndpointResolver.Resolve(_options);
            string officialOcrPurpose = DeepSeekOptionsPage.NormalizeOfficialOcrPurpose(
                _options.OfficialOcrPurpose);
            OcrService.ConfigureDeepSeekOfficial(
                config.ApiKey,
                !config.IsCustom,
                officialOcrPurpose);
            OcrService.VisionModelActive = _apiService?.CurrentIsVision ?? false;

            string selectedEngine = _options.OcrEngine;
            if (string.Equals(selectedEngine, "DeepSeek Official", StringComparison.Ordinal) &&
                !OcrService.IsDeepSeekOfficialAvailable)
            {
                Logger.Info("[OCR] 官方 OCR 当前不可用（需要 DeepSeek 官方 API），运行时回退到 Windows 内置 OCR");
                selectedEngine = "Windows Built-in";
            }

            OcrService.CurrentEngine = selectedEngine switch
            {
                "PaddleOCR-Sharp" => OcrEngineType.PaddleOCR,
                "DeepSeek Official" => OcrEngineType.DeepSeekOfficial,
                _ => OcrEngineType.WindowsBuiltIn,
            };

            if (OcrService.CurrentEngine == OcrEngineType.DeepSeekOfficial)
            {
                Logger.Info($"[OCR] 官方 OCR 模式: {officialOcrPurpose}");
            }
        }

        /// <summary>
        /// 设置变更统一入口。只刷新快照中实际变化的子系统，避免一次修改触发全量重置。
        /// </summary>
        private void OnSettingsChanged()
        {
            if (_disposed) return;

            try
            {
                // DialogPage 可能被 VS 替换，先刷新实例引用，再与上次已应用快照比较。
                if (_package != null)
                    _options = DeepSeekOptionsPage.Instance ?? _package.Options;

                if (_options == null) return;

                var previous = _lastAppliedSettings;
                var current = RuntimeSettingsSnapshot.Capture(_options);

                var changes = previous == null
                    ? RuntimeSettingsChangeSet.All
                    : RuntimeSettingsChangeSet.Between(previous, current);

                if (!changes.HasChanges) return;

                Logger.Info(
                    "[Settings] 应用增量设置变更: " +
                    $"endpoint={changes.EndpointChanged}, modelUi={changes.ModelControlsChanged}, " +
                    $"context={changes.ContextChanged}, thinking={changes.ThinkingChanged}, approval={changes.ApprovalChanged}, " +
                    $"autoSkillRouting={changes.AutoSkillRoutingChanged}, ocr={changes.OcrChanged}, " +
                    $"webSearch={changes.WebSearchChanged}, layout={changes.LayoutChanged}, " +
                    $"developer={changes.DeveloperChanged}, compression={changes.CompressionChanged}, " +
                    $"llmTimeout={changes.LlmTimeoutChanged}, turnFold={changes.TurnFoldChanged}");

                ExecuteWithoutCoreControlEvents(() => ApplyRuntimeSettingsChanges(changes));
                _lastAppliedSettings = current;
            }
            catch (Exception ex)
            {
                Logger.Error($"[Settings] 设置热切换失败: {ex.Message}", ex);
            }
        }

        private void ApplyRuntimeSettingsChanges(RuntimeSettingsChangeSet changes)
        {
            if (changes.OfficialApiKeyChanged)
                _ = RefreshOfficialModelsAsync();

            if (changes.ModelControlsChanged)
                RefreshModelFromSettings();

            if (changes.ModelControlsChanged || changes.ContextChanged)
                ApplyContextBudgetFromSettings();

            if (changes.CompressionChanged)
                InitializeContextServices();

            if (changes.TurnFoldChanged)
            {
                Logger.Info(
                    "[Settings] 轮次工具折叠已切换 → "
                    + ((_options?.EnableTurnFold ?? true)
                        ? "开启"
                        : "关闭（保留完整工具历史）"));
            }

            if (changes.LlmTimeoutChanged)
                _apiService?.UpdateRequestTimeout(_options?.LlmTimeoutSeconds ?? 300);

            if (changes.ThinkingChanged)
            {
                if (ThinkingCheckBox != null)
                    ThinkingCheckBox.IsChecked = _options?.IsThinkingEnabled ?? true;
                RefreshReasoningEffortFromSettings();
            }

            if (changes.ApprovalChanged)
                RefreshApprovalModeFromSettings();

            if (changes.AutoSkillRoutingChanged)
            {
                RefreshSkillContextIfInitialized();
                _agentFactory?.InvalidateFullToolSetCache();
                Logger.Info($"[Settings] 自动技能路由热切换完成 → {IsAutoSkillRoutingEnabled()}");
            }

            if (changes.EndpointChanged)
                ApplyEndpointSettingsFromSettings();

            if (changes.ThinkingChanged)
                SyncThinkingToApiService();

            if (changes.LayoutChanged)
            {
                ApplyBottomAreaScale();
                ApplyPersistedWebView2Zoom();
            }

            if (changes.DeveloperChanged)
                RefreshHistoryUI();

            if (changes.OcrChanged)
            {
                OcrService.ResetAllEngines();
                InitializeOcrService();
                Logger.Info($"[Settings] OCR 热切换完成 → {OcrService.CurrentEngine}");
            }

            // 端点来源切换会改变 DeepSeek 官方工具的可用性，需与联网搜索设置一起热更新。
            if (changes.EndpointChanged || changes.WebSearchChanged)
            {
                RefreshWebSearchFromSettings();

                if (changes.WebSearchChanged)
                {
                    string resolvedEngine = ResolveWebSearchEngineFromOptions();
                    StatusLabel.Text = _webSearchEngine == "Off"
                        ? string.Format(LocalizationService.Instance["status.settings.updated.default"], resolvedEngine)
                        : string.Format(LocalizationService.Instance["status.settings.updated"], _webSearchEngine);
                }
            }
        }

        private void ApplyEndpointSettingsFromSettings()
        {
            var config = DeepSeekEndpointResolver.Resolve(_options);
            if (_apiService == null || string.IsNullOrEmpty(config.ApiKey))
            {
                InitializeApiService();
                return;
            }

            SyncApiEndpointFromSettings();
        }

        private void SyncApiEndpointFromSettings()
        {
            var config = DeepSeekEndpointResolver.Resolve(_options);
            _chatProvider?.UpdateEndpoint(config);
            _agentFactory?.InvalidateFullToolSetCache();
            UpdateEndpointCapabilityControls();
            ConfigureOcrRuntimeFromSettings();
        }

        private void ApplyContextBudgetFromSettings(string? model = null)
        {
            if (_contextManager == null || _options == null)
                return;

            string effectiveModel = string.IsNullOrWhiteSpace(model)
                ? GetEffectiveModel()
                : model;
            int maxTokens = _options.GetModelMaxTokens(effectiveModel);
            int tokenBudget = ModelTokenLimitService.CalculateBudget(
                effectiveModel,
                _options.TokenBudget,
                _options.ModelMaxTokenLimits);

            _contextManager.CurrentModel = effectiveModel;
            _contextManager.TokenBudget = tokenBudget;

            Logger.Info(
                $"[ContextServices] Token 预算已更新: 模型={effectiveModel}, " +
                $"最大={maxTokens:N0}, 预算={_options.TokenBudget}%, 有效={tokenBudget:N0}");
        }

        private void SyncThinkingToApiService()
        {
            if (_options == null) return;
            // effort 收敛到当前模型声明的范围，避免设置里残留其他模型的档位被直接发出。
            _chatProvider?.ConfigureThinking(
                _options.IsThinkingEnabled,
                ResolveEffortForModel());
        }

        private void RecordRuntimeSettingsApplied()
        {
            if (_options != null)
                _lastAppliedSettings = RuntimeSettingsSnapshot.Capture(_options);
        }

        /// <summary>用当前官方 Key 刷新 /models 列表；失败时保留上次成功结果。</summary>
        private async Task RefreshOfficialModelsAsync()
        {
            try
            {
                await OfficialModelCatalogService.RefreshAsync(
                    ApiKeyProtection.Unprotect(_options?.ApiKey),
                    _package?.DisposalToken ?? default);
            }
            catch (OperationCanceledException)
            {
                // 包关闭时取消属正常路径。
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Models] 刷新官方模型列表失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 按百分比缩放 WebView2 下方区域，并应用输入框高度。
        /// </summary>
        private void ApplyBottomAreaScale()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(() => ApplyBottomAreaScale());
                return;
            }

            double scale = DeepSeekOptionsPage.NormalizeBottomAreaScalePercent(
                _options?.BottomAreaScalePercent ?? DeepSeekOptionsPage.DefaultBottomAreaScalePercent) / 100.0;
            double boxHeight = DeepSeekOptionsPage.NormalizeInputBoxHeight(
                _options?.InputBoxHeight ?? DeepSeekOptionsPage.DefaultInputBoxHeight);

            var transform = scale == 1.0 ? null : new ScaleTransform(scale, scale);
            StatusAreaBorder.LayoutTransform = transform;
            ChangeSummaryArea.LayoutTransform = transform;
            AppendQueueArea.LayoutTransform = transform;
            InputAreaBorder.LayoutTransform = transform;
            ApprovalAreaBorder.LayoutTransform = transform;

            // 输入框高度改为「内容自适应 + 上下限约束」：
            // 内容少时保持下限高度，内容增多时自动长高，达到上限后才出现滚动条。
            // 若继续用固定 Height，输入框会恒占满该高度，无法随内容变化。
            // 除以 scale 是为了抵消 LayoutTransform 的缩放，使设置值代表屏幕上的实际高度。
            double settingHeight = boxHeight / scale;
            double minHeight = Math.Max(56.0, settingHeight);
            InputTextBox.MinHeight = minHeight;
            InputTextBox.MaxHeight = Math.Max(minHeight, settingHeight);
            // Height 回到 Auto：WPF 才会按内容测量高度，配合 MaxHeight 实现「长高到上限后滚动」
            InputTextBox.Height = double.NaN;
        }

        /// <summary>
        /// 后台异步初始化 MCP 服务器连接。
        /// 失败不影响核心聊天功能。
        /// </summary>
        #pragma warning disable VSTHRD100 // async void 用于 fire-and-forget 初始化
        private async void InitializeMcp(bool showFailurePrompt = false)
        {
            try
            {
                // 从独立的配置文件加载 MCP 服务器配置
                var mcpConfigs = await Task.Run(() => McpConfigStore.Load()).ConfigureAwait(true);
                var enabledConfigs = mcpConfigs.Where(c => c.Enabled).ToList();

                if (enabledConfigs.Count == 0)
                {
                    _mcpManager?.Dispose();
                    _mcpManager = null;
                    OcrService.McpManager = null;
                    _builtInToolService?.UpdateMcpManager(null,
                        onCacheInvalidated: () =>
                        {
                            _agentFactory?.InvalidateFullToolSetCache();
                        });
                    _agentFactory?.UpdateMcpManager(null);
                    StatusLabel.Text = string.Empty;
                    Logger.Info("[MCP] 没有启用的 MCP 服务器，跳过初始化。可在快速设置中配置。");
                    return;
                }

                // 清理旧的 MCP 管理器
                _mcpManager?.Dispose();
                _mcpManager = new McpManagerService();
                OcrService.McpManager = _mcpManager; // 注入 OCR 服务

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                await _mcpManager.InitializeAsync(enabledConfigs, cts.Token);

                if (showFailurePrompt)
                    ShowMcpInitializationFailures();

                // ── 更新 BuiltInToolService 的 MCP 引用，使 Agent 工具集包含 MCP 工具 ──
                if (_builtInToolService != null)
                {
                    _builtInToolService.UpdateMcpManager(_mcpManager,
                        onCacheInvalidated: () =>
                        {
                            _agentFactory?.InvalidateFullToolSetCache();
                        });
                }

                // ── 将 MCP 管理器注入到 Agent 工厂 ──
                _agentFactory?.UpdateMcpManager(_mcpManager);

                var toolCount = _mcpManager.AllTools.Count;
                if (toolCount > 0)
                {
                    Logger.Info($"[MCP] MCP 初始化完成，共 {toolCount} 个工具可用");
                    StatusLabel.Text = string.Format(LocalizationService.Instance["status.mcpConnected"], toolCount);
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"[MCP] MCP 初始化失败: {ex.Message}", ex);
            }
        }

        private void ShowMcpInitializationFailures()
        {
            var failures = _mcpManager?.InitializationFailures;
            if (failures == null || failures.Count == 0)
                return;

            var L = LocalizationService.Instance;
            string message = string.Join(
                Environment.NewLine,
                failures.Select(failure => string.Format(
                    L["mcp.permissions.failureDetail"],
                    failure.ServerName,
                    McpConnectionFailureFormatter.Format(
                        failure.Exception,
                        failure.Command))));

            LocalizedMessageBox.ShowInfo(
                Window.GetWindow(this),
                L["mcp.permissions.failureTitle"],
                message);
        }
        #pragma warning restore VSTHRD100

        /// <summary>
        /// 后台发现并加载 Skill。
        /// 扫描项目目录和用户目录下的 SKILL.md 文件。
        /// 失败不影响核心聊天功能。
        /// </summary>
        private async Task InitializeSkillsAsync()
        {
            try
            {
                _skillService = SkillService.Instance;
                await DiscoverSkillsForCurrentSolutionAsync();

                if (_skillDiscoveryResult.TotalCount > 0)
                {
                    Logger.Info($"[Skill] Skill 发现完成: 共 {_skillDiscoveryResult.TotalCount} 个技能 " +
                        $"(项目: {_skillDiscoveryResult.ProjectSkillCount}, " +
                        $"用户: {_skillDiscoveryResult.UserSkillCount})");

                    var invocableCount = _skillDiscoveryResult.UserInvocableSkills.Count;
                    if (invocableCount > 0)
                    {
                        var names = string.Join(", ", _skillDiscoveryResult.UserInvocableSkills.ConvertAll(s => s.Name));
                        Logger.Info($"[Skill] 可调用技能: {names}");
                    }
                    // 内置示例技能已随扩展发布，在 BuiltInSkills 目录下
                }
                else
                {
                    Logger.Info("[Skill] 未发现任何 Skill 定义。可在 .github/skills/<name>/SKILL.md 或 ~/.vs/deepseek/skills/<name>/SKILL.md 中创建。");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"[Skill] Skill 初始化失败: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 同时遵循用户在 ComboBox 中选择的搜索引擎偏好。
        /// 用于支持用户在 工具→选项 中修改 API Key 后无需重启即可生效。
        /// </summary>
        private string ResolveWebSearchEngineFromOptions()
        {
            // DeepSeek 官方 Search/Fetch 只在官方 API 来源下可用；
            // 自定义端点（或来源切换后残留 DeepSeek 偏好）一律退回默认引擎，行为与之前一致。
            return (_options?.SearchProvider ?? "DeepSeek") switch
            {
                "DeepSeek" => IsOfficialSource ? "DeepSeek" : "DuckDuckGo",
                "Baidu" => "Baidu",
                "Bing" => "Bing",
                _ => "DuckDuckGo",
            };
        }

        private void RefreshWebSearchFromSettings()
        {
            string resolvedEngine = ResolveWebSearchEngineFromOptions();
            _webSearchEngine = _options?.EnableWebSearch == true ? resolvedEngine : "Off";

            // 重建下拉项（端点来源可能已切换），再按引擎 Id 选中，避免索引错位。
            ExecuteWithoutCoreControlEvents(() =>
            {
                RefreshSearchEngineItems();
                int index = IndexOfSearchEngine(resolvedEngine);
                if (index >= 0)
                    WebSearchEngineComboBox.SelectedIndex = index;
            });

            ApplyWebSearchConfig();
            RefreshWebSearchToolRegistration();
            UpdateWebSearchToggleAppearance();
        }

        /// <summary>
        /// 把联网搜索开关同步到内置工具集：开启时注册 web_search 工具，关闭时移除。
        /// 工具集变化后需要让各 Agent 的完整工具集缓存失效。
        /// </summary>
        private void RefreshWebSearchToolRegistration()
        {
            if (_builtInToolService == null) return;

            bool enabled = _webSearchEngine != "Off";
            if (_builtInToolService.WebSearchEnabled == enabled) return;

            _builtInToolService.WebSearchEnabled = enabled;
            _agentFactory?.InvalidateFullToolSetCache();
            Logger.Info($"联网搜索工具已{(enabled ? "加入" : "移出")}工具集");
        }

        private void ApplyWebSearchConfig()
        {
            if (_webSearchService == null) return;

            // ── 官方 API 来源与官方 Key：官方 Search 与 Fetch 共用的判定依据 ──
            string? officialKey = IsOfficialSource
                ? DeepSeekEndpointResolver.Resolve(_options).ApiKey
                : null;

            // fetch_webpage：正文获取方式由独立设置决定（官方 API / 本地解析），
            // 与搜索提供商解耦；仅官方 API 来源才允许使用官方 Fetch。
            _webSearchService.ConfigureWebFetchMode(ResolveWebFetchModeFromOptions());
            _webSearchService.ConfigureOfficialApi(officialKey);

            switch (_webSearchEngine)
            {
                case "DeepSeek":
                    // 官方 API 来源才成立；否则 ConfigureDeepSeekSearch 内部回退 DuckDuckGo。
                    _webSearchService.ConfigureDeepSeekSearch();
                    if (!string.IsNullOrWhiteSpace(officialKey))
                    {
                        Logger.Info("联网搜索热重载: DeepSeek 官方 Search");
                    }
                    else
                    {
                        Logger.Info("联网搜索热重载: DuckDuckGo (DeepSeek 官方 Key 不可用)");
                    }
                    break;

                case "Baidu":
                    if (_options != null && !string.IsNullOrWhiteSpace(_options.BaiduApiKey))
                    {
                        _webSearchService.ConfigureBaiduSearch(_options.BaiduApiKey);
                        Logger.Info("联网搜索热重载: 百度千帆 (API Key 已配置)");
                    }
                    else
                    {
                        _webSearchService.ConfigureBaiduSearch(null!);
                        Logger.Info("联网搜索热重载: DuckDuckGo (百度 API Key 未配置)");
                    }
                    break;

                case "Bing":
                    if (_options != null && !string.IsNullOrWhiteSpace(_options.BingApiKey))
                    {
                        _webSearchService.ConfigureBingSearch(_options.BingApiKey);
                        Logger.Info("联网搜索热重载: Bing (API Key 已配置)");
                    }
                    else
                    {
                        _webSearchService.ConfigureBingSearch(null!);
                        Logger.Info("联网搜索热重载: DuckDuckGo (Bing API Key 未配置)");
                    }
                    break;

                default:
                    // DuckDuckGo：免费备用路径；不影响官方 Fetch 的可用性。
                    _webSearchService.ConfigureDuckDuckGo();
                    Logger.Info($"联网搜索热重载: DuckDuckGo (用户选择 {_webSearchEngine})");
                    break;
            }
        }

        /// <summary>读取设置中的网页抓取方式；非法值回退默认（官方 API）。</summary>
        private WebFetchMode ResolveWebFetchModeFromOptions()
            => string.Equals(_options?.WebFetchMode, "local", StringComparison.OrdinalIgnoreCase)
                ? WebFetchMode.Local
                : WebFetchMode.Official;

        /// <summary>
        /// 后台异步校验所有已配置的 API Key 是否有效。
        /// 启动时调用，校验结果通过 StatusLabel 提示用户。
        /// </summary>
        private async Task ValidateAllApiKeysAsync()
        {
            // ── 校验 DeepSeek API Key ──
            if (_apiService != null)
            {
                string? deepSeekError = await _apiService.ValidateApiKeyAsync();
                if (deepSeekError != null)
                {
                    Logger.Error($"DeepSeek API Key 校验失败: {deepSeekError}");
                    await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    StatusLabel.Text = LocalizationService.Instance["status.apiKeyInvalid"];
                }
                else
                {
                    Logger.Info("DeepSeek API Key 校验通过");
                }
            }

            // ── 校验百度 API Key ──
            if (_webSearchService != null && _webSearchEngine == "Baidu" &&
                _options != null && !string.IsNullOrWhiteSpace(_options.BaiduApiKey))
            {
                string? baiduError = await _webSearchService.ValidateBaiduApiKeyAsync();
                if (baiduError != null)
                {
                    Logger.Error($"百度 API Key 校验失败: {baiduError}");
                    await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    StatusLabel.Text = LocalizationService.Instance["status.baiduApiKeyInvalid"];
                }
                else
                {
                    Logger.Info("百度 API Key 校验通过");
                }
            }

            // ── 校验 OCR 引擎状态 ──
            {
                bool ocrReady = OcrService.IsEngineReady();
                string ocrStatus = OcrService.GetEngineStatus();
                Logger.Info($"OCR 引擎状态: {ocrStatus}");

                if (!ocrReady && _options?.OcrEngine == "PaddleOCR-Sharp")
                {
                    await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    StatusLabel.Text = string.Format(
                        LocalizationService.Instance["status.ocrEngineUnavailable"],
                        _options.OcrEngine);
                }
                else if (!ocrReady)
                {
                    await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    StatusLabel.Text = LocalizationService.Instance["status.ocrUnavailable"];
                }
            }
        }

        /// <summary>
        /// 解析当前工作区路径。支持以下场景：
        /// 1. 传统 .sln 解决方案 → 使用 .sln 文件路径作为标识
        /// 2. 文件夹项目（CMake / Open Folder）→ 使用工作区根目录路径作为标识
        /// 3. 未打开任何项目 → null，使用 _unsaved.json 兜底存储
        /// 
        /// 解析顺序：
        ///   a) IVsSolution.GetSolutionInfo —— 适用于 .sln 项目，返回 .sln 文件路径
        ///   b) IVsWorkspaceService          —— 适用于所有 Open Folder 项目，返回工作区根目录
        ///   c) DTE                          —— 终极回退，兼容极少数边界情况
        /// </summary>
        private async Task ResolveSolutionPathAsync()
        {
            try
            {
                await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                // 第一步：.sln 项目 (仅返回 .sln 文件路径，文件夹项目此处返回 null)
                _solutionPath = GetSolutionPathFromIVsSolution();

                // 第二步：终极 DTE 回退（GetSolutionPathFromIVsSolution 已同时覆盖 .sln 和 Open Folder）
                if (string.IsNullOrEmpty(_solutionPath))
                {
                    var dte = (EnvDTE.DTE)Microsoft.VisualStudio.Shell.Package.GetGlobalService(typeof(EnvDTE.DTE));
                    _solutionPath = GetSolutionPathFromDTE(dte);
                }

                if (!string.IsNullOrEmpty(_solutionPath))
                    Logger.Info($"检测到项目路径: {_solutionPath}");
                else
                    Logger.Info("未检测到已打开的项目，使用默认存储 (_unsaved.json)");
            }
            catch (Exception ex)
            {
                Logger.Error("解析项目路径失败", ex);
                _solutionPath = null;
            }
        }

        /// <summary>
        /// 通过 IVsSolution.GetSolutionInfo 获取项目路径（首选方案）。
        /// 
        /// 这是 VS SDK 中获取解决方案/工作区路径的官方接口：
        ///   - GetSolutionInfo(out dir, out file, out opts)
        ///   - 对 .sln 项目，file 为非空 .sln 路径
        ///   - 对文件夹项目 (Open Folder/CMake)，file 为空，dir 为工作区根目录
        /// 
        /// 参考: https://learn.microsoft.com/zh-cn/dotnet/api/microsoft.visualstudio.shell.interop.ivssolution.getsolutioninfo
        /// <summary>
        /// 通过 IVsSolution.GetSolutionInfo 获取项目路径。
        /// - .sln 项目：返回 .sln 文件路径
        /// - Open Folder 项目（CMake 等无 .sln）：返回工作区根目录（solutionDir）
        /// 在 VS 2019+ 中，GetSolutionInfo 对 Open Folder 会在 solutionDir 中返回工作区根目录。
        /// </summary>
        private static string? GetSolutionPathFromIVsSolution()
        {
            try
            {
                var vsSolution = Microsoft.VisualStudio.Shell.Package.GetGlobalService(typeof(SVsSolution)) as IVsSolution;
                if (vsSolution == null)
                    return null;

                int hr = vsSolution.GetSolutionInfo(out string solutionDir, out string solutionFile, out string _);
                Logger.Info($"[Workspace] IVsSolution.GetSolutionInfo → HR=0x{hr:X8}, dir=[{solutionDir ?? "(null)"}], file=[{solutionFile ?? "(null)"}]");

                if (hr != VSConstants.S_OK)
                {
                    Logger.Warn($"[Workspace] IVsSolution.GetSolutionInfo 返回非 S_OK: 0x{hr:X8}");
                    return null;
                }

                // .sln 项目优先返回 .sln 文件路径
                if (!string.IsNullOrWhiteSpace(solutionFile))
                {
                    Logger.Info($"[Workspace]  IVsSolution → .sln 项目: {solutionFile}");
                    return solutionFile;
                }

                // Open Folder 项目：solutionFile 为空，回退到 solutionDir
                if (!string.IsNullOrWhiteSpace(solutionDir))
                {
                    string dir = solutionDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    Logger.Info($"[Workspace]  IVsSolution → Open Folder 项目: {dir}");
                    return dir;
                }

                Logger.Info("[Workspace] IVsSolution 未发现项目路径");
                return null;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Workspace] IVsSolution.GetSolutionInfo 失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 通过 DTE 接口获取项目路径（回退方案，当 IVsSolution 不可用时）。
        /// 顺序：Solution.FullName → Solution.Properties("Path") → 首个项目父目录
        /// </summary>
        private static string? GetSolutionPathFromDTE(EnvDTE.DTE? dte)
        {
            if (dte?.Solution == null || !dte.Solution.IsOpen)
                return null;

            var solution = dte.Solution;

            // ── A) Solution.FullName（.sln 文件路径）──
            try
            {
                string? fullName = solution.FullName;
                if (!string.IsNullOrWhiteSpace(fullName))
                {
                    Logger.Info($"[Workspace] DTE Solution.FullName: {fullName}");
                    return fullName;
                }
            }
            catch { }

            // ── B) Solution.Properties("Path") ──
            try
            {
                var pathProp = solution.Properties?.Item("Path");
                if (pathProp?.Value is string folderPath && !string.IsNullOrWhiteSpace(folderPath))
                {
                    Logger.Info($"[Workspace] DTE Solution.Properties(\"Path\"): {folderPath}");
                    return folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }
            }
            catch { }

            // ── C) 首个项目的父目录 ──
            try
            {
                var projects = solution.Projects;
                if (projects != null && projects.Count > 0)
                {
                    foreach (EnvDTE.Project project in projects)
                    {
                        try
                        {
                            string? fullName = project?.FullName;
                            if (!string.IsNullOrWhiteSpace(fullName))
                            {
                                string? dir = Path.GetDirectoryName(fullName);
                                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                                {
                                    Logger.Info($"[Workspace] DTE Project.FullName 推断: {dir}");
                                    return dir;
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            return null;
        }

        /// <summary>
        /// 订阅 Microsoft.VisualStudio.Shell.Events.SolutionEvents（推荐 VSSDK 方式）。
        /// OnAfterOpenSolution / OnAfterCloseSolution 用于 .sln 项目；
        /// OnAfterOpenFolder / OnAfterCloseFolder 用于 Open Folder / CMake 项目。
        /// 这与 DTE SolutionEvents 不同——后者仅在 .sln 打开时触发。
        /// </summary>
        private async Task WireSolutionEventsAsync()
        {
            try
            {
                await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                // .sln 项目
                SolutionEvents.OnAfterOpenSolution += OnAfterOpenSolution;
                SolutionEvents.OnAfterCloseSolution += OnAfterCloseSolution;

                // Open Folder / CMake 项目
                SolutionEvents.OnAfterOpenFolder += OnAfterOpenFolder;
                SolutionEvents.OnAfterCloseFolder += OnAfterCloseFolder;

                Logger.Info("[会话] SolutionEvents 监听已注册（覆盖 .sln 和 Open Folder / CMake）");
            }
            catch (Exception ex)
            {
                Logger.Error("[会话] 注册解决方案事件失败", ex);
            }
        }

        // ── .sln 事件处理 ──
        // 记录事件到达时刻，便于与 webview.unloaded / control.unloaded 日志对照，
        // 判断「控件被卸载」是否由解决方案切换引起。
        private void OnAfterOpenSolution(object sender, OpenSolutionEventArgs e)
        {
            Logger.Info("[WebViewLifecycle] solutionEvent.afterOpenSolution");
            OnSolutionOpened();
        }

        private void OnAfterCloseSolution(object sender, EventArgs e)
        {
            Logger.Info("[WebViewLifecycle] solutionEvent.afterCloseSolution");
            OnSolutionClosed();
        }

        // ── Open Folder / CMake 事件处理 ──
        private void OnAfterOpenFolder(object sender, FolderEventArgs e)
        {
            Logger.Info($"[会话] OnAfterOpenFolder: {e.FolderPath}");
            OnSolutionOpened();
        }
        private void OnAfterCloseFolder(object sender, FolderEventArgs e)
        {
            Logger.Info($"[会话] OnAfterCloseFolder: {e.FolderPath}");
            OnSolutionClosed();
        }

        /// <summary>
        /// 用户打开解决方案时：
        /// 1) 同一解决方案被重载（VS 检测到 .sln/.slnx/.csproj 被外部修改）→ 保留内存中的对话，只同步配置；
        /// 2) 任务执行中 → 只记录意图，任务收尾后再切换；
        /// 3) 确实切换到另一个解决方案 → 保存当前对话并加载新解决方案的对话。
        /// <para>
        /// 历史缺陷：旧实现不区分 1 和 3，一律「保存 → 清空 → 从磁盘重载」。
        /// 当 AI 改写解决方案文件触发 VS 重载时，正在执行的对话会被磁盘上的半截快照替换，
        /// 界面回滚到任务执行前，而后台 Agent 仍在继续跑（并写进已被替换的状态）。
        /// </para>
        /// </summary>
        private void OnSolutionOpened()
        {
            // SolutionEvents 由 VS 在 UI 线程触发，因此这里可以同步解析路径。
            // 路径解析必须同步完成：一旦把「解析 → 判定是否运行中」拆到异步续体里，
            // 判定就会晚于任务收尾，出现「刚跑完的任务被当场重载成磁盘快照」的竞态。
            string? newPath = ResolveSolutionPathOnMainThread();

            if (IsRunInProgress())
            {
                _pendingSolutionChange = PendingSolutionChange.Opened;
                _pendingSolutionPath = newPath;
                Logger.Info($"[会话] 任务执行中收到解决方案打开事件，延后到任务收尾: → {newPath ?? "(无)"}");
                return;
            }

            if (SolutionIdentity.IsSame(newPath, _boundSolutionPath))
            {
                _solutionPath = newPath;
                Logger.Info($"[会话] 同一解决方案重载，保留当前对话（不保存、不清空、不重载）: {newPath}");

                // 配置同步含异步 IO（GetDialogPage / Unified Settings），推到 JTF，
                // 避免把 VS 的解决方案事件回调阻塞在 UI 线程上。
                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    try
                    {
                        await SyncApiSettingsAfterSolutionChangeAsync();
                        ShowTransientStatus(LocalizationService.Instance["status.solutionReloaded"]);
                    }
                    catch (Exception ex)
                    {
                        Logger.Error("[会话] 同一解决方案重载后同步配置失败", ex);
                    }
                });
                return;
            }

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await SyncApiSettingsAfterSolutionChangeAsync();

                    // 先把当前对话存回它自己的解决方案文件，再切到新路径
                    SaveCurrentSession();
                    await SwitchConversationToSolutionAsync(newPath);
                }
                catch (Exception ex)
                {
                    Logger.Error("[会话] 切换解决方案时出错", ex);
                }
            });
        }

        /// <summary>
        /// 用户关闭解决方案时：保存当前对话并切换到「无解决方案」状态。
        /// 任务执行中只记录意图，不保存也不清空——否则会把运行中的对话替换成磁盘快照。
        /// </summary>
        private void OnSolutionClosed()
        {
            if (IsRunInProgress())
            {
                _pendingSolutionChange = PendingSolutionChange.Closed;
                _pendingSolutionPath = null;
                Logger.Info("[会话] 任务执行中收到解决方案关闭事件，暂不保存/清空，等任务收尾");
                return;
            }

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    SaveCurrentSession();
                    await SwitchConversationToSolutionAsync(null);
                    Logger.Info("[会话] 对话已清空（解决方案已关闭）");
                }
                catch (Exception ex)
                {
                    Logger.Error("[会话] 关闭解决方案时出错", ex);
                }
            });
        }

        /// <summary>
        /// 把对话切换到指定解决方案（null = 无解决方案，写 _unsaved.json）。
        /// 调用方负责在此之前把旧解决方案的对话保存好。
        /// </summary>
        private async Task SwitchConversationToSolutionAsync(string? newPath)
        {
            _solutionPath = newPath;
            _boundSolutionPath = newPath;
            ResetFileChangeTrackingForConversationSwitch();

            // ── 重置浏览器状态，切换解决方案时强制全量刷新 ──
            _browserInitialized = false;

            await LoadAndShowAsync();
            Logger.Info($"[会话] 对话已切换到解决方案: {newPath ?? "(无)"}");
        }

        /// <summary>
        /// 任务收尾后应用执行期间被延后的解决方案事件。
        /// 「关闭 + 重新打开同一解决方案」在这里被识别为重载并直接丢弃。
        /// 必须在 UI 线程调用。
        /// </summary>
        private async Task ApplyPendingSolutionChangeIfAnyAsync()
        {
            var kind = _pendingSolutionChange;
            if (kind == PendingSolutionChange.None) return;

            string? path = _pendingSolutionPath;
            _pendingSolutionChange = PendingSolutionChange.None;
            _pendingSolutionPath = null;

            Logger.Info($"[会话] 任务已收尾，应用延后的解决方案事件: kind={kind}, path={path ?? "(无)"}");

            try
            {
                if (kind == PendingSolutionChange.Opened)
                {
                    if (SolutionIdentity.IsSame(path, _boundSolutionPath))
                    {
                        _solutionPath = path;
                        Logger.Info($"[会话] 延后事件为同一解决方案重载，保留当前对话: {path}");
                        ShowTransientStatus(LocalizationService.Instance["status.solutionReloaded"]);
                        return;
                    }

                    await SyncApiSettingsAfterSolutionChangeAsync();
                    SaveCurrentSession();
                    await SwitchConversationToSolutionAsync(path);
                    return;
                }

                // Closed
                SaveCurrentSession();
                await SwitchConversationToSolutionAsync(null);
                Logger.Info("[会话] 延后的解决方案关闭已应用，对话已清空");
            }
            catch (Exception ex)
            {
                Logger.Error("[会话] 应用延后的解决方案事件失败", ex);
            }
        }

        /// <summary>
        /// 在 UI 线程解析当前解决方案/工作区路径（不修改 <see cref="_solutionPath"/>）。
        /// IVsSolution / DTE 都是 UI 线程服务，调用方必须已切到主线程。
        /// </summary>
        private static string? ResolveSolutionPathOnMainThread()
        {
            var path = GetSolutionPathFromIVsSolution();
            if (string.IsNullOrEmpty(path))
            {
                // DTE 是只读回退路径：宿主未提供该服务（如单元测试）时必须安静降级
                try
                {
                    var dte = Package.GetGlobalService(typeof(EnvDTE.DTE)) as EnvDTE.DTE;
                    path = GetSolutionPathFromDTE(dte);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[Workspace] DTE 回退失败: {ex.GetType().Name}: {ex.Message}");
                }
            }

            Logger.Info($"[Workspace] 解析解决方案路径: {path ?? "(无)"}");
            return path;
        }

        /// <summary>
        /// 解决方案变化后重新同步持久化设置（API Key / 端点 / 模型可能已被改过）。
        /// 与原 OnSolutionOpened 内联逻辑一致，抽出以便「同一解决方案重载」也能复用。
        /// </summary>
        private async Task SyncApiSettingsAfterSolutionChangeAsync()
        {
            if (_package == null) return;

            var persistedOptions = await _package.LoadPersistedOptionsAsync();
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            string? oldApiKey = _options?.ApiKey;
            string? oldCustomApiKey = _options?.CustomApiKey;
            string? oldModel = _options?.SelectedModel;
            string? oldBaseUrl = _options?.ApiBaseUrl;
            string? oldCustomModel = _options?.CustomModelName;
            string? oldActiveCustomModel = _options?.ActiveCustomModel;
            string? oldModelSource = _options?.ActiveModelSource;
            string? oldCustomEndpointsData = _options?.CustomEndpointsData;
            string? oldActiveCustomEndpointId = _options?.ActiveCustomEndpointId;
            bool oldThinking = _options?.IsThinkingEnabled ?? true;
            string? oldEffort = _options?.ReasoningEffort;

            _options = persistedOptions;
            RefreshCoreControlsFromSettings();

            bool apiConfigChanged =
                _apiService == null ||
                !string.Equals(oldApiKey, _options.ApiKey, StringComparison.Ordinal) ||
                !string.Equals(oldCustomApiKey, _options.CustomApiKey, StringComparison.Ordinal) ||
                !string.Equals(oldModel, _options.SelectedModel, StringComparison.Ordinal) ||
                !string.Equals(oldBaseUrl, _options.ApiBaseUrl, StringComparison.Ordinal) ||
                !string.Equals(oldCustomModel, _options.CustomModelName, StringComparison.Ordinal) ||
                !string.Equals(oldActiveCustomModel, _options.ActiveCustomModel, StringComparison.Ordinal) ||
                !string.Equals(oldModelSource, _options.ActiveModelSource, StringComparison.Ordinal) ||
                !string.Equals(oldCustomEndpointsData, _options.CustomEndpointsData, StringComparison.Ordinal) ||
                !string.Equals(oldActiveCustomEndpointId, _options.ActiveCustomEndpointId, StringComparison.Ordinal) ||
                oldThinking != _options.IsThinkingEnabled ||
                !string.Equals(oldEffort, _options.ReasoningEffort, StringComparison.Ordinal);

            if (apiConfigChanged)
            {
                Logger.Info("[Settings] 解决方案打开后同步 API 配置，重建 API 服务");
                InitializeApiService();
            }

            RecordRuntimeSettingsApplied();
        }

        /// <summary>
        /// 短暂显示一条状态提示，之后自动恢复为「就绪」。
        /// 事件可能来自后台线程，内部统一封送到 UI 线程。
        /// </summary>
        private void ShowTransientStatus(string text, int durationMs = 4000)
        {
            if (string.IsNullOrEmpty(text)) return;

            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.InvokeAsync(() => ShowTransientStatus(text, durationMs));
                return;
            }

            StatusLabel.Text = text;
            _ = Task.Delay(durationMs).ContinueWith(t =>
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (!IsRunInProgress() && string.Equals(StatusLabel.Text, text, StringComparison.Ordinal))
                        StatusLabel.Text = LocalizationService.Instance["status.ready"];
                });
            });
        }


        /// <summary>
        /// 加载当前解决方案的会话并刷新界面。磁盘读取与 JSON 反序列化切到线程池，
        /// UI 线程只保留控件字段更新、消息同步和 WebView 导航。
        /// </summary>
        private async Task LoadAndShowAsync()
        {
            var requestedSequence = Interlocked.Increment(ref _loadAndShowSequence);

            while (true)
            {
                var pending = Volatile.Read(ref _loadAndShowTask);
                if (pending != null && !pending.IsCompleted)
                {
                    // 启动加载、解决方案切换和会话切换可能几乎同时触发。
                    // WebView2 环境只允许初始化一次，后续请求必须等当前加载结束，
                    // 否则会像旧实现一样把“切换解决方案”复用成启动时的 _unsaved 加载。
                    await pending;
                    continue;
                }

                if (requestedSequence != Volatile.Read(ref _loadAndShowSequence))
                {
                    // 已有更新的加载请求排队；跳过旧请求，由最新请求负责最终状态。
                    return;
                }

                var next = LoadAndShowCoreAsync();
                var previous = Interlocked.CompareExchange(ref _loadAndShowTask, next, pending);
                if (!ReferenceEquals(previous, pending))
                {
                    continue;
                }

                try
                {
                    await next;
                    return;
                }
                finally
                {
                    if (ReferenceEquals(Volatile.Read(ref _loadAndShowTask), next))
                        Volatile.Write(ref _loadAndShowTask, Task.CompletedTask);
                }
            }
        }

        private async Task LoadAndShowCoreAsync()
        {
            _messagesHtml.Clear();
            _lastRenderedMessagesLength = 0;

            // 索引、活跃会话和 UI 树都是同步磁盘/JSON 操作，放到线程池执行；
            // 否则首次打开工具窗口或启动自动恢复时会在 await WebView2 之前直接卡住 UI 线程。
            string? solutionPath = _solutionPath;
            var (sessionsContainer, activeSession) = await Task.Run(() =>
            {
                var container = ChatPersistenceService.LoadSessions(solutionPath);
                var active = ResolveActiveSession(container);
                if (active != null)
                    ChatPersistenceService.LoadSessionInto(solutionPath, active);
                return (container, active);
            }).ConfigureAwait(true);
            _sessionsContainer = sessionsContainer;
            _activeSession = activeSession;

            // 记录「这份对话属于哪个解决方案」：解决方案事件处理靠它识别「同一解决方案重载」。
            _boundSolutionPath = solutionPath;

            // 如果没有会话，创建默认会话
            if (_activeSession == null)
            {
                _activeSession = CreateNewSessionInternal();
                _sessionsContainer.Sessions.Add(_activeSession);
                _sessionsContainer.ActiveSessionId = _activeSession.Id;
            }

            // ── 修复：启动恢复/解决方案切换后同步会话上下文，避免记忆写入 session\_default ──
            SyncActiveSessionToBuiltInTools();

            // 加载活跃会话的消息
            _messages.Clear();
            _contextManager.Clear();
            ClearEditTransientState();

            // 统一快照：LoadSessionInto 已做旧格式惰性迁移，这里直接取 History；
            // 仍为 null（空会话）时给一个空快照兜底，后续恢复逻辑无需判空。
            var activeSnapshot = _activeSession.History ?? new SessionHistorySnapshot();

            // 新快照有条目，或存在有效树数据，都算「有数据」。
            // 注意不能再直接读旧字段：改造后保存只写 History，旧字段恒为空。
            bool hasData = (activeSnapshot is { Entries.Count: > 0 })
                        || !string.IsNullOrWhiteSpace(_activeSession.EffectiveTreeDataJson);

            if (hasData)
            {
                Logger.Info($"[Render] LoadConversation: 从会话 '{_activeSession.Title}' 加载数据 "
                    + $"(entries={activeSnapshot?.Entries.Count ?? 0}, "
                    + $"hasTree={!string.IsNullOrWhiteSpace(_activeSession.EffectiveTreeDataJson)})");

                // ── 从快照中的树数据恢复树状结构（UI 展示用）──
                if (!string.IsNullOrWhiteSpace(activeSnapshot?.TreeDataJson))
                {
                    string treeDataJson = activeSnapshot!.TreeDataJson!;
                    ConversationTree? restoredTree = null;
                    int restoredNodeCount = 0;
                    string? restoreError = null;
                    await Task.Run(() =>
                    {
                        try
                        {
                            var treeData = System.Text.Json.JsonSerializer.Deserialize<TreePersistenceData>(
                                treeDataJson,
                                new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
                            if (treeData != null)
                            {
                                restoredTree = ConversationTree.Deserialize(treeData);
                                restoredNodeCount = treeData.Nodes.Count;
                            }
                        }
                        catch (Exception ex)
                        {
                            restoreError = ex.Message;
                        }
                    }).ConfigureAwait(true);

                    if (restoreError != null)
                    {
                        Logger.Warn($"[Tree] LoadConversation TreeData 反序列化失败: {restoreError}");
                    }
                    else if (restoredTree != null)
                    {
                        try
                        {
                            _tree = restoredTree;
                            SyncMessagesFromTree();
                            Logger.Info($"[Tree] LoadConversation 从 TreeData 恢复 (节点数: {restoredNodeCount})");
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"[Tree] LoadConversation TreeData 反序列化失败: {ex.Message}");
                        }
                    }
                }

                // ── 从同一快照恢复完整上下文（含 tool_calls/reasoning/system）──
                if (activeSnapshot is { Entries.Count: > 0 })
                {
                    try
                    {
                        await Task.Run(() => _contextManager.Restore(activeSnapshot)).ConfigureAwait(true);
                        Logger.Info($"[Context] 从快照恢复上下文成功 ({activeSnapshot.Entries.Count} 条条目, "
                            + $"turnCount={_contextManager.TurnCount}, estimatedTokens={_contextManager.EstimatedTokens})");

                        // 修复旧版会话：条目可能不含视觉 user 轮次，导致恢复后没有 user 上下文。
                        if (_contextManager.TurnCount == 0 && _tree != null)
                            RebuildContextFromTree();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"[Context] 从快照恢复上下文失败，回退到树重建: {ex.Message}", ex);
                        // 回退：从树节点重建上下文（不含 tool_calls，但 user/assistant 可用）
                        RebuildContextFromTree();
                        StatusLabel.Text = LocalizationService.Instance["status.contextRestoreFailed"];
                    }
                }
                else
                {
                    // 快照为空时，从树节点重建上下文（简易对话无 tool_calls 场景）
                    RebuildContextFromTree();
                    Logger.Info("[Context] 快照为空，从树节点重建上下文");
                }
            }

            // ── 上次执行未正常收尾？（VS 被强杀 / 窗口在任务执行中被重建）──
            // 必须显式告知并清理，否则界面会停在「生成中」，而磁盘上又没有最终答复。
            bool interruptedRunRecovered = false;
            if (_activeSession.ActiveRun != null)
            {
                var run = _activeSession.ActiveRun;
                Logger.Warn($"[会话] 检测到上次执行未正常收尾: agent={run.AgentType}, " +
                    $"turn={run.TurnId}, started={run.StartedAt:O}；按「已中断」处理");

                foreach (var msg in _messages)
                {
                    if (msg.IsStreaming) msg.IsStreaming = false;
                }

                // 会话文件只在任务开始/收尾时落盘，执行中的输出只存在于快照里。
                // 有快照就补成一条「未完成」助手消息，让用户看到已经产出的内容并可直接重试。
                // 注意顺序：先恢复再清标记——若在两者之间被再次强杀，标记还在，下次仍会尝试恢复。
                if (TryRestoreInflightSnapshot(_activeSession))
                {
                    // 树已被改写（追加了恢复消息），上下文保持磁盘上的权威状态不变：
                    // 未完成的半截输出不进入 API 历史，避免污染后续请求。
                    Logger.Info("[会话] 已用执行中快照补回未完成的助手消息");
                }

                _activeSession.ActiveRun = null;
                interruptedRunRecovered = true;
            }

            // 没有消息则显示欢迎语
            if (_messages.Count == 0)
            {
                bool hasApiKey = _options != null && !string.IsNullOrEmpty(_options.ApiKey);
                string welcomeContent = hasApiKey ? WelcomeMessage : ApiKeyMissingMessage;

                var welcomeMsg = new ChatMessage
                {
                    Role = "assistant",
                    Content = welcomeContent,
                    Timestamp = DateTime.Now,
                    IsRendered = true,
                };
                _messages.Add(welcomeMsg);
                Logger.Info(hasApiKey ? "[Render] 添加欢迎语" : "[Render] 添加欢迎语 + API密钥缺失警告");
            }

            // 填充会话下拉框
            PopulateSessionComboBox();

            // ── 从会话恢复累计 Cache 统计 ──
            RestoreCacheStatsFromSession();

            // ── WebView2 只能初始化一次，切换解决方案时只刷新页面内容 ──
            if (_webViewInitialized)
            {
                Logger.Info("[Render] WebView2 已初始化，直接刷新页面内容");
                RebuildMessagesHtml();
                // ── 重置页面就绪标志，防止 RebuildPanelsWhenPageReadyAsync 使用旧页面状态 ──
                // 若 _browserInitialized 为 false（如 OnSolutionClosed 后），UpdateBrowser 会做全量刷新
                // 此时必须重置 _pageReady 并清空 _createdPlanIds，确保面板重建等待新页面加载完成
                if (!_browserInitialized)
                {
                    _pageReady = false;
                    lock (_lock) { _createdPlanIds.Clear(); }
                }
                UpdateBrowser();
                // ── 重建持久化的任务面板 ──
                _ = RebuildPanelsWhenPageReadyAsync();
            }
            else
            {
                // ── 抑制 CoreWebView2InitializationCompleted 中的 UpdateBrowser ──
                // 事件在 EnsureCoreWebView2Async 期间同步触发，但其 RunAsync 延迟执行
                // 会覆盖此处的显式 UpdateBrowser，导致面板丢失。
                _suppressWebViewUpdate = true;
                bool initSuccess = await InitializeWebViewAsync();
                _webViewInitialized = initSuccess;

                if (initSuccess)
                {
                    // ── 显式构建 HTML 并全量加载到 WebView ──
                    // 使用 session 数据重建消息 HTML，重置初始化标志强制 NavigateToString
                    // 全量替换路径（而非增量追加），避免与事件处理器中的空白页面重复。
                    RebuildMessagesHtml();
                    _browserInitialized = false;
                    _pageReady = false;  // 重置页面就绪标志，等待新页面加载完成
                    UpdateBrowser();
                    // ── 重建持久化的任务面板 ──
                    _ = RebuildPanelsWhenPageReadyAsync();
                }
                else
                {
                    // ── 初始化失败：显示错误状态并确保抑制标志被重置 ──
                    Logger.Error("[Render] WebView2 初始化失败，聊天窗口将以降级模式运行");
                }
                // ── 无论成功与否，重置抑制标志 ──
                _suppressWebViewUpdate = false;
            }

            // 中断标记已清理：落盘一次，避免每次加载都重复提示。
            // 提示放在渲染之后，防止被上面的初始化流程覆盖状态栏。
            if (interruptedRunRecovered)
            {
                SaveCurrentSession();
                ShowTransientStatus(LocalizationService.Instance["status.runInterrupted"], 8000);
            }
        }


        /// <summary>
        /// 初始化 WebView2 环境。返回 true 表示初始化成功。
        /// 包含重试逻辑：首次失败后，使用默认用户数据文件夹路径重试一次。
        /// ReSharper 等第三方扩展可能通过环境变量或注册表设置影响 WebView2 运行时发现，
        /// 显式指定 browserExecutableFolder 可提高初始化成功率。
        /// </summary>
        private async Task<bool> InitializeWebViewAsync()
        {
            // 控件仍存活且 CoreWebView2 就绪：无需重复初始化。
            // 注意：不能用 ChatWebView?.CoreWebView2 != null 判断——控件被视觉树卸载后
            // 该访问会抛异常或返回已失效实例，导致重建被误跳过。
            if (TryGetLiveCoreWebView(out _))
            {
                Logger.Info("[Render] CoreWebView2 已初始化，跳过重复初始化");
                return true;
            }

            // 同一控件生命周期内，EnsureCoreWebView2Async 只能用一个 Environment。
            // 启动加载和解决方案切换可能并发到达，这里把初始化收敛为单个 Task。
            var initializationTask = _webViewInitializationTask;
            if (initializationTask == null)
            {
                initializationTask = InitializeWebViewCoreAsync();
                _webViewInitializationTask = initializationTask;
            }

            bool success = await initializationTask;
            if (!success && ReferenceEquals(initializationTask, _webViewInitializationTask))
            {
                _webViewInitializationTask = null;
            }

            return success;
        }

        private async Task<bool> InitializeWebViewCoreAsync()
        {
            // 控件已存活且环境就绪则直接复用；失效控件由 TryGetLiveCoreWebView 拦截
            if (TryGetLiveCoreWebView(out _))
            {
                return true;
            }

            string userDataFolder = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeepSeekVS", "WebView2");

            Microsoft.Web.WebView2.Core.CoreWebView2Environment environment;
            try
            {
                Logger.Info($"[Render] 开始初始化 WebView2 CoreWebView2 环境 (userDataFolder={userDataFolder})");
                environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Render] 创建 WebView2 环境失败: {ex.GetType().Name}: {ex.Message}");
                try
                {
                    Logger.Info("[Render] 回退使用默认 WebView2 环境参数...");
                    environment = await CoreWebView2Environment.CreateAsync();
                }
                catch (Exception ex2)
                {
                    Logger.Error($"[Render] WebView2 环境创建失败: {ex2.GetType().Name}: {ex2.Message}");
                    ShowWebView2InitializationError(ex2);
                    return false;
                }
            }

            try
            {
                _webView2Environment ??= environment;

                await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (_disposed)
                    return false;

                TryEnableWindowedWebViewForCaptureProtection();

                // ── 捕获局部引用，避免 await 期间字段被换掉导致「撕裂读」──
                // 上面的 environment 创建是真正的异步让出点；期间重建路径可能已把
                // ChatWebView 字段换成一个新控件（甚至释放了旧控件）。
                // 若此处直接读字段，可能把 EnsureCoreWebView2Async 打到一个已释放的实例上，
                // 在其内部 InitializeController 抛 NullReferenceException(0x80004003)。
                var target = ChatWebView;
                if (target == null)
                {
                    Logger.Warn("[Render] 初始化时控件字段为 null，放弃本次初始化");
                    return false;
                }

                await target.EnsureCoreWebView2Async(_webView2Environment);

                // await 之后重新校验：控件若已被替换，则本次初始化结果对当前控件无效
                if (!ReferenceEquals(target, ChatWebView))
                {
                    Logger.Warn("[Render] 初始化期间控件实例已被替换，丢弃本次初始化结果");
                    return TryGetLiveCoreWebView(out _);
                }

                Logger.Info("[Render] CoreWebView2 环境初始化成功");
                // 用存活探测判定结果：控件若在此期间失效，直接访问 CoreWebView2 会抛异常
                return TryGetLiveCoreWebView(out _);
            }
            catch (Exception ex)
            {
                Logger.Error($"[Render] WebView2 初始化失败: {ex.GetType().Name}: {ex.Message}");
                if (TryGetLiveCoreWebView(out _))
                {
                    Logger.Info("[Render] CoreWebView2 已在初始化过程中完成，按成功处理");
                    return true;
                }

                ShowWebView2InitializationError(ex);
                return false;
            }
        }

        private static string? TryGetWebView2RuntimeVersion()
        {
            try
            {
                var version = CoreWebView2Environment.GetAvailableBrowserVersionString(null);
                return string.IsNullOrWhiteSpace(version) ? null : version;
            }
            catch (WebView2RuntimeNotFoundException)
            {
                return null;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Render] 探测 WebView2 Runtime 失败: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        private void ShowWebView2InitializationError(Exception error)
        {
            var runtimeVersion = TryGetWebView2RuntimeVersion();
            if (runtimeVersion == null)
            {
                var architecture = Environment.Is64BitProcess ? "x64" : "x86";
                var missingTemplate = LocalizationService.Instance["status.webView2RuntimeMissing"];
                if (missingTemplate.StartsWith("["))
                    missingTemplate = "WebView2 Runtime {0} not detected. Please install the Evergreen {0} runtime.";

                StatusLabel.Text = string.Format(missingTemplate, architecture);
                return;
            }

            var failedTemplate = LocalizationService.Instance["status.webView2InitializationFailed"];
            if (failedTemplate.StartsWith("["))
                failedTemplate = "WebView2 Runtime {1} detected, but initialization failed: {0}";

            StatusLabel.Text = string.Format(failedTemplate, error.Message, runtimeVersion);
        }

        #endregion
    }
}
