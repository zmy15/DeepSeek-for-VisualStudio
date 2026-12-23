using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// 对话持久化服务 — 按项目保存/加载多轮对话会话。
    /// 文件存储在 %LocalAppData%\DeepSeekVS\conversations\ 下，
    /// 以解决方案路径的哈希值作为文件名，每个文件包含该项目的所有会话。
    /// </summary>
    internal static class ChatPersistenceService
    {
        private static readonly string BaseDir = StoragePaths.ConversationsDirectory;

        /// <summary>
        /// 会话文件的序列化选项（读写共用）。
        /// <para>
        /// 刻意不启用 <c>WriteIndented</c>：会话文件是纯存储用途，不需要人工阅读；
        /// 缩进会让每行多出大量空格，明显增大文件体积并拖慢序列化。
        /// 而保存动作发生在会话切换/新建等 UI 线程路径上，这部分开销会直接表现为界面卡顿。
        /// JSON 的空白对反序列化没有影响，因此该选项同时用于读写是安全的。
        /// </para>
        /// </summary>
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            // 会话文件是本地存储，不是 HTML 输出。保留中文原文，避免每个中文字符
            // 被展开成 6 个字符的 \uXXXX，显著放大文件并拖慢加载。
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        /// <summary>
        /// 写盘专用序列化选项：在读取选项基础上裁掉 ChatSession 上已废弃的旧字段
        /// （apiHistory / compressedSummaries / treeDataJson）。旧字段只保留读取兼容，
        /// 新保存不再写出，避免同一份历史重复占盘。
        /// </summary>
        private static readonly JsonSerializerOptions WriteJsonOptions = CreateWriteJsonOptions();

        /// <summary>
        /// 构造写盘专用选项：复制读取选项的策略，再用类型信息修饰器移除旧字段。
        /// </summary>
        private static JsonSerializerOptions CreateWriteJsonOptions()
        {
            var options = new JsonSerializerOptions(JsonOptions)
            {
                TypeInfoResolver = new DefaultJsonTypeInfoResolver
                {
                    Modifiers = { RemoveLegacyChatSessionProperties, RemoveHistoryTreeDataJsonProperty },
                },
            };
            return options;
        }

        /// <summary>
        /// 从 <see cref="ChatSession"/> 的序列化元数据中移除三个已废弃的旧字段。
        /// <para>
        /// 只限定 ChatSession：新快照 <see cref="SessionHistorySnapshot"/> 里同名的
        /// compressedSummaries / treeDataJson 是新格式的唯一载体，必须照常写出。
        /// </para>
        /// </summary>
        private static void RemoveLegacyChatSessionProperties(JsonTypeInfo typeInfo)
        {
            if (typeInfo.Type != typeof(ChatSession)) return;

            var properties = typeInfo.Properties;
            for (int i = properties.Count - 1; i >= 0; i--)
            {
                string name = properties[i].Name;
                if (string.Equals(name, "apiHistory", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "compressedSummaries", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "treeDataJson", StringComparison.OrdinalIgnoreCase))
                {
                    properties.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// 从 <see cref="SessionHistorySnapshot"/> 的写盘元数据中移除 <c>treeDataJson</c> 字段：
        /// 界面显示消息树改由独立 UI 文件承载，主文件不再写出。
        /// <para>
        /// 读取仍用 <see cref="JsonOptions"/>（不剔除），旧合体格式文件因此仍可正常读取。
        /// </para>
        /// </summary>
        private static void RemoveHistoryTreeDataJsonProperty(JsonTypeInfo typeInfo)
        {
            if (typeInfo.Type != typeof(SessionHistorySnapshot)) return;

            var properties = typeInfo.Properties;
            for (int i = properties.Count - 1; i >= 0; i--)
            {
                if (string.Equals(properties[i].Name, "treeDataJson", StringComparison.OrdinalIgnoreCase))
                    properties.RemoveAt(i);
            }
        }

        /// <summary>JSON 文件统一使用 UTF-8 无 BOM，确保标准 JSON 工具可直接解析。</summary>
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        #region 后台写盘通道

        /// <summary>保护待写队列的同步锁。</summary>
        private static readonly object _pendingWriteLock = new();

        /// <summary>
        /// 待写队列：存储文件路径 → 已序列化的 JSON 内容。
        /// 同一文件只保留最新一份，用覆盖代替排队从而实现连续提交的合并。
        /// </summary>
        private static readonly Dictionary<string, string> _pendingWrites = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>后台写盘合并窗口：等短时间内的连续保存请求稳定后再一次落盘。</summary>
        private static readonly TimeSpan BackgroundWriteDebounce = TimeSpan.FromMilliseconds(700);

        /// <summary>每当待写内容变化时递增，用于重置后台写盘合并窗口。</summary>
        private static int _writeGeneration;

        /// <summary>后台写盘循环是否在运行，防止并发拉起多个循环。</summary>
        private static bool _writeLoopRunning;

        #endregion

        /// <summary>
        /// 根据解决方案路径计算持久化文件路径。
        /// 使用 SHA256 哈希（取前16位）避免路径中的非法字符。
        /// </summary>
        public static string GetStoragePath(string? solutionPath)
        {
            Directory.CreateDirectory(BaseDir);
            return StoragePaths.ProjectFilePath(BaseDir, solutionPath);
        }

        /// <summary>
        /// 由主文件路径派生对应的 UI 文件路径（<c>&lt;hash&gt;.json</c> → <c>&lt;hash&gt;.ui.json</c>）。
        /// </summary>
        /// <param name="solutionPath">解决方案路径（与主文件同目录、同哈希规则）。</param>
        /// <returns>UI 文件的绝对路径。</returns>
        internal static string GetUiStoragePath(string? solutionPath)
        {
            string mainPath = GetStoragePath(solutionPath);
            return Path.ChangeExtension(mainPath, ".ui.json");
        }

        /// <summary>
        /// 从会话集合中提取界面树写入 UI 容器。
        /// </summary>
        /// <param name="sessions">待持久化的会话集合。</param>
        /// <returns>UI 文件内容；无任何 treeDataJson 时返回 null，表示无界面树数据。</returns>
        private static UiContainer? BuildUiContainer(IEnumerable<ChatSession>? sessions)
        {
            if (sessions == null) return null;

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var session in sessions)
            {
                if (session == null || string.IsNullOrEmpty(session.Id)) continue;

                // EffectiveTreeDataJson 同时兼容新快照字段与旧 ChatSession.TreeDataJson。
                string? treeJson = session.EffectiveTreeDataJson;
                if (string.IsNullOrWhiteSpace(treeJson)) continue;

                map[session.Id] = treeJson!;
            }

            return map.Count == 0 ? null : new UiContainer { Sessions = map };
        }

        /// <summary>
        /// 把 UI 文件中的 treeDataJson 按会话 Id 回填到已加载的会话；
        /// UI 文件不存在或缺失该会话条目时，保持主文件内旧字段值（合体格式兼容）。
        /// </summary>
        /// <param name="uiPath">UI 文件路径。</param>
        /// <param name="sessions">已从主文件加载的会话集合。</param>
        private static void MergeUiData(string uiPath, List<ChatSession>? sessions)
        {
            if (sessions == null || sessions.Count == 0) return;
            if (!File.Exists(uiPath)) return;

            try
            {
                string json = File.ReadAllText(uiPath, Encoding.UTF8);
                var ui = JsonSerializer.Deserialize<UiContainer>(json, JsonOptions);
                if (ui?.Sessions == null || ui.Sessions.Count == 0) return;

                int merged = 0;
                foreach (var session in sessions)
                {
                    if (session == null || string.IsNullOrEmpty(session.Id)) continue;
                    if (!ui.Sessions.TryGetValue(session.Id, out string? treeJson)) continue;
                    if (string.IsNullOrWhiteSpace(treeJson)) continue;

                    if (session.History != null)
                    {
                        session.History.TreeDataJson = treeJson;
                    }
                    else
                    {
                        // 旧格式会话（History 尚未惰性迁移）：回填到旧字段，
                        // 保持 EffectiveTreeDataJson 与 UpgradeLegacyHistory 语义不变。
                        session.TreeDataJson = treeJson;
                    }
                    merged++;
                }

                if (merged > 0)
                    Logger.Info($"[会话] 已从 UI 文件合并 {merged} 个会话的界面树 ← {Path.GetFileName(uiPath)}");
            }
            catch (Exception ex)
            {
                // UI 文件损坏或不可读时保持主文件内旧 treeDataJson（若有），不阻断会话加载
                Logger.Warn($"[会话] 读取 UI 文件失败，回退主文件内的 treeDataJson: {ex.Message}");
            }
        }

        #region Public Methods - Session Level

        /// <summary>
        /// 加载指定解决方案的所有会话。如果文件不存在或为空，返回空容器。
        /// 自动兼容旧版单对话格式（自动迁移到多会话格式）。
        /// </summary>
        public static SessionsContainer LoadSessions(string? solutionPath)
        {
            var filePath = GetStoragePath(solutionPath);
            bool isUnsaved = string.IsNullOrWhiteSpace(solutionPath);

            try
            {
                if (!File.Exists(filePath))
                {
                    Logger.Info($"会话文件不存在，创建空容器: {Path.GetFileName(filePath)}");
                    return new SessionsContainer { SolutionPath = solutionPath ?? "(unsaved)" };
                }

                var json = File.ReadAllText(filePath, Encoding.UTF8);

                var container = JsonSerializer.Deserialize<SessionsContainer>(json, JsonOptions);
                if (container != null)
                {
                    container.SolutionPath = solutionPath ?? "(unsaved)";

                    // ── 界面消息树独立 UI 文件：先回填到会话对象，再执行空会话清理 ──
                    //     清理判定 IsUnusedEmptySession 依赖此时已填充的 TreeDataJson，顺序不可颠倒。
                    MergeUiData(GetUiStoragePath(solutionPath), container.Sessions);

                    // ── 清理 _unsaved.json 中从未使用过的冗余空会话 ──
                    int originalCount = container.Sessions.Count;
                    if (isUnsaved && originalCount > 1)
                    {
                        container.Sessions = container.Sessions
                            .Where(s => !IsUnusedEmptySession(s))
                            .ToList();

                        if (container.Sessions.Count == 0)
                        {
                            container.Sessions.Add(new ChatSession
                            {
                                Id = Guid.NewGuid().ToString("N"),
                                // 标题留空，展示层回退为本地化文案；避免把语言写进持久化数据
                                Title = string.Empty,
                                CreatedAt = DateTime.Now,
                                LastActiveAt = DateTime.Now,
                            });
                        }

                        if (container.Sessions.All(s => s.Id != container.ActiveSessionId))
                        {
                            container.ActiveSessionId = container.Sessions[0].Id;
                        }

                        int removed = originalCount - container.Sessions.Count;
                        if (removed > 0)
                            Logger.Info($"[清理] 已移除 {removed} 个冗余空会话 ← {Path.GetFileName(filePath)}");
                    }

                    MigrateLegacyDefaultTitles(container);
                    Logger.Info($"已加载 {container.Sessions.Count} 个会话 ← {Path.GetFileName(filePath)}");
                    return container;
                }

                return new SessionsContainer { SolutionPath = solutionPath ?? "(unsaved)" };
            }
            catch (Exception ex)
            {
                Logger.Error($"加载会话失败: {Path.GetFileName(filePath)}", ex);
                return new SessionsContainer { SolutionPath = solutionPath ?? "(unsaved)" };
            }
        }

        /// <summary>
        /// 保存所有会话到文件（同步）。
        /// <para>
        /// 保留同步语义：退出兜底与单元测试都依赖「方法返回后立刻能从磁盘读到最新内容」。
        /// 界面交互路径请改用 <see cref="SaveSessionsInBackground"/>，避免磁盘 IO 占用 UI 线程。
        /// </para>
        /// </summary>
        public static void SaveSessions(string? solutionPath, SessionsContainer container)
        {
            if (container == null) return;

            var filePath = GetStoragePath(solutionPath);
            container.LastSaved = DateTime.Now;
            container.SolutionPath = solutionPath ?? "(unsaved)";

            if (!TrySerializeContainer(container, filePath, out string json))
                return;

            WriteJsonAtomically(filePath, json);

            // ── UI 文件（界面显示消息树）独立落盘：主文件已通过 WriteJsonOptions 剔除 treeDataJson ──
            if (TrySerializeUiContainer(container, out string uiJson))
                WriteJsonAtomically(GetUiStoragePath(solutionPath), uiJson);
        }

        /// <summary>
        /// 保存所有会话到文件（后台写盘）。
        /// <para>
        /// 与 <see cref="SaveSessions"/> 的唯一区别是文件 IO 不在调用线程执行：
        /// 会话新建/切换等交互路径都在 UI 线程同步运行，直接写盘会让界面随历史规模变长而卡顿。
        /// </para>
        /// <para>
        /// 序列化仍留在调用线程完成，这是刻意的取舍：<c>SessionsContainer</c> 没有锁，
        /// 放到后台序列化会与 UI 线程的增删会话产生竞态；而序列化是纯内存操作，
        /// 真正昂贵的是文件写入与 <c>File.Replace</c>。
        /// </para>
        /// <para>
        /// 合并策略：同一存储文件只保留最新一份待写内容。连续提交时旧内容被覆盖丢弃 ——
        /// 后一次提交已包含前一次的全部状态，因此不会丢数据。
        /// </para>
        /// </summary>
        /// <param name="solutionPath">解决方案路径，决定存储文件位置。</param>
        /// <param name="container">待保存的会话容器；为 null 时直接返回。</param>
        public static void SaveSessionsInBackground(string? solutionPath, SessionsContainer container)
        {
            if (container == null) return;

            var filePath = GetStoragePath(solutionPath);
            container.LastSaved = DateTime.Now;
            container.SolutionPath = solutionPath ?? "(unsaved)";

            if (!TrySerializeContainer(container, filePath, out string json))
                return;

            // ── UI 文件（界面显示消息树）也走同一后台队列 ──
            //     队列以文件路径为键，按文件合并 + 统一 debounce；FlushBackgroundWrites 会一并刷写。
            bool hasUiJson = TrySerializeUiContainer(container, out string uiJson);
            string uiPath = GetUiStoragePath(solutionPath);

            bool needStartLoop;
            lock (_pendingWriteLock)
            {
                // 覆盖旧值即为合并：同一文件只有最后一个状态有意义
                _pendingWrites[filePath] = json;
                if (hasUiJson)
                    _pendingWrites[uiPath] = uiJson;
                _writeGeneration++;
                needStartLoop = !_writeLoopRunning;
                if (needStartLoop)
                    _writeLoopRunning = true;
            }

            if (needStartLoop)
            {
                // 循环在队列排空后自行退出，下一次提交再重新拉起
                _ = Task.Run(ProcessPendingWritesAsync);
            }
        }

        /// <summary>
        /// 同步冲刷所有挂起的后台写盘请求（释放/退出路径兜底）。
        /// <para>
        /// 后台通道是「提交即返回」，若进程此时退出就会丢掉最后一次保存，
        /// 因此释放路径必须调用本方法并等待写盘完成。
        /// </para>
        /// </summary>
        public static void FlushBackgroundWrites()
        {
            while (true)
            {
                KeyValuePair<string, string> next;
                lock (_pendingWriteLock)
                {
                    _writeGeneration++;
                    if (_pendingWrites.Count == 0)
                        return;

                    next = _pendingWrites.First();
                    _pendingWrites.Remove(next.Key);
                }

                WriteJsonAtomically(next.Key, next.Value);
            }
        }

        /// <summary>
        /// 后台写盘循环：逐条取出待写内容落盘，队列排空后退出。
        /// </summary>
        private static async Task ProcessPendingWritesAsync()
        {
            // 先让出一次，确保调用方的 UI 线程能立刻返回，
            // 不被本循环的启动与首次写盘抢占。
            await Task.Yield();
            int observedGeneration;
            lock (_pendingWriteLock)
            {
                observedGeneration = _writeGeneration;
            }

            while (true)
            {
                await Task.Delay(BackgroundWriteDebounce).ConfigureAwait(false);

                List<KeyValuePair<string, string>> batch;
                lock (_pendingWriteLock)
                {
                    // 合并窗口内又有新提交：从最后一次提交重新计时。
                    if (_writeGeneration != observedGeneration)
                    {
                        observedGeneration = _writeGeneration;
                        continue;
                    }

                    if (_pendingWrites.Count == 0)
                    {
                        _writeLoopRunning = false;
                        return;
                    }

                    batch = _pendingWrites.ToList();
                    _pendingWrites.Clear();
                }

                // WriteJsonAtomically 自行兜住异常，这里无需再包 try：
                // 后台循环里逃逸的异常会终结进程。
                foreach (var pending in batch)
                    WriteJsonAtomically(pending.Key, pending.Value);
            }
        }

        /// <summary>
        /// 校验容器并序列化为 JSON。
        /// </summary>
        /// <param name="container">待保存的会话容器。</param>
        /// <param name="filePath">存储文件路径，仅用于日志与错误提示。</param>
        /// <param name="json">序列化结果；返回 false 时为空字符串。</param>
        /// <returns>序列化是否成功。</returns>
        private static bool TrySerializeContainer(SessionsContainer container, string filePath, out string json)
        {
            json = string.Empty;

            // 空容器通常是「加载失败后沿用了旧活跃会话」等状态错误。
            // 绝不能用它覆盖已有历史文件；正常保存前必须先把活跃会话登记进容器。
            if (container.Sessions == null || container.Sessions.Count == 0)
            {
                Logger.Warn($"[会话] 拒绝保存空会话容器，避免覆盖历史: {Path.GetFileName(filePath)}");
                return false;
            }

            try
            {
                // 写盘用 WriteJsonOptions：屏蔽 ChatSession 的已废弃旧字段；
                // 读盘（LoadSessions）仍用 JsonOptions，保证旧文件兼容读取。
                json = JsonSerializer.Serialize(container, WriteJsonOptions);
                Logger.Debug($"[会话] 已序列化 {container.Sessions.Count} 个会话，{json.Length:N0} 字符");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error($"[会话] 序列化失败: {Path.GetFileName(filePath)}", ex);
                return false;
            }
        }

        /// <summary>
        /// 序列化 UI 文件内容（界面消息树）。无任何界面树时写出空容器，
        /// 以覆盖可能残留的旧 UI 文件，避免已删除会话的界面树被重新读回。
        /// </summary>
        /// <param name="container">待保存的会话容器。</param>
        /// <param name="uiJson">序列化结果；失败时为空字符串。</param>
        /// <returns>序列化是否成功。</returns>
        private static bool TrySerializeUiContainer(SessionsContainer container, out string uiJson)
        {
            uiJson = string.Empty;
            try
            {
                var ui = BuildUiContainer(container.Sessions) ?? new UiContainer();
                uiJson = JsonSerializer.Serialize(ui, WriteJsonOptions);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error($"[会话] UI 文件序列化失败: {ex.Message}", ex);
                return false;
            }
        }

        /// <summary>
        /// 原子写：先写同目录临时文件，再替换正式文件。
        /// <para>
        /// 直接在目标文件上覆盖写，一旦进程在写盘途中被强杀就会留下半截 JSON，
        /// 下次加载会整体失败，用户视角是「历史全丢」。
        /// </para>
        /// </summary>
        /// <param name="filePath">正式存储文件路径。</param>
        /// <param name="json">已序列化的完整内容。</param>
        /// <returns>写盘是否成功。异常在本方法内兜住，不向调用方抛出。</returns>
        private static bool WriteJsonAtomically(string filePath, string json)
        {
            try
            {
                string tempPath = filePath + ".tmp";
                File.WriteAllText(tempPath, json, Utf8NoBom);

                if (File.Exists(filePath))
                {
                    File.Replace(tempPath, filePath, null);
                }
                else
                {
                    File.Move(tempPath, filePath);
                }

                Logger.Info($"会话已保存 → {Path.GetFileName(filePath)} ({json.Length:N0} 字符)");
                return true;
            }
            catch (Exception ex)
            {
                // 失败时清理残留临时文件，避免下次误判为有效数据
                try
                {
                    string tempPath = filePath + ".tmp";
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception)
                {
                    // 清理失败不影响主流程的错误上报
                }

                Logger.Error(LocalizationService.Instance["session.saveFailed"], ex);
                return false;
            }
        }

        /// <summary>
        /// 删除指定会话文件（整个项目的所有会话）。
        /// </summary>
        public static void DeleteAllSessions(string? solutionPath)
        {
            var filePath = GetStoragePath(solutionPath);
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                    Logger.Info($"会话文件已删除: {Path.GetFileName(filePath)}");
                }

                // 同步删除对应的 UI 文件（界面显示消息树），保持双文件成对清理。
                var uiPath = GetUiStoragePath(solutionPath);
                if (File.Exists(uiPath))
                {
                    File.Delete(uiPath);
                    Logger.Info($"会话 UI 文件已删除: {Path.GetFileName(uiPath)}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error(LocalizationService.Instance["session.deleteFailed"], ex);
            }
        }

        /// <summary>
        /// 迁移历史数据：旧版本把本地化的「新对话」文案直接写进 <see cref="ChatSession.Title"/>，
        /// 导致标题与语言强绑定。此处把任何语言的该文案还原为空标题。
        /// <para>
        /// 为什么必须迁移：旧数据在中文下存为「新对话」、英文下存为「New Conversation」，
        /// 而判定逻辑比较的是当前语言 —— 若不还原，切成另一语言后
        /// AI 标题生成会被误判为「标题已被用户改写」而跳过，空会话也不再被清理。
        /// </para>
        /// <para>可见性放宽到 internal 以便单元测试直接覆盖迁移规则（避免写真实用户数据目录）。</para>
        /// </summary>
        internal static void MigrateLegacyDefaultTitles(SessionsContainer container)
        {
            if (container?.Sessions == null) return;

            var legacyDefaults = GetLegacyDefaultTitleValues();
            if (legacyDefaults.Count == 0) return;

            int migrated = 0;
            foreach (var session in container.Sessions)
            {
                if (session == null || string.IsNullOrWhiteSpace(session.Title)) continue;

                // 用户手动命名过的会话跳过：改名后的文本可能就是「新对话」/「New Conversation」，
                // 只按文本判等会把用户的自定义名称误判成旧版默认标题并抹掉（issue #151）。
                if (session.IsUserRenamed) continue;

                // 仅当标题恰为某语言的「新对话」时才还原，用户自定义标题不受影响
                if (!legacyDefaults.Contains(session.Title.Trim())) continue;

                session.Title = string.Empty;
                migrated++;
            }

            if (migrated > 0)
                Logger.Info($"[清理] 已将 {migrated} 个旧版默认标题迁移为空标题（与语言解耦）");
        }

        /// <summary>缓存的所有语言「新对话」文案，用于识别旧版写入的默认标题。</summary>
        private static HashSet<string>? _legacyDefaultTitles;

        /// <summary>
        /// 读取指定语言的 locale JSON 原始文本。
        /// <para>
        /// 依次尝试多个根目录，不能只依赖 <c>Assembly.Location</c>：
        /// 测试宿主与部分插件加载场景会把程序集影子复制到临时目录，
        /// 此时程序集同级并不存在 Resources\Locales，会导致读取静默失败。
        /// </para>
        /// </summary>
        private static string? LoadLocaleJson(string languageCode)
        {
            foreach (var root in EnumerateCandidateRoots())
            {
                try
                {
                    var candidate = Path.Combine(root, "Resources", "Locales", languageCode + ".json");
                    if (File.Exists(candidate))
                        return File.ReadAllText(candidate, Encoding.UTF8);
                }
                catch (Exception)
                {
                    // 路径过长/无权限等，继续尝试下一个根目录
                }
            }

            return null;
        }

        /// <summary>按优先级枚举可能包含 Resources\Locales 的根目录。</summary>
        private static IEnumerable<string> EnumerateCandidateRoots()
        {
            string? asmDir = null;
            try { asmDir = Path.GetDirectoryName(typeof(ChatPersistenceService).Assembly.Location); }
            catch (Exception) { }

            if (!string.IsNullOrEmpty(asmDir))
            {
                yield return asmDir;

                // 从程序集目录逐级向上找（覆盖 bin\Debug\net472 → 扩展根目录等布局）
                var dir = new DirectoryInfo(asmDir);
                for (int i = 0; i < 6 && dir?.Parent != null; i++)
                {
                    dir = dir.Parent;
                    yield return dir.FullName;
                }
            }

            // 当前工作目录（VS 宿主下通常就是扩展部署目录）
            string? cwd = null;
            try { cwd = Directory.GetCurrentDirectory(); }
            catch (Exception) { }
            if (!string.IsNullOrEmpty(cwd)) yield return cwd;

            // 扩展安装目录：VS 会把扩展部署到固定位置，作为最后兜底
            // 注：结果先收集到局部变量再 yield，因为 yield return 不能出现在带 catch 的 try 内
            foreach (var dir in FindInstalledExtensionDirs())
            {
                yield return dir;
            }
        }

        /// <summary>
        /// 在 VS 扩展安装目录下查找本扩展的部署位置。
        /// 枚举失败时返回空集合（不影响其他候选根目录）。
        /// </summary>
        private static IReadOnlyList<string> FindInstalledExtensionDirs()
        {
            var results = new List<string>();

            try
            {
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(localAppData)) return results;

                var extensionsRoot = Path.Combine(localAppData, "Microsoft", "VisualStudio");
                if (!Directory.Exists(extensionsRoot)) return results;

                foreach (var dll in Directory.EnumerateFiles(
                    extensionsRoot, "DeepSeek_v4_for_VisualStudio.dll", SearchOption.AllDirectories))
                {
                    var d = Path.GetDirectoryName(dll);
                    if (!string.IsNullOrEmpty(d)) results.Add(d);
                }
            }
            catch (Exception)
            {
                // 枚举失败不影响其他候选路径
            }

            return results;
        }

        /// <summary>
        /// 读取全部受支持语言中 <c>session.new</c> 的取值。
        /// 直接解析语言 JSON（而非走 LocalizationService），因为后者只持有当前语言的文案，
        /// 无法识别「在另一种语言下创建」的历史标题。
        /// </summary>
        private static HashSet<string> GetLegacyDefaultTitleValues()
        {
            if (_legacyDefaultTitles != null) return _legacyDefaultTitles;

            var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var lang in LocalizationService.SupportedLanguages)
            {
                try
                {
                    string? json = LoadLocaleJson(lang.Code);
                    if (string.IsNullOrWhiteSpace(json)) continue;

                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("session.new", out var el)
                        && el.ValueKind == JsonValueKind.String)
                    {
                        string? v = el.GetString();
                        if (!string.IsNullOrWhiteSpace(v)) values.Add(v.Trim());
                    }
                }
                catch (Exception ex)
                {
                    Logger.Debug($"[清理] 读取 {lang.Code} 的 session.new 失败: {ex.Message}");
                }
            }

            _legacyDefaultTitles = values;
            return values;
        }

        /// <summary>
        /// 判断会话是否为「从未使用过的空会话」，用于清理冗余条目。
        /// 判据只看「标题是否为空」这一与语言无关的事实（可见性放宽到 internal
        /// 以便单元测试覆盖该契约）。
        /// </summary>
        internal static bool IsUnusedEmptySession(ChatSession session)
        {
            if (session == null) return true;

            // 新格式：快照中已有条目或树 → 使用过。
            // 界面树在 LoadSessions 时已从独立 UI 文件合并回 History.TreeDataJson，
            // 因此这里的 TreeDataJson 判定同时覆盖双文件格式与旧合体格式。
            var history = session.History;
            if (history != null)
            {
                if (history.Entries is { Count: > 0 }) return false;
                if (!string.IsNullOrWhiteSpace(history.TreeDataJson)) return false;
            }

            // 兼容旧格式：有 TreeData → 使用过
            if (!string.IsNullOrWhiteSpace(session.TreeDataJson)) return false;

            // 兼容旧格式：有 API 历史记录 → 使用过。
            // 用模式匹配而非直接取 Count，避免旧文件显式写入 "apiHistory": null 时的空引用
            // （该异常会被加载入口吞掉，最终表现为「历史全空」）。
            if (session.ApiHistory is { Count: > 0 }) return false;

            // 已有标题（AI 生成或回退标题）→ 使用过。
            // 注意：这里**不能**拿标题与当前语言的「新对话」文案比较 ——
            // 标题不存本地化文案，转换后比较会因语言切换而失效
            // （旧缺陷：英文下建的空会话在中文界面不再被清理）。
            if (!session.HasEmptyTitle) return false;

            // 无 TreeData、无 ApiHistory、标题为空 → 未使用
            return true;
        }

        /// <summary>
        /// （已移除）历史版本曾在此按 <c>ReasoningTextPolicy</c> 的旧上限裁剪已落盘的
        /// <c>reasoning_content</c>。该字段在后续请求中仍需逐条原样回传，
        /// 不应因持久化加载而被裁剪。
        /// </summary>
        #endregion

        #region UI 文件（界面消息树）独立落盘

        /// <summary>
        /// UI 文件（&lt;hash&gt;.ui.json）的序列化容器，按会话 Id 存放界面消息树。
        /// </summary>
        internal sealed class UiContainer
        {
            /// <summary>UI 文件格式版本号。</summary>
            public int SchemaVersion { get; set; } = 1;

            /// <summary>会话 Id → 界面消息树 JSON（ConversationTree 序列化结果）的映射。</summary>
            public Dictionary<string, string> Sessions { get; set; } = new();
        }

        #endregion
    }
}
