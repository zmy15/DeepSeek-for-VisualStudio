using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace DeepSeek_v4_for_VisualStudio.Services.IdeContext
{
    /// <summary>
    /// 当前 Git 仓库状态提供器（P1-A 扩展）。
    ///
    /// 用户提问时由 View 在注入 IDE 活动文本的位置取 Git 状态：
    /// 当前分支、最新提交（短 SHA + 首行消息）；工作区向上找不到 .git 时注入“仓库不存在”。
    /// 为避免在 UI 线程等待 git 子进程，提供器采用「短时缓存 + 后台刷新」：
    /// 命中缓存立即返回，过期或换工作区时由线程池重新采集，采集失败静默降级。
    /// </summary>
    public sealed class GitContextProvider
    {
        private const int GitTimeoutMilliseconds = 2000;

        /// <summary>缓存有效期（毫秒）。命中期间不启动任何 git 子进程。</summary>
        private const int CacheTtlMilliseconds = 5000;

        private readonly Func<string, string, string?>? _gitRunner;

        /// <summary>保护缓存字段与刷新标志，供 UI 线程与后台刷新线程并发访问。</summary>
        private readonly object _cacheLock = new object();

        /// <summary>缓存对应的解决方案/工作区键；工作区切换后旧缓存不得复用。</summary>
        private string? _cachedWorkspaceKey;

        /// <summary>最近一次采集并格式化的 Git 注入块；null 表示该工作区无内容可注入。</summary>
        private string? _cachedBlock;

        /// <summary>最近一次缓存更新的 <see cref="Environment.TickCount"/> 时间戳（毫秒）。</summary>
        private int _cachedAtTick;

        /// <summary>是否有后台刷新正在进行，避免短时间内重复排队多个 git 子进程。</summary>
        private bool _refreshInProgress;

        /// <summary>
        /// 创建提供器。测试可传入自定义执行器，避免依赖真实 git 子进程；
        /// 生产环境不传，走 <see cref="RunGitProcess"/>。
        /// </summary>
        public GitContextProvider(Func<string, string, string?>? gitRunner = null)
        {
            _gitRunner = gitRunner;
        }

        /// <summary>
        /// 非阻塞地获取 Git 注入块：命中缓存立即返回，未命中返回 null 并触发一次后台采集。
        /// </summary>
        /// <param name="solutionPath">解决方案文件路径或打开的文件夹路径。</param>
        /// <returns>可直接拼进 volatile 块的 Git 文本；首次调用或工作区刚切换时可能为 null。</returns>
        /// <remarks>
        /// 该方法由 UI 线程在每轮问答前调用，因此绝不等待 git 子进程；
        /// 采集由 <see cref="RefreshCache"/> 在线程池完成，避免 issue #139 同类 UI 线程阻塞。
        /// </remarks>
        public string? GetGitContextBlock(string? solutionPath)
        {
            string workspaceKey = NormalizeWorkspaceKey(solutionPath);
            int now = Environment.TickCount;

            string? cachedBlock;
            bool startRefresh = false;

            lock (_cacheLock)
            {
                bool sameWorkspace = string.Equals(_cachedWorkspaceKey, workspaceKey, StringComparison.OrdinalIgnoreCase);
                cachedBlock = sameWorkspace ? _cachedBlock : null;

                // TickCount 约 24.9 天回绕，差值为负按“已过期”处理，宁可多刷新一次也不返回陈旧数据
                int elapsed = unchecked(now - _cachedAtTick);
                bool expired = !sameWorkspace || elapsed < 0 || elapsed >= CacheTtlMilliseconds;

                if (expired && !_refreshInProgress)
                {
                    _refreshInProgress = true;
                    startRefresh = true;
                }
            }

            if (startRefresh)
                System.Threading.ThreadPool.QueueUserWorkItem(_ => RefreshCache(workspaceKey, solutionPath));

            return cachedBlock;
        }

        /// <summary>
        /// 采集当前 Git 状态。
        /// </summary>
        /// <param name="solutionPath">解决方案文件路径或打开的文件夹路径；为 null 时回退到当前目录。</param>
        public GitContextSnapshot Capture(string? solutionPath)
        {
            string searchRoot = ResolveWorkspaceRoot(solutionPath)
                ?? Directory.GetCurrentDirectory();
            string? gitRoot = FindGitRoot(searchRoot);

            if (gitRoot == null)
            {
                return new GitContextSnapshot
                {
                    IsRepository = false,
                    RootPath = searchRoot,
                    CapturedAt = DateTime.Now,
                };
            }

            string? branch = GetCurrentBranch(gitRoot);
            string? head = RunGit(gitRoot, "log -1 --format=\"%h %s\"");

            return new GitContextSnapshot
            {
                IsRepository = true,
                RootPath = gitRoot,
                Branch = string.IsNullOrWhiteSpace(branch) ? null : branch,
                HeadSummary = string.IsNullOrWhiteSpace(head) ? null : head!.Trim(),
                CapturedAt = DateTime.Now,
            };
        }

        /// <summary>
        /// 格式化为注入 volatile 块的文本；快照为空或采集失败时返回 null（调用方跳过注入）。
        /// </summary>
        public string? BuildPromptBlock(GitContextSnapshot? state)
        {
            if (state == null || !state.HasContent) return null;

            if (!state.IsRepository)
            {
                return "[Git Context]\nGit: repository not present";
            }

            var sb = new StringBuilder(128);
            sb.AppendLine("[Git Context]");
            if (!string.IsNullOrWhiteSpace(state.Branch))
                sb.Append("Git Branch: ").AppendLine(state.Branch!);
            if (!string.IsNullOrWhiteSpace(state.HeadSummary))
                sb.Append("Git HEAD: ").AppendLine(state.HeadSummary!);
            return sb.ToString().TrimEnd();
        }

        private string? GetCurrentBranch(string gitRoot)
        {
            string? symbolic = RunGit(gitRoot, "symbolic-ref --short -q HEAD");
            if (!string.IsNullOrWhiteSpace(symbolic))
                return symbolic.Trim();

            string? sha = RunGit(gitRoot, "rev-parse --short HEAD");
            return string.IsNullOrWhiteSpace(sha) ? null : "detached HEAD at " + sha.Trim();
        }

        private static string? ResolveWorkspaceRoot(string? solutionPath)
        {
            if (string.IsNullOrWhiteSpace(solutionPath)) return null;
            if (Directory.Exists(solutionPath))
                return Path.GetFullPath(solutionPath);

            string? dir = Path.GetDirectoryName(solutionPath);
            return string.IsNullOrWhiteSpace(dir) ? null : Path.GetFullPath(dir);
        }

        private static string? FindGitRoot(string startDir)
        {
            string? current;
            try
            {
                current = Path.GetFullPath(startDir);
            }
            catch
            {
                return null;
            }

            while (!string.IsNullOrEmpty(current))
            {
                string marker = Path.Combine(current, ".git");
                if (Directory.Exists(marker) || File.Exists(marker))
                    return current;

                string? parent = Path.GetDirectoryName(current);
                if (parent == null || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent;
            }

            return null;
        }

        /// <summary>
        /// 在线程池上采集 Git 状态并刷新缓存；任何失败都只降级为空块，不影响主流程。
        /// </summary>
        /// <param name="workspaceKey">发起刷新时的工作区键，写入缓存时保持一致，避免错配到其他工作区。</param>
        /// <param name="solutionPath">原始解决方案路径，用于真实采集。</param>
        /// <remarks>后台线程不允许未处理异常，因此整体包在 try/catch 内，并总是释放刷新标志。</remarks>
        private void RefreshCache(string workspaceKey, string? solutionPath)
        {
            try
            {
                string? block = BuildPromptBlock(Capture(solutionPath));
                int now = Environment.TickCount;

                lock (_cacheLock)
                {
                    _cachedWorkspaceKey = workspaceKey;
                    _cachedBlock = block;
                    _cachedAtTick = now;
                }

                Logger.Debug($"[GitContext] 后台刷新完成: workspace={workspaceKey}, hasBlock={block != null}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[GitContext] 后台刷新失败: {ex.Message}");
            }
            finally
            {
                lock (_cacheLock)
                {
                    _refreshInProgress = false;
                }
            }
        }

        /// <summary>
        /// 把解决方案路径归一化为缓存键；空路径使用空串，保证「无工作区」也能被缓存。
        /// </summary>
        private static string NormalizeWorkspaceKey(string? solutionPath)
            => string.IsNullOrWhiteSpace(solutionPath) ? string.Empty : solutionPath.Trim();

        private string? RunGit(string workDir, string arguments)
            => _gitRunner != null
                ? _gitRunner(workDir, arguments)
                : RunGitProcess(workDir, arguments);

        internal static string? RunGitProcess(string workDir, string arguments)
        {
            try
            {
                using var process = new Process();
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = arguments,
                    WorkingDirectory = workDir,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };

                var output = new StringBuilder();
                var error = new StringBuilder();
                process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data != null) output.AppendLine(e.Data);
                };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data != null) error.AppendLine(e.Data);
                };

                if (!process.Start()) return null;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                if (!process.WaitForExit(GitTimeoutMilliseconds))
                {
                    try { process.Kill(); } catch { }
                    return null;
                }

                // 第二次 WaitForExit 确保异步事件读取完成（.NET Framework 建议）。
                process.WaitForExit();

                return string.IsNullOrWhiteSpace(output.ToString()) ? null : output.ToString().TrimEnd();
            }
            catch
            {
                return null;
            }
        }
    }
}
