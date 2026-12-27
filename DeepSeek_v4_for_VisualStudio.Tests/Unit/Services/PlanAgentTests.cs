using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using System.IO;
using System.Text;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// PlanAgent 单元测试 — 测试 Agent 定义、工具集、ExploreAgent 注入、
/// BuildUnifiedDiscoveryPrompt、ExtractDiscoveryContextFromMessages、ExtractStepsFromPlanMarkdown、FormatPlanAsMarkdown。
/// </summary>
public class PlanAgentTests
{
    private readonly DeepSeekProvider _apiService;

    public PlanAgentTests()
    {
        _apiService = new DeepSeekProvider("test-api-key");
    }

    #region Constructor

    [Fact]
    public void Constructor_WithApiService_CreatesSuccessfully()
    {
        var agent = new PlanAgent(_apiService);

        agent.Should().NotBeNull();
        agent.Definition.Should().NotBeNull();
        agent.Definition.Type.Should().Be(AgentType.Plan);
    }

    [Fact]
    public void Constructor_WithNullApiService_ThrowsArgumentNullException()
    {
        Action act = () => new PlanAgent(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_CreatesInternalExploreAgent()
    {
        var agent = new PlanAgent(_apiService);

        agent.ExploreAgent.Should().NotBeNull();
        agent.ExploreAgent!.Definition.Type.Should().Be(AgentType.Explore);
    }

    #endregion

    #region Agent Definition

    [Fact]
    public void Definition_Name_IsPlan()
    {
        var agent = new PlanAgent(_apiService);

        agent.Definition.Name.Should().Be("Plan");
    }

    [Fact]
    public void Definition_AllowedTools_IncludesAskQuestions()
    {
        var agent = new PlanAgent(_apiService);

        agent.Definition.AllowedTools.Should().Contain("VisualStudio_askQuestions");
    }

    [Fact]
    public void Definition_AllowedTools_IncludesRunSubagent()
    {
        var agent = new PlanAgent(_apiService);

        agent.Definition.AllowedTools.Should().Contain("runSubagent");
    }

    [Fact]
    public void Definition_AllowedTools_IncludesFetchWebpage()
    {
        var agent = new PlanAgent(_apiService);

        agent.Definition.AllowedTools.Should().Contain("fetch_webpage");
    }

    [Fact]
    public void Definition_AllowedTools_IncludesSymbolSearch()
    {
        var agent = new PlanAgent(_apiService);

        agent.Definition.AllowedTools.Should().Contain("symbol_search");
        agent.Definition.AllowedTools.Should().Contain("get_current_time");
        agent.Definition.AllowedTools.Should().NotContain("get_file_comments");
    }

    [Fact]
    public void Definition_AllowedTools_DoesNotContainModifyTools()
    {
        var agent = new PlanAgent(_apiService);

        agent.Definition.AllowedTools.Should().NotContain("replace_string_in_file");
        agent.Definition.AllowedTools.Should().NotContain("create_file");
        agent.Definition.AllowedTools.Should().NotContain("run_in_terminal");
    }

    [Fact]
    public void Definition_SystemPrompt_IsNotEmpty()
    {
        var agent = new PlanAgent(_apiService);

        agent.Definition.SystemPrompt.Should().NotBeNullOrEmpty();
        agent.Definition.SystemPrompt.Should().Contain("Plan");
        agent.Definition.SystemPrompt.Should().Contain(
            global::DeepSeek_v4_for_VisualStudio.Services.AiPrompts.AgentConclusionStopRule);
    }

    [Fact]
    public void Definition_SystemPrompt_ContainsStepLimit()
    {
        var agent = new PlanAgent(_apiService);

        agent.Definition.SystemPrompt.Should().Contain("5");
        agent.Definition.SystemPrompt.Should().Contain("8");
    }

    [Fact]
    public void PlanPhasePrompts_DefineIndependentPhaseContracts()
    {
        var localization = global::DeepSeek_v4_for_VisualStudio.Services.LocalizationService.Instance;
        var discovery = localization["agent.plan.discoverySystemPrompt"];
        var alignment = localization["agent.plan.alignmentSystemPrompt"];
        var design = localization["agent.plan.designSystemPrompt"];
        var markdown = localization["agent.plan.markdownSystemPrompt"];

        discovery.Should().Contain("DONE");
        alignment.Should().Contain("Plan");
        alignment.Should().Contain("DONE");
        design.Should().Contain("Plan");
        design.Should().Contain("JSON");
        markdown.Should().Contain("Markdown");
        markdown.Should().Contain("JSON");
        discovery.Should().NotBe(alignment);
        alignment.Should().NotBe(design);
        design.Should().NotBe(markdown);
    }

    #endregion

    #region ExploreAgent Property

    [Fact]
    public void ExploreAgent_CanBeReplaced()
    {
        var agent = new PlanAgent(_apiService);
        var newExploreAgent = new ExploreAgent(_apiService);

        agent.ExploreAgent = newExploreAgent;

        agent.ExploreAgent.Should().Be(newExploreAgent);
    }

    [Fact]
    public void ExploreAgent_SettingToNull_AfterSet_DoesNotThrow()
    {
        var agent = new PlanAgent(_apiService);
        agent.ExploreAgent = new ExploreAgent(_apiService);

        Action act = () => agent.ExploreAgent = null;
        act.Should().NotThrow();

        agent.ExploreAgent.Should().BeNull();
    }

    #endregion

    #region BuildUnifiedDiscoveryPrompt

    [Fact]
    public void BuildUnifiedDiscoveryPrompt_IncludesUserMessage()
    {
        var context = new AgentContext();
        var userMessage = "实现用户认证模块";

        var result = BuildUnifiedDiscoveryPromptPublic(userMessage, context);

        result.Should().Contain("实现用户认证模块");
    }

    [Fact]
    public void BuildUnifiedDiscoveryPrompt_IncludesFirstExploreHint()
    {
        var context = new AgentContext();
        var userMessage = "改进性能";

        var result = BuildUnifiedDiscoveryPromptPublic(userMessage, context);

        result.Should().NotBeEmpty();
        result.Should().Contain("runSubagent");
    }

    [Fact]
    public void BuildUnifiedDiscoveryPrompt_IncludesWorkspaceRoot()
    {
        var context = new AgentContext
        {
            SolutionPath = @"D:\Code\MyProject",
        };
        var userMessage = "修复内存泄漏";

        var result = BuildUnifiedDiscoveryPromptPublic(userMessage, context);

        result.Should().Contain("D:\\Code\\MyProject");
    }

    [Fact]
    public void ResolveToolWorkspaceRoot_WithSolutionFile_ReturnsParentDirectory()
    {
        string workspace = Path.Combine(
            Path.GetTempPath(),
            "dsv-plan-root-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        string solutionPath = Path.Combine(workspace, "OrderDesk.slnx");
        File.WriteAllText(solutionPath, "<Solution />");

        try
        {
            var context = new AgentContext { SolutionPath = solutionPath };

            PlanAgent.ResolveToolWorkspaceRoot(context)
                .Should().Be(Path.GetFullPath(workspace));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    /// <summary>
    /// 移交方提供了探索结论时：注入结论原文，并改用「复用结论」引导，
    /// 不再下发首次探索提示（否则会引导模型重做移交前已完成的探索）。
    /// </summary>
    [Fact]
    public void BuildUnifiedDiscoveryPrompt_WithExploredFindings_InjectsFindingsAndReuseHint()
    {
        var localization = global::DeepSeek_v4_for_VisualStudio.Services.LocalizationService.Instance;
        var context = new AgentContext
        {
            ExploredFindings = "AuthService.cs 位于 Services 目录，登录入口在 LoginAsync",
        };

        var result = BuildUnifiedDiscoveryPromptPublic("为登录加上重试", context);

        result.Should().Contain(localization["agent.plan.exploredFindingsHeader"]);
        result.Should().Contain("AuthService.cs");
        result.Should().Contain(localization["agent.plan.discoveryReuseFindings"]);
        result.Should().NotContain(localization["agent.plan.discoveryFirstExplore"]);
    }

    /// <summary>未提供探索结论时：保持原有首次探索引导，且不出现复用结论的小节。</summary>
    [Fact]
    public void BuildUnifiedDiscoveryPrompt_WithoutExploredFindings_KeepsFirstExploreHint()
    {
        var localization = global::DeepSeek_v4_for_VisualStudio.Services.LocalizationService.Instance;
        var context = new AgentContext();

        var result = BuildUnifiedDiscoveryPromptPublic("为登录加上重试", context);

        result.Should().Contain(localization["agent.plan.discoveryFirstExplore"]);
        result.Should().NotContain(localization["agent.plan.discoveryReuseFindings"]);
        result.Should().NotContain(localization["agent.plan.exploredFindingsHeader"]);
    }

    /// <summary>
    /// 上一轮最终结论由 Plan 私有上下文统一承载，阶段提示词中不得再重复注入。
    /// </summary>
    [Fact]
    public void BuildUnifiedDiscoveryPrompt_WithPreviousTurnSummary_DoesNotDuplicateSummaryInStagePrompt()
    {
        const string previousConclusion = "已确认登录走 AuthService.LoginAsync，重试应由调用方控制";
        var context = new AgentContext
        {
            PreviousTurnSummary = previousConclusion,
        };

        var result = BuildUnifiedDiscoveryPromptPublic("按上面结论实现重试", context);

        result.Should().NotContain(previousConclusion);
    }

    /// <summary>没有上一轮总结时：不输出该小节，也不出现承接引导文案。</summary>
    [Fact]
    public void BuildUnifiedDiscoveryPrompt_WithoutPreviousTurnSummary_OmitsSummarySection()
    {
        var localization = global::DeepSeek_v4_for_VisualStudio.Services.LocalizationService.Instance;
        var context = new AgentContext();

        var result = BuildUnifiedDiscoveryPromptPublic("实现重试", context);

        result.Should().NotContain(localization["agent.plan.previousTurnSummaryHeader"]);
        result.Should().NotContain(localization["agent.plan.previousTurnSummaryHint"]);
    }

    #endregion

    #region ExtractDiscoveryContextFromMessages

    [Fact]
    public void ExtractDiscoveryContext_WithToolMessages_ExtractsContent()
    {
        var messages = new List<ChatApiMessage>
        {
            new() { Role = "system", Content = "System prompt" },
            new() { Role = "user", Content = "Explore the codebase" },
            new() { Role = "tool", Name = "runSubagent", Content = "Found: AuthService.cs handles login" },
            new() { Role = "tool", Name = "runSubagent", Content = "Found: UserRepository.cs" },
        };

        var result = ExtractDiscoveryContextFromMessagesPublic(messages);

        result.Should().Contain("AuthService.cs");
        result.Should().Contain("UserRepository.cs");
    }

    [Fact]
    public void ExtractDiscoveryContext_WithDirectReadMessages_ExtractsContent()
    {
        var messages = new List<ChatApiMessage>
        {
            new() { Role = "system", Content = "System" },
            new() { Role = "tool", Name = "read_file", Content = "file content" },
        };

        var result = ExtractDiscoveryContextFromMessagesPublic(messages);

        result.Should().Contain("read_file");
        result.Should().Contain("file content");
    }

    [Fact]
    public void IsExplorationToolResult_ForwardedReadOnlyResults_AreRecognized()
    {
        // 硬跳过已移除，但"有效只读探索结果"的判定仍用于提取发现上下文。
        var context = new AgentContext
        {
            ForwardedMessages = new List<ChatApiMessage>
            {
                new() { Role = "tool", Name = "read_file", Content = "file content" },
                new() { Role = "tool", Name = "grep_search", Content = "grep result" },
                new() { Role = "tool", Name = "symbol_search", Content = "symbol result" },
            },
        };

        context.ForwardedMessages.Count(PlanAgent.IsExplorationToolResult).Should().Be(3);
    }

    [Fact]
    public void IsExplorationToolResult_ErrorAndNonWhitelistResults_AreRejected()
    {
        var context = new AgentContext
        {
            ForwardedMessages = new List<ChatApiMessage>
            {
                new() { Role = "tool", Name = "read_file", Content = "ok" },
                new() { Role = "tool", Name = "read_file", Content = "Error: file not found" },
                new() { Role = "tool", Name = "write_file", Content = "written" },
                new() { Role = "assistant", Name = "read_file", Content = "text" },
            },
        };

        context.ForwardedMessages.Count(PlanAgent.IsExplorationToolResult).Should().Be(1);
    }

    [Fact]
    public void ExtractDiscoveryContext_EmptyMessages_ReturnsEmpty()
    {
        var messages = new List<ChatApiMessage>();

        var result = ExtractDiscoveryContextFromMessagesPublic(messages);

        result.Should().BeEmpty();
    }

    [Fact]
    public void ExtractDiscoveryContext_MultipleToolMessages_JoinsWithSeparator()
    {
        var messages = new List<ChatApiMessage>
        {
            new() { Role = "tool", Name = "runSubagent", Content = "Result A" },
            new() { Role = "tool", Name = "runSubagent", Content = "Result B" },
        };

        var result = ExtractDiscoveryContextFromMessagesPublic(messages);

        result.Should().Contain("Result A");
        result.Should().Contain("Result B");
        result.Should().Contain("---");
    }

    #endregion

    #region ExtractStepsFromPlanMarkdown

    [Fact]
    public void ExtractStepsFromPlanMarkdown_WithHeadingFormat_ExtractsAll()
    {
        var markdown = "# 实现计划\n\n### 步骤 1: 创建 User 和 AuthToken 模型\n定义数据模型类\n\n### 步骤 2: 实现 AuthService\n编写认证服务逻辑\n\n### 步骤 3: 编写单元测试\n为 AuthService 添加测试";

        var steps = ExtractStepsFromPlanMarkdownPublic(markdown);

        steps.Should().HaveCount(3);
        steps[0].Title.Should().Contain("User");
        steps[0].Index.Should().Be(1);
        steps[1].Title.Should().Contain("AuthService");
        steps[1].Index.Should().Be(2);
        steps[2].Title.Should().Contain("测试");
        steps[2].Index.Should().Be(3);
    }

    [Fact]
    public void ExtractStepsFromPlanMarkdown_WithEnglishStepFormat_ExtractsAll()
    {
        var markdown = "## Step 1: Create model classes\nDefine User and AuthToken\n\n## Step 2: Implement services\nWrite AuthService logic\n\n## Step 3: Add tests\nUnit tests for AuthService";

        var steps = ExtractStepsFromPlanMarkdownPublic(markdown);

        steps.Should().HaveCount(3);
        steps[0].Title.Should().Contain("model");
        steps[1].Title.Should().Contain("services");
        steps[2].Title.Should().Contain("tests");
    }

    [Fact]
    public void ExtractStepsFromPlanMarkdown_EmptyInput_ReturnsEmpty()
    {
        var steps = ExtractStepsFromPlanMarkdownPublic("");
        steps.Should().BeEmpty();

        var steps2 = ExtractStepsFromPlanMarkdownPublic(null!);
        steps2.Should().BeEmpty();
    }

    [Fact]
    public void ExtractStepsFromPlanMarkdown_NoSteps_ReturnsEmpty()
    {
        var markdown = "# 标题\n\n这里没有任何步骤。";

        var steps = ExtractStepsFromPlanMarkdownPublic(markdown);

        steps.Should().BeEmpty();
    }

    [Fact]
    public void ExtractStepsFromPlanMarkdown_WithAltFormat_ExtractsAll()
    {
        var markdown = "**步骤 1**: 重构认证中间件\n**步骤 2**: 添加 JWT 验证\n**步骤 3**: 更新错误处理";

        var steps = ExtractStepsFromPlanMarkdownPublic(markdown);

        steps.Should().HaveCount(3);
    }

    #endregion

    #region FormatPlanAsMarkdown

    [Fact]
    public void FormatPlanAsMarkdown_WithSteps_FormatsAllSteps()
    {
        var plan = new AgentTaskPlan
        {
            Title = "实现用户登录",
            Steps =
            {
                new AgentStep { Index = 1, Title = "创建 User 模型", Status = AgentStepStatus.Completed },
                new AgentStep { Index = 2, Title = "实现 AuthService", Status = AgentStepStatus.InProgress },
                new AgentStep { Index = 3, Title = "添加测试", Status = AgentStepStatus.Pending },
            },
        };

        var result = FormatPlanAsMarkdownPublic(plan);

        result.Should().Contain("实现用户登录");
        result.Should().Contain("创建 User 模型");
        result.Should().Contain("实现 AuthService");
        result.Should().Contain("添加测试");
    }

    [Fact]
    public void FormatPlanAsMarkdown_NoSteps_ShowsEmptyMessage()
    {
        var plan = new AgentTaskPlan { Title = "空计划" };

        var result = FormatPlanAsMarkdownPublic(plan);

        result.Should().Contain("空计划");
    }

    [Fact]
    public void FormatPlanAsMarkdown_IncludesStepCount()
    {
        var plan = new AgentTaskPlan
        {
            Title = "测试计划",
            Steps =
            {
                new AgentStep { Index = 1, Title = "步骤A" },
                new AgentStep { Index = 2, Title = "步骤B" },
                new AgentStep { Index = 3, Title = "步骤C" },
            },
        };

        var result = FormatPlanAsMarkdownPublic(plan);

        result.Should().Contain("3"); // step count
        result.Should().Contain("测试计划");
    }

    #endregion

    #region Logging Events

    [Fact]
    public void LogEntryAdded_FiresWhenExploreAgentLogs()
    {
        var agent = new PlanAgent(_apiService);

        AgentLogEntry? forwardedEntry = null;
        agent.LogEntryAdded += entry => forwardedEntry = entry;

        // Simulate ExploreAgent adding a log — PlanAgent should forward via LogEntryAdded
        RaiseLogEntryAddedPublic(agent.ExploreAgent!, new AgentLogEntry { Level = "INFO", Message = "探索完成" });

        forwardedEntry.Should().NotBeNull();
        forwardedEntry!.Message.Should().Be("探索完成");
        forwardedEntry!.Level.Should().Be("INFO");
    }

    #endregion

    // ──────────── Reflection helpers ────────────

    #region Plan Step Limit

    [Fact]
    public void BuildPlanCreationPrompt_RequestsAboutFiveStepsAndLimitsToEight()
    {
        var prompt = BuildPlanCreationPromptPublic("Implement the feature", new AgentContext());

        prompt.Should().Contain("5");
        prompt.Should().Contain("8");
    }

    [Fact]
    public void NormalizePlanStepLimit_MergesOverflowIntoEighthStep()
    {
        var plan = new AgentTaskPlan
        {
            Title = "Complex task",
            Steps = Enumerable.Range(1, 10).Select(index => new AgentStep
            {
                Index = index,
                Title = $"Step {index}",
                Description = $"Detail {index}",
                RequiresApproval = index == 9,
            }).ToList(),
        };

        var normalized = PlanAgent.NormalizePlanStepLimit(plan);

        normalized.Steps.Should().HaveCount(PlanAgent.MaxPlanStepCount);
        normalized.Steps.Select(step => step.Index).Should().Equal(Enumerable.Range(1, PlanAgent.MaxPlanStepCount));
        normalized.Steps.Take(7).Select(step => step.Title).Should().Equal(
            new[] { "Step 1", "Step 2", "Step 3", "Step 4", "Step 5", "Step 6", "Step 7" });
        normalized.Steps.Last().Description.Should().Contain("Detail 9").And.Contain("Detail 10");
        normalized.Steps.Last().RequiresApproval.Should().BeTrue();
    }

    #endregion

    #region 调整模式：步骤补丁与文档局部替换

    /// <summary>已执行步骤被 remove/update 时必须降级为保留原样，不能推翻已完成工作。</summary>
    [Fact]
    public void ApplyStepPatches_LocksCompletedStep()
    {
        var agent = new PlanAgent(_apiService);
        var plan = new AgentTaskPlan
        {
            Steps = new List<AgentStep>
            {
                new AgentStep
                {
                    StepId = "done1",
                    Index = 1,
                    Title = "已完成步骤",
                    Description = "d1",
                    Status = AgentStepStatus.Completed,
                },
            },
        };

        using var doc = System.Text.Json.JsonDocument.Parse(
            "{\"steps\":[{\"op\":\"remove\",\"stepId\":\"done1\"},{\"op\":\"update\",\"stepId\":\"done1\",\"title\":\"被改名\"}]}");

        int applied = agent.ApplyStepPatches(plan, doc.RootElement.GetProperty("steps"));

        applied.Should().Be(0);
        plan.Steps.Should().HaveCount(1);
        plan.Steps[0].StepId.Should().Be("done1");
        plan.Steps[0].Title.Should().Be("已完成步骤");
    }

    /// <summary>新增步骤追加到末尾并分配新的 StepId，原有步骤身份保持不变。</summary>
    [Fact]
    public void ApplyStepPatches_AddStep_AppendsNewStep()
    {
        var agent = new PlanAgent(_apiService);
        var plan = new AgentTaskPlan
        {
            Steps = new List<AgentStep>
            {
                new AgentStep { StepId = "s1", Index = 1, Title = "旧步骤" },
            },
        };

        using var doc = System.Text.Json.JsonDocument.Parse(
            "{\"steps\":[{\"op\":\"add\",\"title\":\"新增步骤\",\"description\":\"新增描述\"}]}");

        int applied = agent.ApplyStepPatches(plan, doc.RootElement.GetProperty("steps"));

        applied.Should().Be(1);
        plan.Steps.Should().HaveCount(2);
        plan.Steps[1].Title.Should().Be("新增步骤");
        plan.Steps[1].StepId.Should().NotBe("s1");
    }

    /// <summary>按锚点只替换目标章节，其余章节逐字保留。</summary>
    [Fact]
    public void ApplyMarkdownEdits_ReplacesSectionByAnchor()
    {
        string original = "## 功能\n旧内容\n\n## 方案\n保持不变\n";

        using var doc = System.Text.Json.JsonDocument.Parse(
            "{\"edits\":[{\"anchor\":\"## 功能\",\"replaceWith\":\"## 功能\\n新内容\"}]}");

        string updated = PlanAgent.ApplyMarkdownEdits(
            original, doc.RootElement.GetProperty("edits"), out int applied);

        applied.Should().Be(1);
        updated.Should().Contain("新内容");
        updated.Should().Contain("保持不变");
        updated.Should().NotContain("旧内容");
    }

    /// <summary>锚点不存在时跳过，原文档必须原样返回。</summary>
    [Fact]
    public void ApplyMarkdownEdits_MissingAnchor_KeepsOriginal()
    {
        string original = "## 功能\n旧内容\n";

        using var doc = System.Text.Json.JsonDocument.Parse(
            "{\"edits\":[{\"anchor\":\"## 不存在的章节\",\"replaceWith\":\"任意内容\"}]}");

        string updated = PlanAgent.ApplyMarkdownEdits(
            original, doc.RootElement.GetProperty("edits"), out int applied);

        applied.Should().Be(0);
        updated.Should().Be(original);
    }

    /// <summary>调整提示必须自带原计划、原文档与已确认结论，避免模型重新探索。</summary>
    [Fact]
    public void BuildPlanAdjustmentPrompt_IncludesPlanMarkdownAndFindings()
    {
        var context = new AgentContext
        {
            ExistingPlan = new AgentTaskPlan
            {
                Title = "旧计划标题",
                Steps = new List<AgentStep>
                {
                    new AgentStep { StepId = "s1", Index = 1, Title = "旧步骤标题" },
                },
            },
            ExistingPlanMarkdown = "## 功能\n旧文档内容",
            ExploredFindings = "AuthService 位于 Services 目录",
            CurrentUserContent = "把第 1 步拆成两步",
        };

        string prompt = PlanAgent.BuildPlanAdjustmentPrompt(context);

        prompt.Should().Contain("旧计划标题");
        prompt.Should().Contain("旧文档内容");
        prompt.Should().Contain("AuthService 位于 Services 目录");
        prompt.Should().Contain("把第 1 步拆成两步");
    }

    /// <summary>章节编辑已生效时不得启用全文兜底，避免无谓地整篇覆盖用户手工内容。</summary>
    [Fact]
    public void ShouldUseFullMarkdownFallback_WhenEditsApplied_ReturnsFalse()
    {
        PlanAgent.ShouldUseFullMarkdownFallback(2, "## 新文档", "## 旧文档").Should().BeFalse();
    }

    /// <summary>章节编辑全未命中、且兜底内容与原文档确实不同时，应启用兜底。</summary>
    [Fact]
    public void ShouldUseFullMarkdownFallback_WhenNoEditsAndDifferent_ReturnsTrue()
    {
        PlanAgent.ShouldUseFullMarkdownFallback(0, "## 新文档", "## 旧文档").Should().BeTrue();
    }

    /// <summary>兜底内容与原文档仅存在空白差异时视为无变更，不触发整篇覆盖。</summary>
    [Fact]
    public void ShouldUseFullMarkdownFallback_WhenSameContent_ReturnsFalse()
    {
        PlanAgent.ShouldUseFullMarkdownFallback(0, "## 旧文档\n", "## 旧文档").Should().BeFalse();
    }

    /// <summary>兜底内容为空或空白时不启用。</summary>
    [Fact]
    public void ShouldUseFullMarkdownFallback_WhenFullMarkdownEmpty_ReturnsFalse()
    {
        PlanAgent.ShouldUseFullMarkdownFallback(0, "   ", "## 旧文档").Should().BeFalse();
        PlanAgent.ShouldUseFullMarkdownFallback(0, null, "## 旧文档").Should().BeFalse();
    }

    #endregion

    #region LastTurnConclusion

    /// <summary>
    /// Plan 私有上下文只克隆父会话的 system 前缀，不复制任何父会话对话消息；
    /// 上一轮最终结论作为私有上下文的 system 种子存在。
    /// </summary>
    [Fact]
    public void CreateIsolatedPlanContext_SharesPrefixOnly_AndSeedsPreviousConclusion()
    {
        var parent = new ConversationContextManager();
        parent.SetSystemPrompt("parent fixed prompt");
        parent.SetMemoryContext("parent memory");
        parent.FreezeSystemPrompt();
        parent.AddUserMessage("父会话用户历史");
        parent.AddAssistantMessage("父会话助手历史");

        var context = new AgentContext
        {
            ContextManager = parent,
            PreviousTurnSummary = "上一轮最终结论：保留 A，删除 B。",
        };

        var isolated = PlanAgent.CreateIsolatedPlanContext(context);

        isolated.BuildContextPrefix()
            .Select(message => message.Content)
            .Should().Equal(parent.BuildContextPrefix().Select(message => message.Content));

        var isolatedEntries = isolated.GetFullContext();
        isolatedEntries.Should().ContainSingle(message =>
            message.Role == "system"
            && message.Content!.Contains(PlanAgent.LastTurnConclusionHeading, StringComparison.Ordinal)
            && message.Content.Contains("保留 A，删除 B", StringComparison.Ordinal));
        isolatedEntries.Should().NotContain(message => message.Content == "父会话用户历史");
        isolatedEntries.Should().NotContain(message => message.Content == "父会话助手历史");
    }

    /// <summary>
    /// 同一 Plan 内后续阶段读取私有上下文时，必须能看到前面阶段的 user 提示、
    /// assistant 工具调用与 tool 结果。
    /// </summary>
    [Fact]
    public void CreateIsolatedPlanContext_SharedHistory_ContainsPreviousStageToolLoop()
    {
        var parent = new ConversationContextManager();
        parent.FreezeSystemPrompt();
        parent.AddUserMessage("父会话历史不得进入 Plan");
        int parentEntryCount = parent.GetFullContext().Count;
        var isolated = PlanAgent.CreateIsolatedPlanContext(new AgentContext
        {
            ContextManager = parent,
            PreviousTurnSummary = "上一轮结论",
        });

        isolated.AddInternalStageMessage("发现阶段：检查窗口显示入口");
        var toolCall = new ToolCall
        {
            Id = "call_plan_1",
            Type = "function",
            Function = new ToolCallFunction
            {
                Name = "grep_search",
                Arguments = "{\"query\":\"ShowToolWindowAsync\"}",
            },
        };
        isolated.AddAssistantMessage(null, "需要确认实际调用点", new List<ToolCall> { toolCall });
        isolated.AddToolResult("call_plan_1", "grep_search", "找到 3 处调用");
        isolated.AddAssistantMessage("DONE");
        isolated.AddInternalStageMessage("对齐阶段：继续基于上述探索");

        var messages = isolated.BuildApiMessagesRecentTurns(PlanAgent.PlanStageRecentTurns);

        messages.Should().Contain(message => message.Content == "发现阶段：检查窗口显示入口");
        messages.Should().Contain(message => message.ReasoningContent == "需要确认实际调用点");
        messages.Should().Contain(message =>
            message.Role == "tool"
            && message.Name == "grep_search"
            && message.Content == "找到 3 处调用");
        messages.Should().Contain(message => message.Content == "DONE");
        messages.Should().Contain(message => message.Content == "对齐阶段：继续基于上述探索");
        messages.Should().NotContain(message => message.Content == "父会话历史不得进入 Plan");
        parent.GetFullContext().Should().HaveCount(parentEntryCount);
    }

    /// <summary>
    /// 进入 Plan 前存在 assistant 回复时，应提取为「上一轮对话结论」；
    /// 且只看锚点之前的历史，避免把上一次 Plan 的阶段产物当成上一轮结论。
    /// </summary>
    [Fact]
    public void ExtractLastTurnConclusion_ReturnsLastAssistantBeforePlanStart()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("用户：给 Explore 补前缀");
        manager.AddAssistantMessage("结论：前缀已对齐，缓存命中率提升。");
        int planStart = manager.GetEntryCount();
        manager.AddInternalStageMessage("## 上一次 Plan 的阶段提示");
        manager.AddAssistantMessage("上一次 Plan 的阶段结论文本");

        var context = new AgentContext
        {
            ContextManager = manager,
            HistoryWindowStartIndex = planStart,
        };

        string? result = ExtractLastTurnConclusionPublic(context);

        result.Should().NotBeNull();
        result!.Should().StartWith(PlanAgent.LastTurnConclusionHeading);
        result.Should().Contain("缓存命中率提升");
        // 锚点之后的条目属于本次 Plan，不得当作「上一轮结论」
        result.Should().NotContain("上一次 Plan 的阶段结论文本");
    }

    /// <summary>
    /// 带 tool_calls 的 assistant 只是工具循环中间输出，不能覆盖上一轮真正的最终结论。
    /// </summary>
    [Fact]
    public void ExtractLastTurnConclusion_SkipsAssistantToolCallOutput()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("用户：检查调用点");
        manager.AddAssistantMessage("上一轮最终结论：存在三处重复入口。");
        manager.AddAssistantMessage(
            "中间输出：正在搜索调用点",
            toolCalls: new List<ToolCall>
            {
                new()
                {
                    Id = "call_mid",
                    Type = "function",
                    Function = new ToolCallFunction
                    {
                        Name = "grep_search",
                        Arguments = "{\"query\":\"ShowToolWindowAsync\"}",
                    },
                },
            });
        int planStart = manager.GetEntryCount();

        var context = new AgentContext
        {
            ContextManager = manager,
            HistoryWindowStartIndex = planStart,
        };

        string? result = ExtractLastTurnConclusionPublic(context);

        result.Should().Contain("存在三处重复入口");
        result.Should().NotContain("正在搜索调用点");
    }

    /// <summary>
    /// View 层已在 PreviousTurnSummary 中带入上一轮总结时不得重复注入，
    /// 否则发现阶段提示词里会出现两段语义相同的结论。
    /// </summary>
    [Fact]
    public void ExtractLastTurnConclusion_WithPreviousTurnSummary_ReturnsNull()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("Q");
        manager.AddAssistantMessage("A");

        var context = new AgentContext
        {
            ContextManager = manager,
            PreviousTurnSummary = "View 层已带入的上一轮总结",
        };

        ExtractLastTurnConclusionPublic(context).Should().BeNull();
    }

    /// <summary>
    /// 无上下文、无历史或无 assistant 回复时必须返回 null 且不抛异常，
    /// 因为 Plan 派发路径不能因缺少上一轮结论而中断。
    /// </summary>
    [Fact]
    public void ExtractLastTurnConclusion_MissingHistory_ReturnsNullWithoutThrowing()
    {
        ExtractLastTurnConclusionPublic(null).Should().BeNull();

        var emptyContext = new AgentContext { ContextManager = new ConversationContextManager() };
        ExtractLastTurnConclusionPublic(emptyContext).Should().BeNull();

        // 只有 user、无 assistant 时也应返回 null
        var manager = new ConversationContextManager();
        manager.AddUserMessage("只有提问，没有结论");
        var userOnlyContext = new AgentContext
        {
            ContextManager = manager,
            HistoryWindowStartIndex = manager.GetEntryCount(),
        };
        ExtractLastTurnConclusionPublic(userOnlyContext).Should().BeNull();
    }

    #endregion

    private static string BuildUnifiedDiscoveryPromptPublic(string userMessage, AgentContext context)
    {
        var method = typeof(PlanAgent).GetMethod("BuildUnifiedDiscoveryPrompt",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return (string)method!.Invoke(null, new object[] { userMessage, context })!;
    }

    private static string BuildPlanCreationPromptPublic(string userMessage, AgentContext context)
    {
        var method = typeof(PlanAgent).GetMethod("BuildPlanCreationPrompt",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return (string)method!.Invoke(null, new object[] { userMessage, context })!;
    }

    private static string ExtractDiscoveryContextFromMessagesPublic(List<ChatApiMessage> messages)
    {
        var method = typeof(PlanAgent).GetMethod("ExtractDiscoveryContextFromMessages",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return (string)method!.Invoke(null, new object[] { messages })!;
    }

    private static List<AgentStep> ExtractStepsFromPlanMarkdownPublic(string markdown)
    {
        var method = typeof(PlanAgent).GetMethod("ExtractStepsFromPlanMarkdown",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return (List<AgentStep>)method!.Invoke(null, new object[] { markdown })!;
    }

    private static string FormatPlanAsMarkdownPublic(AgentTaskPlan plan)
    {
        var method = typeof(PlanAgent).GetMethod("FormatPlanAsMarkdown",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return (string)method!.Invoke(null, new object[] { plan })!;
    }

    private static void RaiseLogEntryAddedPublic(ExploreAgent agent, AgentLogEntry entry)
    {
        var method = typeof(BaseAgent).GetMethod("RaiseLogEntryAdded",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        method!.Invoke(agent, new object[] { entry });
    }

    /// <summary>
    /// 反射调用私有的 <c>ExtractLastTurnConclusion</c>，验证上一轮结论的提取与边界判定。
    /// </summary>
    /// <param name="context">本次 Plan 执行上下文；允许为 null 以验证空安全。</param>
    /// <returns>提取到的结论文本；不满足条件时返回 null。</returns>
    private static string? ExtractLastTurnConclusionPublic(AgentContext? context)
    {
        var method = typeof(PlanAgent).GetMethod("ExtractLastTurnConclusion",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        method.Should().NotBeNull();
        return (string?)method!.Invoke(null, new object?[] { context });
    }
}
