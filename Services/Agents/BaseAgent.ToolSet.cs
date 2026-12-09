using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.BuiltInTools;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Services.Agents
{
    /// <summary>
    /// <see cref="BaseAgent"/> 的 工具集与白名单 分部实现。
    /// 承载该职责域的成员，使主文件聚焦于 Agent 执行编排。
    /// </summary>
    public abstract partial class BaseAgent
    {
        /// <summary>Ask Agent 直接探索达到该次数后，追加一次非强制建议。</summary>
        internal const int AskDirectExplorationHintThreshold = 8;

        // ════════════════════════════════════════════════════════════════
        // MCP 工具自动分类：根据工具名前缀/关键词判断读写属性，
        // 使 MCP 导入的外部工具能自动匹配到合适的 Agent。
        // ════════════════════════════════════════════════════════════════

        /// <summary>已知内置工具名（MCP 同名工具会覆盖内置，不同名工具按分类注入）</summary>
        protected static readonly HashSet<string> KnownBuiltInToolNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "list_dir", "read_file", "file_search", "grep_search", "symbol_search", "get_file_symbols", "get_file_comments", "get_errors", "get_current_time",
            "fetch_webpage", "web_search", "capture_window", "capture_webpage", "build_solution",
            "run_tests",
            "replace_string_in_file", "multi_replace_string_in_file",
            "create_file", "delete_file", "apply_patch", "create_directory", "run_in_terminal",
            "get_terminal_output", "list_skills", "load_skill", "read_skill_resource",
            "VisualStudio_askQuestions", "runSubagent", "request_handoff", "update_task_progress",
            "git", "memory"
        };

        /// <summary>
        /// 文本生成阶段的只读工具白名单。Plan 与 Ask 的总结阶段共用。
        /// 提示词会要求模型不要主动调用工具，但误调用时仍可通过这些只读工具正常收尾。
        /// 含 runSubagent：这些阶段本身可能需要委派 Explore 补充探索。
        /// </summary>
        protected static List<string> CreateReadOnlyTextPhaseToolWhitelist()
        {
            return new List<string>
            {
                "runSubagent",
                "read_file",
                "grep_search",
                "file_search",
                "symbol_search",
                "get_file_symbols",
                "list_dir",
                "get_current_time",
                "memory",
            };
        }

        /// <summary>
        /// 终态收尾阶段的只读白名单（记忆判断、总结润色等子任务专用）。
        /// 相对 <see cref="CreateReadOnlyTextPhaseToolWhitelist"/> 去掉了 runSubagent：
        /// 这些是一次性的判定/润色子任务，不需要二次委派子代理再探索一遍代码库，
        /// 否则误调用时可能触发一次完整的 Explore（额外耗时与 token 开销）。
        /// </summary>
        protected static List<string> CreateReadOnlyFinalTaskToolWhitelist()
        {
            return new List<string>
            {
                "read_file",
                "grep_search",
                "file_search",
                "symbol_search",
                "get_file_symbols",
                "list_dir",
                "get_current_time",
                "memory",
            };
        }

        /// <summary>
        /// 按工具名反查哪些 Agent 的基白名单包含它。
        /// <para>
        /// 白名单拦截提示需要告诉模型「该工具在哪里可用」；否则模型只看到「不可用」，
        /// 不知道该移交给哪个 Agent，只能盲目重试或改用在手工具硬凑。
        /// </para>
        /// <para>
        /// 只查各 Agent 的<b>基白名单</b>，不含运行时阶段性收窄（如文本生成阶段的只读白名单），
        /// 因此结果表示「该工具在对应 Agent 中至少存在可用机会」，而不是「此刻一定可用」。
        /// MCP 工具不在任何静态列表中，此时返回 null，由调用方给出回退说明。
        /// </para>
        /// </summary>
        /// <param name="toolName">被拦截的工具名（大小写不敏感）。</param>
        /// <param name="excludeAgent">
        /// 当前 Agent 名称，用于从结果里剔除自身；传 null 表示不过滤。
        /// 必须剔除：当前 Agent 正是拒绝该工具的一方，若结果里仍出现它，
        /// 模型会看到「可用位置：当前 Agent」这种自相矛盾的提示而原地重试。
        /// </param>
        /// <returns>形如 "Build" 的可用位置文本；无任何 Agent 声明可用时返回 null。</returns>
        internal static string? DescribeToolAvailability(string toolName, string? excludeAgent = null)
        {
            if (string.IsNullOrWhiteSpace(toolName))
                return null;

            // 当前 Agent 自身不算「可用位置」：它正是刚刚拒绝该工具的一方
            bool NotSelf(string agent) => excludeAgent == null
                || !string.Equals(agent, excludeAgent, StringComparison.OrdinalIgnoreCase);

            // 按「移交优先顺序」排列：写类 Agent 在前，便于模型直接选定目标
            var owners = new List<string>(5);
            if (NotSelf("Edit") && ListContainsWhitelist(EditAgent.StepTools, toolName)) owners.Add("Edit");
            if (NotSelf("Build") && ListContainsWhitelist(BuildAgent.BuildTools, toolName)) owners.Add("Build");
            if (NotSelf("Plan") && ListContainsWhitelist(PlanAgent.PlanTools, toolName)) owners.Add("Plan");
            if (NotSelf("Ask") && ListContainsWhitelist(AskAgent.AskTools, toolName)) owners.Add("Ask");
            if (NotSelf("Explore") && ListContainsWhitelist(ExploreAgent.DefaultReadTools, toolName)) owners.Add("Explore");

            return owners.Count > 0 ? string.Join(", ", owners) : null;
        }

        /// <summary>
        /// 判断指定 Agent 的基白名单是否声明了某个工具。
        /// <para>
        /// 用于区分两种被拒原因：<b>当前 Agent 从未支持</b>该工具（只能交给其他 Agent），
        /// 与<b>只是被阶段规则临时收窄</b>（如 Edit 的验证许可按步骤判定，后续步骤可能恢复）。
        /// 后者不应提示「可用位置」：目标 Agent 未必能通过移交到达（Edit 步骤循环就没有 request_handoff）。
        /// </para>
        /// </summary>
        /// <param name="agentName">Agent 名称，大小写不敏感（Edit / Build / Plan / Ask / Explore）。</param>
        /// <param name="toolName">待查询的工具名。</param>
        /// <returns>该 Agent 的基白名单声明了此工具时返回 true。</returns>
        internal static bool AgentDeclaresTool(string agentName, string toolName)
        {
            if (string.IsNullOrWhiteSpace(agentName) || string.IsNullOrWhiteSpace(toolName))
                return false;

            // 与 DescribeToolAvailability 共用同一份「Agent → 基白名单」映射，避免两处判断分叉
            IEnumerable<string>? tools = agentName switch
            {
                var a when string.Equals(a, "Edit", StringComparison.OrdinalIgnoreCase) => EditAgent.StepTools,
                var a when string.Equals(a, "Build", StringComparison.OrdinalIgnoreCase) => BuildAgent.BuildTools,
                var a when string.Equals(a, "Plan", StringComparison.OrdinalIgnoreCase) => PlanAgent.PlanTools,
                var a when string.Equals(a, "Ask", StringComparison.OrdinalIgnoreCase) => AskAgent.AskTools,
                var a when string.Equals(a, "Explore", StringComparison.OrdinalIgnoreCase) => ExploreAgent.DefaultReadTools,
                _ => null,
            };

            return tools != null && ListContainsWhitelist(tools, toolName);
        }

        /// <summary>
        /// 判断某个工具名集合是否包含指定工具（大小写不敏感）。
        /// </summary>
        /// <param name="tools">Agent 的基白名单。</param>
        /// <param name="toolName">待查找的工具名。</param>
        /// <returns>包含时返回 true。</returns>
        private static bool ListContainsWhitelist(IEnumerable<string> tools, string toolName)
            => tools.Any(t => string.Equals(t, toolName, StringComparison.OrdinalIgnoreCase));

        /// <summary>读类 MCP 工具名前缀/关键词（分配给 ExploreAgent）</summary>
        private static readonly string[] ReadMcpPatterns =
        {
            "get_", "list_", "read_", "search_", "find_", "query_", "fetch_", "describe_",
            "browse_", "view_", "show_", "check_", "lookup_", "scan_", "export_", "download_",
            "pull_", "status_", "log_", "diff_", "print_", "display_"
        };

        /// <summary>单词语义读类工具名（不含下划线的完整匹配）</summary>
        private static readonly HashSet<string> ReadSingleWordNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "ocr", "recognize", "parse", "analyze", "validate", "resolve",
            "inspect", "identify", "detect", "ping", "whoami"
        };

        /// <summary>写类 MCP 工具名前缀/关键词（分配给 EditAgent / BuildAgent）</summary>
        private static readonly string[] WriteMcpPatterns =
        {
            "create_", "delete_", "update_", "write_", "run_", "execute_", "build_", "deploy_",
            "push_", "commit_", "apply_", "set_", "add_", "remove_", "edit_", "modify_",
            "install_", "publish_", "start_", "stop_", "restart_", "config_", "patch_",
            "merge_", "upload_", "save_", "insert_", "replace_"
        };

        /// <summary>
        /// 对 MCP 工具进行分类并返回应自动注入到指定 Agent 白名单的工具名。
        /// 仅返回不与内置工具重名的 MCP 工具。
        /// </summary>
        /// <param name="mcpManager">MCP 管理器（null 时返回空列表）</param>
        /// <param name="agentType">目标 Agent 类型</param>
        /// <returns>应自动注入的 MCP 工具名列表</returns>
        protected static List<string> GetAutoMcpToolNames(McpManagerService? mcpManager, AgentType agentType)
        {
            var result = new List<string>();
            if (mcpManager == null || mcpManager.AllTools.Count == 0)
                return result;

            bool wantRead = agentType == AgentType.Explore;
            bool wantWrite = agentType == AgentType.Edit || agentType == AgentType.Build;

            if (!wantRead && !wantWrite)
                return result; // Ask / Plan 不自动注入 MCP 工具

            foreach (var tool in mcpManager.AllTools)
            {
                // 跳过与内置工具同名的（已由 BuiltInToolService 统一管理，MCP 同名会覆盖内置）
                if (KnownBuiltInToolNames.Contains(tool.Name))
                    continue;

                bool isRead = IsReadMcpTool(tool);
                bool isWrite = IsWriteMcpTool(tool);

                if (wantRead && isRead)
                    result.Add(tool.Name);
                else if (wantWrite && isWrite)
                    result.Add(tool.Name);
                else if (wantRead && !isWrite)
                    // 只读 Agent：无法判断时默认归为只读（安全）
                    result.Add(tool.Name);
                // 写 Agent 仅在明确匹配写模式时才加入，无法判断时不加入（安全优先）
                // 如果 isRead && isWrite 同时为 true → 两个 Agent 都加上
            }

            return result;
        }

        /// <summary>
        /// 判断视觉模型下是否应禁用 OCR 工具（执行层判定）。
        /// 视觉模型直接读图，OCR 始终禁用。
        /// </summary>
        internal static bool ShouldSuppressOcrTools(bool isVisionModel, string? userMessage)
            => ToolClassifier.ShouldSuppressOcrTools(isVisionModel, userMessage);

        /// <summary>
        /// 构建完整工具集（不过滤白名单），用于 DeepSeek Prefix Cache 稳定。
        /// 常规工具调用统一发送此完整工具集，保持 tools JSON 不变。
        /// 明确不需要工具的辅助调用可通过 includeTools=false 完全省略工具字段。
        /// 工具调用由客户端按 Agent 白名单拦截。
        /// 
        /// 双重合并：优先通过 BuiltInToolService 获取（已合并内置+MCP），
        /// 同时兜底直接查询 McpManager 确保 MCP 工具不遗漏。
        /// </summary>
        protected List<ToolDefinition> BuildFullToolSet()
        {
            var fullSet = new List<ToolDefinition>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // ── MCP 定义只取一次：既用于兜底合并，也避免重复构建定义 ──
            var mcpDefs = McpManager != null && McpManager.AllTools.Count > 0
                ? McpManager.GetToolDefinitions()
                : null;

            if (BuiltInTools != null)
            {
                foreach (var def in BuiltInTools.GetFullToolDefinitions())
                {
                    // 注意：视觉模型的 OCR 工具不在此处剔除。
                    // 工具集必须保持稳定（缺失/新增都会改写请求前缀，打断 DeepSeek Prefix Cache），
                    // 视觉模式下改为在执行层禁用：模型仍能看到工具，但调用会被拒绝并收到明确指引。
                    fullSet.Add(def);
                    seenNames.Add(def.Function.Name);
                }
            }

            // ──  兜底合并：直接从 McpManager 获取 MCP 工具（防止 BuiltInToolService 的
            //    _mcpManager 引用因初始化时序问题而过时）──
            if (mcpDefs != null)
            {
                var addedNames = new List<string>();
                foreach (var def in mcpDefs)
                {
                    if (seenNames.Contains(def.Function.Name))
                        continue;

                    fullSet.Add(def);
                    seenNames.Add(def.Function.Name);
                    addedNames.Add(def.Function.Name);
                }
                if (addedNames.Count > 0)
                {
                    Logger.Info($"[Agent:{Definition.Name}] 兜底合并了 {addedNames.Count} 个 MCP 工具" +
                        $"（BuiltInToolService 未返回）: {string.Join(", ", addedNames)}");
                }
            }

            return fullSet;
        }

        /// <summary>
        /// 视觉模型下的 OCR 工具禁用判定。
        ///
        /// 该判定作用于<b>执行层</b>，而不是工具集：OCR 工具始终随完整工具集发送，
        /// 以保持请求前缀稳定（前缀缓存），视觉模型调用时直接拒绝并返回指引。
        /// 视觉模型直接读图，OCR 始终禁用。
        /// </summary>
        internal static bool ShouldBlockOcrToolExecution(
            string toolName, bool isVisionModel, string? userMessage)
            => ToolClassifier.ShouldBlockOcrToolExecution(toolName, isVisionModel, userMessage);

        /// <summary>
        /// 获取当前会话的完整工具集（缓存，避免重复构建）。
        /// 在 MCP 工具变更时调用 <see cref="InvalidateFullToolSetCache"/> 刷新。
        /// </summary>
        private List<ToolDefinition>? _cachedFullToolSet;

        /// <summary>
        /// 获取或构建缓存的完整工具集。
        /// </summary>
        protected List<ToolDefinition> GetFullToolSet()
        {
            if (_cachedFullToolSet == null)
            {
                _cachedFullToolSet = BuildFullToolSet();
            }
            return _cachedFullToolSet;
        }

        /// <summary>
        /// 使缓存的完整工具集失效（MCP 工具变更时调用）。
        /// </summary>
        public void InvalidateFullToolSetCache()
        {
            _cachedFullToolSet = null;
            Logger.Info($"[Agent:{Definition.Name}] 完整工具集缓存已失效（MCP 工具变更）");
        }

        private static bool IsReadMcpTool(McpTool tool)
        {
            // 前缀匹配
            foreach (var pattern in ReadMcpPatterns)
            {
                if (tool.Name.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            // 单词语义匹配（不含下划线的完整工具名）
            if (ReadSingleWordNames.Contains(tool.Name))
                return true;
            // 描述关键词辅助判断
            if (!string.IsNullOrEmpty(tool.Description))
            {
                var desc = tool.Description;
                if (desc.Contains("read", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("get", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("list", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("query", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("search", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("fetch", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("view", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("retrieve", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("recognize", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("ocr", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("scan", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("parse", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("extract", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("analyze", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("detect", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("identify", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("inspect", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("validate", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("resolve", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("lookup", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsWriteMcpTool(McpTool tool)
        {
            foreach (var pattern in WriteMcpPatterns)
            {
                if (tool.Name.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            // 描述关键词辅助判断
            if (!string.IsNullOrEmpty(tool.Description))
            {
                var desc = tool.Description;
                if (desc.Contains("create", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("delete", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("update", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("write", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("run", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("execute", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("modify", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("change", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("install", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("deploy", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("publish", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("push", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
