using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Services.BuiltInTools
{
    /// <summary>
    /// multi_replace_string_in_file 工具 — 批量字符串替换。
    /// 委托给 ReplaceStringInFileTool 逐条执行。
    /// </summary>
    public class MultiReplaceStringInFileTool : BuiltInToolBase
    {
        private readonly ReplaceStringInFileTool _singleReplacer = new();

        /// <summary>
        /// StagedEditWorkspace 引用（可选注入），传递给内部 ReplaceStringInFileTool。
        /// </summary>
        public Services.Editing.StagedEditWorkspace? Workspace
        {
            set => _singleReplacer.Workspace = value;
        }

        public override string Name => "multi_replace_string_in_file";

        public override ToolDefinition GetDefinition()
        {
            return new ToolDefinition
            {
                Type = "function",
                Function = new ToolFunction
                {
                    Name = "multi_replace_string_in_file",
                    Description = L["tool.multi_replace_string_in_file.desc"],
                    Parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            replacements = new
                            {
                                type = "array",
                                items = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        filePath = new { type = "string", description = LocalizationService.Instance["tool.multiReplace.param.filePath"] },
                                        oldString = new { type = "string", description = LocalizationService.Instance["tool.multiReplace.param.oldString"] },
                                        newString = new { type = "string", description = LocalizationService.Instance["tool.multiReplace.param.newString"] },
                                        lineRange = new
                                        {
                                            type = "string",
                                            description = LocalizationService.Instance["tool.replaceString.param.lineRange"]
                                        }
                                    },
                                    required = new[] { "filePath", "oldString", "newString" }
                                },
                                description = LocalizationService.Instance["tool.multiReplace.param.replacements"]
                            },
                            lineRange = new
                            {
                                type = "string",
                                description = LocalizationService.Instance["tool.multiReplace.param.lineRange"]
                            }
                        },
                        required = new[] { "replacements" }
                    }
                }
            };
        }

        public override string GetDisplayText(Dictionary<string, JsonElement> args)
        {
            int count = 0;
            if (args.TryGetValue("replacements", out var repsElement)
                && repsElement.ValueKind == JsonValueKind.Array)
                count = repsElement.GetArrayLength();
            return count > 0
                ? LocalizationService.Instance.Format("tool.multiReplace.batchEditCount", count)
                : LocalizationService.Instance["tool.multiReplace.batchEdit"];
        }

        public override string GetResultSummary(string toolResult)
        {
            if (string.IsNullOrEmpty(toolResult)) return LocalizationService.Instance["tool.common.noResult"];
            if (toolResult.StartsWith("Error: ")) return toolResult;
            if (toolResult.Contains("成功") || toolResult.Contains("success"))
                return LocalizationService.Instance["tool.multiReplace.editComplete"];
            return LocalizationService.Instance["tool.multiReplace.editDone"];
        }

        public override async Task<string> ExecuteAsync(Dictionary<string, JsonElement> args, string? workspaceRoot)
        {
            if (!args.TryGetValue("replacements", out var element) ||
                element.ValueKind != JsonValueKind.Array)
                return LocalizationService.Instance["tool.multiReplace.missingReplacements"];

            string commonLineRange = GetStringArg(args, "lineRange");

            // 收集全部替换项并按解析后的文件路径分组（可跨多个文件）；
            // 校验通过前不做任何写入，避免中途失败后留下“改了一半”的状态。
            var pending = new List<(string FilePath, Dictionary<string, JsonElement> Args, string LineRange)>();
            var targetFiles = new List<string>(); // 保持首次出现顺序，供回滚与状态快照输出
            var targetFileSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int invalidCount = 0;
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    invalidCount++;
                    continue;
                }

                var singleArgs = new Dictionary<string, JsonElement>();
                foreach (var prop in item.EnumerateObject())
                    singleArgs[prop.Name] = prop.Value;

                string filePath = GetStringArg(singleArgs, "filePath");
                string oldStr = GetStringArg(singleArgs, "oldString");

                if (string.IsNullOrEmpty(filePath) || string.IsNullOrEmpty(oldStr))
                {
                    invalidCount++;
                    continue;
                }

                string resolvedPath = ResolvePath(filePath, workspaceRoot);
                if (targetFileSet.Add(resolvedPath))
                    targetFiles.Add(resolvedPath);

                string itemLineRange = GetStringArg(singleArgs, "lineRange");
                pending.Add((
                    resolvedPath,
                    singleArgs,
                    string.IsNullOrWhiteSpace(itemLineRange)
                        ? commonLineRange
                        : itemLineRange));
            }

            var results = new List<string>();
            int successCount = 0;
            int failCount = invalidCount;

            // 捕获批量前每个目标文件的快照，任一条替换失败时逐文件整体回滚，
            // 让 AI 面对的是确定状态而非部分生效。
            var snapshots = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in targetFiles)
                snapshots[path] = await _singleReplacer.ReadCurrentContentAsync(path);

            // 用各自文件的替换前内容统一预检 lineRange，越界时不写入任何文件直接失败。
            foreach (var (filePath, _, lineRange) in pending)
            {
                string? before = snapshots[filePath];
                if (before == null)
                    continue;

                var rangeResult = ReplaceStringInFileTool.ResolveSearchRange(
                    before.Replace("\r\n", "\n").Replace("\r", "\n"),
                    lineRange);
                if (!rangeResult.Success)
                    return rangeResult.Error!;
            }

            foreach (var (filePath, singleArgs, lineRange) in pending)
            {
                string result = await _singleReplacer.ApplyReplacementAsync(
                    singleArgs, workspaceRoot, lineRange);
                results.Add($"{Path.GetFileName(filePath)}: {result}");
                if (result.StartsWith("Error: ") || result.StartsWith("Timeout: ")) failCount++;
                else successCount++;
            }

            string summary = $"multi_replace_string_in_file: success {successCount}, fail {failCount}";
            string detail = summary + "\n" + string.Join("\n", results);

            if (failCount > 0 || targetFiles.Count == 0)
            {
                // 逐文件回滚到批量前的快照；单个文件回滚异常不阻断其它文件。
                foreach (string path in targetFiles)
                {
                    string? before = snapshots[path];
                    if (before == null)
                        continue;

                    try
                    {
                        await _singleReplacer.RestoreFileContentAsync(path, before);
                    }
                    catch (Exception ex)
                    {
                        detail += "\n" + $"Rollback failed: {Path.GetFileName(path)} — {ex.Message}";
                    }
                }

                foreach (string path in targetFiles)
                    detail += "\n" + await _singleReplacer.BuildCurrentStateSnapshotAsync(path);
                return detail;
            }

            return detail;
        }
    }
}
