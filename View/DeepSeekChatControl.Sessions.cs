using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using DeepSeek_v4_for_VisualStudio.Utils;
using Microsoft.VisualStudio.Shell;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows;
using System.Windows.Input;

namespace DeepSeek_v4_for_VisualStudio.View
{
    /// <summary>
    /// 会话管理：创建、切换、删除、清空会话，以及会话持久化。
    /// </summary>
    public partial class DeepSeekChatControl
    {
        #region 会话输入草稿（运行期内存缓存）

        /// <summary>
        /// 按会话 Id 缓存的输入区草稿（输入框文本 + 待发附件路径）。
        /// <para>
        /// 缓存为运行时快照，同时由 <see cref="InputDraftStore"/> 落盘到
        /// <see cref="StoragePaths.DraftsDirectory"/>：VS 不退出而面板被隐藏、或进程异常终止时，
        /// 没发出去的文本与附件仍能恢复。草稿不写入会话文件，避免污染会话持久化格式。
        /// </para>
        /// <para>
        /// 键为 <see cref="ChatSession.Id"/>，使用序数比较与会话查找口径保持一致。
        /// </para>
        /// </summary>
        private readonly Dictionary<string, SessionInputDraft> _sessionInputDrafts
            = new(StringComparer.Ordinal);

        /// <summary>
        /// 单个会话的输入区草稿快照。
        /// </summary>
        private sealed class SessionInputDraft
        {
            /// <summary>输入框文本。</summary>
            public string Text { get; init; } = string.Empty;

            /// <summary>待发送的附件路径快照，保留用户添加顺序。</summary>
            public List<string> FilePaths { get; init; } = new();
        }

        /// <summary>
        /// 把当前输入区的文本与附件保存为当前活跃会话的草稿。
        /// <para>
        /// 文本与附件同时为空时直接移除条目而不是存空快照，
        /// 否则长期使用后字典里会堆积大量无意义的空草稿。
        /// </para>
        /// </summary>
        private void SaveActiveSessionInputDraft()
        {
            string? sessionId = _activeSession?.Id;
            if (string.IsNullOrEmpty(sessionId)) return;

            string text = InputTextBox.Text ?? string.Empty;
            var filePaths = _attachedFilePaths.ToList();

            if (text.Length == 0 && filePaths.Count == 0)
            {
                _sessionInputDrafts.Remove(sessionId!);
                // 内存为空时同步删掉落盘草稿，否则重启后会把已清空的草稿又恢复出来
                InputDraftStore.Delete(_solutionPath, sessionId);
                return;
            }

            _sessionInputDrafts[sessionId!] = new SessionInputDraft
            {
                Text = text,
                FilePaths = filePaths,
            };

            // 草稿同步落盘：只存内存的话，面板隐藏/进程退出后草稿就丢了
            InputDraftStore.Save(_solutionPath, sessionId, text, filePaths);
        }

        /// <summary>
        /// 从内存缓存恢复指定会话的输入区草稿；该会话没有草稿时清空输入区。
        /// </summary>
        /// <param name="sessionId">目标会话 Id；为空时按「无草稿」处理。</param>
        private void RestoreSessionInputDraft(string? sessionId)
        {
            SessionInputDraft? draft = null;
            if (!string.IsNullOrEmpty(sessionId))
            {
                if (!_sessionInputDrafts.TryGetValue(sessionId!, out draft))
                {
                    // 内存缓存里没有：尝试读盘上上次留下的草稿（重启/重新打开后的恢复入口）
                    if (InputDraftStore.TryLoad(_solutionPath, sessionId, out string diskText, out List<string> diskPaths))
                    {
                        draft = new SessionInputDraft
                        {
                            Text = diskText,
                            FilePaths = diskPaths,
                        };
                        // 回填内存缓存，后续再切回不必重复读盘
                        _sessionInputDrafts[sessionId!] = draft;
                    }
                }
            }

            // 赋值会触发 InputTextBox_TextChanged：占位提示显隐、@ / 补全检测都会随之刷新。
            // 但若草稿末尾正好是 @ 或 /，补全弹框会被自动打开，切会话时属于误弹，这里主动关闭。
            InputTextBox.Text = draft?.Text ?? string.Empty;
            InputTextBox.CaretIndex = InputTextBox.Text.Length;
            if (SkillSuggestionPopup.IsOpen)
                SkillSuggestionPopup.IsOpen = false;
            if (AgentSuggestionPopup.IsOpen)
                AgentSuggestionPopup.IsOpen = false;

            // _attachedFilePaths 是 readonly 集合，只能原地清空后再回填，不能替换引用。
            _attachedFilePaths.Clear();
            if (draft != null && draft.FilePaths.Count > 0)
                _attachedFilePaths.AddRange(draft.FilePaths);

            RefreshAttachedFilesUI();
            UpdatePlaceholderVisibility();
        }

        /// <summary>
        /// 清除当前会话的草稿缓存，并清空输入框与附件列表。
        /// <para>
        /// 发送成功后必须调用：否则切走再切回会把已经发送出去的内容重新填回输入框。
        /// </para>
        /// </summary>
        private void ClearActiveSessionInputDraft()
        {
            DiscardSessionInputDraft(_activeSession?.Id);

            InputTextBox.Text = string.Empty;
            ClearAttachedFiles();
            UpdatePlaceholderVisibility();
        }

        /// <summary>
        /// 删除指定会话的草稿缓存。会话被删除时调用，避免字典随会话数量无限增长。
        /// </summary>
        /// <param name="sessionId">要清理的会话 Id；为空时忽略。</param>
        private void DiscardSessionInputDraft(string? sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return;
            _sessionInputDrafts.Remove(sessionId!);
            // 草稿文件一并删除：发送成功或会话被删除后，不能再在重启时恢复出来
            InputDraftStore.Delete(_solutionPath, sessionId);
        }

        #endregion

        #region Private Methods - Session Management

        /// <summary>
        /// 创建新会话的内部方法（不保存）。
        /// </summary>
        private ChatSession CreateNewSessionInternal()
        {
            ResetConversationElapsedTimer();
            ResetActiveAgentToAsk();
            _builtInToolService?.ResetConversationState();
            ResetSyncedBranchKey();

            // ── 初始化新树 ──
            _tree = new ConversationTree();
            Logger.Info("[Tree] 新会话 → ConversationTree 已初始化");

            // ── 重置 AI 标题生成状态 ──
            _pendingAiTitle = false;
            _firstUserMessageForTitle = null;

            var newSession = new ChatSession
            {
                Id = Guid.NewGuid().ToString("N"),
                // 标题留空：展示层回退为本地化的「新对话」文案，
                // 从而与语言切换解耦（不再把语言写进会话数据）。
                Title = string.Empty,
                CreatedAt = DateTime.Now,
                LastActiveAt = DateTime.Now,
            };

            // 新建会话的内容只有内存持有，不存在「磁盘比内存新」的情况，
            // 直接登记为已加载，避免切走再切回时走按需加载把内存内容覆盖成磁盘旧文件。
            ChatPersistenceService.MarkSessionLoaded(_solutionPath, newSession.Id);

            return newSession;
        }

        /// <summary>
        /// 将当前活跃会话上下文同步到内置工具服务。
        /// MemoryTool 依赖 CurrentSessionId 定位会话记忆目录；漏同步会导致写入 session\_default 共享桶。
        /// </summary>
        private void SyncActiveSessionToBuiltInTools()
        {
            if (_builtInToolService == null) return;
            _builtInToolService.CurrentSessionId = _activeSession?.Id;
            _builtInToolService.CurrentSolutionPath = _solutionPath;
            _builtInToolService.ResetConversationState();
            // 服务侧分支键已随 ResetConversationState 清空，控件侧同步清空避免下次误判「未变化」
            ResetSyncedBranchKey();
        }

        /// <summary>
        /// 删除指定会话的记忆目录（session\{sessionId}\）。异步执行、异常全部捕获。
        /// </summary>
        private void TryDeleteSessionMemory(string? sessionId)
        {
            var memoryService = _memoryService;
            if (memoryService == null || string.IsNullOrWhiteSpace(sessionId)) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    // path 传空字符串 → 删除整个 session\{sessionId}\ 目录（MemoryService.DeleteAsync 递归删除）
                    await memoryService.DeleteAsync(MemoryScope.Session, "", sessionId, _solutionPath);
                    Logger.Info($"[Memory] 已删除会话记忆: {sessionId}");
                }
                catch (System.IO.FileNotFoundException) { /* 无记忆目录，属正常 */ }
                catch (Exception ex) { Logger.Warn($"[Memory] 删除会话记忆失败: {ex.Message}"); }
            });
        }

        /// <summary>
        /// 保存当前活跃会话到容器并持久化。
        /// TreeDataJson 为唯一权威数据源（含所有 user/assistant 消息）。
        /// ApiHistory 保留（含 tool/system 消息，树结构不包含这些角色）。
        /// </summary>
        /// <param name="persist">
        /// 是否立即提交落盘。调用方若紧接着还会再保存一次（例如新建对话会登记新会话并统一提交），
        /// 传 false 可省掉一次对整个容器的完整序列化与写盘请求。
        /// </param>
        private void SaveCurrentSession(bool persist = true)
        {
            SaveSession(_activeSession, persist);
        }

        /// <summary>
        /// 树写盘专用 JSON 选项：把 <see cref="ChatMessage.AttachedImageDataUris"/>（96px 缩略图 base64）
        /// 从序列化元数据中移除，避免 base64 写进会话文件；读盘仍用普通选项以兼容旧文件。
        /// </summary>
        private static readonly System.Text.Json.JsonSerializerOptions TreeWriteJsonOptions = CreateTreeWriteJsonOptions();

        private static System.Text.Json.JsonSerializerOptions CreateTreeWriteJsonOptions()
        {
            return new System.Text.Json.JsonSerializerOptions
            {
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver
                {
                    Modifiers = { RemoveAttachedImageDataUris },
                },
            };
        }

        /// <summary>
        /// 序列化元数据修饰器：从 <see cref="ChatMessage"/> 的持久化属性中移除
        /// <c>attachedImageDataUris</c>（可由 <c>AttachedImagePaths</c> 现场重建）。
        /// </summary>
        private static void RemoveAttachedImageDataUris(System.Text.Json.Serialization.Metadata.JsonTypeInfo typeInfo)
        {
            if (typeInfo.Type != typeof(ChatMessage))
                return;

            for (int i = typeInfo.Properties.Count - 1; i >= 0; i--)
            {
                if (string.Equals(typeInfo.Properties[i].Name, nameof(ChatMessage.AttachedImageDataUris), StringComparison.OrdinalIgnoreCase))
                {
                    typeInfo.Properties.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// 把指定会话的内存状态写入其 <c>History</c> 并按需后台持久化。
        /// <para>
        /// 与「只认当前会话」的旧实现不同：后台任务收尾时传入 run 所属会话，
        /// 保证内容落到它真正属于的会话上，而不是当前正在显示的那个。
        /// </para>
        /// </summary>
        /// <param name="session">目标会话；为 null 时直接返回。</param>
        /// <param name="persist">
        /// 是否立即提交落盘。调用方若紧接着还会再保存一次（例如新建对话会登记新会话并统一提交），
        /// 传 false 可省掉一次对整个容器的完整序列化与写盘请求。
        /// </param>
        private void SaveSession(ChatSession? session, bool persist = true)
        {
            if (session == null || _sessionsContainer == null) return;

            // 只有当前显示会话的状态由控件字段（_tree / _contextManager / 累计统计）权威持有。
            bool isActive = ReferenceEquals(session, _activeSession);

            if (isActive)
            {
                // ── 树状结构序列化 ──
                //     树仍由 _tree 独立持有与序列化，这里只把结果作为快照的一部分，
                //     避免「树写入成功、历史写入失败」造成双源不一致。
                string? treeJson = null;
                if (_tree != null)
                {
                    try
                    {
                        var treeData = _tree.Serialize();
                        // 不缩进：树 JSON 会跟着会话一起写盘，缩进只增加体积与耗时，
                        // 且保存发生在 UI 线程（会话切换/新建），对可读性没有实际收益。
                        treeJson = System.Text.Json.JsonSerializer.Serialize(treeData, TreeWriteJsonOptions);

                        // ── 诊断日志：记录树状态 ──
                        var activePath = _tree.GetActivePath();
                        int userMsgCount = activePath.Count(n => n.Message?.Role == "user");
                        int assistantMsgCount = activePath.Count(n => n.Message?.Role == "assistant");
                        Logger.Info($"[Tree] 保存: 总节点={_tree.TotalNodeCount}, 活跃路径={activePath.Count}节点 (用户={userMsgCount}, 助手={assistantMsgCount}), JSON长度={treeJson.Length}");
                    }
                    catch (Exception ex)
                    {
                        // 序列化失败时快照仍提交历史部分，只是本轮不携带树数据
                        Logger.Error($"[Tree] 序列化失败: {ex.Message}", ex);
                    }
                }
                else
                {
                    Logger.Warn("[Tree] 保存时 _tree 为 null，快照将不包含树数据");
                }

                // ── 历史、摘要、游标与用量：一次导出、一次赋值 ──
                session.History = _contextManager.ExportSnapshot(treeDataJson: treeJson);

                // 登记为「已加载」会话：本进程内新建的会话不经过按需加载读盘，
                // 不登记会导致首次写盘后所有后续保存被未加载守卫跳过，
                // 切回时又会被磁盘上的旧内容覆盖成空对话。
                ChatPersistenceService.MarkSessionLoaded(_solutionPath, session.Id);

                // ── 持久化累计 Cache 统计（重启后恢复显示）──
                if (_apiService != null)
                {
                    session.CumulativeCacheHitTokens = _apiService.TotalCacheHitTokens;
                    session.CumulativeCacheMissTokens = _apiService.TotalCacheMissTokens;
                    session.CumulativePromptTokens = _apiService.TotalPromptTokens;
                    session.CumulativeCompletionTokens = _apiService.TotalCompletionTokens;
                    session.CumulativeCostYuan = _apiService.TotalSessionCostYuan;
                    session.CumulativeCostUsd = _apiService.TotalSessionCostUsd;
                }

                // ── 持久化官方 Search / Fetch 调用次数（按会话，重启后恢复显示）──
                if (_webSearchService != null)
                {
                    session.CumulativeOfficialSearchCount = _webSearchService.OfficialSearchSuccessCount;
                    session.CumulativeOfficialFetchCount = _webSearchService.OfficialFetchSuccessCount;
                }

                // ── 持久化官方 OCR 成功页数（按页计费，重启后恢复费用）──
                session.CumulativeOfficialOcrPageCount = OcrService.OfficialOcrSuccessPageCount;
            }
            else
            {
                // ── 后台会话：绝不能复用当前会话的树/上下文/累计统计 ──
                // _tree、_contextManager 与 _apiService 的累计值都属于「当前显示会话」，
                // 直接导出等于把当前会话的状态写到别人的会话上（会话内容互相串台）。
                // 这里只做增量补充：保留其既有快照（含树），把后台任务的助手消息补进条目列表。
                session.History ??= new SessionHistorySnapshot();
                AppendRunResultToSessionHistory(session);
            }

            // 防御性保证：目标会话必须属于当前容器。
            // 历史上解决方案切换时可残留上一个容器的会话，导致 SaveSessions 写出 0 个会话。
            EnsureSessionTracked(_sessionsContainer, session);

            // 只有当前会话才代表「下次启动恢复到哪个会话」，后台会话不得改写该指针。
            if (isActive)
                _sessionsContainer.ActiveSessionId = session.Id;

            // persist:false 用于「紧接着还会再保存一次」的路径（如新建对话）：
            // 树/历史/统计已经写回会话对象，落盘延后由调用方合并成一次，
            // 避免同一份容器状态被完整序列化并写盘两遍。
            if (persist)
                ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
        }

        /// <summary>
        /// 按会话 Id 在会话容器中重新解析会话对象。
        /// <para>
        /// 后台任务不能在启动时缓存会话对象直接落盘：切换/重载可能替换容器内实例，
        /// 用过期引用保存会写到一份已经不在容器里的会话上（用户看不到结果）。
        /// </para>
        /// </summary>
        /// <param name="sessionId">会话 Id。</param>
        /// <returns>找到则返回会话对象，否则返回 null。</returns>
        private ChatSession? FindSessionById(string? sessionId)
        {
            if (string.IsNullOrEmpty(sessionId) || _sessionsContainer == null) return null;

            return _sessionsContainer.Sessions
                .FirstOrDefault(s => s != null && string.Equals(s.Id, sessionId, StringComparison.Ordinal));
        }

        /// <summary>
        /// 把该会话后台任务产出的助手消息增量补进其 <c>History</c> 快照。
        /// <para>
        /// 只补条目、不改树：树快照由控件 <c>_tree</c> 在切换时序列化，后台执行期间控件树属于
        /// 另一个会话，无法安全地往别人的树 JSON 里插节点。用户切回该会话时重绑定会把消息挂回树，
        /// 随后的正常保存再一并补齐树结构。
        /// </para>
        /// </summary>
        /// <param name="session">目标会话，其 <c>History</c> 不能为 null。</param>
        private void AppendRunResultToSessionHistory(ChatSession session)
        {
            var history = session.History;
            var run = GetRunBySessionId(session.Id);
            if (history == null || run == null) return;

            var msg = run.AssistantMessage;
            if (msg == null || string.IsNullOrEmpty(msg.Content)) return;

            // 收尾可能被多次触发（取消 + finally），用内容比对避免重复条目。
            if (history.Entries != null
                && history.Entries.Any(e => e != null
                    && string.Equals(e.Role, "assistant", StringComparison.Ordinal)
                    && string.Equals(e.Content, msg.Content, StringComparison.Ordinal)))
            {
                return;
            }

            history.Entries ??= new List<ContextEntryDto>();
            history.Entries.Add(new ContextEntryDto
            {
                EntryId = history.NextEntryId++,
                Role = "assistant",
                Content = msg.Content,
                ReasoningContent = msg.ReasoningContent,
                TurnIndex = history.CurrentTurnIndex,
                Replay = true,
            });
        }

        /// <summary>
        /// 任务开始时在会话上写入「执行中」标记并落盘。
        /// <para>
        /// 目的：VS 被强杀、或窗口在任务执行中被重建时，磁盘上能明确看出「这一轮没有收尾」，
        /// 下次加载据此提示「上次执行被中断」，而不是把半截对话当成完整历史静默继续。
        /// Handoff 链共用同一次任务，标记已存在时不重复写入。
        /// </para>
        /// </summary>
        private void BeginActiveRunMarker()
        {
            BeginActiveRunMarker(null);
        }

        /// <summary>
        /// 在任务所属会话上写入「执行中」标记并落盘。
        /// <para>
        /// 与旧实现的关键区别：目标会话按 run 的 SessionId 定位，而不是 <see cref="_activeSession"/>。
        /// 后台执行期间用户可能已切到别的会话，标记必须写在真正跑任务的会话上，
        /// 否则下次加载会误报「当前会话上次执行被中断」。
        /// </para>
        /// </summary>
        /// <param name="run">本次执行的运行态；为 null 时回退到当前显示会话（旧调用路径）。</param>
        private void BeginActiveRunMarker(AgentRun? run)
        {
            var session = FindSessionById(run?.SessionId) ?? _activeSession;
            if (session == null) return;
            if (session.ActiveRun != null) return;  // Handoff 链共用同一次任务

            session.ActiveRun = new SessionActiveRun
            {
                TurnId = _currentAgentTurnId ?? string.Empty,
                AgentType = (_activeAgent?.Definition.Type ?? AgentType.Ask).ToString(),
                StartedAt = DateTime.Now,
            };

            SaveSession(session);
            StartInflightSnapshotTimer();
            Logger.Info($"[任务标记] 已写入执行中标记: session={session.Id}, " +
                $"agent={session.ActiveRun.AgentType}, turn={session.ActiveRun.TurnId}");
        }

        /// <summary>
        /// 任务正常收尾（含取消/异常）时清除「执行中」标记并落盘。
        /// <para>
        /// 清除范围是容器内的全部会话，而不只是 <see cref="_activeSession"/>：
        /// 任务执行中切换会话时，<see cref="_activeSession"/> 已经换成了新会话，
        /// 而标记仍挂在旧会话对象上；只清当前会话会留下一个永久的「未收尾」标记，
        /// 让下次加载误报「上次执行被中断」。
        /// </para>
        /// </summary>
        private void CompleteActiveRunMarker()
        {
            CompleteActiveRunMarker(null);
        }

        /// <summary>
        /// 清除任务所属会话的「执行中」标记并落盘。
        /// <para>
        /// 先按 run 的会话 Id 定向清理，再对容器内其余会话做残留兜底：
        /// 后台任务收尾时 <see cref="_activeSession"/> 可能已经是别的会话，只清当前会话会留下永久标记，
        /// 而只清 run 所属会话又会漏掉历史异常路径遗留的标记，两者必须同时做。
        /// </para>
        /// </summary>
        /// <param name="run">本次执行的运行态；为 null 时按容器全量清理。</param>
        private void CompleteActiveRunMarker(AgentRun? run)
        {
            StopInflightSnapshotTimer();

            bool changed = false;
            var solutionPath = _solutionPath;

            // run 启动时缓存的会话对象可能已被替代，优先按 Id 重新解析。
            var ownerSession = FindSessionById(run?.SessionId) ?? run?.Session;
            if (ownerSession != null)
            {
                if (ownerSession.ActiveRun != null)
                {
                    ownerSession.ActiveRun = null;
                    changed = true;
                }

                // 快照与标记同生命周期：任务正常收尾后快照不应残留，
                // 否则下次加载会把一轮已完成的输出误报成「被中断」。
                InflightTurnSnapshotService.Delete(solutionPath, ownerSession.Id);
            }

            if (_sessionsContainer != null)
            {
                foreach (var session in _sessionsContainer.Sessions)
                {
                    if (session != null)
                        InflightTurnSnapshotService.Delete(solutionPath, session.Id);

                    if (session?.ActiveRun == null) continue;
                    session.ActiveRun = null;
                    changed = true;
                }
            }

            // 即使没有残留标记，也必须落盘最终回复：SyncAgentResponseToTreeAndContextAsync
            // 已把正文/树/历史写回内存，但不再单独提交保存，由这里统一完成一次收尾持久化。
            if (ownerSession == null && _activeSession == null)
                return;

            // 落盘回到标记真正所属的会话，后台任务不得写到当前显示会话上。
            SaveSession(ownerSession ?? _activeSession);
            Logger.Info(
                $"[任务标记] 已{(changed ? "清除执行中标记" : "完成收尾")}: " +
                $"session={ownerSession?.Id ?? _activeSession?.Id}");
        }

        /// <summary>
        /// 清除所有消息上持久化的 HandoffJson 并落盘。
        /// <para>
        /// Handoff 一旦开始执行，「继续执行」按钮就不再成立。若继续留在会话里，
        /// 任务执行期间一旦发生解决方案重载/窗口重建，恢复逻辑会把它重新注入成可点击按钮，
        /// 用户再点一次就会对同一批文件并发启动第二个 Agent。
        /// </para>
        /// </summary>
        private void ClearPersistedHandoffJson()
        {
            int cleared = 0;
            lock (_lock)
            {
                foreach (var msg in _messages)
                {
                    if (string.IsNullOrEmpty(msg.HandoffJson)) continue;
                    msg.HandoffJson = null;
                    cleared++;
                }
            }

            if (cleared == 0) return;

            SaveCurrentSession();
            Logger.Info($"[AgentHandoff] 已清除 {cleared} 条消息上的持久化 HandoffJson");
        }

        /// <summary>执行中快照的落盘间隔。5 秒足以覆盖「强杀/重建」丢失的尾部内容，又不会抖动 UI。</summary>
        private static readonly TimeSpan InflightSnapshotInterval = TimeSpan.FromSeconds(5);

        /// <summary>开始周期性抓取执行中快照（任务开始时调用）。</summary>
        private void StartInflightSnapshotTimer()
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.InvokeAsync(StartInflightSnapshotTimer);
                return;
            }

            _inflightSnapshotTimer ??= new System.Windows.Threading.DispatcherTimer
            {
                Interval = InflightSnapshotInterval,
            };

            _inflightSnapshotTimer.Tick -= OnInflightSnapshotTick;
            _inflightSnapshotTimer.Tick += OnInflightSnapshotTick;
            _inflightSnapshotTimer.Start();
            Logger.Info($"[Inflight] 已启动执行中快照定时器 ({InflightSnapshotInterval.TotalSeconds:F0}s)");
        }

        /// <summary>停止周期性快照（任务收尾时调用）。</summary>
        private void StopInflightSnapshotTimer()
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.InvokeAsync(StopInflightSnapshotTimer);
                return;
            }

            if (_inflightSnapshotTimer == null) return;

            _inflightSnapshotTimer.Stop();
            _inflightSnapshotTimer.Tick -= OnInflightSnapshotTick;
        }

        private void OnInflightSnapshotTick(object? sender, EventArgs e) => CaptureInflightSnapshot();

        /// <summary>
        /// 抓取当前流式气泡已接收到的内容并落盘。
        /// <para>
        /// 写入是同步的：定时器与「收尾时删除快照」都在 UI 线程，同步写保证
        /// 「最后一次快照」一定先于「删除」发生。若改成后台写，收尾删除之后迟到的写入
        /// 会复活一个陈旧快照，下次加载就会凭空多出一条「被中断」的重复消息。
        /// 单次写入通常是几十 KB 到几百 KB，5 秒一次，代价可接受。
        /// </para>
        /// </summary>
        private void CaptureInflightSnapshot()
        {
            if (_disposed) return;

            InflightTurnSnapshot? snapshot = null;
            var solutionPath = _solutionPath;

            lock (_lock)
            {
                int index = ResolveAgentStreamingIndex();
                if (index < 0 || index >= _messages.Count || _activeSession == null)
                    return;

                var msg = _messages[index];
                if (msg.Role != "assistant")
                    return;

                // 优先取流式累积缓冲（收尾前的正文/时间线还在 StringBuilder 里，
                // 尚未回写到消息对象）；为空时退回消息上的已落值。
                string content = _streamingContent.Length > 0
                    ? _streamingContent.ToString()
                    : msg.Content ?? string.Empty;
                string timeline = _agentTimelineContent.Length > 0
                    ? _agentTimelineContent.ToString()
                    : msg.TimelineContent ?? string.Empty;
                string reasoning = _streamingReasoning.Length > 0
                    ? _streamingReasoning.ToString()
                    : msg.ReasoningContent ?? string.Empty;

                if (string.IsNullOrEmpty(content) && string.IsNullOrEmpty(timeline) && string.IsNullOrEmpty(reasoning))
                    return;

                snapshot = new InflightTurnSnapshot
                {
                    SessionId = _activeSession.Id,
                    TurnId = _agentStreamingTurnId ?? _currentAgentTurnId ?? string.Empty,
                    AgentType = msg.AgentType.ToString(),
                    Content = content,
                    TimelineContent = timeline,
                    ReasoningContent = reasoning,
                    // 计划 JSON 一并落快照：任务面板是用户判断「任务做到哪一步」的主要依据，
                    // 只恢复正文而不恢复计划，重启后看起来就像「任务从未在跑」。
                    PlanJson = _streamingRun?.AssistantMessage.PlanJson ?? msg.PlanJson,
                    CapturedAt = DateTime.Now,
                };
            }

            InflightTurnSnapshotService.Save(solutionPath, snapshot);
        }

        /// <summary>
        /// 崩溃/强杀后恢复执行中快照：把已接收到的部分输出补成一条「未完成」助手消息。
        /// 必须在会话加载（树已重建、消息已同步）之后、渲染之前调用。
        /// </summary>
        /// <returns>是否恢复出了部分内容。</returns>
        private bool TryRestoreInflightSnapshot(ChatSession session)
        {
            if (session == null) return false;

            var snapshot = InflightTurnSnapshotService.Load(_solutionPath, session.Id);
            if (snapshot == null) return false;

            // 无论能否补出内容，快照都已消费，避免下次加载重复恢复
            InflightTurnSnapshotService.Delete(_solutionPath, session.Id);

            bool hasContent = !string.IsNullOrWhiteSpace(snapshot.Content)
                || !string.IsNullOrWhiteSpace(snapshot.TimelineContent)
                || !string.IsNullOrWhiteSpace(snapshot.ReasoningContent);
            if (!hasContent)
            {
                Logger.Info("[Inflight] 快照中没有可恢复内容，已丢弃");
                return false;
            }

            string notice = LocalizationService.Instance["chat.inflightRestoredNotice"];
            var restored = new ChatMessage
            {
                Role = "assistant",
                Content = snapshot.Content,
                TimelineContent = string.IsNullOrWhiteSpace(snapshot.TimelineContent)
                    ? notice
                    : notice + "\n" + snapshot.TimelineContent,
                ReasoningContent = snapshot.ReasoningContent,
                Timestamp = DateTime.Now,
                IsRendered = true,
                // 未完成标记：复用既有重试/编辑路径，让用户可以直接续做而不是重新描述任务
                IsIncomplete = true,
                // 计划 JSON 写回消息，使 RebuildPersistedTaskPanelsAsync 能重建任务面板；
                // 旧快照缺该字段时为 null，仅少一个面板，不影响正文恢复。
                PlanJson = string.IsNullOrWhiteSpace(snapshot.PlanJson) ? null : snapshot.PlanJson,
                TurnId = string.IsNullOrWhiteSpace(snapshot.TurnId) ? null : snapshot.TurnId,
                AgentType = Enum.TryParse<AgentType>(snapshot.AgentType, out var agentType)
                    ? agentType
                    : AgentType.Ask,
            };

            lock (_lock)
            {
                EnsureTree().AddChildMessage(restored);
                SyncMessagesFromTree();
            }
            _browserInitialized = false;

            Logger.Info($"[Inflight] 已恢复执行中快照: content={restored.Content.Length} 字符, " +
                $"timeline={restored.TimelineContent.Length} 字符, capturedAt={snapshot.CapturedAt:O}");
            return true;
        }

        /// <summary>
        /// 根据第一条用户消息，标记等待生成会话标题。
        /// 官方 DeepSeek 端点在首轮主对话请求中顺带生成；自定义端点仍使用独立 AI 摘要。
        /// </summary>
        private void AutoTitleSession()
        {
            if (_activeSession == null) return;
            // 判据为「标题尚未生成」而非「标题等于当前语言的『新对话』」：
            // 后者在语言切换后会失效（旧缺陷：中文下建的会话切到英文后不再自动生成标题）。
            if (!_activeSession.HasEmptyTitle) return;

            var firstUserMsg = _messages.FirstOrDefault(m => m.Role == "user");
            if (firstUserMsg == null || string.IsNullOrWhiteSpace(firstUserMsg.Content))
                return;

            // 标记等待 AI 生成标题，存储第一条用户消息供后续摘要使用
            _pendingAiTitle = true;
            _firstUserMessageForTitle = firstUserMsg.Content.Trim();
            Logger.Info($"[AI标题] 已标记等待生成，首条用户消息长度: {_firstUserMessageForTitle.Length}");
        }

        /// <summary>规范化 AI/官方接口返回的标题：去引号、取第一行、去首尾空白。</summary>
        internal static string NormalizeGeneratedSessionTitle(string? rawTitle)
        {
            if (string.IsNullOrWhiteSpace(rawTitle)) return string.Empty;

            string title = rawTitle.Trim().Trim('"', '\'', '「', '」', '《', '》');
            int newlineIdx = title.IndexOfAny(new[] { '\r', '\n' });
            if (newlineIdx >= 0)
                title = title.Substring(0, newlineIdx).Trim();
            return title.Trim('"', '\'', '「', '」', '《', '》');
        }

        /// <summary>构建本地兜底标题：取第一条用户消息的第一行，保留完整长度。</summary>
        internal static string BuildFallbackSessionTitle(string firstUserMessage)
        {
            if (string.IsNullOrWhiteSpace(firstUserMessage)) return string.Empty;

            string title = firstUserMessage.Trim();
            int newlineIdx = title.IndexOfAny(new[] { '\r', '\n' });
            if (newlineIdx >= 0)
                title = title.Substring(0, newlineIdx).Trim();
            return title;
        }

        /// <summary>
        /// 调用当前模型生成会话标题。
        /// <para>
        /// 标题是纯文本摘要任务，请求中必须完全省略 <c>tools</c> 和 <c>tool_choice</c>。
        /// 自定义 OpenAI 兼容端点会原样转发工具定义；只设置 <c>toolChoice:"none"</c>
        /// 仍会携带整套工具 schema，既浪费 token，也可能让服务端把请求识别为工具调用。
        /// </para>
        /// </summary>
        internal static Task<string> CallSessionTitleCompletionAsync(
            BaseAgent titleAgent,
            List<ChatApiMessage> messages,
            CancellationToken cancellationToken,
            string model)
        {
            return titleAgent.CallAiWithMessagesAsync(
                messages,
                cancellationToken,
                maxTokens: 128,
                temperature: 0.3,
                model: model,
                thinkingEnabled: false,
                includeTools: false);
        }

        /// <summary>
        /// 使用当前 Agent 的补全通道发起一次子任务总结调用（结果不落库）。
        /// <para>
        /// 消息由调用方通过 <see cref="ConversationContextManager.BuildApiMessagesWithSubTaskPrompt"/> 构建：
        /// 复用主对话前缀（稳定 system + 动态块 + 完整历史）后追加 [user 提示][system 指令]，
        /// 与记忆提取同构，从而命中 DeepSeek Prefix Cache；走只读工具循环保持 tool_choice 与工具集
        /// 与主请求一致，且不传 maxTokens（不限制输出 token）。
        /// </para>
        /// </summary>
        /// <param name="agent">提供 LLM 通道的 Agent 实例（调用其 CallAiWithReadOnlyToolLoopAsync）。</param>
        /// <param name="messages">已构建好的子任务消息（原上下文 + 尾部提示词）。</param>
        /// <param name="cancellationToken">超时用取消令牌（调用方配 15 秒）。</param>
        /// <returns>总结文本；模型返回空或调用失败时返回 null。</returns>
        private async Task<string?> CallTurnToolLoopSummaryAsync(
            BaseAgent agent,
            List<ChatApiMessage> messages,
            CancellationToken cancellationToken)
        {
            if (agent == null || messages == null || messages.Count == 0) return null;

            try
            {
                // 与记忆提取一致：保持 tool_choice="auto" 与完整工具集以命中前缀缓存；
                // 不传 maxTokens 即不限制输出；子任务提示与返回不写入历史
                string reply = await agent.CallAiWithReadOnlyToolLoopAsync(
                    messages,
                    cancellationToken,
                    temperature: 0.3,
                    persistToHistory: false);
                return string.IsNullOrWhiteSpace(reply) ? null : reply.Trim();
            }
            catch (OperationCanceledException)
            {
                // 超时属预期降级路径：放弃折叠，保留完整工具记录
                Logger.Warn("[TurnFold] 工具循环总结调用超时，放弃本次折叠");
                return null;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[TurnFold] 工具循环总结调用失败（放弃本次折叠，保留完整工具记录）: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 把本轮工具循环条目拼成供总结模型使用的纯文本记录。
        /// </summary>
        /// <param name="manager">上下文管理器。</param>
        /// <param name="turnIndex">轮次序号（1-based）。</param>
        /// <returns>文本记录；无工具循环条目时返回空串。</returns>
        private static string BuildTurnToolLoopTranscript(ConversationContextManager manager, int turnIndex)
        {
            if (manager == null || turnIndex <= 0) return string.Empty;

            const int MaxEntryChars = 500;
            const int MaxArgsChars = 200;

            var turnEntries = manager.ExportSnapshot().Entries
                .Where(e => e != null && e.TurnIndex == turnIndex && e.Replay)
                .ToList();
            if (turnEntries.Count == 0) return string.Empty;

            // 定位本轮最后一条 assistant（最终输出）：其正文不转录，避免总结重复最终答复
            int lastAssistantPos = -1;
            for (int i = turnEntries.Count - 1; i >= 0; i--)
            {
                if (string.Equals(turnEntries[i].Role, "assistant", StringComparison.Ordinal))
                {
                    lastAssistantPos = i;
                    break;
                }
            }

            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < turnEntries.Count; i++)
            {
                var entry = turnEntries[i];
                if (string.Equals(entry.Role, "assistant", StringComparison.Ordinal))
                {
                    if (entry.ToolCalls is { Count: > 0 })
                    {
                        foreach (var call in entry.ToolCalls)
                        {
                            string toolName = call?.Function?.Name ?? string.Empty;
                            string args = TruncateForTranscript(call?.Function?.Arguments, MaxArgsChars);
                            sb.Append("- 调用工具 ").Append(toolName)
                              .Append("；参数: ").Append(args).Append('\n');
                        }
                    }
                    // 中间 assistant 输出才进入转录（最终 assistant 正文不外泄进总结）
                    if (i != lastAssistantPos && !string.IsNullOrWhiteSpace(entry.Content))
                    {
                        sb.Append("- 助手输出: ")
                          .Append(TruncateForTranscript(entry.Content, MaxEntryChars))
                          .Append('\n');
                    }
                }
                else if (string.Equals(entry.Role, "tool", StringComparison.Ordinal))
                {
                    string toolName = string.IsNullOrWhiteSpace(entry.Name) ? "tool" : entry.Name;
                    sb.Append("- 工具结果(").Append(toolName).Append("): ")
                      .Append(TruncateForTranscript(entry.Content, MaxEntryChars))
                      .Append('\n');
                }
            }

            return sb.ToString().Trim();
        }

        /// <summary>
        /// 截断转录文本片段，超出上限时追加省略号，防止总结 prompt 过大。
        /// </summary>
        /// <param name="text">原始文本。</param>
        /// <param name="maxChars">允许的最大字符数。</param>
        /// <returns>截断后的文本；null 或空白时返回空串。</returns>
        private static string TruncateForTranscript(string? text, int maxChars)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string trimmed = text.Trim();
            return trimmed.Length <= maxChars ? trimmed : trimmed.Substring(0, maxChars) + "…";
        }

        /// <summary>
        /// 使用独立 AI 请求为自定义端点生成会话标题。
        /// 官方 DeepSeek 端点不使用此路径。
        /// </summary>
        private async Task GenerateAiTitleAsync(
            BaseAgent titleAgent,
            ChatSession targetSession,
            string firstUserMessage,
            string firstAssistantReply)
        {
            try
            {
                if (titleAgent == null) return;
                if (targetSession == null) return;
                if (!targetSession.HasEmptyTitle) return;

                string userSnippet = firstUserMessage;
                string assistantSnippet = firstAssistantReply;

                // ── 标题 prompt：文案来自语言包，分段换行由 AiPrompts 保证 ──
                // 历史缺陷：「用户：/助手：/标题：」之间的换行全部依赖资源文件的 JSON 转义
                // （\n\n），转义缺失时两段内容直接粘连成「用户：<问题>助手：<回复>」，
                // 模型无法分辨问题与回复的边界。BuildSessionTitlePrompt 会在占位符后
                // 补足换行（已有换行则保持原样），因此资源文件怎么写都不会再退化。
                var prompt = AiPrompts.BuildSessionTitlePrompt(userSnippet, assistantSnippet);

                // ── 标题请求不发 system 提示词 ──
                // 历史缺陷（v1.1.11 引入）：此处曾前置 AiPrompts.SharedImmutablePrefix 以蹭
                // Prompt Cache，结果把一个「只做 ≤20 字摘要」的请求变成了完整 Agent 请求——
                // 「Windows/PowerShell 终端规则 + Agent Handoff 规则」整段被发出去，既与任务无关
                // （模型可能被误导去执行终端/探索行为），又白付一次输入 token。
                // 标题 prompt 自身已自洽（含「不要使用工具」约束），无需 system。
                // 附带好处：messages[0] 不再是 SharedImmutablePrefix，该请求因此不会进入
                // PrefixCacheManager 的基准检查/pin，不会用标题请求的短上下文污染前缀基准。
                var messages = new List<ChatApiMessage>
                {
                    new ChatApiMessage { Role = "user", Content = prompt }
                };

                Logger.Info("[AI标题] 正在调用 API 生成标题…");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                // ── toolChoice:"none" 防止 AI 调用工具；thinkingEnabled:false 防止思考模型只输出推理而 content 为空 ──
                // 标题生成使用当前生效模型，避免依赖任何硬编码模型名。
                string titleModel = GetEffectiveModel();
                if (string.IsNullOrWhiteSpace(titleModel))
                {
                    Logger.Warn("[AI标题] 当前未选择模型，回退到截取模式");
                    FallbackAutoTitle(targetSession, firstUserMessage);
                    return;
                }
                string rawTitle = await CallSessionTitleCompletionAsync(
                    titleAgent,
                    messages,
                    cts.Token,
                    titleModel);

                if (string.IsNullOrWhiteSpace(rawTitle))
                {
                    Logger.Warn($"[AI标题] API 返回空标题 (raw='{rawTitle ?? "<null>"}')，回退到截取模式");
                    FallbackAutoTitle(targetSession, firstUserMessage);
                    return;
                }

                string title = NormalizeGeneratedSessionTitle(rawTitle);

                if (string.IsNullOrWhiteSpace(title))
                {
                    Logger.Warn($"[AI标题] 清理后标题为空 (raw='{rawTitle}', trimmed='{title}')，回退到截取模式");
                    FallbackAutoTitle(targetSession, firstUserMessage);
                    return;
                }

                // 期间标题已被生成（或用户改写）→ 不覆盖
                if (!TryApplySessionTitle(targetSession, title, isFallback: false))
                {
                    Logger.Info($"[AI标题] 会话标题已被更新为 '{targetSession.Title}'，跳过覆盖");
                    return;
                }

                await PersistSessionTitleAsync(targetSession);
                Logger.Info($"[AI标题] 会话标题已更新为: {title} (raw='{rawTitle}')");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[AI标题] 生成失败，回退到截取模式: {ex.Message}");
                FallbackAutoTitle(targetSession, firstUserMessage);
            }
            finally
            {
                if (ReferenceEquals(_activeSession, targetSession))
                {
                    _pendingAiTitle = false;
                    _firstUserMessageForTitle = null;
                }
            }
        }

        /// <summary>接收 DeepSeek 官方 Chat Completions 顺带返回的 title。</summary>
        private void ApplyOfficialConversationTitle(ChatSession targetSession, string rawTitle)
        {
            if (!TryApplySessionTitle(targetSession, rawTitle, isFallback: false))
                return;

            Logger.Info($"[AI标题] 已使用 DeepSeek 官方 title: {targetSession.Title}");
            _ = PersistSessionTitleAsync(targetSession);
        }

        /// <summary>官方接口未返回 title 时，立即使用首条用户消息兜底。</summary>
        private void ApplyOfficialConversationTitleFallback(ChatSession targetSession, string firstUserMessage)
        {
            if (!TryApplySessionTitle(targetSession, firstUserMessage, isFallback: true))
                return;

            Logger.Info($"[AI标题] 官方 title 未返回，已使用本地兜底: {targetSession.Title}");
            _ = PersistSessionTitleAsync(targetSession);
        }

        /// <summary>仅当目标会话仍无标题时写入，防止覆盖用户或其它路径已生成的标题。</summary>
        private bool TryApplySessionTitle(ChatSession targetSession, string? rawTitle, bool isFallback)
        {
            if (targetSession == null) return false;

            string title = isFallback
                ? BuildFallbackSessionTitle(rawTitle ?? string.Empty)
                : NormalizeGeneratedSessionTitle(rawTitle);
            if (string.IsNullOrWhiteSpace(title)) return false;

            lock (_lock)
            {
                if (!targetSession.HasEmptyTitle) return false;
                targetSession.Title = title;
            }
            return true;
        }

        /// <summary>
        /// 标题可能在原会话已切换走后返回，因此持久化按目标会话身份处理。
        /// 只有目标仍是当前会话时才刷新当前标题与历史浮层。
        /// </summary>
        private async Task PersistSessionTitleAsync(ChatSession targetSession)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (_disposed || targetSession == null) return;

                if (ReferenceEquals(_activeSession, targetSession))
                {
                    _pendingAiTitle = false;
                    _firstUserMessageForTitle = null;
                    PopulateSessionComboBox();
                }

                // 标题可能在 Agent 工具循环尚未结束时到达。这里只保存会话容器，
                // 不调用 SaveCurrentSession，避免用半完成的树/上下文覆盖权威会话文件。
                if (_sessionsContainer != null)
                {
                    ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[AI标题] 持久化会话标题失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 回退标题生成：取第一条用户消息的第一行作为标题。
        /// </summary>
        private void FallbackAutoTitle(ChatSession targetSession, string firstUserMessage)
        {
            if (!TryApplySessionTitle(targetSession, firstUserMessage, isFallback: true))
                return;

            Logger.Info($"[AI标题] 回退标题: {targetSession.Title}");
            _ = PersistSessionTitleAsync(targetSession);
        }

        /// <summary>
        /// 仅在用户真正提交消息时刷新会话活跃时间；切换/查看会话不应改变排序。
        /// 注意：本方法只更新内存值，持久化依赖后续 SaveCurrentSession() 序列化时
        /// 携带该值（LastActiveAt 已不再由 SaveCurrentSession 主动刷新）。
        /// </summary>
        private void TouchCurrentSessionLastActive()
        {
            if (_activeSession == null) return;
            _activeSession.LastActiveAt = DateTime.Now;
            PopulateSessionComboBox();

            // 这里不依赖「后续 SaveCurrentSession 会带上该值」：提交消息后的运行路径
            // 不保证还会触发一次保存，不主动提交就会让历史排序的新值永不落盘。
            // 后台通道自带内容哈希去重，没有变化的文件不会重复写盘。
            if (_sessionsContainer != null)
                ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
        }

        /// <summary>
        /// 把运行态与页面解绑：保留其内部缓冲与执行线程，只清除控件侧的流式锚点与临时缓冲，
        /// 使后续流式回调不再写入当前页面。切换/新建会话时调用，替代原先的取消操作。
        /// </summary>
        /// <param name="run">需要解绑的运行态；为 null 时直接返回。</param>
        private void DetachRunFromUi(AgentRun? run)
        {
            if (run == null) return;

            lock (_lock)
            {
                // 先把暂存增量并入 run 缓冲：这些尾部内容尚未合并，
                // 若直接解绑，切回时回填的文字会比真实输出少一截。
                run.MergePendingDeltas();

                // ── 控件级缓冲可能持有「切回后继续流式产生」的内容 ──
                // 切回时锚点被重建，chunk 走前台分支只写控件缓冲、不写运行态；
                // 直接清空会让这段正文永久丢失（再切回时只能回填到上一次切走时的长度）。
                // 因此先转存进 run，再由转存逻辑统一清空控件缓冲。
                PreserveStreamingBuffersToRun(run);
                _reasoningFlushedLength = 0;

                // 仅当锚点确实指向该 run 的消息时才清除，
                // 避免误清另一个正在前台执行的 run 的锚点（方案 B 场景）。
                if (ReferenceEquals(_agentStreamingMessage, run.AssistantMessage))
                    ClearAgentStreamingTarget();
            }

            Logger.Info($"[AgentRun] 已解除页面绑定（任务继续执行）: session={run.SessionId}, active={run.IsActive}");
        }

        /// <summary>
        /// 会话恢复后把该会话的运行态重新绑定到当前消息树。
        /// <para>
        /// 会话快照恢复会重建整棵树（消息对象全换），run 持有的旧消息引用随之脱离列表；
        /// 而执行中的助手消息在收尾前并未入树，因而也不在快照里。两种情况都要在这里处理，
        /// 否则切回后要么写不回数据，要么看不到切走期间的任何内容。
        /// </para>
        /// </summary>
        /// <param name="run">需要重绑定的运行态；为 null 时直接返回。</param>
        /// <returns>完成重绑定返回 true；无运行态时返回 false。</returns>
        private bool RebindRunToActiveTree(AgentRun? run)
        {
            if (run == null) return false;

            lock (_lock)
            {
                // ① 消息已有树节点：树是从快照反序列化的新对象，
                //    必须按 NodeId 取回该节点自己的消息实例，run 的旧引用已不在列表里。
                if (!string.IsNullOrEmpty(run.AssistantMessage.NodeId))
                {
                    var node = _tree?.FindNode(run.AssistantMessage.NodeId);
                    if (node?.Message != null)
                    {
                        run.AssistantMessage = node.Message;
                        return true;
                    }
                }

                // ② 引用仍在当前列表里（同会话重复进入，或列表尚未重建）：无需处理。
                if (_messages.Any(m => ReferenceEquals(m, run.AssistantMessage)))
                    return true;

                // ③ 切走期间该消息从未入树，因此不在快照里：补回消息列表与树，
                //    保证用户切回后能看到切走期间产生的全部文字。
                var msg = run.AssistantMessage;
                if (_tree != null)
                {
                    _tree.AddChildMessage(msg);
                    SyncMessagesFromTree();
                }
                else
                {
                    _messages.Add(msg);
                }

                Logger.Info($"[AgentRun] 已把后台消息补回当前会话: session={run.SessionId}, nodeId={msg.NodeId}");
                return true;
            }
        }

        /// <summary>
        /// 把运行态缓冲写回其助手消息对象（仅更新数据模型，不触达页面）。
        /// <para>
        /// 供会话切换路径在整页重建之前调用，使随后的一次 RebuildMessagesHtml 自然带出最新内容，
        /// 避免「先重建一次再补写一次」的双重渲染。
        /// </para>
        /// </summary>
        /// <param name="run">需要写回的运行态；为 null 时直接返回。</param>
        private void ApplyRunBuffersToMessage(AgentRun? run)
        {
            if (run == null) return;

            lock (_lock)
            {
                run.MergePendingDeltas();

                var msg = run.AssistantMessage;
                // ── 覆盖策略：按长度取更完整者 ──
                // run 缓冲可能落后于消息（收尾后消息已写入最终正文，或缓冲在某次路径下被截断），
                // 无条件覆盖会把正文改短，切回后看到的内容反而回退。
                string bufferContent = run.StreamingContent.ToString();
                if (bufferContent.Length > (msg.Content ?? string.Empty).Length)
                    msg.Content = bufferContent;

                string bufferTimeline = run.TimelineContent.ToString();
                if (bufferTimeline.Length > (msg.TimelineContent ?? string.Empty).Length)
                    msg.TimelineContent = bufferTimeline;

                string bufferReasoning = run.StreamingReasoning.ToString();
                if (bufferReasoning.Length > (msg.ReasoningContent ?? string.Empty).Length)
                    msg.ReasoningContent = bufferReasoning;

                // ── 过程标记必须与时间线一起回填 ──
                // 控件级「本轮是否产生过程」在切走后会被别的任务重置，只有时间线本身是该 run
                // 独占的证据：非空即说明这一轮跑过思考或工具调用。
                // 漏掉这一步会让静态重建与收尾都退化为「时间线 + 正文整体走 Markdown」，
                // ⟦think⟧ 标记与工具调用行会原样裸露在气泡里。
                if (!string.IsNullOrEmpty(msg.TimelineContent))
                {
                    msg.IsProcessMessage = true;
                    if (!string.IsNullOrEmpty(run.TurnId))
                        msg.TurnId = run.TurnId;
                }

                // 仍在执行的保持流式样式，否则切回后气泡状态与停止按钮会互相矛盾。
                msg.IsStreaming = run.IsActive;
                msg.IsRendered = true;
            }
        }

        /// <summary>
        /// 清除当前消息列表中残留的流式标记。
        /// <para>
        /// 仅在该会话没有活跃运行态时调用：任务可能已在后台结束并移出注册表，
        /// 但会话快照仍带着 <c>IsStreaming = true</c>，整页重建后会渲染出常驻的闪烁光标。
        /// </para>
        /// </summary>
        private void ClearStaleStreamingFlags()
        {
            lock (_lock)
            {
                for (int i = 0; i < _messages.Count; i++)
                {
                    if (_messages[i].IsStreaming)
                        _messages[i].IsStreaming = false;
                }
            }
        }

        /// <summary>
        /// 把运行态中已累积但未推送的内容补齐到页面：正文气泡、思考时间线、任务面板。
        /// <para>
        /// 采用整页重建而非逐条脚本追加：切回时页面刚刚重灌，逐条追加依赖 DOM 已就绪的时序，
        /// 失败时会静默丢内容；而用户明确要求「切回能看到切走期间的全部文字」，必须保证完整。
        /// </para>
        /// </summary>
        /// <param name="run">需要同步的运行态；为 null 或控件已释放时直接返回。</param>
        /// <returns>同步完成的任务。</returns>
        private async Task SyncRunToUiAsync(AgentRun? run)
        {
            if (run == null || _disposed) return;

            await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_disposed) return;

            ApplyRunBuffersToMessage(run);

            RebuildMessagesHtml();
            // 页面壳未变，只要求重绘消息容器：**不置 _pageReady**。
            // 保留 pageReady 才能让 UpdateBrowser 走 DOM 重置分支（清空容器 + 复用增量管道），
            // 避免整页 NavigateToString 丢弃并重解析 CSS/JS；面板由下面的调用立即重放，
            // 它只在 pageReady 为 false 时才轮询等待，此处会直接命中重放。
            _browserInitialized = false;
            UpdateBrowser();
            _ = RebuildPanelsWhenPageReadyAsync();

            run.NeedsUiSync = false;
            Logger.Info($"[AgentRun] 已补齐后台期间内容到页面: session={run.SessionId}");
        }

        /// <summary>
        /// 切换到指定会话。
        /// </summary>
        #pragma warning disable VSTHRD100 // async void 用于会话切换（从事件处理程序调用），异常已在方法内处理
        private async void SwitchToSession(ChatSession session)
        {
            ResetConversationElapsedTimer();
            _discardContextOnNextSend = false;
            _contextManager.ClearConversationResetNotice();
            try
            {
                if (session == null || session == _activeSession) return;

                // 确认确实要切换到别的会话后才退出标题栏就地编辑态：编辑框绑定的是旧会话，
                // 留着会改错对象；但点在当前会话上时不应把用户正在输入的标题一并丢掉。
                CancelCurrentSessionTitleEdit();

                // ── 先让出一帧 ──
                // 从保存旧会话到重建消息 HTML 是一段连续占用 UI 线程的同步代码，期间界面完全不重绘。
                // 这里让出一次，确保点击产生的视觉反馈（历史浮层已先行关闭）能先画出来，
                // 而不是整段跑完才一次性刷新，主观上表现为「点了没反应，然后突然换成另一个会话」。
                // 本地化资源中没有「正在切换会话」这类键，按约定不新增键，故此处不写状态栏文案。
                await Task.Yield();

                // ── 切换会话不等于放弃任务：只解除页面绑定，任务继续在后台执行 ──
                // 历史上此处直接 CancelStreaming()，导致「切走即被杀」，用户切回只能看到旧历史。
                // 取消必须由用户显式点停止按钮触发，否则后台任务会被误杀。
                var outgoingRun = GetRunBySessionId(_activeSession?.Id);
                DetachRunFromUi(outgoingRun);

                _pendingAppendMessages.Clear();
                RefreshAppendQueuePanel();
                UpdateButtonsState();

                // ── 保存当前输入区草稿（文本 + 附件）──
                // 必须在 _activeSession 仍指向旧会话时调用；放到 _activeSession = session 之后
                // 会把旧会话的草稿错存到新会话名下。
                SaveActiveSessionInputDraft();

                // 保存当前会话
                SaveCurrentSession();

                // ── 会话切换时清理计划面板相关状态 ──
                // DOM 将全量重建，所有计划面板需要重新创建
                _createdPlanIds.Clear();

                lock (_lock)
                {
                    // 切换到新会话
                    _activeSession = session;
                    if (_sessionsContainer != null)
                        _sessionsContainer.ActiveSessionId = _activeSession.Id;
                    ResetActiveAgentToAsk();

                    // ── 同步当前会话上下文到内置工具服务（MemoryTool 需要）──
                    SyncActiveSessionToBuiltInTools();

                    // ── 重置 AI 标题生成状态（切换到的会话可能已有标题） ──
                    _pendingAiTitle = false;
                    _firstUserMessageForTitle = null;

                    // 清空并加载消息
                    _messages.Clear();
                    _contextManager.Clear();
                    _messagesHtml.Clear();
                    _lastRenderedMessagesLength = 0;
                    ClearEditTransientState();
                }

                ResetFileChangeTrackingForConversationSwitch();

                // ── 切换会话时重置并恢复累计 Token/费用统计 ──
                _apiService?.ResetAccumulatedStats();
                RestoreCacheStatsFromSession();

                // ── 按需加载：切换到该会话时才读取它的会话文件（原地填充，引用不变）──
                ChatPersistenceService.LoadSessionInto(_solutionPath, _activeSession);

                // ── 统一快照：新格式优先，旧格式惰性迁移（幂等，不回写旧字段）──
                var sessionSnapshot = _activeSession.History ?? _activeSession.UpgradeLegacyHistory();

                // ── 从快照中的树数据恢复树状结构（UI 展示用）──
                // 反序列化与树重建都是纯内存计算，长会话下是切换的主要 CPU 开销之一：
                // 整棵树 + 全量 JSON 的解析放到线程池，UI 线程只做字段赋值与 _messages 同步
                // （SyncMessagesFromTree 依赖 _lock 并对 _messages 操作，必须留在 UI 线程）。
                if (!string.IsNullOrWhiteSpace(sessionSnapshot?.TreeDataJson))
                {
                    string treeDataJson = sessionSnapshot!.TreeDataJson;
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
                    });

                    if (restoreError != null)
                    {
                        Logger.Warn($"[Tree] TreeData 反序列化失败: {restoreError}");
                        _tree = null;
                    }
                    else if (restoredTree != null)
                    {
                        try
                        {
                            _tree = restoredTree;
                            SyncMessagesFromTree();
                            Logger.Info($"[Tree] 从 TreeData 恢复 (节点数: {restoredNodeCount})");
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"[Tree] TreeData 反序列化失败: {ex.Message}");
                            _tree = null;
                        }
                    }
                }
                else
                {
                    _tree = null;
                }

                // ── 从同一快照恢复完整上下文（含 tool_calls/reasoning/system）──
                if (sessionSnapshot is { Entries.Count: > 0 })
                {
                    try
                    {
                        _contextManager.Restore(sessionSnapshot);
                        Logger.Info($"[Context] SwitchToSession 从快照恢复上下文成功 ({sessionSnapshot.Entries.Count} 条条目)");

                        if (_contextManager.TurnCount == 0 && _tree != null)
                            RebuildContextFromTree();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"[Context] SwitchToSession 从快照恢复上下文失败，回退到树重建: {ex.Message}", ex);
                        RebuildContextFromTree();
                    }
                }
                else
                {
                    RebuildContextFromTree();
                }

                // ── 恢复系统级上下文（RestoreFullContext/Clear 会清空 system prompt / memory / skill）──
                await RestoreSystemContextAsync();

                // ── 若切回的会话有运行态，把它重新绑定到刚恢复的消息树 ──
                // 必须放在欢迎语判定与 RebuildMessagesHtml 之前：
                // ① 重绑定可能把切走期间的消息补回列表，先补才不会误加欢迎语；
                // ② 随后的整页重建会直接渲染出最新内容（含切走期间的全文）。
                var resumedRun = GetRunBySessionId(_activeSession?.Id);
                // 是否需要把本次渲染延后给 SyncRunToUiAsync 统一做：
                // 用局部变量固定判断，避免中途 NeedsUiSync 被后台回调改动后
                // 出现「跳过渲染又没补渲染」的空页面。
                bool deferRenderToRunSync = resumedRun != null && resumedRun.NeedsUiSync;
                if (resumedRun != null)
                {
                    RebindRunToActiveTree(resumedRun);
                    ApplyRunBuffersToMessage(resumedRun);

                    // ── 重建页面流式锚点 ──
                    // 切走时 ClearAgentStreamingTarget 把 _streamingRun / _agentStreamingMessage /
                    // _agentStreamingMsgIndex 一并清空；切回后不恢复，IsStreamingTargetForeground
                    // 会因 _streamingRun 为 null 误判为「前台展示」，后续 chunk 只进控件级缓冲、
                    // 不写运行态缓冲，再切走时这些内容会被清掉且无法回填。
                    int resumedIndex = -1;
                    lock (_lock)
                    {
                        for (int i = 0; i < _messages.Count; i++)
                        {
                            if (ReferenceEquals(_messages[i], resumedRun.AssistantMessage))
                            {
                                resumedIndex = i;
                                break;
                            }
                        }
                    }

                    // 未命中说明消息实例不在当前列表（理论不该发生）：保持锚点为 -1，
                    // 不凭空绑定一个错误下标，避免把内容写进别的消息。
                    if (resumedIndex >= 0)
                        SetAgentStreamingTarget(resumedIndex);
                }
                else
                {
                    // ── 该会话没有活跃任务：清掉快照里遗留的流式态 ──
                    // 后台任务可能已结束并移出注册表，而快照仍记着 IsStreaming=true，
                    // 整页重建后就会渲染出常驻的闪烁光标。
                    ClearStaleStreamingFlags();
                }

                // ── 若无对话消息（新会话/空会话），补上欢迎语 ──
                bool hasMessages;
                lock (_lock) { hasMessages = _messages.Count > 0; }
                if (!hasMessages)
                {
                    var welcomeMsg = new ChatMessage
                    {
                        Role = "assistant",
                        Content = WelcomeMessage,
                        Timestamp = DateTime.Now,
                        IsRendered = true,
                    };
                    lock (_lock)
                    {
                        _messages.Add(welcomeMsg);
                        // 欢迎消息不加入树结构（仅 UI 展示）
                    }
                }

                // 更新下拉框选中项
                PopulateSessionComboBox();

                // ── 按新会话重算按钮状态 ──
                // 切换前那次 UpdateButtonsState（DetachRunFromUi 之后）的判据仍是旧会话 Id，
                // 切到一个正在后台运行的会话时会把停止按钮判成 Collapsed；
                // 此处 _activeSession 已指向目标会话，必须重算一次，
                // 停止按钮与「清空」禁用态才会反映真实运行状态。
                UpdateButtonsState();

                // ── 恢复目标会话的输入区草稿 ──
                // 放在此处而非 _activeSession 赋值处：PopulateSessionComboBox 已完成程序化选中，
                // 不会因 SelectionChanged 再次触发切换，此时恢复不会被后续流程覆盖。
                RestoreSessionInputDraft(_activeSession?.Id);

                // 完整刷新浏览器
                // 页面壳未变，只要求重绘消息容器：**不置 _pageReady**。
                // 保留 pageReady 才能让 UpdateBrowser 走 DOM 重置分支（清空容器 + 复用增量管道），
                // 避免整页 NavigateToString 丢弃并重解析 CSS/JS；
                // 任务面板的重建不依赖新页面的 pageReady 事件。
                if (!deferRenderToRunSync)
                {
                    RebuildMessagesHtml();
                    _browserInitialized = false;
                    UpdateBrowser();

                    // 页面刷新后重建持久化任务面板
                    _ = RebuildPanelsWhenPageReadyAsync();
                }
                else
                {
                    // 该会话有后台期间未推送的内容：本次渲染会被下方的 SyncRunToUiAsync
                    // 完整覆盖一遍，跳过可省掉一次全量重绘（消息 HTML 与面板重放都只做一次）。
                    _browserInitialized = false;
                }

                // ── 刷新余额/消耗显示，确保 Token 计数反映当前会话 ──
                RefreshConsumptionDisplay();

                // 切回时若后台期间产生过未推送内容，补一次全量同步
                // （位于 DOM 重置之后，逐条追加不可靠，必须整体重建 + 面板重放）。
                if (deferRenderToRunSync && resumedRun != null)
                    await SyncRunToUiAsync(resumedRun);

                // ── 持久化 ActiveSessionId：异常退出后重启仍恢复到刚切换的会话 ──
                if (_sessionsContainer != null)
                    ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);

                Logger.Info($"切换到会话: {_activeSession.Title}");
            }
            catch (Exception ex)
            {
                Logger.Error($"SwitchToSession 异常: {ex.Message}", ex);
                try
                {
                    await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    StatusLabel.Text = LocalizationService.Instance.Format("status.sessionSwitchFailed", ex.Message);
                }
                catch { }
            }
        }
        #pragma warning restore VSTHRD100

        /// <summary>
        /// 填充会话下拉框，保持选中当前活跃会话。
        /// </summary>
        private void PopulateSessionComboBox()
        {
            if (_sessionsContainer == null) return;

            // 交互原则：当前会话钉在顶部，其余按最后活跃时间倒序，
            // 避免用户悬停选择时列表因活跃时间变化而重排跳动。
            var sortedSessions = _sessionsContainer.Sessions
                .OrderByDescending(s => _activeSession != null && s.Id == _activeSession.Id)
                .ThenByDescending(s => s.LastActiveAt)
                .ToList();

            // 程序化填充期间抑制 SelectionChanged，避免瞬时 null/重置触发误切换
            _suppressSessionSelection = true;
            try
            {
                SessionComboBox.ItemsSource = null;
                SessionComboBox.ItemsSource = sortedSessions;

                if (_activeSession != null)
                {
                    SessionComboBox.SelectedItem = sortedSessions.FirstOrDefault(s => s.Id == _activeSession.Id);
                }
            }
            finally
            {
                _suppressSessionSelection = false;
            }

            // ── P-B：同步 Copilot 式历史浮层与标题 ──
            RefreshHistoryUI();
        }

        /// <summary>历史浮层条目视图模型。</summary>
        internal sealed class HistoryItemViewModel : INotifyPropertyChanged
        {
            /// <summary>属性变更通知。就地重命名需要它切换标题与输入框的显隐。</summary>
            public event PropertyChangedEventHandler? PropertyChanged;

            /// <summary>触发 <see cref="PropertyChanged"/>。</summary>
            /// <param name="name">发生变更的属性名，默认取调用方成员名。</param>
            private void OnPropertyChanged([CallerMemberName] string? name = null)
                => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

            public string Id { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public string LastActiveText { get; set; } = string.Empty;
            public bool IsCurrent { get; set; }
            public string DeleteVisibility => IsCurrent ? "Collapsed" : "Visible";
            public string ExportVisibility { get; set; } = "Collapsed";

            /// <summary>该会话是否有任务在后台执行（决定列表项角标是否显示）。</summary>
            public bool IsRunning { get; set; }

            /// <summary>
            /// 角标显示状态。直接导出 <c>Visibility</c> 字符串，避免 XAML 侧额外引入转换器。
            /// </summary>
            public string RunningBadgeVisibility => IsRunning ? "Visible" : "Collapsed";

            /// <summary>
            /// 角标提示文案。复用现有「生成中」文案，不新增本地化资源。
            /// </summary>
            public string RunningBadgeText => LocalizationService.Instance["chat.generating"];

            private bool _isEditing;

            /// <summary>
            /// 是否处于就地重命名状态。
            /// <para>
            /// 变更时额外通知两个显隐属性：模板绑定的是预生成的 <c>Visibility</c> 字符串
            /// （与 <see cref="RunningBadgeVisibility"/> 同一做法，避免引入 XAML 转换器）。
            /// </para>
            /// </summary>
            public bool IsEditing
            {
                get => _isEditing;
                set
                {
                    if (_isEditing == value) return;
                    _isEditing = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(TitleVisibility));
                    OnPropertyChanged(nameof(EditorVisibility));
                }
            }

            /// <summary>标题只读展示元素的显示状态。</summary>
            public string TitleVisibility => IsEditing ? "Collapsed" : "Visible";

            /// <summary>就地编辑输入框的显示状态。</summary>
            public string EditorVisibility => IsEditing ? "Visible" : "Collapsed";

            /// <summary>
            /// 就地编辑期间文本框绑定的草稿值。
            /// 不直接改写 <see cref="Title"/>，这样 Esc 取消时无需回滚即可丢弃输入。
            /// </summary>
            public string EditingTitle { get; set; } = string.Empty;

            #region 分组标题行与会话行的区分字段

            /// <summary>该行是否为分组标题行。代码分支判定用；XAML 用显隐字符串切换模板两套内容。</summary>
            public bool IsGroupHeader { get; init; }

            /// <summary>会话行所属分组名；null 表示未分组（标题行为虚拟分组时为 null）。</summary>
            public string? GroupName { get; init; }

            /// <summary>分组标题行右侧的数量提示（已本地化的格式，如 "(3)"）。</summary>
            public string SessionCountText { get; init; } = string.Empty;

            /// <summary>分组标题行显示文本；未分组时取本地化的「未分组」。</summary>
            public string GroupHeaderText { get; init; } = string.Empty;

            /// <summary>分组标题行的显隐；与会话行的 <see cref="SessionRowVisibility"/> 互斥。</summary>
            public string GroupHeaderVisibility => IsGroupHeader ? "Visible" : "Collapsed";

            /// <summary>会话行（标题、按钮、时间等既有内容）的显隐；与标题行互斥。</summary>
            public string SessionRowVisibility => IsGroupHeader ? "Collapsed" : "Visible";

            /// <summary>会话行内展示的分组名；未分组为空串（由 <see cref="GroupLabelVisibility"/> 隐藏）。</summary>
            public string GroupLabelText { get; init; } = string.Empty;

            /// <summary>会话行分组名展示区的显隐。</summary>
            public string GroupLabelVisibility => GroupLabelText.Length > 0 ? "Visible" : "Collapsed";

            /// <summary>会话行标签区的展示文本（形如 "#a  #b"）；空串时隐藏。</summary>
            public string TagsText { get; init; } = string.Empty;

            /// <summary>会话行标签展示区的显隐。</summary>
            public string TagsVisibility => TagsText.Length > 0 ? "Visible" : "Collapsed";

            /// <summary>原始标签列表，供就地编辑初始化与提交使用。</summary>
            public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();

            /// <summary>分组标题行的折叠箭头字符：展开为 ▾、折叠为 ▸。</summary>
            public string GroupToggleGlyphText { get; set; } = "▾";

            #endregion

            #region 会话行就地编辑字段（分组 / 标签）

            private bool _isGroupEditing;

            /// <summary>是否处于「分组」就地编辑态。变更时同步通知编辑框显隐。</summary>
            public bool IsGroupEditing
            {
                get => _isGroupEditing;
                set
                {
                    if (_isGroupEditing == value) return;
                    _isGroupEditing = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GroupEditorVisibility));
                }
            }

            /// <summary>分组就地编辑框的显隐（与其它显隐属性保持一致，用字符串绑定）。</summary>
            public string GroupEditorVisibility => IsGroupEditing ? "Visible" : "Collapsed";

            /// <summary>分组就地编辑的草稿值；提交或取消前不回写 <see cref="GroupName"/>。</summary>
            public string EditingGroupText { get; set; } = string.Empty;

            private bool _isTagEditing;

            /// <summary>是否处于「标签」就地编辑态。变更时同步通知编辑框显隐。</summary>
            public bool IsTagEditing
            {
                get => _isTagEditing;
                set
                {
                    if (_isTagEditing == value) return;
                    _isTagEditing = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(TagEditorVisibility));
                }
            }

            /// <summary>标签就地编辑框的显隐。</summary>
            public string TagEditorVisibility => IsTagEditing ? "Visible" : "Collapsed";

            /// <summary>标签就地编辑的草稿值（逗号分隔的原始文本）。</summary>
            public string EditingTagsText { get; set; } = string.Empty;

            #endregion
        }

        /// <summary>
        /// 浮层顶部标签筛选 chips 的视图模型。
        /// <para>
        /// 「全部」与各标签共用同一模板，选中态用两个叠放的 Border 各自绑定显隐字符串切换，
        /// 不引入任何值转换器。
        /// </para>
        /// </summary>
        internal sealed class TagChipItem
        {
            /// <summary>chip 显示文本：「全部」取本地化文案，标签取标签名本身。</summary>
            public string Name { get; init; } = string.Empty;

            /// <summary>点击时用于筛选的标签名；「全部」chip 为 null。</summary>
            public string? Tag { get; init; }

            /// <summary>是否为「全部」chip（右键菜单需据此屏蔽删除标签）。</summary>
            public bool IsAll { get; init; }

            /// <summary>选中态叠层的显隐字符串。</summary>
            public string SelectedVisibility { get; init; } = "Collapsed";

            /// <summary>未选中态叠层的显隐字符串。</summary>
            public string UnselectedVisibility { get; init; } = "Visible";
        }

        /// <summary>
        /// 会话列表的相对时间文案。必须走本地化 —— 此前硬编码中文，
        /// 导致英文界面下仍显示「N 天前」。
        /// </summary>
        private static string FormatRelativeTime(DateTime t)
        {
            var L = LocalizationService.Instance;
            var span = DateTime.Now - t;
            if (span.TotalMinutes < 1) return L["session.relative.justNow"];
            if (span.TotalMinutes < 60) return L.Format("session.relative.minutesAgo", (int)span.TotalMinutes);
            if (span.TotalHours < 24) return L.Format("session.relative.hoursAgo", (int)span.TotalHours);
            if (span.TotalDays < 30) return L.Format("session.relative.daysAgo", (int)span.TotalDays);
            // 超过 30 天直接显示日期：yyyy-MM-dd 与语言无关
            return t.ToString("yyyy-MM-dd");
        }

        /// <summary>
        /// 会话标题的展示文案：标题为空（尚未生成）时回退为本地化的「新对话」。
        /// 标题本身不存储本地化文案，因此在语言切换后此处会自然显示当前语言。
        /// </summary>
        private static string GetSessionDisplayTitle(ChatSession? session)
        {
            if (session == null) return string.Empty;
            return session.HasEmptyTitle
                ? LocalizationService.Instance["session.new"]
                : session.Title;
        }

        /// <summary>刷新历史浮层列表与当前会话标题。</summary>
        private void RefreshHistoryUI()
        {
            try
            {
                if (CurrentSessionTitle != null)
                    CurrentSessionTitle.Text = GetSessionDisplayTitle(_activeSession);

                if (HistoryListBox == null || _sessionsContainer == null) return;

                // 存量数据兑底：旧版本可能在 KnownGroups 里遗留已无会话使用的空分组，
                // 每次刷新清一次；确有改动才重新写盘，避免频繁保存。
                if (PruneUnusedKnownGroups())
                    ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);

                // 容错：筛选标签已不存在于任何会话时（标签被删除、会话被删光），
                // 必须自动退回「全部」，否则列表会一直空着且没有入口退出该状态。
                if (_activeTagFilter != null)
                {
                    bool filterStillExists = _sessionsContainer.Sessions
                        .SelectMany(s => SessionLabelRules.TagsOf(s))
                        .Any(t => string.Equals(t, _activeTagFilter, StringComparison.OrdinalIgnoreCase));
                    if (!filterStillExists) _activeTagFilter = null;
                }

                // 分组、组内排序、筛选与折叠统一由纯函数投影，UI 只做映射。
                var rows = SessionLabelRules.BuildRows(
                    _sessionsContainer.Sessions,
                    _activeSession?.Id,
                    _activeTagFilter,
                    _collapsedGroups);

                var L = LocalizationService.Instance;
                var items = new List<HistoryItemViewModel>(rows.Count);

                foreach (var row in rows)
                {
                    if (row.IsGroupHeader)
                    {
                        // 集合里不存在的分组默认展开，因此只有命中集合才显示折叠箭头。
                        bool collapsed = _collapsedGroups.Contains(row.GroupName ?? SessionLabelRules.UngroupedKey);
                        items.Add(new HistoryItemViewModel
                        {
                            IsGroupHeader = true,
                            GroupName = row.GroupName,
                            GroupHeaderText = row.GroupName ?? L["history.groupUngrouped"],
                            SessionCountText = L.Format("history.groupCountFormat", row.SessionCount),
                            GroupToggleGlyphText = collapsed ? "▸" : "▾",
                        });
                        continue;
                    }

                    var session = row.Session;
                    if (session == null) continue;

                    items.Add(new HistoryItemViewModel
                    {
                        Id = session.Id,
                        Title = GetSessionDisplayTitle(session),
                        LastActiveText = FormatRelativeTime(session.LastActiveAt),
                        IsCurrent = _activeSession != null && session.Id == _activeSession.Id,
                        ExportVisibility = IsEvaluationExportEnabled() ? "Visible" : "Collapsed",
                        // 后台执行中角标：不抢焦点，仅让用户知道「那个会话还在跑」。
                        IsRunning = HasActiveRunForSession(session.Id),
                        GroupName = row.GroupName,
                        GroupLabelText = row.GroupName ?? string.Empty,
                        Tags = SessionLabelRules.TagsOf(session),
                        TagsText = BuildTagsText(SessionLabelRules.TagsOf(session)),
                    });
                }

                _suppressSessionSelection = true;
                try
                {
                    HistoryListBox.ItemsSource = items;
                }
                finally
                {
                    _suppressSessionSelection = false;
                }

                UpdateTagChips();
            }
            catch (Exception ex)
            {
                Logger.Warn($"[History] 刷新失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 把会话标签拼成展示文本（形如 "#a  #b"），供会话行标签区绑定。
        /// </summary>
        /// <param name="tags">已规范化的标签列表。</param>
        /// <returns>拼接后的展示文本；无标签返回空串（绑定侧据此隐藏标签区）。</returns>
        private static string BuildTagsText(IReadOnlyList<string> tags)
        {
            if (tags == null || tags.Count == 0) return string.Empty;

            var L = LocalizationService.Instance;
            return string.Join("  ", tags.Select(t => L.Format("history.tagItemPrefix", t)));
        }

        /// <summary>
        /// 重建浮层顶部的标签筛选 chips：「全部」+ 所有现存标签。
        /// </summary>
        private void UpdateTagChips()
        {
            // 步骤 3 的 XAML 尚未接入时该控件为 null，此处直接跳过避免空引用。
            if (TagFilterItemsControl == null || _sessionsContainer == null) return;

            var L = LocalizationService.Instance;
            var chips = new List<TagChipItem>();

            bool allSelected = _activeTagFilter == null;
            chips.Add(new TagChipItem
            {
                IsAll = true,
                Tag = null,
                Name = L["input.filterAllTags"],
                SelectedVisibility = allSelected ? "Visible" : "Collapsed",
                UnselectedVisibility = allSelected ? "Collapsed" : "Visible",
            });

            // 所有会话标签的并集：忽略大小写去重（保留首次出现的写法）后按名称排序，便于查找。
            var tags = _sessionsContainer.Sessions
                .SelectMany(s => SessionLabelRules.TagsOf(s))
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase);

            foreach (string tag in tags)
            {
                bool selected = _activeTagFilter != null
                    && string.Equals(_activeTagFilter, tag, StringComparison.OrdinalIgnoreCase);
                chips.Add(new TagChipItem
                {
                    Tag = tag,
                    Name = tag,
                    SelectedVisibility = selected ? "Visible" : "Collapsed",
                    UnselectedVisibility = selected ? "Collapsed" : "Visible",
                });
            }

            _lastTagChips = chips;
            TagFilterItemsControl.ItemsSource = chips;
        }

        private void HistoryToggleButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshHistoryUI();
            HistoryPopup.IsOpen = !HistoryPopup.IsOpen;
        }

        /// <summary>
        /// 判断指定会话是否有任务在后台执行，作为「执行中」角标的显示依据。
        /// </summary>
        /// <param name="sessionId">会话 Id；为空时返回 false。</param>
        /// <returns>存在属于该会话的活跃运行态时返回 true。</returns>
        private bool HasActiveRunForSession(string? sessionId)
        {
            var run = GetRunBySessionId(sessionId);
            return run != null && run.IsActive;
        }

        /// <summary>
        /// 刷新会话列表渲染，使「后台执行中」角标与当前会话高亮保持一致。
        /// <para>
        /// 注册或移除运行态后调用。刻意不抢焦点、不弹通知：任务在后台跑时用户可能正在别的会话工作，
        /// 角标只是让他知道「那个会话还在跑」，而不是把界面强行拉回去。
        /// </para>
        /// </summary>
        private void RefreshSessionListRunBadges()
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.InvokeAsync(RefreshSessionListRunBadges);
                return;
            }

            try
            {
                RefreshHistoryUI();
            }
            catch (Exception ex)
            {
                // 列表刷新失败不能影响任务本身：注册/移除运行态是执行链路的关键步骤。
                Logger.Warn($"[AgentRun] 刷新会话列表角标失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 历史浮层 DataTemplate 内删除按钮的 Loaded 钩子：
        /// 模板实例化时套用本地化 ToolTip（XAML 静态值仅为设计时占位）。
        /// </summary>
        private void HistoryDeleteButton_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn)
                btn.ToolTip = LocalizationService.Instance["input.deleteSessionItemTip"];
        }

        #region 会话标签与分组状态

        /// <summary>当前生效的标签筛选（已规范化）；null 表示「全部」。</summary>
        private string? _activeTagFilter;

        /// <summary>已折叠分组名集合（忽略大小写）；「未分组」使用 <see cref="SessionLabelRules.UngroupedKey"/>。</summary>
        private readonly HashSet<string> _collapsedGroups = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>最近一次生成的顶部标签 chips（右键删除等场景直接复用，避免重算）。</summary>
        private List<TagChipItem> _lastTagChips = new();

        /// <summary>
        /// 是否已经排了一次「低优先级保存」的调度。
        /// <para>
        /// 用于合并连续操作（例如连续拖拽多个会话改分组）：前一次回调未执行前，
        /// 后续请求直接合并进去，只序列化一次。
        /// </para>
        /// </summary>
        private bool _sessionSaveScheduled;

        #endregion

        #region 会话拖拽改分组（把会话行拖到分组标题行上）

        /// <summary>
        /// 拖拽会话行时写入 DataObject 的自定义格式名。
        /// 用自定义格式避免与系统文件拖放等其它拖拽数据互相干扰。
        /// </summary>
        private const string HistorySessionDragFormat = "DeepSeekVS.ChatControl.HistorySessionDrag";

        /// <summary>按下时命中的会话 Id（候选拖拽对象）；非空表示本次按下可能变成拖拽。</summary>
        private string? _historyDragCandidateSessionId;

        /// <summary>按下时的鼠标位置（相对 HistoryListBox），用于与系统拖动阈值比较。</summary>
        private Point _historyDragStartPoint;

        /// <summary>当前拖拽悬停命中的分组标题行背景元素；null 表示无高亮。</summary>
        private Border? _historyDropHighlightBorder;

        /// <summary>高亮前的原 Background 本地值，用于拖拽离开/投放后恢复。</summary>
        private object? _historyDropHighlightOldBackground;

        #endregion

        #region 会话重命名（issue #151：自定义对话名称）

        /// <summary>
        /// 用户自定义会话名称的最大长度。
        /// 历史浮层的列表项与下拉框都是单行省略显示，超长名称没有额外信息量，
        /// 反而会在持久化文件里留下一大段无意义文本，因此写入前统一截断。
        /// </summary>
        private const int MaxUserSessionTitleLength = 80;

        /// <summary>
        /// 标题栏会话标题是否正处于就地编辑态。
        /// <para>
        /// 用于区分「已提交/已取消」与失焦提交：Enter/Esc 收起输入框时也会触发 LostFocus，
        /// 靠这个标志拦下二次提交（与历史浮层就地重命名同一约定）。
        /// </para>
        /// </summary>
        private bool _isEditingCurrentSessionTitle;

        /// <summary>历史浮层重命名按钮的 Loaded 钩子：套用本地化 ToolTip。</summary>
        /// <param name="sender">触发事件的重命名按钮。</param>
        /// <param name="e">事件参数。</param>
        private void HistoryRenameButton_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn)
                btn.ToolTip = LocalizationService.Instance["input.renameSessionItemTip"];
        }

        /// <summary>
        /// 历史浮层列表项双击标题 → 进入就地重命名。
        /// </summary>
        /// <param name="sender">被双击的标题文本元素。</param>
        /// <param name="e">鼠标事件参数，<see cref="MouseButtonEventArgs.ClickCount"/> 为 2 才响应。</param>
        private void HistoryTitle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount < 2) return;
            if (sender is not FrameworkElement fe || fe.DataContext is not HistoryItemViewModel vm) return;

            // 分组标题行不参与重命名；该项已在编辑标签/分组时也不叠加标题编辑框，
            // 否则同一行会同时出现两个编辑框。
            if (vm.IsGroupHeader || vm.IsEditing || vm.IsGroupEditing || vm.IsTagEditing) return;

            // 必须吃掉双击：否则 ListBoxItem 会把它当成「选中/切换会话」，
            // 而切换路径会关闭历史浮层，输入框刚出现就随浮层一起消失。
            e.Handled = true;
            BeginRenameHistoryItem(vm);
        }

        /// <summary>
        /// 顶部会话标题双击 → 在标题栏就地进入编辑态。
        /// <para>
        /// 不再打开历史浮层：HistoryPopup 是 StaysOpen=False 的 Popup，在 MouseLeftButtonDown
        /// 里打开后，鼠标抬起/捕获丢失会把它立即关闭，表现为编辑框一闪而过。
        /// </para>
        /// </summary>
        /// <param name="sender">被双击的顶部标题文本元素。</param>
        /// <param name="e">鼠标事件参数，<see cref="MouseButtonEventArgs.ClickCount"/> 为 2 才响应。</param>
        private void CurrentSessionTitle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount < 2) return;
            if (_activeSession == null) return;

            // 吃掉双击：无会话时前面已提前返回，此处不拦截会让事件继续冒泡给外层布局。
            e.Handled = true;

            BeginCurrentSessionTitleEdit();
        }

        /// <summary>
        /// 让顶部会话标题进入就地编辑态：隐藏文本、显示输入框并聚焦全选。
        /// </summary>
        private void BeginCurrentSessionTitleEdit()
        {
            if (_activeSession == null || CurrentSessionTitle == null || CurrentSessionTitleEditor == null) return;

            _isEditingCurrentSessionTitle = true;

            // 填真实标题而不是「新对话」兑底文案：否则用户回车提交会把兑底文案写进数据。
            CurrentSessionTitleEditor.Text = _activeSession.Title;
            CurrentSessionTitle.Visibility = Visibility.Collapsed;
            CurrentSessionTitleEditor.Visibility = Visibility.Visible;

            CurrentSessionTitleEditor.Focus();
            CurrentSessionTitleEditor.SelectAll();
        }

        /// <summary>
        /// 提交标题栏就地编辑：规范化后写入会话并持久化，然后收起输入框。
        /// </summary>
        private void CommitCurrentSessionTitleEdit()
        {
            if (!_isEditingCurrentSessionTitle) return;

            _isEditingCurrentSessionTitle = false;
            string title = NormalizeUserSessionTitle(CurrentSessionTitleEditor?.Text);
            EndCurrentSessionTitleEdit();

            // 空白输入视为取消：标题一旦被清空，会话会退回「未命名」，
            // 下一轮会被自动标题重新覆盖，反而丢失用户原本的名称。
            if (string.IsNullOrWhiteSpace(title) || _activeSession == null) return;

            TryRenameSession(_activeSession.Id, title);
        }

        /// <summary>取消标题栏就地编辑：只恢复原标题显示，不写盘。</summary>
        private void CancelCurrentSessionTitleEdit()
        {
            if (!_isEditingCurrentSessionTitle) return;

            _isEditingCurrentSessionTitle = false;
            EndCurrentSessionTitleEdit();
        }

        /// <summary>
        /// 收起标题栏编辑框并恢复标题文本显示。
        /// </summary>
        private void EndCurrentSessionTitleEdit()
        {
            if (CurrentSessionTitleEditor != null)
                CurrentSessionTitleEditor.Visibility = Visibility.Collapsed;

            if (CurrentSessionTitle != null)
            {
                CurrentSessionTitle.Visibility = Visibility.Visible;
                // 取消路径不会走 RefreshHistoryUI，这里负责把显示文本恢复原样（含「新对话」兑底）。
                CurrentSessionTitle.Text = GetSessionDisplayTitle(_activeSession);
            }
        }

        /// <summary>标题栏就地编辑框按键：Enter 提交、Esc 取消。</summary>
        /// <param name="sender">标题栏编辑框。</param>
        /// <param name="e">键盘事件参数。</param>
        private void CurrentSessionTitleEditor_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitCurrentSessionTitleEdit();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelCurrentSessionTitleEdit();
            }
        }

        /// <summary>标题栏就地编辑框失焦（点击别处）视为提交。</summary>
        /// <param name="sender">标题栏编辑框。</param>
        /// <param name="e">事件参数。</param>
        private void CurrentSessionTitleEditor_LostFocus(object sender, RoutedEventArgs e)
        {
            // Enter/Esc 已退出编辑态，此处不再重复提交，避免二次写盘。
            if (!_isEditingCurrentSessionTitle) return;

            CommitCurrentSessionTitleEdit();
        }

        /// <summary>历史浮层列表项「重命名」按钮点击。</summary>
        /// <param name="sender">重命名按钮，其 <c>Tag</c> 为会话 Id。</param>
        /// <param name="e">事件参数。</param>
        private void RenameHistoryItem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender is System.Windows.Controls.Button btn ? btn.Tag as string : null) is not string id)
                return;

            var vm = (HistoryListBox?.ItemsSource as IEnumerable<HistoryItemViewModel>)?
                .FirstOrDefault(i => i.Id == id);
            if (vm == null) return;

            BeginRenameHistoryItem(vm);
        }

        /// <summary>
        /// 让指定列表项进入就地重命名状态，并在布局完成后聚焦输入框、全选原文。
        /// </summary>
        /// <param name="vm">要重命名的历史列表项。</param>
        private void BeginRenameHistoryItem(HistoryItemViewModel vm)
        {
            if (vm == null || vm.IsEditing || vm.IsGroupHeader) return;

            // 同一时刻只保留一个就地编辑框：该行若还在标签/分组编辑态，先退出。
            // 这两个编辑框收起后会失焦，而它们的 LostFocus 处理函数会因编辑标志已为 false 而不再提交。
            vm.IsGroupEditing = false;
            vm.IsTagEditing = false;

            vm.EditingTitle = vm.Title;
            vm.IsEditing = true;

            // 输入框刚从 Collapsed 变为 Visible，此刻模板尚未完成布局、元素还取不到，
            // 因此放到 Input 优先级的下一轮消息循环里再定位并聚焦。
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!vm.IsEditing) return;

                var container = HistoryListBox?.ItemContainerGenerator.ContainerFromItem(vm) as DependencyObject;
                var editor = FindVisualDescendant<TextBox>(container);
                if (editor == null) return;

                editor.Focus();
                editor.SelectAll();
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>就地重命名输入框按键：Enter 提交、Esc 取消。</summary>
        /// <param name="sender">重命名输入框。</param>
        /// <param name="e">键盘事件参数。</param>
        private void HistoryRenameEditor_KeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not TextBox editor || editor.DataContext is not HistoryItemViewModel vm) return;

            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitHistoryRename(vm, editor.Text);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelHistoryRename(vm);
            }
        }

        /// <summary>就地重命名输入框失焦（如点击别处）视为提交。</summary>
        /// <param name="sender">重命名输入框。</param>
        /// <param name="e">事件参数。</param>
        private void HistoryRenameEditor_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBox editor || editor.DataContext is not HistoryItemViewModel vm) return;

            // Enter/Esc 提交后已退出编辑态，此处不再重复提交，避免二次写盘。
            if (!vm.IsEditing) return;

            CommitHistoryRename(vm, editor.Text);
        }

        /// <summary>
        /// 提交就地重命名：把输入框文本规范后写回目标会话并持久化。
        /// </summary>
        /// <param name="vm">被编辑的列表项视图模型。</param>
        /// <param name="rawTitle">输入框中的原始文本。</param>
        private void CommitHistoryRename(HistoryItemViewModel vm, string? rawTitle)
        {
            if (vm == null) return;

            vm.IsEditing = false;

            string title = NormalizeUserSessionTitle(rawTitle);

            // 空白输入视为取消：标题一旦被清空，会话会退回「未命名」，
            // 下一轮会被自动标题重新覆盖，反而丢失用户原本的名称。
            if (string.IsNullOrWhiteSpace(title)) return;

            TryRenameSession(vm.Id, title);
        }

        /// <summary>
        /// 把用户手动输入的名称规范成可写入会话的标题。
        /// <para>
        /// 复用生成标题的规范化规则（去首尾空白、去引号、只取第一行），
        /// 并截断到 <see cref="MaxUserSessionTitleLength"/>。
        /// </para>
        /// </summary>
        /// <param name="rawTitle">输入框中的原始文本。</param>
        /// <returns>规范化后的标题；输入为空或仅空白时返回空串，调用方据此视为取消改名。</returns>
        internal static string NormalizeUserSessionTitle(string? rawTitle)
        {
            string title = NormalizeGeneratedSessionTitle(rawTitle);
            if (string.IsNullOrWhiteSpace(title)) return string.Empty;

            // 截断后再 TrimEnd，避免截断点正好落在空白上留下尾随空格。
            if (title.Length > MaxUserSessionTitleLength)
                title = title.Substring(0, MaxUserSessionTitleLength).TrimEnd();

            return title;
        }

        /// <summary>取消就地重命名：只退出编辑态，不改动会话数据。</summary>
        /// <param name="vm">被编辑的列表项视图模型。</param>
        private void CancelHistoryRename(HistoryItemViewModel vm)
        {
            if (vm == null) return;
            vm.IsEditing = false;
        }

        /// <summary>
        /// 把用户输入的名称写入目标会话并持久化。
        /// </summary>
        /// <param name="sessionId">目标会话 Id。</param>
        /// <param name="title">已规范化的新标题（非空白）。</param>
        /// <returns>确实写入了新标题返回 true；会话不存在或名称未变化返回 false。</returns>
        private bool TryRenameSession(string sessionId, string title)
        {
            if (_sessionsContainer == null || string.IsNullOrWhiteSpace(sessionId)) return false;

            // 空标题在这里再拦一次：调用方（含后续可能新增的入口）若忘了校验，
            // 一旦写入空标题，会话会退回「未命名」并被下一轮自动标题接管。
            if (string.IsNullOrWhiteSpace(title)) return false;

            var target = _sessionsContainer.Sessions.FirstOrDefault(s => s.Id == sessionId);
            if (target == null) return false;
            if (string.Equals(target.Title, title, StringComparison.Ordinal)) return false;

            target.Title = title;

            // 打上用户命名标记：迁移与清空流程据此跳过会抹掉自定义名称的处理（issue #151）。
            target.IsUserRenamed = true;

            // 用户显式命名后不应再有自动标题介入：清掉等待状态，
            // 避免首轮请求完成后仍走一遍自动标题回调（虽然 HasEmptyTitle 已能拦住写入）。
            if (ReferenceEquals(_activeSession, target))
            {
                _pendingAiTitle = false;
                _firstUserMessageForTitle = null;
            }

            ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
            PopulateSessionComboBox();
            RefreshHistoryUI();
            return true;
        }

        /// <summary>
        /// 在可视化树中递归查找指定类型的后代元素。
        /// </summary>
        /// <param name="root">查找起点；为 null 时直接返回 null。</param>
        /// <typeparam name="T">要查找的元素类型。</typeparam>
        /// <returns>第一个命中的后代元素；未找到返回 null。</returns>
        private static T? FindVisualDescendant<T>(DependencyObject? root) where T : DependencyObject
        {
            if (root == null) return null;

            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                if (child is T match) return match;

                var found = FindVisualDescendant<T>(child);
                if (found != null) return found;
            }
            return null;
        }

        #endregion

        #region 会话标签与分组（分类、折叠、筛选、就地编辑）

        /// <summary>点击标签筛选 chip：切换当前生效的标签筛选。</summary>
        /// <param name="sender">被点击的 chip 元素（DataContext 为 <see cref="TagChipItem"/>）。</param>
        /// <param name="e">鼠标事件参数。</param>
        private void TagFilterChip_Click(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.DataContext is not TagChipItem chip) return;

            // 「全部」chip 清除筛选；标签 chip 用规范化后的值，浮层保持打开。
            _activeTagFilter = chip.IsAll ? null : SessionLabelRules.NormalizeFilterTag(chip.Tag);
            e.Handled = true;

            RefreshHistoryUI();
        }

        /// <summary>右键标签筛选 chip → 提供「删除标签」菜单（「全部」chip 不弹菜单）。</summary>
        /// <param name="sender">被右键的 chip 元素。</param>
        /// <param name="e">鼠标事件参数。</param>
        private void TagFilterChip_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.DataContext is not TagChipItem chip) return;
            if (chip.IsAll || string.IsNullOrWhiteSpace(chip.Tag)) return;

            e.Handled = true;
            string tag = chip.Tag!;

            var menu = new ContextMenu();
            var deleteItem = new MenuItem
            {
                Header = LocalizationService.Instance["history.tagContextDelete"],
            };
            deleteItem.Click += (_, _) => DeleteTag(tag);
            menu.Items.Add(deleteItem);
            ApplyHistoryMenuTheme(menu);
            menu.PlacementTarget = fe;
            menu.IsOpen = true;
        }

        /// <summary>
        /// 从所有会话中移除指定标签；若当前筛选正是该标签则退回「全部」。
        /// </summary>
        /// <param name="tag">要删除的标签名。</param>
        private void DeleteTag(string tag)
        {
            if (_sessionsContainer == null) return;

            string? normalized = SessionLabelRules.NormalizeLabel(tag);
            if (normalized == null) return;

            // 用规范化重建每个会话的标签：顺带清掉大小写变体这类同义重复项。
            foreach (var session in _sessionsContainer.Sessions)
            {
                var remaining = SessionLabelRules.NormalizeTags(
                    SessionLabelRules.TagsOf(session)
                        .Where(t => !string.Equals(t, normalized, StringComparison.OrdinalIgnoreCase)));

                session.Tags = remaining.Count > 0 ? remaining : null;
            }

            if (_activeTagFilter != null
                && string.Equals(_activeTagFilter, normalized, StringComparison.OrdinalIgnoreCase))
            {
                _activeTagFilter = null;
            }

            ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
            RefreshHistoryUI();
        }

        /// <summary>点击分组标题行 → 折叠/展开该分组（不切换会话、不关闭浮层）。</summary>
        /// <param name="sender">被点击的标题行元素。</param>
        /// <param name="e">鼠标事件参数。</param>
        private void HistoryGroupHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.DataContext is not HistoryItemViewModel item) return;
            if (!item.IsGroupHeader) return;

            string key = item.GroupName ?? SessionLabelRules.UngroupedKey;
            // Remove 返回 false 说明原来没折叠，等价于「切换」。
            if (!_collapsedGroups.Remove(key)) _collapsedGroups.Add(key);

            // 吃掉点击：否则 ListBoxItem 会选中该行并触发 SelectionChanged。
            e.Handled = true;
            RefreshHistoryUI();
        }

        /// <summary>右键分组标题行 → 「重命名分组」「删除分组」菜单（未分组时两项禁用）。</summary>
        /// <param name="sender">被右键的标题行元素。</param>
        /// <param name="e">鼠标事件参数。</param>
        private void HistoryGroupHeader_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.DataContext is not HistoryItemViewModel item) return;
            if (!item.IsGroupHeader) return;

            e.Handled = true;
            var L = LocalizationService.Instance;
            bool isUngrouped = item.GroupName == null;

            var menu = new ContextMenu();

            var renameItem = new MenuItem
            {
                Header = L["history.groupContextRename"],
                IsEnabled = !isUngrouped,
            };
            renameItem.Click += (_, _) => BeginRenameGroup(item);

            var deleteItem = new MenuItem
            {
                Header = L["history.groupContextDelete"],
                IsEnabled = !isUngrouped,
            };
            deleteItem.Click += (_, _) => DeleteGroup(item.GroupName!);

            menu.Items.Add(renameItem);
            menu.Items.Add(deleteItem);
            ApplyHistoryMenuTheme(menu);
            menu.PlacementTarget = fe;
            menu.IsOpen = true;
        }

        /// <summary>
        /// 分组标题行进入就地重命名状态（右键菜单触发）。
        /// </summary>
        /// <param name="header">分组标题行视图模型。</param>
        private void BeginRenameGroup(HistoryItemViewModel header)
        {
            // 未分组是虚拟分组，没有真实名称可改。
            if (header == null || !header.IsGroupHeader || header.GroupName == null) return;

            header.EditingGroupText = header.GroupName;
            header.IsGroupEditing = true;

            // 输入框刚从 Collapsed 变为 Visible，下一轮消息循环里布局才完成，此时才取得到元素。
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!header.IsGroupEditing) return;

                var container = HistoryListBox?.ItemContainerGenerator.ContainerFromItem(header) as DependencyObject;
                var editor = FindNamedVisualDescendant<TextBox>(container, "HistoryHeaderGroupEditor");
                if (editor == null) return;

                editor.Focus();
                editor.SelectAll();
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>
        /// 提交分组重命名：把组内所有会话的分组名改为新名，并同步 KnownGroups 与折叠状态。
        /// </summary>
        /// <param name="oldName">分组原名。</param>
        /// <param name="rawNewName">输入框中的原始新名。</param>
        private void CommitGroupRename(string oldName, string? rawNewName)
        {
            if (_sessionsContainer == null) return;

            string? oldNormalized = SessionLabelRules.NormalizeGroup(oldName);
            string? newName = SessionLabelRules.NormalizeGroup(rawNewName);

            // 空白输入或与原名一致（忽略大小写）：视为取消，只刷新界面退出编辑态。
            if (oldNormalized == null || newName == null
                || string.Equals(oldNormalized, newName, StringComparison.OrdinalIgnoreCase))
            {
                RefreshHistoryUI();
                return;
            }

            // 目标名已被其它分组占用时不静默合并分组，直接放弃并退出编辑态。
            bool nameTaken = _sessionsContainer.Sessions.Any(s =>
                string.Equals(SessionLabelRules.NormalizeGroup(s.Group), newName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(SessionLabelRules.NormalizeGroup(s.Group), oldNormalized, StringComparison.OrdinalIgnoreCase));
            if (nameTaken)
            {
                RefreshHistoryUI();
                return;
            }

            foreach (var session in _sessionsContainer.Sessions)
            {
                if (string.Equals(SessionLabelRules.NormalizeGroup(session.Group), oldNormalized, StringComparison.OrdinalIgnoreCase))
                    session.Group = newName;
            }

            // KnownGroups 里的旧名替换为新名（此前没有该新名则追加一条）。
            var known = _sessionsContainer.KnownGroups;
            if (known != null)
            {
                for (int i = 0; i < known.Count; i++)
                {
                    if (string.Equals(known[i], oldNormalized, StringComparison.OrdinalIgnoreCase))
                        known[i] = newName;
                }
                if (!known.Any(g => string.Equals(g, newName, StringComparison.OrdinalIgnoreCase)))
                    known.Add(newName);
            }

            // 折叠状态跟随改名，否则改名后的分组会突然重新展开。
            if (_collapsedGroups.Remove(oldNormalized)) _collapsedGroups.Add(newName);

            ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
            RefreshHistoryUI();
        }

        /// <summary>
        /// 删除分组：组内会话回到「未分组」，同时清理 KnownGroups 与折叠状态。
        /// </summary>
        /// <param name="groupName">要删除的分组名。</param>
        private void DeleteGroup(string groupName)
        {
            if (_sessionsContainer == null) return;

            string? normalized = SessionLabelRules.NormalizeGroup(groupName);
            if (normalized == null) return;

            var L = LocalizationService.Instance;
            string confirm = L.Format("history.deleteGroupConfirm", normalized);
            // 必须显式传 owner：本方法由右键菜单（ContextMenu）触发，不传 owner 时 WPF 取当前活动
            // 窗口（即菜单的 Popup 窗口）作 owner，菜单关闭销毁窗口时确认框会被一并带走（一闪而过）。
            var result = System.Windows.MessageBox.Show(
                Window.GetWindow(this),
                confirm,
                L["history.groupContextDelete"],
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);
            if (result != System.Windows.MessageBoxResult.Yes) return;

            foreach (var session in _sessionsContainer.Sessions)
            {
                if (string.Equals(SessionLabelRules.NormalizeGroup(session.Group), normalized, StringComparison.OrdinalIgnoreCase))
                    session.Group = null;
            }

            _sessionsContainer.KnownGroups?.RemoveAll(
                g => string.Equals(g, normalized, StringComparison.OrdinalIgnoreCase));
            _collapsedGroups.Remove(normalized);

            ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
            RefreshHistoryUI();
        }

        /// <summary>会话行「编辑分组」按钮点击 → 进入分组就地编辑态。</summary>
        /// <param name="sender">编辑分组按钮，其 <c>Tag</c> 为会话 Id。</param>
        /// <param name="e">事件参数。</param>
        private void EditSessionGroup_Click(object sender, RoutedEventArgs e)
        {
            if ((sender is FrameworkElement fe ? fe.Tag as string : null) is not string id) return;

            var item = FindHistoryItemById(id);
            if (item == null || item.IsGroupHeader) return;

            item.EditingGroupText = item.GroupName ?? string.Empty;
            item.IsGroupEditing = true;
            FocusHistoryEditor(item, "HistoryGroupEditor");
        }

        /// <summary>
        /// 把指定会话的分组改成给定值并持久化（「编辑分组」子菜单项的选择入口）。
        /// </summary>
        /// <param name="sessionId">目标会话 Id。</param>
        /// <param name="groupName">目标分组名；null 表示「未分组」。</param>
        private void SelectSessionGroup(string sessionId, string? groupName)
        {
            if (_sessionsContainer == null) return;

            var session = _sessionsContainer.Sessions.FirstOrDefault(s => s.Id == sessionId);
            if (session == null) return;

            string? normalized = SessionLabelRules.NormalizeGroup(groupName);

            // 与当前分组相同就不写盘，避免无意义的保存与列表重绘。
            if (string.Equals(SessionLabelRules.NormalizeGroup(session.Group), normalized, StringComparison.Ordinal))
                return;

            session.Group = normalized;

            // 选中的分组记入 KnownGroups，供后续菜单列表使用（未分组不记）。
            if (normalized != null)
            {
                var known = _sessionsContainer.KnownGroups;
                if (known == null)
                {
                    known = new List<string>();
                    _sessionsContainer.KnownGroups = known;
                }
                if (!known.Any(g => string.Equals(g, normalized, StringComparison.OrdinalIgnoreCase)))
                    known.Add(normalized);
            }

            // 最后一个会话移走后，原分组变成空分组：自动从 KnownGroups 移除。
            // 必须在 RefreshHistoryUI 之前调用：否则它内部的存量兵底 prune 会再触发一次同步序列化。
            PruneUnusedKnownGroups();

            // 先刷新界面，让用户立刻看到分组变化；保存排到这一帧渲染之后的低优先级回调，
            // 避免同步序列化整个会话容器堵住重绘（拖拽松手后卡顿）。
            RefreshHistoryUI();
            ScheduleSessionSave();
        }

        /// <summary>
        /// 清理 KnownGroups 中已没有任何会话使用的空分组，并同步移除它们的折叠状态。
        /// </summary>
        /// <returns>确实移除了空分组返回 true。</returns>
        private bool PruneUnusedKnownGroups()
        {
            if (_sessionsContainer?.KnownGroups == null || _sessionsContainer.KnownGroups.Count == 0)
                return false;

            // 以会话实际引用的分组为准（规范化后忽略大小写比较），名字未命中的即空分组。
            var usedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var session in _sessionsContainer.Sessions)
            {
                string? normalized = SessionLabelRules.NormalizeGroup(session.Group);
                if (normalized != null) usedGroups.Add(normalized);
            }

            int removed = _sessionsContainer.KnownGroups.RemoveAll(
                g => SessionLabelRules.NormalizeGroup(g) is not string normalized || !usedGroups.Contains(normalized));
            if (removed == 0) return false;

            // 空分组对应的折叠状态一并清掉（保留「未分组」的折叠键）：
            // 同名分组以后重建时不会莫名其妙处于折叠状态。
            foreach (string key in _collapsedGroups
                .Where(k => !string.Equals(k, SessionLabelRules.UngroupedKey, StringComparison.OrdinalIgnoreCase)
                            && !usedGroups.Contains(k))
                .ToList())
            {
                _collapsedGroups.Remove(key);
            }

            return true;
        }

        /// <summary>
        /// 把「保存会话容器」排到当前这一帧渲染之后的低优先级回调里执行。
        /// <para>
        /// 为什么不直接调 <see cref="ChatPersistenceService.SaveSessionsInBackground"/>：
        /// 它只把写盘放到后台，JSON 序列化仍在调用线程（SessionsContainer 无锁，刻意留在 UI 线程）；
        /// 一次松手改分组就同步序列化整个容器，会让 WPF 来不及重绘，表现为「松手后卡一下才看到新分组」。
        /// 改用 DispatcherPriority.Background（低于 Render）能保证先把新的分组列表画出来再序列化。
        /// </para>
        /// <para>
        /// 同一时刻只排一次：连续拖拽多个会话时后续请求直接合并进已排的那次，只序列化一次。
        /// 也不要把序列化丢到后台线程：SessionsContainer 无锁，会和 UI 线程的写入竞态。
        /// </para>
        /// </summary>
        private void ScheduleSessionSave()
        {
            if (_sessionSaveScheduled) return;
            _sessionSaveScheduled = true;

            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                _sessionSaveScheduled = false;
                if (_sessionsContainer != null)
                    ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        /// <summary>
        /// 收集可选分组名：KnownGroups ∪ 现存会话里出现过的分组，忽略大小写去重并按名称排序。
        /// </summary>
        /// <returns>去重排序后的分组名列表。</returns>
        private List<string> CollectKnownGroupNames()
        {
            var names = new List<string>();
            if (_sessionsContainer == null) return names;

            void AddIfNew(string? raw)
            {
                string? normalized = SessionLabelRules.NormalizeGroup(raw);
                if (normalized == null) return;
                if (names.Any(n => string.Equals(n, normalized, StringComparison.OrdinalIgnoreCase))) return;
                names.Add(normalized);
            }

            // 先取 KnownGroups（历史上显式创建过的分组），再补上现存会话里出现过的分组；
            // 空分组已由 PruneUnusedKnownGroups 清理，两者合并去重后即「编辑分组」子菜单的可选项。
            if (_sessionsContainer.KnownGroups != null)
            {
                foreach (string known in _sessionsContainer.KnownGroups)
                    AddIfNew(known);
            }

            foreach (var session in _sessionsContainer.Sessions)
                AddIfNew(session.Group);

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        /// <summary>会话行「编辑标签」按钮点击 → 进入标签就地编辑态。</summary>
        /// <param name="sender">编辑标签按钮，其 <c>Tag</c> 为会话 Id。</param>
        /// <param name="e">事件参数。</param>
        private void EditSessionTags_Click(object sender, RoutedEventArgs e)
        {
            if ((sender is FrameworkElement fe ? fe.Tag as string : null) is not string id) return;

            var item = FindHistoryItemById(id);
            if (item == null || item.IsGroupHeader) return;

            item.EditingTagsText = string.Join(", ", item.Tags);
            item.IsTagEditing = true;
            FocusHistoryEditor(item, "HistoryTagEditor");
        }

        /// <summary>
        /// 勾选 / 取消勾选某个标签并持久化（标签复选菜单项的选择入口）。
        /// </summary>
        /// <param name="sessionId">目标会话 Id。</param>
        /// <param name="tag">要切换的标签名。</param>
        private void ToggleSessionTag(string sessionId, string tag)
        {
            if (_sessionsContainer == null) return;

            var session = _sessionsContainer.Sessions.FirstOrDefault(s => s.Id == sessionId);
            if (session == null) return;

            string? normalized = SessionLabelRules.NormalizeLabel(tag);
            if (normalized == null) return;

            var tags = SessionLabelRules.TagsOf(session).ToList();

            // 已存在（忽略大小写）则移除，否则追加——即“勾选 / 取消勾选”。
            int existingIndex = tags.FindIndex(t => string.Equals(t, normalized, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
                tags.RemoveAt(existingIndex);
            else
                tags.Add(normalized);

            // 走统一规范化：超上限（MaxTagCount）时自动丢弃多余项、去重后再写回。
            var normalizedTags = SessionLabelRules.NormalizeTags(tags);
            session.Tags = normalizedTags.Count > 0 ? normalizedTags : null;

            ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
            RefreshHistoryUI();
        }

        /// <summary>
        /// 清除指定会话的全部标签并持久化。
        /// </summary>
        /// <param name="sender">「清除标签」菜单项，其 <c>Tag</c> 为会话 Id。</param>
        /// <param name="e">事件参数。</param>
        private void ClearSessionTags_Click(object sender, RoutedEventArgs e)
        {
            if ((sender is FrameworkElement fe ? fe.Tag as string : null) is not string id) return;
            if (_sessionsContainer == null) return;

            var session = _sessionsContainer.Sessions.FirstOrDefault(s => s.Id == id);
            if (session == null) return;
            if (session.Tags == null || session.Tags.Count == 0) return;

            session.Tags = null;

            ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
            RefreshHistoryUI();
        }

        /// <summary>
        /// 收集所有现存标签的并集（忽略大小写去重并按名称排序），供标签复选菜单使用。
        /// </summary>
        /// <returns>去重排序后的标签名列表。</returns>
        private List<string> CollectAllTagNames()
        {
            var names = new List<string>();
            if (_sessionsContainer == null) return names;

            foreach (var session in _sessionsContainer.Sessions)
            {
                foreach (string raw in SessionLabelRules.TagsOf(session))
                {
                    string? normalized = SessionLabelRules.NormalizeLabel(raw);
                    if (normalized == null) continue;
                    if (names.Any(n => string.Equals(n, normalized, StringComparison.OrdinalIgnoreCase))) continue;
                    names.Add(normalized);
                }
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        /// <summary>
        /// 给历史浮层的右键菜单套用主题样式：递归套用 <c>HistoryMenuItemStyle</c> /
        /// <c>HistoryMenuSeparatorStyle</c>，并把主题画刷键复制进菜单自己的 Resources。
        /// </summary>
        /// <remarks>
        /// ContextMenu 挂在独立 Popup 根上，样式里的 DynamicResource 走不到 UserControl.Resources，
        /// 因此先把画刷复制到 <see cref="ContextMenu.Resources"/>，主菜单与子菜单才能命中当前主题色。
        /// </remarks>
        /// <param name="menu">刚创建、已加入全部菜单项的右键菜单。</param>
        private void ApplyHistoryMenuTheme(ContextMenu menu)
        {
            if (menu == null) return;

            string[] brushKeys =
            {
                "HistoryMenuBackgroundBrush",
                "HistoryMenuForegroundBrush",
                "HistoryMenuBorderBrush",
                "HistoryMenuItemHoverBrush",
                "HistoryMenuSeparatorBrush",
                "HistoryMenuDisabledForegroundBrush",
            };
            foreach (string key in brushKeys)
            {
                if (TryFindResource(key) is System.Windows.Media.Brush brush) menu.Resources[key] = brush;
            }

            if (TryFindResource("HistoryContextMenuStyle") is Style menuStyle) menu.Style = menuStyle;

            var itemStyle = TryFindResource("HistoryMenuItemStyle") as Style;
            var separatorStyle = TryFindResource("HistoryMenuSeparatorStyle") as Style;

            ApplyToItems(menu.Items);

            void ApplyToItems(ItemCollection items)
            {
                foreach (object item in items)
                {
                    if (item is MenuItem menuItem)
                    {
                        if (itemStyle != null) menuItem.Style = itemStyle;
                        // 子菜单（编辑标签 / 编辑分组）内部项同样处理，勾选与悬停色才能对上。
                        if (menuItem.Items.Count > 0) ApplyToItems(menuItem.Items);
                    }
                    else if (item is Separator separator && separatorStyle != null)
                    {
                        separator.Style = separatorStyle;
                    }
                }
            }
        }

        /// <summary>
        /// 会话行「⋯」更多操作按钮 → 弹出溢出菜单：编辑标签、编辑分组，
        /// 以及仅在开发者设置开启时才出现的「导出会话评测」。
        /// </summary>
        /// <param name="sender">「⋯」按钮，其 <c>Tag</c> 为会话 Id。</param>
        /// <param name="e">事件参数。</param>
        private void HistoryMoreActions_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not string id) return;

            var item = FindHistoryItemById(id);
            if (item == null || item.IsGroupHeader) return;

            var L = LocalizationService.Instance;
            var menu = new ContextMenu();

            // 「编辑标签」改为子菜单：已有标签复选列表（可连续勾选）+（有标签时）清除标签 +
            // 「新建标签…」；勾选即时生效，只有新建标签才需要回到就地输入框。
            var editTagsItem = new MenuItem
            {
                Header = L["input.editTagsTip"],
            };

            foreach (string tagName in CollectAllTagNames())
            {
                string target = tagName;
                var tagItem = new MenuItem
                {
                    Header = target,
                    IsCheckable = true,
                    IsChecked = item.Tags.Any(t => string.Equals(t, target, StringComparison.OrdinalIgnoreCase)),
                    // 勾选后不关闭菜单，便于一次勾多个标签。
                    StaysOpenOnClick = true,
                };
                tagItem.Click += (_, _) => ToggleSessionTag(id, target);
                editTagsItem.Items.Add(tagItem);
            }

            editTagsItem.Items.Add(new Separator());

            // 只有当前会话已有标签时才提供「清除标签」，避免出现永远无效的菜单项。
            if (item.Tags.Count > 0)
            {
                var clearTagsItem = new MenuItem
                {
                    Header = L["history.tagPickerClear"],
                    Tag = id,
                };
                clearTagsItem.Click += ClearSessionTags_Click;
                editTagsItem.Items.Add(clearTagsItem);
            }

            var newTagItem = new MenuItem
            {
                Header = L["history.tagPickerNew"],
                Tag = id,
            };
            // 新建标签仍走原来的就地输入框（逗号分隔多标签）。
            newTagItem.Click += EditSessionTags_Click;
            editTagsItem.Items.Add(newTagItem);

            // 「编辑分组」改为子菜单：未分组 + 所有已有分组 + 「新建分组…」，
            // 避免每次都要手输已有分组名；只有新建分组才需要回到就地输入框。
            var editGroupItem = new MenuItem
            {
                Header = L["input.editGroupTip"],
            };

            var ungroupedItem = new MenuItem
            {
                Header = L["history.groupUngrouped"],
                IsCheckable = true,
                IsChecked = string.IsNullOrEmpty(item.GroupName),
            };
            // 点击回调只用会话 Id，不复用构建菜单时捕获的 vm：RefreshHistoryUI 会重建列表项。
            ungroupedItem.Click += (_, _) => SelectSessionGroup(id, null);
            editGroupItem.Items.Add(ungroupedItem);

            foreach (string groupName in CollectKnownGroupNames())
            {
                string target = groupName;
                var groupItem = new MenuItem
                {
                    Header = target,
                    IsCheckable = true,
                    IsChecked = string.Equals(target, item.GroupName, StringComparison.OrdinalIgnoreCase),
                };
                groupItem.Click += (_, _) => SelectSessionGroup(id, target);
                editGroupItem.Items.Add(groupItem);
            }

            editGroupItem.Items.Add(new Separator());

            var newGroupItem = new MenuItem
            {
                Header = L["history.groupPickerNew"],
                Tag = id,
            };
            // 新建分组仍走原来的就地输入框（需要用户输入新名称）。
            newGroupItem.Click += EditSessionGroup_Click;
            editGroupItem.Items.Add(newGroupItem);

            menu.Items.Add(editTagsItem);
            menu.Items.Add(editGroupItem);

            // 导出评测属于开发者能力：默认隐藏，仅在设置里开启后才出现在菜单中
            // （与之前行内按钮的可见性判定保持同一来源）。
            if (IsEvaluationExportEnabled())
            {
                var exportItem = new MenuItem
                {
                    Header = L["input.exportSessionItemTip"],
                    Tag = id,
                };
                exportItem.Click += ExportHistoryItem_Click;
                menu.Items.Add(exportItem);
            }

            ApplyHistoryMenuTheme(menu);
            menu.PlacementTarget = fe;
            menu.IsOpen = true;
        }

        /// <summary>标签就地编辑框按键：Enter 提交、Esc 取消。</summary>
        /// <param name="sender">标签编辑框。</param>
        /// <param name="e">键盘事件参数。</param>
        private void HistoryTagEditor_KeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not TextBox editor || editor.DataContext is not HistoryItemViewModel item) return;
            if (!item.IsTagEditing) return;

            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitHistoryTagsEdit(item);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelHistoryEdit(item);
            }
        }

        /// <summary>标签就地编辑框失焦（点击别处）视为提交。</summary>
        /// <param name="sender">标签编辑框。</param>
        /// <param name="e">事件参数。</param>
        private void HistoryTagEditor_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBox editor || editor.DataContext is not HistoryItemViewModel item) return;
            // Enter/Esc 已退出编辑态，此处不再重复提交，避免二次写盘。
            if (!item.IsTagEditing) return;

            CommitHistoryTagsEdit(item);
        }

        /// <summary>分组就地编辑框按键：Enter 提交、Esc 取消。</summary>
        /// <param name="sender">分组编辑框。</param>
        /// <param name="e">键盘事件参数。</param>
        private void HistoryGroupEditor_KeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not TextBox editor || editor.DataContext is not HistoryItemViewModel item) return;
            if (!item.IsGroupEditing) return;

            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitHistoryGroupEdit(item);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelHistoryEdit(item);
            }
        }

        /// <summary>分组就地编辑框失焦（点击别处）视为提交。</summary>
        /// <param name="sender">分组编辑框。</param>
        /// <param name="e">事件参数。</param>
        private void HistoryGroupEditor_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBox editor || editor.DataContext is not HistoryItemViewModel item) return;
            if (!item.IsGroupEditing) return;

            CommitHistoryGroupEdit(item);
        }

        /// <summary>分组标题行就地重命名框按键：Enter 提交、Esc 取消。</summary>
        /// <param name="sender">标题行的分组编辑框。</param>
        /// <param name="e">键盘事件参数。</param>
        private void HistoryHeaderGroupEditor_KeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not TextBox editor || editor.DataContext is not HistoryItemViewModel header) return;
            if (!header.IsGroupHeader || !header.IsGroupEditing) return;

            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitGroupRename(header.GroupName ?? string.Empty, editor.Text);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelHistoryEdit(header);
            }
        }

        /// <summary>分组标题行就地重命名框失焦视为提交。</summary>
        /// <param name="sender">标题行的分组编辑框。</param>
        /// <param name="e">事件参数。</param>
        private void HistoryHeaderGroupEditor_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBox editor || editor.DataContext is not HistoryItemViewModel header) return;
            if (!header.IsGroupHeader || !header.IsGroupEditing) return;

            CommitGroupRename(header.GroupName ?? string.Empty, editor.Text);
        }

        /// <summary>提交会话行分组编辑并持久化。</summary>
        /// <param name="item">被编辑的列表项。</param>
        private void CommitHistoryGroupEdit(HistoryItemViewModel item)
        {
            if (item == null || !item.IsGroupEditing) return;

            // 先退出编辑态：随后 RefreshHistoryUI 会重建列表项，这里不依赖重建来重置状态。
            item.IsGroupEditing = false;

            if (_sessionsContainer == null) return;
            var session = _sessionsContainer.Sessions.FirstOrDefault(s => s.Id == item.Id);
            if (session == null) return;

            string? newGroup = SessionLabelRules.NormalizeGroup(item.EditingGroupText);
            session.Group = newGroup;

            // 新建的分组名记入 KnownGroups，供后续菜单与去重使用；清空分组不必移除旧名。
            if (newGroup != null)
            {
                var known = _sessionsContainer.KnownGroups;
                if (known == null)
                {
                    known = new List<string>();
                    _sessionsContainer.KnownGroups = known;
                }
                if (!known.Any(g => string.Equals(g, newGroup, StringComparison.OrdinalIgnoreCase)))
                    known.Add(newGroup);
            }

            // 原分组可能因这次编辑变空（最后一个会话被改走）：自动清掉空分组。
            // 必须在 RefreshHistoryUI 之前调用：否则它内部的存量兵底 prune 会再触发一次同步序列化。
            PruneUnusedKnownGroups();

            // 先刷新界面再低优先级保存，避免回车/失焦提交时同步序列化整个容器造成卡顿。
            RefreshHistoryUI();
            ScheduleSessionSave();
        }

        /// <summary>提交会话行标签编辑（逗号分隔）并持久化。</summary>
        /// <param name="item">被编辑的列表项。</param>
        private void CommitHistoryTagsEdit(HistoryItemViewModel item)
        {
            if (item == null || !item.IsTagEditing) return;

            item.IsTagEditing = false;

            if (_sessionsContainer == null) return;
            var session = _sessionsContainer.Sessions.FirstOrDefault(s => s.Id == item.Id);
            if (session == null) return;

            // 中英文逗号都作为分隔符：用户常在中文输入法下直接敲逗号。
            string[] parts = (item.EditingTagsText ?? string.Empty)
                .Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries);
            var tags = SessionLabelRules.NormalizeTags(parts);
            session.Tags = tags.Count > 0 ? tags : null;

            ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
            RefreshHistoryUI();
        }

        /// <summary>取消某个列表项的任意就地编辑态（不写盘）。</summary>
        /// <param name="item">要取消编辑的列表项。</param>
        private void CancelHistoryEdit(HistoryItemViewModel item)
        {
            if (item == null) return;

            item.IsEditing = false;
            item.IsGroupEditing = false;
            item.IsTagEditing = false;
        }

        /// <summary>
        /// 浮层内任意按下：若点不在当前就地编辑框里，则先提交编辑再让本次点击继续。
        /// </summary>
        /// <remarks>
        /// 就地编辑框只挂了 LostFocus 提交，但 WPF 里点 Border / TextBlock / 透明 Grid 这类
        /// 不可聚焦元素不会移走键盘焦点，LostFocus 根本不触发——之前只有 Enter 才能确认。
        /// </remarks>
        /// <param name="sender">浮层根边框。</param>
        /// <param name="e">鼠标事件参数。</param>
        private void HistoryPopupBorder_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            CommitActiveHistoryEdit(e.OriginalSource as DependencyObject);
        }

        /// <summary>
        /// 浮层关闭（例如点击浮层外部）：兜底提交仍处于编辑态的就地编辑，避免丢失输入。
        /// </summary>
        /// <param name="sender">历史浮层。</param>
        /// <param name="e">事件参数。</param>
        private void HistoryPopup_Closed(object sender, EventArgs e)
        {
            CommitActiveHistoryEdit(null);
        }

        /// <summary>
        /// 提交当前处于就地编辑态的历史列表项（同一时刻至多只有一个编辑态）。
        /// </summary>
        /// <param name="source">本次点击的原始事件源；为 null 表示浮层已关闭（无需排除任何区域）。</param>
        private void CommitActiveHistoryEdit(DependencyObject? source)
        {
            // 点在编辑框自身内部（移动光标、拖选文字）时不提交。
            if (source != null && IsInsideTextBox(source)) return;

            if (HistoryListBox?.ItemsSource is not IEnumerable<HistoryItemViewModel> items) return;

            foreach (var item in items)
            {
                if (item.IsGroupEditing)
                {
                    // 分组标题行的编辑框提交到分组重命名，会话行提交到会话分组编辑。
                    if (item.IsGroupHeader)
                        CommitGroupRename(item.GroupName ?? string.Empty, item.EditingGroupText);
                    else
                        CommitHistoryGroupEdit(item);
                    return;
                }

                if (item.IsTagEditing)
                {
                    CommitHistoryTagsEdit(item);
                    return;
                }

                if (item.IsEditing)
                {
                    CommitHistoryRename(item, item.EditingTitle);
                    return;
                }
            }
        }

        /// <summary>
        /// 判断事件源是否落在某个 <see cref="TextBox"/> 内部（即编辑框自身区域）。
        /// </summary>
        /// <param name="source">事件原始源。</param>
        /// <returns>位于 TextBox 内部返回 true。</returns>
        private static bool IsInsideTextBox(DependencyObject? source)
        {
            var current = source;
            while (current != null && current is not ListBoxItem)
            {
                if (current is TextBox) return true;
                current = GetSafeParent(current);
            }
            return false;
        }

        /// <summary>按会话 Id 从当前历史浮层列表项中查找视图模型。</summary>
        /// <param name="id">会话 Id。</param>
        /// <returns>匹配的列表项；未找到返回 null。</returns>
        private HistoryItemViewModel? FindHistoryItemById(string id)
        {
            return (HistoryListBox?.ItemsSource as IEnumerable<HistoryItemViewModel>)?
                .FirstOrDefault(i => i.Id == id);
        }

        /// <summary>
        /// 让指定列表项的某个具名编辑框取得焦点并全选文本。
        /// </summary>
        /// <param name="item">目标列表项。</param>
        /// <param name="editorName">模板中编辑框的 <c>x:Name</c>。</param>
        private void FocusHistoryEditor(HistoryItemViewModel item, string editorName)
        {
            // 输入框刚从 Collapsed 变为 Visible 时布局尚未完成，放到下一轮消息循环里再取元素。
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                var container = HistoryListBox?.ItemContainerGenerator.ContainerFromItem(item) as DependencyObject;
                var editor = FindNamedVisualDescendant<TextBox>(container, editorName);
                if (editor == null || editor.Visibility != Visibility.Visible) return;

                editor.Focus();
                editor.SelectAll();
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>
        /// 在可视化树中递归查找指定类型且指定 <c>Name</c> 的后代元素。
        /// <para>
        /// 与 <see cref="FindVisualDescendant{T}"/> 的区别：一个列表项模板里有多个 TextBox
        /// （标题/分组/标签编辑框），必须按名称区分，否则只能拿到第一个。
        /// </para>
        /// </summary>
        /// <param name="root">查找起点；为 null 时返回 null。</param>
        /// <param name="name">元素的 <c>x:Name</c>（在模板命名域内唯一）。</param>
        /// <typeparam name="T">要查找的元素类型。</typeparam>
        /// <returns>命中的元素；未找到返回 null。</returns>
        private static T? FindNamedVisualDescendant<T>(DependencyObject? root, string name) where T : FrameworkElement
        {
            if (root == null) return null;

            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                if (child is T match && string.Equals(match.Name, name, StringComparison.Ordinal))
                    return match;

                var found = FindNamedVisualDescendant<T>(child, name);
                if (found != null) return found;
            }
            return null;
        }

        #endregion

        /// <summary>
        /// 导出会话评测入口（由「⋯」溢出菜单项触发）。
        /// </summary>
        /// <param name="sender">菜单项，其 <c>Tag</c> 为会话 Id。</param>
        /// <param name="e">事件参数。</param>
        private void ExportHistoryItem_Click(object sender, RoutedEventArgs e)
        {
            // 放宽为 FrameworkElement：该入口改由「⋯」菜单的 MenuItem 触发，不再限制为 Button。
            if ((sender is FrameworkElement fe ? fe.Tag as string : null) is not string id)
                return;
            ExportSessionEvaluation(id);
        }

        private void HistoryListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSessionSelection) return;

            // 分组标题行只是个折叠开关，不是会话：点中后立即撤销选中，
            // 既不切换会话也不关闭历史浮层（选中高亮已由模板的 DataTrigger 屏蔽）。
            if (HistoryListBox.SelectedItem is HistoryItemViewModel { IsGroupHeader: true })
            {
                _suppressSessionSelection = true;
                try { HistoryListBox.SelectedItem = null; }
                finally { _suppressSessionSelection = false; }
                return;
            }

            if (HistoryListBox.SelectedItem is HistoryItemViewModel vm && _sessionsContainer != null)
            {
                var target = _sessionsContainer.Sessions.FirstOrDefault(s => s.Id == vm.Id);
                if (target != null && target != _activeSession)
                {
                    // 先关浮层再切换：SwitchToSession 的前半段是连续占用 UI 线程的同步代码，
                    // 关闭动作若排在它后面，点击瞬间连列表消失这个最轻的反馈都看不到，用户会以为卡死。
                    HistoryPopup.IsOpen = false;
                    SwitchToSession(target);
                    return;
                }
            }
            // 未命中可切换会话（例如点在当前会话上）时同样要关闭浮层
            HistoryPopup.IsOpen = false;
        }

        /// <summary>
        /// 历史浮层列表按下：记录候选拖拽会话，并暂缓「按下即选中」。
        /// </summary>
        /// <remarks>
        /// ListBoxItem 在按下时就会选中 → SelectionChanged 会立即切换会话并关闭浮层，
        /// 那样就来不及拖动了。因此先置 _suppressSessionSelection 暂缓，
        /// 等抬起时再按「未拖动」的单击语义收尾（见 PreviewMouseLeftButtonUp）。
        /// </remarks>
        private void HistoryListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 上一次按下若没有配对抬起（焦点被抢走等），这里复位标志，避免永久屏蔽选择。
            _suppressSessionSelection = false;
            _historyDragCandidateSessionId = null;

            DependencyObject? source = e.OriginalSource as DependencyObject;
            var vm = FindHistoryItemViewModelFromSource(source);
            if (vm == null || vm.IsGroupHeader || string.IsNullOrEmpty(vm.Id)) return;

            // 点在行内按钮或编辑框上时保持原有行为，不参与拖拽：
            // 否则会抢掉按钮点击，或在编辑框里拖选文本时误起拖。
            if (HasInteractiveHistoryChild(source)) return;

            _historyDragCandidateSessionId = vm.Id;
            _historyDragStartPoint = e.GetPosition(HistoryListBox);

            // 暂缓选中处理：真正的切换/关闭留到抬起时判断（拖动则不算点击）。
            _suppressSessionSelection = true;
        }

        /// <summary>
        /// 历史浮层列表移动：按下后位移超过系统拖动阈值即开始会话拖拽。
        /// </summary>
        private void HistoryListBox_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_historyDragCandidateSessionId == null) return;
            if (e.LeftButton != MouseButtonState.Pressed) return;

            Point current = e.GetPosition(HistoryListBox);
            if (Math.Abs(current.X - _historyDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(current.Y - _historyDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            string sessionId = _historyDragCandidateSessionId;
            _historyDragCandidateSessionId = null;

            // HistoryPopup 是 StaysOpen=False 的 Popup，OLE 拖拽期间鼠标捕获转移会让它自行关闭；
            // 拖拽期间临时保持打开，结束后恢复。
            HistoryPopup.StaysOpen = true;
            try
            {
                DragDrop.DoDragDrop(
                    HistoryListBox,
                    new DataObject(HistorySessionDragFormat, sessionId),
                    DragDropEffects.Move);
            }
            finally
            {
                HistoryPopup.StaysOpen = false;
                // 拖拽被取消（按 Esc）或投放到别处时不会再收到 DragLeave，这里兜底清掉高亮。
                SetHistoryDropHighlight(null);
                // 拖拽结束后清掉按下时被选中的项：拖动不是点击，不应留下选中高亮；
                // 同时恢复被暂缓的选中处理。
                _suppressSessionSelection = true;
                try { HistoryListBox.SelectedItem = null; }
                finally { _suppressSessionSelection = false; }
            }
        }

        /// <summary>
        /// 历史浮层列表抬起：若未进入拖拽，则按原单击语义收尾。
        /// </summary>
        private void HistoryListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            // 拖拽路径在 PreviewMouseMove 的 finally 里已清掉候选并自行处理；
            // 这里只处理「按下 → 抬起」的普通单击。
            string? sessionId = _historyDragCandidateSessionId;
            _historyDragCandidateSessionId = null;

            if (sessionId == null) return;

            _suppressSessionSelection = false;
            CompleteHistoryRowClick(sessionId);
        }

        /// <summary>
        /// 把历史浮层里的一次普通单击（未拖动）按既有语义收尾：
        /// 点的是别的会话就切换过去并关闭浮层，否则也关闭浮层。
        /// </summary>
        /// <param name="sessionId">被点击的会话 Id。</param>
        private void CompleteHistoryRowClick(string sessionId)
        {
            if (_sessionsContainer != null)
            {
                var target = _sessionsContainer.Sessions.FirstOrDefault(s => s.Id == sessionId);
                if (target != null && target != _activeSession)
                {
                    // 先关浮层再切换：SwitchToSession 前半段是连续占用 UI 线程的同步代码。
                    HistoryPopup.IsOpen = false;
                    SwitchToSession(target);
                    return;
                }
            }

            // 未命中可切换会话（例如点在当前会话上）时同样要关闭浮层。
            HistoryPopup.IsOpen = false;
        }

        /// <summary>
        /// 从事件源沿可视树向上找所属的列表项视图模型（会话行或分组标题行）。
        /// </summary>
        /// <param name="source">事件原始源，可为 null。</param>
        /// <returns>命中的视图模型；未命中返回 null。</returns>
        private static HistoryItemViewModel? FindHistoryItemViewModelFromSource(DependencyObject? source)
        {
            var current = source;
            while (current != null)
            {
                if (current is FrameworkElement fe && fe.DataContext is HistoryItemViewModel vm)
                    return vm;

                current = GetSafeParent(current);
            }
            return null;
        }

        /// <summary>
        /// 判断事件源到列表项容器之间是否存在按钮或编辑框等交互子元素
        /// （此时不应作为拖拽起点）。
        /// </summary>
        /// <param name="source">事件原始源。</param>
        /// <returns>遇到交互子元素返回 true。</returns>
        private static bool HasInteractiveHistoryChild(DependencyObject? source)
        {
            var current = source;
            while (current != null && current is not ListBoxItem)
            {
                if (current is System.Windows.Controls.Primitives.ButtonBase || current is TextBox)
                    return true;

                current = GetSafeParent(current);
            }
            return false;
        }

        /// <summary>
        /// 安全地取父元素：Visual 走可视树，非 Visual（如 Run）走逻辑树，
        /// 避免对内容元素调用 VisualTreeHelper.GetParent 时抛异常。
        /// </summary>
        /// <param name="child">子元素。</param>
        /// <returns>父元素；无父元素时返回 null。</returns>
        private static DependencyObject? GetSafeParent(DependencyObject child)
        {
            return child is System.Windows.Media.Visual
                ? System.Windows.Media.VisualTreeHelper.GetParent(child)
                : LogicalTreeHelper.GetParent(child);
        }

        /// <summary>
        /// 拖拽经过历史浮层列表：仅分组标题行（含「未分组」）是合法落点。
        /// </summary>
        private void HistoryListBox_DragOver(object sender, DragEventArgs e)
        {
            e.Handled = true;

            // 只接收本列表发出的会话拖拽，其它外部拖拽（如文件）一律不接受。
            if (e.Data == null || !e.Data.GetDataPresent(HistorySessionDragFormat))
            {
                SetHistoryDropHighlight(null);
                e.Effects = DragDropEffects.None;
                return;
            }

            var headerBorder = FindHistoryGroupHeaderBorder(e.OriginalSource as DependencyObject);
            SetHistoryDropHighlight(headerBorder);
            e.Effects = headerBorder != null ? DragDropEffects.Move : DragDropEffects.None;
        }

        /// <summary>拖拽离开历史浮层列表：清掉悬停高亮。</summary>
        private void HistoryListBox_DragLeave(object sender, DragEventArgs e)
        {
            SetHistoryDropHighlight(null);
        }

        /// <summary>
        /// 在历史浮层列表上放下拖拽的会话行：把该会话改到目标分组。
        /// </summary>
        private void HistoryListBox_Drop(object sender, DragEventArgs e)
        {
            e.Handled = true;

            var headerBorder = FindHistoryGroupHeaderBorder(e.OriginalSource as DependencyObject);
            SetHistoryDropHighlight(null);

            if (e.Data == null
                || e.Data.GetData(HistorySessionDragFormat) is not string sessionId
                || string.IsNullOrEmpty(sessionId)
                || headerBorder == null)
            {
                e.Effects = DragDropEffects.None;
                return;
            }

            var header = headerBorder.DataContext as HistoryItemViewModel;
            if (header == null || !header.IsGroupHeader)
            {
                e.Effects = DragDropEffects.None;
                return;
            }

            // GroupName 为 null 表示「未分组」；规范化、写盘与列表刷新都交给现有的 SelectSessionGroup。
            SelectSessionGroup(sessionId, header.GroupName);
            e.Effects = DragDropEffects.Move;
        }

        /// <summary>
        /// 从事件源向上找到命中行的分组标题行背景 Border；非分组标题行返回 null。
        /// </summary>
        /// <param name="source">拖拽事件的原始源。</param>
        /// <returns>分组标题行的 Border；未命中返回 null。</returns>
        private static Border? FindHistoryGroupHeaderBorder(DependencyObject? source)
        {
            var current = source;
            while (current != null && current is not ListBoxItem)
            {
                if (current is Border border
                    && border.DataContext is HistoryItemViewModel { IsGroupHeader: true })
                {
                    return border;
                }

                current = GetSafeParent(current);
            }
            return null;
        }

        /// <summary>
        /// 高亮当前拖拽悬停的目标分组标题行；传 null 表示清除高亮并恢复原背景。
        /// </summary>
        /// <param name="headerBorder">目标标题行 Border；null 表示清除。</param>
        private void SetHistoryDropHighlight(Border? headerBorder)
        {
            if (ReferenceEquals(headerBorder, _historyDropHighlightBorder)) return;

            // 先恢复上一个高亮目标的原背景：旧值可能是 XAML 里的本地值（Transparent），
            // 也可能本来就没有本地值（null 时用 ClearValue 回到未设置）。
            if (_historyDropHighlightBorder != null)
            {
                if (_historyDropHighlightOldBackground != null)
                    _historyDropHighlightBorder.SetValue(Border.BackgroundProperty, _historyDropHighlightOldBackground);
                else
                    _historyDropHighlightBorder.ClearValue(Border.BackgroundProperty);
            }

            _historyDropHighlightBorder = headerBorder;
            _historyDropHighlightOldBackground = null;

            if (headerBorder == null) return;

            object oldValue = headerBorder.ReadLocalValue(Border.BackgroundProperty);
            if (!ReferenceEquals(oldValue, DependencyProperty.UnsetValue))
                _historyDropHighlightOldBackground = oldValue;

            // 用主题资源刷（Theme.cs 里动态注册），不写死颜色，深浅主题都能适配。
            if (headerBorder.TryFindResource("HistoryItemSelectedBrush") is System.Windows.Media.Brush highlight)
                headerBorder.SetValue(Border.BackgroundProperty, highlight);
        }

        private void DeleteHistoryItem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender is System.Windows.Controls.Button btn ? btn.Tag as string : null) is not string id)
                return;

            if (_activeSession != null && _activeSession.Id == id)
            {
                DeleteCurrentSession();   // 复用既有确认+清理流程
                RefreshHistoryUI();
                return;
            }

            // 显式传 owner：确认框在历史浮层（Popup）内弹出，无 owner 时会被 Popup 窗口的关闭带走。
            var result = System.Windows.MessageBox.Show(
                Window.GetWindow(this),
                LocalizationService.Instance["chat.confirmDeleteConversation"] ?? "删除此对话？",
                LocalizationService.Instance["chat.deleteConversation"] ?? "删除对话",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);
            if (result != System.Windows.MessageBoxResult.Yes) return;

            if (_sessionsContainer != null)
            {
                var target = _sessionsContainer.Sessions.FirstOrDefault(s => s.Id == id);
                if (target != null)
                {
                    _sessionsContainer.Sessions.Remove(target);
                    TryDeleteSessionMemory(target.Id);   // 新增：清理会话记忆
                }
                // 被删会话可能是某分组最后一个成员：自动清掉因此变空的分组。
                PruneUnusedKnownGroups();
                ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
            }
            RefreshHistoryUI();
        }

        /// <summary>
        /// 创建新对话（"新对话" 按钮点击）。
        /// </summary>
        private void CreateNewChat()
        {
            try
            {
                _discardContextOnNextSend = false;
                _contextManager.ClearConversationResetNotice();
                // ── 新建对话同样不放弃后台任务：只解除页面绑定 ──
                // 与 SwitchToSession 保持一致的口径：取消是显式动作，新建会话不应连带杀任务。
                var outgoingRun = GetRunBySessionId(_activeSession?.Id);
                DetachRunFromUi(outgoingRun);

                _pendingAppendMessages.Clear();
                RefreshAppendQueuePanel();
                UpdateButtonsState();

                // 新会话会让输入框清空，故先把旧会话的草稿（文本 + 附件）存进内存缓存
                SaveActiveSessionInputDraft();

                // 把树/历史/累计统计写回旧会话，但先不落盘：
                // 下面登记新会话后会统一提交一次，避免整个容器被完整序列化并写盘两遍。
                SaveCurrentSession(persist: false);

                // 创建新会话
                _activeSession = CreateNewSessionInternal();
                if (_sessionsContainer == null)
                    _sessionsContainer = new SessionsContainer { SolutionPath = _solutionPath ?? "(unsaved)" };
                _sessionsContainer.Sessions.Add(_activeSession);
                _sessionsContainer.ActiveSessionId = _activeSession.Id;
                ResetFileChangeTrackingForConversationSwitch();

                // ── 同步当前会话上下文到内置工具服务 ──
                SyncActiveSessionToBuiltInTools();

                lock (_lock)
                {
                    // 清空并添加欢迎语
                    _messages.Clear();
                    _contextManager.Clear();
                    _messagesHtml.Clear();
                    _lastRenderedMessagesLength = 0;
                    // 上面 ResetFileChangeTrackingForConversationSwitch 已清过待处理追踪，
                    // 这里不再重复关闭 Diff 宿主/重建待处理工作区（那是有读盘开销的真实操作）。
                    ClearEditTransientState(clearPendingTracking: false);
                }

                var welcomeMsg = new ChatMessage
                {
                    Role = "assistant",
                    Content = WelcomeMessage,
                    Timestamp = DateTime.Now,
                    IsRendered = true,
                };
                lock (_lock)
                {
                    _messages.Add(welcomeMsg);
                    // 欢迎消息不加入树结构（仅 UI 展示）
                }

                // ── 重置累计 Token/费用统计（新会话从零开始）──
                _apiService?.ResetAccumulatedStats();

            // 更新下拉框
            PopulateSessionComboBox();

            // 持久化
            ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);

            // 重置搜索额度状态（新会话可能额度已恢复）
            _webSearchService?.ResetQuotaState();
            // 重置官方 Search / Fetch 的按次计费用量统计
            _webSearchService?.ResetOfficialToolStats();
            OcrService.ResetOfficialOcrStats();

            // 新会话没有草稿：输入框与附件一起清空（该方法内部会刷新附件 UI）
            ClearActiveSessionInputDraft();

            // 刷新浏览器
            RebuildMessagesHtml();
            _browserInitialized = false;
            UpdateBrowser();

            // ── 刷新余额/消耗显示，确保新会话 token 计数归零 ──
            RefreshConsumptionDisplay();

            InputTextBox.Focus();
            Logger.Info(LocalizationService.Instance["session.createNew"]);
            }
            catch (Exception ex)
            {
                Logger.Error($"CreateNewChat 异常: {ex.Message}", ex);
                StatusLabel.Text = string.Format(LocalizationService.Instance["session.createNew"] + ": {0}", ex.Message);

                // 上面已用 persist:false 把旧会话状态写回内存，异常会跳过统一的保存提交，
                // 不补偿保存这份写回结果就永远不会落盘。
                try
                {
                    if (_sessionsContainer != null)
                        ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);
                }
                catch (Exception saveEx)
                {
                    Logger.Warn($"[会话] CreateNewChat 异常后补偿保存失败: {saveEx.Message}");
                }
            }
        }

        /// <summary>
        /// 在删除当前会话后挑选接替的会话：取「最近活跃」的一个。
        /// <para>
        /// 必须与历史浮层的展示顺序一致（见 <see cref="RefreshHistoryUI"/>：
        /// 按 <c>LastActiveAt</c> 降序）。<c>Sessions</c> 本身按创建顺序追加（最旧在前），
        /// 直接取首元素会跳到最旧的会话，与用户看到的顺序相反。
        /// </para>
        /// <para><c>CreatedAt</c> 作为次序稳定的兜底，避免活跃时间相同时结果不定。</para>
        /// <para>可见性放宽到 internal 以便单元测试覆盖。</para>
        /// </summary>
        internal static ChatSession? SelectFallbackSession(IEnumerable<ChatSession>? sessions)
        {
            if (sessions == null) return null;

            return sessions
                .Where(s => s != null)
                .OrderByDescending(s => s.LastActiveAt)
                .ThenByDescending(s => s.CreatedAt)
                .FirstOrDefault();
        }

        /// <summary>
        /// 从刚加载的会话容器中解析活跃会话。
        /// 不读取控件字段，避免解决方案切换时沿用旧容器的会话。
        /// </summary>
        /// <param name="container">刚加载的会话容器。</param>
        /// <returns>匹配 ActiveSessionId 或最近活跃的会话；无会话时返回 null。</returns>
        internal static ChatSession? ResolveActiveSession(SessionsContainer? container)
        {
            if (container?.Sessions == null || container.Sessions.Count == 0)
                return null;

            if (!string.IsNullOrEmpty(container.ActiveSessionId))
            {
                var active = container.Sessions.FirstOrDefault(
                    session => session.Id == container.ActiveSessionId);
                if (active != null)
                    return active;
            }

            return SelectFallbackSession(container.Sessions);
        }

        /// <summary>
        /// 确保活跃会话已被当前容器跟踪，防止零会话容器覆盖已有历史文件。
        /// </summary>
        /// <param name="container">当前会话容器。</param>
        /// <param name="session">当前活跃会话。</param>
        /// <returns>本次是否补登记了会话。</returns>
        internal static bool EnsureSessionTracked(SessionsContainer container, ChatSession session)
        {
            if (container.Sessions.Any(existing => existing.Id == session.Id))
                return false;

            container.Sessions.Add(session);
            return true;
        }

        /// <summary>
        /// 删除当前会话。
        /// </summary>
        private void DeleteCurrentSession()
        {
            try
            {
                if (_sessionsContainer == null || _activeSession == null) return;
                if (_sessionsContainer.Sessions.Count <= 1)
                {
                    // 最后一个会话不能删除，清空即可
                    ClearCurrentSessionMessages();
                    return;
                }

                lock (_lock)
                {
                    if (_isGenerating)
                    {
                        CancelStreaming();
                        _isGenerating = false;
                    }
                }

                _pendingAppendMessages.Clear();
                RefreshAppendQueuePanel();
                UpdateButtonsState();

                string deletedTitle = _activeSession.Title;
                string deletedSessionId = _activeSession.Id;
                _sessionsContainer.Sessions.Remove(_activeSession);
                // 被删会话可能是某分组最后一个成员：自动清掉因此变空的分组。
                PruneUnusedKnownGroups();
                TryDeleteSessionMemory(deletedSessionId);
                // 会话已删除，对应内存草稿一并丢弃，避免字典里留下访问不到的孤儿条目
                DiscardSessionInputDraft(deletedSessionId);

                // 切换到「最近活跃」的会话，而非列表中的第一个。
                // _sessionsContainer.Sessions 是按创建顺序追加的（最旧在前），
                // 而历史浮层按 LastActiveAt 降序展示 —— 若此处取 FirstOrDefault()，
                // 删除当前会话后会跳到**最旧**的会话，与用户在列表中看到的顺序相反。
                _activeSession = SelectFallbackSession(_sessionsContainer.Sessions);

                // 被删的是最后一个会话时，容器会变空；而 ChatPersistenceService.TryBuildDirtyFiles
                // 对空容器直接拒绝保存（防止加载未完成时用空索引覆盖磁盘数据），
                // 这次删除就会静默丢失（重启后被删会话又回来），关闭 VS 时的兜底保存也因
                // _activeSession == null 变成空操作。按 CleanupUnusedEmptySessions 的既有惯例
                // 补建一个空会话，保证容器永不为空，删除结果才能真正落盘。
                bool createdEmptyFallback = false;
                if (_activeSession == null)
                {
                    _activeSession = CreateNewSessionInternal();
                    _sessionsContainer.Sessions.Add(_activeSession);
                    createdEmptyFallback = true;
                }

                _sessionsContainer.ActiveSessionId = _activeSession?.Id;

                ResetActiveAgentToAsk();
                ResetFileChangeTrackingForConversationSwitch();
                SyncActiveSessionToBuiltInTools();

                lock (_lock)
                {
                    // 加载新会话消息
                    _messages.Clear();
                    _contextManager.Clear();
                    _messagesHtml.Clear();
                    _lastRenderedMessagesLength = 0;
                    ClearEditTransientState();
                }

                // 补建的空会话没有任何历史文件，跳过按需加载与快照恢复（其 _tree 已由
                // CreateNewSessionInternal 初始化为空树，不会残留被删会话的树）。
                if (_activeSession != null && !createdEmptyFallback)
                {
                    // ── 按需加载：回退到的会话同样是壳对象，先读取它的会话文件 ──
                    ChatPersistenceService.LoadSessionInto(_solutionPath, _activeSession);

                    // ── 统一快照：新格式优先，旧格式惰性迁移 ──
                    var fallbackSnapshot = _activeSession.History ?? _activeSession.UpgradeLegacyHistory();

                    // ── 从快照中的树数据恢复树状结构（UI 展示用）──
                    if (!string.IsNullOrWhiteSpace(fallbackSnapshot?.TreeDataJson))
                    {
                        try
                        {
                            var treeData = System.Text.Json.JsonSerializer.Deserialize<TreePersistenceData>(
                                fallbackSnapshot!.TreeDataJson,
                                new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
                            if (treeData != null)
                            {
                                _tree = ConversationTree.Deserialize(treeData);
                                SyncMessagesFromTree();
                                Logger.Info($"[Tree] DeleteCurrentSession: 从 TreeData 恢复 (节点数: {treeData.Nodes.Count})");
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"[Tree] DeleteCurrentSession TreeData 反序列化失败: {ex.Message}");
                        }
                    }
                    else
                    {
                        // 接替会话没有树数据时必须显式置空，否则会残留已删除会话的树
                        _tree = null;
                    }

                    // ── 从同一快照恢复完整上下文 ──
                    if (fallbackSnapshot is { Entries.Count: > 0 })
                    {
                        try
                        {
                            _contextManager.Restore(fallbackSnapshot);
                            Logger.Info($"[Context] DeleteCurrentSession 从快照恢复上下文成功 ({fallbackSnapshot.Entries.Count} 条条目)");

                            if (_contextManager.TurnCount == 0 && _tree != null)
                                RebuildContextFromTree();
                        }
                        catch (Exception ex)
                        {
                            Logger.Error($"[Context] DeleteCurrentSession 从快照恢复上下文失败，回退到树重建: {ex.Message}", ex);
                            RebuildContextFromTree();
                        }
                    }
                    else
                    {
                        RebuildContextFromTree();
                    }
                }

                // ── 若无对话消息（空会话），补上欢迎语 ──
                if (_messages.Count == 0)
                {
                    var welcomeMsg = new ChatMessage
                    {
                        Role = "assistant",
                        Content = WelcomeMessage,
                        Timestamp = DateTime.Now,
                        IsRendered = true,
                    };
                    _messages.Add(welcomeMsg);
                }

                // 更新下拉框并持久化
                PopulateSessionComboBox();

                // ── 按接替会话重算按钮状态 ──
                // 删除前那次 UpdateButtonsState 的判据还是被删掉的会话；接替会话若正在后台运行，
                // 停止按钮会被判成 Collapsed。此处 _activeSession 已切换到接替会话，必须重算一次。
                UpdateButtonsState();

                // 接替会话可能存有未发送的草稿，切换后一并恢复
                RestoreSessionInputDraft(_activeSession?.Id);
                ChatPersistenceService.SaveSessionsInBackground(_solutionPath, _sessionsContainer);

                // 刷新浏览器
                RebuildMessagesHtml();
                _browserInitialized = false;
                UpdateBrowser();

                Logger.Info($"已删除会话: {deletedTitle}");
            }
            catch (Exception ex)
            {
                Logger.Error($"DeleteCurrentSession 异常: {ex.Message}", ex);
                    StatusLabel.Text = LocalizationService.Instance.Format("status.sessionDeleteFailed", ex.Message);
            }
        }

        /// <summary>
        /// 清空当前会话的消息（保留会话本身）。
        /// </summary>
        private void ClearCurrentSessionMessages()
        {
            try
            {
                _discardContextOnNextSend = false;
                _contextManager.ClearConversationResetNotice();
                ResetConversationElapsedTimer();
                _pendingAppendMessages.Clear();
                RefreshAppendQueuePanel();
                // ── 重置累计 Token / 费用计数器 ──
                _apiService?.ResetAccumulatedStats();
                // 官方 Search / Fetch 调用次数同属本会话累计，清空消息时一并归零
                _webSearchService?.ResetOfficialToolStats();
                OcrService.ResetOfficialOcrStats();

                // ── 聊天区即将重建：清空审批显示队列，移除残留审批卡片 ──
                ResetApprovalQueue();

                ResetActiveAgentToAsk();
                ResetFileChangeTrackingForConversationSwitch();
                _builtInToolService?.ResetConversationState();
                ResetSyncedBranchKey();

                // ── 重置树 ──
                _tree = new ConversationTree();
                Logger.Info("[Tree] 清空会话 → ConversationTree 已重置");

                lock (_lock)
                {
                    _messages.Clear();
                    _contextManager.Clear();
                    _messagesHtml.Clear();
                    _lastRenderedMessagesLength = 0;
                    ClearEditTransientState();
                }

                if (_activeSession != null)
                {
                    _activeSession.ApiHistory.Clear();
                    _activeSession.TreeDataJson = null;
                    // 用户显式命名过的会话保留名称：清空对话只清内容，
                    // 抹掉名称与 issue #151「用自定义名称区分会话」的诉求相冲突；
                    // 未命名的会话仍重置为空标题，展示层回退为本地化「新对话」。
                    if (!_activeSession.IsUserRenamed)
                        _activeSession.Title = string.Empty;
                }

                // 文件改动列表随会话清空：丢弃上一会话残留的待处理追踪
                EditorDiffMarkerService.Instance.ClearPendingTracking();
                RefreshChangeSummary();

                var welcomeMsg = new ChatMessage
                {
                    Role = "assistant",
                    Content = WelcomeMessage,
                    Timestamp = DateTime.Now,
                    IsRendered = true,
                };
                lock (_lock)
                {
                    _messages.Add(welcomeMsg);
                }

                PopulateSessionComboBox();
                SaveCurrentSession();

                // 清空附件列表
                ClearAttachedFiles();

                RebuildMessagesHtml();
                _browserInitialized = false;
                UpdateBrowser();
                Logger.Info(LocalizationService.Instance["session.clearConfirm"]);
            }
            catch (Exception ex)
            {
                Logger.Error($"ClearCurrentSessionMessages 异常: {ex.Message}", ex);
                StatusLabel.Text = LocalizationService.Instance.Format("status.messageSaveFailed", ex.Message);
            }
        }

        #endregion
    }
}
