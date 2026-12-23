using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// 工作区/解决方案路径与本地存储路径的统一计算。
    ///
    /// 此前同一套「解决方案路径 → proj_{sha256 前16位}」规则在
    /// <c>ChatPersistenceService</c>、输入历史、Plan 保存/恢复（PlanAgent、PlanIntent、
    /// RetryEdit）里各写了一遍；<c>NormalizeToDirectory</c> 也在 BuildService 与
    /// TestService 各有一份。哈希长度、目录名或字面量任一处漂移都会让数据"看起来丢了"。
    /// </summary>
    internal static class StoragePaths
    {
        /// <summary>解决方案指纹长度（十六进制字符数）。</summary>
        private const int SolutionHashLength = 16;

        private const string UnsavedKey = "_unsaved";

        /// <summary>解决方案会话目录内的索引文件名。</summary>
        public const string IndexFileName = "index.json";

        /// <summary>单个会话主数据文件的后缀。</summary>
        public const string SessionFileExtension = ".json";

        /// <summary>单个会话 UI 树文件的后缀。</summary>
        public const string SessionUiFileExtension = ".ui.json";

        /// <summary>旧单文件迁移后保留的备份后缀。</summary>
        public const string LegacyBackupSuffix = ".bak";

        /// <summary>%LocalAppData%\DeepSeekVS</summary>
        public static string RootDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeepSeekVS");

        /// <summary>会话持久化目录。</summary>
        public static string ConversationsDirectory => Path.Combine(RootDirectory, "conversations");

        /// <summary>计划 Markdown 保存目录。</summary>
        public static string PlansDirectory => Path.Combine(RootDirectory, "plans");

        /// <summary>LLM-as-a-Judge turn export directory.</summary>
        public static string EvaluationsDirectory => Path.Combine(RootDirectory, "evaluations");

        /// <summary>
        /// 解决方案标识：未保存时为 <c>_unsaved</c>，否则为 <c>proj_{sha256前16位}</c>。
        /// </summary>
        public static string ProjectKey(string? solutionPath)
        {
            if (string.IsNullOrWhiteSpace(solutionPath))
                return UnsavedKey;

            using (var sha256 = SHA256.Create())
            {
                var hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(solutionPath));
                var hash = BitConverter.ToString(hashBytes).Replace("-", "")
                    .Substring(0, SolutionHashLength);
                return $"proj_{hash}";
            }
        }

        /// <summary>
        /// 按解决方案隔离的 JSON 文件路径（如 <c>conversations/proj_xxx.json</c>）。
        /// </summary>
        public static string ProjectFilePath(string baseDirectory, string? solutionPath)
            => Path.Combine(baseDirectory, ProjectKey(solutionPath) + ".json");

        /// <summary>
        /// 某个解决方案的会话目录（目录布局下的根，内含 index.json 与各会话文件）。
        /// </summary>
        /// <param name="baseDirectory">会话根目录，通常为 <see cref="ConversationsDirectory"/>。</param>
        /// <param name="solutionPath">解决方案路径；为空白时对应未保存解决方案。</param>
        /// <returns>该解决方案的会话目录绝对路径。</returns>
        public static string ProjectDirectory(string baseDirectory, string? solutionPath)
            => Path.Combine(baseDirectory, ProjectKey(solutionPath));

        /// <summary>
        /// 会话目录内索引文件的完整路径。
        /// </summary>
        /// <param name="projectDirectory">会话目录，通常由 <see cref="ProjectDirectory"/> 得到。</param>
        /// <returns>index.json 的绝对路径。</returns>
        public static string IndexFilePath(string projectDirectory)
            => Path.Combine(projectDirectory, IndexFileName);

        /// <summary>
        /// 单个会话主数据文件（元数据 + 历史快照）的完整路径。
        /// </summary>
        /// <param name="projectDirectory">会话目录。</param>
        /// <param name="sessionId">会话 Id，用作文件名主体。</param>
        /// <returns>会话文件的绝对路径。</returns>
        /// <exception cref="ArgumentException"><paramref name="sessionId"/> 为空或空白。</exception>
        public static string SessionFilePath(string projectDirectory, string sessionId)
        {
            // 空 Id 会退化成 ".json" 这种无名文件，宁可尽早失败也不写脏文件
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new ArgumentException("会话 Id 不能为空", nameof(sessionId));

            return Path.Combine(projectDirectory, sessionId + SessionFileExtension);
        }

        /// <summary>
        /// 单个会话 UI 树文件的完整路径。
        /// </summary>
        /// <param name="projectDirectory">会话目录。</param>
        /// <param name="sessionId">会话 Id，用作文件名主体。</param>
        /// <returns>会话 UI 文件的绝对路径。</returns>
        /// <exception cref="ArgumentException"><paramref name="sessionId"/> 为空或空白。</exception>
        public static string SessionUiFilePath(string projectDirectory, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new ArgumentException("会话 Id 不能为空", nameof(sessionId));

            return Path.Combine(projectDirectory, sessionId + SessionUiFileExtension);
        }

        /// <summary>
        /// 旧单文件迁移完成后保留的备份路径（原路径 + <see cref="LegacyBackupSuffix"/>）。
        /// </summary>
        /// <param name="filePath">旧文件的原始路径。</param>
        /// <returns>备份文件路径。</returns>
        public static string LegacyBackupPath(string filePath)
            => filePath + LegacyBackupSuffix;

        /// <summary>
        /// 输入区草稿根目录。刻意与会话目录 <see cref="ConversationsDirectory"/> 分开，
        /// 避免草稿文件被会话文件枚举/迁移逻辑误当成会话数据读取。
        /// </summary>
        public static string DraftsDirectory => Path.Combine(RootDirectory, "drafts");

        /// <summary>某个解决方案的草稿目录（必要时可交给 Directory.CreateDirectory）。</summary>
        /// <param name="solutionPath">解决方案路径；为空白时对应未保存解决方案。</param>
        public static string DraftDirectory(string? solutionPath)
            => Path.Combine(DraftsDirectory, ProjectKey(solutionPath));

        /// <summary>
        /// 单个会话的草稿文件完整路径（<c>草稿目录\{sessionId}.draft.json</c>）。
        /// </summary>
        /// <param name="draftDirectory">草稿目录，通常由 <see cref="DraftDirectory"/> 得到。</param>
        /// <param name="sessionId">会话 Id，用作文件名主体。</param>
        /// <returns>草稿文件的绝对路径。</returns>
        /// <exception cref="ArgumentException"><paramref name="sessionId"/> 为空或空白。</exception>
        public static string DraftFilePath(string draftDirectory, string sessionId)
        {
            // 空 Id 会退化成 ".draft.json" 这种无名文件，宁可尽早失败也不写脏文件
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new ArgumentException("会话 Id 不能为空", nameof(sessionId));

            return Path.Combine(draftDirectory, sessionId + ".draft.json");
        }

        /// <summary>某个解决方案的计划目录（必要时可交给 Directory.CreateDirectory）。</summary>
        public static string PlanDirectory(string? solutionPath)
            => Path.Combine(PlansDirectory, ProjectKey(solutionPath));
        /// <summary>某个解决方案的 plan.md 路径。</summary>
        public static string PlanFilePath(string? solutionPath)
            => Path.Combine(PlanDirectory(solutionPath), "plan.md");

        /// <summary>
        /// 把「解决方案文件路径 / 目录 / null」归一化为目录；无法判定时返回 null。
        /// </summary>
        public static string? NormalizeToDirectory(string? solutionPath)
        {
            if (string.IsNullOrEmpty(solutionPath))
                return null;

            try
            {
                if (File.Exists(solutionPath))
                    return Path.GetDirectoryName(solutionPath);
                if (Directory.Exists(solutionPath))
                    return solutionPath;
            }
            catch { }

            return null;
        }
    }
}
