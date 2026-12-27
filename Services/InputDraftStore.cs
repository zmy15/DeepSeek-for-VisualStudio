using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// 输入区草稿（输入框文本 + 待发送附件路径）的本地持久化存储。
    /// <para>
    /// 草稿此前只存在于控件的内存字典中：VS 不退出而面板被隐藏、或进程异常终止时，
    /// 用户没发出去的文本与附件就永久丢失。这里按「解决方案 + 会话 Id」落盘到
    /// <see cref="StoragePaths.DraftsDirectory"/>，与会话文件分开存放，不改动会话持久化格式。
    /// </para>
    /// </summary>
    internal static class InputDraftStore
    {
        /// <summary>草稿文件的序列化选项（读写共用，驼峰命名与项目其它存储保持一致）。</summary>
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            // 中文字符不转义，避免草稿文件里全是 \uXXXX
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        /// <summary>不带 BOM 的 UTF-8 编码（与 ChatPersistenceService 一致）。</summary>
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        /// <summary>
        /// 写入指定会话的草稿文件；文本与附件都为空时删除该文件（视为无草稿）。
        /// 所有异常都在内部兜住并记警告，不向调用方抛出。
        /// </summary>
        /// <param name="solutionPath">解决方案路径，决定草稿目录。</param>
        /// <param name="sessionId">会话 Id；为空时直接返回。</param>
        /// <param name="text">输入框文本。</param>
        /// <param name="filePaths">待发送附件路径列表，可为 null。</param>
        public static void Save(string? solutionPath, string? sessionId, string? text, IReadOnlyList<string>? filePaths)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return;

            try
            {
                string filePath = GetDraftFilePath(solutionPath, sessionId!);
                string content = text ?? string.Empty;

                // 文本与附件都为空时删文件而不是写空快照，
                // 否则重启后会把用户已经清空的草稿又恢复出来
                if (content.Length == 0 && (filePaths == null || filePaths.Count == 0))
                {
                    TryDeleteFile(filePath);
                    return;
                }

                string? directory = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                var payload = new InputDraftPayload
                {
                    Text = content,
                    FilePaths = filePaths != null ? new List<string>(filePaths) : new List<string>(),
                };

                File.WriteAllText(filePath, JsonSerializer.Serialize(payload, JsonOptions), Utf8NoBom);
            }
            catch (Exception ex)
            {
                // 草稿属于辅助数据，读写失败不能影响对话主流程
                Logger.Warn($"[会话] 草稿写盘失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 读取指定会话的草稿文件。
        /// </summary>
        /// <param name="solutionPath">解决方案路径。</param>
        /// <param name="sessionId">会话 Id；为空时按「无草稿」处理。</param>
        /// <param name="text">读到的输入框文本；无草稿时为空字符串。</param>
        /// <param name="filePaths">读到的附件路径列表；无草稿时为空列表。</param>
        /// <returns>确实读到非空草稿时返回 true；文件不存在、损坏或内容为空返回 false。</returns>
        public static bool TryLoad(string? solutionPath, string? sessionId, out string text, out List<string> filePaths)
        {
            text = string.Empty;
            filePaths = new List<string>();

            if (string.IsNullOrWhiteSpace(sessionId)) return false;

            try
            {
                string filePath = GetDraftFilePath(solutionPath, sessionId!);
                if (!File.Exists(filePath)) return false;

                var payload = JsonSerializer.Deserialize<InputDraftPayload>(
                    File.ReadAllText(filePath, Utf8NoBom), JsonOptions);
                if (payload == null) return false;

                text = payload.Text ?? string.Empty;
                filePaths = payload.FilePaths ?? new List<string>();
                return text.Length > 0 || filePaths.Count > 0;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[会话] 草稿读取失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 删除指定会话的草稿文件（会话被删除或草稿被发送/清空时调用）。
        /// </summary>
        /// <param name="solutionPath">解决方案路径。</param>
        /// <param name="sessionId">会话 Id；为空时忽略。</param>
        public static void Delete(string? solutionPath, string? sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return;

            try
            {
                TryDeleteFile(GetDraftFilePath(solutionPath, sessionId!));
            }
            catch (Exception ex)
            {
                Logger.Warn($"[会话] 草稿删除失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 删除某个解决方案的全部草稿（清空全部会话时连带清理）。
        /// </summary>
        /// <param name="solutionPath">解决方案路径。</param>
        public static void DeleteAll(string? solutionPath)
        {
            try
            {
                string directory = StoragePaths.DraftDirectory(solutionPath);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                    Logger.Info($"草稿目录已删除: {Path.GetFileName(directory)}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[会话] 删除草稿目录失败: {ex.Message}");
            }
        }

        /// <summary>计算某个会话草稿文件的绝对路径。</summary>
        /// <param name="solutionPath">解决方案路径。</param>
        /// <param name="sessionId">会话 Id。</param>
        /// <returns>草稿文件的绝对路径。</returns>
        private static string GetDraftFilePath(string? solutionPath, string sessionId)
            => StoragePaths.DraftFilePath(StoragePaths.DraftDirectory(solutionPath), sessionId);

        /// <summary>删除单个文件（不存在时忽略）。</summary>
        /// <param name="filePath">待删除文件路径。</param>
        private static void TryDeleteFile(string filePath)
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }

        /// <summary>草稿文件的序列化载体。</summary>
        private sealed class InputDraftPayload
        {
            /// <summary>输入框文本。</summary>
            public string Text { get; set; } = string.Empty;

            /// <summary>待发送附件路径列表，保留用户添加顺序。</summary>
            public List<string> FilePaths { get; set; } = new();
        }
    }
}
