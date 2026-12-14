using DeepSeek_v4_for_VisualStudio.Models;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Services.BuiltInTools
{
    /// <summary>
    /// abandon_plan 工具：Ask 判定用户明确放弃待执行计划时调用。
    /// 实际清理由 BaseAgent 写入 AgentContext.PlanAbandoned 后交由 View 统一处理。
    /// </summary>
    public sealed class AbandonPlanTool : BuiltInToolBase
    {
        public override string Name => "abandon_plan";

        public override ToolDefinition GetDefinition()
        {
            return new ToolDefinition
            {
                Type = "function",
                Function = new ToolFunction
                {
                    Name = Name,
                    Description = L["tool.abandon_plan.desc"],
                    Parameters = new
                    {
                        type = "object",
                        properties = new { },
                        required = new string[0],
                    },
                },
            };
        }

        public override Task<string> ExecuteAsync(
            Dictionary<string, JsonElement> args,
            string? workspaceRoot)
        {
            return Task.FromResult(L["tool.abandonPlan.confirmed"]);
        }

        public override string GetDisplayText(Dictionary<string, JsonElement> args)
            => L["tool.abandonPlan.display"];

        public override string GetResultSummary(string result)
            => L["tool.abandonPlan.result"];
    }
}
