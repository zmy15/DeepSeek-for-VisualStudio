namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

public class ConversationContextManagerTests
{
    private readonly ConversationContextManager _manager;

    public ConversationContextManagerTests()
    {
        _manager = new ConversationContextManager();
    }

    [Fact]
    public void NewManager_HasEmptyState()
    {
        _manager.IsEmpty.Should().BeTrue();
        _manager.TurnCount.Should().Be(0);
        _manager.MessageCount.Should().Be(0);
        _manager.EstimatedTokens.Should().Be(0);
    }

    [Fact]
    public void AddUserMessage_IncrementsTurnCount()
    {
        _manager.AddUserMessage("Hello");

        _manager.TurnCount.Should().Be(1);
        _manager.MessageCount.Should().Be(1);
        _manager.IsEmpty.Should().BeFalse();
    }

    [Fact]
    public void AddUserMessage_IncrementsTokenEstimate()
    {
        _manager.AddUserMessage("Hello, this is a test message");

        _manager.EstimatedTokens.Should().BeGreaterThan(0);
    }

    [Fact]
    public void AddAssistantMessage_WithContent_StoresCorrectly()
    {
        _manager.AddUserMessage("Question");
        _manager.AddAssistantMessage("Answer");

        _manager.MessageCount.Should().Be(2);
    }

    [Fact]
    public void SetSystemPrompt_StoresPrompt()
    {
        _manager.SetSystemPrompt("You are a helpful assistant.");

        // System prompt doesn't increase message count
        _manager.MessageCount.Should().Be(0);
    }

    [Fact]
    public void BuildApiMessages_WithSystemPrompt_IncludesItAsFirstMessage()
    {
        _manager.SetSystemPrompt("You are helpful.");
        _manager.AddUserMessage("Hi");

        var messages = _manager.BuildApiMessages();

        // 稳定系统提示词合并为一条；空动态块不再注入。
        messages.Should().HaveCount(2);
        messages[0].Role.Should().Be("system");
        messages[0].Content.Should().StartWith("You are helpful.");
        messages[0].Content.Should().Contain("You are helpful.");
        // 共享不可变前缀仍须追加在 fixedPrompt 之后；文件读取规则已下沉到 read_file 工具描述。
        messages[0].Content.Should().Contain("PowerShell 语法");
        messages[1].Role.Should().Be("user");
        // 用户文本落库时带「本轮用户需求」前缀（持久化事实）
        messages[1].Content.Should().Be(
            LocalizationService.Instance["system.agent.currentUserQuestionPrefix"] + "Hi");
    }

    [Fact]
    public void Clear_ResetsAllState()
    {
        _manager.SetSystemPrompt("prompt");
        _manager.AddUserMessage("hello");
        _manager.AddAssistantMessage("hi");

        _manager.Clear();

        _manager.IsEmpty.Should().BeTrue();
        _manager.TurnCount.Should().Be(0);
        _manager.MessageCount.Should().Be(0);
        _manager.EstimatedTokens.Should().Be(0);
    }

    [Fact]
    public void AddToolResult_StoresCorrectly()
    {
        _manager.AddUserMessage("search for something");
        _manager.AddToolResult("call_1", "grep_search", "Found 5 results");

        var messages = _manager.BuildApiMessages();

        messages.Should().Contain(m => m.Role == "tool" && m.ToolCallId == "call_1");
    }

    [Fact]
    public void ClearCacheSnapshot_IncludesMessagesAddedAfterHandoff()
    {
        _manager.AddUserMessage("handoff task");
        _manager.SnapshotForCache();
        _manager.AddAssistantMessage("step 1 completed");

        var frozenMessages = _manager.BuildApiMessages();
        frozenMessages.Should().NotContain(m =>
            m.Role == "assistant" && m.Content == "step 1 completed");

        _manager.ClearCacheSnapshot();

        var messages = _manager.BuildApiMessages();
        messages.Should().Contain(m =>
            m.Role == "assistant" && m.Content == "step 1 completed");
    }

    [Fact]
    public void EstimateMessageTokens_IncludesToolCallArguments()
    {
        var messages = new List<ChatApiMessage>
        {
            new()
            {
                Role = "assistant",
                Content = null,
                ToolCalls = new List<ToolCall>
                {
                    new()
                    {
                        Id = "call_1",
                        Type = "function",
                        Function = new ToolCallFunction
                        {
                            Name = "read_file",
                            Arguments = """{"filePath":"C:\\test.cs","startLine":1}""",
                        },
                    },
                },
            },
        };

        var tokens = ConversationContextManager.EstimateMessageTokens(messages);

        tokens.Should().BeGreaterThan(0);
    }

    [Fact]
    public void TokenBudget_DefaultIs900K()
    {
        _manager.TokenBudget.Should().Be(900_000);
    }

    [Fact]
    public void UsageRatio_CalculatesCorrectly()
    {
        _manager.TokenBudget = 1000;

        // Add enough content to estimate ~100 tokens
        var longText = new string('x', 400);
        _manager.AddUserMessage(longText);

        _manager.UsageRatio.Should().BeGreaterThan(0);
    }

    [Fact]
    public void MultipleTurns_CountsCorrectly()
    {
        _manager.AddUserMessage("Q1");
        _manager.AddAssistantMessage("A1");
        _manager.AddUserMessage("Q2");
        _manager.AddAssistantMessage("A2");
        _manager.AddUserMessage("Q3");

        _manager.TurnCount.Should().Be(3);
        _manager.MessageCount.Should().Be(5);
    }

    /// <summary>
    /// 回归：用户消息落库即带「本轮用户需求」前缀，中途切换 Agent（Handoff）
    /// 后前缀仍必须存在于请求中——此前前缀只在请求时临时加到副本上，
    /// Handoff 分支不经过该逻辑，导致历史 user 丢失标记。
    /// </summary>
    [Fact]
    public void AddUserMessage_PersistsRequirementPrefix_SurvivesHandoff()
    {
        string prefix = LocalizationService.Instance["system.agent.currentUserQuestionPrefix"];

        _manager.AddUserMessage("加到TODO里");
        _manager.AddAssistantMessage("移交 Edit Agent");
        _manager.AddToolResult("call_1", "request_handoff", "HANDOFF_REQUESTED");

        // 移交后目标 Agent 重建请求：源轮次的 user 仍带前缀
        var messages = _manager.BuildApiMessages();
        messages.Should().Contain(m => m.Role == "user" && m.Content == prefix + "加到TODO里");
    }

    /// <summary>
    /// 重复落库不得叠加前缀（会话恢复 / 重放同一文本时）。
    /// </summary>
    [Fact]
    public void AddUserMessage_SameTextTwice_DoesNotStackPrefix()
    {
        string prefix = LocalizationService.Instance["system.agent.currentUserQuestionPrefix"];

        _manager.AddUserMessage(prefix + "重复文本");

        _manager.GetFullContext()
            .Should().Contain(m => m.Content == prefix + "重复文本");
    }

    /// <summary>
    /// 内部阶段提示词以 user 角色写入历史，但不增加 TurnCount——
    /// 否则 Plan 各阶段会虚增轮次，污染压缩边界与窗口切分。
    /// </summary>
    [Fact]
    public void AddInternalStageMessage_WritesUserEntryWithoutIncrementingTurnCount()
    {
        _manager.AddUserMessage("真实问题");
        int turnCountBefore = _manager.TurnCount;

        _manager.AddInternalStageMessage("## 发现阶段提示");

        _manager.TurnCount.Should().Be(turnCountBefore);
        _manager.GetFullContext().Should().Contain(m => m.Content == "## 发现阶段提示");
    }

    /// <summary>
    /// 空内容不写入：避免后续阶段从历史窗口里读到空 user 条目。
    /// </summary>
    [Fact]
    public void AddInternalStageMessage_WithWhitespace_DoesNotWrite()
    {
        int countBefore = _manager.MessageCount;

        _manager.AddInternalStageMessage("   ");

        _manager.MessageCount.Should().Be(countBefore);
    }

    /// <summary>
    /// 窗口应包含「本次执行起点之后」的阶段提示与 assistant 结论，
    /// 同时排除进入 Plan 之前的主会话轮次。
    /// </summary>
    [Fact]
    public void BuildApiMessagesPlanWindow_IncludesStageMessagesAndExcludesPrePlanTurns()
    {
        _manager.AddUserMessage("进入 Plan 之前的问题");
        int minEntryIndex = _manager.GetFullContext().Count;

        _manager.AddInternalStageMessage("## 发现阶段提示");
        _manager.AddAssistantMessage("发现结论：AuthService 位于 Services 目录");

        var messages = _manager.BuildApiMessagesPlanWindow(6, minEntryIndex);

        messages.Should().Contain(m => m.Content != null && m.Content.Contains("发现阶段提示"));
        messages.Should().Contain(m => m.Content != null && m.Content.Contains("发现结论"));
        // 进入 Plan 之前的轮次不在窗口内，这正是「与主会话不共享」的落点。
        messages.Should().NotContain(m => m.Content != null && m.Content.Contains("进入 Plan 之前的问题"));
    }

    /// <summary>
    /// 窗口首个非 system 消息必须是 user：否则会出现「assistant 无前置 user」
    /// 或「tool 无对应 assistant 声明」，上游会直接返回 HTTP 400。
    /// </summary>
    [Fact]
    public void BuildApiMessagesPlanWindow_StartsWithUserBoundary()
    {
        // 起点前一条为 assistant，模拟 Plan 只落了 assistant/tool 而缺 user 的残缺序列。
        _manager.AddAssistantMessage("孤立的助手消息");
        _manager.AddInternalStageMessage("## 阶段提示");

        var messages = _manager.BuildApiMessagesPlanWindow(6, 0);
        var history = messages.Where(m => m.Role != "system").ToList();

        history.Should().NotBeEmpty();
        history[0].Role.Should().Be("user");
    }
}
