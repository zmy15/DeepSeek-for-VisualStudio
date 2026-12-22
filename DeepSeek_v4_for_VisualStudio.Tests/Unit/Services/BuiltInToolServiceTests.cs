using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using DeepSeek_v4_for_VisualStudio.Services.BuiltInTools;
using System.Collections.Concurrent;
using System.Text.Json;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// BuiltInToolService 单元测试 — 测试工具注册中心、过滤、执行和静态方法。
/// </summary>
public class BuiltInToolServiceTests
{
    #region Tool Registration

    [Fact]
    public void Constructor_RegistersAllTools()
    {
        var service = new BuiltInToolService();

        var defs = service.GetFilteredToolDefinitions(null);

        defs.Should().HaveCount(31);
        defs.Select(d => d.Function.Name).Should().Contain("get_file_symbols");
        defs.Select(d => d.Function.Name).Should().Contain("get_file_comments");
        defs.Select(d => d.Function.Name).Should().Contain("get_current_time");
        defs.Select(d => d.Function.Name).Should().Contain("list_skills");
        defs.Select(d => d.Function.Name).Should().Contain("run_tests");
        defs.Select(d => d.Function.Name).Should().Contain("update_task_progress");
        defs.Select(d => d.Function.Name).Should().Contain("abandon_plan");
    }

    [Fact]
    public void Constructor_InitializesToolResultCompactor()
    {
        var service = new BuiltInToolService();

        service.ToolResultCompactor.Should().NotBeNull();
    }

    #region Web Search Toggle

    [Fact]
    public void WebSearchEnabled_DefaultOff_ExcludesToolFromToolSet()
    {
        var service = new BuiltInToolService();

        service.WebSearchEnabled.Should().BeFalse();
        service.GetFullToolDefinitions()
            .Select(d => d.Function.Name)
            .Should().NotContain("web_search");
    }

    [Fact]
    public void WebSearchEnabled_On_AddsToolToToolSet()
    {
        var service = new BuiltInToolService { WebSearchEnabled = true };

        service.GetFullToolDefinitions()
            .Select(d => d.Function.Name)
            .Should().Contain("web_search");
    }

    [Fact]
    public void WebSearchEnabled_OffAgain_RemovesToolFromToolSet()
    {
        var service = new BuiltInToolService { WebSearchEnabled = true };
        service.WebSearchEnabled = false;

        service.GetFullToolDefinitions()
            .Select(d => d.Function.Name)
            .Should().NotContain("web_search");
    }

    [Fact]
    public async Task ExecuteBuiltInToolAsync_WebSearchDisabled_ReturnsDisabledMessage()
    {
        var service = new BuiltInToolService();

        var result = await service.ExecuteBuiltInToolAsync("web_search", "{\"query\":\"test\"}");

        result.Should().NotBeNull();
        result.Should().Contain("Error:");
        result.Should().Contain("web_search");
    }

    #endregion

    [Fact]
    public void GetFilteredToolDefinitions_WithWhitelist_ReturnsOnlyAllowed()
    {
        var service = new BuiltInToolService();
        var allowed = new List<string> { "read_file", "list_dir", "grep_search" };

        var defs = service.GetFilteredToolDefinitions(allowed);

        defs.Should().HaveCount(3);
        defs.Select(d => d.Function.Name).Should().BeEquivalentTo("read_file", "list_dir", "grep_search");
    }

    [Fact]
    public void GetFilteredToolDefinitions_WithEmptyWhitelist_ReturnsAll()
    {
        var service = new BuiltInToolService();

        var defs = service.GetFilteredToolDefinitions(new List<string>());

        defs.Should().HaveCount(31);
    }

    [Fact]
    public void GetFilteredToolDefinitions_WithNull_ReturnsAll()
    {
        var service = new BuiltInToolService();

        var defs = service.GetFilteredToolDefinitions(null);

        defs.Should().HaveCount(31);
    }

    [Theory]
    [InlineData("deepseek-v4-pro", false)]
    [InlineData("deepseek-v4-flash-vision-exp", true)]
    public void GetFilteredToolDefinitions_IncludesVisionCaptureToolsOnlyForVisionModels(
        string model,
        bool expectedVisible)
    {
        var service = new BuiltInToolService
        {
            ApiService = new DeepSeekProvider("test-key", model, isVision: expectedVisible)
        };

        var defs = service.GetFilteredToolDefinitions(AskAgent.AskTools.ToList());

        defs.Any(d => d.Function.Name == "capture_window")
            .Should().Be(expectedVisible);
        defs.Any(d => d.Function.Name == "capture_webpage")
            .Should().Be(expectedVisible);
    }

    #endregion

    #region IsBuiltInTool

    [Theory]
    [InlineData("list_dir", true)]
    [InlineData("read_file", true)]
    [InlineData("file_search", true)]
    [InlineData("grep_search", true)]
    [InlineData("get_file_symbols", true)]
    [InlineData("get_file_comments", true)]
    [InlineData("get_errors", true)]
    [InlineData("get_current_time", true)]
    [InlineData("list_skills", true)]
    [InlineData("load_skill", true)]
    [InlineData("read_skill_resource", true)]
    [InlineData("fetch_webpage", true)]
    [InlineData("web_search", true)]
    [InlineData("capture_window", true)]
    [InlineData("capture_webpage", true)]
    [InlineData("build_solution", true)]
    [InlineData("run_tests", true)]
    [InlineData("replace_string_in_file", true)]
    [InlineData("multi_replace_string_in_file", true)]
    [InlineData("create_file", true)]
    [InlineData("delete_file", true)]
    [InlineData("apply_patch", true)]
    [InlineData("create_directory", true)]
    [InlineData("run_in_terminal", true)]
    [InlineData("get_terminal_output", true)]
    [InlineData("VisualStudio_askQuestions", true)]
    [InlineData("unknown_tool", false)]
    [InlineData("github_repo", false)]
    [InlineData("semantic_search", false)]
    public void IsBuiltInTool_ReturnsCorrectResult(string toolName, bool expected)
    {
        BuiltInToolService.IsBuiltInTool(toolName).Should().Be(expected);
    }

    [Fact]
    public async Task ExecuteBuiltInToolAsync_CaptureWindow_NonVisionModel_ReturnsModelRequirement()
    {
        var service = new BuiltInToolService
        {
            ApiService = new DeepSeekProvider("test-key", "deepseek-v4-pro")
        };

        var result = await service.ExecuteBuiltInToolAsync("capture_window", "{}");

        result.Should().Contain("Error:").And.Contain("capture_window");
    }

    [Fact]
    public void UpdateFileReadCache_StoresLatestContent()
    {
        var service = new BuiltInToolService();
        var path = Path.Combine(Path.GetTempPath(), "agent-memory-test.cs");

        service.UpdateFileReadCache(new[]
        {
            new KeyValuePair<string, string>(path, "latest content"),
        });

        service.GetFileReadCacheSnapshot()[path].Should().Be("latest content");
    }

    [Fact]
    public void ResetConversationState_ClearsRoundAndFileCache()
    {
        var service = new BuiltInToolService();
        var path = Path.Combine(Path.GetTempPath(), "agent-round-reset-test.cs");
        service.CurrentRound = 987;
        service.CurrentBranchKey = "branch-1";
        service.UpdateFileReadCache(new[]
        {
            new KeyValuePair<string, string>(path, "cached content"),
        });

        service.ResetConversationState();

        service.CurrentRound.Should().Be(0);
        service.CurrentBranchKey.Should().BeNull();
        service.GetFileReadCacheSnapshot().Should().BeEmpty();
    }

    [Fact]
    public void BuildEventsSink_CountsProjectLevelSuccesses()
    {
        var sink = new BuildService.BuildEventsSink();

#pragma warning disable VSTHRD010 // 单元测试直接调用事件接收器，不访问真实 VS COM 对象
        sink.UpdateSolution_ProjectUpdateDone(1, 0, 0, "Project A");
        sink.UpdateSolution_ProjectUpdateDone(1, 0, 0, "Project B");
        sink.UpdateSolution_Done(1, 0, 0);
#pragma warning restore VSTHRD010

        sink.GetBuildResult(out var succeeded, out var failed, out var cancelled);

        succeeded.Should().Be(2);
        failed.Should().Be(0);
        cancelled.Should().Be(0);
    }

    #endregion

    #region Static GetBuiltInToolDefinitions

    [Fact]
    public void GetBuiltInToolDefinitions_ReturnsAllBuiltInTools()
    {
        var defs = BuiltInToolService.GetBuiltInToolDefinitions();

        defs.Select(d => d.Function.Name).Should().Contain("web_search");
        defs.Should().HaveCount(defs.Select(d => d.Function.Name).Distinct().Count());
    }

    [Fact]
    public void GetBuiltInToolDefinitions_AllHaveTypeFunction()
    {
        var defs = BuiltInToolService.GetBuiltInToolDefinitions();

        defs.Should().AllSatisfy(d => d.Type.Should().Be("function"));
    }

    [Fact]
    public void GetBuiltInToolDefinitions_AllHaveNonEmptyName()
    {
        var defs = BuiltInToolService.GetBuiltInToolDefinitions();

        defs.Should().AllSatisfy(d => d.Function.Name.Should().NotBeNullOrEmpty());
    }

    #endregion

    #region Tool Execution

    [Fact]
    public async Task ExecuteBuiltInToolAsync_UnknownTool_ReturnsNull()
    {
        var service = new BuiltInToolService();

        var result = await service.ExecuteBuiltInToolAsync("nonexistent_tool", "{}");

        result.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteBuiltInToolAsync_ListDir_NoPath_ReturnsError()
    {
        var service = new BuiltInToolService();

        var result = await service.ExecuteBuiltInToolAsync("list_dir", "{}");

        result.Should().NotBeNull();
        result.Should().Contain("Error: ");
    }

    [Fact]
    public async Task ExecuteBuiltInToolAsync_CreateDirectory_ValidPath_Succeeds()
    {
        var service = new BuiltInToolService();
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_mkdir_{Guid.NewGuid():N}");

        try
        {
            var args = JsonSerializer.Serialize(new { dirPath = tempDir });
            var result = await service.ExecuteBuiltInToolAsync("create_directory", args);

            result.Should().NotBeNull();
            result.Should().NotContain("Error: ");
            Directory.Exists(tempDir).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir);
        }
    }

    [Fact]
    public async Task ExecuteBuiltInToolAsync_ReadFile_NonexistentFile_ReturnsError()
    {
        var service = new BuiltInToolService();
        var args = JsonSerializer.Serialize(new { filePath = @"C:\nonexistent_file_xyz123.txt" });

        var result = await service.ExecuteBuiltInToolAsync("read_file", args);

        result.Should().NotBeNull();
        result.Should().Contain("Error: ");
    }

    [Fact]
    public async Task ExecuteBuiltInToolAsync_GetTerminalOutput_NoId_ReturnsError()
    {
        var service = new BuiltInToolService();

        var result = await service.ExecuteBuiltInToolAsync("get_terminal_output", "{}");

        result.Should().NotBeNull();
        result.Should().Contain("Error: ");
    }

    #endregion

    #region GetToolCallDisplayText

    [Fact]
    public void GetToolCallDisplayText_ListDir_ReturnsFormattedText()
    {
        var args = JsonSerializer.Serialize(new { path = @"C:\test" });

        var text = BuiltInToolService.GetToolCallDisplayText("list_dir", args);

        text.Should().Contain("test");
    }

    [Fact]
    public void GetToolCallDisplayText_ReadFile_ReturnsFormattedText()
    {
        var args = JsonSerializer.Serialize(new { filePath = @"C:\test\Program.cs" });

        var text = BuiltInToolService.GetToolCallDisplayText("read_file", args);

        text.Should().Contain("Program.cs");
    }

    [Fact]
    public void GetToolCallDisplayText_UnknownTool_ReturnsGenericText()
    {
        var text = BuiltInToolService.GetToolCallDisplayText("unknown_tool", "{}");

        text.Should().NotBeNullOrEmpty();
        text.Should().Contain("unknown_tool");
    }

    [Fact]
    public void GetToolCallDisplayText_InvalidJson_DoesNotThrow()
    {
        var text = BuiltInToolService.GetToolCallDisplayText("read_file", "not valid json");

        text.Should().NotBeNullOrEmpty();
    }

    #endregion

    #region GetToolResultSummary

    [Fact]
    public void GetToolResultSummary_EmptyResult_ReturnsEmptyIndicator()
    {
        var summary = BuiltInToolService.GetToolResultSummary("read_file", "");

        summary.Should().Be("（无返回结果）");
    }

    [Fact]
    public void GetToolResultSummary_ErrorResult_ReturnsErrorDirectly()
    {
        var summary = BuiltInToolService.GetToolResultSummary("read_file", "Error: 文件不存在");

        summary.Should().Be("Error: 文件不存在");
    }

    [Fact]
    public void GetToolResultSummary_BuildSuccess_ReturnsSuccessIndicator()
    {
        var summary = BuiltInToolService.GetToolResultSummary("build_solution", "构建成功！0 errors");

        summary.Should().Be("构建成功");
    }

    [Fact]
    public void GetToolResultSummary_UnknownTool_ReturnsTruncatedText()
    {
        var longResult = new string('x', 200);

        var summary = BuiltInToolService.GetToolResultSummary("unknown_tool", longResult);

        summary.Should().NotBeNullOrEmpty();
        summary.Length.Should().BeLessOrEqualTo(83); // 80 chars + "…"
    }

    #endregion

    #region FileReadCache

    [Fact]
    public void GetFileReadCacheSnapshot_InitiallyEmpty()
    {
        var service = new BuiltInToolService();

        var snapshot = service.GetFileReadCacheSnapshot();

        snapshot.Should().BeEmpty();
    }

    [Fact]
    public void InvalidateFileReadCache_DoesNotThrow()
    {
        var service = new BuiltInToolService();

        service.InvalidateFileReadCache(@"C:\nonexistent.txt");
        service.InvalidateFileReadCache(new[] { @"C:\a.txt", @"C:\b.txt" });

        // No exception means pass
    }

    #endregion
}
