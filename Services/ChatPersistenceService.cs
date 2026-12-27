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
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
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

        /// <summary>
        /// 上次成功写入磁盘的各文件内容哈希（key = 大小写不敏感绝对路径，value = 序列化 JSON 的 SHA256）。
        /// 仅存定长哈希，不缓存 JSON 全文，避免序列化文本常驻内存使内存占用翻倍；
        /// 供增量写盘判定「内容是否真的变化」：未变化的文件直接跳过 I/O。
        /// </summary>
        private static readonly Dictionary<string, byte[]> _lastWrittenHashes = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>保护 <see cref="_lastWrittenHashes"/> 的同步锁。</summary>
        private static readonly object _lastWrittenLock = new();

        /// <summary>后台写盘合并窗口：等短时间内的连续保存请求稳定后再一次落盘。</summary>
        private static readonly TimeSpan BackgroundWriteDebounce = TimeSpan.FromMilliseconds(700);

        /// <summary>每当待写内容变化时递增，用于重置后台写盘合并窗口。</summary>
        private static int _writeGeneration;

        /// <summary>后台写盘循环是否在运行，防止并发拉起多个循环。</summary>
        private static bool _writeLoopRunning;

        /// <summary>单个文件写盘失败后的最大重试次数（超过则放弃并记错误日志）。</summary>
        private const int MaxWriteRetries = 3;

        /// <summary>
        /// 是否有后台循环正在写盘一个已取出的批次。
        /// 后台循环在锁内把整批 <see cref="_pendingWrites"/> 取走并清空队列，
        /// 那批文件此刻已不在队列里；没有本标记时 <see cref="FlushBackgroundWrites"/> 会误以为已写完而提前返回。
        /// 受 <see cref="_pendingWriteLock"/> 保护，批次结束时用 <see cref="Monitor"/> 唤醒等待省。
        /// </summary>
        private static bool _isWritingBatch;

        /// <summary>刷盘时等待在途写盘批次完成的最长时间（防止永久失败时卡住退出路径）。</summary>
        private static readonly TimeSpan FlushWaitTimeout = TimeSpan.FromSeconds(5);

        /// <summary>
        /// 各文件连续写盘失败的次数（key = 大小写不敏感绝对路径）。
        /// 写失败的文件会重新入队等待下一个合并窗口重试，达到 <see cref="MaxWriteRetries"/> 后放弃。
        /// 与 <see cref="_pendingWrites"/> 共用 <see cref="_pendingWriteLock"/> 保护。
        /// </summary>
        private static readonly Dictionary<string, int> _writeFailureCounts = new(StringComparer.OrdinalIgnoreCase);

        #endregion

        #region 按需加载状态

        /// <summary>保护已加载会话集合的同步锁。</summary>
        private static readonly object _loadedSessionLock = new();

        /// <summary>
        /// 已按需加载的会话键集合（键 = 项目目录 + "|" + 会话 Id）。
        /// 用于 <see cref="LoadSessionInto"/> 的幂等判定，避免同一会话重复读盘。
        /// </summary>
        private static readonly HashSet<string> _loadedSessionIds = new(StringComparer.OrdinalIgnoreCase);

        #endregion

        /// <summary>
        /// 返回指定解决方案的会话存储目录路径（不含文件名）。
        /// <para>
        /// 目录结构：&lt;conversations&gt;\&lt;ProjectKey&gt;\index.json + 每会话一对
        /// &lt;id&gt;.json / &lt;id&gt;.ui.json。
        /// </para>
        /// </summary>
        /// <param name="solutionPath">解决方案路径；null 或空白对应未保存解决方案。</param>
        /// <returns>该解决方案的会话目录绝对路径。</returns>
        public static string GetStoragePath(string? solutionPath)
            => StoragePaths.ProjectDirectory(BaseDir, solutionPath);

        /// <summary>
        /// 旧版单文件布局的 UI 文件路径（&lt;hash&gt;.json → &lt;hash&gt;.ui.json）。
        /// <para>
        /// 仅用于旧格式兼容路径；新目录结构下各会话的 UI 文件路径由
        /// <see cref="StoragePaths.SessionUiFilePath"/> 按会话 Id 派生。
        /// </para>
        /// </summary>
        /// <param name="solutionPath">解决方案路径（与旧主文件同目录、同哈希规则）。</param>
        /// <returns>旧版 UI 文件的绝对路径。</returns>
        internal static string GetUiStoragePath(string? solutionPath)
            => GetLegacyUiStoragePath(solutionPath);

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

                    MergeUiTreeJson(session, treeJson);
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

        /// <summary>
        /// 把单个会话的界面树 JSON 回填到会话对象（供 UI 文件合并使用，语义与旧批量合并一致）。
        /// </summary>
        /// <param name="session">目标会话。</param>
        /// <param name="treeJson">界面消息树 JSON；空白时不做任何事。</param>
        private static void MergeUiTreeJson(ChatSession session, string? treeJson)
        {
            if (session == null || string.IsNullOrWhiteSpace(treeJson)) return;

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
        }

        /// <summary>
        /// 按会话 Id 读取单会话 UI 文件并回填界面树；
        /// UI 文件不存在或缺失条目时保持主文件内旧字段值（合体格式兼容）。
        /// </summary>
        /// <param name="projectDirectory">该解决方案的会话目录。</param>
        /// <param name="session">已加载的会话（会被就地回填 <c>TreeDataJson</c>）。</param>
        private static void MergeSingleSessionUiData(string projectDirectory, ChatSession session)
        {
            try
            {
                string uiPath = StoragePaths.SessionUiFilePath(projectDirectory, session.Id);
                if (!File.Exists(uiPath)) return;

                string json = File.ReadAllText(uiPath, Encoding.UTF8);
                var ui = JsonSerializer.Deserialize<UiContainer>(json, JsonOptions);
                if (ui?.Sessions == null || ui.Sessions.Count == 0) return;

                if (!ui.Sessions.TryGetValue(session.Id, out string? treeJson)) return;

                MergeUiTreeJson(session, treeJson);
            }
            catch (Exception ex)
            {
                // UI 文件损坏或不可读时保持主文件内旧 treeDataJson（若有），不阻断会话加载
                Logger.Warn($"[会话] 读取会话 UI 文件失败，回退主文件内的 treeDataJson: {ex.Message}");
            }
        }

        /// <summary>
        /// 旧版单文件存储的主文件路径（&lt;hash&gt;.json）。迁移逻辑专用，新结构下已不再写入此文件。
        /// </summary>
        private static string GetLegacyStoragePath(string? solutionPath)
            => StoragePaths.ProjectFilePath(BaseDir, solutionPath);

        /// <summary>
        /// 旧版单文件存储的 UI 文件路径（&lt;hash&gt;.ui.json）。迁移逻辑专用。
        /// </summary>
        private static string GetLegacyUiStoragePath(string? solutionPath)
            => Path.ChangeExtension(GetLegacyStoragePath(solutionPath), ".ui.json");

        /// <summary>
        /// 检测并执行旧版单文件存储到目录结构的迁移。
        /// 仅当旧主文件存在且新目录尚无 index.json 时执行。
        /// </summary>
        /// <param name="solutionPath">解决方案路径；null 或空白表示未保存解决方案。</param>
        /// <param name="migratedContainer">
        /// 迁移（或从旧文件回退）成功时输出的容器，调用方可直接使用，避免重复读盘；
        /// 无需迁移或彻底失败时为 null。
        /// </param>
        /// <returns>true 表示已从旧文件得到可用容器（迁移成功或回退成功）；false 表示未发生迁移。</returns>
        private static bool TryMigrateLegacySingleFile(string? solutionPath, out SessionsContainer? migratedContainer)
        {
            migratedContainer = null;

            // ── 廉价判定：绝大多数情况下旧文件不存在或已迁移完成，这里不分配任何对象 ──
            string legacyMain = GetLegacyStoragePath(solutionPath);
            if (!File.Exists(legacyMain)) return false;

            string projectDir = StoragePaths.ProjectDirectory(BaseDir, solutionPath);
            // index.json 是「新结构已建立」的完成标记：存在即视为已迁移完成，不重复迁移
            if (File.Exists(StoragePaths.IndexFilePath(projectDir))) return false;

            string legacyUi = GetLegacyUiStoragePath(solutionPath);

            try
            {
                var json = File.ReadAllText(legacyMain, Encoding.UTF8);
                var container = JsonSerializer.Deserialize<SessionsContainer>(json, JsonOptions);
                if (container?.Sessions == null)
                {
                    Logger.Warn($"[会话] 旧会话文件内容为空，跳过迁移: {Path.GetFileName(legacyMain)}");
                    return false;
                }

                bool isUnsaved = string.IsNullOrWhiteSpace(solutionPath);
                container.SolutionPath = solutionPath ?? "(unsaved)";

                // ── 内存还原：顺序必须与 LoadSessions 保持一致 ──
                // MergeUiData 必须先于空会话清理：否则「只有界面树、History 为空」的旧会话
                // 会被 IsUnusedEmptySession 误判成未使用的空壳而丢弃。
                MergeUiData(legacyUi, container.Sessions);
                CleanupUnusedEmptySessions(container, isUnsaved, legacyMain);
                MigrateLegacyDefaultTitles(container);

                // ── 写新目录结构：index.json 最后落盘，中途失败时它不存在，下次仍会重试迁移 ──
                if (!WriteContainerToDirectory(projectDir, container))
                {
                    // 写盘失败：旧文件保持原状；把内存结果回退给本次加载，用户不至于看到空会话列表
                    migratedContainer = container;
                    return true;
                }

                // ── 收尾：旧文件改名 .bak 保留（可人工回滚），改名失败不影响迁移结果 ──
                TryBackupLegacyFile(legacyMain);
                TryBackupLegacyFile(legacyUi);

                migratedContainer = container;
                Logger.Info($"[会话] 已把旧单文件存储迁移为目录结构 ← {Path.GetFileName(legacyMain)}");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error($"迁移旧会话文件失败: {Path.GetFileName(legacyMain)}", ex);
                migratedContainer = null;
                return false;
            }
        }

        /// <summary>
        /// 清理未保存解决方案容器中从未使用过的冗余空会话，必要时补建一个空会话并修正活跃会话 Id。
        /// </summary>
        /// <param name="container">待清理的会话容器。</param>
        /// <param name="isUnsaved">是否为未保存解决方案（只有它才做空会话清理）。</param>
        /// <param name="fileLabel">日志中用于标识来源文件的路径。</param>
        private static void CleanupUnusedEmptySessions(SessionsContainer container, bool isUnsaved, string fileLabel)
        {
            int originalCount = container.Sessions.Count;
            if (!isUnsaved || originalCount <= 1) return;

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
                Logger.Info($"[清理] 已移除 {removed} 个冗余空会话 ← {Path.GetFileName(fileLabel)}");
        }

        /// <summary>
        /// 把一个会话容器按目录结构整体写出（迁移专用）：每会话一对文件 + index.json。
        /// index.json 最后写出，作为「目录结构已建立完成」的标记。
        /// </summary>
        /// <param name="projectDirectory">该解决方案的会话目录。</param>
        /// <param name="container">待写出的会话容器。</param>
        /// <returns>全部文件是否都写盘成功。</returns>
        private static bool WriteContainerToDirectory(string projectDirectory, SessionsContainer container)
        {
            if (container?.Sessions == null || container.Sessions.Count == 0)
            {
                Logger.Warn($"[会话] 拒绝写出空会话容器，避免覆盖历史: {Path.GetFileName(projectDirectory)}");
                return false;
            }

            try
            {
                Directory.CreateDirectory(projectDirectory);
            }
            catch (Exception ex)
            {
                Logger.Error($"[会话] 创建会话目录失败: {projectDirectory}", ex);
                return false;
            }

            foreach (var session in container.Sessions)
            {
                if (session == null || string.IsNullOrWhiteSpace(session.Id)) continue;

                // 旧格式会话必须先升级为快照再写盘：WriteJsonOptions 会剥离 apiHistory 等旧字段，
                // 若不升级，迁移落盘后旧历史会随旧字段一起消失。
                if (session.History == null)
                    session.History = session.UpgradeLegacyHistory();

                string sessionJson;
                string uiJson;
                try
                {
                    sessionJson = JsonSerializer.Serialize(session, WriteJsonOptions);
                    uiJson = JsonSerializer.Serialize(BuildSessionUiContainer(session), WriteJsonOptions);
                }
                catch (Exception ex)
                {
                    Logger.Error($"[会话] 序列化会话失败: {session.Id}", ex);
                    return false;
                }

                if (!WriteJsonAtomically(StoragePaths.SessionFilePath(projectDirectory, session.Id), sessionJson))
                    return false;
                if (!WriteJsonAtomically(StoragePaths.SessionUiFilePath(projectDirectory, session.Id), uiJson))
                    return false;
            }

            try
            {
                string indexJson = JsonSerializer.Serialize(BuildSessionIndex(container), WriteJsonOptions);
                return WriteJsonAtomically(StoragePaths.IndexFilePath(projectDirectory), indexJson);
            }
            catch (Exception ex)
            {
                Logger.Error($"[会话] 序列化索引失败: {Path.GetFileName(projectDirectory)}", ex);
                return false;
            }
        }

        /// <summary>
        /// 构造单会话的 UI 容器；该会话无界面树时返回空容器，
        /// 与整体 UI 文件「空容器覆盖残留」的语义保持一致。
        /// </summary>
        /// <param name="session">待序列化的会话。</param>
        /// <returns>该会话专属的 UI 容器。</returns>
        private static UiContainer BuildSessionUiContainer(ChatSession session)
        {
            var ui = new UiContainer();
            string? treeJson = session.EffectiveTreeDataJson;
            if (!string.IsNullOrWhiteSpace(treeJson) && !string.IsNullOrEmpty(session.Id))
                ui.Sessions[session.Id] = treeJson!;
            return ui;
        }

        /// <summary>
        /// 从容器构造 index.json 的内容：容器级元信息 + 会话轻量元数据
        /// （供按需加载时在不读取会话文件的前提下渲染会话列表）。
        /// </summary>
        /// <param name="container">会话容器。</param>
        /// <returns>索引对象。</returns>
        private static SessionIndex BuildSessionIndex(SessionsContainer container)
        {
            var index = new SessionIndex
            {
                SolutionPath = container.SolutionPath ?? "(unsaved)",
                // 刻意不写 LastSaved：该值每次保存都被刷新为 DateTime.Now，
                // 会让索引内容每次必变，导致 AddIfChanged 的内容哈希去重失效（无意义写盘）。
                ActiveSessionId = container.ActiveSessionId,
                KnownGroups = container.KnownGroups,
            };

            foreach (var session in container.Sessions)
            {
                if (session == null || string.IsNullOrWhiteSpace(session.Id)) continue;

                index.SessionIds.Add(session.Id);
                index.Entries.Add(new SessionIndexEntry
                {
                    Id = session.Id,
                    Title = session.Title ?? string.Empty,
                    CreatedAt = session.CreatedAt,
                    LastActiveAt = session.LastActiveAt,
                });
            }

            return index;
        }

        /// <summary>
        /// 把旧单文件改名为 .bak 备份（保留原数据可人工回滚）。失败只记日志，不影响迁移结果。
        /// </summary>
        /// <param name="filePath">旧文件路径。</param>
        private static void TryBackupLegacyFile(string filePath)
        {
            try
            {
                if (!File.Exists(filePath)) return;

                string backupPath = StoragePaths.LegacyBackupPath(filePath);
                // 覆盖式移动：替换上一次迁移可能遗留的备份，避免堆积多份
                if (File.Exists(backupPath)) File.Delete(backupPath);
                File.Move(filePath, backupPath);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[会话] 旧会话文件改名备份失败（不影响迁移结果）: {Path.GetFileName(filePath)} — {ex.Message}");
            }
        }

        #region Public Methods - Session Level

        /// <summary>
        /// 加载指定解决方案的会话列表（只读索引、按需加载）。
        /// <para>
        /// 只读取 <c>index.json</c> 并按其中的轻量元数据构造壳会话（History 为 null），
        /// 不读取任何会话文件；各会话的完整内容由 <see cref="LoadSessionInto"/> 在打开时读取。
        /// </para>
        /// <para>旧版单文件存储会在首次加载时自动迁移为目录结构。</para>
        /// </summary>
        /// <param name="solutionPath">解决方案路径；null 或空白表示未保存解决方案。</param>
        /// <returns>会话容器，其中会话为仅含元数据的壳对象。</returns>
        public static SessionsContainer LoadSessions(string? solutionPath)
        {
            try
            {
                // 旧单文件迁移优先：命中后直接得到完整容器（迁移成功或写盘失败时的内存回退）
                if (TryMigrateLegacySingleFile(solutionPath, out var migratedContainer) && migratedContainer != null)
                    return migratedContainer;

                string projectDir = GetStoragePath(solutionPath);
                string indexPath = StoragePaths.IndexFilePath(projectDir);

                if (!File.Exists(indexPath))
                {
                    Logger.Info($"会话索引不存在，创建空容器: {Path.GetFileName(projectDir)}");
                    return new SessionsContainer { SolutionPath = solutionPath ?? "(unsaved)" };
                }

                var index = ReadIndex(indexPath);
                if (index == null)
                    return new SessionsContainer { SolutionPath = solutionPath ?? "(unsaved)" };

                var container = new SessionsContainer
                {
                    SolutionPath = solutionPath ?? "(unsaved)",
                    LastSaved = index.LastSaved,
                    ActiveSessionId = index.ActiveSessionId,
                    KnownGroups = index.KnownGroups,
                    Sessions = BuildShellSessions(projectDir, index),
                };

                // 仅基于索引中的标题元数据做旧默认标题修正，不读取会话文件
                MigrateLegacyDefaultTitles(container);

                Logger.Info($"已加载 {container.Sessions.Count} 个会话壳（按需加载） ← {Path.GetFileName(projectDir)}");
                return container;
            }
            catch (Exception ex)
            {
                Logger.Error($"加载会话索引失败: {Path.GetFileName(GetStoragePath(solutionPath))}", ex);
                return new SessionsContainer { SolutionPath = solutionPath ?? "(unsaved)" };
            }
        }

        /// <summary>
        /// 读取索引文件；缺失或损坏时返回 null（读取失败只记日志，不抛异常）。
        /// </summary>
        /// <param name="indexPath">index.json 的完整路径。</param>
        /// <returns>索引对象；读取失败时为 null。</returns>
        private static SessionIndex? ReadIndex(string indexPath)
        {
            try
            {
                string json = File.ReadAllText(indexPath, Encoding.UTF8);
                var index = JsonSerializer.Deserialize<SessionIndex>(json, JsonOptions);
                if (index == null)
                {
                    Logger.Warn($"[会话] 索引文件内容为空: {Path.GetFileName(indexPath)}");
                    return null;
                }
                return index;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[会话] 读取索引失败: {Path.GetFileName(indexPath)} — {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 按索引条目构造壳会话列表（不读取会话文件）。
        /// 索引条目缺失时依次退回 SessionIds 与目录内会话文件名，保证历史数据不丢失。
        /// </summary>
        /// <param name="projectDirectory">该解决方案的会话目录。</param>
        /// <param name="index">已读取的索引。</param>
        /// <returns>壳会话列表，顺序即界面会话顺序。</returns>
        private static List<ChatSession> BuildShellSessions(string projectDirectory, SessionIndex index)
        {
            var sessions = new List<ChatSession>();

            if (index.Entries is { Count: > 0 })
            {
                foreach (var entry in index.Entries)
                {
                    if (entry == null || string.IsNullOrWhiteSpace(entry.Id)) continue;
                    sessions.Add(new ChatSession
                    {
                        Id = entry.Id,
                        Title = entry.Title ?? string.Empty,
                        CreatedAt = entry.CreatedAt,
                        LastActiveAt = entry.LastActiveAt,
                    });
                }
                return sessions;
            }

            // 兼容只有 SessionIds 的索引：标题留空占位，进入会话后由会话文件内容补正
            if (index.SessionIds is { Count: > 0 })
            {
                foreach (var id in index.SessionIds)
                {
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    sessions.Add(new ChatSession { Id = id, Title = string.Empty });
                }
                return sessions;
            }

            // 索引条目与 SessionIds 皆空：退回按目录内会话文件补建壳（下次保存时补正索引）
            try
            {
                if (!Directory.Exists(projectDirectory)) return sessions;

                foreach (var file in Directory.EnumerateFiles(projectDirectory, "*" + StoragePaths.SessionFileExtension))
                {
                    string fileName = Path.GetFileName(file);
                    if (string.Equals(fileName, StoragePaths.IndexFileName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (fileName.EndsWith(StoragePaths.SessionUiFileExtension, StringComparison.OrdinalIgnoreCase)) continue;

                    string id = Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    sessions.Add(new ChatSession { Id = id, Title = string.Empty });
                }

                sessions.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            }
            catch (Exception ex)
            {
                Logger.Warn($"[会话] 枚举会话文件失败: {ex.Message}");
            }

            return sessions;
        }

        /// <summary>
        /// 把指定会话登记为「已加载」状态，使其后续保存不被按需加载守卫跳过，
        /// 切换回来时也不会被磁盘上的旧内容覆盖。
        /// <para>
        /// 本进程内新建的会话（不经过 <see cref="LoadSessionInto"/> 读盘）必须显式登记：
        /// 否则首次写盘后会被未加载守卫永久判定为「壳会话」而跳过写盘，
        /// 切回时又会被旧磁盘文件覆盖掉内存中的最新历史。
        /// </para>
        /// </summary>
        /// <param name="solutionPath">解决方案路径；null 或空白表示未保存解决方案。</param>
        /// <param name="sessionId">会话 Id；为空或空白时直接返回。</param>
        public static void MarkSessionLoaded(string? solutionPath, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return;

            // 键的构造必须与 LoadSessionInto 完全一致，否则登记与查询对不上
            string projectDir = GetStoragePath(solutionPath);
            string loadedKey = BuildLoadedSessionKey(projectDir, sessionId);

            lock (_loadedSessionLock)
            {
                _loadedSessionIds.Add(loadedKey);
            }
        }

        /// <summary>
        /// 按需加载指定会话的完整内容并原地填充到来自 <see cref="LoadSessions"/> 的壳会话对象。
        /// <para>
        /// 幂等：已加载且历史已在内存中时直接返回，不重复读盘；文件缺失或读取失败时保持壳状态。
        /// </para>
        /// </summary>
        /// <param name="solutionPath">解决方案路径；null 或空白表示未保存解决方案。</param>
        /// <param name="session">来自 <see cref="LoadSessions"/> 的壳会话对象；对象引用与 Id 保持不变。</param>
        /// <param name="container">
        /// 该会话所属的容器（可选）。传入时，若会话属于未保存解决方案的「从未使用过的空会话」，
        /// 会从容器中移除该空会话，保持与旧版加载一致的清理行为。
        /// </param>
        public static void LoadSessionInto(string? solutionPath, ChatSession session, SessionsContainer? container = null)
        {
            if (session == null || string.IsNullOrEmpty(session.Id)) return;

            string projectDir = GetStoragePath(solutionPath);
            string loadedKey = BuildLoadedSessionKey(projectDir, session.Id);

            lock (_loadedSessionLock)
            {
                // 幂等与覆盖保护：历史已在内存中即为权威内容，直接返回、不再读盘。
                // 不能只依赖「已登记」判定：本进程内新建的会话从未经过 LoadSessionInto，
                // 若切回时重新读盘，会用磁盘上的旧快照覆盖内存里的最新历史（切回变空对话）。
                if (session.History != null) return;
            }

            try
            {
                string sessionPath = StoragePaths.SessionFilePath(projectDir, session.Id);
                if (!File.Exists(sessionPath))
                {
                    // 文件缺失：可能是尚未落盘的新会话，保持壳状态且不登记已加载（下次仍可重试）
                    Logger.Warn($"[会话] 会话文件不存在，保持壳状态: {session.Id}");
                    return;
                }

                string json = File.ReadAllText(sessionPath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<ChatSession>(json, JsonOptions);
                if (loaded == null)
                {
                    Logger.Warn($"[会话] 会话文件内容为空，保持壳状态: {session.Id}");
                    return;
                }

                // 原地填充：保留壳对象引用与 Id，避免界面已持有的引用失效
                ApplyLoadedSession(session, loaded);

                // 旧格式兼容：History 尚未惰性迁移时，从旧字段生成快照
                if (session.History == null)
                    session.History = session.UpgradeLegacyHistory();

                // 界面树回填必须在空会话清理之前：
                // 否则「只有界面树、History 为空」的会话会被误判成未使用过的空壳
                MergeSingleSessionUiData(projectDir, session);

                // 后处理：未保存解决方案的冗余空会话清理 + 单会话标题修正
                CleanupUnusedSessionAfterLoad(solutionPath, session, container);
                MigrateLegacyDefaultTitle(session);

                lock (_loadedSessionLock)
                {
                    _loadedSessionIds.Add(loadedKey);
                }

                Logger.Info($"[会话] 已按需加载会话 {session.Id} ← {Path.GetFileName(sessionPath)}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[会话] 加载会话失败，保持壳状态: {session.Id} — {ex.Message}");
            }
        }

        /// <summary>构造按需加载幂等键：项目目录 + 会话 Id。</summary>
        /// <param name="projectDirectory">该解决方案的会话目录。</param>
        /// <param name="sessionId">会话 Id。</param>
        /// <returns>用于已加载集合的键。</returns>
        private static string BuildLoadedSessionKey(string projectDirectory, string sessionId)
            => projectDirectory + "|" + sessionId;

        /// <summary>
        /// 把从会话文件读到的内容原地写回壳对象，保留壳对象原本的 Id 与引用。
        /// </summary>
        /// <param name="target">壳会话对象（被就地修改）。</param>
        /// <param name="loaded">从会话文件反序列化得到的会话内容。</param>
        private static void ApplyLoadedSession(ChatSession target, ChatSession loaded)
        {
            target.Title = loaded.Title ?? string.Empty;
            target.IsUserRenamed = loaded.IsUserRenamed;
            target.Group = loaded.Group;
            target.Tags = loaded.Tags;
            target.History = loaded.History;
            target.ApiHistory = loaded.ApiHistory ?? new List<ChatApiMessage>();
            target.CompressedSummaries = loaded.CompressedSummaries ?? new List<CompressedTurnSummary>();
            target.EvaluationTelemetry = loaded.EvaluationTelemetry;
            target.CreatedAt = loaded.CreatedAt;
            target.LastActiveAt = loaded.LastActiveAt;
            target.TreeDataJson = loaded.TreeDataJson;
            target.ActiveRun = loaded.ActiveRun;
        }

        /// <summary>
        /// 按需加载完成后的清理：未保存解决方案中从未使用过的空会话从容器移除。
        /// </summary>
        /// <param name="solutionPath">解决方案路径；仅未保存解决方案参与清理。</param>
        /// <param name="session">刚完成加载的会话。</param>
        /// <param name="container">该会话所属的容器（可为 null）。</param>
        private static void CleanupUnusedSessionAfterLoad(string? solutionPath, ChatSession session, SessionsContainer? container)
        {
            if (container?.Sessions == null || container.Sessions.Count <= 1) return;
            if (!string.IsNullOrWhiteSpace(solutionPath)) return;
            if (!IsUnusedEmptySession(session)) return;

            container.Sessions.Remove(session);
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

            Logger.Info("[清理] 已移除 1 个从未使用过的空会话（按需加载后清理）");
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

            container.LastSaved = DateTime.Now;
            container.SolutionPath = solutionPath ?? "(unsaved)";

            if (!TryBuildDirtyFiles(solutionPath, container, out var dirtyFiles, out string projectDir))
                return;

            try
            {
                Directory.CreateDirectory(projectDir);
            }
            catch (Exception ex)
            {
                Logger.Error($"[会话] 创建会话目录失败: {projectDir}", ex);
                return;
            }

            // 只写内容变化过的文件：未加载的壳会话已被 TryBuildDirtyFiles 过滤，不会覆盖磁盘历史
            foreach (var file in dirtyFiles)
                WriteWithRetry(file.Key, file.Value);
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

            container.LastSaved = DateTime.Now;
            container.SolutionPath = solutionPath ?? "(unsaved)";

            if (!TryBuildDirtyFiles(solutionPath, container, out var dirtyFiles, out _))
                return;

            if (dirtyFiles.Count == 0) return;

            bool needStartLoop;
            lock (_pendingWriteLock)
            {
                // 覆盖旧值即为合并：同一文件只有最后一个状态有意义
                foreach (var file in dirtyFiles)
                    _pendingWrites[file.Key] = file.Value;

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
            DateTime deadline = DateTime.UtcNow + FlushWaitTimeout;

            while (true)
            {
                KeyValuePair<string, string> next;
                lock (_pendingWriteLock)
                {
                    _writeGeneration++;
                    if (_pendingWrites.Count == 0)
                    {
                        // 队列已空不代表写完了：后台循环可能已把整批取走正在写盘。
                        // 此时若直接返回，紧随其后的进程退出会丢掉这批文件。
                        if (!_isWritingBatch)
                            return;

                        TimeSpan remaining = deadline - DateTime.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                        {
                            Logger.Warn("[会话] 等待在途写盘批次超时，可能有文件尚未落盘");
                            return;
                        }

                        // Monitor.Wait 释放 _pendingWriteLock；批次写完时后台循环会 PulseAll 唤醒
                        Monitor.Wait(_pendingWriteLock, remaining);
                        continue;
                    }

                    next = _pendingWrites.First();
                    _pendingWrites.Remove(next.Key);
                }

                WriteWithRetry(next.Key, next.Value);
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
                    // 已取出的批次不再属于队列，必须用标记告知 FlushBackgroundWrites 还有在途写盘
                    _isWritingBatch = true;
                }

                // WriteWithRetry 自行兜住异常，这里无需再包 try：
                // 后台循环里逃逸的异常会终结进程。
                try
                {
                    foreach (var pending in batch)
                        WriteWithRetry(pending.Key, pending.Value);
                }
                finally
                {
                    // 批次写完才清标记并唤醒等待者，避免 FlushBackgroundWrites 提前返回
                    lock (_pendingWriteLock)
                    {
                        _isWritingBatch = false;
                        Monitor.PulseAll(_pendingWriteLock);
                    }
                }
            }
        }

        /// <summary>
        /// 把容器序列化为一组待写文件（路径 → JSON），过滤掉未加载会话与内容未变化的文件。
        /// </summary>
        /// <param name="solutionPath">解决方案路径；null 或空白表示未保存解决方案。</param>
        /// <param name="container">待保存的会话容器。</param>
        /// <param name="dirtyFiles">内容确实发生变化、需要写盘的文件列表（路径 → 序列化 JSON）。</param>
        /// <param name="projectDir">该解决方案的会话目录。</param>
        /// <returns>序列化是否成功；空容器保护触发时返回 false。</returns>
        private static bool TryBuildDirtyFiles(string? solutionPath, SessionsContainer container,
            out List<KeyValuePair<string, string>> dirtyFiles, out string projectDir)
        {
            dirtyFiles = new List<KeyValuePair<string, string>>();
            projectDir = GetStoragePath(solutionPath);

            // 空容器通常是「加载失败后沿用了旧活跃会话」等状态错误。
            // 绝不能用它覆盖已有历史文件；正常保存前必须先把活跃会话登记进容器。
            if (container?.Sessions == null || container.Sessions.Count == 0)
            {
                Logger.Warn($"[会话] 拒绝保存空会话容器，避免覆盖历史: {Path.GetFileName(projectDir)}");
                return false;
            }

            try
            {
                foreach (var session in container.Sessions)
                {
                    if (session == null || string.IsNullOrWhiteSpace(session.Id))
                    {
                        Logger.Warn("[会话] 跳过 Id 为空的会话条目，避免写出无名会话文件");
                        continue;
                    }

                    // 单会话隔离：某条会话数据异常（历史结构异常、序列化抛错）只跳过它本身，
                    // 不能让一条坏数据把整批文件（含其余会话与索引）一起丢掉。
                    try
                    {
                        string sessionPath = StoragePaths.SessionFilePath(projectDir, session.Id);
                        string loadedKey = BuildLoadedSessionKey(projectDir, session.Id);

                        // 未加载守卫：既未在本进程登记为已加载、内存中也没有历史（典型是从 index
                        // 加载后从未打开过的壳会话）时，不得重写磁盘上的会话文件，否则会用空
                        // History 覆盖既有历史；其元数据仍随 index.json 更新。
                        // 反之，内存已有 History 的会话（如本进程新建）必须允许写盘，否则磁盘会
                        // 停留在首次写出的旧内容，最新历史只存在于内存，切回时就被旧文件覆盖。
                        bool isLoaded;
                        lock (_loadedSessionLock)
                        {
                            isLoaded = _loadedSessionIds.Contains(loadedKey);
                        }

                        if (!isLoaded && session.History == null && File.Exists(sessionPath))
                            continue;

                        string sessionJson = JsonSerializer.Serialize(session, WriteJsonOptions);
                        AddIfChanged(sessionPath, sessionJson, dirtyFiles);

                        // UI 文件：该会话无界面树时写空 UiContainer，保持「空容器覆盖残留」语义
                        string uiJson = JsonSerializer.Serialize(BuildSessionUiContainer(session), WriteJsonOptions);
                        AddIfChanged(StoragePaths.SessionUiFilePath(projectDir, session.Id), uiJson, dirtyFiles);
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"[会话] 会话序列化失败，已跳过该会话: {session.Id}", ex);
                    }
                }

                // index.json 放在最后写：它是「目录结构已建立完成」的标记（与 WriteContainerToDirectory 语义一致），
                // 中途退出时磁盘索引不会先引用尚未写出的会话文件。
                // 索引序列化失败也不影响上面已经收集的会话文件。
                try
                {
                    string indexJson = JsonSerializer.Serialize(BuildSessionIndex(container), WriteJsonOptions);
                    AddIfChanged(StoragePaths.IndexFilePath(projectDir), indexJson, dirtyFiles);
                }
                catch (Exception ex)
                {
                    Logger.Error($"[会话] 索引序列化失败: {Path.GetFileName(projectDir)}", ex);
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Error($"[会话] 序列化失败: {Path.GetFileName(projectDir)}", ex);
                return false;
            }
        }

        /// <summary>
        /// 把候选文件加入待写集合：内容哈希与上次成功写盘一致时跳过（内容未变化则不写）。
        /// </summary>
        /// <param name="filePath">目标文件绝对路径。</param>
        /// <param name="json">候选序列化内容。</param>
        /// <param name="target">待写文件集合。</param>
        private static void AddIfChanged(string filePath, string json, List<KeyValuePair<string, string>> target)
        {
            byte[] hash = ComputeContentHash(json);
            lock (_lastWrittenLock)
            {
                if (_lastWrittenHashes.TryGetValue(filePath, out byte[]? previous)
                    && previous != null && HashesEqual(previous, hash))
                {
                    // 哈希一致还要确认磁盘文件确实还在：文件可能被外部删除或清理过，
                    // 只看内存哈希会误判「未变化」而永久跳过写入。
                    if (File.Exists(filePath))
                        return;
                }
            }

            target.Add(new KeyValuePair<string, string>(filePath, json));
        }

        /// <summary>计算字符串内容的 SHA256 哈希（用于增量写盘的「内容是否变化」判定）。</summary>
        /// <param name="content">待计算的内容。</param>
        /// <returns>SHA256 哈希字节数组。</returns>
        private static byte[] ComputeContentHash(string content)
        {
            using var sha = SHA256.Create();
            return sha.ComputeHash(Encoding.UTF8.GetBytes(content));
        }

        /// <summary>比较两个内容哈希是否相同。</summary>
        /// <param name="left">哈希 A。</param>
        /// <param name="right">哈希 B。</param>
        /// <returns>长度与内容都一致时返回 true。</returns>
        private static bool HashesEqual(byte[]? left, byte[]? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null || left.Length != right.Length) return false;

            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i]) return false;
            }
            return true;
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
                // 目录可能尚未创建（或刚被删除），写盘前确保目录存在：临时文件与目标文件都依赖它
                string? directory = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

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
                // 记录已写盘内容的哈希，供后续增量写盘比对（只存定长哈希，不驻留 JSON 全文）
                byte[] hash = ComputeContentHash(json);
                lock (_lastWrittenLock)
                {
                    _lastWrittenHashes[filePath] = hash;
                }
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
        /// 带有限重试的写盘：失败后把内容重新放回后台队列，等下一个合并窗口再试。
        /// <para>
        /// 写盘失败通常来自瞬时原因（目标文件被扫描程序/云同步盘占用、磁盘临时不可写），
        /// 直接丢弃会让这次保存永久丢失：<see cref="WriteJsonAtomically"/> 失败时不会更新
        /// <c>_lastWrittenHashes</c>，只有后续再发生保存才会重新入队。
        /// </para>
        /// </summary>
        /// <param name="filePath">正式存储文件路径。</param>
        /// <param name="json">已序列化的完整内容。</param>
        /// <returns>本次写盘是否成功；失败时内容留在队列中等待重试（达到上限则放弃）。</returns>
        private static bool WriteWithRetry(string filePath, string json)
        {
            if (WriteJsonAtomically(filePath, json))
            {
                lock (_pendingWriteLock)
                {
                    _writeFailureCounts.Remove(filePath);
                }
                return true;
            }

            bool needStartLoop = false;
            lock (_pendingWriteLock)
            {
                _writeFailureCounts.TryGetValue(filePath, out int failures);
                failures++;

                if (failures > MaxWriteRetries)
                {
                    // 已达上限：放弃重试，避免永久失败的文件（目录无权限、磁盘已满）无限占用写盘循环
                    _writeFailureCounts.Remove(filePath);
                    Logger.Error($"[会话] 写盘连续失败 {MaxWriteRetries} 次，放弃重试: {Path.GetFileName(filePath)}");
                    return false;
                }

                _writeFailureCounts[filePath] = failures;
                // 重新入队（保留最新内容），由后台循环在下一个合并窗口重试
                _pendingWrites[filePath] = json;
                _writeGeneration++;
                needStartLoop = !_writeLoopRunning;
                if (needStartLoop)
                    _writeLoopRunning = true;
            }

            if (needStartLoop)
            {
                // 后台循环可能已退出（队列曾排空），重新拉起以完成重试
                _ = Task.Run(ProcessPendingWritesAsync);
            }
            return false;
        }

        /// <summary>
        /// 删除指定解决方案的全部会话存储（整个项目目录）。
        /// <para>
        /// 同时清理内存中的增量哈希缓存、已加载会话标记与该目录挂起的后台写盘请求，
        /// 避免删除后又被后台队列重新写回。
        /// </para>
        /// </summary>
        public static void DeleteAllSessions(string? solutionPath)
        {
            string projectDir = GetStoragePath(solutionPath);

            // 先等在途写盘批次完成：后台循环会把整批待写项从队列取走，那批文件已不在队列里，
            // 若直接删目录，它们会随后被写回来让目录复活。
            FlushBackgroundWrites();

            try
            {
                if (Directory.Exists(projectDir))
                {
                    Directory.Delete(projectDir, recursive: true);
                    Logger.Info($"会话目录已删除: {Path.GetFileName(projectDir)}");
                }

                // 兼容旧版单文件布局：一并删除遗留的主文件与 UI 文件（迁移后的 .bak 备份保留）
                TryDeleteFile(GetLegacyStoragePath(solutionPath));
                TryDeleteFile(GetLegacyUiStoragePath(solutionPath));

                // 输入区草稿存在独立目录，需要单独清理，否则清空会话后草稿文件残留
                InputDraftStore.DeleteAll(solutionPath);

                ClearInMemoryStateForDirectory(projectDir);
            }
            catch (Exception ex)
            {
                Logger.Error(LocalizationService.Instance["session.deleteFailed"], ex);
            }
        }

        /// <summary>删除单个文件（不存在时忽略）。</summary>
        /// <param name="filePath">待删除文件路径。</param>
        private static void TryDeleteFile(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                    Logger.Info($"会话文件已删除: {Path.GetFileName(filePath)}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[会话] 删除文件失败: {Path.GetFileName(filePath)} — {ex.Message}");
            }
        }

        /// <summary>
        /// 清理属于指定会话目录的内存状态：增量哈希缓存、已加载会话标记与挂起的后台写盘请求。
        /// </summary>
        /// <param name="projectDirectory">被删除的会话目录。</param>
        private static void ClearInMemoryStateForDirectory(string projectDirectory)
        {
            string directoryPrefix = projectDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            lock (_lastWrittenLock)
            {
                foreach (var key in _lastWrittenHashes.Keys
                    .Where(k => k.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase))
                    .ToList())
                {
                    _lastWrittenHashes.Remove(key);
                }
            }

            lock (_pendingWriteLock)
            {
                // 删除后若不清掉挂起写盘，后台循环会把刚删掉的文件重新写回来
                foreach (var key in _pendingWrites.Keys
                    .Where(k => k.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase))
                    .ToList())
                {
                    _pendingWrites.Remove(key);
                }

                // 失败计数一并清掉，避免删除重建同名文件时误用旧计数提前放弃重试
                foreach (var key in _writeFailureCounts.Keys
                    .Where(k => k.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase))
                    .ToList())
                {
                    _writeFailureCounts.Remove(key);
                }
            }

            string loadedPrefix = BuildLoadedSessionKey(projectDirectory, string.Empty);
            lock (_loadedSessionLock)
            {
                foreach (var key in _loadedSessionIds
                    .Where(k => k.StartsWith(loadedPrefix, StringComparison.OrdinalIgnoreCase))
                    .ToList())
                {
                    _loadedSessionIds.Remove(key);
                }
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

            int migrated = 0;
            foreach (var session in container.Sessions)
            {
                if (MigrateLegacyDefaultTitle(session)) migrated++;
            }

            if (migrated > 0)
                Logger.Info($"[清理] 已将 {migrated} 个旧版默认标题迁移为空标题（与语言解耦）");
        }

        /// <summary>
        /// 把单个会话上遗留的本地化「新对话」默认标题还原为空标题。
        /// </summary>
        /// <param name="session">待检查的会话。</param>
        /// <returns>是否发生了标题迁移。</returns>
        private static bool MigrateLegacyDefaultTitle(ChatSession? session)
        {
            if (session == null || string.IsNullOrWhiteSpace(session.Title)) return false;

            // 用户手动命名过的会话跳过：改名后的文本可能就是「新对话」/「New Conversation」，
            // 只按文本判等会把用户的自定义名称误判成旧版默认标题并抹掉（issue #151）。
            if (session.IsUserRenamed) return false;

            var legacyDefaults = GetLegacyDefaultTitleValues();
            if (legacyDefaults.Count == 0) return false;

            // 仅当标题恰为某语言的「新对话」时才还原，用户自定义标题不受影响
            if (!legacyDefaults.Contains(session.Title.Trim())) return false;

            session.Title = string.Empty;
            return true;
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

        #region 目录结构索引模型

        /// <summary>
        /// 会话目录索引文件（index.json）的模型：保存容器级元信息与会话顺序，
        /// 充当「目录结构已建立完成」的迁移完成标记，同时为按需加载提供会话列表所需的轻量元数据。
        /// </summary>
        internal sealed class SessionIndex
        {
            /// <summary>该索引所属的解决方案路径（未保存解决方案为 "(unsaved)"）。</summary>
            public string SolutionPath { get; set; } = "(unsaved)";

            /// <summary>
            /// 最后一次保存时间。
            /// <para>
            /// 仅保留字段以兼容旧索引文件结构；标记 <see cref="JsonIgnoreAttribute"/> 使其不参与序列化，
            /// 因为该值每次保存都会刷新，写入索引会让内容哈希每次都不同、去重失效。
            /// </para>
            /// </summary>
            [JsonIgnore]
            public DateTime LastSaved { get; set; }

            /// <summary>当前激活会话的 Id。</summary>
            public string? ActiveSessionId { get; set; }

            /// <summary>已知会话分组列表。</summary>
            public List<string>? KnownGroups { get; set; }

            /// <summary>会话 Id 顺序列表（兼容旧索引；新写盘以 <see cref="Entries"/> 为准并同步填充）。</summary>
            public List<string> SessionIds { get; set; } = new();

            /// <summary>会话轻量元数据条目，顺序即界面中的会话排列顺序（按需加载的列表数据源）。</summary>
            public List<SessionIndexEntry> Entries { get; set; } = new();
        }

        /// <summary>索引中的单会话轻量元数据，供不读取会话文件时渲染会话列表。</summary>
        internal sealed class SessionIndexEntry
        {
            /// <summary>会话 Id，对应 &lt;id&gt;.json 与 &lt;id&gt;.ui.json 的文件名主体。</summary>
            public string Id { get; set; } = string.Empty;

            /// <summary>会话标题（空串表示展示层回退为本地化默认标题）。</summary>
            public string Title { get; set; } = string.Empty;

            /// <summary>会话创建时间。</summary>
            public DateTime CreatedAt { get; set; }

            /// <summary>会话最后活跃时间。</summary>
            public DateTime LastActiveAt { get; set; }
        }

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
