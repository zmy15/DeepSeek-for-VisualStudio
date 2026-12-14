using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using System.Text;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// ExploreAgent 单元测试 — 测试 Agent 定义、只读工具集、
/// BuildExplorePrompt 上下文构建、源文件扩展名集合。
/// </summary>
public class ExploreAgentTests
{
    private readonly DeepSeekProvider _apiService;

    public ExploreAgentTests()
    {
        _apiService = new DeepSeekProvider("test-api-key");
    }

    #region Constructor

    [Fact]
    public void Constructor_WithApiService_CreatesSuccessfully()
    {
        var agent = new ExploreAgent(_apiService);

        agent.Should().NotBeNull();
        agent.Definition.Should().NotBeNull();
        agent.Definition.Type.Should().Be(AgentType.Explore);
    }

    [Fact]
    public void Constructor_WithNullApiService_ThrowsArgumentNullException()
    {
        Action act = () => new ExploreAgent(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    #endregion

    #region Agent Definition

    [Fact]
    public void Definition_Name_IsExplore()
    {
        var agent = new ExploreAgent(_apiService);

        agent.Definition.Name.Should().Be("Explore");
    }

    [Fact]
    public void Definition_AllowedTools_AreReadOnly()
    {
        var agent = new ExploreAgent(_apiService);

        agent.Definition.AllowedTools.Should().NotContain("replace_string_in_file");
        agent.Definition.AllowedTools.Should().NotContain("create_file");
        agent.Definition.AllowedTools.Should().NotContain("delete_file");
        agent.Definition.AllowedTools.Should().Contain("run_in_terminal");
        agent.Definition.AllowedTools.Should().Contain("get_terminal_output");
    }

    [Fact]
    public void Definition_AllowsMemoryToolForRepositoryKnowledge()
    {
        var agent = new ExploreAgent(_apiService);

        agent.Definition.AllowedTools.Should().Contain("memory");
        agent.Definition.SystemPrompt.Should().Contain("/memories/repo/project-structure.md");
        agent.Definition.SystemPrompt.Should().Contain("memory");
    }

    [Fact]
    public void Definition_SystemPrompt_ContainsExploreMode()
    {
        var agent = new ExploreAgent(_apiService);

        agent.Definition.SystemPrompt.Should().Contain("Explore");
        agent.Definition.SystemPrompt.Should().Contain("强制工具使用");
        agent.Definition.SystemPrompt.Should().Contain(
            global::DeepSeek_v4_for_VisualStudio.Services.AiPrompts.AgentConclusionStopRule);
    }

    [Fact]
    public void ExploreInstructions_DoNotRequireFixedMinimumToolCalls()
    {
        var instructions = global::DeepSeek_v4_for_VisualStudio.Services.AiPrompts.ExploreAgentInstructions;

        instructions.Should().NotContain("3-5");
        instructions.Should().Contain("立即停止");
    }

    #endregion

    #region DefaultReadTools

    [Fact]
    public void DefaultReadTools_ContainsCoreExplorationTools()
    {
        ExploreAgent.DefaultReadTools.Should().Contain("list_dir");
        ExploreAgent.DefaultReadTools.Should().Contain("file_search");
        ExploreAgent.DefaultReadTools.Should().Contain("grep_search");
        ExploreAgent.DefaultReadTools.Should().Contain("read_file");
        ExploreAgent.DefaultReadTools.Should().Contain("symbol_search");
        ExploreAgent.DefaultReadTools.Should().Contain("run_in_terminal");
        ExploreAgent.DefaultReadTools.Should().Contain("get_terminal_output");
        ExploreAgent.DefaultReadTools.Should().Contain("get_current_time");
        ExploreAgent.DefaultReadTools.Should().Contain("get_file_comments");
        ExploreAgent.DefaultReadTools.Should().NotContain("search");
        ExploreAgent.DefaultReadTools.Should().NotContain("get_changed_files");
        ExploreAgent.DefaultReadTools.Should().NotContain("github_repo");
    }

    [Fact]
    public void DefaultReadTools_DoesNotContainModifyTools()
    {
        ExploreAgent.DefaultReadTools.Should().NotContain("replace_string_in_file");
        ExploreAgent.DefaultReadTools.Should().NotContain("create_file");
        ExploreAgent.DefaultReadTools.Should().NotContain("create_directory");
        ExploreAgent.DefaultReadTools.Should().NotContain("delete_file");
        ExploreAgent.DefaultReadTools.Should().NotContain("apply_patch");
    }

    #endregion

    #region BuildExplorePrompt

    [Fact]
    public void BuildExplorePrompt_IncludesUserMessage()
    {
        var context = new AgentContext();

        var result = BuildExplorePromptPublic("找到认证相关的代码", context);

        result.Should().Contain("找到认证相关的代码");
        result.Should().Contain("探索任务");
    }

    /// <summary>
    /// 探索任务是「当前任务目标」：该 user 由 BuildContextAwareMessages 追加，
    /// 不经过 Handoff 分支的前缀逻辑，必须由 prompt 自身打标。
    /// </summary>
    [Fact]
    public void BuildExplorePrompt_CarriesCurrentTaskGoalPrefix()
    {
        var context = new AgentContext();

        var result = BuildExplorePromptPublic("找到认证相关的代码", context);

        string prefix = LocalizationService.Instance["system.agent.handoffTaskGoalPrefix"];
        result.Should().Contain(prefix + "找到认证相关的代码");
        // 前缀只应出现一次，不得叠加
        result.Split(new[] { prefix }, StringSplitOptions.None).Length.Should().Be(2);
    }

    [Fact]
    public void BuildExplorePrompt_WithSolutionPath_IncludesWorkspaceInfo()
    {
        var context = new AgentContext
        {
            SolutionPath = @"C:\Projects\MyApp\MyApp.sln",
        };

        var result = BuildExplorePromptPublic("探索项目结构", context);

        result.Should().Contain("MyApp.sln");
        result.Should().Contain("工作区根目录");
        result.Should().Contain("Windows 绝对路径");
    }

    [Fact]
    public void BuildExplorePrompt_WithoutSolutionPath_ExcludesWorkspaceInfo()
    {
        var context = new AgentContext
        {
            SolutionPath = null,
        };

        var result = BuildExplorePromptPublic("探索任务", context);

        result.Should().NotContain("工作区根目录");
    }

    [Fact]
    public void BuildExplorePrompt_WithFileContext_IncludesContext()
    {
        var context = new AgentContext
        {
            FileContext = "// File: src/auth.ts\nexport class AuthService {}",
        };

        var result = BuildExplorePromptPublic("分析认证模块", context);

        result.Should().Contain("附加文件上下文");
        result.Should().Contain("AuthService");
    }

    [Fact]
    public void BuildExplorePrompt_WithActivePlan_IncludesPlanInfo()
    {
        var context = new AgentContext
        {
            ActivePlan = new AgentTaskPlan
            {
                Title = "实现登录功能",
                CurrentStepIndex = 2,
                Steps = { new(), new(), new() },
            },
        };

        var result = BuildExplorePromptPublic("找到用户模型", context);

        result.Should().Contain("实现登录功能");
        result.Should().Contain("2/3");
    }

    [Fact]
    public void BuildExplorePrompt_AlwaysIncludesSearchInstructions()
    {
        var context = new AgentContext();

        var result = BuildExplorePromptPublic("任意任务", context);

        result.Should().Contain("必须使用工具");
        result.Should().Contain("list_dir");
        result.Should().Contain("file_search");
        result.Should().Contain("run_in_terminal");
    }

    #endregion

    #region SharedPrefixCache

    /// <summary>
    /// 父级稳定前缀快照非空时，Explore 请求必须自 messages[0] 起复用父会话前缀
    /// （稳定 system + 用户记忆），否则 messages[0] 与主会话不一致，前缀缓存无法命中。
    /// </summary>
    [Fact]
    public void BuildContextAwareMessages_PrefersSharedPrefixSnapshot()
    {
        // 父会话前缀：固定系统提示词 + 用户记忆
        var parentManager = new ConversationContextManager();
        parentManager.SetSystemPrompt("父会话系统提示词");
        parentManager.SetMemoryContext("## 用户记忆\n测试记忆条目");
        parentManager.FreezeSystemPrompt();
        var parentPrefix = parentManager.BuildContextPrefix();
        parentPrefix.Should().HaveCountGreaterThanOrEqualTo(2);

        // 子代理独享空 CM（保持 tool 历史隔离），仅通过快照复用前缀
        var context = new AgentContext
        {
            ContextManager = new ConversationContextManager(),
            SharedPrefixMessages = parentPrefix,
        };
        var agent = new ExploreAgent(_apiService) { Context = context };

        var messages = BuildContextAwareMessagesPublic(agent, "Explore 专属提示词", "探索任务");

        // 前缀逐条一致（角色 + 内容）
        messages.Should().HaveCount(parentPrefix.Count + 2);
        for (int i = 0; i < parentPrefix.Count; i++)
        {
            messages[i].Role.Should().Be(parentPrefix[i].Role);
            messages[i].Content.Should().Be(parentPrefix[i].Content);
        }

        // 尾部顺序：稳定前缀 → 当前 user（探索任务）→ Explore 专属 system
        messages[parentPrefix.Count].Role.Should().Be("user");
        messages[messages.Count - 1].Role.Should().Be("system");
        messages[messages.Count - 1].Content.Should().Be("Explore 专属提示词");
    }

    /// <summary>
    /// 无父级快照时回退到共享不可变前缀，避免消息列表缺少 system 导致请求结构异常。
    /// </summary>
    [Fact]
    public void BuildContextAwareMessages_WithoutSnapshot_FallsBackToSharedImmutablePrefix()
    {
        var context = new AgentContext { ContextManager = new ConversationContextManager() };
        var agent = new ExploreAgent(_apiService) { Context = context };

        var messages = BuildContextAwareMessagesPublic(agent, "Explore 专属提示词", "探索任务");

        messages[0].Role.Should().Be("system");
        messages[0].Content.Should().Be(
            global::DeepSeek_v4_for_VisualStudio.Services.AiPrompts.SharedImmutablePrefix);
    }

    #endregion

    // ──────────── Reflection helpers ────────────

    private static string BuildExplorePromptPublic(string userMessage, AgentContext context)
    {
        var method = typeof(ExploreAgent).GetMethod("BuildExplorePrompt",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return (string)method!.Invoke(null, new object[] { userMessage, context })!;
    }

    /// <summary>
    /// 反射调用受保护的 <c>BuildContextAwareMessages</c> 四参重载。
    /// </summary>
    /// <param name="agent">目标 Agent 实例；其 <c>Context</c> 需已赋值。</param>
    /// <param name="systemPrompt">Agent 专属提示词（进入消息列表尾部）。</param>
    /// <param name="userPrompt">当前用户消息（探索任务）。</param>
    /// <returns>按缓存优化顺序排列的消息列表；maxRecentTurns 固定传 0，模拟 Explore 无历史注入。</returns>
    private static List<ChatApiMessage> BuildContextAwareMessagesPublic(
        ExploreAgent agent, string systemPrompt, string userPrompt)
    {
        var method = typeof(BaseAgent).GetMethod(
            "BuildContextAwareMessages",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            new[] { typeof(string), typeof(string), typeof(int), typeof(bool) },
            modifiers: null);
        method.Should().NotBeNull();
        return (List<ChatApiMessage>)method!.Invoke(agent, new object[] { systemPrompt, userPrompt, 0, false })!;
    }

}
