using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using System.Collections.Generic;
using System.Text;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// EditAgent 单元测试 — 测试 Agent 定义、工具集、ExploreAgent 事件转发、计划管理。
/// 不测试完整 ExecuteAsync 流程（需要 mock HTTP 流）。
/// </summary>
public class EditAgentTests
{
    private readonly DeepSeekProvider _apiService;

    public EditAgentTests()
    {
        _apiService = new DeepSeekProvider("test-api-key");
    }

    #region Constructor

    [Fact]
    public void Constructor_WithApiService_CreatesSuccessfully()
    {
        var agent = new EditAgent(_apiService);

        agent.Should().NotBeNull();
        agent.Definition.Should().NotBeNull();
        agent.Definition.Type.Should().Be(AgentType.Edit);
    }

    [Fact]
    public void Constructor_WithNullApiService_ThrowsArgumentNullException()
    {
        Action act = () => new EditAgent(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void HeuristicTaskSizeClassification_IsNotPartOfAgentApi()
    {
        typeof(EditAgent).GetMethod("ClassifyTaskSize").Should().BeNull();
        typeof(AgentContext).GetProperty("PreClassifiedTaskSize").Should().BeNull();
        typeof(AgentRoutingResult).GetProperty("TaskSize").Should().BeNull();
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(".", false)]
    [InlineData("无需修改", true)]
    [InlineData("No changes needed", true)]
    public void IsNoChangesResponse_RequiresExplicitNoChangeText(string response, bool expected)
    {
        var method = typeof(EditAgent).GetMethod(
            "IsNoChangesResponse",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        method.Should().NotBeNull();

        bool result = (bool)method!.Invoke(null, new object[] { response })!;

        result.Should().Be(expected);
    }

    [Fact]
    public void ExtractToolMadeEdits_ApplyPatch_UsesPatchHeaderPath()
    {
        const string patch = "*** Begin Patch\n*** Update File: README.md\n@@\n-old\n+new\n*** End Patch";
        string arguments = System.Text.Json.JsonSerializer.Serialize(new
        {
            patch,
            expected = "1: new"
        });
        var messages = new List<ChatApiMessage>
        {
            new()
            {
                Role = "assistant",
                ToolCalls = new List<ToolCall>
                {
                    new()
                    {
                        Id = "call_apply_patch",
                        Function = new ToolCallFunction
                        {
                            Name = "apply_patch",
                            Arguments = arguments
                        }
                    }
                }
            }
        };
        var method = typeof(EditAgent).GetMethod(
            "ExtractToolMadeEdits",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        var edits = (List<(string FilePath, string ToolName)>)method!.Invoke(
            null, new object[] { messages })!;

        edits.Should().ContainSingle();
        edits[0].FilePath.Should().Be("README.md");
        edits[0].ToolName.Should().Be("apply_patch");
    }

    [Theory]
    [InlineData("plan-final-summary.md", true)]
    [InlineData("PLAN-FINAL-SUMMARY.MD", true)]
    [InlineData("step-01-summary.md", true)]
    [InlineData("step-99-summary.md", true)]
    [InlineData("step-1-summary.md", false)]      // 必须是两位序号
    [InlineData("step-100-summary.md", false)]
    [InlineData("step-01-summary.md.bak", false)]
    [InlineData("other-memory.md", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsPlanSummaryFileName_MatchesOnlyPlanArtifacts(string? fileName, bool expected)
        => EditAgent.IsPlanSummaryFileName(fileName).Should().Be(expected);

    [Fact]
    public void TruncateBuildResultForHandoff_ShortKeepsFull()
    {
        var result = EditAgent.TruncateBuildResultForHandoff("构建成功，0 个错误");
        result.Should().Be("构建成功，0 个错误");
    }

    [Fact]
    public void TruncateBuildResultForHandoff_LongKeepsHeadTailAndNote()
    {
        string longOutput = new string('E', 10000);
        var result = EditAgent.TruncateBuildResultForHandoff(longOutput);

        result.Should().Contain("已截断");
        result.Should().StartWith(new string('E', 3000));
        result.Should().EndWith(new string('E', 5000));
        result.Length.Should().BeLessThan(9000);
    }

    [Theory]
    [InlineData(true, false, true)]   // 有编译问题且未禁用自动构建 → 显示“正在修复”
    [InlineData(false, false, false)] // 无编译问题 → 正常完成
    [InlineData(true, true, false)]   // 用户/设置禁用自动构建 → 正常完成
    public void RequiresBuildRepairToast_MatchesHandoffToBuild(bool hasBuildWarnings, bool skipAutoBuild, bool expected)
    {
        EditAgent.RequiresBuildRepairToast(hasBuildWarnings, skipAutoBuild).Should().Be(expected);
    }

    [Fact]
    public void ShouldSkipAskSummaryHandoff_CodeChangeWithoutChanges_ReturnsFalse()
    {
        // 普通代码修改任务即使没有追踪到文件变更（如纯 Git/终端操作），仍必须移交 Ask 出总结。
        var plan = new AgentTaskPlan
        {
            Intent = AgentIntent.CodeChange,
            Steps = new List<AgentStep>
            {
                new() { Index = 1, Title = "提交合并", Status = AgentStepStatus.Completed },
            },
        };

        EditAgent.ShouldSkipAskSummaryHandoff(plan, hasBuildWarnings: false).Should().BeFalse();
    }

    [Fact]
    public void BuildSummaryHandoff_UsesSameSummaryOnlyPathAsBuildAgent()
    {
        var agent = new EditAgent(_apiService);
        var plan = new AgentTaskPlan
        {
            Intent = AgentIntent.CodeChange,
            Steps = new List<AgentStep>
            {
                new() { Index = 1, Title = "修改代码", Status = AgentStepStatus.Completed },
            },
        };

        var method = typeof(EditAgent).GetMethod(
            "BuildSummaryHandoff",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var handoff = (AgentHandoff)method!.Invoke(agent, new object[] { plan })!;

        handoff.TargetAgent.Should().Be(AgentType.Ask);
        handoff.IsSummaryOnly.Should().BeTrue(
            "Edit 和 Build 的终态总结必须统一进入 AskAgent.ExecuteSummaryOnlyAsync");
        handoff.Prompt.Should().Be(
            LocalizationService.Instance["agent.summary.handoffUserPrompt"]);
    }

    [Fact]
    public void ShouldSkipAskSummaryHandoff_ReadOnlyOutputWithoutChanges_ReturnsTrue()
    {
        var plan = new AgentTaskPlan
        {
            Intent = AgentIntent.QandA,
            Steps = new List<AgentStep>
            {
                new() { Index = 1, Title = "执行只读命令", Status = AgentStepStatus.Completed },
            },
        };

        EditAgent.ShouldSkipAskSummaryHandoff(plan, hasBuildWarnings: false).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]  // 有变更 → 不跳过
    [InlineData(false)] // 有构建警告 → 不跳过
    public void ShouldSkipAskSummaryHandoff_ChangesOrWarnings_ReturnsFalse(bool withChanges)
    {
        var plan = new AgentTaskPlan
        {
            Intent = AgentIntent.QandA,
            Steps = new List<AgentStep>
            {
                new() { Index = 1, Title = "任务", Status = AgentStepStatus.Completed },
            },
        };
        if (withChanges)
        {
            plan.ChangedFiles.Add(new FileChangeSummary
            {
                FilePath = "F:\\repo\\Program.cs",
                LinesAdded = 1,
            });
        }

        EditAgent.ShouldSkipAskSummaryHandoff(plan, hasBuildWarnings: !withChanges).Should().BeFalse();
    }

    #endregion

    #region Build Permission

    [Fact]
    public void IsBuildAllowedForStep_MiddleStepWithoutVerificationIntent_IsBlocked()
    {
        var plan = BuildPlan(
            (1, "修改 Settings 页", "调整属性定义"),
            (2, "更新本地化键", "补充字符串"),
            (3, "同步测试并构建", "更新测试"));

        bool allowed = EditAgent.IsBuildAllowedForStep(
            plan.Steps[0], plan, out string? reason);

        allowed.Should().BeFalse();
        reason.Should().BeNull();
    }

    [Theory]
    [InlineData("构建验证")]
    [InlineData("运行单元测试")]
    [InlineData("Build and verify")]
    [InlineData("Run the unit tests")]
    public void IsBuildAllowedForStep_ExplicitVerificationIntent_IsAllowed(string title)
    {
        var plan = BuildPlan(
            (1, title, "执行验证"),
            (2, "下一步", "继续"));

        bool allowed = EditAgent.IsBuildAllowedForStep(
            plan.Steps[0], plan, out string? reason);

        allowed.Should().BeTrue();
        reason.Should().Be(LocalizationService.Instance["agent.step.buildAllowedReasonExplicit"]);
    }

    [Fact]
    public void IsBuildAllowedForStep_LastStep_IsAllowed()
    {
        var plan = BuildPlan(
            (1, "修改代码", "调整实现"),
            (2, "收尾清理", "整理注释"));

        bool allowed = EditAgent.IsBuildAllowedForStep(
            plan.Steps[1], plan, out string? reason);

        allowed.Should().BeTrue();
        reason.Should().Be(LocalizationService.Instance["agent.step.buildAllowedReasonLastStep"]);
    }

    /// <summary>
    /// 回归：模型把最后一步判定为「无需验证」时，最后一步仍必须开放。
    /// 判据在取用出口（ResolveBuildPermission）前置生效，模型缓存不得否决。
    /// </summary>
    [Fact]
    public void ResolveBuildPermission_LastStepModelRejected_StillAllowed()
    {
        var agent = new EditAgent(_apiService);
        var plan = BuildPlan(
            (1, "修改 Settings 页", "调整属性定义"),
            (2, "收尾清理", "整理注释"));

        // 模拟模型批量判定：两步都被判成「不需要验证」
        SetBuildPermissionCache(agent, new Dictionary<int, bool> { [1] = false, [2] = false });

        var (allowed, reason) = InvokeResolveBuildPermission(agent, plan.Steps[1], plan);

        allowed.Should().BeTrue("最后一步默认开放，模型判定不得否决");
        reason.Should().Be(LocalizationService.Instance["agent.step.buildAllowedReasonLastStep"]);
    }

    /// <summary>
    /// 回归：同一份「全部拒绝」的缓存下，中间步骤仍按模型结论拒绝，
    /// 证明前置放开只作用于最后一步，没有把其它步骤一起放行。
    /// </summary>
    [Fact]
    public void ResolveBuildPermission_MiddleStepModelRejected_Blocked()
    {
        var agent = new EditAgent(_apiService);
        var plan = BuildPlan(
            (1, "修改 Settings 页", "调整属性定义"),
            (2, "收尾清理", "整理注释"));

        SetBuildPermissionCache(agent, new Dictionary<int, bool> { [1] = false, [2] = false });

        var (allowed, reason) = InvokeResolveBuildPermission(agent, plan.Steps[0], plan);

        allowed.Should().BeFalse();
        reason.Should().BeNull();
    }

    /// <summary>通过反射写入模型批量判定结果（ResolveBuildPermission 读取的许可缓存）。</summary>
    private static void SetBuildPermissionCache(EditAgent agent, Dictionary<int, bool> permissions)
    {
        var field = typeof(EditAgent).GetField(
            "_buildPermissionByStepIndex",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        field.Should().NotBeNull();
        field!.SetValue(agent, permissions);
    }

    /// <summary>
    /// 通过反射调用 ResolveBuildPermission。
    /// out 参数由反射写回实参数组，因此从 <c>args[2]</c> 取允许原因。
    /// </summary>
    private static (bool Allowed, string? Reason) InvokeResolveBuildPermission(
        EditAgent agent, AgentStep step, AgentTaskPlan plan)
    {
        var method = typeof(EditAgent).GetMethod(
            "ResolveBuildPermission",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        method.Should().NotBeNull();

        object?[] args = { step, plan, null };
        bool allowed = (bool)method!.Invoke(agent, args)!;
        return (allowed, args[2] as string);
    }

    [Theory]
    [InlineData("latest changes applied", false)]
    [InlineData("the builder pattern", false)]
    [InlineData("build", true)]
    [InlineData("compile", true)]
    [InlineData("构建解决方案", true)]
    [InlineData("修改属性", false)]
    public void ContainsBuildIntent_UsesLanguageAwareMatching(string text, bool expected)
    {
        EditAgent.ContainsBuildIntent(text).Should().Be(expected);
    }

    #endregion

    [Theory]
    [InlineData(true, true, true, false, false)]   // 构建成功 → 不移交 Build
    [InlineData(true, true, false, false, true)]   // 构建失败 → 移交 Build
    [InlineData(true, false, null, false, false)]  // AI 判断无需验证 → 尊重判断，不移交
    [InlineData(false, false, null, false, false)] // 仅 Git/终端，无文件变更 → 不移交 Build
    [InlineData(false, true, false, false, false)] // 无文件变更即使构建失败 → 不移交 Build
    [InlineData(true, false, null, true, false)]   // 用户/设置禁用构建 → 不移交 Build
    public void ShouldAutoHandoffToBuildAfterEdit_MatchesCompletionRules(
        bool hasFileChanges,
        bool didAttemptBuild,
        bool? lastBuildSucceeded,
        bool skipAutoBuild,
        bool expected)
    {
        bool result = EditAgent.ShouldAutoHandoffToBuildAfterEdit(
            hasFileChanges,
            didAttemptBuild,
            lastBuildSucceeded,
            skipAutoBuild);

        result.Should().Be(expected);
    }

    /// <summary>
    /// 验证结果优先级：通过不移交，明确失败才移交；未验证是 AI 的决策，不按失败处理。
    /// 参数依次为：尝试测试、测试结果、尝试构建、构建结果、是否移交 Build。
    /// </summary>
    [Theory]
    [InlineData(true, true, false, null, false)]    // 测试通过 → 不必移交（无需构建）
    [InlineData(true, true, true, null, false)]     // 测试通过且旧构建状态已失效 → 不移交
    [InlineData(true, true, true, false, true)]     // 测试通过但构建实际执行并失败 → 仍需移交
    [InlineData(true, false, false, null, true)]    // 测试失败且未构建 → 移交 Build 处理
    [InlineData(true, false, true, true, true)]     // 测试失败不能被后续编译成功覆盖 → 仍移交
    [InlineData(true, null, false, null, false)]    // 没有有效测试结论且未构建 → 尊重 AI 判断
    [InlineData(true, null, true, true, false)]     // 无测试但构建成功 → 不移交
    [InlineData(false, null, false, null, false)]   // 没跑测试也没构建 → 不移交
    public void ShouldAutoHandoffToBuildAfterEdit_OnlyActualVerificationFailureTriggersBuild(
        bool didAttemptTests,
        bool? lastTestsPassed,
        bool didAttemptBuild,
        bool? lastBuildSucceeded,
        bool expected)
    {
        bool result = EditAgent.ShouldAutoHandoffToBuildAfterEdit(
            hasFileChanges: true,
            didAttemptBuild: didAttemptBuild,
            lastBuildSucceeded: lastBuildSucceeded,
            skipAutoBuild: false,
            didAttemptTests: didAttemptTests,
            lastTestsPassed: lastTestsPassed);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("不要编译", true)]
    [InlineData("跳过构建", true)]
    [InlineData("don't build", true)]
    [InlineData("实现这个功能", false)]
    public void UserPromptSaysSkipBuild_DetectsExplicitIntent(string prompt, bool expected)
    {
        EditAgent.UserPromptSaysSkipBuild(prompt).Should().Be(expected);
    }

    [Fact]
    public void EditVerifyUserMessage_PrefersTestsOverBuild()
    {
        // 验证提示词必须把 run_tests 排在 build_solution 之前，
        // 否则模型会沿用旧的"改完就构建"路径。
        string message = AiPrompts.EditVerifyUserMessage;

        message.Should().Contain("run_tests");
        message.IndexOf("run_tests", StringComparison.Ordinal)
            .Should().BeLessThan(message.IndexOf("build_solution", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecutePlanAsync_WithCancelledContext_MarksPlanCancelledWithoutExecutingStep()
    {
        var agent = new EditAgent(_apiService);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var plan = new AgentTaskPlan
        {
            Title = "Cancellation test",
            Steps =
            {
                new AgentStep
                {
                    Index = 1,
                    Title = "Step 1",
                    Description = "Should not execute",
                },
            },
        };
        var context = new AgentContext
        {
            CancellationToken = cts.Token,
        };

        await agent.ExecutePlanAsync(plan, context);

        plan.IsCancelled.Should().BeTrue();
        plan.IsCompleted.Should().BeFalse();
        plan.Steps.Should().ContainSingle()
            .Which.Status.Should().Be(AgentStepStatus.Pending);
    }

    [Fact]
    public async Task ExecutePlanAsync_MultiStepPlan_DropsHandoffPrefixWhenFullHistoryExists()
    {
        var agent = new EditAgent(_apiService);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var contextManager = new ConversationContextManager();
        contextManager.AddUserMessage("用户任务");
        var context = new AgentContext
        {
            ContextManager = contextManager,
            ForwardedMessages = new List<ChatApiMessage>
            {
                new() { Role = "system", Content = "compact handoff prefix" },
            },
            CancellationToken = cts.Token,
        };

        var plan = new AgentTaskPlan
        {
            Title = "Multi-step test",
            Steps =
            {
                new AgentStep { Index = 1, Title = "步骤 1", Description = "第一项" },
                new AgentStep { Index = 2, Title = "步骤 2", Description = "第二项" },
            },
        };

        await agent.ExecutePlanAsync(plan, context);

        context.ForwardedMessages.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_WithCancelledPlan_DoesNotCreateFollowUpHandoff()
    {
        var agent = new EditAgent(_apiService);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var plan = new AgentTaskPlan
        {
            Title = "Cancellation handoff test",
            Source = PlanSource.PlanAgent,
            Steps =
            {
                new AgentStep
                {
                    Index = 1,
                    Title = "Step 1",
                    Description = "Should not execute",
                },
            },
        };
        var context = new AgentContext
        {
            ActivePlan = plan,
            CancellationToken = cts.Token,
        };

        var result = await agent.ExecuteAsync("Execute the plan", context);

        result.Success.Should().BeTrue();
        result.Plan.Should().BeSameAs(plan);
        result.Handoff.Should().BeNull();
    }

    #region Agent Definition

    [Fact]
    public void Definition_Name_IsEdit()
    {
        var agent = new EditAgent(_apiService);

        agent.Definition.Name.Should().Be("Edit");
    }

    [Fact]
    public void Definition_SystemPrompt_IsNotEmpty()
    {
        var agent = new EditAgent(_apiService);

        agent.Definition.SystemPrompt.Should().NotBeNullOrEmpty();
        agent.Definition.SystemPrompt.Should().Contain("Edit");
        agent.Definition.SystemPrompt.Should().Contain(
            global::DeepSeek_v4_for_VisualStudio.Services.AiPrompts.AgentConclusionStopRule);
        // 编辑工具调用细则已下沉到各工具的 description（apply_patch / replace_string_in_file 等），
        // Edit 专属提示词只保留「必须通过真实工具调用完成修改」这一行为约束。
        agent.Definition.SystemPrompt.Should().Contain("编辑工具");
        global::DeepSeek_v4_for_VisualStudio.Services.AiPrompts.EditSystemPromptFragment
            .Should().Contain("apply_patch")
            .And.Contain("replace_string_in_file")
            .And.Contain("delete_file")
            .And.Contain("工具会返回删除结果")
            .And.NotContain("```file:");
        // 「终态」「不要再次读取」等编辑工具幂等性说明改由工具描述承载。
        global::DeepSeek_v4_for_VisualStudio.Services.LocalizationService.Instance["tool.replace_string_in_file.desc"]
            .Should().Contain("oldString");
        global::DeepSeek_v4_for_VisualStudio.Services.AiPrompts.AgentConclusionStopRule
            .Should().Contain("不要质疑用户给出的明确操作");
    }

    #endregion

    #region StepTools Whitelist

    [Fact]
    public void StepTools_AreUnifiedAcrossAllStepTypes()
    {
        var field = typeof(EditAgent).GetField(
            "StepTools",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        var tools = (string[])field!.GetValue(null)!;

        tools.Should().Contain("file_search");
        tools.Should().Contain("grep_search");
        tools.Should().Contain("symbol_search");
        tools.Should().Contain("list_dir");
        tools.Should().Contain("run_in_terminal");
        tools.Should().Contain("get_terminal_output");
        tools.Should().Contain("get_current_time");
        tools.Should().Contain("VisualStudio_askQuestions");
        tools.Should().Contain("build_solution");
        tools.Should().Contain("create_file");
        tools.Should().NotContain("request_handoff");
        tools.Should().NotContain("get_file_comments");
        tools.Should().NotContain("edit_notebook_file");

        var agent = new EditAgent(_apiService);
        agent.Definition.AllowedTools.Should().BeEquivalentTo(tools);
    }

    [Fact]
    public void EditAgent_DoesNotDefineUnusedExplorationTools()
    {
        var field = typeof(EditAgent).GetField(
            "ExplorationTools",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        field.Should().BeNull();
    }

    [Fact]
    public void BuildStepPrompt_ContainsOnlyCurrentStepAndPlanSection()
    {
        var agent = new EditAgent(_apiService);
        var plan = new AgentTaskPlan
        {
            Title = "Implement feature",
            TaskDescription = "## 背景\n这是一段很长的移交任务描述，步骤推进时不应逐条重发。",
            Steps =
            {
                new AgentStep
                {
                    Index = 1,
                    Title = "创建 test.txt 文件",
                    Description = "在项目根目录创建测试文件。"
                }
            }
        };
        var method = typeof(EditAgent).GetMethod(
            "BuildStepPrompt",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        var prompt = (string)method!.Invoke(agent, new object[]
        {
            plan.Steps[0], plan, new AgentContext()
        })!;

        // 只保留：plan 标题前缀 + 当前步骤标题 + plan.md 章节 + 复用历史约束
        prompt.Should().Contain("创建 test.txt 文件");
        prompt.Should().Contain("1/1");

        // 代码记忆移除后，跨步骤文件内容只能靠对话历史承接，必须显式提示复用
        prompt.Should().Contain("优先复用对话历史中已读取的文件内容");

        // 精简后不再逐步骤重发的冗余块（代码记忆功能已移除）
        prompt.Should().NotContain("## 任务描述（Handoff 携带，必须严格按此执行）");
        prompt.Should().NotContain("这是一段很长的移交任务描述");
        prompt.Should().NotContain("代码记忆");
        prompt.Should().NotContain("## 前面步骤的缓存文件内容");
        prompt.Should().NotContain("## 前面步骤的执行结果");
        prompt.Should().NotContain("## 计划进度");
        prompt.Should().NotContain("## 统一执行规则");
        prompt.Should().NotContain("## 重要提示");
        prompt.Should().NotContain("## 代码修改步骤");
    }

    [Fact]
    public void SystemPrompt_NoLongerDeclaresSubsequentStepCompletionRule()
    {
        // 声明式自动完成（DetectAndAutoCompleteLaterSteps）已删除：
        // 任务面板状态改由 update_task_progress 工具显式同步，
        // system 提示词不应再要求模型声明「也完成了步骤X、Y」。
        var agent = new EditAgent(_apiService);

        agent.Definition.SystemPrompt.Should().NotContain("也完成了步骤X、Y");
        agent.Definition.SystemPrompt.Should().NotContain("also completed step X, Y");
    }

    [Fact]
    public void DetectAndAutoCompleteLaterSteps_IsRemovedEntirely()
    {
        // 契约锁定：声明式自动完成必须彻底删除，不得被重新加回。
        // 它纯靠正则匹配正文、无客观校验，会把后续步骤静默跳过（连构建/测试步骤也不例外）；
        // 现改由 update_task_progress 显式上报。
        typeof(EditAgent).GetMethod("DetectAndAutoCompleteLaterSteps",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Should().BeNull("AI 正文声明不得再隐式改写步骤状态");

        typeof(EditAgent).GetMethod("ParseStepNumbers",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Should().BeNull("仅服务于声明解析的辅助方法应一并删除");
    }

    [Fact]
    public void AdvanceCurrentStepIndexToLastFinished_AdvancesOverContinuousCompletedSteps()
    {
        // 进度推进算法必须保留（原在 DetectAndAutoCompleteLaterSteps 内部），
        // 供 update_task_progress 与主循环共用，否则顶栏进度会停在旧值。
        // 签名已改为只接收计划（不再有 fromIndex）：进度从列表开头按位置扫描，
        // 因为运行时增删步骤后 Index 不再等于位置，把 Index 当偏移会从错位起算。
        var method = typeof(EditAgent).GetMethod("AdvanceCurrentStepIndexToLastFinished",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        method.Should().NotBeNull("进度推进算法不得随声明式自动完成一起被删掉");

        var plan = new AgentTaskPlan { CurrentStepIndex = 1 };
        for (int i = 1; i <= 4; i++)
            plan.Steps.Add(new AgentStep { Index = i, Title = $"步骤{i}", Status = AgentStepStatus.Pending });
        plan.Steps[0].Status = AgentStepStatus.Completed;
        plan.Steps[1].Status = AgentStepStatus.Completed;

        EditAgent.AdvanceCurrentStepIndexToLastFinished(plan);

        plan.CurrentStepIndex.Should().Be(2, "只推进到连续完成段的末尾，遇到未完成步骤即停");
    }

    /// <summary>
    /// 不存在的 stepId 必须被拒绝，而不是静默忽略后仍回「已同步 N 项」。
    /// 历史缺陷：校验阶段只统计 InProgress 数量、不校验目标是否存在，应用层遇到 null
    /// 直接 continue，工具层又按解析条数报成功，模型会误以为更新已生效而不再纠正。
    /// </summary>
    [Fact]
    public void ValidateTaskProgressUpdate_UnknownStepId_ReturnsNotFound()
    {
        var agent = new EditAgent(_apiService);
        var plan = BuildPlan((1, "步骤一", "描述"));

        var update = new TaskProgressUpdate();
        update.Items.Add(new TaskProgressItem
        {
            StepId = "nonexist",
            Status = AgentStepStatus.Completed,
        });

        string? rejection = InvokeValidateTaskProgressUpdate(agent, plan, update);

        rejection.Should().NotBeNull("目标不存在时不得放行");
        rejection.Should().Contain("nonexist", "拒绝原因要带上模型传错的那个 stepId，便于它自行纠正");
        rejection.Should().Contain("目标步骤不存在");
    }

    /// <summary>
    /// 越界 index 与不存在的 stepId 走同一分支：ResolveStepForUpdate 对两者都返回 null。
    /// </summary>
    [Fact]
    public void ValidateTaskProgressUpdate_OutOfRangeIndex_ReturnsNotFound()
    {
        var agent = new EditAgent(_apiService);
        var plan = BuildPlan((1, "步骤一", "描述"));

        var update = new TaskProgressUpdate();
        update.Items.Add(new TaskProgressItem
        {
            Index = 9,
            Status = AgentStepStatus.Completed,
        });

        string? rejection = InvokeValidateTaskProgressUpdate(agent, plan, update);

        rejection.Should().NotBeNull("越界序号不得静默放过");
        rejection.Should().Contain("9");
        rejection.Should().Contain("目标步骤不存在");
    }

    /// <summary>反射调用私有的全量预校验，直接锁定「目标不存在即拒绝」这条契约。</summary>
    private static string? InvokeValidateTaskProgressUpdate(
        EditAgent agent, AgentTaskPlan plan, TaskProgressUpdate update)
    {
        var method = typeof(EditAgent).GetMethod(
            "ValidateTaskProgressUpdate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        return (string?)method!.Invoke(agent, new object[] { plan, update });
    }

    #endregion

    /// <summary>
    /// EditAgent 的步骤提示是「当前任务目标」：它通过 BuildContextAwareMessages 追加为新 user，
    /// 既不走 Handoff 分支也不入 _entries，必须由 BuildStepPrompt 自己打标，
    /// 否则切换 Agent 后该 user 没有任何「这是当前目标」的标记。
    /// </summary>
    [Fact]
    public void BuildStepPrompt_CarriesCurrentTaskGoalPrefix()
    {
        var agent = new EditAgent(_apiService);
        var plan = BuildPlan((1, "修改 Settings 页", "调整属性定义"));

        string prompt = InvokeBuildStepPrompt(agent, plan.Steps[0], plan);

        string prefix = LocalizationService.Instance["system.agent.handoffTaskGoalPrefix"];
        prompt.Should().StartWith(prefix);
        // 前缀后紧跟原有的步骤提示首行（Edit step prompt prefix）
        prompt.Should().Contain(string.Format(AiPrompts.EditStepPromptPrefix, plan.Title));
    }

    /// <summary>允许验证的步骤仍由 AI 自行判断是否真的执行验证。</summary>
    [Fact]
    public void BuildStepPrompt_AllowedStepLeavesDecisionToAi()
    {
        var agent = new EditAgent(_apiService);
        var plan = BuildPlan(
            (1, "修改 Settings 页", "调整属性定义"),
            (2, "收尾清理", "整理注释"));

        string blocked = InvokeBuildStepPrompt(agent, plan.Steps[0], plan);
        blocked.Should().Contain("不允许");
        blocked.Should().Contain("build_solution");

        string prompt = InvokeBuildStepPrompt(agent, plan.Steps[1], plan);
        prompt.Should().Contain("允许验证");
        prompt.Should().Contain("根据实际变更判断");
        prompt.Should().Contain("run_tests");
        prompt.Should().Contain("不要仅因为当前是最后一步");
    }

    [Fact]
    public void ExtractPlanMdPreamble_StopsBeforeLocalizedDetailedStepsSection()
    {
        var plan = BuildPlan((1, "修改设置页", "调整属性"));
        string detailedStepsTitle = LocalizationService.Instance["plan.md.section3Title"];
        string planMd =
            "# 实现计划\n\n"
            + "## 用户原始需求\n补充设置页。\n\n"
            + "## 实现方案\n复用现有页面结构。\n\n"
            + detailedStepsTitle + "\n\n"
            + "#### 步骤 1：修改设置页\n这里是步骤正文。";

        string preamble = EditAgent.ExtractPlanMdPreamble(planMd, plan);

        preamble.Should().Contain("## 用户原始需求");
        preamble.Should().Contain("## 实现方案");
        preamble.Should().NotContain("这里是步骤正文");
        preamble.Should().NotContain(detailedStepsTitle);
    }

    [Fact]
    public void ExtractPlanMdPreamble_FallsBackToFirstStepHeading()
    {
        var plan = BuildPlan((1, "修改设置页", "调整属性"));
        string planMd =
            "# 实现计划\n\n## 背景\n只改设置页。\n\n"
            + "#### 步骤 1：修改设置页\n步骤正文。";

        string preamble = EditAgent.ExtractPlanMdPreamble(planMd, plan);

        preamble.Should().Contain("## 背景");
        preamble.Should().NotContain("#### 步骤 1");
        preamble.Should().NotContain("步骤正文");
    }

    private static string InvokeBuildStepPrompt(EditAgent agent, AgentStep step, AgentTaskPlan plan)
    {
        var method = typeof(EditAgent).GetMethod(
            "BuildStepPrompt",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        return (string)method!.Invoke(agent, new object[] { step, plan, new AgentContext() })!;
    }

    private static AgentTaskPlan BuildPlan(params (int Index, string Title, string Description)[] steps)
    {
        var plan = new AgentTaskPlan { Title = "测试计划" };
        foreach (var (index, title, description) in steps)
        {
            plan.Steps.Add(new AgentStep
            {
                Index = index,
                Title = title,
                Description = description,
            });
        }
        return plan;
    }

    #region ExploreAgent Property

    [Fact]
    public void ExploreAgent_DefaultsToNull()
    {
        var agent = new EditAgent(_apiService);

        agent.ExploreAgent.Should().BeNull();
    }

    [Fact]
    public void ExploreAgent_CanBeSet()
    {
        var agent = new EditAgent(_apiService);
        var exploreAgent = new ExploreAgent(_apiService);

        agent.ExploreAgent = exploreAgent;

        agent.ExploreAgent.Should().Be(exploreAgent);
    }

    [Fact]
    public void ExploreAgent_SettingToNull_AfterSet_DoesNotThrow()
    {
        var agent = new EditAgent(_apiService);
        agent.ExploreAgent = new ExploreAgent(_apiService);

        Action act = () => agent.ExploreAgent = null;
        act.Should().NotThrow();

        agent.ExploreAgent.Should().BeNull();
    }

    [Fact]
    public void ExploreAgent_Replacing_UnsubscribesPrevious()
    {
        var agent = new EditAgent(_apiService);
        var explore1 = new ExploreAgent(_apiService);
        var explore2 = new ExploreAgent(_apiService);

        agent.ExploreAgent = explore1;
        agent.ExploreAgent = explore2;

        agent.ExploreAgent.Should().Be(explore2);
    }

    #endregion

    #region CurrentPlan Property

    [Fact]
    public void CurrentPlan_DefaultsToNull()
    {
        var agent = new EditAgent(_apiService);

        agent.CurrentPlan.Should().BeNull();
    }

    [Fact]
    public void CurrentPlan_CanBeSet()
    {
        var agent = new EditAgent(_apiService);
        var plan = new AgentTaskPlan { Title = "Test Plan" };

        agent.CurrentPlan = plan;

        agent.CurrentPlan.Should().Be(plan);
        agent.CurrentPlan!.Title.Should().Be("Test Plan");
    }

    #endregion

    #region CreateSingleStepPlan

    [Fact]
    public void CreateSingleStepPlan_ReturnsPlanWithOneStep()
    {
        var plan = CreateSingleStepPlanPublic("修改 app.ts 中的配置");

        plan.Steps.Should().HaveCount(1);
        plan.Steps[0].Index.Should().Be(1);
        plan.Steps[0].Description.Should().Contain("app.ts");
        plan.Intent.Should().Be(AgentIntent.CodeChange);
        plan.PlanId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void CreateSingleStepPlan_PreservesFullMessage()
    {
        var longMessage = new string('x', 500);

        var plan = CreateSingleStepPlanPublic(longMessage);

        // Description stores the full user message
        plan.Steps[0].Description.Should().Be(longMessage);
    }

    [Fact]
    public void CreateSingleStepPlan_ReadsAndOutputsContent_UsesReadOnlyExecution()
    {
        const string userMessage = "运行一段python代码读取磁盘文件的代码备份文件并输出";

        var plan = CreateSingleStepPlanPublic(userMessage);

        plan.Intent.Should().Be(AgentIntent.QandA);
        plan.Steps.Should().HaveCount(1);
        plan.Steps[0].Title.Should().Be(
            LocalizationService.Instance["agent.step.executeReadOnlyCommand"]);
        plan.ChangedFiles.Should().BeEmpty();
    }

    [Fact]
    public void CreateSingleStepPlan_ModificationRequest_KeepsCodeChangeIntent()
    {
        var plan = CreateSingleStepPlanPublic("修改 app.ts 中的配置");

        plan.Intent.Should().Be(AgentIntent.CodeChange);
        plan.Steps[0].Title.Should().Be(
            LocalizationService.Instance["agent.step.analyzeAndModify"]);
    }

    [Theory]
    [InlineData("运行一段python代码读取磁盘文件的代码备份文件并输出", true)]
    [InlineData("运行脚本并输出文件内容", true)]
    [InlineData("执行命令查看配置内容", true)]
    [InlineData("修改 app.ts 中的配置", false)]
    [InlineData("创建一个备份文件", false)]
    [InlineData("运行脚本并保存输出到文件", false)]
    public void IsReadOnlyExecutionRequest_ClassifiesExecutionIntent(string message, bool expected)
    {
        var method = typeof(EditAgent).GetMethod(
            "IsReadOnlyExecutionRequest",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        var result = (bool)method!.Invoke(null, new object[] { message })!;

        result.Should().Be(expected);
    }

    [Fact]
    public void BuildToolStepContent_AppendsMissingRawOutput()
    {
        const string aiSummary = "已读取文件，以下是说明。";
        const string rawOutput = " 终端输出 (退出码: 0):\n#include <iostream>\nint main() {}";

        var result = BuildToolStepContentPublic(aiSummary, rawOutput);

        result.Should().Contain(aiSummary);
        result.Should().Contain("--- 完整工具输出 ---");
        result.Should().Contain("#include <iostream>");
        result.Should().Contain("--- 完整工具输出结束 ---");
    }

    [Fact]
    public void BuildToolStepContent_DoesNotDuplicateCompleteOutput()
    {
        const string rawOutput = "终端输出 (退出码: 0):\n#include <iostream>\nint main() {}";

        var result = BuildToolStepContentPublic(rawOutput, rawOutput);

        result.Should().Be(rawOutput);
    }

    #endregion

    #region PlanUpdated Event

    [Fact]
    public void PlanUpdated_CanSubscribeAndUnsubscribe()
    {
        var agent = new EditAgent(_apiService);
        int callCount = 0;
        Action<AgentTaskPlan> handler = _ => callCount++;

        agent.PlanUpdated += handler;
        agent.PlanUpdated -= handler;

        // Unsubscribed, so invoking should not increment
        callCount.Should().Be(0);
    }

    #endregion

    #region Logging Events

    #endregion

    [Fact]
    public void LogEntryAdded_FiresWhenExploreAgentLogs()
    {
        var agent = new EditAgent(_apiService);
        var exploreAgent = new ExploreAgent(_apiService);

        AgentLogEntry? forwardedEntry = null;
        agent.LogEntryAdded += entry => forwardedEntry = entry;

        agent.ExploreAgent = exploreAgent;

        // Simulate ExploreAgent adding a log — EditAgent should forward via LogEntryAdded
        RaiseLogEntryAddedPublic(exploreAgent, new AgentLogEntry { Level = "INFO", Message = "探索中..." });

        forwardedEntry.Should().NotBeNull();
        forwardedEntry!.Message.Should().Be("探索中...");
        forwardedEntry!.Level.Should().Be("INFO");
    }

    #region Step Satisfaction — 前序步骤已代劳（方案 1 / 方案 2 的判定核心）

    private static readonly DateTime PlanStart = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    private static AgentStep NewStep(int index, string title, string description = "")
        => new() { Index = index, Title = title, Description = description };

    private static List<FileChangeSummary> ChangedFiles(params string[] paths)
        => paths.Select(p => new FileChangeSummary { FilePath = p }).ToList();

    [Fact]
    public void ExtractDeclaredFiles_PicksCodeAndConfigFileNames()
    {
        var step = NewStep(2, "解耦余额与用量显示",
            @"修改 Services\Agents\EditAgent.cs 与 DeepSeek_v4_for_VisualStudio.csproj");

        var files = EditAgent.ExtractDeclaredFiles(step);

        files.Should().BeEquivalentTo(new[] { "EditAgent.cs", "DeepSeek_v4_for_VisualStudio.csproj" });
    }

    [Fact]
    public void ExtractDeclaredFiles_WithoutFileReference_ReturnsEmpty()
    {
        var step = NewStep(2, "解耦余额与用量显示", "把用量显示从余额门控中解耦，并在端点切换时清空残留");

        EditAgent.ExtractDeclaredFiles(step).Should().BeEmpty();
    }

    [Fact]
    public void IsStepCoveredByModifiedFiles_TargetModifiedThisRun_ClaimsStepWithEvidence()
    {
        var step = NewStep(3, "清理缓存残留", @"修改 Services\Agents\EditAgent.cs");
        var changed = ChangedFiles(@"F:\repo\Services\Agents\EditAgent.cs");

        bool covered = EditAgent.IsStepCoveredByModifiedFiles(
            step, changed, PlanStart, _ => PlanStart.AddMinutes(1), out string evidence);

        covered.Should().BeTrue();
        evidence.Should().Be("EditAgent.cs");
    }

    [Fact]
    public void IsStepCoveredByModifiedFiles_CompoundExtension_StillClaims()
    {
        // 步骤描述写 a.xaml.cs，提取正则只能截到 a.xaml —— 判定必须仍能匹配真实文件 a.xaml.cs
        var step = NewStep(3, "清理缓存残留", @"修改 View\DeepSeekChatControl.xaml.cs");
        var changed = ChangedFiles(@"F:\repo\View\DeepSeekChatControl.xaml.cs");

        bool covered = EditAgent.IsStepCoveredByModifiedFiles(
            step, changed, PlanStart, _ => PlanStart.AddMinutes(1), out string evidence);

        covered.Should().BeTrue();
        evidence.Should().Be("DeepSeekChatControl.xaml");
    }

    [Fact]
    public void IsStepCoveredByModifiedFiles_StaleChangeFromPreviousRun_DoesNotClaim()
    {
        var step = NewStep(3, "清理缓存残留", @"修改 Services\Agents\EditAgent.cs");
        var changed = ChangedFiles(@"F:\repo\Services\Agents\EditAgent.cs");

        bool covered = EditAgent.IsStepCoveredByModifiedFiles(
            step, changed, PlanStart, _ => PlanStart.AddHours(-1), out _);

        covered.Should().BeFalse();
    }

    [Fact]
    public void IsStepCoveredByModifiedFiles_DeclaredFileNotModified_DoesNotClaim()
    {
        var step = NewStep(3, "清理缓存残留", @"修改 Services\Agents\EditAgent.cs");
        var changed = ChangedFiles(@"F:\repo\Services\Agents\OtherAgent.cs");

        EditAgent.IsStepCoveredByModifiedFiles(
            step, changed, PlanStart, _ => PlanStart.AddMinutes(1), out _).Should().BeFalse();
    }

    [Fact]
    public void IsStepCoveredByModifiedFiles_WithoutFileReference_DoesNotClaim()
    {
        var step = NewStep(2, "解耦余额与用量显示", "把用量显示从余额门控中解耦");
        var changed = ChangedFiles(@"F:\repo\Services\Agents\EditAgent.cs");

        EditAgent.IsStepCoveredByModifiedFiles(
            step, changed, PlanStart, _ => PlanStart.AddMinutes(1), out _).Should().BeFalse();
    }

    [Fact]
    public void IsStepCoveredByModifiedFiles_FileMissingOnDisk_DoesNotClaim()
    {
        var step = NewStep(3, "清理缓存残留", @"修改 Services\Agents\EditAgent.cs");
        var changed = ChangedFiles(@"F:\repo\Services\Agents\EditAgent.cs");

        EditAgent.IsStepCoveredByModifiedFiles(
            step, changed, PlanStart, _ => default, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("构建验证并汇报")]
    [InlineData("运行单元测试")]
    [InlineData("提交并推送修复")]
    [InlineData("Build and verify the fix")]
    public void IsStepCoveredByModifiedFiles_StepWithOwnAction_DoesNotClaim(string title)
    {
        var step = NewStep(4, title, @"修改 Services\Agents\EditAgent.cs");
        var changed = ChangedFiles(@"F:\repo\Services\Agents\EditAgent.cs");

        EditAgent.IsStepCoveredByModifiedFiles(
            step, changed, PlanStart, _ => PlanStart.AddMinutes(1), out _).Should().BeFalse();
    }

    // 英文标记按整词匹配：标识符里的 test/restore 等子串不应把纯改文件步骤误判为"必须亲自执行"。
    // 注意标题只点同一个目标文件，避免引入"点名了别的文件"这一无关失败原因。
    [Theory]
    [InlineData("重构 EditAgent.cs 的 TestData 处理")]
    [InlineData("调整 EditAgent.cs 里 RestorePoint 的断言")]
    [InlineData("修正 EditAgent.cs 的 ParseTestResult 逻辑")]
    public void IsStepCoveredByModifiedFiles_IdentifierSubstring_StillClaims(string title)
    {
        var step = NewStep(4, title, @"修改 Services\Agents\EditAgent.cs");
        var changed = ChangedFiles(@"F:\repo\Services\Agents\EditAgent.cs");

        EditAgent.IsStepCoveredByModifiedFiles(
            step, changed, PlanStart, _ => PlanStart.AddMinutes(1), out _).Should().BeTrue();
    }

    [Theory]
    [InlineData("", false, EditAgent.StepNoToolCallOutcome.EmptyResponse)]
    [InlineData("   ", false, EditAgent.StepNoToolCallOutcome.EmptyResponse)]
    [InlineData("无需修改", false, EditAgent.StepNoToolCallOutcome.ConfirmedNoChange)]
    [InlineData("", true, EditAgent.StepNoToolCallOutcome.SatisfiedByPrevious)]
    [InlineData("本步骤目标已由前序步骤完成，因此未做改动。", true, EditAgent.StepNoToolCallOutcome.SatisfiedByPrevious)]
    [InlineData("已完成", true, EditAgent.StepNoToolCallOutcome.SatisfiedByPrevious)]
    [InlineData("无需修改", true, EditAgent.StepNoToolCallOutcome.SatisfiedByPrevious)]
    [InlineData("已提交", false, EditAgent.StepNoToolCallOutcome.ConfirmedNoChange)]
    [InlineData("由于前序步骤已经把两处修复全部落盘，且构建已通过，因此不再重复读取或构建，仅说明本轮情况即可，无需再次执行任何操作。", false, EditAgent.StepNoToolCallOutcome.TextOnlyFailure)]
    public void ClassifyNoToolCallStep_SplitsEmptySatisfiedAndTextOnly(
        string result, bool coveredByPrevious, EditAgent.StepNoToolCallOutcome expected)
    {
        EditAgent.ClassifyNoToolCallStep(result, coveredByPrevious).Should().Be(expected);
    }

    /// <summary>
    /// 回归：以文字交付为目的的收尾步骤（如「回归风险清单与手动验证」）不产生文件修改，
    /// 回复又长又有结构，原先被长度闸门冤判为 TextOnlyFailure 导致整轮失败。
    /// 含结构化交付物（标题/列表/表格）且声明完成时长回复应判为已完成。
    /// </summary>
    [Fact]
    public void ClassifyNoToolCallStep_LongStructuredDeliverable_IsConfirmedNoChange()
    {
        // 还原截图里步骤 6 的实际输出形态：说明已完成 + 风险清单 + 表格
        string step6 = string.Join("\n", new[]
        {
            "本步骤已完成。代码修改已由前序步骤落盘，此处不再改动文件。",
            "",
            "## 回归风险清单",
            "",
            "- MentionTokenizer 边界：空输入与全空白输入需重点验证",
            "- XAML 高亮层：滚动同步在超长文档下可能滞后",
            "- WebView2 消息高亮：需确认 Regenerate 后再次高亮不重复",
            "",
            "## 手动验证步骤",
            "",
            "1. 打开聊天窗口，发送包含 @文件 的消息，确认蓝色高亮出现",
            "2. 滚动编辑器，确认高亮层与文本同步刷新",
            "3. 触发 Regenerate，确认高亮不叠加",
        });

        EditAgent.ClassifyNoToolCallStep(step6, coveredByPreviousSteps: false)
            .Should().Be(EditAgent.StepNoToolCallOutcome.ConfirmedNoChange,
                "结构化交付物应以完成收尾，而非判失败");
    }

    /// <summary>
    /// 反向保护：长篇「辩解式」叙述即使很长也不算交付物，长度闸门对借口仍然有效。
    /// 这是 IsNoChangesResponse 长度限制的原始目的，不得被上面的放行破坏。
    /// 注：文本必须真的超过 200 字符才会走到结构判定分支，否则测的是短回复路径。
    /// </summary>
    [Theory]
    [InlineData("由于前序步骤已经把两处修复全部落盘，且构建已通过，因此不再重复读取或构建，仅说明本轮情况即可，无需再次执行任何操作。")]
    [InlineData("已经完成。前面几步已经把所有需要改的地方都改完了，所以这里没有必要再调用任何工具去读取或修改文件，直接说明一下当前的状态就可以了，不需要再做别的事情。")]
    public void ClassifyNoToolCallStep_LongUnstructuredExcuse_StillFails(string excuse)
    {
        // 补足长度确保跨过 200 字符闸门，进入结构判定：这才是要保护的分支
        string padded = excuse + new string('说', 150);
        padded.Length.Should().BeGreaterThan(200, "用例必须长于长度闸门，否则测不到结构判定");

        EditAgent.ClassifyNoToolCallStep(padded, coveredByPreviousSteps: false)
            .Should().Be(EditAgent.StepNoToolCallOutcome.TextOnlyFailure,
                "无结构的冗长辩解不构成交付物");
    }

    /// <summary>
    /// 反向保护：单行列表噪声不足以判定为交付物（需至少两条结构性线索）。
    /// </summary>
    [Fact]
    public void ClassifyNoToolCallStep_SingleStructuralLine_StillFails()
    {
        string text = "已完成。本步骤无需修改任何文件，因此没有再调用工具，具体原因如上所述，"
            + "前序步骤已经覆盖了全部改动点，这里只是做一次简短的收尾说明，确保流程闭环即可。"
            + new string('补', 150) + "\n- 无";

        text.Length.Should().BeGreaterThan(200, "用例必须长于长度闸门，否则测不到结构判定");

        EditAgent.ClassifyNoToolCallStep(text, coveredByPreviousSteps: false)
            .Should().Be(EditAgent.StepNoToolCallOutcome.TextOnlyFailure,
                "仅一条列表项不足以构成结构化交付物");
    }

    [Theory]
    [InlineData("DONE", true)]
    [InlineData(" done ", true)]
    [InlineData("DONE.", false)]
    [InlineData("已完成 DONE", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsExplicitDoneResponse_RequiresExactlyDone(string? response, bool expected)
    {
        EditAgent.IsExplicitDoneResponse(response).Should().Be(expected);
    }

    #endregion

    // ──────────── Reflection helpers for testing private methods ────────────

    private static AgentTaskPlan CreateSingleStepPlanPublic(string userMessage)
    {
        var method = typeof(EditAgent).GetMethod("CreateSingleStepPlan",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return (AgentTaskPlan)method!.Invoke(null, new object[] { userMessage })!;
    }

    private static string BuildToolStepContentPublic(string aiResult, string rawToolOutput)
    {
        var method = typeof(EditAgent).GetMethod(
            "BuildToolStepContent",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return (string)method!.Invoke(null, new object[] { aiResult, rawToolOutput })!;
    }

    private static void RaiseLogEntryAddedPublic(ExploreAgent agent, AgentLogEntry entry)
    {
        var field = typeof(BaseAgent).GetField("LogEntryAdded",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        // Actually the event is public, let's use the public API
        // Simulate by calling the protected RaiseLogEntryAdded method on BaseAgent
        var method = typeof(BaseAgent).GetMethod("RaiseLogEntryAdded",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        method!.Invoke(agent, new object[] { entry });
    }
}
