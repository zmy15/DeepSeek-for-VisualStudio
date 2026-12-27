using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using DeepSeek_v4_for_VisualStudio.Services.Providers;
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
using System.Windows.Media.Imaging;

namespace DeepSeek_v4_for_VisualStudio.View
{
    /// <summary>
    /// DeepSeek Chat 主控件，对标共享项目 ucChat。
    /// 宿主 WebView2（Chromium），采用增量渲染模式：
    /// - 首次加载使用 NavigateToString 构建完整页面
    /// - 后续消息通过 PostWebMessageAsString 非阻塞推送增量更新
    /// - 流式输出时通过 BuildStreamUpdateJson 实时更新 DOM，消除全页刷新闪烁
    /// </summary>
    public partial class DeepSeekChatControl : System.Windows.Controls.UserControl, IDisposable
    {
        /// <summary>
        /// 模型下拉框条目：携带来源（官方 / 自定义端点），
        /// 同名模型可并存并可区分，选中时按来源路由。
        /// </summary>
        internal sealed class ModelListItem
        {
            internal enum EntrySource
            {
                Official,
                Custom,
            }

            public string Model { get; }
            public EntrySource Source { get; }
            public string EndpointId { get; }
            public string EndpointName { get; }

            /// <summary>用户在「模型设置」里填写的展示名称；为空时回退到模型名。</summary>
            public string DisplayName { get; }

            private ModelListItem(
                string model,
                EntrySource source,
                string? displayName,
                string? endpointId = null,
                string? endpointName = null)
            {
                Model = model;
                Source = source;
                DisplayName = (displayName ?? string.Empty).Trim();
                EndpointId = (endpointId ?? string.Empty).Trim();
                EndpointName = (endpointName ?? string.Empty).Trim();
            }

            public static ModelListItem Official(string model, string? displayName = null)
                => new(model, EntrySource.Official, displayName);

            public static ModelListItem Custom(
                string model,
                string? displayName = null,
                string? endpointId = null,
                string? endpointName = null)
                => new(model, EntrySource.Custom, displayName, endpointId, endpointName);

            /// <summary>
            /// 下拉框显示文本：显示用户在设置里填写的展示名称（官方来自 /models 的 name），
            /// 没填写展示名称时才回退到原始模型名；自定义条目追加来源后缀以区分同名模型。
            /// 后缀实时读取本地化资源（而非构造时缓存），避免语言切换后残留旧语言；
            /// 注意 DisplayMemberPath 不会自动重新求值，切换语言仍需重建 ItemsSource。
            /// </summary>
            public string Display
            {
                get
                {
                    // 填写了展示名称就只显示它，避免下拉框里堆两个名字。
                    string label = DisplayName.Length > 0 ? DisplayName : Model;

                    return Source == EntrySource.Custom
                        ? (EndpointName.Length > 0
                            ? $"{label} · {EndpointName}{LocalizationService.Instance["chat.model.customSuffix"]}"
                            : label + LocalizationService.Instance["chat.model.customSuffix"])
                        : label;
                }
            }
        }

        /// <summary>
        /// 当前 Agent 流式输出的可变目标。引导消息插入时可切换到新的助手气泡。
        /// </summary>
        private sealed class AgentStreamingTarget
        {
            public int MessageIndex { get; set; }

            /// <summary>
            /// 创建气泡时该消息所属的轮次标识。消息列表被整体替换后，
            /// <see cref="MessageIndex"/> 会指向别的消息或越界，此时只能靠它重新定位。
            /// </summary>
            public string? TurnId { get; set; }
        }

        /// <summary>
        /// 任务执行期间到达的解决方案事件。运行中的对话状态不允许被保存/清空/重载，
        /// 因此这类事件只记录意图，等任务收尾后再统一应用。
        /// </summary>
        private enum PendingSolutionChange
        {
            /// <summary>无延后事件。</summary>
            None,

            /// <summary>打开（可能是同一解决方案重载，也可能是切换到另一个解决方案）。</summary>
            Opened,

            /// <summary>关闭解决方案。</summary>
            Closed,
        }

        #region Constants

        private static string WelcomeMessage => AiPrompts.WelcomeMessage;

        private static string ApiKeyMissingMessage => AiPrompts.ApiKeyMissingMessage;

        // 流式刷新的时间窗 / 增长阈值统一由 StreamFlushPolicy 提供（可单测），
        // 此处不再保留重复常量，避免两处调参漂移。

        #endregion

        #region Properties

        private DeepSeek_v4_for_VisualStudioPackage? _package;
        private DeepSeekOptionsPage? _options;
        private RuntimeSettingsSnapshot? _lastAppliedSettings;
        private DeepSeekProvider? _apiService;
        /// <summary>
        /// 当前生效的聊天 Provider（协议无关）。Agent 与流式请求均使用本字段；
        /// <see cref="_apiService"/> 仅在 OpenAI Chat 协议下有值，用于余额/计价等 DeepSeek 专有能力。
        /// </summary>
        private IChatCompletionProvider? _chatProvider;
        private WebSearchService? _webSearchService;
        private McpManagerService? _mcpManager;
        private BuiltInToolService? _builtInToolService;
        private SkillService? _skillService;
        private SkillDiscoveryResult? _skillDiscoveryResult;
        private AgentFactory? _agentFactory;
        private BaseAgent? _activeAgent;
        private AgentTaskPlan? _activePlan;
        private CancellationTokenSource? _currentStreamingCts;
        private static readonly long IdeShortcutDedupTicks = Math.Max(1L, Stopwatch.Frequency / 3);
        private long _lastDebugShortcutTimestamp;
        private long _lastViewCodeShortcutTimestamp;

        /// <summary>
        /// 线程安全地创建新的流式 CTS（先取消并释放旧的）。
        /// 返回新 CTS 的快照引用，调用方应使用返回值而非直接访问 _currentStreamingCts。
        /// </summary>
        private CancellationTokenSource CreateNewStreamingCts()
        {
            lock (_lock)
            {
                _currentStreamingCts?.Cancel();
                _currentStreamingCts?.Dispose();
                _currentStreamingCts = new CancellationTokenSource();
                return _currentStreamingCts;
            }
        }

        /// <summary>
        /// 线程安全地获取当前流式 CTS 的 Token。
        /// 如果 CTS 不存在则返回 CancellationToken.None。
        /// </summary>
        private CancellationToken GetStreamingToken()
        {
            lock (_lock)
            {
                return _currentStreamingCts?.Token ?? CancellationToken.None;
            }
        }

        /// <summary>
        /// 线程安全地取消当前流式操作。
        /// 取消会让仍在等待的审批请求失效（TCS 立即置位），因此同时清空审批显示队列。
        /// <para>
        /// 取消范围按会话收敛：优先取消当前显示会话的运行态；当前会话没有运行态时，
        /// 兜底取消唯一的活跃 run（A 阶段两者等价；方案 B 放开并发后语义自然正确，
        /// 不会因为误取消而杀掉别的会话正在跑的任务）。
        /// </para>
        /// </summary>
        private void CancelStreaming()
        {
            var run = GetRunBySessionId(_activeSession?.Id) ?? GetAnyActiveRun();

            lock (_lock)
            {
                if (run != null)
                {
                    try { run.Cts.Cancel(); }
                    catch (ObjectDisposedException)
                    {
                        // 该 run 已收尾并释放，视为已取消，无需再处理。
                    }
                }

                // 旧路径仍依赖控件级 CTS（非 Agent 的普通流式请求）：保留一次取消，避免漏取消。
                _currentStreamingCts?.Cancel();
            }

            ResetApprovalQueue();
        }

        /// <summary>
        /// 线程安全地释放当前流式 CTS。
        /// </summary>
        private void DisposeStreamingCts(CancellationTokenSource? expected = null)
        {
            lock (_lock)
            {
                if (expected != null && !ReferenceEquals(_currentStreamingCts, expected))
                    return;

                _currentStreamingCts?.Dispose();
                _currentStreamingCts = null;
            }
        }

        /// <summary>
        /// 预处理阶段收到停止请求时，统一复位生成状态。
        /// </summary>
        private bool TryCompleteCancelledGeneration(CancellationTokenSource requestCts)
        {
            if (!requestCts.IsCancellationRequested)
                return false;

            lock (_lock) { _isGenerating = false; }
            UpdateButtonsState();
            StatusLabel.Text = LocalizationService.Instance["status.stopped"];
            return true;
        }

        /// <summary>
        /// 当前是否有 Agent 任务在执行。
        /// <para>
        /// 解决方案事件（打开/关闭/重载）必须以它为准：运行中的对话状态是唯一权威副本，
        /// 一旦在此时保存并清空，就会把正在执行的对话回滚成磁盘上的半截快照。
        /// </para>
        /// </summary>
        private bool IsRunInProgress()
        {
            lock (_lock) return _isGenerating;
        }

        /// <summary>
        /// 把流式气泡锚定到指定下标对应的消息对象（同时记录轮次标识与停止按钮用的下标）。
        /// </summary>
        private void SetAgentStreamingTarget(int index)
        {
            lock (_lock)
            {
                _agentStreamingMsgIndex = index;
                _agentStreamingMessage =
                    (index >= 0 && index < _messages.Count) ? _messages[index] : null;
                _agentStreamingTurnId = _agentStreamingMessage?.TurnId;
                _currentStreamingMsgIndex = index;

                // 绑定该消息所属会话的运行态，后续流式写入据此判断「前台展示还是后台执行」。
                // 取不到 run（未注册运行态的旧路径）时保持 null，行为与改造前一致。
                _streamingRun = GetRunBySessionId(_activeSession?.Id);
            }
        }

        /// <summary>清除流式气泡锚点（任务开始前/收尾后调用）。</summary>
        private void ClearAgentStreamingTarget()
        {
            lock (_lock)
            {
                _agentStreamingMsgIndex = -1;
                _agentStreamingMessage = null;
                _agentStreamingTurnId = null;
                // 只解绑「页面锚点」，运行态自身的执行与内部缓冲不受影响。
                _streamingRun = null;
            }
        }

        /// <summary>
        /// 解析当前流式气泡在 <see cref="_messages"/> 中的有效下标。
        /// <para>
        /// 返回 -1 表示锚点已失效（消息列表被整体替换成从磁盘反序列化的新对象），
        /// 调用方必须跳过写回，而不是沿用旧下标去改别的消息。
        /// </para>
        /// </summary>
        private int ResolveAgentStreamingIndex()
        {
            lock (_lock)
            {
                var anchor = _agentStreamingMessage;
                if (anchor != null)
                {
                    if (_agentStreamingMsgIndex >= 0
                        && _agentStreamingMsgIndex < _messages.Count
                        && ReferenceEquals(_messages[_agentStreamingMsgIndex], anchor))
                    {
                        return _agentStreamingMsgIndex;
                    }

                    for (int i = 0; i < _messages.Count; i++)
                    {
                        if (ReferenceEquals(_messages[i], anchor))
                        {
                            _agentStreamingMsgIndex = i;
                            return i;
                        }
                    }

                    // 锚点脱离消息列表（会话切换/解决方案重载导致列表整体替换）：
                    // 不再静默丢弃内容，而是把控件缓冲转存进运行态并标记待同步，
                    // 由切回会话时的重绑定路径整页重建带回。
                    if (_streamingRun != null)
                    {
                        PreserveStreamingBuffersToRun();
                        _streamingRun.NeedsUiSync = true;
                        Logger.Warn(
                            $"[AgentStream] 流式气泡脱离当前消息列表，内容已转入运行态缓冲 (session={_streamingRun.SessionId})");
                    }
                    else
                    {
                        Logger.Warn(
                            $"[AgentStream] 流式气泡已脱离当前消息列表 (turn={_agentStreamingTurnId ?? "null"}), 跳过本次写回");
                    }

                    _agentStreamingMsgIndex = -1;
                    _agentStreamingMessage = null;
                    return -1;
                }

                // 兼容未锚定的早期路径：只能按原下标判断是否仍然有效
                if (_agentStreamingMsgIndex >= 0 && _agentStreamingMsgIndex < _messages.Count)
                    return _agentStreamingMsgIndex;

                return -1;
            }
        }

        /// <summary>
        /// 判定当前流式写入是否可以安全触达页面（即运行态属于当前显示会话）。
        /// <para>
        /// 没有关联运行态的旧路径返回 true，保持改造前行为；
        /// 方案 B 多会话并发时，这里就是「写页面还是只写模型」的唯一开关。
        /// </para>
        /// </summary>
        /// <returns>可以直接更新 DOM 时返回 true。</returns>
        private bool IsStreamingTargetForeground()
        {
            var run = _streamingRun;
            if (run == null) return true;

            var active = _activeSession;
            return active != null && string.Equals(run.SessionId, active.Id, StringComparison.Ordinal);
        }

        /// <summary>
        /// 把控件级流式缓冲转存进当前运行态，避免锚点失效或会话切换时内容被丢弃。
        /// <para>
        /// 转存后必须清空控件缓冲：它们只代表「当前页面正在流的内容」，转存后页面侧已无对应气泡，
        /// 继续保留会在切回时被当作仍在流的内容重复追加。
        /// </para>
        /// <para>调用方需持有 <see cref="_lock"/>。</para>
        /// </summary>
        private void PreserveStreamingBuffersToRun()
        {
            var run = _streamingRun;
            if (run == null) return;
            PreserveStreamingBuffersToRun(run);
        }

        /// <summary>
        /// 把控件级流式缓冲转存进指定运行态，避免锚点失效或会话切换时内容被丢弃。
        /// <para>
        /// 转存后必须清空控件缓冲：它们只代表「当前页面正在流的内容」，转存后页面侧已无对应气泡，
        /// 继续保留会在切回时被当作仍在流的内容重复追加。
        /// </para>
        /// <para>调用方需持有 <see cref="_lock"/>。</para>
        /// </summary>
        /// <param name="run">转存目标运行态；为 null 时直接返回。</param>
        private void PreserveStreamingBuffersToRun(AgentRun? run)
        {
            if (run == null) return;

            bool contentMoved = false;
            bool reasoningMoved = false;

            if (_streamingContent.Length > 0)
            {
                run.StreamingContent.Append(_streamingContent);
                _streamingContent.Clear();
                contentMoved = true;
            }

            if (_agentTimelineContent.Length > 0)
            {
                run.TimelineContent.Append(_agentTimelineContent);
                _agentTimelineContent.Clear();
            }

            if (_streamingReasoning.Length > 0)
            {
                run.StreamingReasoning.Append(_streamingReasoning);
                _streamingReasoning.Clear();
                reasoningMoved = true;
            }

            // pending 增量是主缓冲的尾部子集（同一 chunk 先追加主缓冲、再追加 pending），
            // 主缓冲已转存后再重复追加会把尾巴写成两份；只有主缓冲为空时才需要单独补转存
            // （例如正文刚被并入时间线的路径），否则仅清空。
            if (_pendingContentDelta.Length > 0)
            {
                if (!contentMoved)
                {
                    run.StreamingContent.Append(_pendingContentDelta);
                    contentMoved = true;
                }
                _pendingContentDelta.Clear();
            }

            if (_pendingReasoningDelta.Length > 0)
            {
                if (!reasoningMoved)
                {
                    run.StreamingReasoning.Append(_pendingReasoningDelta);
                    reasoningMoved = true;
                }
                _pendingReasoningDelta.Clear();
            }

            // 整页重建会重新推送完整推理，把游标归零才不会只推尾部。
            if (reasoningMoved)
                run.ReasoningFlushedLength = 0;
        }

        private string? _solutionPath;


        /// <summary>
        /// 当前内存中对话所绑定的解决方案路径（null = 内存里是「无解决方案」对话）。
        /// <para>
        /// 与 <see cref="_solutionPath"/> 的区别：它描述的是「这份对话属于谁」，
        /// 而不是「下一段对话写到哪个文件」。VS 因解决方案文件被修改而自动重载时，
        /// 会先 close 再 open；只有靠这个字段才能识别出「同一解决方案重载」，
        /// 从而跳过「保存 + 清空 + 从磁盘重载」，避免执行中的对话被磁盘快照覆盖。
        /// </para>
        /// </summary>
        private string? _boundSolutionPath;

        /// <summary>任务执行期间收到的解决方案事件（延后到任务收尾再应用）。</summary>
        private PendingSolutionChange _pendingSolutionChange;
        private string? _pendingSolutionPath;

        // ── 解决方案事件已订阅标记（通过 Microsoft.VisualStudio.Shell.Events.SolutionEvents）──

        private readonly List<ChatMessage> _messages = new();
        private readonly ConversationContextManager _contextManager = new();
        private readonly PendingAppendMessageStore _pendingAppendMessages = new();
        private string? _editingAppendMessageId;
        private string? _editingAppendMessageDraft;

        // ── 树状对话结构 ──
        private ConversationTree? _tree;

        /// <summary>上次同步给 BuiltInToolService 的对话分支键，用于避免重复归零轮次。</summary>
        private string? _lastSyncedBranchKey;

        private ContextCompressorService? _compressorService;
        private MemoryService? _memoryService;
        private bool _isGenerating;

        // ── Agent 运行态注册表（方案 A：会话切换不中断任务）──
        /// <summary>
        /// 按会话 Id 索引的活跃运行态。
        /// A 阶段最多一项（并发上限由 <see cref="TryRegisterRun"/> 控制）；
        /// 方案 B 放开并发后本表天然支持多项并存，无需改造结构。
        /// </summary>
        private readonly Dictionary<string, AgentRun> _runs = new(StringComparer.Ordinal);

        /// <summary>保护 <see cref="_runs"/> 的锁：流式回调可能来自后台线程，注册与移除必须串行。</summary>
        private readonly object _runsLock = new();
        private bool _discardContextOnNextSend;
        private string? _statusBeforeCompression;

        /// <summary>程序化填充会话下拉时抑制 SelectionChanged（P2 交互修复）。</summary>
        private bool _suppressSessionSelection;
        private bool _isRefreshingCoreControls;
        private string _webSearchEngine = "Off"; // "Off" | "DeepSeek" | "Baidu" | "Bing" | "DuckDuckGo"

        /// <summary>联网搜索下拉框各项对应的引擎 Id，与 <see cref="WebSearchEngineComboBox"/> 的显示文本一一对应。
        /// 官方 API 来源时首项为 DeepSeek（官方 Search/Fetch），自定义端点时不提供该项。</summary>
        private string[] _searchEngineIds = Array.Empty<string>();

        // ── 文件上传 ──
        private readonly List<string> _attachedFilePaths = new(); // 已选文件路径列表

        // ── 输入历史 ──
        private readonly List<string> _inputHistory = new();  // 已发送的消息历史
        private int _historyIndex = -1;                        // 当前浏览位置（-1=未浏览）
        private string? _savedCurrentInput;                    // 浏览前保存的当前输入
        private static readonly string _historyBaseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeepSeekVS", "history");

        /// <summary>根据解决方案路径计算历史文件路径（与会话存储同目录）</summary>
        private string GetInputHistoryFilePath()
        {
            Directory.CreateDirectory(_historyBaseDir);
            return StoragePaths.ProjectFilePath(_historyBaseDir, _solutionPath);
        }

        /// <summary>
        /// 加载持久化的输入历史（按项目隔离）。
        /// </summary>
        private void LoadInputHistory()
        {
            try
            {
                var filePath = GetInputHistoryFilePath();
                if (File.Exists(filePath))
                {
                    var json = File.ReadAllText(filePath, Encoding.UTF8);
                    var history = System.Text.Json.JsonSerializer.Deserialize<List<string>>(json);
                    if (history != null)
                    {
                        _inputHistory.Clear();
                        int start = history.Count > 100 ? history.Count - 100 : 0;
                        _inputHistory.AddRange(history.GetRange(start, history.Count - start));
                        Logger.Info($"[InputHistory] 已加载 {_inputHistory.Count} 条历史 → {Path.GetFileName(filePath)}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[InputHistory] 加载历史失败: {ex.Message}");
            }
        }

        /// <summary>输入历史写盘串行化通道，避免后台并发写同一文件导致内容截断。</summary>
        private readonly SemaphoreSlim _inputHistorySaveLock = new SemaphoreSlim(1, 1);

        /// <summary>
        /// 持久化保存输入历史（按项目隔离）。写盘走后台串行队列，不阻塞 UI 线程。
        /// </summary>
        /// <remarks>
        /// 由 <see cref="RecordInputHistory"/> 在发送消息的 UI 线程段调用；
        /// 同步写入在网络盘/慢盘上会拖慢发送（issue #139 同类问题），因此改为后台排队。
        /// JSON 与路径在调用线程生成快照，保证写入顺序与内存列表一致。
        /// </remarks>
        private void SaveInputHistory()
        {
            string filePath;
            string json;
            try
            {
                filePath = GetInputHistoryFilePath();
                json = System.Text.Json.JsonSerializer.Serialize(_inputHistory);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[InputHistory] 保存历史失败: {ex.Message}");
                return;
            }

            _ = Task.Run(async () =>
            {
                await _inputHistorySaveLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    var dir = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    File.WriteAllText(filePath, json, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[InputHistory] 保存历史失败: {ex.Message}");
                }
                finally
                {
                    _inputHistorySaveLock.Release();
                }
            });
        }

        /// <summary>
        /// 记录一条输入到历史（去重相邻重复，上限 100 条）。
        /// </summary>
        private void RecordInputHistory(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            // 去重：与上一条相同则不重复记录
            if (_inputHistory.Count > 0 && _inputHistory[_inputHistory.Count - 1] == text)
                return;
            _inputHistory.Add(text);
            if (_inputHistory.Count > 100)
                _inputHistory.RemoveAt(0);
            _historyIndex = -1;
            _savedCurrentInput = null;

            // 持久化保存
            SaveInputHistory();
        }

        /// <summary>
        /// 按方向浏览输入历史。由 InputTextBox_PreviewKeyDown 调用。
        /// </summary>
        private void NavigateInputHistory(int direction)
        {
            if (_inputHistory.Count == 0) return;

            // 首次浏览：保存当前输入框内容
            if (_historyIndex == -1)
            {
                _savedCurrentInput = InputTextBox.Text;
                _historyIndex = _inputHistory.Count;
            }

            _historyIndex += direction;

            if (_historyIndex < 0)
            {
                _historyIndex = 0;
                return;
            }

            if (_historyIndex >= _inputHistory.Count)
            {
                // 超出历史范围：恢复到浏览前的内容
                _historyIndex = -1;
                InputTextBox.Text = _savedCurrentInput ?? string.Empty;
                _savedCurrentInput = null;
                InputTextBox.CaretIndex = InputTextBox.Text.Length;
                return;
            }

            InputTextBox.Text = _inputHistory[_historyIndex];
            InputTextBox.CaretIndex = InputTextBox.Text.Length;
        }

        // ── 多会话支持 ──
        private SessionsContainer? _sessionsContainer;
        private ChatSession? _activeSession;

        // ── 防止重复释放 ──
        private bool _disposed;

        // ── 防止 VS 恢复布局与命令入口并发调用时重复初始化 ──
        private bool _isControlStarted;

        // ── 余额查询定时器 ──
        private System.Windows.Threading.DispatcherTimer? _balanceTimer;
        private BalanceResponse? _lastBalance;

        /// <summary>执行中快照定时器：任务执行期间周期性把已接收内容落盘，供崩溃/重建后恢复。</summary>
        private System.Windows.Threading.DispatcherTimer? _inflightSnapshotTimer;

        // ── 当前计价时段徽标 ──
        private System.Windows.Threading.DispatcherTimer? _pricingPeriodTimer;
        private bool? _lastPricingPeriodIsPeak;

        // ── 单次对话耗时 ──
        private readonly Stopwatch _conversationStopwatch = Stopwatch.StartNew();
        private System.Windows.Threading.DispatcherTimer? _conversationElapsedTimer;

        // ── Token 估算校准 ──
        // 注：同一次 usage 的去重标记已收敛到 ConversationContextManager 内部
        //     （_lastCalibratedPromptTokens），此处不再单独维护，避免两处标记各自为政。

        // ── 增量渲染状态（对标 Turbo ucChat） ──
        private bool _browserInitialized;
        /// <summary>页面 DOM + JS 完全就绪后才为 true</summary>
        private bool _pageReady;
        private bool _webViewInitialized;
        private Task<bool>? _webViewInitializationTask;
        private Microsoft.Web.WebView2.Core.CoreWebView2Environment? _webView2Environment;
        private Task _loadAndShowTask = Task.CompletedTask;
        private int _loadAndShowSequence;
        /// <summary>
        /// WebView2 控件（程序化创建，替代 XAML 中的 wv2:WebView2）。
        /// 不在 XAML 中声明以避免 ReSharper 等第三方扩展预加载不同版本的
        /// Microsoft.Web.WebView2.Wpf.dll 导致 XamlParseException (GitHub issue #18)。
        /// <para>
        /// 采用视觉托管（Composition）的 <see cref="Microsoft.Web.WebView2.Wpf.WebView2CompositionControl"/>。
        /// 触发原因：窗口式 WebView2 经 HwndHost 承载 Chromium 子 HWND，受 Win32「空域(airspace)」
        /// 限制，该子 HWND 恒定绘制在同一顶层窗口内所有 WPF 内容之上，不受 WPF z-order 约束；
        /// 因此聊天面板 pinned 或 VS 自动隐藏弹窗（如「Git 更改」）滑出时，聊天内容会覆盖其他
        /// VS 面板 (GitHub issue #31)。
        /// 修复方式：视觉托管控件不创建子 HWND，浏览器画面直接合成进 WPF 视觉树，
        /// 参与 VS Shell 的正常 z-order，其他面板可正确覆盖聊天窗口。
        /// </para>
        /// </summary>
        internal IWebView2 ChatWebView = null!;
        /// <summary>
        /// 窗口禁截屏环境兼容模式。该模式下改用 HWND 托管的窗口式 WebView2，
        /// 避免 CompositionControl 依赖 Windows Graphics Capture 而得到全黑画面。
        /// 代价是恢复 Win32 空域限制：其他 VS 浮动面板可能无法覆盖聊天内容。
        /// </summary>
        private bool _useWindowedWebView;
        /// <summary>是否已经尝试过窗口式回退；每个控件生命周期最多一次，避免反复重建。</summary>
        private bool _windowedFallbackAttempted;

        private FrameworkElement ChatWebViewElement =>
            (FrameworkElement)ChatWebView;
        /// <summary>抑制 CoreWebView2InitializationCompleted 中的 UpdateBrowser（由 LoadAndShowAsync 显式接管）</summary>
        private bool _suppressWebViewUpdate;
        private int _lastRenderedMessagesLength;
        private readonly StringBuilder _messagesHtml = new();

        /// <summary>当前正在流式输出的消息索引（-1 表示无）。用于停止时发送 streamEnd 以注入重试按钮。</summary>
        private int _currentStreamingMsgIndex = -1;

        // ── 线程安全 ──
        private readonly object _lock = new();

        // ── AI 自动标题生成 ──
        /// <summary>是否等待 AI 生成会话标题（首轮对话完成后触发）</summary>
        private bool _pendingAiTitle;
        /// <summary>第一条用户消息内容（用于 AI 摘要的输入）</summary>
        private string? _firstUserMessageForTitle;

        // ── Agent 运行态注册表辅助 ──

        /// <summary>
        /// 注册一个新的运行态。
        /// <para>
        /// A 阶段在此强制「同时只允许一个任务在跑」：已有活跃 run 时返回失败，
        /// 由调用方提示用户并放弃启动，避免出现两个任务并发改写同一批文件。
        /// 方案 B 放开并发时只需删除这段校验，注册表与后续链路均无需改动。
        /// </para>
        /// </summary>
        /// <param name="run">待注册的运行态，不能为 null。</param>
        /// <returns>注册成功返回 true；已存在其他活跃 run 时返回 false。</returns>
        private bool TryRegisterRun(AgentRun run)
        {
            if (run == null) return false;

            lock (_runsLock)
            {
                foreach (var existing in _runs.Values)
                {
                    if (existing != null && existing.IsActive)
                        return false;
                }

                _runs[run.SessionId] = run;
            }

            Logger.Info($"[AgentRun] 已注册运行态: session={run.SessionId}, agent={run.AgentType}");
            return true;
        }

        /// <summary>
        /// 按会话 Id 取运行态。
        /// </summary>
        /// <param name="sessionId">会话 Id，为 null 或空时返回 null。</param>
        /// <returns>存在则返回运行态，否则返回 null。</returns>
        private AgentRun? GetRunBySessionId(string? sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return null;

            lock (_runsLock)
            {
                return _runs.TryGetValue(sessionId!, out var run) ? run : null;
            }
        }

        /// <summary>
        /// 移除指定会话的运行态。
        /// </summary>
        /// <param name="sessionId">会话 Id，为 null 或空时直接返回 false。</param>
        /// <param name="run">被移除的运行态，便于调用方在移除后继续完成落盘等收尾动作。</param>
        /// <returns>成功移除返回 true；会话不存在对应运行态时返回 false。</returns>
        private bool TryRemoveRun(string? sessionId, out AgentRun? run)
        {
            run = null;
            if (string.IsNullOrEmpty(sessionId)) return false;

            try
            {
                lock (_runsLock)
                {
                    if (!_runs.TryGetValue(sessionId!, out run)) return false;
                    _runs.Remove(sessionId!);
                }

                // 取消源已无使用者（任务收尾后才会走到这里），释放失败不影响正确性，
                // 仅记录日志以免异常冒泡打断收尾链路。
                try { run?.Cts.Dispose(); }
                catch (Exception ex) { Logger.Warn($"[AgentRun] 释放取消源失败: {ex.Message}"); }

                Logger.Info($"[AgentRun] 已移除运行态: session={sessionId}");
                return true;
            }
            finally
            {
                // 任务结束后必须立即消掉角标，否则用户会以为后台还在跑。
                RefreshSessionListRunBadges();
            }
        }

        /// <summary>
        /// 标记运行态结束并移出注册表。所有执行入口都必须在 finally 中调用，
        /// 否则残留的 IsActive=true 会阻止下一轮消息发送。
        /// </summary>
        private void FinishAgentRun(AgentRun? run)
        {
            if (run == null) return;

            run.MarkFinished();
            TryRemoveRun(run.SessionId, out _);
        }

        /// <summary>
        /// 控件已空闲、但当前会话仍有运行态时，回收上一轮遗留的注册记录。
        /// 这既是发送入口的兼容修复，也覆盖旧版本升级后内存中已经存在的卡死状态。
        /// </summary>
        private AgentRun? FinishStaleActiveSessionRunIfIdle()
        {
            if (IsRunInProgress()) return null;

            var run = GetRunBySessionId(_activeSession?.Id);
            if (run?.IsActive != true) return null;

            Logger.Warn($"[AgentRun] 检测到已结束但仍激活的残留运行态，自动回收: session={run.SessionId}");
            FinishAgentRun(run);
            return run;
        }

        /// <summary>
        /// 取当前活跃的运行态（A 阶段至多一个）。
        /// </summary>
        /// <returns>存在活跃 run 时返回它，否则返回 null。</returns>
        private AgentRun? GetAnyActiveRun()
        {
            lock (_runsLock)
            {
                foreach (var run in _runs.Values)
                {
                    if (run != null && run.IsActive) return run;
                }
            }

            return null;
        }

        /// <summary>
        /// 全局是否存在活跃 run，用于「另起任务」的上限校验。
        /// </summary>
        private bool HasAnyActiveRun() => GetAnyActiveRun() != null;

        /// <summary>
        /// 当前显示会话是否正在执行任务。
        /// <para>
        /// 与 <see cref="HasAnyActiveRun"/> 的区别：本方法是「停止按钮可见性、清空按钮可用性、
        /// 发送重入保护」的正确判据——后台在别的会话里跑任务时，当前会话仍应可正常操作。
        /// </para>
        /// </summary>
        private bool IsActiveSessionGenerating()
        {
            var run = GetRunBySessionId(_activeSession?.Id);
            return run != null && run.IsActive;
        }

        /// <summary>
        /// 判定运行态是否属于当前显示会话，作为所有 DOM 写入的守卫条件。
        /// <para>
        /// 后台任务（run 属于别的会话）只能更新数据模型，绝不能把内容注入当前页面，
        /// 否则切到无关会话时会看到别人的流式输出。
        /// </para>
        /// </summary>
        /// <param name="run">待判定的运行态，可为 null。</param>
        /// <returns>属于当前会话且页面就绪时返回 true。</returns>
        private bool IsRunBelongsToActiveSession(AgentRun? run)
        {
            if (run == null) return false;

            var active = _activeSession;
            if (active == null) return false;

            return string.Equals(run.SessionId, active.Id, StringComparison.Ordinal) && _pageReady;
        }

        // ── 树状结构辅助 ──

        /// <summary>
        /// 确保 _tree 已初始化（懒初始化）。
        /// </summary>
        private ConversationTree EnsureTree()
        {
            if (_tree == null)
            {
                _tree = new ConversationTree();
                Logger.Info("[Tree] ConversationTree 已初始化");
            }
            return _tree;
        }

        /// <summary>
        /// 从活跃路径同步 _messages 列表（不改变渲染状态）。
        /// 用于普通消息追加后保持 _messages 与树同步。
        /// </summary>
        private void SyncMessagesFromTree()
        {
            if (_tree == null) return;
            lock (_lock)
            {
                _messages.Clear();
                var msgs = _tree.GetActiveMessages();
                // 注意：GetActiveMessages 返回的是树节点的**活引用**。
                // 这里绝不能就地改写 msg.ReasoningContent——该字段会被 ConversationTree
                // 持久化并在后续 API 请求中逐条原样回传；就地裁剪会永久破坏思考历史，
                // 且此前的 ClampStored 还会注入截断标记。
                _messages.AddRange(msgs);
            }
        }

        /// <summary>
        /// 从树重建消息列表并强制下次全量刷新浏览器。
        /// 用于分支切换或编辑/重试分叉（后续消息全部改变）。
        /// </summary>
        private void RebuildFromTree()
        {
            SyncMessagesFromTree();
            // 树同步后必须立即重建完整 HTML。只清空 _messagesHtml 会让后续
            // Agent 流式气泡成为页面中唯一内容，导致用户提问和其他历史气泡丢失。
            RebuildMessagesHtml();
            _browserInitialized = false;
        }

        /// <summary>
        /// 通过活跃路径中的消息索引查找对应的 ConvNode。
        /// msgIndex 是当前 _messages 列表中的索引。
        /// </summary>
        private ConvNode? GetConvNodeByMessageIndex(int msgIndex)
        {
            if (_tree == null) return null;
            lock (_lock)
            {
                if (msgIndex < 0 || msgIndex >= _messages.Count) return null;
                var msg = _messages[msgIndex];
                if (string.IsNullOrEmpty(msg.NodeId)) return null;
                return _tree.FindNode(msg.NodeId);
            }
        }

        // ── 文件变更历史追踪（重试/编辑前回退用） ──
        // Key: 用户消息索引，Value: 该轮对话中修改的文件及其原始/新内容
        private readonly Dictionary<int, List<Models.FileChangeSummary>> _fileChangeHistory = new();

        // ── 最近一次 Agent 执行的文件变更（临时存储，RunAgentWorkflowAsync 写入，RecordAgentFileChanges 消费后清空）──
        private List<Models.FileChangeSummary>? _pendingAgentFileChanges;

        /// <summary>最近一次 Agent 执行的 Handoff（用于 UI 渲染“执行当前计划”按钮）</summary>
        private Models.AgentHandoff? _pendingHandoff;

        // ── 已创建的计划 ID 集合（防止重复创建计划消息）──
        private readonly HashSet<string> _createdPlanIds = new();

        /// <summary>
        /// 各计划 ID 上次渲染时对应的 <see cref="Models.AgentTaskPlan.StructureRevision"/>，
        /// 与 <see cref="_createdPlanIds"/> 同受 <c>_lock</c> 保护。
        /// <para>
        /// 用修订号比对代替「布尔标志读后清零」：结构变更可能发生在 UI 渲染过程中，
        /// 清零动作会把期间新产生的变更覆盖掉，之后面板只走增量更新，
        /// 而增量按新的步骤序号找旧 DOM 节点必然落空，表现为面板完全不再更新。
        /// </para>
        /// </summary>
        private readonly Dictionary<string, int> _renderedPlanRevisions = new(StringComparer.Ordinal);
        private readonly HashSet<string> _presentedQuestionRequests = new();
        private readonly Dictionary<string, AgentQuestionRequest> _pendingQuestionRequests = new(StringComparer.Ordinal);
        private readonly HashSet<string> _questionCardRenderInFlight = new(StringComparer.Ordinal);
        private readonly HashSet<string> _approvalCardRenderInFlight = new(StringComparer.Ordinal);
        private Task? _dynamicPanelsReplayTask;

        // ── 审批 UI 串行队列：同一时刻只显示一个审批卡片，处理完再显示下一个 ──
        private readonly ApprovalRequestQueue _approvalQueue = new();
        private System.Windows.Threading.DispatcherTimer? _approvalQueueWatchdog;

        // ── 待回放的 Agent 日志条目（面板因全量刷新被销毁时用于恢复）──
        private readonly List<AgentLogEntry> _pendingLogEntries = new();

        // ── Agent 运行态绑定（方案 A）──
        /// <summary>
        /// 当前流式写入关联的运行态。
        /// <para>
        /// 有了它，「消息锚点失效」不再意味着内容必须丢弃：可把增量转存回运行态缓冲，
        /// 切回会话时由重绑定路径整页重建带回。也为方案 B（多会话并发）提供写入归属依据。
        /// </para>
        /// </summary>
        private AgentRun? _streamingRun;

        // ── Agent 实时思考气泡 ──
        private int _agentStreamingMsgIndex = -1;

        /// <summary>
        /// 当前流式气泡所属的轮次标识（与 <see cref="ChatMessage.TurnId"/> 对应）。
        /// 仅用于诊断日志与兜底定位。
        /// </summary>
        private string? _agentStreamingTurnId;

        /// <summary>
        /// 当前流式气泡对应的消息对象本身。
        /// <para>
        /// 只靠下标不安全：加载会话/解决方案重载会把 <see cref="_messages"/> 整体换成
        /// 从磁盘反序列化出来的新对象，旧下标会指向别的消息（历史缺陷：流式增量写错消息、
        /// 收尾时索引越界导致最终答复不落库）。持有一个对象引用即可用
        /// <see cref="object.ReferenceEquals"/> 判定「我还能不能安全地写回这条消息」。
        /// </para>
        /// </summary>
        private ChatMessage? _agentStreamingMessage;

        private readonly StringBuilder _agentTimelineContent = new();

        /// <summary>
        /// 本轮实际发生的工具调用次数，与 <see cref="_agentTimelineContent"/> 同生命周期：
        /// 轮次开始时归零，每收到一条 <c>Level == "TOOL"</c> 的日志累加一次。
        /// 过程折叠块的摘要文案取自该值，而非时间线的行数。
        /// </summary>
        private int _agentTurnToolCallCount;

        /// <summary>
        /// 当前 Agent 任务的轮次标识：一轮任务开始时分配，该轮内所有过程消息与
        /// 最终总结共享此值，供前端把过程输出聚合为可折叠分组。Ask 模式下为 null。
        /// </summary>
        private string? _currentAgentTurnId;

        /// <summary>
        /// 当前轮次是否已产生「过程内容」（步骤预告 / 工具调用行 / 工具返回）。
        /// 与 <see cref="_currentAgentTurnId"/> 同为轮次级状态：Handoff 链（Ask→Edit→Ask）
        /// 全程共用一个气泡，末尾由 Ask 收尾，故不能用收尾 Agent 类型判断该轮是否可折叠，
        /// 只能依据本轮是否真的产生过过程输出。Ask 纯问答从不置位，界面保持原样。
        /// </summary>
        private bool _currentAgentTurnProducedProcess;
        private readonly StringBuilder _streamingContent = new();
        private readonly StringBuilder _streamingReasoning = new();

        /// <summary>
        /// 流式增量节流缓冲：正文 60ms / 思考 30ms 窗口内先攒在这里，窗口到期再批量推送。
        /// <para>
        /// 必须与 <see cref="_streamingContent"/> 分开管理，并在「正文并入时间线」时一起丢弃：
        /// 工具调用到达时正文已搬进折叠块，这里若还留着未推送的尾巴，那几个字符会在
        /// 答复区重置之后重新落回来，表现为答复区开头冒出半截过程文本（如「落地。」），
        /// 与后续答复拼成看似断裂的句子。
        /// </para>
        /// </summary>
        private readonly StringBuilder _pendingContentDelta = new();
        private readonly StringBuilder _pendingReasoningDelta = new();

        /// <summary>
        /// 已并入执行时间线的思考内容字符数（按 <see cref="_streamingReasoning"/> 计）。
        /// 思考片段要按发生时刻插进时间线，又不能清空原文（它还要作为
        /// <c>ChatMessage.ReasoningContent</c> 持久化并回传到磁盘），故用游标只追加增量。
        /// </summary>
        private int _reasoningFlushedLength;
        private int _lastReportedStepIndex;
        private string _lastReportedStepStatus = string.Empty;

        private IChatCompletionProvider? _requestCompletedSubscribedService;

        // ── 主题服务 ──
        private ThemeService _themeService = ThemeService.Instance;
        private bool _isApplyingTheme; // 防止递归

        #endregion

        #region Constructors

        /// <summary>
        /// 初始化控件。
        /// </summary>
        public DeepSeekChatControl()
        {
            InitializeComponent();
            _contextManager.CompressionStateChanged += OnCompressionStateChanged;

            // ── i18n：输入框占位文字跟随语言 ──
            UpdateInputPlaceholder();
            UpdateAllTooltips();
            UpdateUiLabels();
            StartPricingPeriodTimer();
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;

            // 初始化模型和推理强度下拉框
            ModelComboBox.ItemsSource = BuildModelListItems();
            ModelComboBox.SelectedIndex = 0;

            // ── 文件改动列表：订阅待处理改动变更 ──
            SubscribeChangeSummary();

            // 官方模型的 effort 档位由 /models 声明，接口拉到前先用兜底列表。
            EffortComboBox.ItemsSource = DeepSeekOptionsPage.DefaultReasoningEfforts.ToList();
            // 推理强度初始值稍后在 StartControl 中从设置恢复（此时 _options 尚未赋值）
            // 默认档位是 high，在 ItemsSource 中排第 2 位。
            EffortComboBox.SelectedIndex = 1;

            // 初始化审批模式下拉框
            InitializeApprovalModeComboBox();

            ThinkingCheckBox.IsChecked = true;

            // 联网搜索: 默认关闭
            RefreshSearchEngineItems();
            // 首次构建时还没有 _options，_searchEngineIds 不含 DeepSeek 项，默认落到第一个引擎。
            if (WebSearchEngineComboBox.SelectedIndex < 0 && WebSearchEngineComboBox.Items.Count > 0)
                WebSearchEngineComboBox.SelectedIndex = 0;

            _webSearchEngine = "Off";
            UpdateWebSearchToggleAppearance();

            // ── 状态信息直接显示在输入区顶部状态行 ──
            StatusLabel.Text = LocalizationService.Instance["status.initializing"];

            // ── 订阅主题变更事件 ──
            _themeService.ThemeChanged += OnThemeChanged;

            // ── 订阅官方 /models 目录刷新，模型列表拉取完成后热更新下拉框 ──
            OfficialModelCatalogService.ModelsChanged += OnOfficialModelsChanged;

            // ── 程序化创建 WebView2 控件 ──
            // 不在 XAML 中声明 wv2:WebView2，以避免 ReSharper 等第三方扩展
            // 预加载不同版本的 Microsoft.Web.WebView2.Wpf.dll 导致
            // XamlParseException: Set connectionId threw an exception (issue #18)。
            InitializeChatWebView();

            // ── 订阅视觉树生命周期事件 ──
            // WebView2 控件被卸出视觉树后会释放底层 CoreWebView2（HRESULT 0x8007139F），
            // 这些日志用于定位卸载发生的时刻与上下文。
            // 仅在构造函数订阅一次（ChatWebView 实例级订阅在 InitializeChatWebView 内完成）。
            Loaded += ChatWebControl_Loaded;
            Unloaded += ChatWebControl_Unloaded;
            ChatWebViewHost.Loaded += ChatWebViewHost_Loaded;
            ChatWebViewHost.Unloaded += ChatWebViewHost_Unloaded;
            ChatWebViewHost.IsVisibleChanged += ChatWebViewHost_IsVisibleChanged;

            // 不要在 UserControl 级注册 ApplicationCommands.Paste。
            // WebView2 内的 textarea/input 需要接收浏览器原生 Ctrl+V；宿主级 Paste
            // 命令在剪贴板无图片时会把 CanExecute 置为 false，从而吞掉文本粘贴。
            // WPF 输入框的图片粘贴由 InputTextBox_PreviewKeyDown 单独处理。
        }

        /// <summary>
        /// 语言切换时刷新界面文案。
        /// <para>
        /// 必须用具名方法订阅而非匿名 lambda：控件释放时要能退订，
        /// 否则残留在全局单例 <see cref="LocalizationService.LanguageChanged"/> 上的回调
        /// 会长期持有已释放控件，并在后续任意一次语言切换时被调用。
        /// </para>
        /// <para>
        /// 这里用 <see cref="Dispatcher.BeginInvoke(Delegate, object[])"/> 异步封送，
        /// 而不是 <c>Dispatcher.Invoke</c> 同步等待：本处理器可能在线程池线程上被调用，
        /// 若该线程的 Dispatcher 从不运行消息循环（典型：测试中在专用 STA 线程上构造控件），
        /// 同步等待会永久阻塞语言切换调用方，表现为整个测试运行挂起且失败数为 0。
        /// 异步封送在无人泵消息时只是排队不执行，不会拖住调用方。
        /// </para>
        /// </summary>
        private void OnLanguageChanged(object? sender, EventArgs e)
        {
            if (_disposed) return;

            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_disposed) return;

                    UpdateInputPlaceholder();
                    UpdateAllTooltips();
                    UpdateUiLabels();
                    // 联网搜索开关的 ToolTip 由状态决定（开/关两套文案），
                    // 必须在此刷新，否则语言切换后仍停留在旧语言的 ToolTip。
                    UpdateWebSearchToggleAppearance();
                    RefreshSearchEngineItems();
                    // 模型下拉项的「（自定义端点）」后缀在条目构造时固化，
                    // 必须重建条目才能跟随语言切换。
                    RefreshModelFromSettings();
                    RefreshAppendQueuePanel();
                    RefreshBalanceDisplay();
                    // 历史浮层的标题与相对时间均为本地化文案（如「N 天前」）。
                    // 该列表仅在会话增删/切换时重建，必须在此显式刷新，
                    // 否则浮层打开状态下切换语言会停留在旧语言。
                    RefreshHistoryUI();
                    // Agent 徽章的 ToolTip 也是本地化文案，且只在切换 Agent 时更新
                    UpdateAgentModeBadge();
                    // 聊天页（WebView2）内的按钮/卡片文案是注入 DOM 的固化产物，
                    // 必须整页重建才能跟随语言。
                    ReloadWebViewForLanguage();
                }));
            }
            catch (Exception ex)
            {
                // 控件已释放或 Dispatcher 正在关闭时排队会失败，属正常收尾路径
                Logger.Warn($"[I18n] 语言切换界面刷新排队失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 程序化创建 WebView2 控件并放入 ChatWebViewHost 占位符。
        /// 不在 XAML 中声明 wv2:WebView2，以避免 ReSharper 2026.2 等第三方扩展
        /// 预加载不同版本的 Microsoft.Web.WebView2.Wpf.dll 导致
        /// XamlParseException: Set connectionId threw an exception (GitHub issue #18)。
        /// 
        /// 策略说明：
        /// - XAML 中的 xmlns:wv2 声明会在 BAML 加载时强制 CLR 解析 WebView2 类型。
        /// - 若 ReSharper 已加载不同版本的同名程序集，CLR 可能返回 ReSharper 的版本，
        ///   导致 BAML 类型不匹配 → XamlParseException。
        /// - 程序化 new WebView2CompositionControl() 避免了 BAML 类型的编译时绑定差异，
        ///   即使 ReSharper 版本被加载，其构造函数也足够兼容以创建控件实例。
        /// - 选用视觉托管（Composition）控件：窗口式控件的 Chromium 子 HWND 受 Win32 空域限制，
        ///   恒定覆盖同一顶层窗口内的 WPF 内容，导致聊天面板盖住其他 VS 面板 (GitHub issue #31)；
        ///   视觉托管控件无子 HWND，画面合成进 WPF 视觉树并参与正常 z-order，消除该覆盖。
        /// </summary>
        private void InitializeChatWebView()
        {
            try
            {
                // ── 1. 确保扩展自带的 WebView2 程序集已加载 ──
                // Assembly.LoadFrom 从扩展目录加载，若 ReSharper 已加载同名程序集
                // 则返回已加载的版本（CLR 保证同一 AppDomain 中同名程序集只加载一次）。
                // 即使返回 ReSharper 版本，new WebView2() 也能正常创建控件实例。
                var extensionDir = System.IO.Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location);
                if (extensionDir != null)
                {
                    var wpfDllPath = System.IO.Path.Combine(extensionDir, "Microsoft.Web.WebView2.Wpf.dll");
                    if (System.IO.File.Exists(wpfDllPath))
                    {
                        System.Reflection.Assembly.LoadFrom(wpfDllPath);
                        Logger.Info("[ChatWebView] Loaded Microsoft.Web.WebView2.Wpf from extension dir");
                    }

                    var coreDllPath = System.IO.Path.Combine(extensionDir, "Microsoft.Web.WebView2.Core.dll");
                    if (System.IO.File.Exists(coreDllPath))
                    {
                        System.Reflection.Assembly.LoadFrom(coreDllPath);
                        Logger.Info("[ChatWebView] Loaded Microsoft.Web.WebView2.Core from extension dir");
                    }
                }

                // ── 2. 创建 WebView2 控件并放入占位符 ──
                // 视觉托管（Composition）：无子 HWND，浏览器画面合成进 WPF 视觉树并参与
                // 正常 z-order，消除聊天内容覆盖其他 VS 面板的问题 (issue #31)。
                // 窗口禁截屏环境下退回 HWND 托管：Composition 依赖 Windows Graphics
                // Capture，加密/DLP 策略会把它裁剪成全黑；窗口式控件不经过该链路。
                ChatWebView = _useWindowedWebView
                    ? (IWebView2)new WebView2()
                    : new WebView2CompositionControl();

                // ── 清除「实例已失效」标记：新控件拥有全新的浏览器实例 ──
                // 该标记由 ChatWebView_Unloaded 置位（卸载后旧实例导航无效）。
                // 必须在创建新实例后立即清除，否则 TryGetLiveCoreWebView 会持续
                // 把新控件判为失效，导致重建死循环。
                _webViewInstanceStale = false;

                // ── 关键规避：禁止把 0 尺寸传给 WebView2CompositionControl ──
                // 该控件在 SizeChanged 中调用 GraphicsItemD3DImage.UpdateSize →
                // framePool.Recreate(width, height)。任一边为 0 时该调用失败并抛
                // ArgumentException(0x80070057 / E_INVALIDARG)。工具窗口 unpin / 自动隐藏 /
                // 收起时 VS 会把宿主行高压到 0，正好触发；异常在 WPF 渲染回调
                // (MediaContext.RenderMessageHandler) 中抛出，不在任何 try/catch 范围内，
                // 表现为「未经处理的异常」崩溃，托管代码无法捕获（上游 issue #5485）。
                // 除 XAML 中宿主的 MinWidth/MinHeight 外，这里在控件自身再兜一层下限。
                ChatWebViewElement.MinWidth = 1;
                ChatWebViewElement.MinHeight = 1;

                ChatWebViewHost.Content = ChatWebView;

                // ── 3. 订阅初始化完成事件（原在构造函数中直接订阅 ChatWebView）──
                ChatWebView.CoreWebView2InitializationCompleted += ChatWebView_CoreWebView2InitializationCompleted;

                // ── 4. 拦截 WebView2 的 F5，避免聊天页面刷新和状态重置 ──
                ChatWebViewElement.PreviewKeyDown += ChatWebView_PreviewKeyDown;
                ChatWebViewElement.KeyDown += ChatWebView_PreviewKeyDown;

                // ── 5. 订阅控件自身的视觉树生命周期 ──
                // 控件被卸出视觉树时 WebView2 会释放底层 CoreWebView2（HRESULT 0x8007139F），
                // 这里是定位「谁卸载了控件」的关键日志点。
                // 订阅放在此处而非构造函数：ChatWebView 每次重建都会新建实例，旧实例由
                // DetachChatWebViewEvents 解绑，避免同一实例重复订阅。
                ChatWebViewElement.Loaded += ChatWebView_Loaded;
                ChatWebViewElement.Unloaded += ChatWebView_Unloaded;
                ChatWebViewElement.IsVisibleChanged += ChatWebView_IsVisibleChanged;

                Logger.Info($"[ChatWebView] {(_useWindowedWebView ? "WebView2 (windowed fallback)" : "WebView2CompositionControl (visual hosting)")} created and placed in ChatWebViewHost");
                Logger.Info($"[WebViewLifecycle] webview.created | view={ChatWebView.GetHashCode()} | Host.Content={ChatWebViewHost.Content?.GetHashCode()}");
            }
            catch (Exception ex)
            {
                Logger.Error($"[ChatWebView] Failed to create WebView2 control: {ex.GetType().Name}: {ex.Message}", ex);
                Logger.Error($"[WebViewLifecycle] webview.createFailed | hostContent={(ChatWebViewHost.Content == null ? "null(已摘除)" : "存在")}");
                StatusLabel.Text = $"WebView2 initialization failed: {ex.Message}";
                // 不抛出异常，允许工具窗口打开但不含 WebView2（用户将看到错误提示）
            }
        }

        /// <summary>
        /// 仅在 WebView2 获得键盘焦点时拦截并转发 F5/F7 到 Visual Studio。
        /// 页面底部还会注册 JavaScript 捕获器，覆盖 Chromium 直接处理快捷键的场景。
        /// </summary>
        private void ChatWebView_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            bool isF5 = e.Key == Key.F5 || e.SystemKey == Key.F5;
            bool isF7 = e.Key == Key.F7 || e.SystemKey == Key.F7;
            if (!isF5 && !isF7)
                return;

            e.Handled = true;
            if (e.IsRepeat)
                return;

            ModifierKeys modifiers = Keyboard.Modifiers;
            if (isF5)
            {
                if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift)) != 0)
                    return;

                TriggerDebugShortcut();
                return;
            }

            if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
                return;

            TriggerViewCodeShortcut((modifiers & ModifierKeys.Shift) != 0);
        }

        /// <summary>
        /// WebView2 的 JavaScript 与 WPF 键盘事件可能同时上报一次 F5，
        /// 使用短时间窗口去重，避免启动或继续调试被执行两次。
        /// </summary>
        private void TriggerDebugShortcut()
        {
            if (!TryBeginIdeShortcut(ref _lastDebugShortcutTimestamp))
                return;

            _ = ExecuteDebugShortcutAsync();
        }

        /// <summary>
        /// F7：查看代码；Shift+F7：查看设计器。与 F5 使用独立去重时间戳。
        /// </summary>
        private void TriggerViewCodeShortcut(bool showDesigner)
        {
            if (!TryBeginIdeShortcut(ref _lastViewCodeShortcutTimestamp))
                return;

            _ = ExecuteViewCodeShortcutAsync(showDesigner);
        }

        private static bool TryBeginIdeShortcut(ref long lastTimestamp)
        {
            long now = Stopwatch.GetTimestamp();
            long previous = Interlocked.Read(ref lastTimestamp);
            if (previous != 0 && now - previous < IdeShortcutDedupTicks)
                return false;

            return Interlocked.CompareExchange(
                ref lastTimestamp, now, previous) == previous;
        }

        /// <summary>
        /// 按 Visual Studio 当前调试状态模拟普通 F5：设计模式开始调试，中断模式继续调试。
        /// </summary>
        private async Task ExecuteDebugShortcutAsync()
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                var dte = (EnvDTE.DTE?)Microsoft.VisualStudio.Shell.Package
                    .GetGlobalService(typeof(EnvDTE.DTE));
                if (dte == null)
                {
                    Logger.Warn("[DebugShortcut] EnvDTE 不可用，无法触发调试");
                    return;
                }

                EnvDTE.dbgDebugMode mode = dte.Debugger.CurrentMode;
                if (mode == EnvDTE.dbgDebugMode.dbgBreakMode)
                {
                    Logger.Info("[DebugShortcut] F5：继续调试");
                    dte.ExecuteCommand("Debug.Continue");
                }
                else if (mode == EnvDTE.dbgDebugMode.dbgDesignMode)
                {
                    Logger.Info("[DebugShortcut] F5：开始调试");
                    dte.ExecuteCommand("Debug.Start");
                }
                else
                {
                    Logger.Info($"[DebugShortcut] F5 已忽略，当前调试状态: {mode}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[DebugShortcut] 触发调试失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 按 Visual Studio 默认语义模拟 F7/Shift+F7，转发 View.ViewCode/View.ViewDesigner 命令。
        /// </summary>
        private async Task ExecuteViewCodeShortcutAsync(bool showDesigner)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                var dte = (EnvDTE.DTE?)Microsoft.VisualStudio.Shell.Package
                    .GetGlobalService(typeof(EnvDTE.DTE));
                if (dte == null)
                {
                    Logger.Warn("[ViewCodeShortcut] EnvDTE 不可用，无法切换代码/设计器视图");
                    return;
                }

                string command = showDesigner ? "View.ViewDesigner" : "View.ViewCode";
                Logger.Info($"[ViewCodeShortcut] 执行 {command}");
                dte.ExecuteCommand(command);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[ViewCodeShortcut] 执行失败: {ex.Message}");
            }
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// 工具窗口创建完成后调用，传入 Package 引用。
        /// 对标 TerminalWindowTurbo.OnCreate() → StartControl()。
        /// </summary>
        public void StartControl(DeepSeek_v4_for_VisualStudioPackage package)
        {
            if (_isControlStarted) return;
            _package = package;
            _isControlStarted = true;

            // Subscribe first so user edits are not lost while persisted options are loading.
            DeepSeekOptionsPage.SettingsChanged += OnSettingsChanged;

            // VS 可以在布局恢复时创建工具窗格。此时不能使用 package.Options 的内存默认值，
            // 否则空 API Key / 默认缩放会一直留在已创建的聊天控件里。
            // 这里显式等待持久化 DialogPage 加载完成，再初始化依赖设置的服务。
            _ = _package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    var persistedOptions = await _package.LoadPersistedOptionsAsync();
                    await _package.JoinableTaskFactory.SwitchToMainThreadAsync(_package.DisposalToken);
                    if (_disposed) return;

                    _options = persistedOptions;

                    ApplyBottomAreaScale();

                    // ── 从设置恢复审批模式 / 模型 / 思考模式 / 推理强度 ──
                    RefreshCoreControlsFromSettings();

                    InitializeWebSearchService();
                    InitializeApiService();
                    InitializeOcrService();
                    InitializeMcp(); // MCP 后台初始化，不阻塞 UI
                    RecordRuntimeSettingsApplied();

                    // ── 链式初始化：先解析项目路径 → 再加载会话 ──
                    // 之前两者各自 fire-and-forget，导致首条消息发送时 _solutionPath 可能仍为 null。
                    // 现在确保 ResolveSolutionPathAsync 完成后再执行 LoadAndShowAsync。
                    _ = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                    {
                        await ResolveSolutionPathAsync();
                        await InitializeSkillsAsync();
                        // 输入历史是磁盘/JSON 读取，放后台执行，避免阻塞工具窗口首帧。
                        await Task.Run(LoadInputHistory);
                        await LoadAndShowAsync();
                    });

                    // ── 后台异步校验 API Key 有效性 ──
                    _ = ValidateAllApiKeysAsync();

                    // ── 订阅解决方案事件，切换解决方案时自动重载对话 ──
                    _ = WireSolutionEventsAsync();

                    // ── 初始应用当前主题（浅色/深色）──
                    // 必须在 UI 线程上执行，且 WebView2 就绪后再应用
                    _ = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                    {
                        await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        // 等待 WebView2 初始化完成后再应用主题
                        await Task.Delay(500); // 给 WebView2 初始化留出时间
                        ApplyInitialTheme();
                    });
                }
                catch (OperationCanceledException)
                {
                    // Package 正在关闭时取消初始化属正常路径。
                }
                catch (Exception ex)
                {
                    Logger.Error($"[Startup] 聊天控件初始化失败: {ex.GetType().Name}: {ex.Message}", ex);
                    await Dispatcher.InvokeAsync(() =>
                        StatusLabel.Text = $"Chat initialization failed: {ex.Message}");
                }
            });
        }

        #endregion


        #region Balance Query

        /// <summary>
        /// 当前是否使用 DeepSeek 官方来源。自定义来源即使 URL 指向官方域名，
        /// 也使用独立 Key 与模型路由，不视为官方能力来源。
        /// </summary>
        private bool IsOfficialSource
            => _apiService != null
                ? _apiService.IsDeepSeekEndpoint && !_apiService.CurrentIsCustom
                : !DeepSeekEndpointResolver.Resolve(_options).IsCustom;

        /// <summary>
        /// 是否允许查询余额。只有 DeepSeek 官方端点提供 /user/balance；
        /// 自定义端点即使用指向官方域名，也使用独立的 Key 与模型来源，不做该请求。
        /// </summary>
        private bool CanQueryBalance
            => _apiService != null && IsOfficialSource;

        /// <summary>
        /// 启动计价时段徽标定时器。每 30 秒校准一次，确保跨入高峰/空闲边界后及时更新。
        /// </summary>
        private void StartPricingPeriodTimer()
        {
            if (_pricingPeriodTimer != null)
                return;

            _pricingPeriodTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(30)
            };
            _pricingPeriodTimer.Tick += (_, _) => UpdatePricingPeriodBadge();
            _pricingPeriodTimer.Start();
            UpdatePricingPeriodBadge();
        }

        private void StopPricingPeriodTimer()
        {
            _pricingPeriodTimer?.Stop();
            _pricingPeriodTimer = null;
        }

        /// <summary>
        /// 更新状态行中的当前计价时段徽标。仅 DeepSeek 官方来源显示。
        /// </summary>
        private void UpdatePricingPeriodBadge()
        {
            if (PricingPeriodBadge == null || PricingPeriodText == null)
                return;

            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(UpdatePricingPeriodBadge);
                return;
            }

            if (!IsOfficialSource)
            {
                PricingPeriodBadge.Visibility = Visibility.Collapsed;
                _lastPricingPeriodIsPeak = null;
                return;
            }

            bool isPeak = DeepSeekProvider.IsBeijingPeakTime();
            var localization = LocalizationService.Instance;

            PricingPeriodBadge.Visibility = Visibility.Visible;
            PricingPeriodText.Text = isPeak
                ? localization["status.pricingPeriod.peak"]
                : localization["status.pricingPeriod.offPeak"];
            PricingPeriodBadge.ToolTip = localization["status.pricingPeriod.tooltip"];

            if (_lastPricingPeriodIsPeak == isPeak)
                return;

            _lastPricingPeriodIsPeak = isPeak;
            PricingPeriodBadge.Background = new System.Windows.Media.SolidColorBrush(
                isPeak
                    ? System.Windows.Media.Color.FromRgb(0x7A, 0x3B, 0x12)
                    : System.Windows.Media.Color.FromRgb(0x1B, 0x55, 0x38));
            PricingPeriodBadge.BorderBrush = new System.Windows.Media.SolidColorBrush(
                isPeak
                    ? System.Windows.Media.Color.FromRgb(0xD0, 0x8A, 0x3C)
                    : System.Windows.Media.Color.FromRgb(0x3F, 0xA6, 0x6B));
        }

        /// <summary>
        /// 启动余额查询定时器，每 60 秒自动刷新一次。
        /// </summary>
        private void StartBalanceTimer()
        {
            StopBalanceTimer();

            if (!CanQueryBalance)
            {
                // 非官方端点不查余额，但用量/上下文仍需显示
                RefreshConsumptionDisplay();
                return;
            }

            _balanceTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMinutes(1)
            };
            _balanceTimer.Tick += async (s, e) => await RefreshBalanceAsync();
            _balanceTimer.Start();

            _ = RefreshBalanceAsync();
        }

        /// <summary>
        /// 停止余额查询定时器。
        /// </summary>
        private void StopBalanceTimer()
        {
            _balanceTimer?.Stop();
            _balanceTimer = null;
        }

        /// <summary>开始单次对话耗时计时，并启动 UI 实时刷新。</summary>
        private void StartConversationElapsedTimer()
        {
            _conversationStopwatch.Restart();
            RunConversationTimerOnUiThread(() =>
            {
                if (_conversationElapsedTimer == null)
                {
                    _conversationElapsedTimer = new System.Windows.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromSeconds(1)
                    };
                    _conversationElapsedTimer.Tick += (_, _) => UpdateConversationElapsedLabel();
                }

                ConversationElapsedLabel.Visibility = Visibility.Visible;
                UpdateConversationElapsedLabel();
                _conversationElapsedTimer.Start();
            });
        }

        /// <summary>停止单次对话耗时计时，并保留最终耗时。</summary>
        private void StopConversationElapsedTimer()
        {
            if (!_conversationStopwatch.IsRunning)
                return;

            _conversationStopwatch.Stop();
            TimeSpan elapsed = _conversationStopwatch.Elapsed;
            RunConversationTimerOnUiThread(() =>
            {
                _conversationElapsedTimer?.Stop();
                UpdateConversationElapsedLabel(elapsed);
            });
        }

        /// <summary>清空单次对话耗时显示。</summary>
        private void ResetConversationElapsedTimer()
        {
            _conversationStopwatch.Reset();
            RunConversationTimerOnUiThread(() =>
            {
                _conversationElapsedTimer?.Stop();
                if (ConversationElapsedLabel != null)
                {
                    ConversationElapsedLabel.Text = string.Empty;
                    ConversationElapsedLabel.Visibility = Visibility.Collapsed;
                }
            });
        }

        private void RunConversationTimerOnUiThread(Action action)
        {
            if (Dispatcher.CheckAccess())
                action();
            else
                _ = Dispatcher.BeginInvoke(action);
        }

        private void UpdateConversationElapsedLabel(TimeSpan? elapsedOverride = null)
        {
            if (ConversationElapsedLabel == null)
                return;

            TimeSpan elapsed = elapsedOverride ?? _conversationStopwatch.Elapsed;
            ConversationElapsedLabel.Text = LocalizationService.Instance.Format(
                "status.conversationElapsed",
                FormatConversationElapsed(elapsed));
        }

        private static string FormatConversationElapsed(TimeSpan elapsed)
        {
            if (elapsed < TimeSpan.Zero)
                elapsed = TimeSpan.Zero;

            return elapsed.TotalHours >= 1
                ? $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
                : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }

        /// <summary>
        /// 异步查询余额并更新 UI。
        /// </summary>
        private async Task RefreshBalanceAsync()
        {
            if (!CanQueryBalance) return;

            try
            {
                var balance = await _apiService.GetBalanceAsync();
                if (balance == null) return;

                _lastBalance = balance;
                UpdateBalanceDisplay(balance);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[余额] 刷新余额失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 根据 API 返回的币种格式化余额显示，同时显示本会话 token 消耗。
        /// 币种符号直接使用 API 返回值，不根据语言选择。
        /// </summary>
        private void UpdateBalanceDisplay(BalanceResponse balance)
        {
            // 确保在 UI 线程上执行
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(() => UpdateBalanceDisplay(balance));
                return;
            }

            var balanceBar = BalanceBar;
            var balanceLabel = BalanceLabel;
            if (balanceBar == null || balanceLabel == null) return;

            if (!CanQueryBalance)
            {
                // 非官方端点无余额；回退显示本会话 token 与上下文占用
                ShowConsumptionFallback();
                return;
            }

            // ── 余额部分 ──
            string balanceText = FormatBalanceText(balance);

            // ── 会话消耗部分 ──
            string consumptionText = FormatSessionConsumption();

            // ── 组合显示 ──
            if (!string.IsNullOrEmpty(balanceText) || !string.IsNullOrEmpty(consumptionText))
            {
                balanceLabel.Text = string.IsNullOrEmpty(balanceText)
                    ? consumptionText
                    : string.IsNullOrEmpty(consumptionText)
                        ? balanceText
                        : $"{balanceText}  |  {consumptionText}";
                balanceBar.Visibility = System.Windows.Visibility.Visible;
            }
            else
            {
                balanceBar.Visibility = System.Windows.Visibility.Collapsed;
            }
        }

        /// <summary>
        /// 格式化余额文本（提取为独立方法，供 UpdateBalanceDisplay 和 RefreshConsumptionDisplay 复用）。
        /// </summary>
        private static string FormatBalanceText(BalanceResponse balance)
        {
            if (!balance.IsAvailable || balance.BalanceInfos.Count == 0)
                return string.Empty;

            var info = balance.BalanceInfos[0];
            string symbol = GetCurrencySymbol(info.Currency);

            return LocalizationService.Instance.Format("agent.panel.balance", symbol, info.TotalBalance);
        }

        /// <summary>
        /// 根据 API 返回的币种代码获取对应符号。
        /// </summary>
        private static string GetCurrencySymbol(string currency)
        {
            return (currency ?? "").ToUpperInvariant() switch
            {
                "CNY" => "¥",
                "USD" => "$",
                "EUR" => "€",
                "GBP" => "£",
                "JPY" => "¥",
                "KRW" => "₩",
                _ => currency ?? "",
            };
        }

        /// <summary>
        /// 格式化当前会话的 token 消耗信息。
        /// 包含：API 实际 Token 消耗 + 费用估算 + 上下文窗口利用率。
        /// 费用基于 DeepSeek 官方定价，按"国内/国际 × 模型（Flash/Pro）× 时段"分档
        /// （国内 ¥ 价目 / 国际 $ 价目，高峰时段为北京时间周一至周五 9:00-12:00、14:00-18:00，
        /// 周末及中国法定节假日（含调休）全天为空闲时段，详见 DeepSeekProvider.GetPricing）。
        /// 币种由余额 API 返回值自动判定（CNY→国内价，USD→国际价），首次查询前默认国内价。
        /// 费用在每次 API 调用时按"当时点的时段"双币种累计
        /// （见 OpenAiCompatibleProvider.AccumulateStats），跨高峰/空闲的会话自动分档计价。
        /// </summary>
        private string FormatSessionConsumption()
        {
            if (_apiService == null) return string.Empty;

            long promptTokens = _apiService.TotalPromptTokens;
            long completionTokens = _apiService.TotalCompletionTokens;
            long cacheHitTokens = _apiService.TotalCacheHitTokens;
            long cacheMissTokens = _apiService.TotalCacheMissTokens;
            long totalTokens = promptTokens + completionTokens;


            string FormatTokens(long n) => n >= 1000 ? $"{n / 1000.0:F1}K" : n.ToString();

            // ── API 消耗 + 费用部分 ──
            string apiPart;
            // 官方 Search / Fetch 按次计费、OCR 按页计费与本会话 token 费用合并展示：
            // 即使 token 为 0（例如只执行了官方工具调用），也要显示这部分费用。
            double officialToolCost = 0;
            if (IsOfficialSource && _webSearchService != null)
            {
                officialToolCost = ResolveAccountCurrency() == "USD"
                    ? _webSearchService.OfficialToolCostUsd
                    : _webSearchService.OfficialToolCostYuan;
            }
            if (IsOfficialSource)
            {
                officialToolCost += ResolveAccountCurrency() == "USD"
                    ? OcrService.OfficialOcrCostUsd
                    : OcrService.OfficialOcrCostYuan;
            }

            if (totalTokens == 0 && officialToolCost <= 0)
            {
                apiPart = "";
            }
            else
            {
                // ── 模型档位（用于标签显示与兜底估算）──
                string modelName = GetEffectiveModel();
                bool isFlash = modelName.Contains("flash", StringComparison.OrdinalIgnoreCase);

                // 自定义端点的模型定价可能不同，不套用 DeepSeek 价目表。
                bool canEstimateCost = IsOfficialSource;

                if (!canEstimateCost)
                {
                    string customModelLabel = LocalizationService.Instance["agent.panel.modelLabel.custom"];
                    apiPart = LocalizationService.Instance.Format(
                        "agent.panel.sessionTokenUsageNoCost",
                        FormatTokens(promptTokens), FormatTokens(completionTokens), customModelLabel);
                }
                else
                {
                    // ── 币种判定：余额 API 缓存优先，其次 ApiService 捕获值，默认 CNY（国内价）──
                    string currency = ResolveAccountCurrency();
                    bool isUsd = currency == "USD";
                    string symbol = GetCurrencySymbol(currency);

                    // ── 费用：优先使用 ApiService 按调用时点（高峰/空闲）双轨累计的真实计价；
                    //    旧版本会话没有累计费用字段时，按当前时段单价估算兜底 ──
                    double totalCost = isUsd ? _apiService.TotalSessionCostUsd : _apiService.TotalSessionCostYuan;
                    if (totalCost <= 0)
                    {
                        var (missPrice, hitPrice, outputPrice) = DeepSeekProvider.GetPricing(
                            modelName, DeepSeekProvider.IsBeijingPeakTime(), currency);
                        totalCost = cacheMissTokens / 1_000_000.0 * missPrice
                                  + cacheHitTokens / 1_000_000.0 * hitPrice
                                  + completionTokens / 1_000_000.0 * outputPrice;
                    }

                    // 叠加官方 Search / Fetch 按次计费与 OCR 按页计费
                    totalCost += officialToolCost;

                    string costStr = totalCost >= 0.01
                        ? $"{symbol}{totalCost:F2}"
                        : totalCost > 0
                            ? $"{symbol}{totalCost:F4}"
                            : $"{symbol}0";

                    string modelLabel = isFlash ? "Flash" : "Pro";

                    apiPart = LocalizationService.Instance.Format("agent.panel.sessionTokenUsage",
                        FormatTokens(promptTokens), FormatTokens(completionTokens), modelLabel, costStr);
                }
            }

            // ── 上下文窗口利用率（仅在有对话内容时显示）──
            string ctxPart = "";
            if (_contextManager != null && !_contextManager.IsEmpty)
            {
                int estimatedTokens = _contextManager.EstimatedTokens;
                int tokenBudget = _contextManager.TokenBudget;
                double usagePercent = _contextManager.UsagePercent;
                if (estimatedTokens > 0)
                {
                    string ctxLabel = LocalizationService.Instance["agent.panel.contextLabel"];
                    string warnIcon = usagePercent > 90 ? " ⚠️" : usagePercent > 70 ? " ℹ️" : "";
                    ctxPart = $" {ctxLabel}: {FormatTokens(estimatedTokens)}/{FormatTokens(tokenBudget)} ({usagePercent:F0}%){warnIcon}";
                }
            }

            // ── 组合输出 ──
            if (!string.IsNullOrEmpty(apiPart) && !string.IsNullOrEmpty(ctxPart))
                return $"{apiPart}  |  {ctxPart}";
            if (!string.IsNullOrEmpty(apiPart))
                return apiPart;
            if (!string.IsNullOrEmpty(ctxPart))
                return ctxPart;
            return string.Empty;
        }

        /// <summary>
        /// 仅刷新消费显示（不重新请求余额 API），在流式生成完成后调用。
        /// 基于缓存的 _lastBalance 重建完整标签，避免字符串解析。
        /// 同时使用 API 返回的实际 prompt_tokens 校准上下文估算。
        /// </summary>
        private void RefreshConsumptionDisplay()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(() => RefreshConsumptionDisplay());
                return;
            }

            // ── 使用 API 实际 usage 校准上下文 Token 估算 ──
            CalibrateContextIfNeeded();

            var balanceLabel = BalanceLabel;
            var balanceBar = BalanceBar;
            if (balanceLabel == null || balanceBar == null) return;

            // ── 基于缓存余额重建完整标签（避免脆弱的字符串解析）──
            // 自定义端点不查询余额：即使残留官方端点的余额缓存也不复用，直接回退到用量/上下文显示
            if (_lastBalance != null && CanQueryBalance)
            {
                UpdateBalanceDisplay(_lastBalance);
            }
            else
            {
                ShowConsumptionFallback();
            }

            UpdateSessionConsumptionToolTip();
        }

        /// <summary>
        /// 刷新会话消耗标签的 ToolTip：说明官方 Search / Fetch 按次计费、
        /// OCR 按成功识别页数计费，以及本会话实际用量。
        /// 非官方来源（不产生官方计费）时清除 ToolTip。
        /// </summary>
        private void UpdateSessionConsumptionToolTip()
        {
            var balanceLabel = BalanceLabel;
            if (balanceLabel == null) return;

            if (!IsOfficialSource)
            {
                balanceLabel.ToolTip = null;
                return;
            }

            int searchCount = _webSearchService?.OfficialSearchSuccessCount ?? 0;
            int fetchCount = _webSearchService?.OfficialFetchSuccessCount ?? 0;
            long ocrPageCount = OcrService.OfficialOcrSuccessPageCount;

            // 没有官方工具调用时不必显示计费说明，避免悬停出现无信息量的提示。
            if (searchCount == 0 && fetchCount == 0 && ocrPageCount == 0)
            {
                balanceLabel.ToolTip = null;
                return;
            }

            string currency = ResolveAccountCurrency();
            string symbol = GetCurrencySymbol(currency);
            double cost = currency == "USD"
                ? (_webSearchService?.OfficialToolCostUsd ?? 0) + OcrService.OfficialOcrCostUsd
                : (_webSearchService?.OfficialToolCostYuan ?? 0) + OcrService.OfficialOcrCostYuan;
            string costStr = cost >= 0.01 ? $"{symbol}{cost:F2}" : $"{symbol}{cost:F4}";

            balanceLabel.ToolTip = LocalizationService.Instance.Format(
                "status.toolBilling.tooltip",
                searchCount,
                fetchCount,
                ocrPageCount,
                costStr);
        }

        /// <summary>
        /// 判定账户币种：余额 API 缓存优先，其次 ApiService 捕获值，默认 CNY（国内价）。
        /// 会话消耗显示与官方工具计费说明共用同一判定，避免两处口径不一致。
        /// </summary>
        private string ResolveAccountCurrency()
        {
            string? currency = (_lastBalance != null && _lastBalance.BalanceInfos.Count > 0
                    ? _lastBalance.BalanceInfos[0].Currency
                    : null)
                ?? _apiService?.AccountCurrency;

            return string.IsNullOrWhiteSpace(currency) ? "CNY" : currency.ToUpperInvariant();
        }

        /// <summary>
        /// 订阅底层 API 服务的单次请求完成事件。ApiService 重建时先解绑旧实例。
        /// </summary>
        private void SubscribeApiRequestCompletion(IChatCompletionProvider? service)
        {
            if (ReferenceEquals(_requestCompletedSubscribedService, service))
                return;

            if (_requestCompletedSubscribedService != null)
                _requestCompletedSubscribedService.RequestCompleted -= OnApiRequestCompleted;

            _requestCompletedSubscribedService = service;
            if (service != null)
                service.RequestCompleted += OnApiRequestCompleted;
        }

        /// <summary>
        /// 每次底层 API 请求完成后，异步刷新右下角上下文/Token 显示。
        /// </summary>
        private void OnApiRequestCompleted()
        {
            if (_disposed) return;

            _ = Dispatcher.InvokeAsync(
                new Action(() =>
                {
                    if (!_disposed)
                        RefreshConsumptionDisplay();
                }),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        /// <summary>
        /// 若 API 返回了新的 usage 数据，使用实际 prompt_tokens 校准上下文估算器。
        /// 同一次 usage 的去重由 ContextManager.CalibrateFromApiUsage 统一负责——
        /// 本方法无法感知 BaseAgent 工具循环内的上报，若在此重复判断反而会造成
        /// 两处标记各自为政（此前正是该原因导致同一 usage 被 EMA 叠加两次）。
        /// </summary>
        private void CalibrateContextIfNeeded()
        {
            var usage = _apiService?.LastUsage;
            if (usage == null) return;

            long currentPromptTokens = usage.PromptTokens;
            if (currentPromptTokens <= 0) return;

            _contextManager.CalibrateFromApiUsage(currentPromptTokens);
        }

        /// <summary>
        /// 使用缓存的余额数据刷新显示（不发起 API 请求），语言切换时调用。
        /// </summary>
        private void RefreshBalanceDisplay()
        {
            if (!CanQueryBalance)
            {
                RefreshConsumptionDisplay();
                return;
            }

            if (_lastBalance != null)
            {
                UpdateBalanceDisplay(_lastBalance);
            }
            else
            {
                RefreshConsumptionDisplay();
            }
        }

        /// <summary>
        /// 隐藏官方端点专用的余额显示；非官方端点不展示余额，也不展示空标签。
        /// </summary>
        private void HideBalanceDisplay()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(HideBalanceDisplay);
                return;
            }

            if (BalanceLabel != null)
                BalanceLabel.Text = string.Empty;
            if (BalanceBar != null)
                BalanceBar.Visibility = System.Windows.Visibility.Collapsed;
        }

        /// <summary>
        /// 余额不可用（非官方端点，或官方端点尚未查询到余额）时的回退显示：
        /// 仍然展示本会话 token 消耗与上下文窗口占用，仅当两者均无内容时才折叠整条标签。
        /// </summary>
        private void ShowConsumptionFallback()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(ShowConsumptionFallback);
                return;
            }

            var balanceBar = BalanceBar;
            var balanceLabel = BalanceLabel;
            if (balanceBar == null || balanceLabel == null) return;

            string consumptionText = FormatSessionConsumption();
            if (string.IsNullOrEmpty(consumptionText))
            {
                HideBalanceDisplay();
                return;
            }

            balanceLabel.Text = consumptionText;
            balanceBar.Visibility = System.Windows.Visibility.Visible;
        }

        #endregion

        #region IDisposable

        /// <summary>
        /// 释放资源，取消事件订阅，保存对话。
        /// 幂等：重复调用不会产生副作用。
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            DeepSeekOptionsPage.SettingsChanged -= OnSettingsChanged;
            OfficialModelCatalogService.ModelsChanged -= OnOfficialModelsChanged;

            // ── 退订全局语言变更事件 ──
            // 必须退订：LocalizationService 是进程级单例，其事件列表会强引用本控件。
            // 控件在测试里于临时 STA 线程上构造，若不退订，该线程的 Dispatcher
            // 会被后续任何一次 SetLanguage 命中，使整个测试运行挂起。
            try
            {
                LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Dispose] 退订语言变更事件失败: {ex.Message}");
            }

            // ── 退订待处理改动变更事件 ──
            UnsubscribeChangeSummary();

            // ── 取消主题事件订阅 ──
            _themeService.ThemeChanged -= OnThemeChanged;
            _contextManager.CompressionStateChanged -= OnCompressionStateChanged;

            // ── 取消 SolutionEvents 订阅 ──
            try
            {
                SolutionEvents.OnAfterOpenSolution -= OnAfterOpenSolution;
                SolutionEvents.OnAfterCloseSolution -= OnAfterCloseSolution;
                SolutionEvents.OnAfterOpenFolder -= OnAfterOpenFolder;
                SolutionEvents.OnAfterCloseFolder -= OnAfterCloseFolder;
                Logger.Info("[Dispose] [会话] SolutionEvents 监听已取消");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Dispose] [会话] 取消 SolutionEvents 失败: {ex.Message}");
            }

            CancelStreaming();
            DisposeStreamingCts();
            try
            {
                _flushIdleTimer?.Stop();
                _flushIdleTimer?.Dispose();
                _flushIdleTimer = null;
                _flushIdleTimerCreated = false;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[Dispose] 释放流式空闲定时器失败: {ex.GetType().Name}");
            }
            StopBalanceTimer();
            StopInflightSnapshotTimer();
            StopPricingPeriodTimer();
            StopConversationElapsedTimer();
            _conversationElapsedTimer = null;
            SubscribeApiRequestCompletion(null);
            // 同一实例可能同时被 _apiService 与 _chatProvider 引用，只释放一次
            _chatProvider?.Dispose();
            _chatProvider = null;
            _apiService = null;
            _webSearchService?.Dispose();
            _mcpManager?.Dispose();

            // ── WebView2：阻断后续渲染并解绑事件 ──
            // _loadAndShowTask / _webViewInitializationTask 没有 CancellationToken，无法取消，
            // 改由 _disposed 守卫（TryGetLiveCoreWebView 与 UpdateBrowser 入口）拦截其后续渲染。
            // 此处不主动 Dispose 控件：VS 恢复布局时可能复用同一控件，重建统一交给 UpdateBrowser 处理。
            // 记录释放时的挂载状态：用于判断「控件是否在 Dispose 之前就已脱离宿主」。
            try
            {
                Logger.Info($"[WebViewLifecycle] dispose | view={ChatWebView?.GetHashCode() ?? 0} | hostContent={(ChatWebViewHost.Content == null ? "null(已摘除)" : "存在")} | controlLoaded={IsLoaded}");
            }
            catch (Exception ex)
            {
                Logger.Debug($"[WebViewLifecycle] dispose 状态记录失败: {ex.GetType().Name}");
            }
            _suppressWebViewUpdate = true;
            DetachChatWebViewEvents(ChatWebView);

            if (_agentFactory != null)
            {
                if (_activeAgent != null)
                {
                    UnbindAgentEvents(_activeAgent);
                }
                _agentFactory.Dispose();
                _agentFactory = null;
                _activeAgent = null;
            }

            SaveCurrentSession();

            // 后台写盘通道是「提交即返回」，必须在此同步冲刷：
            // 否则关闭面板/退出 VS 时，最后一次会话保存还没落到磁盘就随进程消失。
            ChatPersistenceService.FlushBackgroundWrites();

            // ── 清理临时上下文文件 ──
            CleanupTempContextFiles();

            Logger.Info("[Dispose] DeepSeekChatControl 已释放");
        }

        private void OnCompressionStateChanged(bool isCompressing, double usagePercent)
        {
            void ApplyStatus()
            {
                if (isCompressing)
                {
                    _statusBeforeCompression = StatusLabel.Text;
                    StatusLabel.Text = string.Format(
                        LocalizationService.Instance["status.compressing"],
                        usagePercent);
                    return;
                }

                StatusLabel.Text = !string.IsNullOrWhiteSpace(_statusBeforeCompression)
                    ? _statusBeforeCompression
                    : _isGenerating
                        ? LocalizationService.Instance["status.analyzing"]
                        : LocalizationService.Instance["status.ready"];
                _statusBeforeCompression = null;
            }

            if (Dispatcher.CheckAccess())
                ApplyStatus();
            else
                _ = Dispatcher.InvokeAsync(ApplyStatus);
        }

        /// <summary>
        /// 清理 %LocalAppData%\DeepSeekVS\temp\context\ 目录中的临时文件。
        /// </summary>
        private static void CleanupTempContextFiles()
        {
            try
            {
                string tempContextDir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DeepSeekVS", "temp", "context");

                if (System.IO.Directory.Exists(tempContextDir))
                {
                    System.IO.Directory.Delete(tempContextDir, recursive: true);
                    Logger.Info($"[Cleanup] 已清理临时上下文目录: {tempContextDir}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Cleanup] 清理临时上下文目录失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 更新输入框占位文字（跟随 i18n 语言设置）。
        /// </summary>
        private void UpdateInputPlaceholder()
        {
            try
            {
                InputPlaceholder.Text = LocalizationService.Instance["input.placeholder"];
            }
            catch (Exception ex)
            {
                Logger.Warn($"[i18n] 更新输入框占位文字失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 重建搜索引擎下拉项（跟随 i18n 语言设置）。
        /// 项文本在中英文下不同（如 Baidu / 百度搜索），语言切换时必须重建，
        /// 否则下拉框停留在旧语言。重建后恢复原选中项，避免切换语言导致引擎被重置。
        /// </summary>
        private void RefreshSearchEngineItems()
        {
            try
            {
                if (WebSearchEngineComboBox == null) return;

                var L = LocalizationService.Instance;
                string? previousEngine = GetSelectedSearchEngineId();

                var ids = new List<string>();
                var items = new List<string>();

                // DeepSeek 官方 Search/Fetch 仅在官方 API 来源下提供，且为首选默认项。
                if (IsOfficialSource)
                {
                    ids.Add("DeepSeek");
                    items.Add(" " + L["websearch.searchEngine.deepseek"]);
                }
                ids.Add("Baidu");
                items.Add(" " + L["websearch.searchEngine.baidu"]);
                ids.Add("Bing");
                items.Add(" " + L["websearch.searchEngine.bing"]);
                ids.Add("DuckDuckGo");
                items.Add(" " + L["websearch.searchEngine.duckduckgo"]);

                _searchEngineIds = ids.ToArray();
                WebSearchEngineComboBox.ItemsSource = items;

                // 按引擎 Id（而非索引）恢复选中项：端点来源变化导致列表长度改变时也不会错位。
                int restoreIndex = previousEngine == null
                    ? -1
                    : Array.IndexOf(_searchEngineIds, previousEngine);
                if (restoreIndex >= 0)
                    WebSearchEngineComboBox.SelectedIndex = restoreIndex;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[i18n] 重建搜索引擎下拉项失败: {ex.Message}");
            }
        }

        /// <summary>当前下拉框选中项对应的引擎 Id；无选中项时返回 null。</summary>
        private string? GetSelectedSearchEngineId()
        {
            int index = WebSearchEngineComboBox?.SelectedIndex ?? -1;
            return index >= 0 && index < _searchEngineIds.Length ? _searchEngineIds[index] : null;
        }

        /// <summary>引擎 Id 在当前下拉项中的索引；不存在时返回 -1。</summary>
        private int IndexOfSearchEngine(string engineId)
            => Array.IndexOf(_searchEngineIds, engineId);

        /// <summary>
        /// 更新所有按钮的 ToolTip 和文本（跟随 i18n 语言设置）。
        /// </summary>
        private void UpdateAllTooltips()
        {
            try
            {
                var L = LocalizationService.Instance;

                // 顶部按钮
                DeleteSessionButton.ToolTip = L["input.deleteConversationTip"];
                AddContextButton.ToolTip = L["input.addContextTip"];
                UploadButton.ToolTip = L["input.uploadFileTip"];
                NewChatButton.ToolTip = L["input.newChat"];
                NewChatButton.Content = L["input.newChat"];
                ClearButton.Content = L["input.clearChat"];
                ClearButton.ToolTip = L["input.clearChatConfirmTip"];

                // ── 历史浮层 / 发送区（此前 XAML 硬编码中文，英文界面下泄漏）──
                if (HistoryToggleButton != null)
                    HistoryToggleButton.ToolTip = L["input.historyToggleTip"];
                if (StopButton != null)
                    StopButton.ToolTip = L["input.stopGenerationTip"];
                if (SendButton != null)
                    SendButton.ToolTip = L["input.sendMessageTip"];

                // 添加上下文菜单项
                AddActiveDocMenuItem.Header = L["input.attachActiveDocument"];
                AddActiveDocMenuItem.ToolTip = L["input.attachActiveDocTip"];
                AddProjectFileMenuItem.Header = L["input.attachProjectFile"];
                AddProjectFileMenuItem.ToolTip = L["input.attachProjectFileTip"];
                AddAllFilesMenuItem.Header = L["input.attachAllProjectFiles"];
                AddAllFilesMenuItem.ToolTip = L["input.attachAllFilesTip"];
                AddSelectionMenuItem.Header = L["input.attachSelection"];
                AddSelectionMenuItem.ToolTip = L["input.attachSelectionTip"];
                AddDebugMenuItem.Header = L["input.attachDebug"];
                AddDebugMenuItem.ToolTip = L["input.attachDebugTip"];

                // 模型选择 tooltip
                if (ModelComboBox != null)
                    ModelComboBox.ToolTip = L["input.modelTip"];

                // 搜索引擎 tooltip
                if (WebSearchEngineComboBox != null)
                    WebSearchEngineComboBox.ToolTip = L["input.searchEngineTip"];
            }
            catch (Exception ex)
            {
                Logger.Warn($"[i18n] 更新 ToolTip 失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 更新 UI 标签文本（跟随 i18n 语言设置）。
        /// 包括深度思考复选框等非 ToolTip 的 UI 元素。
        /// </summary>
        private void UpdateUiLabels()
        {
            try
            {
                var L = LocalizationService.Instance;

                // 深度思考复选框
                if (ThinkingCheckBox != null)
                    ThinkingCheckBox.Content = L["chat.thinkingCheckbox"];

                // @agent / /skill 弹出框标题
                if (AgentPopupTitle != null)
                    AgentPopupTitle.Text = L["popup.agentTitle"];
                if (SkillPopupTitle != null)
                    SkillPopupTitle.Text = L["popup.skillTitle"];

                // ── 状态栏默认文本 ──
                if (StatusLabel != null && string.IsNullOrEmpty(StatusLabel.Text))
                    StatusLabel.Text = L["status.ready"];

                // ── 审批控制栏：I18n 扩展不会自动跟随语言切换，需手动刷新标签与下拉框 ──
                if (ApprovalModeLabel != null)
                    ApprovalModeLabel.Text = L["chat.approvalModeLabel"];
                RefreshApprovalModeComboBox();

                // ── 当前计价时段徽标 ──
                UpdatePricingPeriodBadge();

                // ── 文件改动列表：标题文案随语言切换 ──
                RefreshChangeSummary();
            }
            catch (Exception ex)
            {
                Logger.Warn($"[i188] 更新 UI 标签失败: {ex.Message}");
            }
        }

        #region Approval Mode

        /// <summary>
        /// 审批模式选项数据类，用于绑定 ComboBox。
        /// </summary>
        private class ApprovalModeOption
        {
            public Models.ApprovalMode Mode { get; set; }
            public string DisplayText { get; set; } = string.Empty;
        }

        /// <summary>
        /// 初始化审批模式下拉框，从设置中加载当前模式。
        /// </summary>
        private void InitializeApprovalModeComboBox()
        {
            var L = LocalizationService.Instance;
            var options = new[]
            {
                new ApprovalModeOption { Mode = Models.ApprovalMode.BlockAll, DisplayText = L["approval.blockAll"] },
                new ApprovalModeOption { Mode = Models.ApprovalMode.AllowAll, DisplayText = L["approval.allowAll"] },
                new ApprovalModeOption { Mode = Models.ApprovalMode.SmartBlock, DisplayText = L["approval.smartBlock"] },
            };

            ApprovalModeComboBox.ItemsSource = options;
            ApprovalModeComboBox.DisplayMemberPath = "DisplayText";
            ApprovalModeComboBox.SelectedValuePath = "Mode";

            // 从设置恢复
            string savedMode = _options?.ApprovalMode ?? "SmartBlock";
            ApprovalModeComboBox.SelectedValue = savedMode switch
            {
                "BlockAll" => Models.ApprovalMode.BlockAll,
                "AllowAll" => Models.ApprovalMode.AllowAll,
                _ => Models.ApprovalMode.SmartBlock,
            };

            // 确保默认选中
            if (ApprovalModeComboBox.SelectedIndex < 0)
                ApprovalModeComboBox.SelectedValue = Models.ApprovalMode.SmartBlock;

            // 同步缓存，供后台线程快速判断审批模式
            _cachedApprovalMode = ApprovalModeComboBox.SelectedValue is Models.ApprovalMode initMode
                ? initMode
                : Models.ApprovalMode.SmartBlock;
        }

        /// <summary>
        /// 从设置恢复审批模式下拉框选中值。
        /// </summary>
        private void RefreshApprovalModeFromSettings()
        {
            if (ApprovalModeComboBox == null || _options == null) return;
            string savedMode = _options.ApprovalMode ?? "SmartBlock";
            ApprovalModeComboBox.SelectedValue = savedMode switch
            {
                "BlockAll" => Models.ApprovalMode.BlockAll,
                "AllowAll" => Models.ApprovalMode.AllowAll,
                _ => Models.ApprovalMode.SmartBlock,
            };
            if (ApprovalModeComboBox.SelectedIndex < 0)
                ApprovalModeComboBox.SelectedValue = Models.ApprovalMode.SmartBlock;

            // 同步缓存，供后台线程快速判断审批模式
            _cachedApprovalMode = ApprovalModeComboBox.SelectedValue is Models.ApprovalMode settingsMode
                ? settingsMode
                : Models.ApprovalMode.SmartBlock;
        }

        /// <summary>
        /// 构建模型下拉框选项：DeepSeek 官方目录条目 + 自定义端点条目（带"（自定义端点）"后缀，
        /// 与官方同名模型并存、可区分；选中时按条目来源路由到对应端点与密钥）。
        /// </summary>
        private System.Collections.Generic.IReadOnlyList<ModelListItem> BuildModelListItems()
        {
            var items = new System.Collections.Generic.List<ModelListItem>();
            foreach (var model in OfficialModelCatalogService.GetMetadata())
                items.Add(ModelListItem.Official(model.Id, model.DisplayName));

            var customMetadata = _options == null
                ? null
                : DeepSeekOptionsPage.ParseCustomModelMetadata(_options.CustomModelMetadata);
            foreach (var custom in _options?.GetCustomModelEntries()
                ?? Array.Empty<CustomEndpointModelEntry>())
            {
                DeepSeekOptionsPage.ModelExtraMetadata? extra = null;
                customMetadata?.TryGetValue(custom.Model, out extra);
                items.Add(ModelListItem.Custom(
                    custom.Model,
                    extra?.DisplayName,
                    custom.EndpointId,
                    custom.EndpointName));
            }
            return items;
        }

        /// <summary>
        /// 从设置恢复模型下拉框选中值（含自定义模型条目，选中当前生效模型）。
        /// </summary>
        private void RefreshModelFromSettings()
        {
            if (ModelComboBox == null) return;

            // _options 尚未注入（如构造函数阶段）时，仍重建条目以刷新语言相关的后缀，
            // 并按模型名保留原选中项，避免语言切换后回落到第一项。
            if (_options == null)
            {
                var previous = ModelComboBox.SelectedItem as ModelListItem;
                ModelComboBox.ItemsSource = BuildModelListItems();
                if (previous != null)
                {
                    foreach (var item in ModelComboBox.Items.OfType<ModelListItem>())
                    {
                        if (item.Source == previous.Source &&
                            string.Equals(item.Model, previous.Model, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(item.EndpointId, previous.EndpointId, StringComparison.Ordinal))
                        {
                            ModelComboBox.SelectedItem = item;
                            break;
                        }
                    }
                }
                return;
            }

            ModelComboBox.ItemsSource = BuildModelListItems();

            // 高亮当前生效条目：按 Resolver 输出的来源 + 模型名匹配
            var config = DeepSeekEndpointResolver.Resolve(_options);
            var expectedSource = config.IsCustom
                ? ModelListItem.EntrySource.Custom
                : ModelListItem.EntrySource.Official;
            foreach (var item in ModelComboBox.Items.OfType<ModelListItem>())
            {
                if (item.Source == expectedSource &&
                    string.Equals(item.Model, config.Model, StringComparison.OrdinalIgnoreCase) &&
                    (!config.IsCustom ||
                     string.Equals(item.EndpointId, config.EndpointId, StringComparison.Ordinal)))
                {
                    ModelComboBox.SelectedItem = item;
                    break;
                }
            }
        }

        /// <summary>官方模型列表从 /models 接口刷新完成后，回到 UI 线程重建下拉框。</summary>
        private void OnOfficialModelsChanged()
        {
            if (_disposed) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                RefreshModelFromSettings();
                SyncApiEndpointFromSettings();
                // 推理档位同样来自接口声明，目录更新后需重建并按新范围收敛。
                ExecuteWithoutCoreControlEvents(RefreshReasoningEffortFromSettings);
                SyncThinkingToApiService();
                ApplyContextBudgetFromSettings();
            });
        }

        /// <summary>
        /// 从设置恢复推理强度下拉框：档位来自当前模型的 /models 声明，
        /// 保存值不在声明内时回落到接口默认档位或 high。
        /// </summary>
        private void RefreshReasoningEffortFromSettings()
        {
            if (EffortComboBox == null || _options == null) return;
            var levels = ResolveEffortLevels();
            EffortComboBox.ItemsSource = levels;
            EffortComboBox.SelectedItem = ResolveEffortForModel(levels);
        }

        /// <summary>当前模型可用的推理档位：官方接口声明优先，未提供时回退 low/high/max。</summary>
        private System.Collections.Generic.IReadOnlyList<string> ResolveEffortLevels()
        {
            var declared = OfficialModelCatalogService.GetEffortLevels(GetEffectiveModel());
            return declared.Count > 0 ? declared : DeepSeekOptionsPage.DefaultReasoningEfforts;
        }

        /// <summary>把设置里的 effort 收敛到当前模型声明范围内，避免请求出现非法档位。</summary>
        private string ResolveEffortForModel(
            System.Collections.Generic.IReadOnlyList<string>? levels = null)
        {
            levels ??= ResolveEffortLevels();
            string saved = _options?.ReasoningEffort ?? string.Empty;
            var match = levels.FirstOrDefault(
                level => string.Equals(level, saved, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                return match;

            string? declaredDefault = OfficialModelCatalogService
                .TryGetMetadata(GetEffectiveModel())?.DefaultEffortLevel;
            var defaultValue = levels.FirstOrDefault(
                level => string.Equals(level, declaredDefault, StringComparison.OrdinalIgnoreCase))
                ?? levels.FirstOrDefault(
                    level => string.Equals(level, "high", StringComparison.OrdinalIgnoreCase));

            return defaultValue ?? levels.FirstOrDefault() ?? "high";
        }

        /// <summary>
        /// Refreshes the model, thinking, and reasoning controls from the options store.
        /// </summary>
        private void RefreshCoreControlsFromSettings()
        {
            if (_options == null) return;

            ExecuteWithoutCoreControlEvents(() =>
            {
                RefreshApprovalModeFromSettings();
                RefreshModelFromSettings();
                if (ThinkingCheckBox != null)
                    ThinkingCheckBox.IsChecked = _options.IsThinkingEnabled;
                RefreshReasoningEffortFromSettings();
                UpdateEndpointCapabilityControls();
            });

            SyncApiEndpointFromSettings();
            SyncThinkingToApiService();
            ApplyContextBudgetFromSettings();
        }

        private void ExecuteWithoutCoreControlEvents(Action action)
        {
            bool wasRefreshing = _isRefreshingCoreControls;
            _isRefreshingCoreControls = true;
            try
            {
                action();
            }
            finally
            {
                _isRefreshingCoreControls = wasRefreshing;
            }
        }

        /// <summary>
        /// 根据当前端点的 reasoning 能力显示/隐藏思考控件；
        /// 余额等真正 DeepSeek 官方专属控件仍由 IsOfficialSource 单独门控。
        /// FIM 由 InlinePredictionManager 使用同一 Resolver 在请求侧门控。
        /// </summary>
        private void UpdateEndpointCapabilityControls()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(UpdateEndpointCapabilityControls);
                return;
            }

            var config = DeepSeekEndpointResolver.Resolve(_options);
            var reasoning = ReasoningCapabilityConfig.Infer(config.BaseUrl, config.Model);

            if (ThinkingCheckBox != null)
            {
                ThinkingCheckBox.Visibility = reasoning.HasReasoningOptions
                    ? System.Windows.Visibility.Visible
                    : System.Windows.Visibility.Collapsed;
                ThinkingCheckBox.IsEnabled = !reasoning.AlwaysThinking;
                if (reasoning.AlwaysThinking)
                    ThinkingCheckBox.IsChecked = true;
                else if (_options != null)
                    ThinkingCheckBox.IsChecked = _options.IsThinkingEnabled;
            }
            if (EffortComboBox != null)
            {
                EffortComboBox.Visibility = reasoning.SupportsEffort
                    ? System.Windows.Visibility.Visible
                    : System.Windows.Visibility.Collapsed;
            }

            UpdatePricingPeriodBadge();

            if (!IsOfficialSource)
            {
                StopBalanceTimer();
                // 切离官方端点后丢弃余额缓存：否则残留缓存会让刷新走到余额分支并折叠整条标签，
                // 导致自定义端点下 token 与上下文信息一并消失
                _lastBalance = null;
                RefreshConsumptionDisplay();
                return;
            }

            StartBalanceTimer();
        }

        /// <summary>
        /// 刷新审批模式下拉框的显示文本（语言切换时调用）。
        /// </summary>
        private void RefreshApprovalModeComboBox()
        {
            if (ApprovalModeComboBox?.ItemsSource is ApprovalModeOption[] options)
            {
                ExecuteWithoutCoreControlEvents(() =>
                {
                    var L = LocalizationService.Instance;
                    foreach (var opt in options)
                    {
                        opt.DisplayText = opt.Mode switch
                        {
                            Models.ApprovalMode.BlockAll => L["approval.blockAll"],
                            Models.ApprovalMode.AllowAll => L["approval.allowAll"],
                            Models.ApprovalMode.SmartBlock => L["approval.smartBlock"],
                            _ => opt.DisplayText,
                        };
                    }
                    // 强制刷新 ItemsSource 绑定
                    var selectedValue = ApprovalModeComboBox.SelectedValue;
                    ApprovalModeComboBox.ItemsSource = null;
                    ApprovalModeComboBox.ItemsSource = options;
                    ApprovalModeComboBox.SelectedValue = selectedValue;

                    // 同步缓存，供后台线程快速判断审批模式
                    _cachedApprovalMode = ApprovalModeComboBox.SelectedValue is Models.ApprovalMode refreshedMode
                        ? refreshedMode
                        : Models.ApprovalMode.SmartBlock;
                });
            }
        }

        /// <summary>
        /// 获取当前审批模式。
        /// </summary>
        public Models.ApprovalMode GetCurrentApprovalMode()
        {
            if (ApprovalModeComboBox?.SelectedValue is Models.ApprovalMode mode)
                return mode;
            return Models.ApprovalMode.SmartBlock;
        }

        private volatile Models.ApprovalMode _cachedApprovalMode = Models.ApprovalMode.SmartBlock;

        /// <summary>
        /// 真正的"格式化磁盘"调用：format 必须作为命令起始，且紧跟盘符或 /fs 参数。
        /// 不能用宽松的"出现 format + 盘符字样"匹配，否则 `Get-Date -Format "HH:mm"`
        /// 里引号内的 X: 形态会被误报，使普通取时间命令被拦下要求审批。
        /// </summary>
        private static readonly System.Text.RegularExpressions.Regex FormatDiskRegex =
            new(@"(?<![\w\\/])(?:format\.com|format)(?![\w-])(?:\s+(?:/[a-z]+:(?:""[^""]*""|[^\s]+)|[A-Za-z]:))",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>
        /// 包安装类命令（pip / npm / nuget / cargo / go / gem / choco / winget 等）。
        /// 这类命令会改动本机或项目依赖，不应硬拦截（build_solution 也管不到），
        /// 但必须进入审批流程由用户确认。
        /// </summary>
        internal static bool IsPackageInstallCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return false;

            string cmd = command.ToLowerInvariant();

            string[] patterns =
            {
                "pip install", "pip3 install",
                "python -m pip install", "py -m pip install",
                "npm install", "npm i ", "npm add ",
                "yarn add ", "yarn install",
                "pnpm add ", "pnpm install",
                "nuget install", "nuget add ",
                "dotnet add package", "dotnet tool install",
                "cargo add ", "cargo install",
                "go get ", "go install ",
                "gem install",
                "choco install", "winget install", "scoop install",
                "composer require",
                "apt-get install", "apt install", "brew install",
            };

            foreach (string pattern in patterns)
            {
                if (cmd.Contains(pattern, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 智能拦截模式（SmartBlock）下是否需要用户审批：
        /// 真正的危险命令，或会改动依赖的包安装命令。
        /// 注意：这里返回 true 只表示「弹审批」，硬拦截仍由
        /// <c>RunInTerminalTool.DetectDangerousCommand</c> 负责。
        /// </summary>
        internal static bool RequiresApproval(string command, string actionType)
            => IsDangerousCommand(command, actionType)
               || IsPackageInstallCommand(command);

        /// <summary>
        /// 检测命令是否危险（用于智能拦截模式）。
        /// 检查终端命令、文件删除等操作中是否包含危险模式。
        /// </summary>
        /// <param name="command">待执行的命令字符串</param>
        /// <param name="actionType">操作类型</param>
        /// <returns>true 表示命令危险，需要用户审批</returns>
        public static bool IsDangerousCommand(string command, string actionType)
        {
            if (string.IsNullOrWhiteSpace(command))
                return false;

            // 文件删除始终视为需要审批
            if (actionType == "file_delete")
                return true;

            // 转小写进行模式匹配
            string cmd = command.ToLowerInvariant().Trim();

            // ── 高危系统命令 ──
            // format / diskpart 等磁盘操作。
            // 注意不能用"包含 format + 任意盘符字样"判定：PowerShell 的
            // `Get-Date -Format "HH:mm"` 里引号内就是 X: 形态，会被误报，
            // 使普通取时间命令在智能拦截模式下被拦下要求审批。
            if (FormatDiskRegex.IsMatch(cmd))
                return true;
            if (cmd.Contains("format-volume") || cmd.Contains("diskpart"))
                return true;

            // ── 危险删除操作 ──
            // rm -rf / 或系统目录
            if ((cmd.Contains("rm ") || cmd.Contains("rmdir ")) && cmd.Contains("-rf"))
            {
                if (cmd.Contains(" /") || cmd.Contains(" ~") || cmd.Contains("/*")
                    || cmd.Contains("c:\\") || cmd.Contains("/windows") || cmd.Contains("/system"))
                    return true;
            }
            // del /f /s 系统路径
            if (cmd.Contains("del ") && (cmd.Contains("/s") || cmd.Contains("/f")) && cmd.Contains("c:\\"))
                return true;
            // Remove-Item 危险路径
            if (cmd.Contains("remove-item") && cmd.Contains("-recurse") && cmd.Contains("-force"))
            {
                if (cmd.Contains("c:\\windows") || cmd.Contains("c:\\program files")
                    || cmd.Contains("$env:systemroot") || cmd.Contains("/etc"))
                    return true;
            }

            // ── 危险的 git 操作 ──
            if (cmd.Contains("git push") && (cmd.Contains("--force") || cmd.Contains("-f"))
                && (cmd.Contains("master") || cmd.Contains("main")))
                return true;
            if (cmd.Contains("git reset") && cmd.Contains("--hard"))
                return true;
            if (cmd.Contains("git clean") && (cmd.Contains("-fd") || cmd.Contains("-df")))
                return true;

            // ── 关机/重启命令 ──
            if (cmd.Contains("shutdown") && (cmd.Contains("/s") || cmd.Contains("/r") || cmd.Contains("/t")))
                return true;
            if (cmd.Contains("restart-computer") || cmd.Contains("stop-computer"))
                return true;

            // ── 远程执行 / 下载并执行 ──
            if ((cmd.Contains("iex ") || cmd.Contains("invoke-expression") || cmd.Contains("invoke-webrequest")
                || cmd.Contains("iwr ")) && cmd.Contains("|"))
                return true;
            if (cmd.Contains("wget ") && cmd.Contains("| sh"))
                return true;
            if (cmd.Contains("curl ") && cmd.Contains("| bash"))
                return true;

            // ── 系统配置修改 ──
            if (cmd.Contains("set-executionpolicy") && !cmd.Contains("-scope process"))
                return true;
            if (cmd.Contains("reg delete") && (cmd.Contains("hklm") || cmd.Contains("hkey_local_machine")))
                return true;

            // ── 数据库危险操作 ──
            if ((cmd.Contains("drop table") || cmd.Contains("drop database") || cmd.Contains("truncate table"))
                && !cmd.Contains("if exists"))
                return true;
            if (cmd.Contains("delete from") && !cmd.Contains("where"))
                return true;

            return false;
        }

        #endregion

        /// <summary>
        /// 更新 Agent 模式徽章显示。
        /// </summary>
        public void UpdateAgentModeBadge()
        {
            try
            {
                if (AgentModeBadge == null || AgentModeText == null) return;

                var agentType = _activeAgent?.Definition.Type ?? Models.AgentType.Ask;

                // Ask 模式为默认，隐藏徽章
                if (agentType == Models.AgentType.Ask)
                {
                    AgentModeBadge.Visibility = System.Windows.Visibility.Collapsed;
                    return;
                }

                AgentModeBadge.Visibility = System.Windows.Visibility.Visible;

                switch (agentType)
                {
                    case Models.AgentType.Plan:
                        AgentModeBadge.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xCC, 0x88, 0x00)); // 橙
                        AgentModeBadge.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEE, 0xAA, 0x22));
                        AgentModeText.Text = "PLAN";
                        break;
                    case Models.AgentType.Edit:
                        AgentModeBadge.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x32)); // 绿
                        AgentModeBadge.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4C, 0xAF, 0x50));
                        AgentModeText.Text = "EDIT";
                        break;
                    case Models.AgentType.Build:
                        AgentModeBadge.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6A, 0x1B, 0x9A)); // 紫
                        AgentModeBadge.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9C, 0x27, 0xB0));
                        AgentModeText.Text = "BUILD";
                        break;
                    case Models.AgentType.Explore:
                        AgentModeBadge.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1A, 0x6D, 0xA0)); // 蓝
                        AgentModeBadge.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x8D, 0xC0));
                        AgentModeText.Text = "EXPLORE";
                        break;
                    default:
                        AgentModeBadge.Visibility = System.Windows.Visibility.Collapsed;
                        break;
                }

                // 徽章缩写（PLAN/EDIT/BUILD/EXPLORE）是与 Agent 类型一一对应的标识，不随语言变化；
                // 但 ToolTip 是面向用户的说明文案，必须本地化（且本方法已加入语言刷新链）。
                var L = LocalizationService.Instance;
                AgentModeBadge.ToolTip = agentType switch
                {
                    Models.AgentType.Plan => L["agent.badge.planTip"],
                    Models.AgentType.Edit => L["agent.badge.editTip"],
                    Models.AgentType.Build => L["agent.badge.buildTip"],
                    Models.AgentType.Explore => L["agent.badge.exploreTip"],
                    _ => null,
                };
            }
            catch (Exception ex)
            {
                Logger.Warn($"[AgentMode] 更新徽章失败: {ex.Message}");
            }
        }

        #endregion


        // ── 流式更新批处理状态 ──
        private class StreamBatchState
        {
            public int MessageIndex;
            /// <summary>
            /// 过程时间线快照（工具调用、思考片段、中间步骤），随 <c>c</c> 下发，
            /// 只渲染在过程折叠块内部。<b>不包含最终答复</b>。
            /// </summary>
            public StringBuilder Content = new(256);
            /// <summary>待推送的最终答复增量，仅用于刷新策略的窗口计算与 <c>cd</c> 兼容通道。</summary>
            public StringBuilder ContentDelta = new(256);
            public StringBuilder Reasoning = new(64);
            public StringBuilder ReasoningDelta = new(256);
            /// <summary>
            /// 最终答复全文（不含过程行），随 <c>fc</c> 下发，渲染在过程折叠块之外的答复区。
            /// 与 <see cref="Content"/> 严格分离：后者只装过程时间线，答复绝不进入折叠块。
            /// </summary>
            public StringBuilder FinalContent = new(256);
            public bool IsComplete;
            public long LastFlushTicks;
            /// <summary>第一条真正推送出去的流式帧时刻（Stopwatch 时间戳），用于落定本轮耗时。</summary>
            public long FirstFrameTicks;
            /// <summary>上次刷新时的完整 Reason 长度，用于兼容全量更新调用点</summary>
            public int LastFlushedReasoningLength;
            /// <summary>上次刷新时的过程时间线长度，用于按"增长量"而非"绝对长度"节流。</summary>
            public int LastFlushedContentLength;
            /// <summary>过程时间线自上次推送后是否变化过（含整体替换），决定本帧是否携带 <c>c</c>。</summary>
            public bool ContentDirty;
        }

        private readonly Dictionary<int, StreamBatchState> _streamBatchStates = new();
        private readonly object _streamBatchLock = new();

        /// <summary>
        /// 空闲超时定时器：每次 BatchStreamingUpdate 调用后重置 300ms，
        /// 到时后强制刷新所有待处理缓冲，确保短暂停顿的内容能被及时渲染。
        /// 只创建一次，重复 Stop/Start 避免反复 Dispose 的开销。
        /// </summary>
        private System.Timers.Timer? _flushIdleTimer;
        private bool _flushIdleTimerCreated;

        private void EnsureFlushIdleTimer()
        {
            if (_flushIdleTimerCreated) return;
            _flushIdleTimerCreated = true;
            _flushIdleTimer = new System.Timers.Timer(300) { AutoReset = false };
            _flushIdleTimer.Elapsed += (_, _) =>
            {
                try
                {
                    if (_disposed)
                        return;

                    Dictionary<int, StreamBatchState> pending;
                    lock (_streamBatchLock)
                    {
                        if (_streamBatchStates.Count == 0) return;
                        pending = new Dictionary<int, StreamBatchState>(_streamBatchStates);
                    }
                    // ── 切换到 UI 线程再调用 BatchStreamingUpdate，避免 PostStreamingUpdate
                    //     访问 ChatWebView.CoreWebView2 时触发跨线程 InvalidOperationException ──
                    _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        foreach (var kvp in pending)
                            BatchStreamingUpdate(kvp.Key);
                    });
                }
                catch { }
            };
        }

        /// <summary>
        /// 批处理流式更新：累积内容变化，仅在间隔达标或显著变化时推送。
        /// </summary>
        /// <param name="content">过程时间线快照（不含最终答复），随 <c>c</c> 渲染在折叠块内。</param>
        /// <param name="finalContent">最终答复全文，随 <c>fc</c> 渲染在折叠块外。</param>
        /// <param name="contentDelta">最终答复增量，并入 <paramref name="finalContent"/> 缓冲。</param>
        private void BatchStreamingUpdate(
            int messageIndex,
            string? content = null,
            string? reasoning = null,
            bool isComplete = false,
            string? reasoningDelta = null,
            string? contentDelta = null,
            string? finalContent = null)
        {
            lock (_streamBatchLock)
            {
                if (!_streamBatchStates.TryGetValue(messageIndex, out var state))
                {
                    state = new StreamBatchState { MessageIndex = messageIndex };
                    _streamBatchStates[messageIndex] = state;
                }

                if (content != null)
                {
                    // content 只承载过程时间线：工具调用、思考片段、中间步骤。
                    // 最终答复走 finalContent / contentDelta，绝不能混进折叠块。
                    state.Content.Clear();
                    state.Content.Append(content);
                    // 整段替换后按新快照重新计算增长量，避免时间线变短时永不刷新。
                    state.LastFlushedContentLength = 0;
                    // 整段被替换：本帧必须携带 c（即使长度变短，例如时间线被重排）。
                    state.ContentDirty = true;
                }
                if (finalContent != null)
                {
                    // 最终答复独立缓存：与过程时间线完全分离，
                    // 避免工具调用等过程行通过 c 漏到折叠块之外的答复区。
                    state.FinalContent.Clear();
                    state.FinalContent.Append(finalContent);
                }
                if (contentDelta != null)
                {
                    // 内容增量就是最终答复增量：并入答复缓冲，随 fc 流式显示在折叠块外。
                    // 同时保留一份到 ContentDelta，供刷新策略按窗口计算增长量（cd 通道兼容）。
                    state.ContentDelta.Append(contentDelta);
                    state.FinalContent.Append(contentDelta);
                }
                if (reasoning != null)
                {
                    state.Reasoning.Clear();
                    state.Reasoning.Append(reasoning);
                }
                if (reasoningDelta != null)
                    state.ReasoningDelta.Append(reasoningDelta);
                if (isComplete)
                    state.IsComplete = true;

                long now = Stopwatch.GetTimestamp();
                // 用 Stopwatch.Frequency 折算毫秒：旧实现把 60_0000 当成固定 tick 数，
                // 隐含假设 QPC 频率恒为 10MHz；其他机器上会得到错误的时间窗。
                long elapsedMs = state.LastFlushTicks == 0
                    ? long.MaxValue
                    : (long)((now - state.LastFlushTicks) * 1000.0 / Stopwatch.Frequency);

                // 刷新决策已抽到 StreamFlushPolicy（可单测）：
                // 纯思考增量只带 rd，不再重发整段正文 c —— 这是长会话里「思考越流越卡」的根因。
                var plan = StreamFlushPolicy.Decide(
                    state.IsComplete,
                    state.ContentDirty,
                    state.Content.Length,
                    state.LastFlushedContentLength,
                    state.ContentDelta.Length,
                    state.Reasoning.Length,
                    state.LastFlushedReasoningLength,
                    state.ReasoningDelta.Length,
                    elapsedMs);

                bool canPostNow = CanPostStreamingUpdateNow();
                if (!canPostNow)
                    _webViewRenderDirtyWhileDetached = true;

                if (plan.Flush && canPostNow)
                {
                    // 首帧时刻 = 前端计时器的起点：两边都从「第一条到达浏览器的帧」起算，
                    // 重启后静态渲染的秒数才会和流式期间看到的一致。
                    if (state.FirstFrameTicks == 0)
                        state.FirstFrameTicks = now;
                    state.LastFlushTicks = now;
                    state.LastFlushedReasoningLength = state.Reasoning.Length;
                    state.LastFlushedContentLength = state.Content.Length;

                    string? contentSnapshot = plan.IncludeContentSnapshot
                        ? state.Content.ToString()
                        : null;
                    // 整段正文为空（纯问答流式）时才退回增量路径。
                    string? contentDeltaSnapshot = plan.IncludeContentDelta
                        ? state.ContentDelta.ToString()
                        : null;
                    string? reasoningSnapshot = plan.IncludeReasoningSnapshot
                        ? state.Reasoning.ToString()
                        : null;
                    string? reasoningDeltaSnapshot = plan.IncludeReasoningDelta
                        ? state.ReasoningDelta.ToString()
                        : null;

                    PostStreamingUpdate(state.MessageIndex,
                        contentSnapshot,
                        reasoningSnapshot,
                        state.IsComplete,
                        reasoningDeltaSnapshot,
                        contentDeltaSnapshot,
                        state.FinalContent.ToString());
                    state.ContentDelta.Clear();
                    state.ReasoningDelta.Clear();
                    state.ContentDirty = false;
                    if (state.IsComplete)
                    {
                        PublishTurnDuration(state, now);
                        _streamBatchStates.Remove(messageIndex);
                    }
                }

                // ── 仍有未推送的变化且未完成：重置空闲超时定时器（300ms 无新输入则强制刷新）──
                // 注意：判定的是「尚未推送的变化」，不是「缓冲区非空」；
                // 后者会让每次刷新后都空转一次 300ms 定时器（旧实现的冗余推送来源之一）。
                bool hasUnflushed = state.ContentDirty
                    || state.ContentDelta.Length > 0
                    || state.ReasoningDelta.Length > 0
                    || (state.Reasoning.Length > 0
                        && state.Reasoning.Length != state.LastFlushedReasoningLength);
                if (canPostNow && !state.IsComplete && hasUnflushed)
                {
                    EnsureFlushIdleTimer();
                    _flushIdleTimer?.Stop();
                    _flushIdleTimer?.Start();
                }
            }
        }

        /// <summary>
        /// 把本轮耗时写回消息对象，随会话持久化：重启后静态重渲染仍能显示
        /// 「已完成，用时 xx s」，而不是退化成只有「已完成」。
        /// 计时起点与前端计时器一致——第一条真正推送到浏览器的流式帧。
        /// </summary>
        private void PublishTurnDuration(StreamBatchState state, long nowTicks)
        {
            if (state.FirstFrameTicks <= 0 || state.MessageIndex < 0)
                return;

            double elapsedSeconds = (nowTicks - state.FirstFrameTicks) * 1.0 / Stopwatch.Frequency;
            if (elapsedSeconds < 0)
                return;

            int rounded = (int)Math.Round(elapsedSeconds, MidpointRounding.AwayFromZero);
            lock (_lock)
            {
                if (state.MessageIndex < _messages.Count)
                    _messages[state.MessageIndex].TurnDurationSeconds = rounded;
            }
        }

        internal sealed class AttachedFileItem
        {
            /// <summary>附件在磁盘上的绝对路径。</summary>
            public string FilePath { get; set; } = string.Empty;

            /// <summary>展示在附件标签上的文件名（不含目录部分）。</summary>
            public string FileName { get; set; } = string.Empty;

            /// <summary>图片附件的缩略图；非图片附件为 null。</summary>
            public BitmapImage? ThumbnailSource { get; set; }

            /// <summary>
            /// 标识该附件是否为图片类型，用于附件模板中「类型图标」与「缩略图」互斥显示，
            /// 避免两者在同一个 Grid 单元格内叠加。
            /// </summary>
            public bool IsImage { get; set; }
        }
    }
}
