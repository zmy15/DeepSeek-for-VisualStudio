using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services.BuiltInTools;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// RequestHandoffTool 的 editSteps 参数测试：
/// 覆盖解析重排、步数不设上限、空标题过滤、缺省保持 null 及 schema 结构。
/// </summary>
public class RequestHandoffToolTests
{
    #region Helpers

    /// <summary>
    /// 构造一次完整的工具调用参数；传入 editSteps 时附加该键（否则模拟未传）。
    /// </summary>
    private static Dictionary<string, JsonElement> BuildArgs(
        JsonElement? editSteps = null,
        JsonElement? gitState = null,
        JsonElement? exploredFindings = null)
    {
        var args = new Dictionary<string, JsonElement>
        {
            ["targetAgent"] = JsonSerializer.SerializeToElement("Edit"),
            ["reason"] = JsonSerializer.SerializeToElement("测试移交"),
            ["taskDescription"] = JsonSerializer.SerializeToElement("执行测试任务"),
        };

        if (editSteps.HasValue)
            args["editSteps"] = editSteps.Value;

        if (gitState.HasValue)
            args["gitState"] = gitState.Value;

        if (exploredFindings.HasValue)
            args["exploredFindings"] = exploredFindings.Value;

        return args;
    }

    /// <summary>
    /// 执行工具并返回捕获到的 HandoffRequest（参数合法时工具必然调用移交处理器）。
    /// </summary>
    private static async Task<HandoffRequest> RunExecuteAsync(Dictionary<string, JsonElement> args)
    {
        HandoffRequest? captured = null;
        var tool = new RequestHandoffTool(request =>
        {
            captured = request;
            return Task.CompletedTask;
        });

        await tool.ExecuteAsync(args, null);
        return captured!;
    }

    #endregion

    #region Execute — editSteps 解析

    /// <summary>2 项 editSteps 正常解析：Index 从 1 顺序重排，标题与描述保留。</summary>
    [Fact]
    public async Task Execute_WithEditSteps_ParsesAndReindexes()
    {
        var args = BuildArgs(JsonSerializer.SerializeToElement(new[]
        {
            new { title = "步骤一", description = "修改 A 文件" },
            new { title = "步骤二", description = "补充测试" },
        }));

        var request = await RunExecuteAsync(args);

        var steps = request.EditSteps;
        steps.Should().NotBeNull();
        var parsed = steps!;
        parsed.Should().HaveCount(2);
        parsed[0].Index.Should().Be(1);
        parsed[0].Title.Should().Be("步骤一");
        parsed[0].Description.Should().Be("修改 A 文件");
        parsed[0].Status.Should().Be(AgentStepStatus.Pending);
        parsed[0].RequiresApproval.Should().BeFalse();
        parsed[1].Index.Should().Be(2);
        parsed[1].Title.Should().Be("步骤二");
        parsed[1].Description.Should().Be("补充测试");
    }

    /// <summary>超过 4 项 editSteps 不再被截断：全部保留且 Index 从 1 连续。</summary>
    [Fact]
    public async Task Execute_WithMoreThanFourEditSteps_KeepsAllSteps()
    {
        var args = BuildArgs(JsonSerializer.SerializeToElement(new[]
        {
            new { title = "S1" },
            new { title = "S2" },
            new { title = "S3" },
            new { title = "S4" },
            new { title = "S5" },
            new { title = "S6" },
        }));

        var request = await RunExecuteAsync(args);

        var steps = request.EditSteps;
        steps.Should().NotBeNull();
        var parsed = steps!;
        parsed.Should().HaveCount(6, "步数上限已放开为「2 步以上」");
        parsed[0].Title.Should().Be("S1");
        parsed[5].Title.Should().Be("S6");
        parsed.Select(s => s.Index).Should().Equal(1, 2, 3, 4, 5, 6);
    }

    /// <summary>标题为纯空白的项被过滤，剩余项 Index 仍从 1 连续。</summary>
    [Fact]
    public async Task Execute_WithBlankTitleStep_FiltersItOut()
    {
        var args = BuildArgs(JsonSerializer.SerializeToElement(new[]
        {
            new { title = "   " },
            new { title = "有效步骤" },
        }));

        var request = await RunExecuteAsync(args);

        var steps = request.EditSteps;
        steps.Should().NotBeNull();
        var parsed = steps!;
        parsed.Should().HaveCount(1);
        parsed[0].Index.Should().Be(1);
        parsed[0].Title.Should().Be("有效步骤");
    }

    /// <summary>未传 editSteps 时 EditSteps 保持 null（既有调用方行为不变）。</summary>
    [Fact]
    public async Task Execute_WithoutEditSteps_LeavesNull()
    {
        var args = BuildArgs();

        var request = await RunExecuteAsync(args);

        request.EditSteps.Should().BeNull();
    }

    /// <summary>chainBack=true 透传到 HandoffRequest，供执行循环完成后返回源 Agent。</summary>
    [Fact]
    public async Task Execute_WithChainBack_ParsesTrue()
    {
        var args = BuildArgs();
        args["chainBack"] = JsonSerializer.SerializeToElement(true);

        var request = await RunExecuteAsync(args);

        request.ChainBack.Should().BeTrue();
    }

    #endregion

    #region Execute — gitState 解析

    /// <summary>gitState 完整快照解析：分支、HEAD、干净状态与 refs 映射透传到 HandoffRequest。</summary>
    [Fact]
    public async Task Execute_WithGitState_ParsesSnapshot()
    {
        var gitState = JsonSerializer.SerializeToElement(new
        {
            branch = "master",
            headSha = "4c22e6e",
            isClean = true,
            refs = new Dictionary<string, string>
            {
                ["master"] = "4c22e6e",
                ["origin/master"] = "4c22e6e",
                ["fix/agent-request-redundancy"] = "157f7fa",
            },
        });
        var args = BuildArgs(gitState: gitState);

        var request = await RunExecuteAsync(args);

        var snapshot = request.GitState;
        snapshot.Should().NotBeNull();
        snapshot!.Branch.Should().Be("master");
        snapshot.HeadSha.Should().Be("4c22e6e");
        snapshot.IsClean.Should().BeTrue();
        snapshot.CapturedAtUtc.Should().NotBeNull();
        snapshot.Refs.Should().HaveCount(3);
        snapshot.Refs!["origin/master"].Should().Be("4c22e6e");
        snapshot.Refs!["fix/agent-request-redundancy"].Should().Be("157f7fa");
    }

    /// <summary>gitState 为空对象时视为未提供，保持 null，避免目标 Agent 收到空状态。</summary>
    [Fact]
    public async Task Execute_WithEmptyGitState_LeavesNull()
    {
        var args = BuildArgs(gitState: JsonSerializer.SerializeToElement(new { }));

        var request = await RunExecuteAsync(args);

        request.GitState.Should().BeNull();
    }

    /// <summary>未传 gitState 时保持 null（既有调用方行为不变）。</summary>
    [Fact]
    public async Task Execute_WithoutGitState_LeavesNull()
    {
        var args = BuildArgs();

        var request = await RunExecuteAsync(args);

        request.GitState.Should().BeNull();
    }

    /// <summary>工具 schema 暴露可选 chainBack 布尔参数。</summary>
    [Fact]
    public void GetDefinition_IncludesChainBackSchema()
    {
        var tool = new RequestHandoffTool(_ => Task.CompletedTask);

        var schema = JsonSerializer.SerializeToElement(tool.GetDefinition().Function.Parameters);

        schema.TryGetProperty("properties", out var properties).Should().BeTrue();
        properties.TryGetProperty("chainBack", out var chainBack).Should().BeTrue();
        chainBack.GetProperty("type").GetString().Should().Be("boolean");
    }

    #endregion

    #region Execute — exploredFindings 归一化

    /// <summary>
    /// exploredFindings 只传空白字符时应归一为 null：
    /// 空串会让 Plan 误判为「已有探索结论」而跳过必要的探索。
    /// </summary>
    [Fact]
    public async Task Execute_WithWhitespaceExploredFindings_NormalizesToNull()
    {
        var args = BuildArgs(exploredFindings: JsonSerializer.SerializeToElement("   "));

        var request = await RunExecuteAsync(args);

        request.ExploredFindings.Should().BeNull();
    }

    /// <summary>exploredFindings 传正常文本时保留内容并去掉首尾空白。</summary>
    [Fact]
    public async Task Execute_WithExploredFindings_TrimsValue()
    {
        var args = BuildArgs(exploredFindings: JsonSerializer.SerializeToElement(
            "  AuthService.cs:42 处理登录；UserRepository.cs 查询用户  "));

        var request = await RunExecuteAsync(args);

        request.ExploredFindings.Should().Be("AuthService.cs:42 处理登录；UserRepository.cs 查询用户");
    }

    #endregion

    #region Schema

    /// <summary>
    /// exploredFindings 是可选参数：schema 必须暴露它，但不能放进 required。
    /// </summary>
    [Fact]
    public void GetDefinition_ExploredFindingsIsOptional()
    {
        var tool = new RequestHandoffTool(_ => Task.CompletedTask);

        var schema = JsonSerializer.SerializeToElement(tool.GetDefinition().Function.Parameters);

        schema.GetProperty("properties").TryGetProperty("exploredFindings", out _)
            .Should().BeTrue();
        schema.GetProperty("required")
            .EnumerateArray()
            .Select(item => item.GetString())
            .Should().Equal("targetAgent", "reason", "taskDescription");
    }

    /// <summary>工具定义 schema 中包含 editSteps 数组参数（不限步数、items.required=[title]）。</summary>
    [Fact]
    public void GetDefinition_IncludesEditStepsSchema()
    {
        var tool = new RequestHandoffTool(_ => Task.CompletedTask);

        var schema = JsonSerializer.SerializeToElement(tool.GetDefinition().Function.Parameters);

        schema.TryGetProperty("properties", out var properties).Should().BeTrue();
        properties.TryGetProperty("editSteps", out var editSteps).Should().BeTrue();
        editSteps.GetProperty("type").GetString().Should().Be("array");
        // 步骤数改为「2 步以上」：不再声明 maxItems，否则多步计划会被静默截断
        editSteps.TryGetProperty("maxItems", out _).Should().BeFalse("editSteps 不应再限制步数上限");
        editSteps.GetProperty("items").GetProperty("required")[0].GetString().Should().Be("title");
    }

    /// <summary>工具定义 schema 中包含可选 gitState 对象参数。</summary>
    [Fact]
    public void GetDefinition_IncludesGitStateSchema()
    {
        var tool = new RequestHandoffTool(_ => Task.CompletedTask);

        var schema = JsonSerializer.SerializeToElement(tool.GetDefinition().Function.Parameters);

        schema.TryGetProperty("properties", out var properties).Should().BeTrue();
        properties.TryGetProperty("gitState", out var gitState).Should().BeTrue();
        gitState.GetProperty("type").GetString().Should().Be("object");
        gitState.GetProperty("properties").TryGetProperty("refs", out _).Should().BeTrue();
    }

    #endregion
}
