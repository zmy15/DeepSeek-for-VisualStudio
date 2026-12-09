using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Services.BuiltInTools
{
    /// <summary>
    /// update_task_progress 工具 —— Edit Agent 专属的任务面板实时同步入口。
    /// <para>
    /// 替代此前「解析 AI 正文声明自动标记后续步骤完成」的正则推断方式：
    /// 那个机制无任何客观校验，连构建/测试步骤也会被静默跳过。
    /// 改为显式工具调用后，每一次状态变更都有明确的调用记录，可审计、可回放。
    /// </para>
    /// <para>
    /// 调用格式 (JSON):
    /// {
    ///   "steps": [
    ///     { "index": 2, "status": "completed", "summary": "已添加工具类" }
    ///   ]
    /// }
    /// </para>
    /// </summary>
    public class UpdateTaskProgressTool : BuiltInToolBase
    {
        /// <summary>
        /// 进度更新处理器：接收解析后的更新请求，由 Edit Agent 注入，
        /// 用于把状态写回 <see cref="AgentTaskPlan"/> 并触发任务面板刷新。
        /// </summary>
        private readonly Func<TaskProgressUpdate, Task<string?>> _progressHandler;

        /// <summary>
        /// 创建 UpdateTaskProgressTool 实例。
        /// </summary>
        /// <param name="progressHandler">
        /// 进度处理器：接收 <see cref="TaskProgressUpdate"/> 并应用到当前计划。
        /// 返回 null 表示已应用，非 null 为拒绝原因（越界、上限、执行中不可删等）。
        /// </param>
        /// <exception cref="ArgumentNullException">当 <paramref name="progressHandler"/> 为 null 时抛出。</exception>
        public UpdateTaskProgressTool(Func<TaskProgressUpdate, Task<string?>> progressHandler)
        {
            _progressHandler = progressHandler ?? throw new ArgumentNullException(nameof(progressHandler));
        }

        /// <summary>工具名称，与 Edit Agent 的 AllowedTools 白名单一致。</summary>
        public override string Name => "update_task_progress";

        /// <summary>
        /// 获取工具的 OpenAI Function Calling 定义。
        /// steps 数组不设上限：计划步骤数已不受 4 步限制，一次同步多个步骤属正常用法。
        /// </summary>
        /// <returns>工具定义对象。</returns>
        public override ToolDefinition GetDefinition()
        {
            return new ToolDefinition
            {
                Type = "function",
                Function = new ToolFunction
                {
                    Name = "update_task_progress",
                    Description = L["tool.updateTaskProgress.desc"],
                    Parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            steps = new
                            {
                                type = "array",
                                description = LocalizationService.Instance["tool.updateTaskProgress.param.steps"],
                                items = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        index = new
                                        {
                                            type = "integer",
                                            description = LocalizationService.Instance["tool.updateTaskProgress.param.steps.item.index"]
                                        },
                                        status = new
                                        {
                                            type = "string",
                                            @enum = new[] { "pending", "inProgress", "waitingApproval", "completed", "skipped", "failed" },
                                            description = LocalizationService.Instance["tool.updateTaskProgress.param.steps.item.status"]
                                        },
                                        summary = new
                                        {
                                            type = "string",
                                            description = LocalizationService.Instance["tool.updateTaskProgress.param.steps.item.summary"]
                                        },
                                        title = new
                                        {
                                            type = "string",
                                            description = LocalizationService.Instance["tool.updateTaskProgress.param.steps.item.title"]
                                        }
                                    },
                                    required = new[] { "index", "status" }
                                }
                            },
                            ops = new
                            {
                                type = "array",
                                description = LocalizationService.Instance["tool.updateTaskProgress.param.ops"],
                                items = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        op = new
                                        {
                                            type = "string",
                                            @enum = new[] { "add", "remove" },
                                            description = LocalizationService.Instance["tool.updateTaskProgress.param.ops.item.op"]
                                        },
                                        stepId = new
                                        {
                                            type = "string",
                                            description = LocalizationService.Instance["tool.updateTaskProgress.param.ops.item.stepId"]
                                        },
                                        afterStepId = new
                                        {
                                            type = "string",
                                            description = LocalizationService.Instance["tool.updateTaskProgress.param.ops.item.afterStepId"]
                                        },
                                        title = new
                                        {
                                            type = "string",
                                            description = LocalizationService.Instance["tool.updateTaskProgress.param.ops.item.title"]
                                        },
                                        description = new
                                        {
                                            type = "string",
                                            description = LocalizationService.Instance["tool.updateTaskProgress.param.ops.item.description"]
                                        },
                                        status = new
                                        {
                                            type = "string",
                                            @enum = new[] { "pending", "inProgress", "waitingApproval", "completed", "skipped", "failed" },
                                            description = LocalizationService.Instance["tool.updateTaskProgress.param.ops.item.status"]
                                        }
                                    },
                                    required = new[] { "op" }
                                }
                            }
                        }
                    }
                }
            };
        }

        /// <summary>
        /// 解析参数并把更新请求交给注入的处理器。
        /// </summary>
        /// <param name="args">工具调用参数，要求包含 steps 数组。</param>
        /// <param name="workspaceRoot">工作区根目录（本工具不涉及文件路径，忽略）。</param>
        /// <returns>面向模型的执行结果文本（成功条数或失败原因）。</returns>
        public override async Task<string> ExecuteAsync(Dictionary<string, JsonElement> args, string? workspaceRoot)
        {
            // steps 与 ops 二者其一即可：steps 走状态/文本更新，ops 走结构增删。
            bool hasSteps = args.TryGetValue("steps", out var stepsNode) && stepsNode.ValueKind == JsonValueKind.Array;
            bool hasOps = args.TryGetValue("ops", out var opsNode) && opsNode.ValueKind == JsonValueKind.Array;
            if (!hasSteps && !hasOps)
                return L["tool.updateTaskProgress.missingSteps"];

            var update = new TaskProgressUpdate();
            var seenIndices = new HashSet<int>();

            if (hasSteps)
            {
                foreach (var item in stepsNode.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;

                    int index = 0;
                    if (item.TryGetProperty("index", out var idxNode) && idxNode.ValueKind == JsonValueKind.Number)
                    {
                        // 非法数字（越界/小数）按无效项跳过，不中断其余更新
                        if (!idxNode.TryGetInt32(out index)) continue;
                    }

                    string stepId = ReadString(item, "stepId") ?? string.Empty;

                    // stepId 优先于 index：运行时增删会让 index 漂移，stepId 才是稳定身份
                    if (index <= 0 && string.IsNullOrEmpty(stepId)) continue;

                    string statusText = ReadString(item, "status") ?? string.Empty;
                    if (!TryParseStatus(statusText, out var status)) continue;

                    string summary = ReadString(item, "summary") ?? string.Empty;
                    string title = ReadString(item, "title") ?? string.Empty;

                    // 同一 stepId（或同一 index）重复出现时后者覆盖前者：以模型最后的表述为准
                    if (!string.IsNullOrEmpty(stepId))
                        update.Items.RemoveAll(i => i.StepId == stepId);
                    if (index > 0 && !seenIndices.Add(index))
                        update.Items.RemoveAll(i => i.Index == index);

                    update.Items.Add(new TaskProgressItem
                    {
                        StepId = string.IsNullOrEmpty(stepId) ? null : stepId,
                        Index = index,
                        Status = status,
                        Summary = string.IsNullOrEmpty(summary) ? null : summary,
                        Title = string.IsNullOrEmpty(title) ? null : title,
                    });
                }
            }

            if (hasOps)
            {
                foreach (var item in opsNode.EnumerateArray())
                {
                    // 非法项跳过而不中断：与 steps 的容错策略保持一致
                    if (TryParseOp(item, out var op))
                        update.Ops.Add(op);
                }
            }

            if (update.Items.Count == 0 && update.Ops.Count == 0)
                return L["tool.updateTaskProgress.noValidItems"];

            try
            {
                // 非 null 表示被应用层拒绝（越界、上限、执行中不可删等）。必须原样回给模型，
                // 不能伪装成成功：否则模型会以为面板已更新，不再修正自己的调用。
                string? rejection = await _progressHandler(update);
                if (!string.IsNullOrEmpty(rejection))
                    return rejection;

                int appliedCount = update.Items.Count + update.Ops.Count;
                Logger.Info($"[TaskProgress] 已同步 {appliedCount} 项: steps="
                    + string.Join(", ", update.Items.ConvertAll(i => $"{i.StepId ?? i.Index.ToString()}={i.Status}"))
                    + (update.Ops.Count > 0
                        ? " ops=" + string.Join(", ", update.Ops.ConvertAll(o => $"{o.Kind}:{o.StepId ?? o.Title}"))
                        : string.Empty));
                string result = L.Format("tool.updateTaskProgress.applied", appliedCount);

                // 附上最新清单：模型看不到后续步骤标题，没有这张表只能用 index 猜，
                // 而增删后 index 已漂移，猜错就会被应用层拒绝。
                if (!string.IsNullOrEmpty(update.StepsTable))
                    result += "\n\n" + L["tool.updateTaskProgress.stepsTableHeader"] + "\n" + update.StepsTable;

                return result;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[TaskProgress] 应用任务面板进度失败: {ex.Message}");
                return L.Format("tool.updateTaskProgress.failed", ex.Message);
            }
        }

        /// <summary>
        /// 把模型给出的状态字符串解析为 <see cref="AgentStepStatus"/>。
        /// 同时接受 camelCase、下划线与连字符写法（in_progress / in-progress），
        /// 因为不同模型对枚举参数的拼写习惯不一致。
        /// </summary>
        /// <param name="text">状态文本。</param>
        /// <param name="status">解析成功时返回对应状态。</param>
        /// <returns>解析成功返回 true；未知状态返回 false（调用方跳过该项）。</returns>
        internal static bool TryParseStatus(string? text, out AgentStepStatus status)
        {
            status = AgentStepStatus.Completed;
            if (string.IsNullOrWhiteSpace(text)) return false;

            string normalized = text.Trim()
                .Replace("_", string.Empty)
                .Replace("-", string.Empty)
                .Replace(" ", string.Empty)
                .ToLowerInvariant();

            switch (normalized)
            {
                case "pending":
                    status = AgentStepStatus.Pending;
                    return true;
                case "inprogress":
                case "running":
                case "active":
                    status = AgentStepStatus.InProgress;
                    return true;
                case "waitingapproval":
                case "waiting":
                    status = AgentStepStatus.WaitingApproval;
                    return true;
                case "completed":
                case "done":
                case "complete":
                case "finished":
                    status = AgentStepStatus.Completed;
                    return true;
                case "skipped":
                case "skip":
                    status = AgentStepStatus.Skipped;
                    return true;
                case "failed":
                case "fail":
                case "error":
                    status = AgentStepStatus.Failed;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 解析结构操作项（add / remove）。
        /// </summary>
        /// <param name="item">单个 ops 数组元素。</param>
        /// <param name="op">解析成功时返回对应操作。</param>
        /// <returns>解析成功返回 true；未知 op 或缺关键字段返回 false（调用方跳过该项）。</returns>
        internal static bool TryParseOp(JsonElement item, out TaskStepStructureOp op)
        {
            op = new TaskStepStructureOp();
            if (item.ValueKind != JsonValueKind.Object) return false;

            string opText = ReadString(item, "op")?.ToLowerInvariant() ?? string.Empty;
            switch (opText)
            {
                case "add":
                    op.Kind = TaskStepOpKind.Add;
                    break;
                case "remove":
                case "delete":
                    // delete 是模型常见的同义写法，直接接受而不让它浪费一轮重试
                    op.Kind = TaskStepOpKind.Remove;
                    break;
                default:
                    return false;
            }

            op.StepId = ReadString(item, "stepId");
            op.Title = ReadString(item, "title");
            op.Description = ReadString(item, "description");
            op.AfterStepId = ReadString(item, "afterStepId");

            // remove 必须有目标，add 必须有标题：缺了就无法执行，也没有可展示的文本
            if (op.Kind == TaskStepOpKind.Remove)
            {
                if (string.IsNullOrEmpty(op.StepId))
                    return false;
            }
            else if (string.IsNullOrEmpty(op.Title))
            {
                return false;
            }

            if (ReadString(item, "status") is string statusText
                && TryParseStatus(statusText, out var status))
            {
                op.Status = status;
            }

            return true;
        }

        /// <summary>
        /// 读取字符串属性并去除首尾空白。
        /// </summary>
        /// <param name="item">JSON 对象。</param>
        /// <param name="name">属性名。</param>
        /// <returns>非空字符串；属性缺失、非字符串或全空白时返回 null。</returns>
        private static string? ReadString(JsonElement item, string name)
        {
            if (!item.TryGetProperty(name, out var node) || node.ValueKind != JsonValueKind.String)
                return null;

            string? value = node.GetString()?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }

        /// <summary>生成人类可读的工具调用描述（聊天 UI 用）。</summary>
        /// <param name="args">工具调用参数。</param>
        /// <returns>形如「同步任务面板 (3 项)」的文本；含结构操作时附带操作数。</returns>
        public override string GetDisplayText(Dictionary<string, JsonElement> args)
        {
            int count = 0;
            if (args.TryGetValue("steps", out var stepsNode) && stepsNode.ValueKind == JsonValueKind.Array)
                count = stepsNode.GetArrayLength();

            int opCount = 0;
            if (args.TryGetValue("ops", out var opsNode) && opsNode.ValueKind == JsonValueKind.Array)
                opCount = opsNode.GetArrayLength();

            // 结构操作单独计数：聊天区需要让用户看出这次不只是改状态，而是改了计划本身
            if (opCount > 0)
                return L.Format("tool.updateTaskProgress.displayTextMixed", count, opCount);

            return count > 0
                ? L.Format("tool.updateTaskProgress.displayText", count)
                : L["tool.updateTaskProgress.displayTextGeneric"];
        }

        /// <summary>生成执行结果的简短摘要（聊天 UI 用）。</summary>
        /// <param name="toolResult">工具返回的原始结果文本。</param>
        /// <returns>本地化摘要文本。</returns>
        public override string GetResultSummary(string toolResult) => L["tool.updateTaskProgress.resultSummary"];
    }
}
