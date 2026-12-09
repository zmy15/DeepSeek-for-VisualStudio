using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using DeepSeek_v4_for_VisualStudio.Services.BuiltInTools;
using System.Collections.Generic;
using System.Text.Json;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// UpdateTaskProgressTool 单元测试 — 覆盖 ops 结构操作解析、stepId 定位、
/// 拒绝原因原样透传、返回体步骤清单拼接，以及 EditAgent 侧的索引重算与进度推进。
/// </summary>
public class UpdateTaskProgressToolTests
{
    #region Helpers

    /// <summary>
    /// 构造工具实例，并记录处理器收到的请求。
    /// </summary>
    /// <param name="captured">收集处理器收到的更新请求。</param>
    /// <param name="rejection">处理器返回的拒绝原因；null 表示应用成功。</param>
    /// <param name="stepsTable">处理器回填的步骤清单，用于验证返回体拼接。</param>
    /// <returns>工具实例。</returns>
    private static UpdateTaskProgressTool CreateTool(
        out List<TaskProgressUpdate> captured,
        string? rejection = null,
        string? stepsTable = null)
    {
        var received = new List<TaskProgressUpdate>();
        captured = received;

        return new UpdateTaskProgressTool(update =>
        {
            update.StepsTable = stepsTable;
            received.Add(update);
            return Task.FromResult(rejection);
        });
    }

    /// <summary>
    /// 把工具参数的 JSON 文本解析为 <see cref="ExecuteAsync"/> 需要的字典。
    /// </summary>
    /// <param name="json">单层 JSON 对象文本。</param>
    /// <returns>属性名到 JSON 元素的映射。</returns>
    private static Dictionary<string, JsonElement> ParseArgs(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var args = new Dictionary<string, JsonElement>();
        foreach (var property in doc.RootElement.EnumerateObject())
            args[property.Name] = property.Value.Clone();
        return args;
    }

    #endregion

    #region Definition

    [Fact]
    public void GetDefinition_ExposesOpsArrayWithBothKinds()
    {
        var tool = CreateTool(out _);

        string parameters = JsonSerializer.Serialize(tool.GetDefinition().Function.Parameters);

        parameters.Should().Contain("\"ops\"");
        parameters.Should().Contain("\"add\"");
        parameters.Should().Contain("\"remove\"");
        parameters.Should().Contain("\"afterStepId\"");
    }

    #endregion

    #region Argument Parsing

    [Fact]
    public async Task ExecuteAsync_MissingBothArrays_ReturnsMissingParameterError()
    {
        var tool = CreateTool(out var captured);

        string result = await tool.ExecuteAsync(new Dictionary<string, JsonElement>(), null);

        result.Should().Be(LocalizationService.Instance["tool.updateTaskProgress.missingSteps"]);
        captured.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_StepIdWithoutIndex_IsAccepted()
    {
        // stepId 是稳定身份：模型可以只给 stepId 而不写 index
        var tool = CreateTool(out var captured);

        await tool.ExecuteAsync(
            ParseArgs("{\"steps\":[{\"stepId\":\"abc12345\",\"status\":\"completed\"}]}"), null);

        captured.Should().ContainSingle();
        captured[0].Items.Should().ContainSingle()
            .Which.StepId.Should().Be("abc12345");
        captured[0].Items[0].Index.Should().Be(0);
    }

    [Fact]
    public async Task ExecuteAsync_OpsAddAndRemove_AreParsedInOrder()
    {
        var tool = CreateTool(out var captured);

        await tool.ExecuteAsync(ParseArgs(
            "{\"ops\":[" +
            "{\"op\":\"add\",\"title\":\"补充单元测试\",\"afterStepId\":\"a1\"}," +
            "{\"op\":\"remove\",\"stepId\":\"b2\"}]}"), null);

        captured.Should().ContainSingle();
        var ops = captured[0].Ops;
        ops.Should().HaveCount(2);

        ops[0].Kind.Should().Be(TaskStepOpKind.Add);
        ops[0].Title.Should().Be("补充单元测试");
        ops[0].AfterStepId.Should().Be("a1");
        ops[0].Status.Should().Be(AgentStepStatus.Pending);

        ops[1].Kind.Should().Be(TaskStepOpKind.Remove);
        ops[1].StepId.Should().Be("b2");
    }

    [Theory]
    [InlineData("{\"op\":\"remove\"}", false)]                              // 缺 stepId
    [InlineData("{\"op\":\"remove\",\"stepId\":\"a1\"}", true)]
    [InlineData("{\"op\":\"delete\",\"stepId\":\"a1\"}", true)]             // delete 别名
    [InlineData("{\"op\":\"add\"}", false)]                                 // 缺 title
    [InlineData("{\"op\":\"add\",\"title\":\"补充测试\"}", true)]
    [InlineData("{\"op\":\"unknown\",\"title\":\"x\"}", false)]             // 未知操作
    public void TryParseOp_EnforcesRequiredFields(string itemJson, bool expected)
    {
        using var doc = JsonDocument.Parse(itemJson);

        bool parsed = UpdateTaskProgressTool.TryParseOp(doc.RootElement, out _);

        parsed.Should().Be(expected);
    }

    [Fact]
    public async Task ExecuteAsync_InvalidOpItems_AreSkippedWithoutAbortingValidOnes()
    {
        // 容错策略与 steps 一致：非法项跳过，有效项照常应用
        var tool = CreateTool(out var captured);

        await tool.ExecuteAsync(ParseArgs(
            "{\"ops\":[" +
            "{\"op\":\"add\"}," +
            "{\"op\":\"add\",\"title\":\"有效步骤\"}]}"), null);

        captured.Should().ContainSingle();
        captured[0].Ops.Should().ContainSingle()
            .Which.Title.Should().Be("有效步骤");
    }

    [Fact]
    public async Task ExecuteAsync_NoValidItems_ReturnsNoValidItemsError()
    {
        var tool = CreateTool(out var captured);

        string result = await tool.ExecuteAsync(
            ParseArgs("{\"steps\":[{\"status\":\"completed\"}]}"), null);

        result.Should().Be(LocalizationService.Instance["tool.updateTaskProgress.noValidItems"]);
        captured.Should().BeEmpty();
    }

    #endregion

    #region Result Composition

    [Fact]
    public async Task ExecuteAsync_HandlerRejection_IsReturnedVerbatim()
    {
        // 应用层拒绝（越界、上限、执行中不可删等）必须原样回给模型，
        // 伪装成成功会让模型以为面板已更新而不再修正。
        const string rejection = "Error: update_task_progress: 测试拒绝原因";
        var tool = CreateTool(out _, rejection);

        string result = await tool.ExecuteAsync(
            ParseArgs("{\"ops\":[{\"op\":\"remove\",\"stepId\":\"a1\"}]}"), null);

        result.Should().Be(rejection);
    }

    [Fact]
    public async Task ExecuteAsync_StepsTable_IsAppendedToSuccessResult()
    {
        var tool = CreateTool(out _, stepsTable: "a1b2c3d4 | 1 | completed | 修改数据模型");

        string result = await tool.ExecuteAsync(
            ParseArgs("{\"steps\":[{\"index\":1,\"status\":\"completed\"}]}"), null);

        result.Should().Contain(LocalizationService.Instance["tool.updateTaskProgress.stepsTableHeader"]);
        result.Should().Contain("a1b2c3d4 | 1 | completed | 修改数据模型");
    }

    [Fact]
    public void GetDisplayText_WithOps_UsesMixedText()
    {
        var tool = CreateTool(out _);

        string text = tool.GetDisplayText(ParseArgs(
            "{\"steps\":[{\"index\":1,\"status\":\"completed\"}]," +
            "\"ops\":[{\"op\":\"remove\",\"stepId\":\"a1\"}]}"));

        text.Should().Be(LocalizationService.Instance.Format(
            "tool.updateTaskProgress.displayTextMixed", 1, 1));
    }

    #endregion

    #region EditAgent Index And Progress

    [Fact]
    public void ReindexSteps_MakesIndicesContiguous()
    {
        var plan = new AgentTaskPlan
        {
            Steps =
            {
                new AgentStep { Index = 5, Title = "A" },
                new AgentStep { Index = 7, Title = "B" },
                new AgentStep { Index = 9, Title = "C" },
            },
        };

        EditAgent.ReindexSteps(plan);

        plan.Steps[0].Index.Should().Be(1);
        plan.Steps[1].Index.Should().Be(2);
        plan.Steps[2].Index.Should().Be(3);
    }

    [Fact]
    public void AdvanceCurrentStepIndex_IgnoresIndexPositionDrift()
    {
        // Index 与列表位置刻意不一致（模拟运行时增删后未重编号的历史数据）：
        // 进度必须按列表顺序推进，而不能把 Index 当作起始偏移。
        var plan = new AgentTaskPlan
        {
            Steps =
            {
                new AgentStep { Index = 5, Title = "A", Status = AgentStepStatus.Completed },
                new AgentStep { Index = 7, Title = "B", Status = AgentStepStatus.Completed },
                new AgentStep { Index = 9, Title = "C", Status = AgentStepStatus.Pending },
            },
        };

        EditAgent.AdvanceCurrentStepIndexToLastFinished(plan);

        plan.CurrentStepIndex.Should().Be(7);
    }

    [Fact]
    public void AdvanceCurrentStepIndex_StopsAtFirstPending()
    {
        // 补一步待执行步骤后进度回退：不能因为后面有已完成步骤就跳过它
        var plan = new AgentTaskPlan
        {
            Steps =
            {
                new AgentStep { Index = 1, Title = "A", Status = AgentStepStatus.Pending },
                new AgentStep { Index = 2, Title = "B", Status = AgentStepStatus.Completed },
            },
        };

        EditAgent.AdvanceCurrentStepIndexToLastFinished(plan);

        plan.CurrentStepIndex.Should().Be(0);
    }

    #endregion
}